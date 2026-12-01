using SevenZip.Compression.LZMA;
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;

namespace FireAxe;

/// <summary>
/// Handles the LZMA-alone format SteamCMD delivers for legacy workshop items: a 13-byte header of
/// one property byte, four dictionary-size bytes and eight uncompressed-size bytes, followed by
/// the LZMA stream. A Garry's Mod legacy item's payload is a GMA archive compressed this way.
/// </summary>
public static class LzmaUtils
{
    private const int HeaderLength = 13;
    private const long MaxUncompressedSize = 8L * 1024 * 1024 * 1024;

    /// <summary>
    /// Whether the file plausibly starts with an LZMA-alone header. This is a cheap shape check,
    /// not a decompression: a caller that needs certainty decodes the file.
    /// </summary>
    public static bool IsLzmaAloneFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[HeaderLength];
            if (stream.Read(header) != HeaderLength)
            {
                return false;
            }
            // The property byte encodes lc, lp and pb; its nine-by-five-by-five encoding caps at
            // 224. The declared size is checked against the same bound DecompressFile enforces.
            if (header[0] > 224)
            {
                return false;
            }
            long uncompressedSize = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(header.Slice(5, 8));
            return uncompressedSize >= 0 && uncompressedSize <= MaxUncompressedSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decompresses an LZMA-alone file into <paramref name="dstPath"/>. Returns false when the
    /// input doesn't decode; a partially written destination file is removed.
    /// </summary>
    public static bool TryDecompressFile(string srcPath, string dstPath)
    {
        ArgumentNullException.ThrowIfNull(srcPath);
        ArgumentNullException.ThrowIfNull(dstPath);

        try
        {
            DecompressFile(srcPath, dstPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(ex, "Failed to decompress the LZMA-alone file: {SrcPath} -> {DstPath}", srcPath, dstPath);
            try
            {
                FileSystemUtils.Delete(dstPath);
            }
            catch (Exception ex2)
            {
                Serilog.Log.Warning(ex2, "Failed to delete the partial decompressed file: {Path}", dstPath);
            }
            return false;
        }
    }

    /// <exception cref="InvalidOperationException">The input is not a valid LZMA-alone stream.</exception>
    /// <exception cref="IOException">A file could not be read or written.</exception>
    public static void DecompressFile(string srcPath, string dstPath)
    {
        using var src = File.OpenRead(srcPath);
        var header = new byte[HeaderLength];
        if (src.Read(header, 0, HeaderLength) != HeaderLength)
        {
            throw new InvalidOperationException("The file is shorter than an LZMA-alone header.");
        }
        long uncompressedSize = BitConverter.ToInt64(header, 5);
        if (uncompressedSize < 0 || uncompressedSize > MaxUncompressedSize)
        {
            throw new InvalidOperationException("The LZMA-alone header declares an implausible size.");
        }

        using var dst = File.Create(dstPath);
        var decoder = new Decoder();
        decoder.SetDecoderProperties(header[..5]);
        decoder.Code(src, dst, src.Length - HeaderLength, uncompressedSize, null);
    }
}
