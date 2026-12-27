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
    public HoconRawExpressionPart(
        string rawText,
        HoconValueNode? node = null,
        string? sourceText = null
    )
    {
        RawText = rawText;
        Node = node;
        SourceText = sourceText ?? rawText;
    }

    public string RawText { get; }
    public HoconValueNode? Node { get; }
    public string SourceText { get; }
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
    public bool FromArray { get; set; }
    public string? DeclarationSpelling { get; set; }
}

internal sealed class HoconRawDeclarationEntry
{
    public HoconRawDeclarationEntry(
        string key,
        IReadOnlyList<HoconRawPart> parts,
        IReadOnlyList<string> leadingComments,
        string? trailingComment
    )
    {
        Key = key;
        Parts = parts.ToList();
        LeadingComments = leadingComments.ToList();
        TrailingComment = trailingComment;
    }

    public string Key { get; }
    public List<HoconRawPart> Parts { get; }
    public List<string> LeadingComments { get; }
    public string? TrailingComment { get; }
    public bool Unmaterialized { get; set; }
}

internal sealed class HoconRawDeclaration
{
    public HoconRawDeclaration(
        string spelling,
        bool fromArray,
        bool dotted,
        string? expressionText = null,
        bool? expressionObjectShape = null
    )
    {
        Spelling = spelling;
        FromArray = fromArray;
        Dotted = dotted;
        ExpressionText = expressionText;
        ExpressionObjectShape = expressionObjectShape;
    }

    public string Spelling { get; }
    public bool FromArray { get; }
    public bool Dotted { get; }
    public string? ExpressionText { get; }
    public bool? ExpressionObjectShape { get; }
    public bool IsExpression => ExpressionText is not null;
    public List<HoconRawDeclarationEntry> Entries { get; } = [];
    public List<string> TrailingComments { get; } = [];
}

internal sealed class HoconSourceExpression
{
    public HoconSourceExpression(
        string spelling,
        string rawText,
        bool? isObjectShape,
        IEnumerable<string> keys
    )
    {
        Spelling = spelling;
        RawText = rawText;
        IsObjectShape = isObjectShape;
        Keys = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
    }

    public string Spelling { get; }
    public string RawText { get; }
    public bool? IsObjectShape { get; }
    public HashSet<string> Keys { get; }
}

internal sealed class HoconRawSourceMap
{
    public Dictionary<string, HoconRawSourceEntry> Entries { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HoconRawSourceEntry> LiteralEntries { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public List<string> TrailingComments { get; } = [];
    public bool IsObjectShape { get; set; }
    public string DeclarationSpelling { get; set; } = "sources";
    public List<string> DeclarationSpellings { get; } = [];
    public Dictionary<string, bool> DeclarationObjectShapes { get; } = new(StringComparer.Ordinal);
    public string? WholeExpression { get; set; }
    public List<HoconSourceExpression> Expressions { get; } = [];
    public List<string> WholeObjectKeys { get; } = [];
    public List<HoconRawSourceEntry> ArrayEntries { get; } = [];
    public List<HoconRawDeclaration>? Declarations { get; set; }
    public HoconDocument? Document { get; set; }
    public HoconRoot? Root { get; set; }
}

// Gives the source section a syntax-preserving view. Literal objects, arrays,
// dotted paths, collection concatenation and `+=` are folded with the same
// container rules as the configuration loader, while every field keeps its raw
// expression, operator and comments. Substitutions and concatenations that
// involve them stay inside the entry (or the whole section) instead of being
// evaluated, so rewriting the section does not freeze environment values or
// lose unknown fields. The evaluated HOCON parser remains the single authority
// for the effective source model.
internal enum HoconPathPresence
{
    Absent,
    Present,
    Unknown,
}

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
        public ArrayContribution(List<RawItemDefinition> items, List<string> trailingComments)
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

        var map = new HoconRawSourceMap { Document = document, Root = parsed };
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
        void RecordLiteral(RawContribution contribution, string spelling)
        {
            switch (contribution)
            {
                case ObjectContribution obj:
                    foreach (var definition in obj.Definitions)
                    {
                        var entry = ConvertDefinition(definition);
                        entry.DeclarationSpelling = spelling;
                        MergeLiteral(map, entry);
                    }

                    break;
                case ArrayContribution array:
                    for (var i = 0; i < array.Items.Count; i++)
                    {
                        var entry = new HoconRawSourceEntry(
                            i.ToString(CultureInfo.InvariantCulture)
                        );
                        entry.FromArray = true;
                        entry.DeclarationSpelling = spelling;
                        entry.Parts.AddRange(array.Items[i].Parts);
                        MergeLiteral(map, entry);
                    }

                    break;
            }
        }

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
                    RecordLiteral(obj, spelling);
                    AddContribution(obj, trackPhysicalArrayOrder: false);
                    break;
                case ArrayContribution array:
                    map.DeclarationObjectShapes[spelling] = false;
                    RecordLiteral(array, spelling);
                    AddContribution(array, trackPhysicalArrayOrder: true);
                    break;
                case ExpressionContribution expr:
                    if (!hasOtherContributions && expressionCount == 1)
                    {
                        map.WholeExpression = expr.RawText;
                    }

                    bool? expressionShape = null;
                    var expressionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (
                        TryResolveWholeExpressionContribution(
                            document,
                            expr.RawText,
                            out var resolved
                        )
                    )
                    {
                        if (resolved is ObjectContribution objContribution)
                        {
                            expressionShape = true;
                            map.DeclarationObjectShapes[spelling] = true;
                            foreach (var definition in objContribution.Definitions)
                            {
                                if (definition.KeySegments.Count > 0)
                                {
                                    expressionKeys.Add(definition.KeySegments[0]);
                                }
                            }
                        }
                        else if (resolved is ArrayContribution arrayContribution)
                        {
                            expressionShape = false;
                            map.DeclarationObjectShapes[spelling] = false;
                            for (var i = 0; i < arrayContribution.Items.Count; i++)
                            {
                                expressionKeys.Add(i.ToString(CultureInfo.InvariantCulture));
                            }
                        }

                        AddContribution(resolved, trackPhysicalArrayOrder: false);
                    }

                    map.Expressions.Add(
                        new HoconSourceExpression(
                            spelling,
                            expr.RawText,
                            expressionShape,
                            expressionKeys
                        )
                    );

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

        var evaluation = new SourceEvaluation(document, parsed);
        foreach (var entry in map.ArrayEntries)
        {
            entry.Unmaterialized = !IsMaterializedEntry(entry, evaluation);
        }

        foreach (var entry in map.Entries.Values)
        {
            entry.Unmaterialized = !IsMaterializedEntry(entry, evaluation);
        }

        foreach (var entry in map.LiteralEntries.Values)
        {
            entry.Unmaterialized = map.Entries.TryGetValue(entry.Key, out var merged)
                ? merged.Unmaterialized
                : !IsMaterializedEntry(entry, evaluation);
        }

        if (TryReadDeclarations(document, evaluation, out var declarations))
        {
            map.Declarations = declarations;
        }

        return map;
    }

