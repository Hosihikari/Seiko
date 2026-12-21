using System.Text;

namespace Seiko;

internal readonly record struct HoconFieldSpan(string Key, int Start, int End, int ValueStart)
{
    public string Raw(string text) => text[Start..End];
}

// Minimal top-level HOCON scanner used by the config writer to replace only
// the edited declarations while keeping every unedited declaration byte for
// byte intact. The HOCON parser still validates and evaluates the result; this
// scanner only locates top-level fields and their source extents.
internal static class HoconText
{
    public static List<HoconFieldSpan> TopLevelFields(string text)
    {
        var fields = new List<HoconFieldSpan>();
        var index = SkipTrivia(text, 0);
        var rootBraced = false;
        if (index < text.Length && text[index] == '{')
        {
            rootBraced = true;
            index++;
        }

        while (true)
        {
            index = SkipTrivia(text, index);
            if (index >= text.Length)
            {
                break;
            }

            var current = text[index];
            if (current == ',')
            {
                index++;
                continue;
            }

            if (current == '}')
            {
                if (rootBraced)
                {
                    break;
                }

                throw new FormatException($"unexpected '}}' at offset {index}");
            }

            var start = index;
            var (key, afterKey) = ParseKey(text, index);
            index = SkipTrivia(text, afterKey);
            if (index >= text.Length)
            {
                throw new FormatException($"missing value for '{key}'");
            }

            if (text[index] is '=' or ':')
            {
                index = SkipTrivia(text, index + 1);
            }
            else if (text[index] != '{')
            {
                throw new FormatException(
                    $"expected '=' or ':' after '{key}' at offset {index}"
                );
            }

            if (index >= text.Length)
            {
                throw new FormatException($"missing value for '{key}'");
            }

            var valueStart = index;
            var end = ScanValue(text, index, rootBraced);
            if (end <= index)
            {
                throw new FormatException($"empty value for '{key}' at offset {index}");
            }

            fields.Add(new HoconFieldSpan(key, start, end, valueStart));
            index = end;
        }

        return fields;
    }

    // Raw object items of a top-level array value. Used by the source writer
    // to keep untouched source entries verbatim, including substitutions and
    // comments inside them.
    public static List<string> ArrayObjectItems(string text, int valueStart)
    {
        var items = new List<string>();
        if (valueStart >= text.Length || text[valueStart] != '[')
        {
            return items;
        }

        var index = valueStart + 1;
        while (true)
        {
            index = SkipTrivia(text, index);
            if (index >= text.Length || text[index] == ']')
            {
                return items;
            }

            if (text[index] == '{')
            {
                var end = ScanBalanced(text, index);
                items.Add(text[index..end]);
                index = end;
                continue;
            }

            if (text[index] is '[')
            {
                index = ScanBalanced(text, index);
                continue;
            }

            var scalarEnd = ScanValue(text, index, rootBraced: false);
            index = scalarEnd > index ? scalarEnd : index + 1;
        }
    }

    private static int SkipTrivia(string text, int index)
    {
        while (index < text.Length)
        {
            var current = text[index];
            if (char.IsWhiteSpace(current) || current == ',')
            {
                index++;
                continue;
            }

            if (current == '#' || IsLineComment(text, index))
            {
                while (index < text.Length && text[index] != '\n')
                {
                    index++;
                }

                continue;
            }

            break;
        }

        return index;
    }

    private static bool IsLineComment(string text, int index) =>
        index + 1 < text.Length && text[index] == '/' && text[index + 1] == '/';

    private static (string Key, int Next) ParseKey(string text, int index)
    {
        if (text[index] == '"')
        {
            return ParseQuoted(text, index);
        }

        var start = index;
        while (index < text.Length)
        {
            var current = text[index];
            if (
                char.IsWhiteSpace(current)
                || current is '=' or ':' or '{' or '}' or '[' or ']' or ',' or '#' or '+'
            )
            {
                break;
            }

            if (IsLineComment(text, index))
            {
                break;
            }

            index++;
        }

        if (index == start)
        {
            throw new FormatException($"expected a field name at offset {start}");
        }

        return (text[start..index], index);
    }

