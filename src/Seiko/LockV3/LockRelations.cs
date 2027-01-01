namespace Seiko.LockV3;

// The lock stores the four relation kinds as compact strings:
// `name`, or `name@<normalized range>`. Package names never contain `@`
// (SeiName), so the last `@` unambiguously separates name and range, matching
// the CLI's `name@range` spelling. Sorting and deduplication happen on the
// normalized range, never on raw input spelling.
public static class LockRelations
{
    public static string Encode(SeiDependency relation)
    {
        ArgumentNullException.ThrowIfNull(relation);
        if (!SeiName.IsValid(relation.Name))
        {
            throw LockText.Invalid($"invalid relation name '{relation.Name}'");
        }

        var range = LockText.NormalizeRange(relation.Version, $"relation {relation.Name}");
        return range is null ? relation.Name : $"{relation.Name}@{range}";
    }

    public static bool TryDecode(
        string? text,
        out SeiDependency relation,
        out string error
    )
    {
        relation = new SeiDependency();
        error = "";
        if (text is null)
        {
            error = "relation must be a string";
            return false;
        }

        var raw = text.Trim();
        if (raw.Length == 0)
        {
            error = "relation must not be empty";
            return false;
        }

        var at = raw.LastIndexOf('@');
        string name;
        string? rangeText;
        if (at < 0)
        {
            name = raw;
            rangeText = null;
        }
        else
        {
            name = raw[..at].Trim();
            rangeText = raw[(at + 1)..].Trim();
            if (rangeText.Length == 0)
            {
                error = $"relation '{text}' has an empty version range";
                return false;
            }
        }

        if (!SeiName.IsValid(name))
        {
            error = $"relation '{text}' has an invalid package name";
            return false;
        }

        string? range = null;
        if (rangeText is not null && !LockText.TryNormalizeRange(rangeText, out range))
        {
            error = $"relation '{text}' has an invalid version range";
            return false;
        }

        relation = new SeiDependency { Name = name, Version = range };
        return true;
    }

    public static SeiDependency Decode(string text, string what)
    {
        if (!TryDecode(text, out var relation, out var error))
        {
            throw LockText.Invalid($"{what}: {error}");
        }

        return relation;
    }

    public static IReadOnlyList<SeiDependency> Canonicalize(
        IEnumerable<SeiDependency>? relations,
        string what
    )
    {
        if (relations is null)
        {
            throw LockText.Invalid($"{what} must not be null");
        }

        var byKey = new Dictionary<(string Name, string RangeKey), SeiDependency>();
        foreach (var relation in relations)
        {
            if (relation is null)
            {
                throw LockText.Invalid($"{what} contains null");
            }

            var name = relation.Name;
            if (!SeiName.IsValid(name))
            {
                throw LockText.Invalid($"{what} has invalid package name '{name}'");
            }

            var range = LockText.NormalizeRange(relation.Version, $"{what} {name}");
            var key = (
                Name: name,
                RangeKey: VersionIdentity.RangeKey(range)
            );
            byKey.TryAdd(key, new SeiDependency { Name = name, Version = range });
        }

        return LockCollections.FreezeRange(
            byKey
                .OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.RangeKey, StringComparer.Ordinal)
                .Select(pair => pair.Value)
        );
    }

    public static IReadOnlyList<string> EncodeAll(
        IEnumerable<SeiDependency>? relations,
        string what
    ) => LockCollections.FreezeRange(Canonicalize(relations, what).Select(Encode));

    public static string Key(IEnumerable<SeiDependency>? relations, string what) =>
        string.Join("\n", EncodeAll(relations, what));
}
