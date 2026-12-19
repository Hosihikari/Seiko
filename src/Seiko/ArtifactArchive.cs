using System.Formats.Tar;
using System.IO.Compression;

namespace Seiko;

internal enum ArtifactEntryKind
{
    File,
    Directory,
    Unsupported,
}

// One archive entry as the caller sees it. For tar the entry stream is only
// valid until the enumerator advances, so entry data must be read inside the
// loop body before the next entry is requested.
internal sealed class ArtifactArchiveEntry
{
    private readonly Func<Stream> _open;

    public ArtifactArchiveEntry(string name, long length, ArtifactEntryKind kind, Func<Stream> open)
    {
        Name = name;
        Length = length;
        Kind = kind;
        _open = open;
    }

    public string Name { get; }

    public long Length { get; }

    public ArtifactEntryKind Kind { get; }

    public bool IsRootManifest =>
        Kind != ArtifactEntryKind.Directory && ArchiveLimits.NormalizeName(Name) == "sei.json";

    private Stream Open() => _open();

    // Reads the whole entry into memory; returns null when the stream grows
    // past limit. prefix, when given, prefixes the truncated-entry error.
    public byte[]? ReadBytes(long limit, string formatName, string? prefix = null)
    {
        if (Length > limit)
        {
            return null;
        }

        using var stream = Open();
        using var buffer = new MemoryStream();
        long total = 0;
        var complete = ReadChunks(stream, (chunk, offset, count) =>
        {
            total += count;
            if (total > limit)
            {
                return false;
            }

            buffer.Write(chunk, offset, count);
            return true;
        });
        if (!complete)
        {
            return null;
        }

        if (total != Length)
        {
            var message = $"truncated {formatName} entry: {Name}";
            throw new SeikoException(prefix is null ? message : $"{prefix}: {message}", "io");
        }

        return buffer.ToArray();
    }

    // Streams the entry in bounded chunks; the consumer tracks limits and
    // compares its total against Length.
    public void ReadChunks(Action<byte[], int, int> consume)
    {
        using var stream = Open();
        ReadChunks(stream, (chunk, offset, count) =>
        {
            consume(chunk, offset, count);
            return true;
        });
    }

    private static bool ReadChunks(Stream stream, Func<byte[], int, int, bool> consume)
    {
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (!consume(chunk, 0, read))
            {
                return false;
            }
        }

        return true;
    }
}

internal enum ArtifactEntryStatus
{
    Accepted,
    Skipped,
    Unsupported,
    TooLongOrDeep,
    Traversal,
    Unsafe,
    Duplicate,
}

// Shared payload-entry rules: kind gating, normalized path limits, traversal,
// and duplicate names. Callers decide how to report each status.
internal sealed class ArtifactEntryValidator
{
    private readonly HashSet<string> _seenNames = new(StringComparer.Ordinal);

    public IReadOnlySet<string> SeenNames => _seenNames;

    public ArtifactEntryStatus Check(ArtifactArchiveEntry entry, out string name)
    {
        name = "";
        if (entry.Kind == ArtifactEntryKind.Unsupported)
        {
            return ArtifactEntryStatus.Unsupported;
        }

        if (entry.Kind == ArtifactEntryKind.Directory)
        {
            return ArtifactEntryStatus.Skipped;
        }

        name = ArchiveLimits.NormalizeName(entry.Name);
        if (name.Length == 0)
        {
            return ArtifactEntryStatus.Skipped;
        }

        if (ArchiveLimits.ExceedsEntryNameLimits(name))
        {
            return ArtifactEntryStatus.TooLongOrDeep;
        }

        if (name.Split('/').Any(segment => segment == ".."))
        {
            return ArtifactEntryStatus.Traversal;
        }

        if (!StoreDigests.IsSafeRelativePath(name))
        {
            return ArtifactEntryStatus.Unsafe;
        }

        return _seenNames.Add(name) ? ArtifactEntryStatus.Accepted : ArtifactEntryStatus.Duplicate;
    }
}

