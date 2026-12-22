using System.Globalization;

namespace Seiko;

internal sealed class HoconRawField
{
    public HoconRawField(
        string key,
        HoconRawValue value,
        List<string> leadingComments,
        string? trailingComment
    )
    {
        Key = key;
        Value = value;
        LeadingComments = leadingComments;
        TrailingComment = trailingComment;
    }

    public string Key { get; }
    public HoconRawValue Value { get; }
    public List<string> LeadingComments { get; }
    public string? TrailingComment { get; set; }
}

internal sealed class HoconRawItem
{
    public HoconRawItem(
        HoconRawValue value,
        List<string> leadingComments,
        string? trailingComment
    )
    {
        Value = value;
        LeadingComments = leadingComments;
        TrailingComment = trailingComment;
    }

    public HoconRawValue Value { get; }
    public List<string> LeadingComments { get; }
    public string? TrailingComment { get; }
}

internal abstract class HoconRawValue
{
    protected HoconRawValue(string? rawText)
    {
        RawText = rawText;
    }

    public string? RawText { get; set; }
}

internal sealed class HoconRawScalarValue : HoconRawValue
{
    public HoconRawScalarValue(string rawText)
        : base(rawText) { }
}

internal sealed class HoconRawObjectValue : HoconRawValue
{
    public HoconRawObjectValue(string? rawText = null)
        : base(rawText) { }

    public List<HoconRawField> Fields { get; } = [];
}

internal sealed class HoconRawArrayValue : HoconRawValue
{
    public HoconRawArrayValue(string? rawText = null)
        : base(rawText) { }

    public List<HoconRawItem> Items { get; } = [];
    public List<string> TrailingComments { get; } = [];
}

internal sealed class HoconRawSourceEntry
{
    public HoconRawSourceEntry(string key)
    {
        Key = key;
    }

    public string Key { get; }
    public List<HoconRawField> Fields { get; } = [];
    public List<string> LeadingComments { get; } = [];
    public string? TrailingComment { get; set; }

    public HoconRawField? Find(string name)
    {
        foreach (var field in Fields)
        {
            if (string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return field;
            }
        }

        return null;
    }
}

internal sealed class HoconRawSourceMap
{
    public Dictionary<string, HoconRawSourceEntry> Entries { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public List<string> TrailingComments { get; } = [];
}

// Builds the effective source declarations from the physical HOCON syntax.
// The accumulation mirrors the evaluated reader: same-spelling declarations
// follow HOCON's last/merge rules, and case-spelled containers are then merged
// by array index or object key. Each effective entry keeps the raw expression
// of every field it was declared with, so rewriting the section does not
// expand substitutions or lose unknown fields.
internal static class HoconSourceText
{
    public static HoconRawSourceMap Read(HoconDocument document)
    {
        var groups = new Dictionary<string, HoconRawValue>(StringComparer.Ordinal);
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
            var folded = Fold(member.Value, document);
            var contribution =
                segments.Count > 1
                    ? WrapPath(segments, 1, folded, member.LeadingComments, member.TrailingComment)
                    : folded;
            if (groups.TryGetValue(spelling, out var existing))
            {
                groups[spelling] = MergeValues(existing, contribution);
            }
            else
            {
                groups[spelling] = contribution;
                order.Add(spelling);
            }
        }

        var map = new HoconRawSourceMap();
        foreach (var spelling in order)
        {
            var value = groups[spelling];
            if (value is HoconRawObjectValue obj)
            {
                foreach (var field in obj.Fields)
                {
                    var entry = EntryFor(map, field.Key);
                    if (field.Value is HoconRawObjectValue entryObject)
                    {
                        entry.Fields.AddRange(entryObject.Fields);
                    }

                    entry.LeadingComments.AddRange(field.LeadingComments);
                    if (field.TrailingComment is not null)
                    {
                        entry.TrailingComment = field.TrailingComment;
                    }
                }
            }
            else if (value is HoconRawArrayValue array)
            {
                for (var i = 0; i < array.Items.Count; i++)
                {
                    var item = array.Items[i];
                    var entry = EntryFor(map, i.ToString(CultureInfo.InvariantCulture));
                    if (item.Value is HoconRawObjectValue itemObject)
                    {
                        entry.Fields.AddRange(itemObject.Fields);
                    }

                    entry.LeadingComments.AddRange(item.LeadingComments);
                    if (item.TrailingComment is not null)
                    {
                        entry.TrailingComment = item.TrailingComment;
                    }
                }

                map.TrailingComments.AddRange(array.TrailingComments);
            }
        }

        return map;
    }

    public static string RenderValue(HoconRawValue value)
    {
        if (value.RawText is { } raw)
        {
            return raw;
        }

        if (value is HoconRawObjectValue obj)
        {
            return $"{{ {string.Join(", ", obj.Fields.Select(field => $"{HoconConfig.FormatKey(field.Key)} = {RenderValue(field.Value)}"))} }}";
        }

        if (value is HoconRawArrayValue array)
        {
            return $"[{string.Join(", ", array.Items.Select(item => RenderValue(item.Value)))}]";
        }

        return "";
    }

