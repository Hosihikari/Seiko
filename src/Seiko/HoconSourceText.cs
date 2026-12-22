using System.Globalization;
using Hocon;

namespace Seiko;

internal sealed class HoconRawField
{
    public HoconRawField(
        IReadOnlyList<string> key,
        string op,
        string valueText,
        IReadOnlyList<string> leadingComments,
        string? trailingComment
    )
    {
        Key = key.ToList();
        Operator = op;
        ValueText = valueText;
        LeadingComments = leadingComments.ToList();
        TrailingComment = trailingComment;
    }

    public List<string> Key { get; }
    public string Operator { get; }
    public string ValueText { get; }
    public List<string> LeadingComments { get; }
    public string? TrailingComment { get; set; }

    public bool IsNamed(string name) =>
        Key.Count > 0 && string.Equals(Key[0], name, StringComparison.OrdinalIgnoreCase);
}

internal abstract class HoconRawPart;

internal sealed class HoconRawFieldsPart : HoconRawPart
{
    public HoconRawFieldsPart(IReadOnlyList<HoconRawField> fields)
    {
        Fields = fields.ToList();
    }

    public List<HoconRawField> Fields { get; }
}

internal sealed class HoconRawExpressionPart : HoconRawPart
{
    public HoconRawExpressionPart(string rawText)
    {
        RawText = rawText;
    }

    public string RawText { get; }
}

internal sealed class HoconRawSourceEntry
{
    public HoconRawSourceEntry(string key)
    {
        Key = key;
    }

    public string Key { get; }
    public List<HoconRawPart> Parts { get; } = [];
    public List<string> LeadingComments { get; } = [];
    public string? TrailingComment { get; set; }
    public bool Unmaterialized { get; set; }
}

internal sealed class HoconRawSourceMap
{
    public Dictionary<string, HoconRawSourceEntry> Entries { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public List<string> TrailingComments { get; } = [];
    public bool IsObjectShape { get; set; }
    public string DeclarationSpelling { get; set; } = "sources";
    public List<string> DeclarationSpellings { get; } = [];
    public Dictionary<string, bool> DeclarationObjectShapes { get; } =
        new(StringComparer.Ordinal);
    public string? WholeExpression { get; set; }
    public List<string> WholeObjectKeys { get; } = [];
    public List<HoconRawSourceEntry> ArrayEntries { get; } = [];
}

// Gives the source section a syntax-preserving view. Literal objects, arrays,
// dotted paths, collection concatenation and `+=` are folded with the same
// container rules as the configuration loader, while every field keeps its raw
// expression, operator and comments. Substitutions and concatenations that
// involve them stay inside the entry (or the whole section) instead of being
// evaluated, so rewriting the section does not freeze environment values or
// lose unknown fields. The evaluated HOCON parser remains the single authority
// for the effective source model.
internal static class HoconSourceText
{
    private sealed class RawEntryDefinition
    {
        public RawEntryDefinition(
            List<string> keySegments,
            string op,
            HoconValueNode valueNode,
            string valueText,
            string sourceText,
            List<string> leadingComments,
            string? trailingComment
        )
        {
            KeySegments = keySegments;
            Operator = op;
            ValueNode = valueNode;
            ValueText = valueText;
            SourceText = sourceText;
            LeadingComments = leadingComments;
            TrailingComment = trailingComment;
        }

        public List<string> KeySegments { get; }
        public string Operator { get; }
        public HoconValueNode ValueNode { get; }
        public string ValueText { get; }
        public string SourceText { get; }
        public List<string> LeadingComments { get; }
        public string? TrailingComment { get; }
    }

    private sealed class RawItemDefinition
    {
        public RawItemDefinition(
            List<HoconRawPart> parts,
            List<string> leadingComments,
            string? trailingComment
        )
        {
            Parts = parts;
            LeadingComments = leadingComments;
            TrailingComment = trailingComment;
        }

        public List<HoconRawPart> Parts { get; }
        public List<string> LeadingComments { get; }
        public string? TrailingComment { get; }
    }

    private abstract class RawContribution;

