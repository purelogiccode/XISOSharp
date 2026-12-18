using System.Buffers;
using System.Security.Cryptography;

namespace XISOSharp;

/// <summary>
/// Streams a file through the same deterministic <c>.xbe</c> media-enable patch that
/// <see cref="XisoWriter"/> applies during create/rewrite and hashes the resulting bytes.
/// Used by <see cref="XisoValidator"/> so post-conversion checksum verification accepts
/// the intentional patch instead of reporting a false checksum mismatch.
/// </summary>
internal static class MediaEnableHasher
{
    /// <summary>Overlap retained between chunks so a pattern spanning a boundary is patched.</summary>
    private const int Overlap = Constants.MediaEnableLength - 1;

    /// <summary>
    /// Computes the hash of <paramref name="length"/> bytes read through
    /// <paramref name="read"/> after applying the media-enable patch.
    /// </summary>
    /// <param name="algorithm">Hash algorithm to use.</param>
    /// <param name="length">Exact number of file bytes to consume.</param>
    /// <param name="read">Reads up to the requested count into the buffer at the given offset.</param>
    /// <returns>The hash of the patched file data.</returns>
    /// <exception cref="TruncatedCopyException">The source ended before <paramref name="length"/> bytes.</exception>
    internal static byte[] ComputeHash(HashAlgorithmName algorithm, long length,
        Func<byte[], int, int, int> read)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(read);

        using HashAlgorithm hasher = CreateHashAlgorithm(algorithm);
        if (length == 0)
        {
            return hasher.ComputeHash(Array.Empty<byte>());
        }

        // Match XisoWriter.WriteFileData's chunking so the patched byte stream is identical.
        int bufSize = Math.Max(Constants.SectorSize, Constants.ReadWriteBufferSize) + 1;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize + 1);
        try
        {
            BoyerMoore matcher = new(Constants.MediaEnable);
            matcher.Init();
            long remaining = length;
            int written = 0;

            while (remaining > 0)
            {
                int toRead = (int)Math.Min(remaining, bufSize - written);
                int n = read(buffer, written, toRead);
                if (n <= 0)
                {
                    throw new TruncatedCopyException(length, length - remaining);
                }

                remaining -= n;
                int available = written + n;
                buffer[available] = 0;

                int searchPos = 0;
                while (searchPos < available)
                {
                    int found = matcher.Search(buffer, searchPos, available - searchPos);
                    if (found < 0) break;
                    buffer[found + Constants.MediaEnableBytePos] = Constants.MediaEnableByte;
                    searchPos = found + Constants.MediaEnableLength;
                }

                if (remaining > 0)
                {
                    int emit = available - Overlap;
                    if (emit > 0)
                    {
                        hasher.TransformBlock(buffer, 0, emit, null, 0);
                        Array.Copy(buffer, emit, buffer, 0, Overlap);
                        written = Overlap;
                    }
                    else
                    {
                        written = available;
                    }
                }
                else
                {
                    hasher.TransformBlock(buffer, 0, available, null, 0);
                    written = 0;
                }
            }

            hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hasher.Hash ?? Array.Empty<byte>();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static HashAlgorithm CreateHashAlgorithm(HashAlgorithmName algorithm)
    {
        if (algorithm == HashAlgorithmName.MD5) return MD5.Create();
        if (algorithm == HashAlgorithmName.SHA256) return SHA256.Create();
        if (algorithm == HashAlgorithmName.SHA1) return SHA1.Create();
        if (algorithm == HashAlgorithmName.SHA384) return SHA384.Create();
        if (algorithm == HashAlgorithmName.SHA512) return SHA512.Create();

        throw new NotSupportedException($"Hash algorithm '{algorithm.Name}' is not supported.");
    }
}
