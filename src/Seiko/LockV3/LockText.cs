using System.Globalization;
using NuGet.Versioning;

namespace Seiko.LockV3;

// Text canonicalisation shared by the strict reader, the validator and the
// canonical writer. The lock file is a semantic representation: equivalent
// RID, version and range spellings must compare equal, while writing emits
// one deterministic spelling. These helpers never touch the network or the
// filesystem.
internal static class LockText
{
    public static string NormalizeConcreteRid(string? value, string what)
    {
        if (value is null)
        {
            throw Invalid($"{what} is required");
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed == "*")
        {
            throw Invalid($"{what} is not a concrete RID");
        }

        return trimmed.ToLowerInvariant();
    }

    public static bool RidEquivalent(string? left, string? right) =>
        string.Equals(
            (left ?? "").Trim(),
            (right ?? "").Trim(),
            StringComparison.OrdinalIgnoreCase
        );

    public static string NormalizeVersion(string? value, string what)
    {
        if (string.IsNullOrWhiteSpace(value) || !NuGetVersion.TryParse(value.Trim(), out var parsed))
        {
            throw Invalid($"{what} '{value}' is not a valid version");
        }

        return parsed.ToNormalizedString();
    }

    public static bool TryNormalizeRange(string? value, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim() == "*")
        {
            normalized = null;
            return true;
        }

        if (!VersionRange.TryParse(value.Trim(), out var range))
        {
            normalized = null;
            return false;
        }

        if (range.Equals(VersionRange.All))
        {
            normalized = null;
            return true;
        }

        string text;
        if (
            range.HasLowerAndUpperBounds
            && range.IsMinInclusive
            && range.IsMaxInclusive
            && range.MinVersion is { } min
            && range.MaxVersion is { } max
            && min.Equals(max)
        )
        {
            // NuGet prints an exact range as [v, v]; the lock format writes
            // the shorter equivalent spelling [v].
            text = $"[{min.ToNormalizedString()}]";
        }
        else
        {
            text = range.ToNormalizedString();
        }

        // NuGet compares prerelease labels case-insensitively while
        // ToNormalizedString keeps their display case; fold it so the writer
        // emits one deterministic spelling for equivalent ranges.
        normalized = string
            .Concat(text.Where(c => !char.IsWhiteSpace(c)))
            .ToLowerInvariant();
        normalized = string.IsNullOrWhiteSpace(normalized) || normalized == "*" ? null : normalized;
        return true;
    }

    public static string? NormalizeRange(string? value, string what)
    {
        if (!TryNormalizeRange(value, out var normalized))
        {
            throw Invalid($"{what} '{value}' is not a valid version range");
        }

        return normalized;
    }

    public static bool TryNormalizeSha256(string? value, out string normalized)
    {
        normalized = "";
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        normalized = value.ToLowerInvariant();
        return true;
    }

    public static string NormalizeSha256(string? value, string what)
    {
        if (!TryNormalizeSha256(value, out var normalized))
        {
            throw Invalid($"{what} '{value}' is not a SHA-256 digest");
        }

        return normalized;
    }

    // The lock writer and reader must agree on stored origin paths across
    // hosts: `/x` is absolute on Unix, `C:\x` on Windows, and `\\host` is
    // UNC everywhere. Path.IsPathRooted alone depends on the current OS.
    public static void EnsureStoredOriginPath(string path, string what)
    {
        var rooted =
            path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith('/')
            || path.StartsWith('\\')
            || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            || Path.IsPathRooted(path);
        if (rooted)
        {
            throw Invalid($"{what} '{path}' must be relative to the install root");
        }
    }

    public static string VersionKey(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "";
        }

        return NuGetVersion.TryParse(version.Trim(), out var parsed)
            ? parsed.ToNormalizedString().ToLower(CultureInfo.InvariantCulture)
            : version.Trim();
    }

    public static SeikoException Invalid(string message) => new(message, "lock");
}
