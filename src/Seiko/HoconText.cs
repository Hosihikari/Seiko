using System.Text;

namespace Seiko;

internal sealed class HoconDocument
{
    public HoconDocument(
        string text,
        bool rootBraced,
        int rootClose,
        List<HoconMember> members,
        List<string> trailingComments
    )
    {
        Text = text;
        RootBraced = rootBraced;
        RootClose = rootClose;
        Members = members;
        TrailingComments = trailingComments;
    }

    public string Text { get; }
    public bool RootBraced { get; }
    public int RootClose { get; }
    public List<HoconMember> Members { get; }
    public List<string> TrailingComments { get; }
}

internal sealed class HoconKey
{
    public HoconKey(List<string> segments, int start, int end)
    {
        Segments = segments;
        Start = start;
        End = end;
    }

    public List<string> Segments { get; }
    public int Start { get; }
    public int End { get; }
}

internal sealed class HoconMember
{
    public HoconMember(
        HoconKey key,
        string op,
        HoconValueNode value,
        List<string> leadingComments,
        string? trailingComment
    )
    {
        Key = key;
        Operator = op;
        Value = value;
        LeadingComments = leadingComments;
        TrailingComment = trailingComment;
    }

    public HoconKey Key { get; }
    public string Operator { get; }
    public HoconValueNode Value { get; }
    public List<string> LeadingComments { get; }
    public string? TrailingComment { get; }
}

internal sealed class HoconArrayItem
{
    public HoconArrayItem(
        HoconValueNode value,
        List<string> leadingComments,
        string? trailingComment
    )
    {
        Value = value;
        LeadingComments = leadingComments;
        TrailingComment = trailingComment;
    }

    public HoconValueNode Value { get; }
    public List<string> LeadingComments { get; }
    public string? TrailingComment { get; }
}

internal abstract class HoconValueNode
{
    protected HoconValueNode(int start, int end)
    {
        Start = start;
        End = end;
    }

    public int Start { get; }
    public int End { get; }
    public string Raw(string text) => text[Start..End];
}

internal sealed class HoconScalarNode : HoconValueNode
{
    public HoconScalarNode(int start, int end)
        : base(start, end) { }
}

internal sealed class HoconObjectNode : HoconValueNode
{
    public HoconObjectNode(int start, int end, List<HoconMember> members)
        : base(start, end)
    {
        Members = members;
    }

    public List<HoconMember> Members { get; }
}

internal sealed class HoconArrayNode : HoconValueNode
{
    public HoconArrayNode(
        int start,
        int end,
        List<HoconArrayItem> items,
        List<string> trailingComments
    )
        : base(start, end)
    {
        Items = items;
        TrailingComments = trailingComments;
    }

    public List<HoconArrayItem> Items { get; }
    public List<string> TrailingComments { get; }
}

internal sealed class HoconConcatNode : HoconValueNode
{
    public HoconConcatNode(int start, int end, List<HoconValueNode> parts)
        : base(start, end)
    {
        Parts = parts;
    }

    public List<HoconValueNode> Parts { get; }
}

// HOCON syntax tree scanner used by the config writer. It supports the same
// declaration layouts the reader accepts (root braces, dotted paths, `+=`,
// collection concatenation, comments, substitutions and quoted keys) and
// records exact source spans, so editing one declaration keeps every other
// declaration and comment byte for byte intact.
internal static class HoconText
{
    public static HoconDocument ParseDocument(string text)
    {
        var index = 0;
        if (index < text.Length && text[index] == '\uFEFF')
        {
            index++;
        }

        var leading = SkipTriviaComments(text, ref index);
        var rootBraced = false;
        if (index < text.Length && text[index] == '{')
        {
            rootBraced = true;
            index++;
        }

        var members = ParseMembers(text, ref index, rootBraced ? '}' : '\0', out var trailing);
        var rootClose = index;
        if (rootBraced)
        {
            if (index >= text.Length || text[index] != '}')
            {
                throw new FormatException($"unterminated root object at offset {index}");
            }

            rootClose = index;
            index++;
        }

        return new HoconDocument(
            text,
            rootBraced,
            rootClose,
            members,
            leading.Concat(trailing).ToList()
        );
    }