    private static bool TryReadDeclarations(
        HoconDocument document,
        SourceEvaluation evaluation,
        out List<HoconRawDeclaration> declarations
    )
    {
        declarations = [];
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

            if (member.Operator == "+=")
            {
                return false;
            }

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
                var declaration = new HoconRawDeclaration(segments[0], false, true);
                var entry = ConvertDefinition(definition);
                declaration.Entries.Add(
                    CreateDeclarationEntry(entry, evaluation)
                );
                declarations.Add(declaration);
                continue;
            }

            if (TryFoldObjectDefinitions(member.Value, document.Text, out var definitions))
            {
                var declaration = new HoconRawDeclaration(segments[0], false, false);
                foreach (var definition in definitions)
                {
                    declaration.Entries.Add(
                        CreateDeclarationEntry(ConvertDefinition(definition), evaluation)
                    );
                }

                declaration.TrailingComments.AddRange(
                    ResolveObjectTrailingComments(
                        member.Value,
                        document.Text,
                        document,
                        new PathResolutionState()
                    )
                );
                declarations.Add(declaration);
                continue;
            }

            if (
                TryFoldArrayItems(
                    member.Value,
                    document.Text,
                    out var items,
                    out var trailingComments
                )
            )
            {
                var declaration = new HoconRawDeclaration(segments[0], true, false);
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var entry = new HoconRawDeclarationEntry(
                        i.ToString(CultureInfo.InvariantCulture),
                        item.Parts,
                        item.LeadingComments,
                        item.TrailingComment
                    )
                    {
                        Unmaterialized = !IsMaterializedParts(item.Parts, evaluation),
                    };
                    declaration.Entries.Add(entry);
                }