// Reads a sei artifact archive. A tar is preferred, plain or compressed with
// deflate, zlib, gzip or Brotli; anything that is not a tar falls back to zip
// so existing zip-only artifacts keep working without a format declaration.
// Zip entries may be stored or use either deflate variant (8 or Deflate64).
// The format is detected from the bytes; file names and URLs carry no format
// requirement.
internal sealed class ArtifactArchive : IDisposable
{
    private enum TarCompression
    {
        None,
        GZip,
        ZLib,
        Deflate,
        Brotli,
    }

    private static readonly Dictionary<
        TarCompression,
        (string Label, Func<Stream, Stream> Create)
    > Decoders = new()
    {
        [TarCompression.None] = ("tar", source => source),
        [TarCompression.GZip] = ("gzip", source => new BoundedStream(
            new GZipStream(source, CompressionMode.Decompress, leaveOpen: true)
        )),
        [TarCompression.ZLib] = ("zlib", source => new BoundedStream(
            new ZLibStream(source, CompressionMode.Decompress, leaveOpen: true)
        )),
        [TarCompression.Deflate] = ("deflate", source => new BoundedStream(
            new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true)
        )),
        [TarCompression.Brotli] = ("brotli", source => new BoundedStream(
            new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true)
        )),
    };

    private static readonly TarCompression[] MagiclessProbes =
    [
        TarCompression.Deflate,
        TarCompression.Brotli,
    ];

    private readonly Stream _stream;
    private readonly ZipArchive? _zip;
    private readonly TarCompression _compression;

    private ArtifactArchive(Stream stream, ZipArchive? zip, TarCompression compression)
    {
        _stream = stream;
        _zip = zip;
        _compression = compression;
    }

    public bool IsTar => _zip is null;

    public string FormatName => IsTar ? "tar" : "zip";

    private string CompressionLabel => Decoders[_compression].Label;

    public IEnumerable<ArtifactArchiveEntry> Entries => _zip is not null ? ReadZip() : ReadTar();

    // Returns null when the file is neither a tar nor a zip; unreadable files
    // still surface their IO error to the caller.
    public static ArtifactArchive? TryOpen(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> header = stackalloc byte[512];
            var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (LooksLikeTar(header[..read]))
            {
                stream.Position = 0;
                return new ArtifactArchive(stream, null, TarCompression.None);
            }

            var compression = DetectCompression(path, header[..Math.Min(read, 4)]);
            if (compression is { } compressed)
            {
                stream.Position = 0;
                return new ArtifactArchive(stream, null, compressed);
            }

            stream.Position = 0;
            ZipArchive zip;
            try
            {
                zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            }
            catch (InvalidDataException)
            {
                stream.Dispose();
                return null;
            }

            return new ArtifactArchive(stream, zip, TarCompression.None);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // A strong magic selects one decoder first. Raw deflate and Brotli have
    // no magic, so they are probed by decompressing the first tar header
    // block; a strong-magic candidate that failed to probe is still returned
    // when nothing else matches, so reading reports its format error.
    private static TarCompression? DetectCompression(string path, ReadOnlySpan<byte> head)
    {
        TarCompression? hinted = null;
        if (head.Length >= 2 && head[0] == 0x1F && head[1] == 0x8B)
        {
            hinted = TarCompression.GZip;
        }
        else if (head.Length >= 2 && IsZlibHeader(head[0], head[1]))
        {
            hinted = TarCompression.ZLib;
        }

        if (hinted is { } hint && DecodesToTar(path, hint))
        {
            return hint;
        }

        foreach (var candidate in MagiclessProbes)
        {
            if (DecodesToTar(path, candidate))
            {
                return candidate;
            }
        }

        return hinted;
    }

    private static bool DecodesToTar(string path, TarCompression compression)
    {
        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var decoded = Wrap(source, compression);
            Span<byte> header = stackalloc byte[512];
            var total = 0;
            while (total < header.Length)
            {
                var read = decoded.Read(header[total..]);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return LooksLikeTar(header[..total]);
        }
        catch (Exception ex) when (IsDecodeFailure(ex))
        {
            return false;
        }
    }

    private static Stream Wrap(Stream source, TarCompression compression) =>
        Decoders[compression].Create(source);

    private static bool IsDecodeFailure(Exception ex) =>
        ex is InvalidDataException or InvalidOperationException or IOException;

    private static bool IsZipFailure(Exception ex) =>
        IsDecodeFailure(ex) || ex is NotSupportedException;

    private static bool IsZlibHeader(byte first, byte second) =>
        (first & 0x0F) == 8
        && (first >> 4) <= 7
        && ((first << 8) | second) % 31 == 0
        && (second & 0x20) == 0;

    private IEnumerable<ArtifactArchiveEntry> ReadZip()
    {
        foreach (var entry in _zip!.Entries)
        {
            var kind = ArtifactEntryKind.File;
            try
            {
                using var probe = entry.Open();
            }
            catch (Exception ex) when (IsZipFailure(ex))
            {
                kind = ArtifactEntryKind.Unsupported;
            }

            yield return new ArtifactArchiveEntry(entry.FullName, entry.Length, kind, () =>
                OpenZipEntry(entry)
            );
        }
    }

    private Stream OpenZipEntry(ZipArchiveEntry entry)
    {
        try
        {
            return new DecodedStream(entry.Open(), FormatName);
        }
        catch (Exception ex) when (IsZipFailure(ex))
        {
            throw new SeikoException($"invalid {FormatName} archive ({ex.Message})", "io", ex);
        }
    }

    private IEnumerable<ArtifactArchiveEntry> ReadTar()
    {
        using var decoded = Wrap(_stream, _compression);
        using var budgeted = new TarBudgetStream(decoded, CompressionLabel);
        using var reader = new TarReader(budgeted, leaveOpen: true);
        while (true)
        {
            TarEntry? entry;
            try
            {
                entry = reader.GetNextEntry(copyData: false);
            }
            catch (Exception ex) when (IsDecodeFailure(ex))
            {
                throw new SeikoException(
                    $"invalid {CompressionLabel} archive ({ex.Message})",
                    "io",
                    ex
                );
            }

            if (entry is null)
            {
                yield break;
            }

            if (
                entry.EntryType
                is TarEntryType.GlobalExtendedAttributes
                    or TarEntryType.ExtendedAttributes
                    or TarEntryType.LongPath
                    or TarEntryType.LongLink
            )
            {
                continue;
            }

            var kind = entry.EntryType switch
            {
                TarEntryType.RegularFile
                or TarEntryType.V7RegularFile
                or TarEntryType.ContiguousFile => ArtifactEntryKind.File,
                TarEntryType.Directory => ArtifactEntryKind.Directory,
                _ => ArtifactEntryKind.Unsupported,
            };
            var data = entry.DataStream;
            if (kind == ArtifactEntryKind.File && data is null && entry.Length != 0)
            {
                throw new SeikoException(
                    $"invalid {CompressionLabel} archive: entry '{entry.Name}' has no data",
                    "io"
                );
            }

            var compressionLabel = CompressionLabel;
            yield return new ArtifactArchiveEntry(entry.Name, entry.Length, kind, () =>
                data is null ? Stream.Null : new DecodedStream(data, compressionLabel)
            );
        }
    }

    // A tar header block carries an octal checksum of the whole block at
    // offset 148. Checking it first makes tar the preferred reading; a zip
    // never satisfies the check and falls through.
    private static bool LooksLikeTar(ReadOnlySpan<byte> block)
    {
        if (block.Length < 512)
        {
            return false;
        }

        // An empty tar is just the end-of-archive zero blocks.
        if (IsAllZero(block))
        {
            return true;
        }

        long expected = 0;
        var digits = 0;
        foreach (var value in block.Slice(148, 8))
        {
            if (value is 0 or (byte)' ')
            {
                continue;
            }

            if (value < (byte)'0' || value > (byte)'7')
            {
                return false;
            }

            expected = (expected << 3) + (value - '0');
            digits++;
        }

        if (digits == 0)
        {
            return false;
        }

        long unsignedSum = 0;
        long signedSum = 0;
        for (var index = 0; index < 512; index++)
        {
            var value = index is >= 148 and < 156 ? (byte)' ' : block[index];
            unsignedSum += value;
            signedSum += (sbyte)value;
        }

        return expected == unsignedSum || expected == signedSum;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        _zip?.Dispose();
        _stream.Dispose();
    }

    // Shared read-only stream surface for the archive wrappers below.
    private abstract class ReadOnlyStream : Stream
    {
        private readonly Stream _inner;
        private readonly bool _leaveOpen;

        protected ReadOnlyStream(Stream inner, bool leaveOpen = false)
        {
            _inner = inner;
            _leaveOpen = leaveOpen;
        }

        protected Stream Inner => _inner;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    // A compressed tar stream can expand far beyond its input size; the
    // decompressed total is capped at the same extraction budget as zip
    // payload (ADR-0024). Metadata blocks consume the budget too, which is
    // the same layered limit the rest of extraction uses.
    private sealed class BoundedStream : ReadOnlyStream
    {
        private long _total;

        public BoundedStream(Stream inner)
            : base(inner) { }

        public override int Read(Span<byte> buffer) => Count(Inner.Read(buffer));

        private int Count(int read)
        {
            if (read > 0)
            {
                _total += read;
                ArchiveLimits.EnsureTotal(_total);
            }

            return read;
        }
    }

    // Tar metadata blocks (PAX x/g, GNU long path/link) are headers too. The
    // stream parser accounts every header and declared entry size before
    // TarReader hides or consumes metadata, so all tar budgets cover them.
    private sealed class TarBudgetStream : ReadOnlyStream
    {
        private readonly string _label;
        private readonly byte[] _header = new byte[512];
        private int _headerOffset;
        private long _dataBytesRemaining;
        private bool _ended;
        private long _entries;
        private long _declaredTotal;
        private long? _pendingSize;
        private long _paxBytesRemaining;
        private long _paxRecordRemaining;
        private long _paxLength;
        private int _paxLengthDigits;
        private int _paxKeyMatch;
        private bool _paxInValue;
        private bool _paxValueValid;
        private long _paxSize;

        public TarBudgetStream(Stream inner, string label)
            : base(inner, leaveOpen: true)
        {
            _label = label;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = Inner.Read(buffer);
            if (read > 0)
            {
                Account(buffer[..read]);
            }

            return read;
        }

        private void Account(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty && !_ended)
            {
                if (_dataBytesRemaining > 0)
                {
                    var take = (int)Math.Min(_dataBytesRemaining, data.Length);
                    if (_paxBytesRemaining > 0)
                    {
                        var paxTake = (int)Math.Min(take, _paxBytesRemaining);
                        ParsePax(data[..paxTake]);
                        _paxBytesRemaining = Math.Max(0, _paxBytesRemaining - paxTake);
                    }

                    _dataBytesRemaining -= take;
                    data = data[take..];
                    continue;
                }

                var headerTake = Math.Min(512 - _headerOffset, data.Length);
                data[..headerTake].CopyTo(_header.AsSpan(_headerOffset));
                _headerOffset += headerTake;
                data = data[headerTake..];
                if (_headerOffset == 512)
                {
                    _headerOffset = 0;
                    AccountHeader();
                }
            }
        }

        private void AccountHeader()
        {
            if (IsAllZero(_header))
            {
                _ended = true;
                return;
            }

            var typeFlag = _header[156];
            var size = ParseSize(_header.AsSpan(124, 12));
            if (_pendingSize is { } overridden)
            {
                size = overridden;
                _pendingSize = null;
            }

            _entries++;
            ArchiveLimits.EnsureEntryCount((int)_entries);
            ArchiveLimits.EnsureEntrySize(size);
            _declaredTotal += size;
            ArchiveLimits.EnsureTotal(_declaredTotal);
            _dataBytesRemaining = ((size + 511) / 512) * 512;
            if (typeFlag == (byte)'x')
            {
                StartPax(size);
            }
        }

        // A PAX extended header ('x') may carry "size=<decimal>", which
        // TarReader applies to the next entry instead of the ustar size field.
        // The records are parsed as they stream past so the budget uses the
        // same effective size TarReader will read.
        private void StartPax(long size)
        {
            _paxBytesRemaining = size;
            _paxRecordRemaining = 0;
            _paxLength = 0;
            _paxLengthDigits = 0;
            _paxKeyMatch = 0;
            _paxInValue = false;
            _paxValueValid = false;
            _paxSize = 0;
        }

        private void ParsePax(ReadOnlySpan<byte> data)
        {
            foreach (var value in data)
            {
                if (_paxRecordRemaining == 0)
                {
                    if (value is >= (byte)'0' and <= (byte)'9')
                    {
                        if (_paxLength > (long.MaxValue - (value - (byte)'0')) / 10)
                        {
                            AbortPax();
                            return;
                        }

                        _paxLength = _paxLength * 10 + (value - (byte)'0');
                        _paxLengthDigits++;
                    }
                    else if (value == (byte)' ' && _paxLengthDigits > 0)
                    {
                        var record = _paxLength - _paxLengthDigits - 1;
                        if (record <= 0)
                        {
                            AbortPax();
                            return;
                        }

                        _paxRecordRemaining = record;
                        _paxLength = 0;
                        _paxLengthDigits = 0;
                        _paxKeyMatch = 0;
                        _paxInValue = false;
                        _paxValueValid = false;
                        _paxSize = 0;
                    }
                    else
                    {
                        AbortPax();
                        return;
                    }

                    continue;
                }

                if (!_paxInValue)
                {
                    if (value == (byte)'=')
                    {
                        _paxInValue = true;
                        _paxValueValid = _paxKeyMatch == 4;
                        _paxSize = 0;
                    }
                    else if (_paxKeyMatch >= 0)
                    {
                        if (_paxKeyMatch < 4 && value == "size"u8[_paxKeyMatch])
                        {
                            _paxKeyMatch++;
                        }
                        else
                        {
                            _paxKeyMatch = -1;
                        }
                    }
                }
                else if (value == (byte)'\n' && _paxRecordRemaining == 1)
                {
                    if (_paxValueValid)
                    {
                        _pendingSize = _paxSize;
                    }
                }
                else if (_paxValueValid)
                {
                    if (value is >= (byte)'0' and <= (byte)'9')
                    {
                        var digit = value - (byte)'0';
                        if (_paxSize > (long.MaxValue - digit) / 10)
                        {
                            _paxValueValid = false;
                        }
                        else
                        {
                            _paxSize = _paxSize * 10 + digit;
                        }
                    }
                    else
                    {
                        _paxValueValid = false;
                    }
                }

                _paxRecordRemaining--;
            }
        }

        private void AbortPax()
        {
            _paxBytesRemaining = 0;
            _paxRecordRemaining = 0;
        }

        private long ParseSize(ReadOnlySpan<byte> field)
        {
            if ((field[0] & 0x80) != 0)
            {
                var value = (long)(field[0] & 0x7F);
                for (var index = 1; index < field.Length; index++)
                {
                    if (value > (long.MaxValue >> 8))
                    {
                        throw InvalidSize();
                    }

                    value = (value << 8) | field[index];
                }

                return value;
            }

            var size = 0L;
            var digits = 0;
            foreach (var value in field)
            {
                if (value is 0 or (byte)' ')
                {
                    continue;
                }

                if (value < (byte)'0' || value > (byte)'7')
                {
                    throw InvalidSize();
                }

                if (size > (long.MaxValue >> 3))
                {
                    throw InvalidSize();
                }

                size = (size << 3) + (value - (byte)'0');
                digits++;
            }

            return digits == 0 ? 0 : size;
        }

        private SeikoException InvalidSize() =>
            new($"invalid {_label} archive (invalid entry size)", "io");
    }

    // Turns decoder failures (a truncated tar entry, a corrupt zip stream)
    // into the same io error callers already handle for other archive
    // problems. Output-side IO errors are not touched: only reads go through
    // this wrapper.
    private sealed class DecodedStream : ReadOnlyStream
    {
        private readonly string _label;

        public DecodedStream(Stream inner, string label)
            : base(inner)
        {
            _label = label;
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return Inner.Read(buffer);
            }
            catch (Exception ex) when (IsDecodeFailure(ex))
            {
                throw Invalid(ex);
            }
        }

        private SeikoException Invalid(Exception ex) =>
            new($"invalid {_label} archive ({ex.Message})", "io", ex);
    }
}
