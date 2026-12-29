using System.Diagnostics.CodeAnalysis;
using NuGet.Versioning;

namespace Seiko;

// Version is a NuGet SemVer identity, not display text: equality ignores build
// metadata and normalizes numeric shorthands (`1.2` == `1.2.0`), and ordering
// puts prereleases before their release. Relation ranges compare by their
// normalized parsed form (`[1.0,2.0)` == `[1.0.0, 2.0.0)`, blank/`*` mean
// all), the rule ArtifactConditions already uses. Resolver selection, lock
// replay, audit, origin checks, previews, diffs, validation and CLI views all
// compare through this helper so they agree on which versions and ranges are
// the same.
internal static class VersionIdentity
{
    public static bool TryParse(
        string? text,
        [NotNullWhen(true)] out NuGetVersion? version
    )
    {
        if (text is null)
        {
            version = null;
            return false;
        }

        return NuGetVersion.TryParse(text, out version);
    }

    // Both sides parse => semantic equality; malformed text keeps the old
    // ordinal rule so two identical broken values still compare equal.
    public static bool Equivalent(string? left, string? right) =>
        TryParse(left, out var leftVersion) && TryParse(right, out var rightVersion)
            ? leftVersion.Equals(rightVersion)
            : string.Equals(left, right, StringComparison.Ordinal);

    public static bool Equivalent(string? text, NuGetVersion version) =>
        TryParse(text, out var parsed) && parsed.Equals(version);

    public static bool Equivalent(NuGetVersion left, NuGetVersion right) => left.Equals(right);

    // The normalized range text used for condition equivalence: blank and `*`
    // mean all; unparsable ranges stay raw for validation to report. NuGet
    // SemVer compares prerelease labels case-insensitively while
    // ToNormalizedString keeps their display case, so fold it for the key.
    public static string RangeKey(string? range)
    {
        if (string.IsNullOrWhiteSpace(range) || range.Trim() == "*")
        {
            return "*";
        }

        return VersionRange.TryParse(range, out var parsed)
            ? parsed.ToNormalizedString().ToLowerInvariant()
            : range;
    }

    public static bool RangeEquivalent(string? left, string? right) =>
        string.Equals(RangeKey(left), RangeKey(right), StringComparison.Ordinal);
}