    private static List<HoconMember> ParseMembers(
        string text,
        ref int index,
        char close,
        out List<string> trailingComments
    )
    {
        var members = new List<HoconMember>();
        var trailing = new List<string>();
        while (true)
        {
            var leading = SkipTriviaComments(text, ref index);
            if (index >= text.Length)
            {
                if (close != '\0')
                {
                    throw new FormatException($"unterminated '{close}' at offset {index}");
                }

                trailing = leading;
                trailingComments = trailing;
                return members;
            }

            if (close != '\0' && text[index] == close)
            {
                trailingComments = leading;
                return members;
            }

            if (text[index] == '}')
            {
                throw new FormatException($"unexpected '}}' at offset {index}");
            }

            var member = ParseMember(text, ref index, leading);
            members.Add(member);
            CaptureTrailingComment(text, ref index, out var trailingComment);
            if (trailingComment is not null)
            {
                members[^1] = new HoconMember(
                    member.Key,
                    member.Operator,
                    member.Value,
                    member.LeadingComments,
                    trailingComment
                );
            }
        }
    }

    private static HoconMember ParseMember(
        string text,
        ref int index,
        List<string> leadingComments
    )
    {
        var key = ParseKeyPath(text, ref index);
        index = SkipSpaces(text, index);
        if (index >= text.Length)
        {
            throw new FormatException($"missing value for '{string.Join('.', key.Segments)}'");
        }

        string op;
        if (text[index] == '=' || text[index] == ':')
        {
            op = text[index].ToString();
            index++;
            index = SkipSpaces(text, index);
        }
        else if (text[index] == '+' && index + 1 < text.Length && text[index + 1] == '=')
        {
            op = "+=";
            index += 2;
            index = SkipSpaces(text, index);
        }
        else if (text[index] == '{')
        {
            op = "{";
        }
        else
        {
            throw new FormatException(
                $"expected '=' or ':' after '{string.Join('.', key.Segments)}' at offset {index}"
            );
        }

        if (index >= text.Length)
        {
            throw new FormatException($"missing value for '{string.Join('.', key.Segments)}'");
        }

        var value = ParseValueExpression(text, ref index);
        return new HoconMember(key, op, value, leadingComments, null);
    }

    private static HoconKey ParseKeyPath(string text, ref int index)
    {
        var start = index;
        var end = index;
        var segments = new List<string>();
        while (true)
        {
            string segment;
            if (index < text.Length && text[index] == '"')
            {
                (segment, index) = ParseQuoted(text, index);
            }
            else
            {
                var segmentStart = index;
                while (index < text.Length)
                {
                    var current = text[index];
                    if (
                        char.IsWhiteSpace(current)
                        || current is '.' or '=' or ':' or '{' or '}' or '[' or ']' or ','
                            or '#'
                        || (
                            current == '+'
                            && index + 1 < text.Length
                            && text[index + 1] == '='
                        )
                        || IsLineComment(text, index)
                    )
                    {
                        break;
                    }

                    index++;
                }

                if (index == segmentStart)
                {
                    throw new FormatException($"expected a field name at offset {index}");
                }

                segment = text[segmentStart..index];
            }

            segments.Add(segment);
            end = index;
            var save = index;
            var look = SkipSpaces(text, index);
            if (look < text.Length && text[look] == '.')
            {
                index = SkipSpaces(text, look + 1);
                continue;
            }

            index = save;
            break;
        }

        return new HoconKey(segments, start, end);
    }

