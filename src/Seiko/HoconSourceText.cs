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
}

internal sealed class HoconRawSourceMap
{
    public Dictionary<string, HoconRawSourceEntry> Entries { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public List<string> TrailingComments { get; } = [];
    public bool IsObjectShape { get; set; }
    public string? WholeExpression { get; set; }
    public List<string> WholeObjectKeys { get; } = [];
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
        public ObjectContribution(List<RawEntryDefinition> definitions)
        {
            Definitions = definitions;
        }

        public List<RawEntryDefinition> Definitions { get; }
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
        var hasObject = false;
        var hasArray = false;
        string? expression = null;
        ExpressionContribution? expressionContribution = null;
        foreach (var spelling in order)
        {
            switch (groups[spelling].Value)
            {
                case ObjectContribution obj:
                    hasObject = true;
                    AddObjectEntries(map, obj.Definitions);
                    break;
                case ArrayContribution array:
                    hasArray = true;
                    AddArrayEntries(map, array.Items);
                    map.TrailingComments.AddRange(array.TrailingComments);
                    break;
                case ExpressionContribution expr:
                    expression = expr.RawText;
                    expressionContribution = expr;
                    break;
            }
        }

        if (expressionContribution is not null && !hasObject && !hasArray)
        {
            map.WholeExpression = expression;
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

            if (
                expression is not null
                && TryResolveWholeExpressionContribution(document, expression, out var resolved)
            )
            {
                switch (resolved)
                {
                    case ObjectContribution obj:
                        AddObjectEntries(map, obj.Definitions);
                        break;
                    case ArrayContribution array:
                        AddArrayEntries(map, array.Items);
                        break;
                }
            }

            return map;
        }

        map.IsObjectShape = hasObject;
        return map;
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
        List<RawItemDefinition> items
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
            contribution = new ObjectContribution(definitions);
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

        if (inner.Length == 0 || inner.Contains('{', StringComparison.Ordinal))
        {
            return false;
        }

        segments = inner
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => segment.Trim().Trim('"'))
            .Where(segment => segment.Length > 0)
            .ToList();
        return segments.Count > 0;
    }

    private static List<(HoconValueNode Node, string Text)> FindLocalValues(
        HoconDocument document,
        List<string> segments
    )
    {
        var values = new List<(HoconValueNode Node, string Text)>();
        foreach (var member in document.Members)
        {
            if (
                member.Key.Segments.Count == segments.Count
                && member.Key.Segments.SequenceEqual(segments, StringComparer.Ordinal)
            )
            {
                values.Add((member.Value, document.Text));
            }
        }

        return values;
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
            if (depth >= 16)
            {
                definitions = [];
                return false;
            }

            var values = FindLocalValues(document, segments);
            if (values.Count == 0)
            {
                definitions = [];
                return false;
            }

            var resolved = new List<RawEntryDefinition>();
            foreach (var value in values)
            {
                if (
                    !TryFoldResolvedObjectDefinitions(
                        value.Node,
                        value.Text,
                        document,
                        depth + 1,
                        out var part
                    )
                )
                {
                    definitions = [];
                    return false;
                }

                resolved.AddRange(part);
            }

            definitions = resolved;
            return true;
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
            if (depth >= 16)
            {
                items = [];
                trailingComments = [];
                return false;
            }

            var values = FindLocalValues(document, segments);
            for (var i = values.Count - 1; i >= 0; i--)
            {
                if (
                    TryFoldResolvedArrayItems(
                        values[i].Node,
                        values[i].Text,
                        document,
                        depth + 1,
                        out items,
                        out trailingComments
                    )
                )
                {
                    return true;
                }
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
            contribution = new ObjectContribution(definitions);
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