    private sealed class ObjectContribution : RawContribution
    {
        public ObjectContribution(
            List<RawEntryDefinition> definitions,
            List<string>? trailingComments = null
        )
        {
            Definitions = definitions;
            if (trailingComments is not null)
            {
                TrailingComments.AddRange(trailingComments);
            }
        }

        public List<RawEntryDefinition> Definitions { get; }
        public List<string> TrailingComments { get; } = [];
    }

    private sealed class ArrayContribution : RawContribution
    {
        public ArrayContribution(
            List<RawItemDefinition> items,
            List<string> trailingComments
        )
        {
            Items = items;
            TrailingComments = trailingComments;
        }

        public List<RawItemDefinition> Items { get; }
        public List<string> TrailingComments { get; }
    }

    private sealed class ExpressionContribution : RawContribution
    {
        public ExpressionContribution(string rawText)
        {
            RawText = rawText;
        }

        public string RawText { get; }
    }

    private sealed class GroupState
    {
        public RawContribution? Value { get; set; }
    }

    public static HoconRawSourceMap Read(HoconDocument document, HoconRoot? parsed = null)
    {
        var groups = new Dictionary<string, GroupState>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var member in document.Members)
        {
            var segments = member.Key.Segments;
            if (
                segments.Count == 0
                || !string.Equals(segments[0], "sources", StringComparison.OrdinalIgnoreCase)
            )
            {
                continue;
            }

            var spelling = segments[0];
            if (!groups.TryGetValue(spelling, out var group))
            {
                group = new GroupState();
                groups[spelling] = group;
                order.Add(spelling);
            }

            ApplyMember(group, member, document);
        }

        var map = new HoconRawSourceMap();
        if (order.Count > 0)
        {
            map.DeclarationSpelling = order[0];
        }

        map.DeclarationSpellings.AddRange(order);

        var hasObject = false;
        var hasArray = false;
        var expressionCount = order.Count(spelling =>
            groups[spelling].Value is ExpressionContribution
        );
        var hasOtherContributions = order.Any(spelling =>
            groups[spelling].Value is ObjectContribution or ArrayContribution
        );
        void AddContribution(RawContribution contribution, bool trackPhysicalArrayOrder)
        {
            switch (contribution)
            {
                case ObjectContribution obj:
                    hasObject = true;
                    AddObjectEntries(map, obj.Definitions);
                    map.TrailingComments.AddRange(obj.TrailingComments);
                    break;
                case ArrayContribution array:
                    hasArray = true;
                    AddArrayEntries(map, array.Items, trackPhysicalArrayOrder);
                    map.TrailingComments.AddRange(array.TrailingComments);
                    break;
            }
        }

        foreach (var spelling in order)
        {
            switch (groups[spelling].Value)
            {
                case ObjectContribution obj:
                    map.DeclarationObjectShapes[spelling] = true;
                    AddContribution(obj, trackPhysicalArrayOrder: false);
                    break;
                case ArrayContribution array:
                    map.DeclarationObjectShapes[spelling] = false;
                    AddContribution(array, trackPhysicalArrayOrder: true);
                    break;
                case ExpressionContribution expr:
                    if (!hasOtherContributions && expressionCount == 1)
                    {
                        map.WholeExpression = expr.RawText;
                    }

                    if (
                        TryResolveWholeExpressionContribution(
                            document,
                            expr.RawText,
                            out var resolved
                        )
                    )
                    {
                        if (resolved is ObjectContribution)
                        {
                            map.DeclarationObjectShapes[spelling] = true;
                        }
                        else if (resolved is ArrayContribution)
                        {
                            map.DeclarationObjectShapes[spelling] = false;
                        }

                        AddContribution(resolved, trackPhysicalArrayOrder: false);
                    }

                    break;
            }
        }

        if (map.WholeExpression is not null)
        {
            var effective = FindSourcesValue(parsed);
            map.IsObjectShape = effective?.Type == HoconType.Object;
            if (
                map.IsObjectShape
                && effective is not null
                && effective.TryGetObject(out var fields)
            )
            {
                foreach (var pair in fields)
                {
                    map.WholeObjectKeys.Add(pair.Key);
                }
            }
        }
        else
        {
            map.IsObjectShape = hasObject && !hasArray;
        }

