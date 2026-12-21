using System.Text;
using Hocon;

namespace Seiko;

public static class ConfigWriter
{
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

        var lines = ReadLines(root);
        var original = string.Join("\n", lines);
        var specsBlock = BuildSpecsBlock(section, specs);
        var originBlock = BuildOriginBlock(origins);
        ReplaceSection(lines, section, specsBlock);
        ReplaceSection(lines, "origin", originBlock);
        // `origin` is new to old files, so the untouched-field comparison has
        // to leave both edited sections out.
        EnsureSafeEdit(original, lines, section, string.Join("\n", specsBlock), "origin");
        EnsureSafeEdit(original, lines, "origin", string.Join("\n", originBlock), section);
        WriteLines(root, lines);
    }

    public static void WriteSources(string root, IReadOnlyList<SourceConfig> sources)
    {
        var lines = ReadLines(root);
        var original = string.Join("\n", lines);
        var block = BuildSourcesBlock(sources);
        ReplaceSection(lines, "sources", block);
        EnsureSafeEdit(original, lines, "sources", string.Join("\n", block));
        WriteLines(root, lines);
    }

    public static void WriteRid(string root, string? rid)
    {
        var lines = ReadLines(root);
        var original = string.Join("\n", lines);
        var index = FindScalar(lines, "rid");
        string? expected = null;
        if (string.IsNullOrWhiteSpace(rid))
        {
            if (index >= 0)
            {
                lines.RemoveAt(index);
            }
        }
        else
        {
            expected = $"rid = \"{Escape(rid)}\"";
            if (index >= 0)
            {
                lines[index] = expected;
            }
            else
            {
                var insertAt = FindSection(lines, "sources")?.Start
                    ?? FindSection(lines, "sei")?.Start
                    ?? lines.Count;
                lines.Insert(insertAt, expected);
            }
        }

        EnsureSafeEdit(original, lines, "rid", expected);
        WriteLines(root, lines);
    }

    private static List<string> ReadLines(string root)
    {
        var path = Path.Combine(root, "seiko.conf");
        if (!File.Exists(path))
        {
            throw new SeikoException($"missing {path}; run `sk init`", "config");
        }

        return File.ReadAllText(path)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .ToList();
    }

    // The writer edits physical lines, which is only safe when each top-level
    // field stays on its own lines. Re-parse the result and compare it with the
    // input so a legal but unfamiliar layout (for example a field sharing the
    // sources line) is rejected instead of silently losing the other field.
    private static void EnsureSafeEdit(
        string original,
        List<string> edited,
        string key,
        string? expectedBlock,
        params string[] alsoSkipped
    )
    {
        HoconRoot before;
        HoconRoot after;
        HoconValue? expected = null;
        try
        {
            before = Parse(original);
            after = Parse(string.Join("\n", edited));
            if (expectedBlock is not null)
            {
                if (!Parse(expectedBlock).TryGetValue(key, out var parsedExpected))
                {
                    throw new SeikoException("the generated config block is invalid", "config");
                }

                expected = parsedExpected;
            }
        }
        catch (SeikoException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SeikoException(
                $"cannot safely edit seiko.conf; keep each top-level field on its own line ({ex.Message})",
                "config",
                ex
            );
        }

        if (expected is null)
        {
            if (after.TryGetValue(key, out _))
            {
                throw UnsafeLayout(key);
            }
        }
        else if (
            !after.TryGetValue(key, out var actual)
            || !string.Equals(actual.Raw, expected.Raw, StringComparison.Ordinal)
        )
        {
            throw UnsafeLayout(key);
        }

        var beforeFields = TopLevel(before, key, alsoSkipped);
        var afterFields = TopLevel(after, key, alsoSkipped);
        if (beforeFields.Count != afterFields.Count)
        {
            throw UnsafeLayout(key);
        }

        foreach (var (name, value) in beforeFields)
        {
            if (
                !afterFields.TryGetValue(name, out var other)
                || !string.Equals(value, other, StringComparison.Ordinal)
            )
            {
                throw UnsafeLayout(key);
            }
        }
    }

    private static HoconRoot Parse(string text) => HoconParser.Parse(text, null);

    private static Dictionary<string, string> TopLevel(
        HoconRoot root,
        string skip,
        string[] alsoSkip
    ) =>
        root.AsEnumerable()
            .Where(pair =>
                !string.Equals(pair.Key, skip, StringComparison.OrdinalIgnoreCase)
                && !alsoSkip.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)
            )
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value.Raw, StringComparer.Ordinal);

    private static SeikoException UnsafeLayout(string key) =>
        new(
            $"cannot safely edit {key} in seiko.conf; keep each top-level field on its own line",
            "config"
        );

    private static void WriteLines(string root, List<string> lines)
    {
        var path = Path.Combine(root, "seiko.conf");
        var output = string.Join("\n", lines);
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

    private static void ReplaceSection(List<string> lines, string section, List<string> block)
    {
        var ranges = FindSections(lines, section);
        if (ranges.Count > 0)
        {
            var insertAt = ranges[0].Start;
            for (var i = ranges.Count - 1; i >= 0; i--)
            {
                var range = ranges[i];
                lines.RemoveRange(range.Start, range.End - range.Start + 1);
            }

            lines.InsertRange(insertAt, block);
            return;
        }

        var nextInsertAt = FindSection(lines, "sei")?.Start
            ?? FindSection(lines, "sources")?.Start
            ?? lines.Count;
        if (nextInsertAt == lines.Count && lines.Count > 0 && lines[^1].Length > 0)
        {
            lines.Add("");
        }

        lines.InsertRange(nextInsertAt, block);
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
            var paths = origin.Paths.Select(path => $"\"{Escape(path)}\"");
            lines.Add(
                $"  {{ name = \"{Escape(origin.Name)}\", paths = [{string.Join(", ", paths)}], "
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
            $"rid = \"{Escape(string.IsNullOrWhiteSpace(selector.Rid) ? "*" : selector.Rid)}\"",
        };

        if (selector.Prerequisites.Count > 0)
        {
            var items = selector.Prerequisites.Select(prerequisite =>
                prerequisite.Version is null
                    ? $"{{ name = \"{Escape(prerequisite.Name)}\" }}"
                    : $"{{ name = \"{Escape(prerequisite.Name)}\", version = \"{Escape(prerequisite.Version)}\" }}"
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
            var name = Escape(spec.Name);
            if (string.IsNullOrWhiteSpace(spec.Version))
            {
                lines.Add($"  {{ name = \"{name}\" }},");
            }
            else
            {
                lines.Add($"  {{ name = \"{name}\", version = \"{Escape(spec.Version)}\" }},");
            }
        }

        lines.Add("]");
        return lines;
    }

    private static List<string> BuildSourcesBlock(IReadOnlyList<SourceConfig> sources)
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
                $"id = \"{Escape(source.Id)}\"",
                $"index = \"{Escape(source.Index)}\"",
            };
            AddStringList(parts, "mirrors", source.Mirrors);
            AddStringList(parts, "tokenHosts", source.TokenHosts);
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
            var items = values.Select(value => $"\"{Escape(value)}\"");
            parts.Add($"{key} = [{string.Join(", ", items)}]");
        }
    }

    internal static string Escape(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static int FindScalar(List<string> lines, string key)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = trimmed[key.Length..].TrimStart();
            if (rest.StartsWith('='))
            {
                return i;
            }
        }

        return -1;
    }

    private static (int Start, int End)? FindSection(List<string> lines, string section)
    {
        var ranges = FindSections(lines, section);
        return ranges.Count == 0 ? null : ranges[0];
    }

    private static List<(int Start, int End)> FindSections(List<string> lines, string section)
    {
        var ranges = new List<(int Start, int End)>();
        for (var line = 0; line < lines.Count; line++)
        {
            var trimmed = lines[line].TrimStart();
            if (!trimmed.StartsWith(section, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = trimmed[section.Length..].TrimStart();
            if (!rest.StartsWith('='))
            {
                continue;
            }

            var bracketIndex = lines[line].IndexOf('[', lines[line].IndexOf('=') + 1);
            if (bracketIndex < 0)
            {
                throw new SeikoException($"{section} must be an array", "config");
            }

            var depth = 0;
            var inString = false;
            var escaped = false;
            var closed = false;
            for (var current = line; current < lines.Count; current++)
            {
                var start = current == line ? bracketIndex : 0;
                for (var i = start; i < lines[current].Length; i++)
                {
                    var ch = lines[current][i];
                    if (inString)
                    {
                        if (escaped)
                        {
                            escaped = false;
                        }
                        else if (ch == '\\')
                        {
                            escaped = true;
                        }
                        else if (ch == '"')
                        {
                            inString = false;
                        }

                        continue;
                    }

                    if (ch == '"')
                    {
                        inString = true;
                    }
                    else if (ch == '#')
                    {
                        break;
                    }
                    else if (
                        ch == '/'
                        && i + 1 < lines[current].Length
                        && lines[current][i + 1] == '/'
                    )
                    {
                        break;
                    }
                    else if (ch == '[')
                    {
                        depth++;
                    }
                    else if (ch == ']')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            ranges.Add((line, current));
                            line = current;
                            closed = true;
                            break;
                        }
                    }
                }

                if (closed)
                {
                    break;
                }
            }

            if (!closed)
            {
                throw new SeikoException($"{section} array is not closed", "config");
            }
        }

        return ranges;
    }
}
