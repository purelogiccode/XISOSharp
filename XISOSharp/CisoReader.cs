using System.Buffers.Binary;
using System.IO.Compression;
using XISOSharp.Logging;
using XISOSharp.Models;

namespace XISOSharp;

/// <summary>
/// CISO / CSO decompression and random-access reader.
/// Handles version 1 (DEFLATE, plain=high bit) and version 2 (LZ4, compressed=high bit)
/// for interoperability with <c>ciso 0.2.1</c> / <c>xdvdfs</c> and classic tools, including
/// split <c>.1.cso</c>/<c>.2.cso</c>… part files (<c>ciso::split::SplitFileReader</c> parity).
/// </summary>
public static class CisoReader
{
    /// <summary>CISO block size in bytes (2048, matches XISO sector size).</summary>
    public const int BlockSize = 2048;

    /// <summary>CISO magic <c>0x4F534943</c> ("CISO" little-endian).</summary>
    public const uint Magic = 0x4F534943u;

    /// <summary>CISO header size in bytes (24).</summary>
    public const uint HeaderSize = 24;

    /// <summary>
    /// Returns true if <paramref name="path"/> is a CISO/CSO file (checks magic + header size).
    /// Accepts single files and the first part of a split image (<c>*.1.cso</c>).
    /// A probe, not a verdict: ordinary I/O failures (missing file, access denied,
    /// truncated header) report <c>false</c> so callers fall through to the plain
    /// ISO path, whose open then raises the accurate error. Only unexpected
    /// (non-I/O) failures propagate.
    /// </summary>
    public static bool IsCso(string path, XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256);
            if (fs.Length < HeaderSize) return false;
            Span<byte> hdr = stackalloc byte[24];
            int n = fs.Read(hdr);
            if (n != 24) return false;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[..4]);
            uint hsize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
            byte ver = hdr[20];
            return magic == Magic && hsize == HeaderSize &&
                   (ver == CisoWriter.VersionDeflate || ver == CisoWriter.VersionLz4);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogDebug($"CISO probe failed for '{path}': {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Decompresses a CISO/CSO file to an ISO file. Accepts split input
    /// (<c>image.1.cso</c>, with <c>image.2.cso</c>, … resolved alongside). Returns 0 on success, 1 on error.
    /// </summary>
    public static int DecompressToIso(string csoPath, string? outputIsoPath = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(csoPath)) throw new FileNotFoundException($"CSO not found: {csoPath}");

        string output = outputIsoPath ?? DeriveDefaultIsoPath(csoPath);
        if (XisoPaths.AreSamePath(csoPath, output))
            throw new IOException("Source and destination paths are the same");

        string temp = $"{output}.{Guid.NewGuid():N}.tmp";
        try
        {
            using Stream src = OpenReadStream(csoPath);
            try
            {
                using (FileStream dst = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    DecompressStream(src, dst, progress, ct);
                }

                File.Move(temp, output, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // CISO/format failures keep their own type and message; host I/O
                // failures (including the FAT32 4 GB limit) gain the destination
                // path and an actionable cause. InvalidDataException is a
                // SystemException (not an IOException), so it already propagates
                // untouched; EndOfStreamException is an IOException and must not
                // be re-wrapped.
                if (ex is EndOfStreamException)
                {
                    throw;
                }

                throw new IOException(HostIoDiagnostics.Describe(ex, "writing the decompressed ISO", output), ex);
            }
        }
        finally
        {
            TryDeleteFile(temp);
        }

        Logger.Log($"Decompressed {csoPath} -> {output} ({new FileInfo(output).Length} bytes)\n");
        return 0;
    }

    /// <summary>
    /// Asynchronous variant of <see cref="DecompressToIso"/>.
    /// Decompresses a CISO/CSO file to an ISO file on a thread-pool thread.
    /// </summary>
    /// <param name="csoPath">Source CISO/CSO path (single file or split <c>*.1.cso</c> parts).</param>
    /// <param name="outputIsoPath">Destination ISO path; if <c>null</c>, derived from <paramref name="csoPath"/> (<c>.iso</c>).</param>
    /// <param name="progress">Optional progress channel.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>0 on success, 1 on error; throws on invalid arguments.</returns>
    /// <param name="log">Optional per-operation log sink and policy overrides.</param>
    public static async Task<int> DecompressToIsoAsync(string csoPath, string? outputIsoPath = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        XisoLogOptions? log = null) =>
        await Task.Run(() => DecompressToIso(csoPath, outputIsoPath, progress, ct, log), ct).ConfigureAwait(false);

    /// <summary>
    /// Decompresses a CISO stream to an output stream. Both must be seekable.
    /// Supports both DEFLATE (v1) and LZ4 (v2) payloads. Version 2 payloads are the per-sector
    /// LZ4 frame with the 7-byte frame header and 4-byte end mark stripped
    /// (<c>[u32 LE block info][block data]</c>, block-info high bit = uncompressed block),
    /// as produced by <c>ciso 0.2.1</c> / <c>xdvdfs compress</c>.
    /// </summary>
    public static void DecompressStream(Stream source, Stream dest,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default,
        XisoLogOptions? log = null)
    {
        using IDisposable logScope = XisoLogScope.Begin(log);
        ct.ThrowIfCancellationRequested();
        if (!source.CanSeek) throw new ArgumentException("Source must be seekable", nameof(source));
        if (!dest.CanSeek) throw new ArgumentException("Destination must be seekable", nameof(dest));

        Span<byte> header = stackalloc byte[24];
        source.Seek(0, SeekOrigin.Begin);
        ReadExact(source, header);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        uint hsize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        ulong uncompressedSize = BinaryPrimitives.ReadUInt64LittleEndian(header[8..16]);
        uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
        byte version = header[20];
        byte align = header[21];

        if (magic != Magic) throw new InvalidDataException("Not a CISO file (bad magic)");
        if (hsize != HeaderSize) throw new InvalidDataException($"Unsupported CISO header size {hsize} (expected 24)");
        if (version != CisoWriter.VersionDeflate && version != CisoWriter.VersionLz4)
            throw new InvalidDataException($"Unsupported CISO version {version} (expected 1 or 2)");
        if (blockSize != BlockSize)
            throw new InvalidDataException($"Unsupported CISO block size {blockSize} (expected 2048)");
        if (align > 2)
            throw new InvalidDataException($"Unsupported CISO index alignment {align} (expected 0..2)");

        // Validate the u64 size claim BEFORE allocating anything from it: a
        // large-but-plausible claim (e.g. 1 TB in a 2 GB sparse file) would
        // otherwise allocate gigabytes of index before the file-size guard runs.
        if (uncompressedSize > long.MaxValue)
            throw new InvalidDataException($"CISO uncompressed size {uncompressedSize} exceeds supported range");
        long totalBlocks = (long)((uncompressedSize + blockSize - 1) / blockSize);
        long indexLen = totalBlocks + 1;
        if (indexLen > int.MaxValue)
        {
            throw new InvalidDataException(
                $"CISO index too large ({indexLen} entries) for claimed size {uncompressedSize}");
        }

        int indexCount = (int)indexLen;
        if ((long)indexCount * 4 > source.Length - HeaderSize)
            throw new InvalidDataException("CISO index table exceeds file size");

        uint[] indexEntries = new uint[indexCount];
        Span<byte> leBuf = stackalloc byte[4];
        // Index starts at 24
        for (int i = 0; i < indexCount; i++)
        {
            ReadExact(source, leBuf);
            indexEntries[i] = BinaryPrimitives.ReadUInt32LittleEndian(leBuf);
        }

        // Decompress each sector
        dest.Seek(0, SeekOrigin.Begin);
        byte[] blockBuf = new byte[BlockSize];
        long written = 0;

        progress?.Report(new ProgressInfo(ProgressInfoType.FileCount, Count: totalBlocks));

        // LIB-03: a marked sparse destination lets all-zero sectors become holes.
        bool sparseOutput = dest is FileStream sparseStream && SparseFile.TryEnable(sparseStream);

        for (long sector = 0; sector < totalBlocks; sector++)
        {
            ct.ThrowIfCancellationRequested();

            uint rawEntry = indexEntries[sector];
            uint rawNext = indexEntries[sector + 1];
            bool isPlain;
            if (version == CisoWriter.VersionDeflate)
            {
                // classic: high bit = plain
                isPlain = (rawEntry & 0x80000000u) != 0;
            }
            else // version 2 LZ4
            {
                // rust: high bit = compressed
                isPlain = (rawEntry & 0x80000000u) == 0;
            }

            ulong offset = (rawEntry & 0x7FFFFFFFu) * (ulong)(1u << align);
            ulong nextOffset = (rawNext & 0x7FFFFFFFu) * (ulong)(1u << align);
            if (nextOffset < offset)
            {
                throw new InvalidDataException(
                    $"CISO index corruption at sector {sector}: next {nextOffset} < offset {offset}");
            }

            long dataLen = (long)(nextOffset - offset);
            if (dataLen < 0) throw new InvalidDataException($"Negative data length at sector {sector}");
            if (offset > (ulong)source.Length || nextOffset > (ulong)source.Length)
            {
                throw new InvalidDataException(
                    $"CISO index points outside the file at sector {sector} (offset {offset}, next {nextOffset}, length {source.Length}).");
            }

            if (!isPlain && dataLen > BlockSize * 4L)
            {
                throw new InvalidDataException(
                    $"CISO compressed sector {sector} span {dataLen} exceeds the sane {BlockSize * 4}-byte cap.");
            }

            source.Seek((long)offset, SeekOrigin.Begin);

            // The final index entry stores position >> align, rounding down, so the last
            // compressed block's gap can be up to (1 << align) - 1 bytes short of the true
            // payload. The real bytes are present in the file — extend the read for the
            // last sector (ciso read.rs instead pads with zeros, which corrupts payloads
            // whose tail is non-zero).
            long readLen = dataLen;
            if (!isPlain && sector == totalBlocks - 1)
                readLen = Math.Min(dataLen + (1L << align) - 1, source.Length - (long)offset);

            if (isPlain)
            {
                // Plain block: read BlockSize bytes directly (ignore dataLen which may include alignment pad)
                // But ensure we don't read beyond nextOffset if pad present; plain size is BlockSize.
                long toRead = BlockSize;
                // Clamp to remaining uncompressed size for last block
                if (written + toRead > (long)uncompressedSize)
                    toRead = (long)uncompressedSize - written;

                int read = 0;
                while (read < toRead)
                {
                    int n = source.Read(blockBuf, read, (int)(toRead - read));
                    if (n == 0) throw new EndOfStreamException($"Unexpected EOF at plain sector {sector}");
                    read += n;
                }

                dest.Write(blockBuf, 0, (int)toRead);
                written += toRead;
            }
            else
            {
                // Compressed: payload at offset; may include trailing alignment pad for
                // non-final sectors, and the final sector's gap may round down (see above).
                if (readLen <= 0)
                    throw new InvalidDataException($"Zero-length compressed sector {sector}");

                byte[] compBuf = new byte[readLen];
                int compRead = 0;
                while (compRead < readLen)
                {
                    int n = source.Read(compBuf, compRead, (int)(readLen - compRead));
                    if (n == 0) break;
                    compRead += n;
                }

                if (compRead < readLen)
                    Array.Resize(ref compBuf, compRead);

                int expected = (int)Math.Min(BlockSize, (long)uncompressedSize - written);
                byte[] sectorData = DecompressSector(version, align, compBuf, expected);

                SparseFile.WriteOrSeekZeros(dest, sectorData.AsSpan(0, expected), sparseOutput);
                written += expected;
            }

            progress?.Report(new ProgressInfo(ProgressInfoType.FileAdded, Path: $"/sector/{sector}", Sector: sector,
                Size: BlockSize));
        }

        // The loop above must emit exactly the claimed size: sector decoders
        // either produce their full block or throw, so any shortfall here is a
        // truncated payload. Fail loudly instead of zero-padding it into a
        // corrupt-but-plausible image (BUG-LIB-009).
        if (written != (long)uncompressedSize)
        {
            throw new InvalidDataException(
                $"CISO payload truncated: decoded {written} of {uncompressedSize} claimed bytes");
        }

        // Truncate/ensure dest length equals uncompressedSize
        if (dest is FileStream fs)
        {
            fs.SetLength((long)uncompressedSize);
        }
        else
        {
            // For MemoryStream etc., truncate if needed
            if (dest.Length != (long)uncompressedSize)
            {
                try
                {
                    dest.SetLength((long)uncompressedSize);
                }
                catch
                {
                    // ignored
                }
            }
        }

        progress?.Report(new ProgressInfo(ProgressInfoType.FinishedPacking));
    }

    /// <summary>
    /// Random-access read from a CISO file, single or split (<c>*.1.cso</c> parts), decompressing
    /// the sector(s) containing the requested range.
    /// </summary>
    public static void ReadFromCso(string csoPath, long offset, Span<byte> buffer)
    {
        using Stream fs = OpenReadStream(csoPath);
        ReadFromCsoCore(fs, offset, buffer);
    }

    /// <summary>
    /// Random-access read from an open CISO file stream (decompresses the sector(s) containing the requested range).
    /// </summary>
    /// <param name="csoFs">Open CISO file stream (seekable, readable).</param>
    /// <param name="offset">Byte offset in the uncompressed image.</param>
    /// <param name="buffer">Destination buffer to fill.</param>
    public static void ReadFromCso(FileStream csoFs, long offset, Span<byte> buffer) =>
        ReadFromCsoCore(csoFs, offset, buffer);

    private static void ReadFromCsoCore(Stream csoFs, long offset, Span<byte> buffer)
    {
        // Minimal random-access: decompress whole needed sectors
        Span<byte> header = stackalloc byte[24];
        csoFs.Seek(0, SeekOrigin.Begin);
        ReadExact(csoFs, header);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        uint hsize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        ulong uncompressedSize = BinaryPrimitives.ReadUInt64LittleEndian(header[8..16]);
        uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
        byte version = header[20];
        byte align = header[21];
        if (magic != Magic || hsize != HeaderSize || blockSize != BlockSize)
            throw new InvalidDataException("Invalid CISO header");
        if (version != CisoWriter.VersionDeflate && version != CisoWriter.VersionLz4)
            throw new InvalidDataException($"Unsupported CISO version {version}");
        if (align > 2)
            throw new InvalidDataException($"Invalid CISO alignment {align} (expected 0..2)");
        if (uncompressedSize > long.MaxValue)
            throw new InvalidDataException("Invalid CISO uncompressed size");

        long totalBlocks = (long)((uncompressedSize + blockSize - 1) / blockSize);
        long indexLen = totalBlocks + 1;
        // The index table must fit in the file: a crafted header cannot drive a
        // huge allocation (Todo #27).
        long maxIndexEntries = Math.Max(0L, (csoFs.Length - HeaderSize) / 4);
        if (indexLen > maxIndexEntries)
        {
            throw new InvalidDataException(
                $"Invalid CISO index: {indexLen} entries do not fit in the {csoFs.Length}-byte file");
        }

        uint[] indexEntries = new uint[indexLen];
        Span<byte> leBuf = stackalloc byte[4];
        for (long i = 0; i < indexLen; i++)
        {
            ReadExact(csoFs, leBuf);
            indexEntries[i] = BinaryPrimitives.ReadUInt32LittleEndian(leBuf);
        }

        long bufferPos = 0;
        long remaining = buffer.Length;
        long currentOffset = offset;
        long imageSize = (long)uncompressedSize;

        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        while (remaining > 0)
        {
            long sector = currentOffset / BlockSize;
            long sectorOffset = currentOffset % BlockSize;
            // Offsets beyond the addressable blocks stay out of range...
            if (sector >= totalBlocks) throw new ArgumentOutOfRangeException(nameof(offset));

            // ...while reads at/after the logical end (inside the last block's
            // zero padding) return no data, like the block-device EOF paths,
            // instead of the padding bytes (Todo #59).
            long valid = imageSize - currentOffset;
            if (valid <= 0)
            {
                buffer[(int)bufferPos..].Clear();
                break;
            }

            uint rawEntry = indexEntries[sector];
            uint rawNext = indexEntries[sector + 1];
            bool isPlain = version == CisoWriter.VersionDeflate
                ? (rawEntry & 0x80000000u) != 0
                : (rawEntry & 0x80000000u) == 0;

            ulong off = (rawEntry & 0x7FFFFFFFu) * (ulong)(1u << align);
            ulong nextOff = (rawNext & 0x7FFFFFFFu) * (ulong)(1u << align);
            if (nextOff < off)
            {
                throw new InvalidDataException(
                    $"CISO index corruption at sector {sector}: next {nextOff} < offset {off}");
            }

            if (off > (ulong)csoFs.Length || nextOff > (ulong)csoFs.Length)
            {
                throw new InvalidDataException(
                    $"CISO index points outside the file at sector {sector} (offset {off}, next {nextOff}, length {csoFs.Length}).");
            }

            long dataLen = (long)(nextOff - off);
            csoFs.Seek((long)off, SeekOrigin.Begin);

            byte[] sectorData = new byte[BlockSize];
            if (isPlain)
            {
                // Read plain sector
                int n = 0;
                while (n < BlockSize)
                {
                    int r = csoFs.Read(sectorData, n, BlockSize - n);
                    if (r == 0) throw new EndOfStreamException();
                    n += r;
                }
            }
            else
            {
                if (dataLen <= 0) throw new InvalidDataException($"Zero-length compressed sector {sector}");
                if (dataLen > BlockSize * 4L)
                {
                    throw new InvalidDataException(
                        $"CISO compressed sector {sector} span {dataLen} exceeds the sane {BlockSize * 4}-byte cap.");
                }

                // The last sector's index gap can round down (final entry stores
                // position >> align); extend the read to recover the true payload.
                long readLen = dataLen;
                if (sector == totalBlocks - 1)
                    readLen = Math.Min(dataLen + (1L << align) - 1, csoFs.Length - (long)off);

                byte[] compBuf = new byte[readLen];
                int n = 0;
                while (n < readLen)
                {
                    int r = csoFs.Read(compBuf, n, (int)(readLen - n));
                    if (r == 0) break;
                    n += r;
                }

                if (n < readLen)
                    Array.Resize(ref compBuf, n);

                sectorData = DecompressSector(version, align, compBuf, BlockSize);
            }

            long toCopy = Math.Min(Math.Min(remaining, BlockSize - sectorOffset), valid);
            sectorData.AsSpan((int)sectorOffset, (int)toCopy).CopyTo(buffer.Slice((int)bufferPos, (int)toCopy));
            bufferPos += toCopy;
            remaining -= toCopy;
            currentOffset += toCopy;
        }
    }

    /// <summary>
    /// Opens a CISO source for reading: a plain <c>.cso</c> file or, for a split path
    /// (<c>*.1.cso</c>), a composite stream over all <c>*.N.cso</c> parts.
    /// </summary>
    private static Stream OpenReadStream(string path)
    {
        if (CisoSplitFile.IsSplitPath(path))
        {
            List<FileStream> parts = CisoSplitFile.OpenParts(path);
            if (parts.Count == 0) throw new FileNotFoundException($"CSO not found: {path}");
            return parts.Count == 1 ? parts[0] : new CisoSplitInputStream(parts);
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
    }

    /// <summary>
    /// Decodes one CISO sector payload to exactly <paramref name="expected"/> bytes.
    /// Version 2 first tries the strict <c>[u32 LE block info][block data]</c> framing;
    /// both versions then fall back to alignment-trim + codec attempts for robustness
    /// against non-conforming writers.
    /// </summary>
    internal static byte[] DecompressSector(byte version, byte align, byte[] payload, int expected)
    {
        if (version == CisoWriter.VersionLz4)
        {
            byte[]? strict = TryDecodeV2Payload(payload, expected);
            if (strict != null) return strict;
        }

        // Lenient fallbacks: trailing zero bytes may be alignment padding, so try
        // trimming them before decoding.
        int maxTrim = Math.Max(align == 0 ? 0 : (1 << align) - 1, 3);
        for (int trim = 0; trim <= maxTrim && trim <= payload.Length; trim++)
        {
            int tryLen = payload.Length - trim;
            if (tryLen <= 0) continue;
            bool tailZero = true;
            for (int z = tryLen; z < payload.Length; z++)
            {
                if (payload[z] != 0)
                {
                    tailZero = false;
                    break;
                }
            }

            if (!tailZero && trim != 0) continue;

            byte[]? decoded = TryDecodeAny(version, payload.AsSpan(0, tryLen), expected);
            if (decoded != null) return decoded;
        }

        byte[]? full = TryDecodeAny(version, payload, expected);
        if (full != null) return full;

        throw new InvalidDataException(
            $"Failed to decompress CISO sector ({payload.Length}-byte payload, version {version}, expected {expected} bytes)");
    }

    /// <summary>
    /// Strict CISO v2 payload decode: the payload is the sector's LZ4 frame with the 7-byte
    /// frame header and 4-byte end mark stripped — <c>[u32 LE block info][block data]</c> where
    /// the block-info high bit marks an uncompressed (raw) block. This mirrors
    /// <c>ciso read.rs</c>, which re-adds the <c>LZ4_HEADER</c> before handing the data to the
    /// frame decoder.
    /// </summary>
    private static byte[]? TryDecodeV2Payload(byte[] payload, int expected)
    {
        if (payload.Length < 4) return null;
        uint sizeField = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
        int blockLen = (int)(sizeField & 0x7FFFFFFFu);
        if (blockLen <= 0 || blockLen > payload.Length - 4) return null;

        Span<byte> body = payload.AsSpan(4, blockLen);
        if ((sizeField & 0x80000000u) != 0)
        {
            // The frame stored the sector uncompressed.
            return body.Length >= expected ? body.Slice(0, expected).ToArray() : null;
        }

        byte[] dst = new byte[BlockSize];
        try
        {
            int n = Lz4.Decompress(body, dst);
            // Accept an exact remainder or a full (zero-padded) last block.
            if (n == expected || (n == BlockSize && expected < BlockSize))
                return dst[..expected];
        }
        catch
        {
            // fall through to lenient paths
        }

        return null;
    }

    /// <summary>
    /// Sector payload codec tried during CISO decompression. The declared version is tried
    /// first, then the other codec as a cross-compatibility fallback.
    /// </summary>
    private enum SectorCodec
    {
        /// <summary>LZ4 sector payload (CISO version 2).</summary>
        Lz4,

        /// <summary>Raw DEFLATE sector payload (CISO version 1).</summary>
        Deflate
    }

    private static byte[]? TryDecodeAny(byte version, ReadOnlySpan<byte> data, int expected)
    {
        // Declared codec first, then the cross-codec fallback (e.g. DEFLATE bytes under a v2 header).
        SectorCodec primary = version == CisoWriter.VersionLz4 ? SectorCodec.Lz4 : SectorCodec.Deflate;
        SectorCodec secondary = primary == SectorCodec.Lz4 ? SectorCodec.Deflate : SectorCodec.Lz4;
        return TryDecode(primary, data, expected) ?? TryDecode(secondary, data, expected);
    }

    private static byte[]? TryDecode(SectorCodec codec, ReadOnlySpan<byte> data, int expected)
    {
        byte[] decoded;
        try
        {
            decoded = codec == SectorCodec.Lz4 ? DecodeLz4(data) : DecodeDeflate(data);
        }
        catch
        {
            return null;
        }

        // Accept an exact match, or a full zero-padded last block truncated to the remainder.
        if (decoded.Length == expected) return decoded;
        if (decoded.Length == BlockSize && expected < BlockSize) return decoded[..expected];
        return null;
    }

    private static byte[] DecodeLz4(ReadOnlySpan<byte> data)
    {
        byte[] dst = new byte[BlockSize];
        int n = Lz4.Decompress(data, dst);
        return dst[..n];
    }

    private static byte[] DecodeDeflate(ReadOnlySpan<byte> data)
    {
        using MemoryStream ms = new(data.ToArray());
        using DeflateStream ds = new(ms, CompressionMode.Decompress);
        byte[] output = new byte[BlockSize + 1];
        int total = 0;
        while (total < output.Length)
        {
            int read = ds.Read(output, total, output.Length - total);
            if (read == 0) break;
            total += read;
        }

        if (total > BlockSize)
        {
            throw new InvalidDataException(
                $"DEFLATE sector expands past the {BlockSize}-byte block size.");
        }

        return output[..total];
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort cleanup of a partial temp output.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup of a partial temp output.
        }
    }

    private static void ReadExact(Stream s, Span<byte> buf)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = s.Read(buf[offset..]);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    /// <summary>
    /// Derives the default <c>.iso</c> output path for <paramref name="csoPath"/>
    /// (same rule <see cref="DecompressToIso"/> uses when no explicit output is given):
    /// the <c>.cso</c>/<c>.1.cso</c> suffix is replaced with <c>.iso</c>.
    /// </summary>
    public static string DeriveDefaultIsoPath(string csoPath)
    {
        string dir = Path.GetDirectoryName(csoPath) ?? "";
        string file = Path.GetFileName(csoPath);
        // Strip .cso and restore .iso
        if (file.EndsWith(".1.cso", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^".1.cso".Length] + ".iso";
        }
        else if (file.EndsWith(".cso", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^4] + ".iso";
        }
        else
        {
            string ext = Path.GetExtension(file);
            if (!string.IsNullOrEmpty(ext))
                file = Path.ChangeExtension(file, ".iso");
            else
                file += ".iso";
        }

        return Path.Combine(dir, file);
    }
}
