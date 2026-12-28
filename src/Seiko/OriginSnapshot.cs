namespace Seiko;

// Origin files are copied into the store when they are added, so a deleted or
// rebuilt original cannot take a granted generation away with it (ADR-0044).
// Snapshots are immutable and live outside the content-addressed tree; the
// artifact lock and GC treat them like any other stored artifact.
internal static class OriginSnapshot
{
    public const string FolderName = "origin";

    // Torn captures are left behind when the process dies between copy and
    // rename; they carry this suffix.
    public const string TempSuffix = ".tmp-";

    private const string Extension = ".sei";
    private const int DigestLength = 64;
    private const int GuidLength = 32;

    public static string Folder(string storeRoot) => Path.Combine(storeRoot, FolderName);

    public static string SnapshotPath(string storeRoot, string name, string sha256) =>
        Path.Combine(Folder(storeRoot), FileName(name, sha256));

    // The sei a snapshot belongs to: everything before the digest, which is
    // last because a sei name may itself contain '-'.
    public static string NameOf(string snapshot)
    {
        var file = Path.GetFileNameWithoutExtension(snapshot);
        var dash = file.LastIndexOf('-');
        return dash < 0 ? file : file[..dash];
    }

    public static string FileName(string name, string sha256) =>
        $"{name}-{Hashing.NormalizeSha256(sha256)}.sei";

    public static string TempPath(string destination) =>
        destination + TempSuffix + Guid.NewGuid().ToString("N");

    // The real temp name is the complete formal snapshot name followed by
    // `.tmp-<guid>`; a formal name may itself contain `.tmp-`, so it is only
    // a temp when the suffix sits after the full `<name>-<sha>.sei` shape.
    public static bool IsTempName(string fileName, out string snapshotFileName)
    {
        snapshotFileName = "";
        if (fileName.Length <= TempSuffix.Length + GuidLength)
        {
            return false;
        }

        var guidStart = fileName.Length - GuidLength;
        if (!Hashing.IsLowerHex(fileName.AsSpan(guidStart)))
        {
            return false;
        }

        var markerStart = guidStart - TempSuffix.Length;
        if (
            !fileName
                .AsSpan(markerStart, TempSuffix.Length)
                .SequenceEqual(TempSuffix.AsSpan())
        )
        {
            return false;
        }

        var snapshot = fileName[..markerStart];
        if (!IsFormalName(snapshot))
        {
            return false;
        }

        snapshotFileName = snapshot;
        return true;
    }

    private static bool IsFormalName(string fileName)
    {
        if (!fileName.EndsWith(Extension, StringComparison.Ordinal))
        {
            return false;
        }

        var stem = fileName[..^Extension.Length];
        if (stem.Length <= DigestLength + 1)
        {
            return false;
        }

        var digestStart = stem.Length - DigestLength;
        if (stem[digestStart - 1] != '-' || !Hashing.IsLowerHex(stem.AsSpan(digestStart)))
        {
            return false;
        }

        return SeiName.IsValid(stem[..(digestStart - 1)]);
    }

    // Capture holds its temp file with FileShare.None while copying and
    // verifying. A live handle means the file is still being written, not a
    // torn leftover; clean skips it and the next run reclaims it.
    public static bool IsCaptureInProgress(string tempPath)
    {
        try
        {
            using var _ = new FileStream(
                tempPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None
            );
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    // A local copy counts the bytes it writes, because the source can grow
    // after the callers' pre-copy size check (ADR-0024 input budget).
    public static void CopyBounded(string sourcePath, string destinationPath)
    {
        using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
        );
        using var destination = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None
        );
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = source.Read(buffer)) > 0)
        {
            total += read;
            ArchiveLimits.EnsureInputSize(total);
            destination.Write(buffer, 0, read);
        }
    }

    // Returns the stored snapshot path, copying the source when it is not
    // already there. The digest is verified before the copy is published.
    public static string Capture(string storeRoot, string name, string sourcePath, string sha256)
    {
        var expected = Hashing.NormalizeSha256(sha256);
        ArchiveLimits.EnsureInputSize(new FileInfo(sourcePath).Length);

        var directory = Folder(storeRoot);
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, FileName(name, expected));
        if (
            File.Exists(destination)
            && string.Equals(Hashing.Sha256File(destination), expected, StringComparison.Ordinal)
        )
        {
            return destination;
        }

        var temp = TempPath(destination);
        try
        {
            CopyBounded(sourcePath, temp);
            var actual = Hashing.Sha256File(temp);
            if (!actual.Equals(expected, StringComparison.Ordinal))
            {
                throw new SeikoException(
                    $"{Path.GetFileName(sourcePath)} changed while it was being added "
                        + $"({expected} expected, {actual} read)",
                    "checksum"
                );
            }

            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return destination;
    }
}
