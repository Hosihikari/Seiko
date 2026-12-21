using System.Text;
using Hocon;

namespace Seiko;

public static class ConfigWriter
{
    private static readonly HashSet<string> s_sourceFieldNames = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "id",
        "index",
        "mirrors",
        "tokenHosts",
        // `priority` is retired (ADR-0023); a rewrite drops it instead of
        // preserving it as an unknown extension field.
        "priority",
    };

    public static void WriteSpecs(string root, string section, IReadOnlyList<SeiSpec> specs) =>
        WriteDeclarations(root, section, specs, []);

    // `origin` is written with `sei` because the two form one direct
    // declaration set and must change in the same atomic edit (ADR-0044).
    public static void WriteDeclarations(
        string root,
        string section,
        IReadOnlyList<SeiSpec> specs,
        IReadOnlyList<OriginSpec> origins
    )
    {
        if (section is not "sei")
        {
            throw new SeikoException($"unsupported config section: {section}", "config");
        }

        var (original, parsed) = ReadConfig(root);
        SectionEdit[] edits =
        [
            new(section, string.Join("\n", BuildSpecsBlock(section, specs))),
            new("origin", string.Join("\n", BuildOriginBlock(origins))),
        ];
        WriteConfig(root, original, parsed, edits);
    }

    public static void WriteSources(string root, IReadOnlyList<SourceConfig> sources)
    {
        var (original, parsed) = ReadConfig(root);
        var extras = ReadSourceExtras(parsed);
        var rawEntries = ReadRawSourceEntries(original);
        SectionEdit[] edits =
        [
            new(
                "sources",
                string.Join("\n", BuildSourcesBlock(sources, extras, rawEntries))
            ),
        ];
        WriteConfig(root, original, parsed, edits);
    }

    public static void WriteRid(string root, string? rid)
    {
        var (original, parsed) = ReadConfig(root);
        var block = string.IsNullOrWhiteSpace(rid)
            ? null
            : $"rid = {HoconConfig.Quote(rid)}";
        SectionEdit[] edits = [new("rid", block)];
        WriteConfig(root, original, parsed, edits);
    }

    private sealed record SectionEdit(string Name, string? Block);

    private static (string Original, HoconRoot Parsed) ReadConfig(string root)
    {
        var path = Path.Combine(root, "seiko.conf");
        if (!File.Exists(path))
        {
            throw new SeikoException($"missing {path}; run `sk init`", "config");
        }

        var text = File.ReadAllText(path);
        try
        {
            return (text, HoconConfig.Parse(text));
        }
        catch (Exception ex)
        {
            throw new SeikoException($"cannot parse {path}: {ex.Message}", "config", ex);
        }
    }

    private static void WriteConfig(
        string root,
        string original,
        HoconRoot parsed,
        IReadOnlyList<SectionEdit> edits
    )
    {
        var output = RenderEdited(original, parsed, edits);
        EnsureSafeEdit(original, output, edits);
        WriteText(root, output);
    }

    // Replace only the edited top-level declarations in the original source
    // text. Every other declaration, comment, substitution, environment
    // reference and layout detail stays byte for byte as the user wrote it.
    private static string RenderEdited(
        string original,
        HoconRoot parsed,
        IReadOnlyList<SectionEdit> edits
    )
    {
        List<HoconFieldSpan> fields;
        try
        {
            fields = HoconText.TopLevelFields(original);
        }
        catch (Exception ex)
        {
            throw new SeikoException(
                $"cannot safely edit seiko.conf ({ex.Message})",
                "config",
                ex
            );
        }

        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var replacements = new List<(int Start, int End, string Text)>();
        var appended = new List<string>();
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edit in edits)
        {
            if (!emitted.Add(edit.Name))
            {
                continue;
            }

            var matches = fields
                .Where(field =>
                    string.Equals(field.Key, edit.Name, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
            if (matches.Count == 0)
            {
                if (edit.Block is not null)
                {
                    appended.Add(edit.Block.Replace("\n", newline, StringComparison.Ordinal));
                }

                continue;
            }

            if (edit.Block is null)
            {
                replacements.AddRange(matches.Select(field => RemovalSpan(original, field)));
                continue;
            }

            var block = edit.Block.Replace("\n", newline, StringComparison.Ordinal);
            replacements.Add((matches[0].Start, matches[0].End, block));
            replacements.AddRange(
                matches.Skip(1).Select(field => RemovalSpan(original, field))
            );
        }

        var output = original;
        foreach (
            var replacement in replacements
                .OrderByDescending(item => item.Start)
                .ThenByDescending(item => item.End)
        )
        {
            if (replacement.Start < 0 || replacement.End > output.Length)
            {
                continue;
            }

            output =
                output[..replacement.Start] + replacement.Text + output[replacement.End..];
        }

        if (appended.Count > 0)
        {
            if (output.Length > 0 && !output.EndsWith('\n'))
            {
                output += newline;
            }

            output += string.Join(newline, appended);
        }

        return output;
    }

    private static (int Start, int End, string Text) RemovalSpan(
        string text,
        HoconFieldSpan field
    )
    {
        var start = field.Start;
        var end = field.End;
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var lineEnd = text.IndexOf('\n', end);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        if (
            text[lineStart..start].Trim().Length == 0
            && text[end..lineEnd].Trim().Length == 0
        )
        {
            start = lineStart;
            end = lineEnd < text.Length ? lineEnd + 1 : lineEnd;
            return (start, end, "");
        }

        var after = end;
        while (after < text.Length && text[after] is ' ' or '\t')
        {
            after++;
        }

        if (after < text.Length && text[after] == ',')
        {
            end = after + 1;
            return (start, end, "");
        }

        var before = start - 1;
        while (before >= 0 && text[before] is ' ' or '\t')
        {
            before--;
        }

        if (before >= 0 && text[before] == ',')
        {
            start = before;
        }

        return (start, end, "");
    }

    private static void EnsureSafeEdit(
        string original,
        string edited,
        IReadOnlyList<SectionEdit> edits
    )
    {
        HoconRoot before;
        HoconRoot after;
        try
        {
            before = HoconConfig.Parse(original);
            after = HoconConfig.Parse(edited);
        }
        catch (Exception ex)
        {
            throw new SeikoException(
                $"cannot safely edit seiko.conf ({ex.Message})",
                "config",
                ex
            );
        }

        var editNames = edits.Select(edit => edit.Name).ToList();
        List<HoconFieldSpan> beforeSpans;
        List<HoconFieldSpan> afterSpans;
        try
        {
            beforeSpans = HoconText.TopLevelFields(original);
            afterSpans = HoconText.TopLevelFields(edited);
        }
        catch (Exception ex)
        {
            throw new SeikoException(
                $"cannot safely edit seiko.conf ({ex.Message})",
                "config",
                ex
            );
        }

        foreach (var edit in edits)
        {
            var actual = afterSpans
                .Where(field =>
                    string.Equals(field.Key, edit.Name, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
            if (edit.Block is null)
            {
                if (actual.Count != 0)
                {
                    throw UnsafeLayout(edit.Name);
                }

                continue;
            }

            if (
                actual.Count != 1
                || !string.Equals(
                    NormalizeNewlines(actual[0].Raw(edited)),
                    NormalizeNewlines(edit.Block),
                    StringComparison.Ordinal
                )
            )
            {
                throw UnsafeLayout(edit.Name);
            }
        }

        var beforeFields = TopLevelExcept(before, editNames)
            .Select(pair => (pair.Key, HoconConfig.RenderValue(pair.Value)))
            .ToList();
        var afterFields = TopLevelExcept(after, editNames)
            .Select(pair => (pair.Key, HoconConfig.RenderValue(pair.Value)))
            .ToList();
        if (!beforeFields.SequenceEqual(afterFields))
        {
            throw UnsafeLayout(editNames[0]);
        }

        // Comparing raw declarations proves the edit did not rewrite an
        // unedited field's expression into its current evaluated value.
        var beforeRaw = beforeSpans
            .Where(field => !editNames.Contains(field.Key, StringComparer.OrdinalIgnoreCase))
            .Select(field => (field.Key, field.Raw(original)))
            .ToList();
        var afterRaw = afterSpans
            .Where(field => !editNames.Contains(field.Key, StringComparer.OrdinalIgnoreCase))
            .Select(field => (field.Key, field.Raw(edited)))
            .ToList();
        if (!beforeRaw.SequenceEqual(afterRaw))
        {
            throw UnsafeLayout(editNames[0]);
        }
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static HoconRoot ParseBlock(string block)
    {
        try
        {
            return HoconConfig.Parse(block);
        }
        catch (Exception ex)
        {
            throw new SeikoException("the generated config block is invalid", "config", ex);
        }
    }

    private static IEnumerable<(string Key, HoconValue Value)> TopLevelMatching(
        HoconRoot root,
        string name
    ) =>
        root.AsEnumerable()
            .Where(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            .Select(pair => (pair.Key, pair.Value.Value));

    private static IEnumerable<(string Key, HoconValue Value)> TopLevelExcept(
        HoconRoot root,
        IReadOnlyList<string> names
    ) =>
        root.AsEnumerable()
            .Where(pair => !names.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .Select(pair => (pair.Key, pair.Value.Value));

    private static SeikoException UnsafeLayout(string key) =>
        new($"cannot safely edit {key} in seiko.conf", "config");

    private static void WriteText(string root, string output)
    {
        var path = Path.Combine(root, "seiko.conf");
        if (!output.EndsWith('\n'))
        {
            output += "\n";
        }

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(
                temp,
                output,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            );
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            throw;
        }
    }

    private static List<string> BuildOriginBlock(IReadOnlyList<OriginSpec> origins)
    {
        if (origins.Count == 0)
        {
            return ["origin = []"];
        }

        var lines = new List<string> { "origin = [" };
        foreach (var origin in origins)
        {
            var paths = origin.Paths.Select(HoconConfig.Quote);
            lines.Add(
                $"  {{ name = {HoconConfig.Quote(origin.Name)}, paths = [{string.Join(", ", paths)}], "
                    + $"selectors = [{string.Join(", ", origin.Selectors.Select(SelectorText))}] }},"
            );
        }

        lines.Add("]");
        return lines;
    }

    private static string SelectorText(OriginSelector selector)
    {
        var parts = new List<string>
        {
            // An empty object binds to no children, so the count would not be
            // recoverable; an explicit `*` is the same condition, spelled out.
            $"rid = {HoconConfig.Quote(string.IsNullOrWhiteSpace(selector.Rid) ? "*" : selector.Rid)}",
        };

        if (selector.Prerequisites.Count > 0)
        {
            var items = selector.Prerequisites.Select(prerequisite =>
                prerequisite.Version is null
                    ? $"{{ name = {HoconConfig.Quote(prerequisite.Name)} }}"
                    : $"{{ name = {HoconConfig.Quote(prerequisite.Name)}, version = {HoconConfig.Quote(prerequisite.Version)} }}"
            );
            parts.Add($"prerequisites = [{string.Join(", ", items)}]");
        }

        return $"{{ {string.Join(", ", parts)} }}";
    }

    private static List<string> BuildSpecsBlock(string section, IReadOnlyList<SeiSpec> specs)
    {
        if (specs.Count == 0)
        {
            return [$"{section} = []"];
        }

        var lines = new List<string> { $"{section} = [" };
        foreach (var spec in specs)
        {
            var name = HoconConfig.Escape(spec.Name);
            if (string.IsNullOrWhiteSpace(spec.Version))
            {
                lines.Add($"  {{ name = \"{name}\" }},");
            }
            else
            {
                lines.Add(
                    $"  {{ name = \"{name}\", version = \"{HoconConfig.Escape(spec.Version)}\" }},"
                );
            }
        }

        lines.Add("]");
        return lines;
    }

    private static Dictionary<string, List<KeyValuePair<string, HoconValue>>> ReadSourceExtras(
        HoconRoot parsed
    )
    {
        var extras = new Dictionary<string, List<KeyValuePair<string, HoconValue>>>(
            StringComparer.Ordinal
        );
        foreach (var rawSource in ConfigLoader.ReadRawSources(parsed))
        {
            var id = rawSource.String("id");
            if (string.IsNullOrEmpty(id) || extras.ContainsKey(id))
            {
                continue;
            }

            extras[id] = rawSource
                .Fields.Where(field => !s_sourceFieldNames.Contains(field.Key))
                .ToList();
        }

        return extras;
    }

    private static Dictionary<string, string> ReadRawSourceEntries(string original)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var fields = HoconText.TopLevelFields(original);
            foreach (
                var field in fields.Where(field =>
                    string.Equals(field.Key, "sources", StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                foreach (var raw in HoconText.ArrayObjectItems(original, field.ValueStart))
                {
                    string? id;
                    bool hasRetiredPriority;
                    try
                    {
                        var rawFields = HoconText.TopLevelFields(raw);
                        var idField = rawFields.FirstOrDefault(item =>
                            string.Equals(item.Key, "id", StringComparison.OrdinalIgnoreCase)
                        );
                        hasRetiredPriority = rawFields.Any(item =>
                            string.Equals(
                                item.Key,
                                "priority",
                                StringComparison.OrdinalIgnoreCase
                            )
                        );
                        if (idField.Key is null)
                        {
                            continue;
                        }

                        var idText = raw[idField.ValueStart..idField.End];
                        var evaluated = HoconConfig.Parse("id = " + idText);
                        id = HoconConfig.ReadScalar(
                            HoconConfig.FindTopLevel(evaluated, "id")
                        );
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(id) || hasRetiredPriority || ambiguous.Contains(id))
                    {
                        continue;
                    }

                    if (!entries.TryAdd(id, raw))
                    {
                        entries.Remove(id);
                        ambiguous.Add(id);
                    }
                }
            }
        }
        catch (Exception)
        {
            return [];
        }

        return entries;
    }

    private static List<string> BuildSourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, List<KeyValuePair<string, HoconValue>>> extras,
        IReadOnlyDictionary<string, string> rawEntries
    )
    {
        if (sources.Count == 0)
        {
            return ["sources = []"];
        }

        var lines = new List<string> { "sources = [" };
        foreach (var source in sources)
        {
            if (rawEntries.TryGetValue(source.Id, out var raw))
            {
                lines.Add($"  {raw},");
                continue;
            }

            var parts = new List<string>
            {
                $"id = \"{HoconConfig.Escape(source.Id)}\"",
                $"index = \"{HoconConfig.Escape(source.Index)}\"",
            };
            AddStringList(parts, "mirrors", source.Mirrors);
            AddStringList(parts, "tokenHosts", source.TokenHosts);
            if (extras.TryGetValue(source.Id, out var extraFields))
            {
                foreach (var field in extraFields)
                {
                    parts.Add(
                        $"{HoconConfig.FormatKey(field.Key)} = {HoconConfig.RenderValue(field.Value)}"
                    );
                }
            }

            lines.Add($"  {{ {string.Join(", ", parts)} }},");
        }

        lines.Add("]");
        return lines;
    }

    private static void AddStringList(
        List<string> parts,
        string key,
        IReadOnlyList<string>? values
    )
    {
        if (values is { Count: > 0 })
        {
            var items = values.Select(HoconConfig.Quote);
            parts.Add($"{key} = [{string.Join(", ", items)}]");
        }
    }

    internal static string Escape(string value) => HoconConfig.Escape(value);
}
