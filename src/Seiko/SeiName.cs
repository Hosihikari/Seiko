namespace Seiko;

internal static class SeiName
{
    private const int MaxLength = 100;

    // Package names follow NuGet's restricted ASCII ID shape, bounded so a
    // name can never carry the `@` that separates a relation from its range
    // (lock-format-v3 §6.2). Names also become file names under sei/ in a
    // source, so a trailing dot stays forbidden for portability.
    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength)
        {
            return false;
        }

        if (!IsStart(name[0]) || name[^1] == '.')
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!IsPart(c))
            {
                return false;
            }

            if (
                i > 0
                && ((c == '.' && name[i - 1] == '.') || (c == '-' && name[i - 1] == '-'))
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsStart(char c) => IsAsciiLetterOrDigit(c) || c == '_';

    private static bool IsPart(char c) => IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_';

    private static bool IsAsciiLetterOrDigit(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';
}
