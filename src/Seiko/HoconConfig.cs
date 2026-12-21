using System.Globalization;
using Hocon;

namespace Seiko;

// Shared HOCON model helpers for config loading and writing. Keys are matched
// case-insensitively like the configuration format, and child keys use the
// same numeric-aware ordering as the flattened configuration view.
internal static class HoconConfig
{
    public static HoconRoot Parse(string text) => HoconParser.Parse(text, null);

    public static HoconValue? FindTopLevel(HoconRoot root, string name)
    {
        HoconValue? found = null;
        foreach (var pair in root.AsEnumerable())
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = pair.Value.Value;
            }
        }

        return found;
    }

    public static string? ReadScalar(HoconValue? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Type == HoconType.String && value.TryGetString(out var text))
        {
            return text;
        }

        // Keep the literal spelling of non-string scalars. HOCON numbers such
        // as `version = 1.2` or `1.0` are version constraints, so reparsing
        // them through int or a numeric type would silently change or drop
        // the declared range.
        return value.Type is HoconType.Number or HoconType.Boolean ? value.Raw : null;
    }

    public static SeikoException DuplicateField(
        string? path,
        string? context,
        string key,
        string existing
    )
    {
        var prefix = string.IsNullOrEmpty(context) ? path : $"{path}: {context}";
        return new SeikoException(
            $"{prefix}: duplicate field '{key}' conflicts with '{existing}'",
            "config"
        );
    }

    public static List<KeyValuePair<string, HoconValue>> UniqueFields(
        HoconObject source,
        string? path,
        string? context
    )
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fields = new List<KeyValuePair<string, HoconValue>>();
        foreach (var pair in source)
        {
            if (seen.TryGetValue(pair.Key, out var existing))
            {
                throw DuplicateField(path, context, pair.Key, existing);
            }

            seen[pair.Key] = pair.Key;
            fields.Add(new KeyValuePair<string, HoconValue>(pair.Key, pair.Value.Value));
        }

        return fields;
    }

    public static bool TryGetStringItem(HoconValue item, out string? text)
    {
        if (item.Type == HoconType.String && item.TryGetString(out text))
        {
            return true;
        }

        text = null;
        return false;
    }

    // Mirrors the configuration view's key ordering: segment by `:`, numeric
    // segments compare numerically and sort before text segments, and text
    // segments compare case-insensitively. The ordinal tie-break makes the
    // comparer a total order even for spellings that differ only by case.
    public static int CompareKeys(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        var xParts = x.Split(':');
        var yParts = y.Split(':');
        for (var i = 0; i < Math.Max(xParts.Length, yParts.Length); i++)
        {
            var xSegment = i < xParts.Length ? xParts[i] : null;
            var ySegment = i < yParts.Length ? yParts[i] : null;
            var result = CompareSegments(xSegment, ySegment);
            if (result != 0)
            {
                return result;
            }
        }

        return string.CompareOrdinal(x, y);
    }

    private static int CompareSegments(string? x, string? y)
    {
        var xIsNumber = int.TryParse(
            x,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var xNumber
        );
        var yIsNumber = int.TryParse(
            y,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var yNumber
        );
        if (xIsNumber && yIsNumber)
        {
            return xNumber.CompareTo(yNumber);
        }

        if (xIsNumber)
        {
            return -1;
        }

        if (yIsNumber)
        {
            return 1;
        }

        return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
    }

    public static string Escape(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);

    public static string FormatKey(string key) =>
        key.Length > 0 && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
            ? key
            : Quote(key);

    public static string Quote(string value) => $"\"{Escape(value)}\"";

    public static string RenderValue(HoconValue value)
    {
        if (value.Type == HoconType.Array && value.TryGetArray(out var items))
        {
            return $"[{string.Join(", ", items.Select(RenderValue))}]";
        }

        if (value.Type == HoconType.Object && value.TryGetObject(out var fields))
        {
            return $"{{ {string.Join(", ", fields.Select(pair => $"{FormatKey(pair.Key)} = {RenderValue(pair.Value.Value)}"))} }}";
        }

        if (value.Type == HoconType.String && value.TryGetString(out var text))
        {
            return text is null ? "null" : Quote(text);
        }

        return value.Raw;
    }

    public static string RenderField(string key, HoconValue value) =>
        $"{FormatKey(key)} = {RenderValue(value)}";
}

// Fields of one logical HOCON object after case-insensitive container merging.
// Declarations stay in source order; duplicate logical field names are rejected
// explicitly by EnsureUnique instead of silently overwriting each other.
internal sealed class HoconFields
{
    private readonly List<KeyValuePair<string, HoconValue>> _fields = [];

    public IReadOnlyList<KeyValuePair<string, HoconValue>> Items => _fields;

    public void Merge(HoconObject source)
    {
        foreach (var pair in source)
        {
            _fields.Add(new KeyValuePair<string, HoconValue>(pair.Key, pair.Value.Value));
        }
    }

    public void EnsureUnique(string? path, string? context)
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in _fields)
        {
            if (seen.TryGetValue(field.Key, out var existing))
            {
                throw HoconConfig.DuplicateField(path, context, field.Key, existing);
            }

            seen[field.Key] = field.Key;
        }
    }

    public HoconValue? Find(string name)
    {
        foreach (var field in _fields)
        {
            if (string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return field.Value;
            }
        }

        return null;
    }

    public string? String(string name) => HoconConfig.ReadScalar(Find(name));
}