                declaration.TrailingComments.AddRange(trailingComments);
                declarations.Add(declaration);
                continue;
            }

            var expressionText = member.Value.Raw(document.Text);
            bool? expressionObjectShape = null;
            var expressionEntries = new List<HoconRawDeclarationEntry>();
            if (
                TryResolveWholeExpressionContribution(
                    document,
                    expressionText,
                    out var resolved
                )
            )
            {
                if (resolved is ObjectContribution expressionObject)
                {
                    expressionObjectShape = true;
                    foreach (var definition in expressionObject.Definitions)
                    {
                        expressionEntries.Add(
                            CreateDeclarationEntry(ConvertDefinition(definition), evaluation)
                        );
                    }
                }
                else if (resolved is ArrayContribution expressionArray)
                {
                    expressionObjectShape = false;
                    for (var i = 0; i < expressionArray.Items.Count; i++)
                    {
                        var item = expressionArray.Items[i];
                        expressionEntries.Add(
                            new HoconRawDeclarationEntry(
                                i.ToString(CultureInfo.InvariantCulture),
                                item.Parts,
                                item.LeadingComments,
                                item.TrailingComment
                            )
                            {
                                Unmaterialized = !IsMaterializedParts(item.Parts, evaluation),
                            }
                        );
                    }
                }
            }

            var expressionDeclaration = new HoconRawDeclaration(
                segments[0],
                false,
                false,
                expressionText,
                expressionObjectShape
            );
            expressionDeclaration.Entries.AddRange(expressionEntries);
            declarations.Add(expressionDeclaration);
        }

        return true;
    }

    private static IEnumerable<(HoconRawDeclarationEntry Entry, bool Optional)> ReadMemberEntries(
        HoconMember member,
        SourceEvaluation evaluation,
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
            var entry = ConvertDefinition(definition);
            yield return (
                CreateDeclarationEntry(entry, evaluation),
                IsOptionalOnlyParts(entry.Parts)
            );
            yield break;
        }

        if (TryFoldObjectDefinitions(member.Value, document.Text, out var definitions))
        {
            foreach (var definition in definitions)
            {
                var entry = ConvertDefinition(definition);
                yield return (
                    CreateDeclarationEntry(entry, evaluation),
                    IsOptionalOnlyParts(entry.Parts)
                );
            }

            yield break;
        }

        if (
            TryFoldArrayItems(
                member.Value,
                document.Text,
                out var items,
                out _
            )
        )
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var entry = new HoconRawDeclarationEntry(
                    i.ToString(CultureInfo.InvariantCulture),
                    item.Parts,
                    item.LeadingComments,
                    item.TrailingComment
                )
                {
                    Unmaterialized = !IsMaterializedParts(item.Parts, evaluation),
                };
                yield return (entry, IsOptionalOnlyParts(item.Parts));
            }

            yield break;
        }

        var expressionText = member.Value.Raw(document.Text);
        if (
            TryResolveWholeExpressionContribution(
                document,
                expressionText,
                out var resolved
            )
        )
        {
            if (resolved is ObjectContribution expressionObject)
            {
                foreach (var definition in expressionObject.Definitions)
                {
                    var entry = ConvertDefinition(definition);
                    yield return (
                        CreateDeclarationEntry(entry, evaluation),
                        IsOptionalOnlyParts(entry.Parts)
                    );
                }
            }
            else if (resolved is ArrayContribution expressionArray)
            {
                for (var i = 0; i < expressionArray.Items.Count; i++)
                {
                    var item = expressionArray.Items[i];
                    var entry = new HoconRawDeclarationEntry(
                        i.ToString(CultureInfo.InvariantCulture),
                        item.Parts,
                        item.LeadingComments,
                        item.TrailingComment
                    )
                    {
                        Unmaterialized = !IsMaterializedParts(item.Parts, evaluation),
                    };
                    yield return (entry, IsOptionalOnlyParts(item.Parts));
                }
            }
        }
    }

    private static HoconRawDeclarationEntry CreateDeclarationEntry(
        HoconRawSourceEntry entry,
        SourceEvaluation evaluation
    ) =>
        new(entry.Key, entry.Parts, entry.LeadingComments, entry.TrailingComment)
        {
            Unmaterialized = !IsMaterializedEntry(entry, evaluation),
        };

    private static bool IsMaterializedEntry(HoconRawSourceEntry entry, SourceEvaluation evaluation) =>
        entry.Parts.Count == 0 || IsMaterializedParts(entry.Parts, evaluation);

    private static bool IsMaterializedParts(
        IReadOnlyList<HoconRawPart> parts,
        SourceEvaluation evaluation
    )
    {
        foreach (var part in parts)
        {
            if (part is not HoconRawExpressionPart expression)
            {
                return true;
            }

            if (evaluation.IsMaterialized(expression))
            {
                return true;
            }
        }

        return false;
    }

    // Evaluates each raw contribution against the effective HOCON document that
    // was already parsed for the configuration. Optional substitutions resolve
    // in that document, with the parser's environment fallback, without any
    // synthetic declaration or key that could collide with user fields.
    private sealed class SourceEvaluation
    {
        private readonly HoconRoot? _root;
        private readonly Dictionary<string, bool> _resolved = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _null = new(StringComparer.Ordinal);

        public SourceEvaluation(HoconDocument document, HoconRoot? parsed)
        {
            if (parsed is not null)
            {
                _root = parsed;
                return;
            }

            try
            {
                _root = HoconConfig.Parse(document.Text);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                _root = null;
            }
        }

        private SourceEvaluation(HoconRoot root)
        {
            _root = root;
        }

        public static bool EntryHasNullOptional(HoconRawSourceEntry entry, HoconRoot? root)
        {
            if (root is null)
            {
                return false;
            }

            var evaluation = new SourceEvaluation(root);
            foreach (var part in entry.Parts)
            {
                if (
                    part is HoconRawExpressionPart expression
                    && expression.Node is not null
                    && evaluation.HasNullOptionalNode(expression.Node, expression.SourceText)
                )
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasNullOptionalNode(HoconValueNode node, string text)
        {
            switch (node)
            {
                case HoconConcatNode concat:
                    foreach (var part in concat.Parts)
                    {
                        if (HasNullOptionalNode(part, text))
                        {
                            return true;
                        }
                    }

                    return false;
                case HoconScalarNode:
                    var raw = node.Raw(text).Trim();
                    return IsOptionalSubstitutionRaw(raw) && IsNullSubstitution(raw);
                default:
                    return false;
            }
        }

        private bool IsNullSubstitution(string raw)
        {
            var trimmed = raw.Trim();
            var inner = trimmed[2..^1].Trim();
            if (inner.StartsWith('?'))
            {
                inner = inner[1..].Trim();
            }

            if (_null.TryGetValue(inner, out var isNull))
            {
                return isNull;
            }

            try
            {
                if (
                    HoconPath.TryParse(inner, out var path)
                    && _root is not null
                    && _root.HasPath(path)
                )
                {
                    var value = _root.GetValue(path);
                    isNull = value is null || IsNullValue(value);
                }
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                isNull = false;
            }

            _null[inner] = isNull;
            return isNull;
        }

        public bool IsMaterialized(HoconRawExpressionPart expression) =>
            expression.Node is null ? true : EvaluateNode(expression.Node, expression.SourceText);

        public bool EvaluateNode(HoconValueNode node, string text)
        {
            switch (node)
            {
                case HoconObjectNode obj:
                    return obj.Members.Count > 0;
                case HoconArrayNode:
                    return true;
                case HoconConcatNode concat:
                    foreach (var part in concat.Parts)
                    {
                        if (EvaluateNode(part, text))
                        {
                            return true;
                        }
                    }

                    return false;
                case HoconScalarNode:
                    var raw = node.Raw(text).Trim();
                    return !IsOptionalSubstitutionRaw(raw) || IsSubstitutionPresent(raw);
                default:
                    return true;
            }
        }

        private bool IsSubstitutionPresent(string raw)
        {
            var trimmed = raw.Trim();
            var inner = trimmed[2..^1].Trim();
            if (inner.StartsWith('?'))
            {
                inner = inner[1..].Trim();
            }

            if (_resolved.TryGetValue(inner, out var resolved))
            {
                return resolved;
            }

            try
            {
                if (HoconPath.TryParse(inner, out var path))
                {
                    if (_root is not null && _root.HasPath(path))
                    {
                        var value = _root.GetValue(path);
                        resolved = value is not null && !IsNullValue(value);
                    }
                    else
                    {
                        resolved = Environment.GetEnvironmentVariable(path.Value) is not null;
                    }
                }
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                resolved = false;
            }

            _resolved[inner] = resolved;
            return resolved;
        }

        private static bool IsNullValue(HoconValue value) =>
            value.Children.Any(child => child is HoconNull);
    }

    public static bool HasNullOptionalSubstitution(
        HoconRawSourceEntry entry,
        HoconRoot? root
    ) => SourceEvaluation.EntryHasNullOptional(entry, root);

    // Source entries whose declarations consist solely of optional
    // substitutions may currently resolve to an empty value. They are pending
    // declarations rather than invalid empty entries: the loader ignores them
    // until a definition gives them source fields, and the writer keeps their
    // text so future definitions still contribute.
    public static HashSet<string> PendingOptionalEntryKeys(
        HoconDocument document,
        HoconRoot? parsed = null
    )
    {
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var evaluation = new SourceEvaluation(document, parsed);
        var allOptional = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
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

            if (member.Operator == "+=")
            {
                continue;
            }

            foreach (var (entry, optional) in ReadMemberEntries(member, evaluation, document))
            {
                allOptional[entry.Key] = allOptional.TryGetValue(entry.Key, out var previous)
                    ? previous && optional
                    : optional;
            }
        }

        foreach (var pair in allOptional)
        {
            if (pair.Value)
            {
                pending.Add(pair.Key);
            }
        }

        return pending;
    }

    public static bool IsOptionalOnlyParts(IReadOnlyList<HoconRawPart> parts)
    {
        if (parts.Count == 0)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (
                part is not HoconRawExpressionPart expression
                || expression.Node is null
                || !IsOptionalOnlyNode(expression.Node, expression.SourceText)
            )
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOptionalOnlyNode(HoconValueNode node, string text)
    {
        switch (node)
        {
            case HoconScalarNode scalar:
                return IsOptionalSubstitutionRaw(scalar.Raw(text));
            case HoconConcatNode concat:
                return concat.Parts.Count > 0
                    && concat.Parts.All(part => IsOptionalOnlyNode(part, text));
            default:
                return false;
        }
    }

    // Independent syntax-level fingerprint of currently unmaterialized optional
    // source declarations. The write guard compares it before and after an edit
    // so a gap in the raw source model cannot silently drop a future source.
    public static List<string> UnmaterializedDeclarationSignatures(
        HoconDocument document,
        HoconRoot root
    )
    {
        var evaluation = new SourceEvaluation(document, root);
        var signatures = new List<string>();
        var text = document.Text;
        void CollectEntry(HoconValueNode node)
        {
            if (!evaluation.EvaluateNode(node, text))
            {
                CollectOptionalSubstitutions(node, text, signatures);
            }
        }

        void Walk(HoconValueNode node)
        {
            switch (node)
            {
                case HoconObjectNode obj:
                    foreach (var child in obj.Members)
                    {
                        if (child.Key.Segments.Count == 1)
                        {
                            CollectEntry(child.Value);
                        }
                    }

                    break;
                case HoconArrayNode array:
                    foreach (var item in array.Items)
                    {
                        CollectEntry(item.Value);
                    }

                    break;
                case HoconConcatNode concat:
                    foreach (var part in concat.Parts)
                    {
                        if (part is HoconObjectNode or HoconArrayNode or HoconConcatNode)
                        {
                            Walk(part);
                        }
                        else if (!evaluation.EvaluateNode(part, text))
                        {
                            CollectOptionalSubstitutions(part, text, signatures);
                        }
                    }

                    break;
                default:
                    CollectEntry(node);
                    break;
            }
        }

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

            if (segments.Count == 1)
            {
                Walk(member.Value);
            }
            else if (segments.Count == 2)
            {
                CollectEntry(member.Value);
            }
        }

        signatures.Sort(StringComparer.Ordinal);
        return signatures;
    }

    private static void CollectOptionalSubstitutions(
        HoconValueNode node,
        string text,
        List<string> signatures
    )
    {
        switch (node)
        {
            case HoconConcatNode concat:
                foreach (var part in concat.Parts)
                {
                    CollectOptionalSubstitutions(part, text, signatures);
                }

                break;
            case HoconScalarNode:
                var raw = node.Raw(text).Trim();
                if (!IsOptionalSubstitutionRaw(raw))
                {
                    break;
                }

                var inner = raw[2..^1].Trim();
                if (inner.StartsWith('?'))
                {
                    inner = inner[1..].Trim();
                }

                signatures.Add(inner);
                break;
        }
    }

    private static bool IsOptionalSubstitutionRaw(string raw)
    {
        var trimmed = raw.Trim();
        return trimmed.Length >= 5
            && trimmed.StartsWith("${?", StringComparison.Ordinal)
            && trimmed.EndsWith('}');
    }

    public static bool IsPureOptionalSubstitution(string expression) =>
        IsOptionalSubstitutionRaw(expression);

    public static bool HasTopLevelOptionalSubstitution(
        string expression,
        HoconDocument? sourceDocument = null
    )
    {
        const string prefix = "sources = ";
        var synthetic = prefix + expression;
        HoconDocument document;
        try
        {
            document = HoconText.ParseDocument(synthetic);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            // Unknown syntax cannot prove that a future optional contribution
            // will stay below fixed keys, so treat it as unresolved.
            return true;
        }

        if (document.Members.Count != 1)
        {
            return true;
        }

        return DependsOnTopLevelOptional(
            document.Members[0].Value,
            synthetic,
            sourceDocument,
            new OptionalDependencyState()
        );
    }

    private sealed class OptionalDependencyState
    {
        public HashSet<DependencyPathKey> Active { get; } = [];
        public Dictionary<DependencyPathKey, (bool Found, bool DependsOnOptional)> Completed { get; } = [];
    }

    private sealed class DependencyPathKey : IEquatable<DependencyPathKey>
    {
        private readonly string[] _segments;
        private readonly int _hashCode;

        public DependencyPathKey(IReadOnlyList<string> segments)
        {
            _segments = [.. segments];
            var hash = new HashCode();
            foreach (var segment in _segments)
            {
                hash.Add(segment, StringComparer.Ordinal);
            }

            _hashCode = hash.ToHashCode();
        }

        public bool Equals(DependencyPathKey? other)
        {
            if (other is null || _segments.Length != other._segments.Length)
            {
                return false;
            }

            for (var index = 0; index < _segments.Length; index++)
            {
                if (!string.Equals(_segments[index], other._segments[index], StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is DependencyPathKey other && Equals(other);

        public override int GetHashCode() => _hashCode;
    }

    private static bool DependsOnTopLevelOptional(
        HoconValueNode node,
        string text,
        HoconDocument? sourceDocument,
        OptionalDependencyState state
    )
    {
        switch (node)
        {
            case HoconConcatNode concat:
                return concat.Parts.Any(part =>
                    DependsOnTopLevelOptional(part, text, sourceDocument, state)
                );
            case HoconScalarNode scalar:
                var raw = scalar.Raw(text).Trim();
                if (IsOptionalSubstitutionRaw(raw))
                {
                    return true;
                }

                if (!TryResolveSimpleSubstitution(raw, out var segments))
                {
                    return false;
                }

                if (sourceDocument is null)
                {
                    return true;
                }

                var (found, dependsOnOptional) = ResolvePathDependency(
                    sourceDocument,
                    segments,
                    state
                );
                return !found || dependsOnOptional;
            case HoconObjectNode:
                // Optional values nested under fixed object keys stay confined
                // to those keys when a new top-level source key is appended.
                return false;
            case HoconArrayNode array:
                return array.Items.Any(item =>
                    DependsOnTopLevelOptional(item.Value, text, sourceDocument, state)
                );
            default:
                return true;
        }
    }

    private static (bool Found, bool DependsOnOptional) ResolvePathDependency(
        HoconDocument sourceDocument,
        IReadOnlyList<string> path,
        OptionalDependencyState state
    )
    {
        if (path.Count == 0)
        {
            return (false, false);
        }

        var key = new DependencyPathKey(path);
        if (state.Active.Contains(key))
        {
            return (true, true);
        }

        if (state.Completed.TryGetValue(key, out var completed))
        {
            return completed;
        }

        state.Active.Add(key);
        try
        {
            var result = FindPathDependency(
                sourceDocument,
                sourceDocument.Members,
                path,
                0,
                state
            );
            state.Completed[key] = result;
            return result;
        }
        finally
        {
            state.Active.Remove(key);
        }
    }

    private static (bool Found, bool DependsOnOptional) FindPathDependency(
        HoconDocument sourceDocument,
        IReadOnlyList<HoconMember> members,
        IReadOnlyList<string> path,
        int offset,
        OptionalDependencyState state
    )
    {
        var found = false;
        foreach (var member in members)
        {
            var segments = member.Key.Segments;
            if (segments.Count == 0 || offset + segments.Count > path.Count)
            {
                continue;
            }

            var matches = true;
            for (var i = 0; i < segments.Count; i++)
            {
                if (
                    !string.Equals(
                        segments[i],
                        path[offset + i],
                        StringComparison.Ordinal
                    )
                )
                {
                    matches = false;
                    break;
                }
            }

            if (!matches)
            {
                continue;
            }

            var nextOffset = offset + segments.Count;
            if (nextOffset == path.Count)
            {
                found = true;
                if (
                    DependsOnTopLevelOptional(
                        member.Value,
                        sourceDocument.Text,
                        sourceDocument,
                        state
                    )
                )
                {
                    return (true, true);
                }

                continue;
            }

            var nested = NodeDependsOnOptionalForPath(
                sourceDocument,
                member.Value,
                sourceDocument.Text,
                path,
                nextOffset,
                state
            );
            if (nested.Found)
            {
                found = true;
                if (nested.DependsOnOptional)
                {
                    return (true, true);
                }
            }
        }

        return (found, false);
    }

    private static (bool Found, bool DependsOnOptional) NodeDependsOnOptionalForPath(
        HoconDocument sourceDocument,
        HoconValueNode node,
        string text,
        IReadOnlyList<string> path,
        int offset,
        OptionalDependencyState state
    )
    {
        switch (node)
        {
            case HoconObjectNode obj:
                return FindPathDependency(
                    sourceDocument,
                    obj.Members,
                    path,
                    offset,
                    state
                );
            case HoconConcatNode concat:
            {
                var found = false;
                foreach (var part in concat.Parts)
                {
                    var nested = NodeDependsOnOptionalForPath(
                        sourceDocument,
                        part,
                        text,
                        path,
                        offset,
                        state
                    );
                    if (nested.Found)
                    {
                        found = true;
                        if (nested.DependsOnOptional)
                        {
                            return (true, true);
                        }
                    }
                }

                return (found, false);
            }
            case HoconScalarNode scalar:
            {
                var raw = scalar.Raw(text).Trim();
                if (IsOptionalSubstitutionRaw(raw))
                {
                    return (true, true);
                }

                if (!TryResolveSimpleSubstitution(raw, out var segments))
                {
                    return (false, false);
                }

                var target = new List<string>(segments.Count + path.Count - offset);
                target.AddRange(segments);
                for (var index = offset; index < path.Count; index++)
                {
                    target.Add(path[index]);
                }

                var resolved = ResolvePathDependency(sourceDocument, target, state);
                return resolved.Found ? resolved : (true, true);
            }
            default:
                return (false, false);
        }
    }

    public static bool TryGetWholeSubstitution(string expression, out string rawSubstitution)
    {
        rawSubstitution = "";
        var trimmed = expression.Trim();
        if (
            !trimmed.StartsWith("${", StringComparison.Ordinal)
            || !trimmed.EndsWith('}')
            || !TryResolveSimpleSubstitution(trimmed, out _)
        )
        {
            return false;
        }

        rawSubstitution = trimmed;
        return true;
    }

    public static bool TryParseSubstitutionPath(string raw, out List<string> segments)
    {
        segments = [];
        var trimmed = raw.Trim();
        return trimmed.StartsWith("${", StringComparison.Ordinal)
            && TryResolveSimpleSubstitution(trimmed, out segments);
    }

    public static List<List<string>> SubstitutionPaths(HoconDocument document)
    {
        var paths = new List<List<string>>();
        foreach (var member in document.Members)
        {
            WalkSubstitutions(member.Value, document.Text, paths);
        }

        return paths;
    }

    private static void WalkSubstitutions(
        HoconValueNode node,
        string text,
        List<List<string>> paths
    )
    {
        switch (node)
        {
            case HoconScalarNode:
                if (
                    node.Raw(text).TrimStart().StartsWith("${", StringComparison.Ordinal)
                    && TryResolveSimpleSubstitution(node.Raw(text), out var segments)
                )
                {
                    paths.Add(segments);
                }

                break;
            case HoconObjectNode obj:
                foreach (var member in obj.Members)
                {
                    WalkSubstitutions(member.Value, text, paths);
                }

                break;
            case HoconArrayNode array:
                foreach (var item in array.Items)
                {
                    WalkSubstitutions(item.Value, text, paths);
                }

                break;
            case HoconConcatNode concat:
                foreach (var part in concat.Parts)
                {
                    WalkSubstitutions(part, text, paths);
                }

                break;
        }
    }

    public static bool PathExists(HoconDocument document, IReadOnlyList<string> path) =>
        ProbePath(document, path) == HoconPathPresence.Present;

    public static HoconPathPresence ProbePath(HoconDocument document, IReadOnlyList<string> path) =>
        ProbePathInDocument(document, path, new HashSet<string>(StringComparer.Ordinal));

    private static HoconPathPresence ProbePathInDocument(
        HoconDocument document,
        IReadOnlyList<string> path,
        HashSet<string> active
    )
    {
        if (path.Count == 0)
        {
            return HoconPathPresence.Present;
        }

        var key = string.Join('\u001e', path);
        if (!active.Add(key))
        {
            return HoconPathPresence.Unknown;
        }

        try
        {
            return ProbeMembers(document.Members, document.Text, path, document, active);
        }
        finally
        {
            active.Remove(key);
        }
    }

    private static HoconPathPresence ProbeMembers(
        IReadOnlyList<HoconMember> members,
        string text,
        IReadOnlyList<string> path,
        HoconDocument document,
        HashSet<string> active
    )
    {
        var result = HoconPathPresence.Absent;
        foreach (var member in members)
        {
            var segments = member.Key.Segments;
            if (
                segments.Count >= path.Count
                && segments.Take(path.Count).SequenceEqual(path, StringComparer.Ordinal)
            )
            {
                return HoconPathPresence.Present;
            }

            if (
                segments.Count < path.Count
                && segments.SequenceEqual(path.Take(segments.Count), StringComparer.Ordinal)
            )
            {
                var presence = ProbeNode(
                    member.Value,
                    text,
                    path.Skip(segments.Count).ToList(),
                    document,
                    active
                );
                if (presence == HoconPathPresence.Present)
                {
                    return presence;
                }

                if (presence == HoconPathPresence.Unknown)
                {
                    result = presence;
                }
            }
        }

        return result;
    }

    private static HoconPathPresence ProbeNode(
        HoconValueNode node,
        string text,
        IReadOnlyList<string> path,
        HoconDocument document,
        HashSet<string> active
    )
    {
        if (path.Count == 0)
        {
            return HoconPathPresence.Present;
        }

        switch (node)
        {
            case HoconObjectNode obj:
                return ProbeMembers(obj.Members, text, path, document, active);
            case HoconArrayNode array:
                if (
                    int.TryParse(
                        path[0],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var index
                    )
                    && index >= 0
                    && index < array.Items.Count
                )
                {
                    return ProbeNode(
                        array.Items[index].Value,
                        text,
                        path.Skip(1).ToList(),
                        document,
                        active
                    );
                }

                return HoconPathPresence.Absent;
            case HoconConcatNode concat:
                if (
                    ProbeConcatObjectParts(
                        concat,
                        concat.Parts.Count - 1,
                        text,
                        path,
                        document,
                        active,
                        out var overrideResult
                    )
                )
                {
                    return overrideResult;
                }

                var result = HoconPathPresence.Absent;
                foreach (var part in concat.Parts)
                {
                    var presence = ProbeNode(part, text, path, document, active);
                    if (presence == HoconPathPresence.Present)
                    {
                        return presence;
                    }

                    if (presence == HoconPathPresence.Unknown)
                    {
                        result = presence;
                    }
                }

                return result;
            case HoconScalarNode:
                if (TryResolveSimpleSubstitution(node.Raw(text), out var segments))
                {
                    return ProbePathInDocument(document, segments.Concat(path).ToList(), active);
                }

                return HoconPathPresence.Absent;
            default:
                return HoconPathPresence.Absent;
        }
    }

    private static bool ProbeConcatObjectParts(
        HoconConcatNode concat,
        int partIndex,
        string text,
        IReadOnlyList<string> path,
        HoconDocument document,
        HashSet<string> active,
        out HoconPathPresence result
    )
    {
        result = HoconPathPresence.Absent;
        for (var i = partIndex; i >= 0; i--)
        {
            if (concat.Parts[i] is not HoconObjectNode obj)
            {
                continue;
            }

            foreach (var member in obj.Members)
            {
                var segments = member.Key.Segments;
                if (
                    segments.Count >= path.Count
                    && segments.Take(path.Count).SequenceEqual(path, StringComparer.Ordinal)
                )
                {
                    result = HoconPathPresence.Present;
                    return true;
                }

                if (!segments.SequenceEqual(path.Take(segments.Count), StringComparer.Ordinal))
                {
                    continue;
                }

                var presence = ProbeNode(
                    member.Value,
                    text,
                    path.Skip(segments.Count).ToList(),
                    document,
                    active
                );
                if (presence != HoconPathPresence.Absent)
                {
                    result = presence;
                    return true;
                }

                if (member.Value is HoconObjectNode)
                {
                    // Object concatenation merges members; a missing nested
                    // path may still come from an earlier object part.
                    continue;
                }

                result = HoconPathPresence.Absent;
                return true;
            }
        }

        return false;
    }

    public static List<string> TopLevelSubstitutions(string expression)
    {
        var result = new List<string>();
        HoconDocument document;
        try
        {
            document = HoconText.ParseDocument("sources = " + expression);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return result;
        }

        if (document.Members.Count != 1)
        {
            return result;
        }

        CollectTopLevelSubstitutions(document.Members[0].Value, document.Text, result);
        return result;
    }

    private static void CollectTopLevelSubstitutions(
        HoconValueNode node,
        string text,
        List<string> result
    )
    {
        if (node is HoconConcatNode concat)
        {
            foreach (var part in concat.Parts)
            {
                CollectTopLevelSubstitutions(part, text, result);
            }

            return;
        }

        var raw = node.Raw(text).Trim();
        if (
            raw.StartsWith("${", StringComparison.Ordinal)
            && TryResolveSimpleSubstitution(raw, out _)
        )
        {
            result.Add(raw);
        }
    }

    public static bool TryRemoveSourcesFromWholeExpression(
        string expression,
        IReadOnlyList<(string Id, string Key)> removed,
        bool objectShape,
        HoconDocument? sourceDocument,
        out string rewritten,
        out string? reason
    )
    {
        rewritten = expression;
        reason = null;
        if (removed.Count == 0)
        {
            return true;
        }

        const string prefix = "sources = ";
        var synthetic = prefix + expression;
        HoconDocument document;
        try
        {
            document = HoconText.ParseDocument(synthetic);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            reason = "cannot parse source expression";
            return false;
        }

        if (document.Members.Count != 1)
        {
            reason = "whole source expression is not a single declaration";
            return false;
        }

        var removedKeys = new HashSet<string>(
            removed.Select(item => item.Key),
            StringComparer.OrdinalIgnoreCase
        );
        var foundKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offsets = new List<(int Start, int End)>();
        var arrayOffset = 0;

        void Collect(HoconValueNode node)
        {
            if (node is HoconConcatNode concat)
            {
                foreach (var part in concat.Parts)
                {
                    Collect(part);
                }

                return;
            }

            if (node is HoconObjectNode obj)
            {
                foreach (var member in obj.Members)
                {
                    var segments = member.Key.Segments;
                    if (segments.Count > 0 && removedKeys.Contains(segments[0]))
                    {
                        foundKeys.Add(segments[0]);
                        offsets.Add(
                            (member.Key.Start - prefix.Length, member.Value.End - prefix.Length)
                        );
                    }
                }

                return;
            }

            if (node is HoconArrayNode array)
            {
                for (var i = 0; i < array.Items.Count; i++)
                {
                    var key = (arrayOffset + i).ToString(CultureInfo.InvariantCulture);
                    if (removedKeys.Contains(key))
                    {
                        foundKeys.Add(key);
                        offsets.Add(
                            (
                                array.Items[i].Value.Start - prefix.Length,
                                array.Items[i].Value.End - prefix.Length
                            )
                        );
                    }
                }

                arrayOffset += array.Items.Count;
                return;
            }

            if (
                node is HoconScalarNode
                && TryResolveSimpleSubstitution(node.Raw(synthetic), out var subSegments)
                && sourceDocument is not null
                && ResolvePathContribution(sourceDocument, subSegments)
                    is ArrayContribution arrayContribution
            )
            {
                arrayOffset += arrayContribution.Items.Count;
            }
        }

        Collect(document.Members[0].Value);
        var missing = removed.Where(item => !foundKeys.Contains(item.Key)).ToList();
        if (missing.Count > 0)
        {
            if (!objectShape)
            {
                reason =
                    $"source '{missing[0].Id}' is defined by a referenced expression and cannot be removed safely";
                return false;
            }

            var overrides = string.Join(
                ", ",
                missing.Select(item => $"{HoconConfig.FormatKey(item.Key)} = null")
            );
            var combined = expression + $" {{ {overrides} }}";
            try
            {
                HoconText.ParseDocument("sources = " + combined);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                reason = "source expression override is invalid";
                return false;
            }

            rewritten = combined;
            return true;
        }

        var spans = offsets
            .Select(offset => RemovalSpan(expression, offset.Start, offset.End))
            .OrderBy(span => span.Start)
            .ThenBy(span => span.End)
            .ToList();
        var merged = new List<(int Start, int End, string Text)>();
        foreach (var span in spans)
        {
            if (merged.Count == 0 || span.Start > merged[^1].End)
            {
                merged.Add(span);
            }
            else
            {
                var last = merged[^1];
                merged[^1] = (last.Start, Math.Max(last.End, span.End), "");
            }
        }

        var result = expression;
        foreach (var span in merged.OrderByDescending(item => item.Start))
        {
            if (span.Start < 0 || span.End > result.Length || span.End < span.Start)
            {
                reason = "whole source expression edit span is out of range";
                return false;
            }

            result = result[..span.Start] + result[span.End..];
        }

        try
        {
            HoconText.ParseDocument("sources = " + result);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            reason = "source expression rewrite is invalid";
            return false;
        }

        rewritten = result;
        return true;
    }

    public static bool TryAppendArrayItemsToWholeExpression(
        string expression,
        IReadOnlyList<string> itemTexts,
        HoconDocument? sourceDocument,
        out string rewritten,
        out string? reason
    )
    {
        rewritten = expression;
        reason = null;
        if (itemTexts.Count == 0)
        {
            return true;
        }

        const string prefix = "sources = ";
        var synthetic = prefix + expression;
        HoconDocument document;
        try
        {
            document = HoconText.ParseDocument(synthetic);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            reason = "cannot parse source expression";
            return false;
        }

        if (document.Members.Count != 1)
        {
            reason = "whole source expression is not a single declaration";
            return false;
        }

        var value = document.Members[0].Value;
        if (
            value is HoconScalarNode rootScalar
            && TryResolveSimpleSubstitution(rootScalar.Raw(synthetic), out _)
        )
        {
            if (HasTopLevelOptionalSubstitution(expression, sourceDocument))
            {
                reason =
                    "cannot append sources to a whole source expression with optional dependencies safely";
                return false;
            }

            var appended = expression + " [" + string.Join(", ", itemTexts) + "]";
            if (!TryValidateExpression(appended, out reason))
            {
                return false;
            }

            rewritten = appended;
            return true;
        }

        if (value is not HoconConcatNode concat)
        {
            if (value is HoconArrayNode rootArray)
            {
                return TryInsertArrayItems(
                    expression,
                    synthetic,
                    prefix,
                    rootArray,
                    itemTexts,
                    out rewritten,
                    out reason
                );
            }

            reason = "source expression is not a collection expression";
            return false;
        }

        var trailingOptionalStart = concat.Parts.Count;
        while (trailingOptionalStart > 0)
        {
            var part = concat.Parts[trailingOptionalStart - 1];
            if (part is HoconScalarNode scalar && IsOptionalSubstitutionRaw(scalar.Raw(synthetic)))
            {
                trailingOptionalStart--;
                continue;
            }

            break;
        }

        if (trailingOptionalStart < concat.Parts.Count)
        {
            for (var i = trailingOptionalStart; i < concat.Parts.Count; i++)
            {
                var optionalRaw = ((HoconScalarNode)concat.Parts[i]).Raw(synthetic);
                if (IsOptionalSourceResolvedNonEmpty(sourceDocument, optionalRaw))
                {
                    reason =
                        "trailing optional source expression currently produces sources; cannot append after it safely";
                    return false;
                }
            }

            for (var i = 0; i < trailingOptionalStart; i++)
            {
                if (ContainsOptionalSubstitution(concat.Parts[i], synthetic))
                {
                    reason = "cannot append sources across an optional expression safely";
                    return false;
                }
            }

            HoconArrayNode? target = null;
            for (var i = trailingOptionalStart - 1; i >= 0; i--)
            {
                if (concat.Parts[i] is HoconArrayNode array)
                {
                    target = array;
                    break;
                }
            }

            if (target is null)
            {
                reason = "trailing optional source expression has no literal array to extend";
                return false;
            }

            return TryInsertArrayItems(
                expression,
                synthetic,
                prefix,
                target,
                itemTexts,
                out rewritten,
                out reason
            );
        }

        var firstArrayIndex = -1;
        for (var i = 0; i < concat.Parts.Count; i++)
        {
            if (concat.Parts[i] is HoconArrayNode)
            {
                firstArrayIndex = i;
                break;
            }
        }

        if (firstArrayIndex >= 0)
        {
            for (var i = firstArrayIndex; i < concat.Parts.Count; i++)
            {
                if (ContainsOptionalSubstitution(concat.Parts[i], synthetic))
                {
                    reason = "cannot append sources across an optional expression safely";
                    return false;
                }
            }
        }

        if (concat.Parts[^1] is HoconArrayNode lastArray)
        {
            return TryInsertArrayItems(
                expression,
                synthetic,
                prefix,
                lastArray,
                itemTexts,
                out rewritten,
                out reason
            );
        }

        if (
            concat.Parts[^1] is HoconScalarNode trailingScalar
            && TryResolveSimpleSubstitution(trailingScalar.Raw(synthetic), out _)
        )
        {
            reason = "cannot append sources after a trailing collection expression safely";
            return false;
        }

        reason = "cannot append sources to a collection expression safely";
        return false;
    }

    private static bool ContainsOptionalSubstitution(HoconValueNode node, string text) =>
        node is HoconScalarNode scalar && IsOptionalSubstitutionRaw(scalar.Raw(text));

    private static bool IsOptionalSourceResolvedNonEmpty(
        HoconDocument? sourceDocument,
        string optionalRaw
    )
    {
        if (sourceDocument is null || !TryResolveSimpleSubstitution(optionalRaw, out var segments))
        {
            return false;
        }

        return ResolvePathContribution(sourceDocument, segments) switch
        {
            ArrayContribution array => array.Items.Count > 0,
            ObjectContribution obj => obj.Definitions.Count > 0,
            _ => false,
        };
    }

    private static bool TryInsertArrayItems(
        string expression,
        string synthetic,
        string prefix,
        HoconArrayNode target,
        IReadOnlyList<string> itemTexts,
        out string rewritten,
        out string? reason
    )
    {
        rewritten = expression;
        reason = null;
        var joined = string.Join(",\n  ", itemTexts);
        int position;
        string inserted;
        if (target.Items.Count > 0)
        {
            position = target.Items[^1].Value.End - prefix.Length;
            inserted = ",\n  " + joined;
        }
        else
        {
            position = target.End - 1 - prefix.Length;
            inserted = "\n  " + joined + "\n";
        }

        if (position < 0 || position > expression.Length)
        {
            reason = "source expression insertion point is out of range";
            return false;
        }

        var candidate = expression[..position] + inserted + expression[position..];
        if (!TryValidateExpression(candidate, out reason))
        {
            return false;
        }

        rewritten = candidate;
        return true;
    }

    private static bool TryValidateExpression(string expression, out string? reason)
    {
        reason = null;
        try
        {
            HoconText.ParseDocument("sources = " + expression);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            reason = "source expression rewrite is invalid";
            return false;
        }
    }

    private static (int Start, int End, string Text) RemovalSpan(string text, int start, int end)
    {
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var lineEnd = text.IndexOf('\n', end);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        if (text[lineStart..start].Trim().Length == 0 && text[end..lineEnd].Trim().Length == 0)
        {
            start = lineStart;
            end = lineEnd < text.Length ? lineEnd + 1 : lineEnd;
            return (start, end, "");
        }

        var after = end;
        while (after < text.Length && text[after] is ' ' or '\t')
        {
            after++;
        }

        if (after < text.Length && text[after] == ',')
        {
            end = after + 1;
            return (start, end, "");
        }

        var before = start - 1;
        while (before >= 0 && text[before] is ' ' or '\t')
        {
            before--;
        }

        if (before >= 0 && text[before] == ',')
        {
            start = before;
        }

        return (start, end, "");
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
                map.ArrayEntries.Add(
                    map.Entries.TryGetValue(entry.Key, out var merged) ? merged : entry
                );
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
            || !string.Equals(member.Key.Segments[0], "sources", StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }

        var state = new PathResolutionState();
        if (
            TryFoldResolvedObjectDefinitions(
                member.Value,
                synthetic,
                document,
                state,
                out var definitions
            )
        )
        {
            contribution = new ObjectContribution(
                definitions,
                ResolveObjectTrailingComments(member.Value, synthetic, document, state)
            );
            return true;
        }

        if (
            TryFoldResolvedArrayItems(
                member.Value,
                synthetic,
                document,
                state,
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

    private static bool TryResolveSimpleSubstitution(string raw, out List<string> segments)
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

        if (inner.Length == 0 || !HoconPath.TryParse(inner, out var path))
        {
            return false;
        }

        segments = path.ToList();
        return segments.Count > 0;
    }

    private sealed class PathResolutionState
    {
        public HashSet<string> Active { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RawContribution?> Cached { get; } = new(StringComparer.Ordinal);
    }

    private static RawContribution? CloneContribution(RawContribution? contribution) =>
        contribution switch
        {
            ObjectContribution obj => new ObjectContribution(
                obj.Definitions.ToList(),
                obj.TrailingComments.ToList()
            ),
            ArrayContribution array => new ArrayContribution(
                array.Items.ToList(),
                array.TrailingComments.ToList()
            ),
            ExpressionContribution expression => new ExpressionContribution(expression.RawText),
            _ => null,
        };

    private static RawContribution? ResolvePathContribution(
        HoconDocument document,
        IReadOnlyList<string> path
    ) => ResolvePathContribution(document, path, new PathResolutionState());

    private static RawContribution? ResolvePathContribution(
        HoconDocument document,
        IReadOnlyList<string> path,
        PathResolutionState state
    )
    {
        if (path.Count == 0)
        {
            return null;
        }

        var key = string.Join('\u001e', path);
        if (state.Cached.TryGetValue(key, out var cached))
        {
            return CloneContribution(cached);
        }

        if (!state.Active.Add(key))
        {
            return null;
        }

        try
        {
            var result = ResolveFromMembers(document.Members, document.Text, path, document, state);
            state.Cached[key] = CloneContribution(result);
            return result;
        }
        finally
        {
            state.Active.Remove(key);
        }
    }

    private static RawContribution? ResolveFromMembers(
        IReadOnlyList<HoconMember> members,
        string text,
        IReadOnlyList<string> path,
        HoconDocument document,
        PathResolutionState state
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
                    ResolveNodeContribution(member.Value, text, document, state, member.Operator)
                );
                continue;
            }

            if (
                segments.Count < path.Count
                && segments.SequenceEqual(path.Take(segments.Count), StringComparer.Ordinal)
            )
            {
                result = CombineContributions(
                    result,
                    ResolveNodeForPath(
                        member.Value,
                        text,
                        path.Skip(segments.Count).ToList(),
                        document,
                        state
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
                result = CombineContributions(result, new ObjectContribution([definition]));
            }
        }

        return result;
    }

    private static RawContribution? ResolveNodeForPath(
        HoconValueNode node,
        string text,
        IReadOnlyList<string> path,
        HoconDocument document,
        PathResolutionState state
    )
    {
        if (path.Count == 0)
        {
            return ResolveNodeContribution(node, text, document, state, "=");
        }

        if (node is HoconObjectNode obj)
        {
            return ResolveFromMembers(obj.Members, text, path, document, state);
        }

        if (node is HoconConcatNode concat)
        {
            RawContribution? result = null;
            foreach (var part in concat.Parts)
            {
                result = CombineContributions(
                    result,
                    ResolveNodeForPath(part, text, path, document, state)
                );
            }

            return result;
        }

        if (
            node is HoconScalarNode
            && TryResolveSimpleSubstitution(node.Raw(text), out var segments)
        )
        {
            var target = ResolvePathContribution(document, segments, state);
            if (target is ObjectContribution resolvedObject)
            {
                return ResolveFromDefinitions(resolvedObject, path, document, state);
            }
        }

        return null;
    }

    private static RawContribution? ResolveFromDefinitions(
        ObjectContribution source,
        IReadOnlyList<string> path,
        HoconDocument document,
        PathResolutionState state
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
                        state,
                        definition.Operator
                    )
                );
                continue;
            }

            if (
                segments.Count < path.Count
                && segments.SequenceEqual(path.Take(segments.Count), StringComparer.Ordinal)
            )
            {
                result = CombineContributions(
                    result,
                    ResolveNodeForPath(
                        definition.ValueNode,
                        definition.SourceText,
                        path.Skip(segments.Count).ToList(),
                        document,
                        state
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
                    new ObjectContribution([
                        new RawEntryDefinition(
                            segments.Skip(path.Count).ToList(),
                            definition.Operator,
                            definition.ValueNode,
                            definition.ValueText,
                            definition.SourceText,
                            definition.LeadingComments,
                            definition.TrailingComment
                        ),
                    ])
                );
            }
        }

        return result;
    }

    private static RawContribution? ResolveNodeContribution(
        HoconValueNode node,
        string text,
        HoconDocument document,
        PathResolutionState state,
        string op
    )
    {
        if (op == "+=")
        {
            var item = new RawItemDefinition(BuildItemParts(node, text), [], null);
            return new ArrayContribution([item], []);
        }

        if (TryFoldResolvedObjectDefinitions(node, text, document, state, out var definitions))
        {
            return new ObjectContribution(
                definitions,
                ResolveObjectTrailingComments(node, text, document, state)
            );
        }

        if (TryFoldResolvedArrayItems(node, text, document, state, out var items, out var trailing))
        {
            return new ArrayContribution(items, trailing);
        }

        return null;
    }

    private static List<string> ResolveObjectTrailingComments(
        HoconValueNode node,
        string text,
        HoconDocument document,
        PathResolutionState state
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
                comments.AddRange(ResolveObjectTrailingComments(part, text, document, state));
            }

            return comments;
        }

        if (
            node is HoconScalarNode
            && TryResolveSimpleSubstitution(node.Raw(text), out var segments)
            && ResolvePathContribution(document, segments, state)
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
        PathResolutionState state,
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
            if (ResolvePathContribution(document, segments, state) is ObjectContribution obj)
            {
                definitions = obj.Definitions;
                return true;
            }

            if (IsOptionalSubstitutionRaw(node.Raw(text)))
            {
                definitions = [];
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
                        state,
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
        PathResolutionState state,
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
            if (ResolvePathContribution(document, segments, state) is ArrayContribution array)
            {
                items = array.Items;
                trailingComments = array.TrailingComments;
                return true;
            }

            if (IsOptionalSubstitutionRaw(node.Raw(text)))
            {
                items = [];
                trailingComments = [];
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
                        state,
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

    private static void ApplyMember(GroupState group, HoconMember member, HoconDocument document)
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
            ApplyNormal(group, new ObjectContribution([definition]));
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
                    new PathResolutionState()
                )
            );
        }
        else if (TryFoldArrayItems(member.Value, document.Text, out var items, out var trailing))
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

    private static HoconRawSourceEntry ConvertDefinition(RawEntryDefinition definition)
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
            entry.Parts.Add(
                new HoconRawExpressionPart(
                    definition.ValueText,
                    definition.ValueNode,
                    definition.SourceText
                )
            );
        }

        return entry;
    }

    private static void MergeEntry(HoconRawSourceMap map, HoconRawSourceEntry entry)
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

    private static void MergeLiteral(HoconRawSourceMap map, HoconRawSourceEntry entry)
    {
        if (!map.LiteralEntries.TryGetValue(entry.Key, out var existing))
        {
            map.LiteralEntries[entry.Key] = entry;
            return;
        }

        existing.Parts.AddRange(entry.Parts);
        existing.LeadingComments.AddRange(entry.LeadingComments);
        existing.TrailingComment = entry.TrailingComment ?? existing.TrailingComment;
    }

    private static List<HoconRawPart> BuildItemParts(HoconValueNode node, string text)
    {
        if (TryFoldEntryFields(node, text, out var fields))
        {
            return [new HoconRawFieldsPart(fields)];
        }

        return [new HoconRawExpressionPart(node.Raw(text), node, text)];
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
                if (!TryFoldArrayItems(part, text, out var partItems, out var partTrailing))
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
