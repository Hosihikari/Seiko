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
        WriteConfig(config, edits, (after, _, _) =>
        {
            if (!SpecsEqual(specs, after.Sei))
            {
                throw UnsafeLayout(section);
            }

            if (!OriginsEqual(origins, after.Origin))
            {
                throw UnsafeLayout("origin");
            }
        });
    }

    public static void WriteSources(string root, IReadOnlyList<SourceConfig> sources)
    {
        var config = ReadConfig(root);
        var doc = config.Document;
        var rawMap = HoconSourceText.Read(doc, config.Parsed);
        var oldConfig = ConfigLoader.LoadParsed(
            config.Parsed,
            config.Path,
            requireSources: false,
            config.Document
        );
        var oldRawSources = ConfigLoader.ReadRawSources(config.Parsed, config.Document);
        var oldAligned = AlignRawSources(rawMap, oldConfig.Sources, oldRawSources);
        var oldById = new Dictionary<string, SourceConfig>(StringComparer.Ordinal);
        var rawById = new Dictionary<string, HoconRawSourceEntry?>(StringComparer.Ordinal);
        var oldKeyById = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < oldConfig.Sources.Count && i < oldRawSources.Count; i++)
        {
            var oldSource = oldConfig.Sources[i];
            oldById[oldSource.Id] = oldSource;
            oldKeyById[oldSource.Id] = oldRawSources[i].Key;
            rawById[oldSource.Id] = i < oldAligned.Effective.Count ? oldAligned.Effective[i] : null;
        }

        var substitutionPaths = HoconSourceText
            .SubstitutionPaths(doc)
            .Where(path =>
                path.Count > 0
                && rawMap.DeclarationSpellings.Contains(path[0], StringComparer.Ordinal)
            )
            .ToList();
        var referencedSpellings = substitutionPaths
            .Select(path => path[0])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var candidateSpellings = new List<string>();
        if (referencedSpellings.Count == 1)
        {
            candidateSpellings.Add(referencedSpellings[0]);
        }

        foreach (var spelling in rawMap.DeclarationSpellings)
        {
            if (!candidateSpellings.Contains(spelling, StringComparer.Ordinal))
            {
                candidateSpellings.Add(spelling);
            }
        }

        if (candidateSpellings.Count == 0)
        {
            candidateSpellings.Add(rawMap.DeclarationSpelling);
        }

        string? declarationSpelling = null;
        var objectShape = false;
        string? block = null;
        var failures = new List<string>();
        var mixedExpression =
            rawMap.WholeExpression is null && rawMap.Expressions.Count == 1
                ? rawMap.Expressions[0]
                : null;
        foreach (var spelling in candidateSpellings)
        {
            var shape = rawMap.DeclarationObjectShapes.TryGetValue(spelling, out var spellingShape)
                ? spellingShape
                : rawMap.IsObjectShape;
            if (mixedExpression?.IsObjectShape is { } expressionShape && shape != expressionShape)
            {
                failures.Add(
                    $"source container '{spelling}' does not match the referenced expression shape"
                );
                continue;
            }

            var candidate = BuildSourcesBlock(
                sources,
                oldConfig.Sources,
                oldById,
                rawById,
                oldKeyById,
                rawMap,
                spelling,
                oldAligned,
                shape
            );
            HoconDocument candidateDocument;
            try
            {
                candidateDocument = HoconText.ParseDocument(
                    RenderEdited(config, [new SectionEdit("sources", candidate)])
                );
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                failures.Add($"source container '{spelling}' produced invalid HOCON: {ex.Message}");
                continue;
            }

            IReadOnlyList<string>? changedPath = null;
            foreach (var path in substitutionPaths)
            {
                var before = HoconSourceText.ProbePath(doc, path);
                var after = HoconSourceText.ProbePath(candidateDocument, path);
                if (
                    before == HoconPathPresence.Unknown
                    || after == HoconPathPresence.Unknown
                    || before != after
                )
                {
                    changedPath = path;
                    break;
                }
            }

            if (changedPath is null)
            {
                declarationSpelling = spelling;
                objectShape = shape;
                block = candidate;
                break;
            }

            failures.Add(
                $"reference '{string.Join(".", changedPath)}' would change reachability under '{spelling}'"
            );
        }

        if (declarationSpelling is null || block is null)
        {
            if (referencedSpellings.Count > 1)
            {
                throw UnsafeLayout(
                    "sources",
                    $"declarations reference multiple source containers: {string.Join(", ", referencedSpellings.OrderBy(item => item, StringComparer.Ordinal))}"
                );
            }

            throw UnsafeLayout(
                "sources",
                failures.Count > 0
                    ? failures[0]
                    : "no source declaration layout preserves existing references"
            );
        }

        SectionEdit[] edits = [new("sources", block)];
        WriteConfig(config, edits, (after, afterRoot, afterDoc) =>
        {
            if (!SourcesEqual(sources, after.Sources))
            {
                throw UnsafeLayout(
                    "sources",
                    "reloaded sources do not match the requested sources"
                );
            }

            EnsureSourcesPreserved(
                config.Parsed,
                afterRoot,
                oldConfig,
                after,
                oldRawSources,
                ConfigLoader.ReadRawSources(afterRoot, afterDoc),
                rawMap,
                HoconSourceText.Read(afterDoc, afterRoot),
                oldById,
                sources,
                declarationSpelling,
                objectShape,
                doc,
                afterDoc
            );
        });
    }

    private static List<string> SourceOrderTokens(
        HoconRawSourceMap map,
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyList<ConfigLoader.RawSource> rawSources,
        HashSet<string> retainedIds
    )
    {
        var aligned = AlignRawSources(map, sources, rawSources);
        var idByEntry = new Dictionary<HoconRawSourceEntry, string>(
            ReferenceEqualityComparer.Instance
        );
        for (var index = 0; index < Math.Min(aligned.Effective.Count, sources.Count); index++)
        {
            if (aligned.Effective[index] is { } entry)
            {
                idByEntry[entry] = sources[index].Id;
            }
        }

        var tokens = new List<string>();
        foreach (
            var entry in map.Entries.Values.OrderBy(
                entry => entry.Key,
                Comparer<string>.Create(HoconConfig.CompareKeys)
            )
        )
        {
            if (entry.Unmaterialized)
            {
                tokens.Add("U:" + RawEntrySyntax(entry));
                continue;
            }

            if (idByEntry.TryGetValue(entry, out var sourceId) && retainedIds.Contains(sourceId))
            {
                tokens.Add("S:" + sourceId);
            }
        }

        return tokens;
    }

    private sealed record AlignedRawSources(
        List<HoconRawSourceEntry?> Effective,
        List<HoconRawSourceEntry> Unmaterialized,
        bool UsesPhysicalArrayOrder
    );

    private static bool IsArrayIndexKey(string key) => key.Length > 0 && key.All(char.IsAsciiDigit);

    private static AlignedRawSources AlignRawSources(
        HoconRawSourceMap map,
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyList<ConfigLoader.RawSource> rawSources
    )
    {
        if (map.WholeExpression is null && !map.IsObjectShape && map.ArrayEntries.Count > 0)
        {
            var materialized = map.ArrayEntries.Where(entry => !entry.Unmaterialized).ToList();
            if (materialized.Count == sources.Count)
            {
                var arrayOrderUnmaterialized = new List<HoconRawSourceEntry>();
                foreach (var entry in map.ArrayEntries.Concat(map.Entries.Values))
                {
                    if (
                        entry.Unmaterialized
                        && !materialized.Any(item => ReferenceEquals(item, entry))
                        && !arrayOrderUnmaterialized.Any(item => ReferenceEquals(item, entry))
                    )
                    {
                        arrayOrderUnmaterialized.Add(entry);
                    }
                }

                return new AlignedRawSources(
                    materialized.Cast<HoconRawSourceEntry?>().ToList(),
                    arrayOrderUnmaterialized,
                    true
                );
            }
        }

        var keyOrder = Comparer<string>.Create(HoconConfig.CompareKeys);
        var effectiveIndexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var effectiveNumericKeys = new List<string>();
        var count = Math.Min(sources.Count, rawSources.Count);
        for (var i = 0; i < count; i++)
        {
            var key = rawSources[i].Key;
            effectiveIndexByKey[key] = i;
            if (IsArrayIndexKey(key))
            {
                effectiveNumericKeys.Add(key);
            }
        }

        effectiveNumericKeys.Sort(keyOrder);
        var activeEntries = map
            .Entries.Values.Where(entry => !entry.Unmaterialized)
            .OrderBy(entry => entry.Key, keyOrder)
            .ToList();
        var activeNumericEntries = activeEntries
            .Where(entry => IsArrayIndexKey(entry.Key))
            .ToList();
        var effective = Enumerable.Repeat<HoconRawSourceEntry?>(null, sources.Count).ToList();
        var mappedEntries = new HashSet<HoconRawSourceEntry>(ReferenceEqualityComparer.Instance);
        for (var rank = 0; rank < activeNumericEntries.Count; rank++)
        {
            if (rank >= effectiveNumericKeys.Count)
            {
                break;
            }

            var entry = activeNumericEntries[rank];
            var sourceIndex = effectiveIndexByKey[effectiveNumericKeys[rank]];
            effective[sourceIndex] = entry;
            mappedEntries.Add(entry);
        }

        foreach (var entry in activeEntries.Where(entry => !IsArrayIndexKey(entry.Key)))
        {
            if (
                effectiveIndexByKey.TryGetValue(entry.Key, out var sourceIndex)
                && !mappedEntries.Contains(entry)
            )
            {
                effective[sourceIndex] = entry;
                mappedEntries.Add(entry);
            }
        }

        var unmaterialized = map
            .ArrayEntries.Concat(map.Entries.Values.OrderBy(entry => entry.Key, keyOrder))
            .Where(entry => entry.Unmaterialized)
            .Distinct<HoconRawSourceEntry>(ReferenceEqualityComparer.Instance)
            .ToList();
        return new AlignedRawSources(effective, unmaterialized, false);
    }

    public static void WriteRid(string root, string? rid)
    {
        var config = ReadConfig(root);
        var block = string.IsNullOrWhiteSpace(rid) ? null : $"rid = {HoconConfig.Quote(rid)}";
        var expected = string.IsNullOrWhiteSpace(rid) ? null : rid;
        SectionEdit[] edits = [new("rid", block)];
        WriteConfig(config, edits, (after, _, _) =>
        {
            if (!string.Equals(after.Rid, expected, StringComparison.Ordinal))
            {
                throw UnsafeLayout("rid");
            }
        });
    }

    private static ConfigText ReadConfig(string root)
    {
        var path = Path.Combine(root, "seiko.conf");
        if (!File.Exists(path))
        {
            throw new SeikoException($"missing {path}; run `sk init`", "config");
        }

        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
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
            throw new SeikoException($"cannot safely edit seiko.conf ({ex.Message})", "config", ex);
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
    private static string RenderEdited(ConfigText config, IReadOnlyList<SectionEdit> edits)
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
                    matches.Select(member =>
                        RemovalSpan(
                            original,
                            member.Key.Start,
                            TrailingCommentEnd(original, member)
                        )
                    )
                );
                continue;
            }

            var block = NormalizeNewlines(edit.Block)
                .Replace("\n", newline, StringComparison.Ordinal);
            replacements.Add(
                (
                    BlockStart(original, matches[0], edit.Block),
                    BlockIncludesTrailingComment(block, matches[0])
                        ? TrailingCommentEnd(original, matches[0])
                        : matches[0].Value.End,
                    block
                )
            );
            replacements.AddRange(
                matches
                    .Skip(1)
                    .Select(member =>
                        RemovalSpan(
                            original,
                            DeclarationStart(original, member),
                            BlockIncludesTrailingComment(block, member)
                                ? TrailingCommentEnd(original, member)
                                : member.Value.End
                        )
                    )
            );
        }

        if (appended.Count > 0)
        {
            var joined = string.Join(newline, appended);
            if (document.RootBraced)
            {
                var before = original[..document.RootClose];
                var lead = before.Length > 0 && !before.EndsWith('\n') ? newline : "";
                replacements.Add((document.RootClose, document.RootClose, lead + joined + newline));
            }
            else
            {
                var hadTrailingNewline = original.Length > 0 && original.EndsWith('\n');
                var tail = joined + (hadTrailingNewline ? newline : "");
                var insertion =
                    original.Length == 0 ? tail : (hadTrailingNewline ? "" : newline) + tail;
                replacements.Add((original.Length, original.Length, insertion));
            }
        }

        var normalized = new List<(int Start, int End, string Text)>();
        foreach (
            var replacement in replacements.OrderBy(item => item.Start).ThenBy(item => item.End)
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
                normalized[^1] = (last.Start, Math.Max(last.End, replacement.End), "");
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

            output = output[..replacement.Start] + replacement.Text + output[replacement.End..];
        }

        return output;
    }

    private static (int Start, int End, string Text) RemovalSpan(string text, int start, int end)
    {
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var lineEnd = text.IndexOf('\n', end);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        if (text[lineStart..start].Trim().Length == 0 && text[end..lineEnd].Trim().Length == 0)
        {
            if (lineStart > 0)
            {
                var cut = lineStart - 1;
                if (cut > 0 && text[cut] == '\n' && text[cut - 1] == '\r')
                {
                    cut--;
                }

                var contentEnd = lineEnd;
                if (
                    contentEnd < text.Length
                    && contentEnd > cut
                    && text[contentEnd] == '\n'
                    && text[contentEnd - 1] == '\r'
                )
                {
                    contentEnd--;
                }

                return (cut, contentEnd, "");
            }

            start = lineStart;
            end = lineEnd < text.Length ? lineEnd + 1 : lineEnd;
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
            throw new SeikoException($"cannot safely edit seiko.conf ({ex.Message})", "config", ex);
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
                    throw UnsafeLayout(edit.Name, $"declaration '{edit.Name}' was not removed");
                }

                continue;
            }

            if (
                actual.Count == 0
                || !string.Equals(
                    NormalizeNewlines(
                        edited[
                            BlockStart(edited, actual[0], edit.Block)..actual[^1].Value.End
                        ]
                    ),
                    NormalizeNewlines(edit.Block),
                    StringComparison.Ordinal
                )
            )
            {
                throw UnsafeLayout(
                    edit.Name,
                    $"declaration '{edit.Name}' was not written as expected"
                );
            }
        }

        // Every unedited declaration must still have exactly the same raw
        // source. Its evaluated value may legitimately follow an edited field
        // (for example `meta = ${rid}` when `rid` changes).
        var beforeRaw = beforeDoc
            .Members.Where(member =>
                !editNames.Contains(member.Key.Segments[0], StringComparer.OrdinalIgnoreCase)
            )
            .Select(member => DeclarationRaw(config.Original, member))
            .ToList();
        var afterRaw = afterDoc
            .Members.Where(member =>
                !editNames.Contains(member.Key.Segments[0], StringComparer.OrdinalIgnoreCase)
            )
            .Select(member => DeclarationRaw(edited, member))
            .ToList();
        if (!beforeRaw.SequenceEqual(afterRaw))
        {
            throw UnsafeLayout(editNames[0], "an unedited top-level declaration changed");
        }

        SeikoConfig reloaded;
        try
        {
            reloaded = ConfigLoader.LoadParsed(
                after,
                config.Path,
                requireSources: false,
                afterDoc
            );
        }
        catch (Exception ex)
        {
            throw SeikoException.FromParts(
                $"cannot safely edit {editNames[0]} in seiko.conf ({SeikoException.RawMessageOf(ex)})",
                $"cannot safely edit {editNames[0]} in seiko.conf ({SeikoException.DisplayMessage(ex)})",
                "config",
                ex
            );
        }

        verify(reloaded, after, afterDoc);
    }

    private static string DeclarationRaw(string text, HoconMember member) =>
        text[member.Key.Start..member.Value.End];

    private static int DeclarationStart(string text, HoconMember member)
    {
        var start = member.Key.Start;
        foreach (var comment in member.LeadingComments.AsEnumerable().Reverse())
        {
            var trimmed = comment.Trim();
            if (trimmed.Length == 0 || start <= 0)
            {
                continue;
            }

            var index = text.LastIndexOf(
                trimmed,
                start - 1,
                start,
                StringComparison.Ordinal
            );
            if (index >= 0)
            {
                start = index;
            }
        }

        return start;
    }

    private static int BlockStart(string text, HoconMember member, string block)
    {
        if (member.LeadingComments.Count == 0)
        {
            return member.Key.Start;
        }

        var blockLines = NormalizeNewlines(block).Split('\n');
        for (var i = 0; i < member.LeadingComments.Count; i++)
        {
            if (
                i >= blockLines.Length
                || !string.Equals(
                    blockLines[i].Trim(),
                    member.LeadingComments[i].Trim(),
                    StringComparison.Ordinal
                )
            )
            {
                return BlockContainsLeadingComments(blockLines, member.LeadingComments)
                    ? DeclarationStart(text, member)
                    : member.Key.Start;
            }
        }

        return DeclarationStart(text, member);
    }

    private static bool BlockIncludesTrailingComment(string block, HoconMember member) =>
        member.TrailingComment is { } comment
        && block.Contains(comment.Trim(), StringComparison.Ordinal);

    private static int TrailingCommentEnd(string text, HoconMember member)
    {
        if (member.TrailingComment is not { } comment)
        {
            return member.Value.End;
        }

        var lineEnd = text.IndexOf('\n', member.Value.End);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        var trimmed = comment.Trim();
        var start = text.IndexOf(
            trimmed,
            member.Value.End,
            lineEnd - member.Value.End,
            StringComparison.Ordinal
        );
        return start < 0 ? member.Value.End : start + trimmed.Length;
    }

    private static bool BlockContainsLeadingComments(
        IReadOnlyList<string> blockLines,
        IReadOnlyList<string> leadingComments
    )
    {
        var line = 0;
        foreach (var comment in leadingComments)
        {
            var expected = comment.Trim();
            var found = false;
            for (; line < blockLines.Count; line++)
            {
                if (
                    string.Equals(
                        blockLines[line].Trim(),
                        expected,
                        StringComparison.Ordinal
                    )
                )
                {
                    line++;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static SeikoException UnsafeLayout(string key, string? detail = null) =>
        new(
            string.IsNullOrEmpty(detail)
                ? $"cannot safely edit {key} in seiko.conf"
                : $"cannot safely edit {key} in seiko.conf: {detail}",
            "config"
        );

    internal static AsyncLocal<Action?> BeforeConfigTempWriteForTests { get; } = new();
    internal static AsyncLocal<Action?> BeforeConfigReplaceForTests { get; } = new();

    private static void WriteText(string path, string output, bool hasBom)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            BeforeConfigTempWriteForTests.Value?.Invoke();
            File.WriteAllText(
                temp,
                output,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasBom)
            );
            BeforeConfigReplaceForTests.Value?.Invoke();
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
        var index = SourceUrls.IsHttp(source.Index) ? source.Index.Trim() : source.Index;
        var mirrors = source.Mirrors is { Count: > 0 }
            ? source.Mirrors.Select(mirror => mirror.Trim()).ToList()
            : null;
        var hosts = new List<string>();
        foreach (var host in source.TokenHosts ?? [])
        {
            var trimmed = host.Trim();
            if (trimmed.Length > 0 && !hosts.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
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
                || !string.Equals(expected[i].Version, actual[i].Version, StringComparison.Ordinal)
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool OriginsEqual(IReadOnlyList<OriginSpec> expected, List<OriginSpec> actual)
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
        string declarationName,
        AlignedRawSources aligned,
        bool objectShape
    )
    {
        var declaration = HoconConfig.FormatKey(declarationName);
        if (sources.Count == 0 && aligned.Unmaterialized.Count == 0)
        {
            return $"{declaration} = []";
        }

        if (
            TryBuildWholeExpressionBlock(
                sources,
                oldSources,
                oldById,
                rawById,
                rawMap,
                declaration,
                objectShape
            ) is
            { } whole
        )
        {
            return whole;
        }

        if (
            TryBuildPreservedDeclarations(
                sources,
                oldById,
                rawById,
                rawMap,
                out var preservedBlock
            )
        )
        {
            return preservedBlock;
        }

        if (rawMap.Expressions.Count > 0)
        {
            return BuildMixedExpressionBlock(
                sources,
                oldSources,
                oldById,
                rawById,
                rawMap,
                declaration
            );
        }

        if (objectShape)
        {
            return BuildObjectSourcesBlock(
                sources,
                oldById,
                rawById,
                oldKeyById,
                rawMap,
                aligned.Unmaterialized,
                declaration
            );
        }

        return BuildArraySourcesBlock(sources, oldById, rawById, rawMap, aligned, declaration);
    }

    private static string? TryBuildWholeExpressionBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyList<SourceConfig> oldSources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        HoconRawSourceMap rawMap,
        string declaration,
        bool objectShape
    )
    {
        if (rawMap.WholeExpression is not { } expression)
        {
            return null;
        }

        var oldIds = oldById.Keys.ToHashSet(StringComparer.Ordinal);
        var removed = new List<(string Id, string Key)>();
        foreach (var oldSource in oldSources)
        {
            if (
                sources.Any(source =>
                    string.Equals(source.Id, oldSource.Id, StringComparison.Ordinal)
                )
            )
            {
                continue;
            }

            if (!rawById.TryGetValue(oldSource.Id, out var rawEntry) || rawEntry is null)
            {
                throw UnsafeLayout(
                    "sources",
                    $"source '{oldSource.Id}' has no matching raw declaration"
                );
            }

            removed.Add((oldSource.Id, rawEntry.Key));
        }

        if (
            oldSources.Any(oldSource =>
                sources.Any(source =>
                    string.Equals(source.Id, oldSource.Id, StringComparison.Ordinal)
                )
                && !sources.Any(source =>
                    string.Equals(source.Id, oldSource.Id, StringComparison.Ordinal)
                    && SourceCoreEqual(oldSource, source)
                )
            )
        )
        {
            return null;
        }

        if (removed.Count > 0)
        {
            if (
                !HoconSourceText.TryRemoveSourcesFromWholeExpression(
                    expression,
                    removed,
                    objectShape,
                    rawMap.Document,
                    out var rewritten,
                    out var reason
                )
            )
            {
                throw UnsafeLayout(
                    "sources",
                    reason ?? "whole source expression cannot be edited safely"
                );
            }

            expression = rewritten;
        }

        var retainedOld = oldSources
            .Where(oldSource =>
                sources.Any(source =>
                    string.Equals(source.Id, oldSource.Id, StringComparison.Ordinal)
                )
            )
            .ToList();
        var nextPosition = 0;
        foreach (var oldSource in retainedOld)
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

        var added = sources.Where(source => !oldIds.Contains(source.Id)).ToList();
        if (added.Count == 0)
        {
            return $"{declaration} = {expression}";
        }

        if (objectShape)
        {
            if (
                HoconSourceText.HasTopLevelOptionalSubstitution(
                    expression,
                    rawMap.Document
                )
            )
            {
                throw UnsafeLayout(
                    "sources",
                    "whole optional source expression cannot accept new sources safely"
                );
            }

            var used = new HashSet<string>(
                rawMap.WholeObjectKeys,
                StringComparer.OrdinalIgnoreCase
            );
            var previousKey = rawMap
                .WholeObjectKeys.OrderBy(
                    key => key,
                    Comparer<string>.Create(HoconConfig.CompareKeys)
                )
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
        if (
            !HoconSourceText.TryAppendArrayItemsToWholeExpression(
                expression,
                items,
                rawMap.Document,
                out var insertedExpression,
                out var appendReason
            )
        )
        {
            throw UnsafeLayout(
                "sources",
                appendReason ?? "whole source expression cannot be extended safely"
            );
        }

        return $"{declaration} = {insertedExpression}";
    }

    private static string BuildMixedExpressionBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyList<SourceConfig> oldSources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        HoconRawSourceMap rawMap,
        string declaration
    )
    {
        if (rawMap.Expressions.Count != 1)
        {
            throw UnsafeLayout(
                "sources",
                "multiple source expression declarations cannot be edited safely"
            );
        }

        var expression = rawMap.Expressions[0];
        if (
            expression.IsObjectShape is not { } expressionShape
            || !HoconSourceText.TryGetWholeSubstitution(expression.RawText, out _)
            || HoconSourceText.IsPureOptionalSubstitution(expression.RawText)
        )
        {
            throw UnsafeLayout("sources", "mixed source expression cannot be preserved safely");
        }

        var expressionText = expression.RawText.Trim();
        var expressionKeys = expression.Keys;
        var desiredIds = sources.Select(source => source.Id).ToHashSet(StringComparer.Ordinal);
        if (expressionShape)
        {
            var delta = new List<string>();
            var deltaKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(
                rawMap.Entries.Keys.Concat(expressionKeys),
                StringComparer.OrdinalIgnoreCase
            );
            var previousKey = used.OrderBy(
                    key => key,
                    Comparer<string>.Create(HoconConfig.CompareKeys)
                )
                .LastOrDefault();
            foreach (var oldSource in oldSources)
            {
                if (desiredIds.Contains(oldSource.Id))
                {
                    continue;
                }

                if (
                    rawById.TryGetValue(oldSource.Id, out var removedRaw)
                    && removedRaw is not null
                    && expressionKeys.Contains(removedRaw.Key)
                )
                {
                    delta.Add($"{HoconConfig.FormatKey(removedRaw.Key)} = null");
                    deltaKeys.Add(removedRaw.Key);
                }
            }

            foreach (var source in sources)
            {
                oldById.TryGetValue(source.Id, out var old);
                rawById.TryGetValue(source.Id, out var raw);
                var fromExpression = raw is not null && expressionKeys.Contains(raw.Key);
                var literal =
                    raw is not null
                    && rawMap.LiteralEntries.TryGetValue(raw.Key, out var literalEntry)
                        ? literalEntry
                        : null;
                if (fromExpression)
                {
                    if (old is not null && SourceCoreEqual(old, source))
                    {
                        if (literal is not null && deltaKeys.Add(literal.Key))
                        {
                            var literalValue = RenderParts(
                                FilterRetiredFields(literal.Parts),
                                "    ",
                                "  "
                            );
                            delta.Add($"{HoconConfig.FormatKey(literal.Key)} = {literalValue}");
                        }

                        continue;
                    }

                    var sourceEntry = literal ?? raw!;
                    var parts = RenderEntryParts(sourceEntry, old, source);
                    var value = RenderParts(parts, "    ", "  ");
                    deltaKeys.Add(sourceEntry.Key);
                    delta.Add($"{HoconConfig.FormatKey(sourceEntry.Key)} = {value}");
                    continue;
                }

                if (raw is not null && old is not null)
                {
                    var parts = RenderEntryParts(raw, old, source);
                    var value = RenderParts(parts, "    ", "  ");
                    var trailing = raw.TrailingComment is { } trailingText
                        ? $" {trailingText.Trim()}"
                        : "";
                    delta.Add($"{HoconConfig.FormatKey(raw.Key)} = {value}{trailing}");
                    deltaKeys.Add(raw.Key);
                    used.Add(raw.Key);
                    if (previousKey is null || HoconConfig.CompareKeys(raw.Key, previousKey) > 0)
                    {
                        previousKey = raw.Key;
                    }

                    continue;
                }

                var key = UniqueObjectKey(source.Id, used, previousKey);
                if (previousKey is null || HoconConfig.CompareKeys(key, previousKey) > 0)
                {
                    previousKey = key;
                }

                var newValue = RenderFieldsObject(NewFields(source), "    ", "  ");
                delta.Add($"{HoconConfig.FormatKey(key)} = {newValue}");
                deltaKeys.Add(key);
            }

            foreach (var entry in rawMap.LiteralEntries.Values)
            {
                if (!entry.Unmaterialized || !deltaKeys.Add(entry.Key))
                {
                    continue;
                }

                var value = RenderParts(FilterRetiredFields(entry.Parts), "    ", "  ");
                delta.Add($"{HoconConfig.FormatKey(entry.Key)} = {value}");
            }

            if (delta.Count == 0)
            {
                return $"{declaration} = {expressionText}";
            }

            return $"{declaration} = {expressionText} {{ {string.Join(", ", delta)} }}";
        }

        var items = new List<string>();
        var desiredById = sources.ToDictionary(source => source.Id, StringComparer.Ordinal);
        var sourceByRawKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var oldSource in oldSources)
        {
            if (rawById.TryGetValue(oldSource.Id, out var oldRaw) && oldRaw is not null)
            {
                sourceByRawKey[oldRaw.Key] = oldSource.Id;
            }
        }

        var literalObjectEntries = rawMap
            .LiteralEntries.Values.Where(entry => !entry.FromArray)
            .OrderBy(entry => entry.Key, Comparer<string>.Create(HoconConfig.CompareKeys))
            .ToList();
        var emittedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in literalObjectEntries)
        {
            if (entry.Unmaterialized)
            {
                items.Add(RenderParts(FilterRetiredFields(entry.Parts), "    ", "  "));
                continue;
            }

            if (
                !sourceByRawKey.TryGetValue(entry.Key, out var sourceId)
                || !desiredById.TryGetValue(sourceId, out var source)
                || !emittedIds.Add(sourceId)
            )
            {
                continue;
            }

            oldById.TryGetValue(sourceId, out var old);
            var parts = RenderEntryParts(entry, old, source);
            var value = RenderParts(parts, "    ", "  ");
            var trailing = entry.TrailingComment is { } trailingText
                ? $" {trailingText.Trim()}"
                : "";
            items.Add($"{value}{trailing}");
        }

        foreach (var source in sources)
        {
            if (oldById.ContainsKey(source.Id) || !emittedIds.Add(source.Id))
            {
                continue;
            }

            items.Add(RenderFieldsObject(NewFields(source), "    ", "  "));
        }

        if (items.Count == 0)
        {
            return $"{declaration} = {expressionText}";
        }

        return $"{declaration} = {expressionText} [{string.Join(", ", items)}]";
    }

    private static bool TryBuildPreservedDeclarations(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        HoconRawSourceMap rawMap,
        out string block
    )
    {
        block = "";
        if (rawMap.Declarations is not { Count: > 0 } declarations)
        {
            return false;
        }

        if (declarations.Count(declaration => declaration.FromArray) > 1)
        {
            return false;
        }

        var duplicateEntry = declarations.Any(declaration =>
            declaration.Entries.GroupBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1)
        );
        var multipleDeclarationsWithOptional =
            declarations.Count > 1
            && declarations.Any(declaration =>
                declaration.Entries.Any(entry =>
                    entry.Unmaterialized
                    || HoconSourceText.IsOptionalOnlyParts(entry.Parts)
                )
            );
        var mixedExpressionContainers =
            declarations.Any(declaration => declaration.IsExpression)
            && declarations.Any(declaration => !declaration.IsExpression);
        if (!duplicateEntry && !multipleDeclarationsWithOptional && !mixedExpressionContainers)
        {
            return false;
        }

        var oldIdByRawKey = BuildOldIdByRawKey(rawById);

        var desiredById = sources.ToDictionary(source => source.Id, StringComparer.Ordinal);
        var expressionTextByIndex = new Dictionary<int, string>();
        for (var declarationIndex = 0; declarationIndex < declarations.Count; declarationIndex++)
        {
            var declaration = declarations[declarationIndex];
            if (!declaration.IsExpression)
            {
                continue;
            }

            var expressionText = declaration.ExpressionText!;
            if (
                declaration.ExpressionObjectShape == false
                && !HoconSourceText.TryGetWholeSubstitution(expressionText, out _)
            )
            {
                return false;
            }

            var removed = new List<(string Id, string Key)>();
            foreach (var occurrence in declaration.Entries)
            {
                if (
                    occurrence.Unmaterialized
                    || !oldIdByRawKey.TryGetValue(occurrence.Key, out var sourceId)
                )
                {
                    continue;
                }

                if (!desiredById.TryGetValue(sourceId, out var desired))
                {
                    removed.Add((sourceId, occurrence.Key));
                    continue;
                }

                if (
                    !oldById.TryGetValue(sourceId, out var old)
                    || !SourceCoreEqual(old, desired)
                )
                {
                    return false;
                }
            }

            if (removed.Count > 0)
            {
                if (
                    !HoconSourceText.TryRemoveSourcesFromWholeExpression(
                        expressionText,
                        removed,
                        declaration.ExpressionObjectShape ?? rawMap.IsObjectShape,
                        rawMap.Document,
                        out var rewritten,
                        out var reason
                    )
                )
                {
                    throw UnsafeLayout(
                        "sources",
                        reason ?? "source expression cannot be edited safely"
                    );
                }

                expressionText = rewritten;
            }

            expressionTextByIndex[declarationIndex] = expressionText;
        }

        var additions = sources.Where(source => !oldById.ContainsKey(source.Id)).ToList();
        var targetIndex = -1;
        if (additions.Count > 0)
        {
            targetIndex = FindLastDeclaration(declarations, declaration =>
                !declaration.IsExpression && !declaration.FromArray && !declaration.Dotted
            );
            if (targetIndex < 0)
            {
                targetIndex = FindLastDeclaration(declarations, declaration =>
                    declaration.IsExpression && declaration.ExpressionObjectShape == true
                );
            }

            if (targetIndex < 0)
            {
                targetIndex = FindLastDeclaration(declarations, declaration =>
                    !declaration.IsExpression && declaration.FromArray
                );
            }

            if (targetIndex < 0)
            {
                targetIndex = FindLastDeclaration(declarations, declaration =>
                    declaration.Dotted
                );
            }

            if (targetIndex < 0)
            {
                targetIndex = declarations.Count - 1;
            }

            if (
                additions.Count > 0
                && declarations.Any(declaration =>
                    declaration.IsExpression
                    && HoconSourceText.HasTopLevelOptionalSubstitution(
                        declaration.ExpressionText!,
                        rawMap.Document
                    )
                )
            )
            {
                throw UnsafeLayout(
                    "sources",
                    "source expression declaration cannot accept new sources safely"
                );
            }
        }

        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in rawMap.Entries.Keys)
        {
            usedKeys.Add(key);
        }

        foreach (var declaration in declarations)
        {
            foreach (var entry in declaration.Entries)
            {
                usedKeys.Add(entry.Key);
            }
        }

        var previousKey = usedKeys
            .OrderBy(key => key, Comparer<string>.Create(HoconConfig.CompareKeys))
            .LastOrDefault();
        var newObjectEntries = new List<
            (string Key, SourceConfig Source, HoconRawDeclarationEntry Entry)
        >();
        var newExpressionEntries = new List<(string Key, SourceConfig Source)>();
        var newArrayEntries = new List<SourceConfig>();
        var newDottedEntries = new List<(string Key, SourceConfig Source)>();
        foreach (var source in additions)
        {
            string key;
            if (targetIndex >= 0 && declarations[targetIndex].FromArray)
            {
                key = "0";
                newArrayEntries.Add(source);
            }
            else
            {
                key = UniqueObjectKey(source.Id, usedKeys, previousKey);
                previousKey = key;
                if (targetIndex >= 0 && declarations[targetIndex].Dotted)
                {
                    newDottedEntries.Add((key, source));
                }
                else if (targetIndex >= 0 && declarations[targetIndex].IsExpression)
                {
                    newExpressionEntries.Add((key, source));
                }
                else
                {
                    newObjectEntries.Add(
                        (
                            key,
                            source,
                            new HoconRawDeclarationEntry(
                                key,
                                [new HoconRawFieldsPart(NewFields(source))],
                                [],
                                null
                            )
                        )
                    );
                }
            }
        }

        var lines = new List<string>();
        for (var declarationIndex = 0; declarationIndex < declarations.Count; declarationIndex++)
        {
            var declaration = declarations[declarationIndex];
            if (declaration.IsExpression)
            {
                var expressionText = expressionTextByIndex[declarationIndex];
                if (
                    declarationIndex == targetIndex
                    && newExpressionEntries.Count > 0
                )
                {
                    var entries = newExpressionEntries
                        .Select(addition =>
                            $"{HoconConfig.FormatKey(addition.Key)} = {RenderFieldsObject(NewFields(addition.Source), "    ", "  ")}"
                        )
                        .ToList();
                    expressionText += $" {{ {string.Join(", ", entries)} }}";
                }

                lines.Add(
                    $"{HoconConfig.FormatKey(declaration.Spelling)} = {expressionText}"
                );
                continue;
            }

            var renderedEntries = new List<
                (string Key, string Value, string? Trailing, IReadOnlyList<string> Leading)
            >();
            foreach (var occurrence in declaration.Entries)
            {
                SourceConfig? source = null;
                SourceConfig? old = null;
                if (!occurrence.Unmaterialized)
                {
                    if (oldIdByRawKey.TryGetValue(occurrence.Key, out var sourceId))
                    {
                        if (!desiredById.TryGetValue(sourceId, out source))
                        {
                            continue;
                        }

                        oldById.TryGetValue(sourceId, out old);
                    }
                }

                var parts =
                    source is null
                        ? FilterRetiredFields(occurrence.Parts)
                        : RenderEntryParts(
                            EntryForOccurrence(occurrence),
                            old,
                            source
                        );
                var value = RenderParts(parts, "    ", "  ");
                renderedEntries.Add(
                    (
                        occurrence.Key,
                        value,
                        occurrence.TrailingComment,
                        occurrence.LeadingComments
                    )
                );
            }

            if (declarationIndex == targetIndex)
            {
                foreach (var addition in newObjectEntries)
                {
                    var value = RenderParts(addition.Entry.Parts, "    ", "  ");
                    renderedEntries.Add(
                        (addition.Key, value, addition.Entry.TrailingComment, addition.Entry.LeadingComments)
                    );
                }

                foreach (var addition in newArrayEntries)
                {
                    renderedEntries.Add(
                        (
                            "0",
                            RenderParts(
                                [new HoconRawFieldsPart(NewFields(addition))],
                                "    ",
                                "  "
                            ),
                            null,
                            Array.Empty<string>()
                        )
                    );
                }
            }

            if (declaration.Dotted)
            {
                foreach (var (key, value, trailing, leading) in renderedEntries)
                {
                    foreach (var comment in leading)
                    {
                        lines.Add(comment.Trim());
                    }

                    var trailingText = trailing is null ? "" : $" {trailing.Trim()}";
                    lines.Add(
                        $"{HoconConfig.FormatKey(declaration.Spelling)}.{HoconConfig.FormatKey(key)} = {value}{trailingText}"
                    );
                }

                if (declarationIndex == targetIndex)
                {
                    foreach (var (key, source) in newDottedEntries)
                    {
                        var value = RenderParts(
                            [new HoconRawFieldsPart(NewFields(source))],
                            "    ",
                            "  "
                        );
                        lines.Add(
                            $"{HoconConfig.FormatKey(declaration.Spelling)}.{HoconConfig.FormatKey(key)} = {value}"
                        );
                    }
                }

                continue;
            }

            lines.Add(
                declaration.FromArray
                    ? $"{HoconConfig.FormatKey(declaration.Spelling)} = ["
                    : $"{HoconConfig.FormatKey(declaration.Spelling)} = {{"
            );
            for (var entryIndex = 0; entryIndex < renderedEntries.Count; entryIndex++)
            {
                var (key, value, trailing, leading) = renderedEntries[entryIndex];
                foreach (var comment in leading)
                {
                    lines.Add($"  {comment.Trim()}");
                }

                var trailingText = trailing is null ? "" : $" {trailing.Trim()}";
                if (declaration.FromArray)
                {
                    lines.Add($"  {value},{trailingText}");
                    continue;
                }

                var comma = entryIndex + 1 < renderedEntries.Count ? "," : "";
                lines.Add(
                    $"  {HoconConfig.FormatKey(key)} = {value}{comma}{trailingText}"
                );
            }

            foreach (var comment in declaration.TrailingComments)
            {
                lines.Add($"  {comment.Trim()}");
            }

            lines.Add(declaration.FromArray ? "]" : "}");
        }

        block = string.Join("\n", lines);
        return true;
    }

    private static int FindLastDeclaration(
        IReadOnlyList<HoconRawDeclaration> declarations,
        Func<HoconRawDeclaration, bool> predicate
    )
    {
        for (var i = declarations.Count - 1; i >= 0; i--)
        {
            if (predicate(declarations[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static HoconRawSourceEntry EntryForOccurrence(HoconRawDeclarationEntry occurrence)
    {
        var entry = new HoconRawSourceEntry(occurrence.Key);
        entry.Parts.AddRange(occurrence.Parts);
        entry.LeadingComments.AddRange(occurrence.LeadingComments);
        entry.TrailingComment = occurrence.TrailingComment;
        return entry;
    }

    private static Dictionary<string, string> BuildOldIdByRawKey(
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById
    )
    {
        var oldIdByRawKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in rawById)
        {
            if (pair.Value is not null)
            {
                oldIdByRawKey[pair.Value.Key] = pair.Key;
            }
        }

        return oldIdByRawKey;
    }

    private static string BuildArraySourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        HoconRawSourceMap rawMap,
        AlignedRawSources aligned,
        string declaration
    )
    {
        var desiredById = sources.ToDictionary(source => source.Id, StringComparer.Ordinal);
        var oldIdByRawKey = BuildOldIdByRawKey(rawById);
        var tokens = new List<(SourceConfig? Source, HoconRawSourceEntry? Raw)>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var tokenRaws = new HashSet<HoconRawSourceEntry>(
            ReferenceEqualityComparer.Instance
        );
        var arrayRaws = new HashSet<HoconRawSourceEntry>(
            rawMap.ArrayEntries,
            ReferenceEqualityComparer.Instance
        );
        void AddToken(SourceConfig? source, HoconRawSourceEntry? raw)
        {
            tokens.Add((source, raw));
            if (raw is not null)
            {
                tokenRaws.Add(raw);
            }
        }

        if (aligned.UsesPhysicalArrayOrder)
        {
            foreach (var raw in rawMap.ArrayEntries)
            {
                if (raw.Unmaterialized)
                {
                    AddToken(null, raw);
                    continue;
                }

                if (
                    !oldIdByRawKey.TryGetValue(raw.Key, out var sourceId)
                    || !desiredById.TryGetValue(sourceId, out var source)
                    || !emitted.Add(sourceId)
                )
                {
                    continue;
                }

                AddToken(source, raw);
            }

            foreach (var raw in aligned.Unmaterialized)
            {
                if (
                    raw.Unmaterialized
                    && !arrayRaws.Contains(raw)
                    && !tokenRaws.Contains(raw)
                )
                {
                    AddToken(null, raw);
                }
            }
        }
        else
        {
            foreach (
                var entry in rawMap.Entries.Values.OrderBy(
                    entry => entry.Key,
                    Comparer<string>.Create(HoconConfig.CompareKeys)
                )
            )
            {
                if (entry.Unmaterialized)
                {
                    if (!tokenRaws.Contains(entry))
                    {
                        AddToken(null, entry);
                    }

                    continue;
                }

                if (
                    !oldIdByRawKey.TryGetValue(entry.Key, out var sourceId)
                    || !desiredById.TryGetValue(sourceId, out var source)
                    || !emitted.Add(sourceId)
                )
                {
                    continue;
                }

                AddToken(source, entry);
            }

            foreach (var raw in aligned.Unmaterialized)
            {
                if (raw.Unmaterialized && !tokenRaws.Contains(raw))
                {
                    AddToken(null, raw);
                }
            }
        }

        foreach (var source in sources)
        {
            if (!emitted.Add(source.Id))
            {
                continue;
            }

            rawById.TryGetValue(source.Id, out var raw);
            AddToken(source, raw);
        }

        var detached = new List<(string Spelling, HoconRawSourceEntry Raw)>();
        var arrayTokens = new List<(SourceConfig? Source, HoconRawSourceEntry? Raw)>();
        foreach (var token in tokens)
        {
            if (
                token.Source is null
                && token.Raw is not null
                && DetachedObjectSpelling(rawMap, token.Raw) is { } spelling
            )
            {
                detached.Add((spelling, token.Raw));
            }
            else
            {
                arrayTokens.Add(token);
            }
        }

        if (detached.Count > 0)
        {
            return BuildMixedArrayObjectBlock(
                sources,
                oldById,
                rawMap,
                tokens,
                detached[0].Spelling,
                declaration
            );
        }

        var lines = new List<string> { $"{declaration} = [" };
        foreach (var (source, raw) in arrayTokens)
        {
            if (source is null)
            {
                if (raw is null)
                {
                    continue;
                }

                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }

                var rawValue = RenderParts(raw.Parts, "    ", "  ");
                var rawTrailing = raw.TrailingComment is { } rawTrailingText
                    ? $" {rawTrailingText.Trim()}"
                    : "";
                lines.Add($"  {rawValue},{rawTrailing}");
                continue;
            }

            oldById.TryGetValue(source.Id, out var old);
            if (raw is not null)
            {
                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }
            }

            var parts = RenderEntryParts(raw, old, source);
            var value = RenderParts(parts, "    ", "  ");
            var trailing = raw?.TrailingComment is { } trailingText
                ? $" {trailingText.Trim()}"
                : "";
            lines.Add($"  {value},{trailing}");
        }

        foreach (var comment in rawMap.TrailingComments)
        {
            lines.Add($"  {comment.Trim()}");
        }

        lines.Add("]");
        return string.Join("\n", lines);
    }

    private static string BuildMixedArrayObjectBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        HoconRawSourceMap rawMap,
        IReadOnlyList<(SourceConfig? Source, HoconRawSourceEntry? Raw)> tokens,
        string objectSpelling,
        string declaration
    )
    {
        var arrayTokens = new List<(SourceConfig? Source, HoconRawSourceEntry? Raw)>();
        var objectTokens = new List<(SourceConfig? Source, HoconRawSourceEntry? Raw)>();
        foreach (var token in tokens)
        {
            if (ObjectSpelled(rawMap, token.Raw))
            {
                objectTokens.Add(token);
            }
            else
            {
                arrayTokens.Add(token);
            }
        }

        var lines = new List<string> { $"{declaration} = [" };
        foreach (var (source, raw) in arrayTokens)
        {
            if (source is null)
            {
                if (raw is null)
                {
                    continue;
                }

                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }

                var rawValue = RenderParts(raw.Parts, "    ", "  ");
                var rawTrailing = raw.TrailingComment is { } rawTrailingText
                    ? $" {rawTrailingText.Trim()}"
                    : "";
                lines.Add($"  {rawValue},{rawTrailing}");
                continue;
            }

            oldById.TryGetValue(source.Id, out var old);
            if (raw is not null)
            {
                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }
            }

            var parts = RenderEntryParts(raw, old, source);
            var value = RenderParts(parts, "    ", "  ");
            var trailing = raw?.TrailingComment is { } trailingText
                ? $" {trailingText.Trim()}"
                : "";
            lines.Add($"  {value},{trailing}");
        }

        lines.Add("]");

        var used = new HashSet<string>(rawMap.Entries.Keys, StringComparer.OrdinalIgnoreCase);
        var compare = Comparer<string>.Create(HoconConfig.CompareKeys);
        var previousKey = objectTokens
            .Where(token => token.Raw is not null)
            .Select(token => token.Raw!.Key)
            .OrderBy(key => key, compare)
            .LastOrDefault();
        var keys = new List<(string Key, SourceConfig? Source, HoconRawSourceEntry? Raw)>();
        foreach (var (source, raw) in objectTokens)
        {
            string key;
            if (raw is not null)
            {
                key = raw.Key;
            }
            else if (source is not null)
            {
                key = UniqueObjectKey(source.Id, used, previousKey);
                used.Add(key);
            }
            else
            {
                continue;
            }

            if (previousKey is null || HoconConfig.CompareKeys(key, previousKey) > 0)
            {
                previousKey = key;
            }

            keys.Add((key, source, raw));
        }

        lines.Add($"{HoconConfig.FormatKey(objectSpelling)} = {{");
        for (var index = 0; index < keys.Count; index++)
        {
            var (key, source, raw) = keys[index];
            if (raw is not null)
            {
                foreach (var comment in raw.LeadingComments)
                {
                    lines.Add($"  {comment.Trim()}");
                }
            }

            string value;
            if (source is null)
            {
                if (raw is null)
                {
                    continue;
                }

                value = RenderParts(raw.Parts, "    ", "  ");
            }
            else
            {
                oldById.TryGetValue(source.Id, out var old);
                value = RenderParts(RenderEntryParts(raw, old, source), "    ", "  ");
            }

            var trailing = raw?.TrailingComment is { } trailingText
                ? $" {trailingText.Trim()}"
                : "";
            var comma = index + 1 < keys.Count ? "," : "";
            lines.Add($"  {HoconConfig.FormatKey(key)} = {value}{comma}{trailing}");
        }

        lines.Add("}");
        return string.Join("\n", lines);
    }

    private static bool ObjectSpelled(HoconRawSourceMap rawMap, HoconRawSourceEntry? raw)
    {
        if (raw is null)
        {
            return true;
        }

        return rawMap.LiteralEntries.TryGetValue(raw.Key, out var literal)
            && literal.DeclarationSpelling is { } spelling
            && rawMap.DeclarationObjectShapes.TryGetValue(spelling, out var isObject)
            && isObject;
    }

    private static string? DetachedObjectSpelling(
        HoconRawSourceMap rawMap,
        HoconRawSourceEntry entry
    )
    {
        if (
            rawMap.LiteralEntries.TryGetValue(entry.Key, out var literal)
            && literal.DeclarationSpelling is { } spelling
            && rawMap.DeclarationObjectShapes.TryGetValue(spelling, out var isObject)
            && isObject
            && HoconSourceText.HasNullOptionalSubstitution(entry, rawMap.Root)
        )
        {
            return spelling;
        }

        return null;
    }

    private static string BuildObjectSourcesBlock(
        IReadOnlyList<SourceConfig> sources,
        IReadOnlyDictionary<string, SourceConfig> oldById,
        IReadOnlyDictionary<string, HoconRawSourceEntry?> rawById,
        IReadOnlyDictionary<string, string> oldKeyById,
        HoconRawSourceMap rawMap,
        IReadOnlyList<HoconRawSourceEntry> unmaterialized,
        string declaration
    )
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(rawMap.Entries.Keys, StringComparer.OrdinalIgnoreCase);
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

        var existingKeyList = rawMap.Entries.Keys.ToList();
        var previousKey = existingKeyList
            .OrderBy(key => key, Comparer<string>.Create(HoconConfig.CompareKeys))
            .LastOrDefault();
        foreach (var source in sources)
        {
            if (!keys.ContainsKey(source.Id))
            {
                keys[source.Id] = UniqueObjectKey(source.Id, used, previousKey);
            }

            if (previousKey is null || HoconConfig.CompareKeys(keys[source.Id], previousKey) > 0)
            {
                previousKey = keys[source.Id];
            }
        }

        var total = sources.Count + unmaterialized.Count;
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
            var trailing = raw?.TrailingComment is { } trailingText
                ? $" {trailingText.Trim()}"
                : "";
            var comma = i + 1 < total ? "," : "";
            lines.Add($"  {HoconConfig.FormatKey(keys[source.Id])} = {value}{comma}{trailing}");
        }

        for (var i = 0; i < unmaterialized.Count; i++)
        {
            var raw = unmaterialized[i];
            foreach (var comment in raw.LeadingComments)
            {
                lines.Add($"  {comment.Trim()}");
            }

            var value = RenderParts(raw.Parts, "    ", "  ");
            var trailing = raw.TrailingComment is { } trailingText ? $" {trailingText.Trim()}" : "";
            var comma = sources.Count + i + 1 < total ? "," : "";
            lines.Add($"  {HoconConfig.FormatKey(raw.Key)} = {value}{comma}{trailing}");
        }

        foreach (var comment in rawMap.TrailingComments)
        {
            lines.Add($"  {comment.Trim()}");
        }

        lines.Add("}");
        return string.Join("\n", lines);
    }

    private static string UniqueObjectKey(string id, HashSet<string> used, string? previousKey)
    {
        var stem = string.IsNullOrEmpty(id) ? "source" : id;
        var candidate = stem;
        var suffix = "";
        while (
            used.Contains(candidate)
            || (previousKey is not null && HoconConfig.CompareKeys(candidate, previousKey) < 0)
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

        if (CoreFieldChanged(old, desired, "tokenHosts") && desired.TokenHosts is { Count: > 0 })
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
    ) => field.Key.Count == 1 && CoreFieldChanged(old, desired, field.Key[0]);

    private static bool CoreFieldChanged(SourceConfig? old, SourceConfig desired, string name)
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

        if (
            parts.Count > 1
            && parts.All(part =>
                part is HoconRawExpressionPart expression
                && HoconSourceText.IsPureOptionalSubstitution(expression.RawText)
            )
        )
        {
            // Separate root declarations merge optional object contributions
            // independently. A single concatenation of optional substitutions
            // loses a later term when an earlier one is undefined unless a
            // neutral object participates in the concatenation.
            return string.Join(
                    " ",
                    parts.Cast<HoconRawExpressionPart>().Select(part => part.RawText.Trim())
                )
                + " {}";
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
            var trailing = field.TrailingComment is { } commentText ? $" {commentText.Trim()}" : "";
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
        IReadOnlyList<SourceConfig> desired,
        string declarationSpelling,
        bool objectShape,
        HoconDocument beforeDoc,
        HoconDocument afterDoc
    )
    {
        var beforeAligned = AlignRawSources(beforeMap, beforeConfig.Sources, beforeRaw);
        var afterAligned = AlignRawSources(afterMap, afterConfig.Sources, afterRaw);
        var beforeRawById = new Dictionary<string, HoconRawSourceEntry?>(StringComparer.Ordinal);
        var afterRawById = new Dictionary<string, HoconRawSourceEntry?>(StringComparer.Ordinal);
        var beforeFieldsById = new Dictionary<string, ConfigLoader.RawSource>(
            StringComparer.Ordinal
        );
        var afterFieldsById = new Dictionary<string, ConfigLoader.RawSource>(
            StringComparer.Ordinal
        );
        for (var i = 0; i < beforeConfig.Sources.Count; i++)
        {
            var id = beforeConfig.Sources[i].Id;
            beforeRawById[id] =
                i < beforeAligned.Effective.Count ? beforeAligned.Effective[i] : null;
            if (i < beforeRaw.Count)
            {
                beforeFieldsById[id] = beforeRaw[i];
            }
        }

        for (var i = 0; i < afterConfig.Sources.Count; i++)
        {
            var id = afterConfig.Sources[i].Id;
            afterRawById[id] = i < afterAligned.Effective.Count ? afterAligned.Effective[i] : null;
            if (i < afterRaw.Count)
            {
                afterFieldsById[id] = afterRaw[i];
            }
        }

        if (beforeMap.WholeExpression is null && afterMap.WholeExpression is null)
        {
            if (
                afterMap.IsObjectShape != beforeMap.IsObjectShape
                && afterMap.IsObjectShape != objectShape
            )
            {
                throw UnsafeLayout(
                    "sources",
                    $"source container shape changed (expected {(objectShape ? "object" : "array")})"
                );
            }
        }

        var beforeExpressions = SourceExpressionTexts(beforeMap);
        if (beforeExpressions.Count > 0)
        {
            var afterExpressions = SourceExpressionTexts(afterMap);
            var afterDependencies = afterExpressions
                .SelectMany(HoconSourceText.TopLevelSubstitutions)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var beforeExpression in beforeExpressions)
            {
                var dependencies = HoconSourceText.TopLevelSubstitutions(beforeExpression);
                foreach (var dependency in dependencies)
                {
                    if (!afterDependencies.Contains(dependency))
                    {
                        throw UnsafeLayout(
                            "sources",
                            "whole source expression dependency was lost"
                        );
                    }
                }

                if (
                    dependencies.Count == 0
                    && beforeExpression.Trim().Length > 0
                    && afterExpressions.Count > 0
                    && !afterExpressions.Any(afterExpression =>
                        afterExpression.Contains(beforeExpression.Trim(), StringComparison.Ordinal)
                    )
                )
                {
                    throw UnsafeLayout("sources", "whole source expression was lost");
                }
            }
        }

        var retainedIds = beforeConfig
            .Sources.Select(source => source.Id)
            .Intersect(afterConfig.Sources.Select(source => source.Id), StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        var beforeOrder = SourceOrderTokens(
            beforeMap,
            beforeConfig.Sources,
            beforeRaw,
            retainedIds
        );
        var afterOrder = SourceOrderTokens(afterMap, afterConfig.Sources, afterRaw, retainedIds);
        if (!beforeOrder.SequenceEqual(afterOrder, StringComparer.Ordinal))
        {
            throw UnsafeLayout("sources", "source order changed");
        }

        var beforeUnmaterializedSignatures = HoconSourceText.UnmaterializedDeclarationSignatures(
            beforeDoc,
            beforeRoot
        );
        var afterUnmaterializedSignatures = HoconSourceText.UnmaterializedDeclarationSignatures(
            afterDoc,
            afterRoot
        );
        if (
            !beforeUnmaterializedSignatures.SequenceEqual(
                afterUnmaterializedSignatures,
                StringComparer.Ordinal
            )
        )
        {
            throw UnsafeLayout("sources", "unmaterialized optional source declarations changed");
        }

        if (beforeAligned.Unmaterialized.Count != afterAligned.Unmaterialized.Count)
        {
            throw UnsafeLayout(
                "sources",
                $"unmaterialized source declarations changed from {beforeAligned.Unmaterialized.Count} to {afterAligned.Unmaterialized.Count}"
            );
        }

        for (var i = 0; i < beforeAligned.Unmaterialized.Count; i++)
        {
            var beforeEntry = beforeAligned.Unmaterialized[i];
            var afterEntry = afterAligned.Unmaterialized[i];
            if (
                beforeMap.IsObjectShape
                && !string.Equals(beforeEntry.Key, afterEntry.Key, StringComparison.Ordinal)
            )
            {
                throw UnsafeLayout(
                    "sources",
                    $"unmaterialized source key '{beforeEntry.Key}' changed to '{afterEntry.Key}'"
                );
            }

            if (
                !string.Equals(
                    RawEntrySyntax(beforeEntry),
                    RawEntrySyntax(afterEntry),
                    StringComparison.Ordinal
                )
            )
            {
                throw UnsafeLayout(
                    "sources",
                    $"unmaterialized source declaration '{beforeEntry.Key}' changed"
                );
            }
        }

        foreach (var source in desired)
        {
            if (!oldById.TryGetValue(source.Id, out var old))
            {
                continue;
            }

            if (
                beforeFieldsById.TryGetValue(old.Id, out var beforeFields)
                && afterFieldsById.TryGetValue(source.Id, out var afterFields)
                && !RawSourceFieldsEqual(beforeFields, afterFields)
            )
            {
                throw UnsafeLayout("sources", $"source '{source.Id}' changed raw fields");
            }

            if (!SourceCoreEqual(old, source))
            {
                continue;
            }

            var beforeEntry = beforeRawById.GetValueOrDefault(old.Id);
            var afterEntry = afterRawById.GetValueOrDefault(source.Id);
            if (beforeEntry is null || afterEntry is null)
            {
                throw UnsafeLayout(
                    "sources",
                    $"source '{source.Id}' has no matching raw declaration"
                );
            }

            if (
                beforeMap.IsObjectShape
                && !string.Equals(beforeEntry.Key, afterEntry.Key, StringComparison.Ordinal)
            )
            {
                throw UnsafeLayout(
                    "sources",
                    $"source '{source.Id}' raw key changed from '{beforeEntry.Key}' to '{afterEntry.Key}'"
                );
            }

            if (
                !string.Equals(
                    RawEntrySyntax(beforeEntry),
                    RawEntrySyntax(afterEntry),
                    StringComparison.Ordinal
                ) && !IsPreservedWholeSubstitutionReference(beforeMap, beforeEntry, afterEntry)
            )
            {
                throw UnsafeLayout(
                    "sources",
                    $"source '{source.Id}' raw declaration changed unexpectedly"
                );
            }
        }

        var beforeTop = beforeRoot
            .AsEnumerable()
            .Where(pair => !string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var afterTop = afterRoot
            .AsEnumerable()
            .Where(pair => !string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (beforeTop.Count != afterTop.Count)
        {
            throw UnsafeLayout(
                "sources",
                $"top-level declaration count changed from {beforeTop.Count} to {afterTop.Count}"
            );
        }

        for (var i = 0; i < beforeTop.Count; i++)
        {
            if (!string.Equals(beforeTop[i].Key, afterTop[i].Key, StringComparison.Ordinal))
            {
                throw UnsafeLayout(
                    "sources",
                    $"top-level field '{beforeTop[i].Key}' changed to '{afterTop[i].Key}'"
                );
            }

            if (!HoconValuesEqual(beforeTop[i].Value.Value, afterTop[i].Value.Value))
            {
                throw UnsafeLayout(
                    "sources",
                    $"top-level field '{beforeTop[i].Key}' changed value"
                );
            }
        }

        if (
            !afterRoot
                .AsEnumerable()
                .Any(pair => string.Equals(pair.Key, declarationSpelling, StringComparison.Ordinal))
        )
        {
            throw UnsafeLayout(
                "sources",
                $"source declaration '{declarationSpelling}' is no longer reachable"
            );
        }

        var beforePaths = HoconSourceText
            .SubstitutionPaths(beforeDoc)
            .Where(path =>
                path.Count > 0
                && beforeMap.DeclarationSpellings.Contains(path[0], StringComparer.Ordinal)
            )
            .ToList();
        foreach (var path in beforePaths)
        {
            var beforePresence = HoconSourceText.ProbePath(beforeDoc, path);
            var afterPresence = HoconSourceText.ProbePath(afterDoc, path);
            if (
                beforePresence == HoconPathPresence.Unknown
                || afterPresence == HoconPathPresence.Unknown
            )
            {
                throw UnsafeLayout(
                    "sources",
                    $"reference '{string.Join(".", path)}' reachability is indeterminate after write"
                );
            }

            if (beforePresence != afterPresence)
            {
                throw UnsafeLayout(
                    "sources",
                    $"reference '{string.Join(".", path)}' changed reachability after write"
                );
            }
        }
    }

    private static List<string> SourceExpressionTexts(HoconRawSourceMap map)
    {
        var expressions = new List<string>();
        void Add(string expression)
        {
            var trimmed = expression.Trim();
            if (trimmed.Length > 0 && !expressions.Contains(trimmed, StringComparer.Ordinal))
            {
                expressions.Add(trimmed);
            }
        }

        if (map.WholeExpression is { } whole)
        {
            Add(whole);
        }

        foreach (var expression in map.Expressions)
        {
            Add(expression.RawText);
        }

        return expressions;
    }

    private static bool IsPreservedWholeSubstitutionReference(
        HoconRawSourceMap beforeMap,
        HoconRawSourceEntry beforeEntry,
        HoconRawSourceEntry afterEntry
    )
    {
        if (
            beforeMap.WholeExpression is null
            || afterEntry.Parts.Count != 1
            || afterEntry.Parts[0] is not HoconRawExpressionPart afterExpression
            || !HoconSourceText.TryParseSubstitutionPath(afterExpression.RawText, out var afterPath)
        )
        {
            return false;
        }

        foreach (var dependency in HoconSourceText.TopLevelSubstitutions(beforeMap.WholeExpression))
        {
            if (
                HoconSourceText.TryParseSubstitutionPath(dependency, out var dependencyPath)
                && afterPath.Count >= dependencyPath.Count
                && afterPath
                    .Take(dependencyPath.Count)
                    .SequenceEqual(dependencyPath, StringComparer.Ordinal)
            )
            {
                return true;
            }
        }

        return false;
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
        if (entry.Parts.Count > 0 && entry.Parts.All(part => part is HoconRawExpressionPart))
        {
            return "E:"
                + string.Join(
                    " ",
                    entry
                        .Parts.Cast<HoconRawExpressionPart>()
                        .Select(expression => NormalizeExpressionSyntax(expression.RawText))
                );
        }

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

    private static string NormalizeExpressionSyntax(string rawText)
    {
        var tokens = rawText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", tokens);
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

        if (
            left.Type == HoconType.Array
            && left.TryGetArray(out var leftItems)
            && right.TryGetArray(out var rightItems)
        )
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

        if (
            left.Type == HoconType.Object
            && left.TryGetObject(out var leftObject)
            && right.TryGetObject(out var rightObject)
        )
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
                    !string.Equals(leftFields[i].Key, rightFields[i].Key, StringComparison.Ordinal)
                    || !HoconValuesEqual(leftFields[i].Value.Value, rightFields[i].Value.Value)
                )
                {
                    return false;
                }
            }

            return true;
        }

        if (
            left.Type == HoconType.String
            && left.TryGetString(out var leftText)
            && right.TryGetString(out var rightText)
        )
        {
            return string.Equals(leftText, rightText, StringComparison.Ordinal);
        }

        return string.Equals(left.Raw, right.Raw, StringComparison.Ordinal);
    }
}