    private static int ScanValue(string text, int index, bool rootBraced)
    {
        var current = text[index];
        if (current is '{' or '[')
        {
            return ScanBalanced(text, index);
        }

        var lastSignificant = index;
        while (index < text.Length)
        {
            current = text[index];
            if (current is '\n' or '\r' or ',' || current == '#')
            {
                break;
            }

            if (
                IsLineComment(text, index)
                && (
                    index == 0
                    || char.IsWhiteSpace(text[index - 1])
                    || text[index - 1] is '=' or ':' or ','
                )
            )
            {
                break;
            }

            if (rootBraced && current == '}')
            {
                break;
            }

            if (current == '"')
            {
                index = ParseQuoted(text, index).Next;
                lastSignificant = index;
                continue;
            }

            if (current == '$' && index + 1 < text.Length && text[index + 1] == '{')
            {
                index = ScanSubstitution(text, index + 1);
                lastSignificant = index;
                continue;
            }

            if (current is '{' or '[')
            {
                index = ScanBalanced(text, index);
                lastSignificant = index;
                continue;
            }

            index++;
            if (!char.IsWhiteSpace(current))
            {
                lastSignificant = index;
            }
        }

        return lastSignificant;
    }

    private static int ScanSubstitution(string text, int braceIndex)
    {
        var depth = 0;
        var index = braceIndex;
        while (index < text.Length)
        {
            var current = text[index];
            if (current == '"')
            {
                index = ParseQuoted(text, index).Next;
                continue;
            }

            if (current == '{')
            {
                depth++;
            }
            else if (current == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return index + 1;
                }
            }

            index++;
        }

        throw new FormatException($"unterminated substitution at offset {braceIndex}");
    }

    private static int ScanBalanced(string text, int start)
    {
        var stack = new Stack<char>();
        var index = start;
        while (index < text.Length)
        {
            var current = text[index];
            if (current == '"')
            {
                index = ParseQuoted(text, index).Next;
                continue;
            }

            if (current == '#' || IsLineComment(text, index))
            {
                while (index < text.Length && text[index] != '\n')
                {
                    index++;
                }

                continue;
            }

            if (current is '{' or '[')
            {
                stack.Push(current == '{' ? '}' : ']');
                index++;
                continue;
            }

            if (current is '}' or ']')
            {
                if (stack.Count == 0 || stack.Pop() != current)
                {
                    throw new FormatException($"unbalanced '{current}' at offset {index}");
                }

                index++;
                if (stack.Count == 0)
                {
                    return index;
                }

                continue;
            }

            index++;
        }

        throw new FormatException($"unterminated value at offset {start}");
    }

    private static (string Value, int Next) ParseQuoted(string text, int start)
    {
        if (
            start + 2 < text.Length
            && text[start] == '"'
            && text[start + 1] == '"'
            && text[start + 2] == '"'
        )
        {
            var close = text.IndexOf("\"\"\"", start + 3, StringComparison.Ordinal);
            if (close < 0)
            {
                throw new FormatException($"unterminated triple-quoted string at offset {start}");
            }

            return (text[(start + 3)..close], close + 3);
        }

        var builder = new StringBuilder();
        var index = start + 1;
        while (index < text.Length)
        {
            var current = text[index];
            if (current == '"')
            {
                return (builder.ToString(), index + 1);
            }

            if (current == '\\' && index + 1 < text.Length)
            {
                var escaped = text[index + 1];
                index += 2;
                switch (escaped)
                {
                    case '"':
                    case '\\':
                    case '/':
                        builder.Append(escaped);
                        break;
                    case 'b':
                        builder.Append('\b');
                        break;
                    case 'f':
                        builder.Append('\f');
                        break;
                    case 'n':
                        builder.Append('\n');
                        break;
                    case 'r':
                        builder.Append('\r');
                        break;
                    case 't':
                        builder.Append('\t');
                        break;
                    case 'u'
                        when index + 4 <= text.Length
                            && int.TryParse(
                                text.AsSpan(index, 4),
                                System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out var code
                            ):
                        builder.Append((char)code);
                        index += 4;
                        break;
                    default:
                        builder.Append(escaped);
                        break;
                }

                continue;
            }

            builder.Append(current);
            index++;
        }

        throw new FormatException($"unterminated quoted string at offset {start}");
    }
}
