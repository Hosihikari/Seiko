using System.Globalization;
using Hocon;

namespace Seiko;

// Shared HOCON model helpers for config loading and writing. Keys are matched
// case-insensitively like the configuration format, and child keys use the
// same numeric-aware ordering as the flattened configuration view.
internal static class HoconConfig
{
    public static HoconRoot Parse(string text) => HoconParser.Parse(text, null);

    public static HoconValue? FindTopLevel(HoconRoot root, string name) =>
        FindLast(root.AsEnumerable().Select(pair => (pair.Key, pair.Value.Value)), name);

    public static HoconValue? FindLast(
        IEnumerable<(string Key, HoconValue Value)> fields,
        string name
    )
    {
        HoconValue? found = null;
        foreach (var field in fields)
        {
            if (string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = field.Value;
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

    // A declared version must be a scalar. Arrays, objects and explicit null
    // would otherwise read as absent and silently widen the constraint to
    // every version.
    public static string? ReadVersion(
        HoconFields fields,
        string? path,
        string? context
    )
    {
        var value = fields.Find("version");
        if (value is null)
        {
            return null;
        }

        if (value.Type is HoconType.Number or HoconType.Boolean)
        {
            return value.Raw;
        }

        if (
            value.Type == HoconType.String
            && value.TryGetString(out var text)
            && text is not null
        )
        {
            return text;
        }

        throw new SeikoException(
            $"{path}: {context}: version must be a scalar",
            "config"
        );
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

    // Mirrors the configuration view's key ordering for empty segments and
    // hierarchical prefixes, with numeric segments sorted before text segments
    // so mixed keys such as `2`, `10`, `1a` have one deterministic order.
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

        var xParts = x.Split(':', StringSplitOptions.RemoveEmptyEntries);
        var yParts = y.Split(':', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < Math.Min(xParts.Length, yParts.Length); i++)
        {
            var result = CompareSegments(xParts[i], yParts[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return xParts.Length.CompareTo(yParts.Length);
    }

    private static int CompareSegments(string x, string y)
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

    public HoconValue? Find(string name) =>
        HoconConfig.FindLast(_fields.Select(field => (field.Key, field.Value)), name);

    public string? String(string name) => HoconConfig.ReadScalar(Find(name));
}
