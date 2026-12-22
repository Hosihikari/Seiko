using System.Text;
using Hocon;

namespace Seiko;

public static class ConfigWriter
{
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
            (after, _, _) =>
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
        var rawMap = HoconSourceText.Read(doc, config.Parsed);
        var oldConfig = ConfigLoader.LoadParsed(config.Parsed, config.Path, requireSources: false);
        var oldRawSources = ConfigLoader.ReadRawSources(config.Parsed);
        var oldById = new Dictionary<string, SourceConfig>(StringComparer.Ordinal);
        var rawById = new Dictionary<string, HoconRawSourceEntry?>(StringComparer.Ordinal);
        var oldKeyById = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < oldConfig.Sources.Count && i < oldRawSources.Count; i++)
        {
            var oldSource = oldConfig.Sources[i];
            oldById[oldSource.Id] = oldSource;
            oldKeyById[oldSource.Id] = oldRawSources[i].Key;
            rawById[oldSource.Id] = rawMap.Entries.GetValueOrDefault(oldRawSources[i].Key);
        }

        var block = BuildSourcesBlock(
            sources,
            oldConfig.Sources,
            oldById,
            rawById,
            oldKeyById,
            rawMap,
            rawMap.DeclarationSpelling
        );
        SectionEdit[] edits = [new("sources", block)];
        WriteConfig(
            config,
            edits,
            (after, afterRoot, afterDoc) =>
            {
                if (!SourcesEqual(sources, after.Sources))
                {
                    throw UnsafeLayout("sources");
                }

                EnsureSourcesPreserved(
                    config.Parsed,
                    afterRoot,
                    oldConfig,
                    after,
                    oldRawSources,
                    ConfigLoader.ReadRawSources(afterRoot),
                    rawMap,
                    HoconSourceText.Read(afterDoc, afterRoot),
                    oldById,
                    oldKeyById,
                    sources
                );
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
            (after, _, _) =>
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
        Action<SeikoConfig, HoconRoot, HoconDocument> verify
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

        var normalized = new List<(int Start, int End, string Text)>();
        foreach (
            var replacement in replacements
                .OrderBy(item => item.Start)
                .ThenBy(item => item.End)
        )
        {
            if (
                replacement.Text.Length == 0
                && normalized.Count > 0
                && normalized[^1].Text.Length == 0
                && replacement.Start <= normalized[^1].End
            )
            {
                var last = normalized[^1];
                normalized[^1] = (
                    last.Start,
                    Math.Max(last.End, replacement.End),
                    ""
                );
                continue;
            }

            normalized.Add(replacement);
        }

        var output = original;
        foreach (
            var replacement in normalized
                .OrderByDescending(item => item.Start)
                .ThenByDescending(item => item.End)
        )
        {
            if (replacement.Start < 0 || replacement.End > output.Length)
            {
                throw UnsafeLayout("sources");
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
        Action<SeikoConfig, HoconRoot, HoconDocument> verify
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

        verify(reloaded, after, afterDoc);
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

    private static string BuildSourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyList<SourceConfig> oldSources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        IReadOnlyDictionary<string, string> oldKeyById,
        HoconRawSourceMap rawMap,
        string declarationName
    )
    {
        var declaration = HoconConfig.FormatKey(declarationName);
        if (sources.Count == 0)
        {
            return $"{declaration} = []";
        }

        if (
            TryBuildWholeExpressionBlock(
                sources,
                oldSources,
                oldById,
                rawMap,
                declaration
            )
            is { } whole
        )
        {
            return whole;
        }

        if (rawMap.IsObjectShape)
        {
            return BuildObjectSourcesBlock(
                sources,
                oldById,
                rawById,
                oldKeyById,
                rawMap.TrailingComments,
                declaration
            );
        }

        return BuildArraySourcesBlock(
            sources,
            oldById,
            rawById,
            rawMap.TrailingComments,
            declaration
        );
    }

    private static string? TryBuildWholeExpressionBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyList<SourceConfig> oldSources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        HoconRawSourceMap rawMap,
        string declaration
    )
    {
        if (rawMap.WholeExpression is not { } expression)
        {
            return null;
        }

        if (
            oldSources.Any(oldSource =>
                !sources.Any(source =>
                    string.Equals(source.Id, oldSource.Id, StringComparison.Ordinal)
                    && SourceCoreEqual(oldSource, source)
                )
            )
        )
        {
            return null;
        }

        var nextPosition = 0;
        foreach (var oldSource in oldSources)
        {
            var found = -1;
            for (var i = nextPosition; i < sources.Count; i++)
            {
                if (string.Equals(sources[i].Id, oldSource.Id, StringComparison.Ordinal))
                {
                    found = i;
                    break;
                }
            }

            if (found < 0)
            {
                return null;
            }

            nextPosition = found + 1;
        }

        var added = sources.Where(source => !oldById.ContainsKey(source.Id)).ToList();
        if (added.Count == 0)
        {
            return $"{declaration} = {expression}";
        }

        if (rawMap.IsObjectShape)
        {
            var used = new HashSet<string>(
                rawMap.WholeObjectKeys,
                StringComparer.OrdinalIgnoreCase
            );
            var previousKey = rawMap.WholeObjectKeys
                .OrderBy(key => key, Comparer<string>.Create(HoconConfig.CompareKeys))
                .LastOrDefault();
            var entries = new List<string>();
            foreach (var source in added)
            {
                var key = UniqueObjectKey(source.Id, used, previousKey);
                previousKey = key;
                entries.Add(
                    $"{HoconConfig.FormatKey(key)} = {RenderFieldsObject(NewFields(source), "    ", "  ")}"
                );
            }

            return $"{declaration} = {expression} {{ {string.Join(", ", entries)} }}";
        }

        var items = added
            .Select(source => RenderFieldsObject(NewFields(source), "    ", "  "))
            .ToList();
        return $"{declaration} = {expression} [{string.Join(", ", items)}]";
    }

    private static string BuildArraySourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        IReadOnlyList<string> trailingComments,
        string declaration
    )
    {
        var lines = new List<string> { $"{declaration} = [" };
        foreach (var source in sources)
        {
            oldById.TryGetValue(source.Id, out var old);
            rawById.TryGetValue(source.Id, out var raw);
            if (raw is not null)
            {
                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }
            }

            var parts = RenderEntryParts(raw, old, source);
            var value = RenderParts(parts, "    ", "  ");
            var trailing =
                raw?.TrailingComment is { } trailingText
                    ? $" {trailingText.Trim()}"
                    : "";
            lines.Add($"  {value},{trailing}");
        }

        foreach (var comment in trailingComments)
        {
            lines.Add($"  {comment.Trim()}");
        }

        lines.Add("]");
        return string.Join("\n", lines);
    }

    private static string BuildObjectSourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        IReadOnlyDictionary<string, string> oldKeyById,
        IReadOnlyList<string> trailingComments,
        string declaration
    )
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            string? key = null;
            if (rawById.TryGetValue(source.Id, out var raw) && raw is not null)
            {
                key = raw.Key;
            }
            else if (oldKeyById.TryGetValue(source.Id, out var oldKey))
            {
                key = oldKey;
            }

            if (key is not null)
            {
                keys[source.Id] = key;
                used.Add(key);
            }
        }

        string? previousKey = null;
        foreach (var source in sources)
        {
            if (!keys.ContainsKey(source.Id))
            {
                keys[source.Id] = UniqueObjectKey(source.Id, used, previousKey);
            }

            previousKey = keys[source.Id];
        }

        var lines = new List<string> { $"{declaration} = {{" };
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            oldById.TryGetValue(source.Id, out var old);
            rawById.TryGetValue(source.Id, out var raw);
            if (raw is not null)
            {
                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }
            }

            var parts = RenderEntryParts(raw, old, source);
            var value = RenderParts(parts, "    ", "  ");
            var trailing =
                raw?.TrailingComment is { } trailingText
                    ? $" {trailingText.Trim()}"
                    : "";
            var comma = i + 1 < sources.Count ? "," : "";
            lines.Add(
                $"  {HoconConfig.FormatKey(keys[source.Id])} = {value}{comma}{trailing}"
            );
        }

        foreach (var comment in trailingComments)
        {
            lines.Add($"  {comment.Trim()}");
        }

        lines.Add("}");
        return string.Join("\n", lines);
    }

    private static string UniqueObjectKey(
        string id,
        HashSet<string> used,
        string? previousKey
    )
    {
        var stem = string.IsNullOrEmpty(id) ? "source" : id;
        var candidate = stem;
        var suffix = "";
        while (
            used.Contains(candidate)
            || (
                previousKey is not null
                && HoconConfig.CompareKeys(candidate, previousKey) < 0
            )
        )
        {
            suffix += "~";
            candidate = previousKey is null ? suffix + stem : previousKey + suffix + stem;
        }

        used.Add(candidate);
        return candidate;
    }

    private static List<HoconRawPart> RenderEntryParts(
        HoconRawSourceEntry? raw,
        SourceConfig? old,
        SourceConfig desired
    )
    {
        if (raw is null)
        {
            return [new HoconRawFieldsPart(NewFields(desired))];
        }

        var parts = FilterRetiredFields(raw.Parts);
        if (old is not null && SourceCoreEqual(old, desired))
        {
            return parts;
        }

        var result = new List<HoconRawPart>();
        foreach (var part in parts)
        {
            if (part is not HoconRawFieldsPart fieldsPart)
            {
                result.Add(part);
                continue;
            }

            var kept = fieldsPart
                .Fields.Where(field => !IsChangedCoreField(field, old, desired))
                .ToList();
            if (kept.Count > 0 || fieldsPart.Fields.Count == 0)
            {
                result.Add(new HoconRawFieldsPart(kept));
            }
        }

        var appended = new List<HoconRawField>();
        if (CoreFieldChanged(old, desired, "id"))
        {
            appended.Add(Field("id", HoconConfig.Quote(desired.Id)));
        }

        if (CoreFieldChanged(old, desired, "index"))
        {
            appended.Add(Field("index", HoconConfig.Quote(desired.Index)));
        }

        if (CoreFieldChanged(old, desired, "mirrors") && desired.Mirrors is { Count: > 0 })
        {
            appended.Add(Field("mirrors", FormatListValue(desired.Mirrors)));
        }

        if (
            CoreFieldChanged(old, desired, "tokenHosts")
            && desired.TokenHosts is { Count: > 0 }
        )
        {
            appended.Add(Field("tokenHosts", FormatListValue(desired.TokenHosts)));
        }

        if (appended.Count > 0)
        {
            result.Add(new HoconRawFieldsPart(appended));
        }

        return result;
    }

    private static List<HoconRawPart> FilterRetiredFields(List<HoconRawPart> parts)
    {
        var filtered = new List<HoconRawPart>();
        foreach (var part in parts)
        {
            if (part is not HoconRawFieldsPart fieldsPart)
            {
                filtered.Add(part);
                continue;
            }

            var fields = fieldsPart
                .Fields.Where(field =>
                    field.Key.Count == 0
                    || !string.Equals(field.Key[0], "priority", StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
            if (fields.Count > 0 || fieldsPart.Fields.Count == 0)
            {
                filtered.Add(new HoconRawFieldsPart(fields));
            }
        }

        return filtered;
    }

    private static bool IsChangedCoreField(
        HoconRawField field,
        SourceConfig? old,
        SourceConfig desired
    ) =>
        field.Key.Count == 1 && CoreFieldChanged(old, desired, field.Key[0]);

    private static bool CoreFieldChanged(
        SourceConfig? old,
        SourceConfig desired,
        string name
    )
    {
        if (old is null)
        {
            return true;
        }

        return name.ToLowerInvariant() switch
        {
            "id" => !string.Equals(old.Id, desired.Id, StringComparison.Ordinal),
            "index" => !string.Equals(old.Index, desired.Index, StringComparison.Ordinal),
            "mirrors" => !StringListsEqual(old.Mirrors, desired.Mirrors),
            "tokenhosts" => !StringListsEqual(old.TokenHosts, desired.TokenHosts),
            _ => false,
        };
    }

    private static bool SourceCoreEqual(SourceConfig? left, SourceConfig right) =>
        left is not null
        && string.Equals(left.Id, right.Id, StringComparison.Ordinal)
        && string.Equals(left.Index, right.Index, StringComparison.Ordinal)
        && StringListsEqual(left.Mirrors, right.Mirrors)
        && StringListsEqual(left.TokenHosts, right.TokenHosts);

    private static List<HoconRawField> NewFields(SourceConfig source)
    {
        var fields = new List<HoconRawField>
        {
            Field("id", HoconConfig.Quote(source.Id)),
            Field("index", HoconConfig.Quote(source.Index)),
        };
        if (source.Mirrors is { Count: > 0 })
        {
            fields.Add(Field("mirrors", FormatListValue(source.Mirrors)));
        }

        if (source.TokenHosts is { Count: > 0 })
        {
            fields.Add(Field("tokenHosts", FormatListValue(source.TokenHosts)));
        }

        return fields;
    }

    private static HoconRawField Field(string key, string value) =>
        new([key], "=", value, [], null);

    private static string FormatListValue(IReadOnlyList<string> values) =>
        $"[{string.Join(", ", values.Select(HoconConfig.Quote))}]";

    private static string RenderParts(
        IReadOnlyList<HoconRawPart> parts,
        string fieldIndent,
        string closeIndent
    )
    {
        if (parts.Count == 0)
        {
            return "{}";
        }

        var rendered = new List<string>();
        foreach (var part in parts)
        {
            switch (part)
            {
                case HoconRawExpressionPart expression:
                    rendered.Add(expression.RawText.Trim());
                    break;
                case HoconRawFieldsPart fields:
                    rendered.Add(RenderFieldsObject(fields.Fields, fieldIndent, closeIndent));
                    break;
            }
        }

        return rendered.Count == 0 ? "{}" : string.Join(" ", rendered);
    }

    private static string RenderFieldsObject(
        IReadOnlyList<HoconRawField> fields,
        string fieldIndent,
        string closeIndent
    )
    {
        if (fields.Count == 0)
        {
            return "{}";
        }

        var multiline = fields.Any(field =>
            field.LeadingComments.Count > 0
            || field.TrailingComment is not null
            || field.ValueText.Contains('\n', StringComparison.Ordinal)
        );
        if (!multiline)
        {
            return $"{{ {string.Join(", ", fields.Select(FormatField))} }}";
        }

        var lines = new List<string> { "{" };
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            foreach (var comment in field.LeadingComments)
            {
                lines.Add($"{fieldIndent}{comment.Trim()}");
            }

            var comma = i + 1 < fields.Count ? "," : "";
            var trailing =
                field.TrailingComment is { } commentText
                    ? $" {commentText.Trim()}"
                    : "";
            lines.Add($"{fieldIndent}{FormatField(field)}{comma}{trailing}");
        }

        lines.Add($"{closeIndent}}}");
        return string.Join("\n", lines);
    }

    private static string FormatField(HoconRawField field)
    {
        var key = string.Join(".", field.Key.Select(HoconConfig.FormatKey));
        return field.Operator switch
        {
            "=" => $"{key} = {field.ValueText}",
            ":" => $"{key}: {field.ValueText}",
            "+=" => $"{key} += {field.ValueText}",
            "{" => $"{key} {field.ValueText}",
            _ => $"{key} {field.Operator} {field.ValueText}",
        };
    }

    private static void EnsureSourcesPreserved(
        HoconRoot beforeRoot,
        HoconRoot afterRoot,
        SeikoConfig beforeConfig,
        SeikoConfig afterConfig,
        IReadOnlyList<ConfigLoader.RawSource> beforeRaw,
        IReadOnlyList<ConfigLoader.RawSource> afterRaw,
        HoconRawSourceMap beforeMap,
        HoconRawSourceMap afterMap,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, string> oldKeyById,
        IReadOnlyList<SourceConfig> desired
    )
    {
        var beforeRawById = new Dictionary<string, ConfigLoader.RawSource>(
            StringComparer.Ordinal
        );
        for (var i = 0; i < beforeConfig.Sources.Count && i < beforeRaw.Count; i++)
        {
            beforeRawById[beforeConfig.Sources[i].Id] = beforeRaw[i];
        }

        var afterRawById = new Dictionary<string, ConfigLoader.RawSource>(
            StringComparer.Ordinal
        );
        var afterKeyById = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < afterConfig.Sources.Count && i < afterRaw.Count; i++)
        {
            afterRawById[afterConfig.Sources[i].Id] = afterRaw[i];
            afterKeyById[afterConfig.Sources[i].Id] = afterRaw[i].Key;
        }

        if (beforeMap.WholeExpression is null && afterMap.WholeExpression is null)
        {
            if (beforeMap.IsObjectShape != afterMap.IsObjectShape)
            {
                throw UnsafeLayout("sources");
            }
        }

        if (beforeMap.WholeExpression is { } beforeExpression)
        {
            if (
                beforeExpression.Trim().Length > 0
                && afterMap.WholeExpression is { } afterExpression
                && !afterExpression.Contains(
                    beforeExpression.Trim(),
                    StringComparison.Ordinal
                )
            )
            {
                throw UnsafeLayout("sources");
            }
        }

        foreach (var source in desired)
        {
            if (!oldById.TryGetValue(source.Id, out var old))
            {
                continue;
            }

            if (
                beforeRawById.TryGetValue(old.Id, out var beforeFields)
                && afterRawById.TryGetValue(source.Id, out var afterFields)
                && !RawSourceFieldsEqual(beforeFields, afterFields)
            )
            {
                throw UnsafeLayout("sources");
            }

            if (!SourceCoreEqual(old, source))
            {
                continue;
            }

            var beforeKey = oldKeyById[old.Id];
            var afterKey = afterKeyById[source.Id];
            if (
                !beforeMap.Entries.TryGetValue(beforeKey, out var beforeEntry)
                || !afterMap.Entries.TryGetValue(afterKey, out var afterEntry)
            )
            {
                throw UnsafeLayout("sources");
            }

            if (
                beforeMap.IsObjectShape
                && !string.Equals(beforeEntry.Key, afterEntry.Key, StringComparison.Ordinal)
            )
            {
                throw UnsafeLayout("sources");
            }

            if (
                !string.Equals(
                    RawEntrySyntax(beforeEntry),
                    RawEntrySyntax(afterEntry),
                    StringComparison.Ordinal
                )
            )
            {
                throw UnsafeLayout("sources");
            }
        }

        var beforeTop = beforeRoot
            .AsEnumerable()
            .Where(pair =>
                !string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        var afterTop = afterRoot
            .AsEnumerable()
            .Where(pair =>
                !string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (beforeTop.Count != afterTop.Count)
        {
            throw UnsafeLayout("sources");
        }

        for (var i = 0; i < beforeTop.Count; i++)
        {
            if (
                !string.Equals(beforeTop[i].Key, afterTop[i].Key, StringComparison.Ordinal)
                || !HoconValuesEqual(beforeTop[i].Value.Value, afterTop[i].Value.Value)
            )
            {
                throw UnsafeLayout("sources");
            }
        }
    }

    private static bool RawSourceFieldsEqual(
        ConfigLoader.RawSource left,
        ConfigLoader.RawSource right
    )
    {
        var leftFields = left
            .Fields.Where(field =>
                !string.Equals(field.Key, "priority", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        var rightFields = right
            .Fields.Where(field =>
                !string.Equals(field.Key, "priority", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (leftFields.Count != rightFields.Count)
        {
            return false;
        }

        for (var i = 0; i < leftFields.Count; i++)
        {
            if (
                !string.Equals(leftFields[i].Key, rightFields[i].Key, StringComparison.Ordinal)
                || !HoconValuesEqual(leftFields[i].Value, rightFields[i].Value)
            )
            {
                return false;
            }
        }

        return true;
    }

    private static string RawEntrySyntax(HoconRawSourceEntry entry)
    {
        var lines = new List<string>();
        foreach (var part in entry.Parts)
        {
            if (part is HoconRawExpressionPart expression)
            {
                lines.Add("E:" + expression.RawText.Trim());
                continue;
            }

            if (part is not HoconRawFieldsPart fields)
            {
                continue;
            }

            foreach (var field in fields.Fields)
            {
                if (
                    field.Key.Count > 0
                    && string.Equals(field.Key[0], "priority", StringComparison.OrdinalIgnoreCase)
                )
                {
                    continue;
                }

                lines.Add(
                    "F:"
                        + string.Join(".", field.Key)
                        + "\u001e"
                        + field.Operator
                        + "\u001e"
                        + field.ValueText.Trim()
                );
            }
        }

        return string.Join("\n", lines);
    }

    private static bool HoconValuesEqual(HoconValue? left, HoconValue? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Type != right.Type)
        {
            return false;
        }

        if (left.Type == HoconType.Array && left.TryGetArray(out var leftItems)
            && right.TryGetArray(out var rightItems))
        {
            if (leftItems.Count != rightItems.Count)
            {
                return false;
            }

            for (var i = 0; i < leftItems.Count; i++)
            {
                if (!HoconValuesEqual(leftItems[i], rightItems[i]))
                {
                    return false;
                }
            }

            return true;
        }

        if (left.Type == HoconType.Object && left.TryGetObject(out var leftObject)
            && right.TryGetObject(out var rightObject))
        {
            var leftFields = leftObject.ToList();
            var rightFields = rightObject.ToList();
            if (leftFields.Count != rightFields.Count)
            {
                return false;
            }

            for (var i = 0; i < leftFields.Count; i++)
            {
                if (
                    !string.Equals(
                        leftFields[i].Key,
                        rightFields[i].Key,
                        StringComparison.Ordinal
                    )
                    || !HoconValuesEqual(
                        leftFields[i].Value.Value,
                        rightFields[i].Value.Value
                    )
                )
                {
                    return false;
                }
            }

            return true;
        }

        if (left.Type == HoconType.String && left.TryGetString(out var leftText)
            && right.TryGetString(out var rightText))
        {
            return string.Equals(leftText, rightText, StringComparison.Ordinal);
        }

        return string.Equals(left.Raw, right.Raw, StringComparison.Ordinal);
    }
}