    private static HoconValueNode ParseValueExpression(string text, ref int index)
    {
        var start = index;
        var parts = new List<HoconValueNode>();
        while (true)
        {
            parts.Add(ParseValueTerm(text, ref index));
            var look = SkipSpaces(text, index);
            if (look >= text.Length)
            {
                break;
            }

            var current = text[look];
            if (
                current is '\n' or '\r' or ',' or '}' or ']' or '#'
                || IsLineComment(text, look)
            )
            {
                break;
            }

            index = look;
        }

        index = parts[^1].End;
        return parts.Count == 1
            ? parts[0]
            : new HoconConcatNode(start, parts[^1].End, parts);
    }

    private static HoconValueNode ParseValueTerm(string text, ref int index)
    {
        var start = index;
        var current = text[index];
        if (current == '{')
        {
            return ParseObject(text, ref index);
        }

        if (current == '[')
        {
            return ParseArray(text, ref index);
        }

        if (current == '"')
        {
            var (_, next) = ParseQuoted(text, index);
            index = next;
            return new HoconScalarNode(start, index);
        }

        if (current == '$' && index + 1 < text.Length && text[index + 1] == '{')
        {
            index = ScanSubstitution(text, index + 1);
            return new HoconScalarNode(start, index);
        }

        var lastSignificant = start;
        while (index < text.Length)
        {
            current = text[index];
            if (current is '\n' or '\r' or ',' or '}' or ']' or '#')
            {
                break;
            }

            if (IsLineComment(text, index) && (index == 0 || text[index - 1] != ':'))
            {
                break;
            }

            if (
                current is '"' or '$'
                && (
                    current == '"'
                    || (index + 1 < text.Length && text[index + 1] == '{')
                )
            )
            {
                break;
            }

            index++;
            if (!char.IsWhiteSpace(current))
            {
                lastSignificant = index;
            }
        }

        if (lastSignificant == start)
        {
            throw new FormatException($"empty value at offset {start}");
        }

        index = lastSignificant;
        return new HoconScalarNode(start, index);
    }

    private static HoconObjectNode ParseObject(string text, ref int index)
    {
        var start = index;
        index++;
        var members = ParseMembers(text, ref index, '}', out var trailing);
        if (index >= text.Length || text[index] != '}')
        {
            throw new FormatException($"unterminated object at offset {start}");
        }

        index++;
        return new HoconObjectNode(start, index, members);
    }

    private static HoconArrayNode ParseArray(string text, ref int index)
    {
        var start = index;
        index++;
        var items = new List<HoconArrayItem>();
        var trailing = new List<string>();
        while (true)
        {
            var leading = SkipTriviaComments(text, ref index);
            if (index >= text.Length)
            {
                throw new FormatException($"unterminated array at offset {start}");
            }

            if (text[index] == ']')
            {
                trailing = leading;
                index++;
                break;
            }

            var value = ParseValueExpression(text, ref index);
            CaptureTrailingComment(text, ref index, out var comment);
            items.Add(new HoconArrayItem(value, leading, comment));
        }

        return new HoconArrayNode(start, index, items, trailing);
    }

    private static void CaptureTrailingComment(
        string text,
        ref int index,
        out string? comment
    )
    {
        comment = null;
        var look = SkipSpaces(text, index);
        if (look >= text.Length || (text[look] != '#' && !IsLineComment(text, look)))
        {
            return;
        }

        var start = look;
        while (look < text.Length && text[look] != '\n')
        {
            look++;
        }

        comment = text[start..look].TrimEnd('\r');
        index = look;
    }

    private static List<string> SkipTriviaComments(string text, ref int index)
    {
        var comments = new List<string>();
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
                var start = index;
                while (index < text.Length && text[index] != '\n')
                {
                    index++;
                }

                comments.Add(text[start..index].TrimEnd('\r'));
                continue;
            }

            break;
        }

        return comments;
    }

    private static int SkipSpaces(string text, int index)
    {
        while (index < text.Length && text[index] is ' ' or '\t')
        {
            index++;
        }

        return index;
    }

    private static bool IsLineComment(string text, int index) =>
        index + 1 < text.Length && text[index] == '/' && text[index + 1] == '/';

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