        foreach (var entry in map.ArrayEntries)
        {
            entry.Unmaterialized = IsUnresolvedOptionalEntry(entry, document);
        }

        if (map.IsObjectShape && map.WholeExpression is null && parsed is not null)
        {
            var effectiveKeys = ConfigLoader
                .ReadRawSources(parsed)
                .Select(source => source.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in map.Entries.Values)
            {
                if (
                    !effectiveKeys.Contains(entry.Key)
                    && IsUnresolvedOptionalEntry(entry, document)
                )
                {
                    entry.Unmaterialized = true;
                }
            }
        }

        return map;
    }

    private static bool IsUnresolvedOptionalEntry(
        HoconRawSourceEntry entry,
        HoconDocument document
    )
    {
        if (
            entry.Parts.Count != 1
            || entry.Parts[0] is not HoconRawExpressionPart expression
        )
        {
            return false;
        }

        var raw = expression.RawText.Trim();
        if (
            raw.Length < 5
            || !raw.StartsWith("${?", StringComparison.Ordinal)
            || !raw.EndsWith('}')
        )
        {
            return false;
        }

        var inner = raw[3..^1].Trim();
        if (inner.Length == 0 || !HoconPath.TryParse(inner, out var path))
        {
            return false;
        }

        var segments = path.ToList();
        return segments.Count > 0 && ResolvePathContribution(document, segments, 0) is null;
    }

    private static void AddObjectEntries(
        HoconRawSourceMap map,
        List<RawEntryDefinition> definitions
    )
    {
        foreach (var definition in definitions)
        {
            MergeEntry(map, ConvertDefinition(definition));
        }
    }

