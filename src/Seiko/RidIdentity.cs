namespace Seiko;

// RID is a platform identity, not case-sensitive display text. Surrounding
// whitespace is ignored, comparison is ordinal case-insensitive, and an
// absent, blank, or `*` artifact condition applies to every target platform.
// Every consumer uses this rule so resolver selection, condition equivalence,
// cross-source checks, index verification, replay, and platform comparisons
// agree on which artifacts and roots describe the same environment.
internal static class RidIdentity
{
    public static bool IsWildcard(string? rid) =>
        string.IsNullOrWhiteSpace(rid)
        || string.Equals(rid.Trim(), "*", StringComparison.Ordinal);

    // Stable key for condition equivalence: wildcard spellings collapse to
    // `*`, and concrete RIDs fold case and surrounding whitespace.
    public static string Key(string? rid) =>
        IsWildcard(rid) ? "*" : rid!.Trim().ToUpperInvariant();

    public static bool Equivalent(string? left, string? right) =>
        string.Equals(Key(left), Key(right), StringComparison.Ordinal);

    // Whether an artifact or origin condition applies to a concrete target.
    public static bool Matches(string? artifactRid, string targetRid) =>
        IsWildcard(artifactRid)
        || string.Equals(
            artifactRid!.Trim(),
            (targetRid ?? "").Trim(),
            StringComparison.OrdinalIgnoreCase
        );

    // Two concrete platform targets, such as config, lock target, or a
    // generation's recorded target.
    public static bool TargetEquivalent(string? left, string? right) =>
        string.Equals(
            (left ?? "").Trim(),
            (right ?? "").Trim(),
            StringComparison.OrdinalIgnoreCase
        );
}
