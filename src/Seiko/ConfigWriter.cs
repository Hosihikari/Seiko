using System.Text;
using Hocon;

namespace Seiko;

public static class ConfigWriter
{
    private static readonly HashSet<string> SourceFieldNames = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "id",
        "index",
        "mirrors",
        "tokenHosts",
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
        SectionEdit[] edits =
        [
            new("sources", string.Join("\n", BuildSourcesBlock(sources, extras))),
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

        var text = File.ReadAllText(path)
            .Replace("\r\n", "\n", StringComparison.Ordinal);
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

    // Re-render from the parsed HOCON model so top-level fields are recognized
    // regardless of `:`/`=` separators, quoted keys, inline layout, or array
    // versus object containers. All fields matching an edited section
    // (case-insensitively) collapse into one generated block.
    private static string RenderEdited(
        string original,
        HoconRoot parsed,
        IReadOnlyList<SectionEdit> edits
    )
    {
        var editsByName = new Dictionary<string, SectionEdit>(StringComparer.OrdinalIgnoreCase);
        foreach (var edit in edits)
        {
            editsByName[edit.Name] = edit;
        }

        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        var prefix = LeadingComments(original);
        if (prefix.Count > 0)
        {
            output.AddRange(prefix);
            output.Add("");
        }

        foreach (var pair in parsed.AsEnumerable())
        {
            if (editsByName.TryGetValue(pair.Key, out var edit))
            {
                if (emitted.Add(edit.Name) && edit.Block is not null)
                {
                    output.AddRange(edit.Block.Split('\n'));
                }

                continue;
            }

            output.Add(HoconConfig.RenderField(pair.Key, pair.Value.Value));
        }

        foreach (var edit in edits)
        {
            if (!emitted.Contains(edit.Name) && edit.Block is not null)
            {
                output.AddRange(edit.Block.Split('\n'));
            }
        }

        return string.Join("\n", output);
    }

    private static List<string> LeadingComments(string text)
    {
        var lines = text.Split('\n');
        var prefix = new List<string>();
        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("//"))
            {
                prefix.Add(line);
                continue;
            }

            break;
        }

        while (prefix.Count > 0 && string.IsNullOrWhiteSpace(prefix[^1]))
        {
            prefix.RemoveAt(prefix.Count - 1);
        }

        return prefix;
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
        foreach (var edit in edits)
        {
            var actual = TopLevelMatching(after, edit.Name).ToList();
            if (edit.Block is null)
            {
                if (actual.Count != 0)
                {
                    throw UnsafeLayout(edit.Name);
                }

                continue;
            }

            var expectedRoot = ParseBlock(edit.Block);
            var expected = TopLevelMatching(expectedRoot, edit.Name).ToList();
            if (
                expected.Count != 1
                || actual.Count != 1
                || !string.Equals(
                    HoconConfig.RenderValue(actual[0].Value),
                    HoconConfig.RenderValue(expected[0].Value),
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
    }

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
                .Fields.Where(field => !SourceFieldNames.Contains(field.Key))
                .ToList();
        }

        return extras;
    }

    private static List<string> BuildSourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, List<KeyValuePair<string, HoconValue>>> extras
    )
    {
        if (sources.Count == 0)
        {
            return ["sources = []"];
        }

        var lines = new List<string> { "sources = [" };
        foreach (var source in sources)
        {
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