    private static void AddArrayEntries(
        HoconRawSourceMap map,
        List<RawItemDefinition> items,
        bool trackPhysicalOrder = false
    )
    {
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var entry = new HoconRawSourceEntry(i.ToString(CultureInfo.InvariantCulture));
            entry.LeadingComments.AddRange(item.LeadingComments);
            entry.TrailingComment = item.TrailingComment;
            entry.Parts.AddRange(item.Parts);
            MergeEntry(map, entry);
            if (trackPhysicalOrder)
            {
                map.ArrayEntries.Add(map.Entries.TryGetValue(entry.Key, out var merged) ? merged : entry);
            }
        }
    }

    private static bool TryResolveWholeExpressionContribution(
        HoconDocument document,
        string expression,
        out RawContribution contribution
    )
    {
        contribution = null!;
        var synthetic = "sources = " + expression;
        HoconDocument expressionDocument;
        try
        {
            expressionDocument = HoconText.ParseDocument(synthetic);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return false;
        }

        if (expressionDocument.Members.Count != 1)
        {
            return false;
        }

        var member = expressionDocument.Members[0];
        if (
            member.Key.Segments.Count != 1
            || !string.Equals(
                member.Key.Segments[0],
                "sources",
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return false;
        }

        if (
            TryFoldResolvedObjectDefinitions(
                member.Value,
                synthetic,
                document,
                0,
                out var definitions
            )
        )
        {
            contribution = new ObjectContribution(
                definitions,
                ResolveObjectTrailingComments(member.Value, synthetic, document, 0)
            );
            return true;
        }

        if (
            TryFoldResolvedArrayItems(
                member.Value,
                synthetic,
                document,
                0,
                out var items,
                out var trailing
            )
        )
        {
            contribution = new ArrayContribution(items, trailing);
            return true;
        }

        return false;
    }

    private static bool TryResolveSimpleSubstitution(
        string raw,
        out List<string> segments
    )
    {
        segments = [];
        var trimmed = raw.Trim();
        if (
            trimmed.Length < 4
            || !trimmed.StartsWith("${", StringComparison.Ordinal)
            || !trimmed.EndsWith('}')
        )
        {
            return false;
        }

        var inner = trimmed[2..^1].Trim();
        if (inner.StartsWith('?'))
        {
            inner = inner[1..].Trim();
        }

        if (
            inner.Length == 0
            || !HoconPath.TryParse(inner, out var path)
        )
        {
            return false;
        }

        segments = path.ToList();
        return segments.Count > 0;
    }

    private static RawContribution? ResolvePathContribution(
        HoconDocument document,
        IReadOnlyList<string> path,
        int depth
    )
    {
        if (depth >= 16 || path.Count == 0)
        {
            return null;
        }

        return ResolveFromMembers(
            document.Members,
            document.Text,
            path,
            document,
            depth
        );
    }

    private static RawContribution? ResolveFromMembers(
        IReadOnlyList<HoconMember> members,
        string text,
        IReadOnlyList<string> path,
        HoconDocument document,
        int depth
    )
    {
        RawContribution? result = null;
        foreach (var member in members)
        {
            var segments = member.Key.Segments;
            if (
                segments.Count == path.Count
                && segments.SequenceEqual(path, StringComparer.Ordinal)
            )
            {
                result = CombineContributions(
                    result,
                    ResolveNodeContribution(
                        member.Value,
                        text,
                        document,
                        depth,
                        member.Operator
                    )
                );
                continue;
            }

            if (
                segments.Count < path.Count
                && segments.SequenceEqual(
                    path.Take(segments.Count),
                    StringComparer.Ordinal
                )
            )
            {
                result = CombineContributions(
                    result,
                    ResolveNodeForPath(
                        member.Value,
                        text,
                        path.Skip(segments.Count).ToList(),
                        document,
                        depth
                    )
                );
                continue;
            }

            if (
                segments.Count > path.Count
                && segments.Take(path.Count).SequenceEqual(path, StringComparer.Ordinal)
            )
            {
                var definition = new RawEntryDefinition(
                    segments.Skip(path.Count).ToList(),
                    member.Operator,
                    member.Value,
                    member.Value.Raw(text),
                    text,
                    member.LeadingComments.ToList(),
                    member.TrailingComment
                );
                result = CombineContributions(
                    result,
                    new ObjectContribution([definition])
                );
            }
        }

        return result;
    }

    private static RawContribution? ResolveNodeForPath(
        HoconValueNode node,
        string text,
        IReadOnlyList<string> path,
        HoconDocument document,
        int depth
    )
    {
        if (path.Count == 0)
        {
            return ResolveNodeContribution(node, text, document, depth, "=");
        }

        if (node is HoconObjectNode obj)
        {
            return ResolveFromMembers(obj.Members, text, path, document, depth + 1);
        }

        if (node is HoconConcatNode concat)
        {
            RawContribution? result = null;
            foreach (var part in concat.Parts)
            {
                result = CombineContributions(
                    result,
                    ResolveNodeForPath(part, text, path, document, depth + 1)
                );
            }

            return result;
        }

        if (
            node is HoconScalarNode
            && TryResolveSimpleSubstitution(node.Raw(text), out var segments)
        )
        {
            var target = ResolvePathContribution(document, segments, depth + 1);
            if (target is ObjectContribution resolvedObject)
            {
                return ResolveFromDefinitions(resolvedObject, path, document, depth + 1);
            }
        }

        return null;
    }

    private static RawContribution? ResolveFromDefinitions(
        ObjectContribution source,
        IReadOnlyList<string> path,
        HoconDocument document,
        int depth
    )
    {
        RawContribution? result = null;
        foreach (var definition in source.Definitions)
        {
            var segments = definition.KeySegments;
            if (
                segments.Count == path.Count
                && segments.SequenceEqual(path, StringComparer.Ordinal)
            )
            {
                result = CombineContributions(
                    result,
                    ResolveNodeContribution(
                        definition.ValueNode,
                        definition.SourceText,
                        document,
                        depth,
                        definition.Operator
                    )
                );
                continue;
            }

            if (
                segments.Count < path.Count
                && segments.SequenceEqual(
                    path.Take(segments.Count),
                    StringComparer.Ordinal
                )
            )
            {
                result = CombineContributions(
                    result,
                    ResolveNodeForPath(
                        definition.ValueNode,
                        definition.SourceText,
                        path.Skip(segments.Count).ToList(),
                        document,
                        depth
                    )
                );
                continue;
            }

            if (
                segments.Count > path.Count
                && segments.Take(path.Count).SequenceEqual(path, StringComparer.Ordinal)
            )
            {
                result = CombineContributions(
                    result,
                    new ObjectContribution(
                        [
                            new RawEntryDefinition(
                                segments.Skip(path.Count).ToList(),
                                definition.Operator,
                                definition.ValueNode,
                                definition.ValueText,
                                definition.SourceText,
                                definition.LeadingComments,
                                definition.TrailingComment
                            ),
                        ]
                    )
                );
            }
        }

        return result;
    }

    private static RawContribution? ResolveNodeContribution(
        HoconValueNode node,
        string text,
        HoconDocument document,
        int depth,
        string op
    )
    {
        if (op == "+=")
        {
            var item = new RawItemDefinition(
                BuildItemParts(node, text),
                [],
                null
            );
            return new ArrayContribution([item], []);
        }

        if (
            TryFoldResolvedObjectDefinitions(
                node,
                text,
                document,
                depth,
                out var definitions
            )
        )
        {
            return new ObjectContribution(
                definitions,
                ResolveObjectTrailingComments(node, text, document, depth)
            );
        }

        if (
            TryFoldResolvedArrayItems(
                node,
                text,
                document,
                depth,
                out var items,
                out var trailing
            )
        )
        {
            return new ArrayContribution(items, trailing);
        }

        return null;
    }

    private static List<string> ResolveObjectTrailingComments(
        HoconValueNode node,
        string text,
        HoconDocument document,
        int depth
    )
    {
        if (node is HoconObjectNode obj)
        {
            return obj.TrailingComments.ToList();
        }

        if (node is HoconConcatNode concat)
        {
            var comments = new List<string>();
            foreach (var part in concat.Parts)
            {
                comments.AddRange(
                    ResolveObjectTrailingComments(part, text, document, depth)
                );
            }

            return comments;
        }

        if (
            node is HoconScalarNode
            && TryResolveSimpleSubstitution(node.Raw(text), out var segments)
            && ResolvePathContribution(document, segments, depth + 1)
                is ObjectContribution objContribution
        )
        {
            return objContribution.TrailingComments.ToList();
        }

        return [];
    }

    private static RawContribution? CombineContributions(
        RawContribution? left,
        RawContribution? right
    )
    {
        if (right is null)
        {
            return left;
        }

        if (left is null)
        {
            return right;
        }

        if (left is ObjectContribution leftObject && right is ObjectContribution rightObject)
        {
            leftObject.Definitions.AddRange(rightObject.Definitions);
            leftObject.TrailingComments.AddRange(rightObject.TrailingComments);
            return leftObject;
        }

        return right;
    }

    private static bool TryFoldResolvedObjectDefinitions(
        HoconValueNode node,
        string text,
        HoconDocument document,
        int depth,
        out List<RawEntryDefinition> definitions
    )
    {
        if (TryFoldObjectDefinitions(node, text, out definitions))
        {
            return true;
        }

        if (
            node is HoconScalarNode
            && TryResolveSimpleSubstitution(node.Raw(text), out var segments)
        )
        {
            if (
                ResolvePathContribution(document, segments, depth + 1)
                is ObjectContribution obj
            )
            {
                definitions = obj.Definitions;
                return true;
            }

            definitions = [];
            return false;
        }

        if (node is HoconConcatNode concat)
        {
            definitions = [];
            foreach (var part in concat.Parts)
            {
                if (
                    !TryFoldResolvedObjectDefinitions(
                        part,
                        text,
                        document,
                        depth,
                        out var partDefinitions
                    )
                )
                {
                    definitions = [];
                    return false;
                }

                definitions.AddRange(partDefinitions);
            }

            return true;
        }

        definitions = [];
        return false;
    }

    private static bool TryFoldResolvedArrayItems(
        HoconValueNode node,
        string text,
        HoconDocument document,
        int depth,
        out List<RawItemDefinition> items,
        out List<string> trailingComments
    )
    {
        if (TryFoldArrayItems(node, text, out items, out trailingComments))
        {
            return true;
        }

        if (
            node is HoconScalarNode
            && TryResolveSimpleSubstitution(node.Raw(text), out var segments)
        )
        {
            if (
                ResolvePathContribution(document, segments, depth + 1)
                is ArrayContribution array
            )
            {
                items = array.Items;
                trailingComments = array.TrailingComments;
                return true;
            }

            items = [];
            trailingComments = [];
            return false;
        }

        if (node is HoconConcatNode concat)
        {
            items = [];
            trailingComments = [];
            foreach (var part in concat.Parts)
            {
                if (
                    !TryFoldResolvedArrayItems(
                        part,
                        text,
                        document,
                        depth,
                        out var partItems,
                        out var partTrailing
                    )
                )
                {
                    items = [];
                    trailingComments = [];
                    return false;
                }

                items.AddRange(partItems);
                trailingComments.AddRange(partTrailing);
            }

            return true;
        }

        items = [];
        trailingComments = [];
        return false;
    }

    private static void ApplyMember(
        GroupState group,
        HoconMember member,
        HoconDocument document
    )
    {
        var segments = member.Key.Segments;
        if (segments.Count > 1)
        {
            var definition = new RawEntryDefinition(
                segments.Skip(1).ToList(),
                member.Operator,
                member.Value,
                member.Value.Raw(document.Text),
                document.Text,
                member.LeadingComments.ToList(),
                member.TrailingComment
            );
            ApplyNormal(
                group,
                new ObjectContribution([definition])
            );
            return;
        }

        if (member.Operator == "+=")
        {
            var appended = new RawItemDefinition(
                BuildItemParts(member.Value, document.Text),
                member.LeadingComments.ToList(),
                member.TrailingComment
            );
            if (group.Value is ArrayContribution existing)
            {
                existing.Items.Add(appended);
            }
            else
            {
                // HOCON `+=` on a section supplied by a substitution replaces
                // the effective value with the appended element.
                group.Value = new ArrayContribution([appended], []);
            }

            return;
        }

        RawContribution contribution;
        if (TryFoldObjectDefinitions(member.Value, document.Text, out var definitions))
        {
            contribution = new ObjectContribution(
                definitions,
                ResolveObjectTrailingComments(
                    member.Value,
                    document.Text,
                    document,
                    0
                )
            );
        }
        else if (
            TryFoldArrayItems(
                member.Value,
                document.Text,
                out var items,
                out var trailing
            )
        )
        {
            contribution = new ArrayContribution(items, trailing);
        }
        else
        {
            contribution = new ExpressionContribution(member.Value.Raw(document.Text));
        }

        ApplyNormal(group, contribution);
    }

    private static void ApplyNormal(GroupState group, RawContribution contribution)
    {
        if (
            group.Value is ObjectContribution existing
            && contribution is ObjectContribution incoming
        )
        {
            existing.Definitions.AddRange(incoming.Definitions);
            existing.TrailingComments.AddRange(incoming.TrailingComments);
            return;
        }

        group.Value = contribution;
    }

    private static HoconRawSourceEntry ConvertDefinition(
        RawEntryDefinition definition
    )
    {
        var entry = new HoconRawSourceEntry(definition.KeySegments[0]);
        if (definition.KeySegments.Count > 1)
        {
            var field = new HoconRawField(
                definition.KeySegments.Skip(1).ToList(),
                definition.Operator,
                definition.ValueText,
                definition.LeadingComments,
                definition.TrailingComment
            );
            entry.Parts.Add(new HoconRawFieldsPart([field]));
            return entry;
        }

        entry.LeadingComments.AddRange(definition.LeadingComments);
        entry.TrailingComment = definition.TrailingComment;
        if (TryFoldEntryFields(definition.ValueNode, definition.SourceText, out var fields))
        {
            entry.Parts.Add(new HoconRawFieldsPart(fields));
        }
        else
        {
            entry.Parts.Add(new HoconRawExpressionPart(definition.ValueText));
        }

        return entry;
    }

    private static void MergeEntry(
        HoconRawSourceMap map,
        HoconRawSourceEntry entry
    )
    {
        if (!map.Entries.TryGetValue(entry.Key, out var existing))
        {
            map.Entries[entry.Key] = entry;
            return;
        }

        existing.Parts.AddRange(entry.Parts);
        existing.LeadingComments.AddRange(entry.LeadingComments);
        existing.TrailingComment = entry.TrailingComment ?? existing.TrailingComment;
    }

    private static List<HoconRawPart> BuildItemParts(
        HoconValueNode node,
        string text
    )
    {
        if (TryFoldEntryFields(node, text, out var fields))
        {
            return [new HoconRawFieldsPart(fields)];
        }

        return [new HoconRawExpressionPart(node.Raw(text))];
    }

    private static bool TryFoldObjectDefinitions(
        HoconValueNode node,
        string text,
        out List<RawEntryDefinition> definitions
    )
    {
        if (node is HoconObjectNode obj)
        {
            definitions = [];
            foreach (var member in obj.Members)
            {
                definitions.Add(
                    new RawEntryDefinition(
                        member.Key.Segments.ToList(),
                        member.Operator,
                        member.Value,
                        member.Value.Raw(text),
                        text,
                        member.LeadingComments.ToList(),
                        member.TrailingComment
                    )
                );
            }

            return true;
        }

        if (node is HoconConcatNode concat)
        {
            definitions = [];
            foreach (var part in concat.Parts)
            {
                if (!TryFoldObjectDefinitions(part, text, out var partDefinitions))
                {
                    definitions = [];
                    return false;
                }

                definitions.AddRange(partDefinitions);
            }

            return true;
        }

        definitions = [];
        return false;
    }

    private static bool TryFoldArrayItems(
        HoconValueNode node,
        string text,
        out List<RawItemDefinition> items,
        out List<string> trailingComments
    )
    {
        if (node is HoconArrayNode array)
        {
            items = [];
            foreach (var item in array.Items)
            {
                items.Add(
                    new RawItemDefinition(
                        BuildItemParts(item.Value, text),
                        item.LeadingComments.ToList(),
                        item.TrailingComment
                    )
                );
            }

            trailingComments = array.TrailingComments.ToList();
            return true;
        }

        if (node is HoconConcatNode concat)
        {
            items = [];
            trailingComments = [];
            foreach (var part in concat.Parts)
            {
                if (
                    !TryFoldArrayItems(
                        part,
                        text,
                        out var partItems,
                        out var partTrailing
                    )
                )
                {
                    items = [];
                    trailingComments = [];
                    return false;
                }

                items.AddRange(partItems);
                trailingComments.AddRange(partTrailing);
            }

            return true;
        }

        items = [];
        trailingComments = [];
        return false;
    }

    private static bool TryFoldEntryFields(
        HoconValueNode node,
        string text,
        out List<HoconRawField> fields
    )
    {
        if (node is HoconObjectNode obj)
        {
            fields = [];
            foreach (var member in obj.Members)
            {
                fields.Add(
                    new HoconRawField(
                        member.Key.Segments,
                        member.Operator,
                        member.Value.Raw(text),
                        member.LeadingComments,
                        member.TrailingComment
                    )
                );
            }

            return true;
        }

        if (node is HoconConcatNode concat)
        {
            fields = [];
            foreach (var part in concat.Parts)
            {
                if (!TryFoldEntryFields(part, text, out var partFields))
                {
                    fields = [];
                    return false;
                }

                fields.AddRange(partFields);
            }

            return true;
        }

        fields = [];
        return false;
    }

    private static HoconValue? FindSourcesValue(HoconRoot? parsed)
    {
        if (parsed is null)
        {
            return null;
        }

        HoconValue? found = null;
        foreach (var pair in parsed.AsEnumerable())
        {
            if (string.Equals(pair.Key, "sources", StringComparison.OrdinalIgnoreCase))
            {
                found = pair.Value.Value;
            }
        }

        return found;
    }
}