    private static HoconRawSourceEntry EntryFor(HoconRawSourceMap map, string key)
    {
        if (!map.Entries.TryGetValue(key, out var entry))
        {
            entry = new HoconRawSourceEntry(key);
            map.Entries[key] = entry;
        }

        return entry;
    }

    private static HoconRawValue Fold(HoconValueNode node, HoconDocument document)
    {
        switch (node)
        {
            case HoconObjectNode obj:
            {
                var value = new HoconRawObjectValue(obj.Raw(document.Text));
                foreach (var member in obj.Members)
                {
                    var memberValue = Fold(member.Value, document);
                    AddPath(
                        value,
                        member.Key.Segments,
                        0,
                        memberValue,
                        member.LeadingComments,
                        member.TrailingComment
                    );
                }

                return value;
            }
            case HoconArrayNode array:
            {
                var value = new HoconRawArrayValue(array.Raw(document.Text));
                foreach (var item in array.Items)
                {
                    value.Items.Add(
                        new HoconRawItem(
                            Fold(item.Value, document),
                            item.LeadingComments,
                            item.TrailingComment
                        )
                    );
                }

                value.TrailingComments.AddRange(array.TrailingComments);
                return value;
            }
            case HoconConcatNode concat:
            {
                var parts = concat.Parts.Select(part => Fold(part, document)).ToList();
                if (parts.All(part => part is HoconRawObjectValue))
                {
                    var merged = new HoconRawObjectValue();
                    foreach (var part in parts)
                    {
                        MergeObjects(merged, (HoconRawObjectValue)part);
                    }

                    return merged;
                }

                if (parts.All(part => part is HoconRawArrayValue))
                {
                    var merged = new HoconRawArrayValue();
                    foreach (var part in parts)
                    {
                        var arrayPart = (HoconRawArrayValue)part;
                        merged.Items.AddRange(arrayPart.Items);
                        merged.TrailingComments.AddRange(arrayPart.TrailingComments);
                    }

                    return merged;
                }

                return new HoconRawScalarValue(concat.Raw(document.Text));
            }
            default:
                return new HoconRawScalarValue(node.Raw(document.Text));
        }
    }

    private static HoconRawValue WrapPath(
        List<string> segments,
        int start,
        HoconRawValue leaf,
        List<string> leadingComments,
        string? trailingComment
    )
    {
        var result = new HoconRawObjectValue();
        AddPath(result, segments, start, leaf, leadingComments, trailingComment);
        return result;
    }

    private static void AddPath(
        HoconRawObjectValue target,
        List<string> segments,
        int start,
        HoconRawValue leaf,
        List<string> leadingComments,
        string? trailingComment
    )
    {
        if (segments.Count <= start)
        {
            return;
        }

        if (segments.Count == start + 1)
        {
            AddField(
                target,
                segments[start],
                leaf,
                leadingComments,
                trailingComment
            );
            return;
        }

        var wrapper = new HoconRawObjectValue();
        AddPath(
            wrapper,
            segments,
            start + 1,
            leaf,
            [],
            null
        );
        AddField(
            target,
            segments[start],
            wrapper,
            leadingComments,
            trailingComment
        );
    }

    private static void AddField(
        HoconRawObjectValue target,
        string key,
        HoconRawValue value,
        List<string> leadingComments,
        string? trailingComment
    )
    {
        var index = target.Fields.FindIndex(field =>
            string.Equals(field.Key, key, StringComparison.Ordinal)
        );
        if (index < 0)
        {
            target.Fields.Add(
                new HoconRawField(key, value, [.. leadingComments], trailingComment)
            );
            return;
        }

        var existing = target.Fields[index];
        if (existing.Value is HoconRawObjectValue existingObject
            && value is HoconRawObjectValue newObject)
        {
            MergeObjects(existingObject, newObject);
            existing.LeadingComments.AddRange(leadingComments);
            existing.TrailingComment = trailingComment ?? existing.TrailingComment;
            return;
        }

        target.Fields[index] = new HoconRawField(
            key,
            value,
            [.. leadingComments],
            trailingComment
        );
    }

    private static HoconRawValue MergeValues(HoconRawValue existing, HoconRawValue next)
    {
        if (existing is HoconRawObjectValue left && next is HoconRawObjectValue right)
        {
            MergeObjects(left, right);
            return left;
        }

        return next;
    }

    private static void MergeObjects(HoconRawObjectValue target, HoconRawObjectValue source)
    {
        target.RawText = null;
        foreach (var field in source.Fields)
        {
            AddField(
                target,
                field.Key,
                field.Value,
                field.LeadingComments,
                field.TrailingComment
            );
        }
    }
}
