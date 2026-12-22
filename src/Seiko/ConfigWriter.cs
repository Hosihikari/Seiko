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

    private sealed record ConfigText(
        string Path,
        string Original,
        HoconRoot Parsed,
        HoconDocument Document,
        bool HasBom
    );

    private sealed record SectionEdit(string Name, string? Block);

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

        var config = ReadConfig(root);
        SectionEdit[] edits =
        [
            new(section, string.Join("\n", BuildSpecsBlock(section, specs))),
            new("origin", string.Join("\n", BuildOriginBlock(origins))),
        ];
        WriteConfig(
            config,
            edits,
            after =>
            {
                if (!SpecsEqual(specs, after.Sei))
                {
                    throw UnsafeLayout(section);
                }

                if (!OriginsEqual(origins, after.Origin))
                {
                    throw UnsafeLayout("origin");
                }
            }
        );
    }

    public static void WriteSources(string root, IReadOnlyList<SourceConfig> sources)
    {
        var config = ReadConfig(root);
        var doc = config.Document;
        var rawMap = HoconSourceText.Read(doc);
        var oldConfig = ConfigLoader.LoadParsed(config.Parsed, config.Path, requireSources: false);
        var oldRawSources = ConfigLoader.ReadRawSources(config.Parsed);
        var oldById = new Dictionary<string, SourceConfig>(StringComparer.Ordinal);
        var rawById = new Dictionary<string, HoconRawSourceEntry?>(StringComparer.Ordinal);
        for (var i = 0; i < oldConfig.Sources.Count && i < oldRawSources.Count; i++)
        {
            var oldSource = oldConfig.Sources[i];
            oldById[oldSource.Id] = oldSource;
            rawById[oldSource.Id] = rawMap.Entries.GetValueOrDefault(oldRawSources[i].Key);
        }

        SectionEdit[] edits =
        [
            new(
                "sources",
                string.Join(
                    "\n",
                    BuildSourcesBlock(sources, oldById, rawById, rawMap.TrailingComments)
                )
            ),
        ];
        WriteConfig(
            config,
            edits,
            after =>
            {
                if (!SourcesEqual(sources, after.Sources))
                {
                    throw UnsafeLayout("sources");
                }
            }
        );
    }

    public static void WriteRid(string root, string? rid)
    {
        var config = ReadConfig(root);
        var block = string.IsNullOrWhiteSpace(rid)
            ? null
            : $"rid = {HoconConfig.Quote(rid)}";
        var expected = string.IsNullOrWhiteSpace(rid) ? null : rid;
        SectionEdit[] edits = [new("rid", block)];
        WriteConfig(
            config,
            edits,
            after =>
            {
                if (!string.Equals(after.Rid, expected, StringComparison.Ordinal))
                {
                    throw UnsafeLayout("rid");
                }
            }
        );
    }

    private static ConfigText ReadConfig(string root)
    {
        var path = Path.Combine(root, "seiko.conf");
        if (!File.Exists(path))
        {
            throw new SeikoException($"missing {path}; run `sk init`", "config");
        }

        var bytes = File.ReadAllBytes(path);
        var hasBom =
            bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string text;
        using (
            var reader = new StreamReader(
                new MemoryStream(bytes),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                detectEncodingFromByteOrderMarks: true
            )
        )
        {
            text = reader.ReadToEnd();
        }

        HoconRoot parsed;
        try
        {
            parsed = HoconConfig.Parse(text);
        }
        catch (Exception ex)
        {
            throw new SeikoException($"cannot parse {path}: {ex.Message}", "config", ex);
        }

        return new ConfigText(path, text, parsed, ParseDocument(text), hasBom);
    }

    private static HoconDocument ParseDocument(string original)
    {
        try
        {
            return HoconText.ParseDocument(original);
        }
        catch (Exception ex)
        {
            throw new SeikoException(
                $"cannot safely edit seiko.conf ({ex.Message})",
                "config",
                ex
            );
        }
    }

    private static void WriteConfig(
        ConfigText config,
        IReadOnlyList<SectionEdit> edits,
        Action<SeikoConfig> verify
    )
    {
        var output = RenderEdited(config, edits);
        EnsureSafeEdit(config, output, edits, verify);
        WriteText(config.Path, output, config.HasBom);
    }

    // Replace only the edited top-level declarations in the original source
    // text. Every other declaration, comment, substitution, environment
    // reference and layout detail stays as the user wrote it.
    private static string RenderEdited(
        ConfigText config,
        IReadOnlyList<SectionEdit> edits
    )
    {
        var original = config.Original;
        var document = config.Document;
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

            var matches = document
                .Members.Where(member =>
                    string.Equals(
                        member.Key.Segments[0],
                        edit.Name,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .ToList();
            if (matches.Count == 0)
            {
                if (edit.Block is not null)
                {
                    appended.Add(
                        NormalizeNewlines(edit.Block)
                            .Replace("\n", newline, StringComparison.Ordinal)
                    );
                }

                continue;
            }

            if (edit.Block is null)
            {
                replacements.AddRange(
                    matches.Select(member => RemovalSpan(original, member.Key.Start, member.Value.End))
                );
                continue;
            }

            var block = NormalizeNewlines(edit.Block)
                .Replace("\n", newline, StringComparison.Ordinal);
            replacements.Add((matches[0].Key.Start, matches[0].Value.End, block));
            replacements.AddRange(
                matches
                    .Skip(1)
                    .Select(member => RemovalSpan(original, member.Key.Start, member.Value.End))
            );
        }

        if (appended.Count > 0)
        {
            var joined = string.Join(newline, appended);
            if (document.RootBraced)
            {
                var before = original[..document.RootClose];
                var lead =
                    before.Length > 0 && !before.EndsWith('\n') ? newline : "";
                replacements.Add(
                    (
                        document.RootClose,
                        document.RootClose,
                        lead + joined + newline
                    )
                );
            }
            else
            {
                var hadTrailingNewline = original.Length > 0 && original.EndsWith('\n');
                var tail = joined + (hadTrailingNewline ? newline : "");
                var insertion = original.Length == 0
                    ? tail
                    : (hadTrailingNewline ? "" : newline) + tail;
                replacements.Add((original.Length, original.Length, insertion));
            }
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

        return output;
    }

    private static (int Start, int End, string Text) RemovalSpan(
        string text,
        int start,
        int end
    )
    {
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
        ConfigText config,
        string edited,
        IReadOnlyList<SectionEdit> edits,
        Action<SeikoConfig> verify
    )
    {
        HoconRoot after;
        try
        {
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

        var beforeDoc = config.Document;
        var afterDoc = ParseDocument(edited);
        var editNames = edits.Select(edit => edit.Name).ToList();
        foreach (var edit in edits)
        {
            var actual = afterDoc
                .Members.Where(member =>
                    string.Equals(
                        member.Key.Segments[0],
                        edit.Name,
                        StringComparison.OrdinalIgnoreCase
                    )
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
                    NormalizeNewlines(DeclarationRaw(edited, actual[0])),
                    NormalizeNewlines(edit.Block),
                    StringComparison.Ordinal
                )
            )
            {
                throw UnsafeLayout(edit.Name);
            }
        }

        // Every unedited declaration must still have exactly the same raw
        // source. Its evaluated value may legitimately follow an edited field
        // (for example `meta = ${rid}` when `rid` changes).
        var beforeRaw = beforeDoc
            .Members.Where(member =>
                !editNames.Contains(
                    member.Key.Segments[0],
                    StringComparer.OrdinalIgnoreCase
                )
            )
            .Select(member => DeclarationRaw(config.Original, member))
            .ToList();
        var afterRaw = afterDoc
            .Members.Where(member =>
                !editNames.Contains(
                    member.Key.Segments[0],
                    StringComparer.OrdinalIgnoreCase
                )
            )
            .Select(member => DeclarationRaw(edited, member))
            .ToList();
        if (!beforeRaw.SequenceEqual(afterRaw))
        {
            throw UnsafeLayout(editNames[0]);
        }

        SeikoConfig reloaded;
        try
        {
            reloaded = ConfigLoader.LoadParsed(after, config.Path, requireSources: false);
        }
        catch (Exception ex)
        {
            throw new SeikoException(
                $"cannot safely edit {editNames[0]} in seiko.conf ({ex.Message})",
                "config",
                ex
            );
        }

        verify(reloaded);
    }

    private static string DeclarationRaw(string text, HoconMember member) =>
        text[member.Key.Start..member.Value.End];

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static SeikoException UnsafeLayout(string key) =>
        new($"cannot safely edit {key} in seiko.conf", "config");

    private static void WriteText(string path, string output, bool hasBom)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(
                temp,
                output,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasBom)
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

    private static bool SourcesEqual(
        IReadOnlyList<SourceConfig> expected,
        IReadOnlyList<SourceConfig> actual
    )
    {
        if (expected.Count != actual.Count)
        {
            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            var left = NormalizeSource(expected[i]);
            var right = NormalizeSource(actual[i]);
            if (
                !string.Equals(left.Id, right.Id, StringComparison.Ordinal)
                || !string.Equals(left.Index, right.Index, StringComparison.Ordinal)
                || !StringListsEqual(left.Mirrors, right.Mirrors)
                || !StringListsEqual(left.TokenHosts, right.TokenHosts)
            )
            {
                return false;
            }
        }

        return true;
    }

    private static SourceConfig NormalizeSource(SourceConfig source)
    {
        var index =
            SourceUrls.IsHttp(source.Index) ? source.Index.Trim() : source.Index;
        var mirrors =
            source.Mirrors is { Count: > 0 }
                ? source.Mirrors.Select(mirror => mirror.Trim()).ToList()
                : null;
        var hosts = new List<string>();
        foreach (var host in source.TokenHosts ?? [])
        {
            var trimmed = host.Trim();
            if (
                trimmed.Length > 0
                && !hosts.Contains(trimmed, StringComparer.OrdinalIgnoreCase)
            )
            {
                hosts.Add(trimmed);
            }
        }

        return new SourceConfig
        {
            Id = source.Id,
            Index = index,
            Mirrors = mirrors,
            TokenHosts = hosts.Count > 0 ? hosts : null,
        };
    }

    private static bool StringListsEqual(List<string>? left, List<string>? right)
    {
        if (left is null || left.Count == 0)
        {
            return right is null || right.Count == 0;
        }

        if (right is null || left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SpecsEqual(IReadOnlyList<SeiSpec> expected, List<SeiSpec> actual)
    {
        if (expected.Count != actual.Count)
        {
            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            if (
                !string.Equals(expected[i].Name, actual[i].Name, StringComparison.Ordinal)
                || !string.Equals(
                    expected[i].Version,
                    actual[i].Version,
                    StringComparison.Ordinal
                )
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool OriginsEqual(
        IReadOnlyList<OriginSpec> expected,
        List<OriginSpec> actual
    )
    {
        if (expected.Count != actual.Count)
        {
            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            var left = expected[i];
            var right = actual[i];
            if (
                !string.Equals(left.Name, right.Name, StringComparison.Ordinal)
                || !left.Paths.SequenceEqual(right.Paths, StringComparer.Ordinal)
                || left.Selectors.Count != right.Selectors.Count
            )
            {
                return false;
            }

            for (var j = 0; j < left.Selectors.Count; j++)
            {
                var leftSelector = left.Selectors[j];
                var rightSelector = right.Selectors[j];
                if (
                    !string.Equals(
                        NormalizeSelectorRid(leftSelector.Rid),
                        NormalizeSelectorRid(rightSelector.Rid),
                        StringComparison.Ordinal
                    )
                    || leftSelector.Prerequisites.Count != rightSelector.Prerequisites.Count
                )
                {
                    return false;
                }

                for (var k = 0; k < leftSelector.Prerequisites.Count; k++)
                {
                    if (
                        !string.Equals(
                            leftSelector.Prerequisites[k].Name,
                            rightSelector.Prerequisites[k].Name,
                            StringComparison.Ordinal
                        )
                        || !string.Equals(
                            leftSelector.Prerequisites[k].Version,
                            rightSelector.Prerequisites[k].Version,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private static string NormalizeSelectorRid(string? rid) =>
        string.IsNullOrWhiteSpace(rid) ? "*" : rid;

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

    private static List<string> BuildSourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, SourceConfig> oldSources,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        IReadOnlyList<string> trailingComments
    )
    {
        if (sources.Count == 0)
        {
            return ["sources = []"];
        }

        var lines = new List<string> { "sources = [" };
        foreach (var source in sources)
        {
            oldSources.TryGetValue(source.Id, out var old);
            rawById.TryGetValue(source.Id, out var raw);
            if (raw is not null)
            {
                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }
            }

            var fields = new List<(
                string Text,
                List<string> Leading,
                string? Trailing
            )>();
            void AddField(string text, HoconRawField? sourceField) =>
                fields.Add(
                    (
                        text,
                        sourceField?.LeadingComments ?? [],
                        sourceField?.TrailingComment
                    )
                );

            var rawId = raw?.Find("id");
            AddField(
                $"id = {(old is not null && rawId is not null ? HoconSourceText.RenderValue(rawId.Value) : HoconConfig.Quote(source.Id))}",
                rawId
            );

            var rawIndex = raw?.Find("index");
            var reuseIndex =
                old is not null
                && rawIndex is not null
                && string.Equals(old.Index, source.Index, StringComparison.Ordinal);
            AddField(
                $"index = {(reuseIndex ? HoconSourceText.RenderValue(rawIndex!.Value) : HoconConfig.Quote(source.Index))}",
                rawIndex
            );

            if (source.Mirrors is { Count: > 0 })
            {
                var rawMirrors = raw?.Find("mirrors");
                var reuseMirrors =
                    old is not null
                    && rawMirrors is not null
                    && StringListsEqual(old.Mirrors, source.Mirrors);
                AddField(
                    reuseMirrors
                        ? $"mirrors = {HoconSourceText.RenderValue(rawMirrors!.Value)}"
                        : $"{FormatStringList("mirrors", source.Mirrors)}",
                    rawMirrors
                );
            }

            if (source.TokenHosts is { Count: > 0 })
            {
                var rawHosts = raw?.Find("tokenHosts");
                var reuseHosts =
                    old is not null
                    && rawHosts is not null
                    && StringListsEqual(old.TokenHosts, source.TokenHosts);
                AddField(
                    reuseHosts
                        ? $"tokenHosts = {HoconSourceText.RenderValue(rawHosts!.Value)}"
                        : $"{FormatStringList("tokenHosts", source.TokenHosts)}",
                    rawHosts
                );
            }

            if (raw is not null)
            {
                foreach (var field in raw.Fields)
                {
                    if (s_sourceFieldNames.Contains(field.Key))
                    {
                        continue;
                    }

                    AddField(
                        $"{HoconConfig.FormatKey(field.Key)} = {HoconSourceText.RenderValue(field.Value)}",
                        field
                    );
                }
            }

            var trailing =
                raw?.TrailingComment is { } commentText ? $" {commentText.Trim()}" : "";
            var multiline = fields.Any(field =>
                field.Leading.Count > 0
                || field.Trailing is not null
                || field.Text.Contains('\n', StringComparison.Ordinal)
            );
            if (!multiline)
            {
                lines.Add(
                    $"  {{ {string.Join(", ", fields.Select(field => field.Text))} }},{trailing}"
                );
            }
            else
            {
                lines.Add("  {");
                for (var i = 0; i < fields.Count; i++)
                {
                    var field = fields[i];
                    foreach (var comment in field.Leading)
                    {
                        lines.Add($"    {comment.Trim()}");
                    }

                    var comma = i + 1 < fields.Count ? "," : "";
                    var fieldTrailing =
                        field.Trailing is { } trailingText
                            ? $" {trailingText.Trim()}"
                            : "";
                    lines.Add($"    {field.Text}{comma}{fieldTrailing}");
                }

                lines.Add($"  }},{trailing}");
            }
        }

        foreach (var comment in trailingComments)
        {
            lines.Insert(lines.Count - 1, $"  {comment.Trim()}");
        }

        lines.Add("]");
        return lines;
    }

    private static string FormatStringList(string key, IReadOnlyList<string> values) =>
        $"{key} = [{string.Join(", ", values.Select(HoconConfig.Quote))}]";
}
