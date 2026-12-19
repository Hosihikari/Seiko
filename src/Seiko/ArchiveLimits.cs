namespace Seiko;

internal static class ArchiveLimits
{
    public const int MaxEntries = 100_000;
    public const long MaxEntryBytes = 1L << 30;
    public const long MaxTotalBytes = 4L << 30;
    public const int MaxEntryNameLength = 4096;
    public const int MaxEntryNameDepth = 512;
    public const long MaxManifestBytes = 64L << 20;

    public static void EnsureEntryCount(int count)
    {
        if (count > MaxEntries)
        {
            throw new SeikoException(
                $"artifact has {count} entries; the limit is {MaxEntries}",
                "checksum"
            );
        }
    }

    public static void EnsureEntrySize(long size)
    {
        if (size > MaxEntryBytes)
        {
            throw new SeikoException(
                $"artifact entry expands to {size} bytes; the limit is {MaxEntryBytes}",
                "checksum"
            );
        }
    }

    public static bool ExceedsEntryNameLimits(string name) =>
        name.Length > MaxEntryNameLength || name.AsSpan().Count('/') + 1 > MaxEntryNameDepth;

    public static string NormalizeName(string entryName)
    {
        var raw = entryName.Replace('\\', '/');
        if (raw.EndsWith("/", StringComparison.Ordinal))
        {
            return "";
        }

        return string.Join('/', raw.Split('/').Where(segment => segment is not ("" or ".")));
    }

    public static void EnsureTotal(long total)
    {
        if (total > MaxTotalBytes)
        {
            throw new SeikoException($"artifact expands beyond {MaxTotalBytes} bytes", "checksum");
        }
    }

    public static void EnsureInputSize(long size)
    {
        if (size > MaxTotalBytes)
        {
            throw new SeikoException(
                $"artifact is larger than the {MaxTotalBytes}-byte limit",
                "checksum"
            );
        }
    }
}
