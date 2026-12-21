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
}
