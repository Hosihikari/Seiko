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

    public static HoconValue? FindField(HoconObject source, string name)
    {
        HoconValue? found = null;
        foreach (var pair in source)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                found = pair.Value.Value;
            }
        }

        return found;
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
            var xIsNumber = int.TryParse(
                xParts[i],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var xNumber
            );
            var yIsNumber = int.TryParse(
                yParts[i],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var yNumber
            );
            var result =
                xIsNumber && yIsNumber
                    ? xNumber.CompareTo(yNumber)
                    : string.Compare(xParts[i], yParts[i], StringComparison.OrdinalIgnoreCase);
            if (result != 0)
            {
                return result;
            }
        }

        return xParts.Length.CompareTo(yParts.Length);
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
