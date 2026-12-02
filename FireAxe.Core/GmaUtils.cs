using Serilog;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;

namespace FireAxe;

/// <summary>One file inside a GMA archive: its virtual path, size, CRC and payload offset.</summary>
public sealed record GmaFileEntry
{
    public required string Path { get; init; }

    public required ulong Size { get; init; }

    public required uint Crc { get; init; }

    /// <summary>Offset of the file's bytes from the start of the archive.</summary>
    public required long DataOffset { get; init; }
}

/// <summary>
/// The header and file table of a GMA archive, read without touching the payload. The metadata
/// fields stay null when the archive's version doesn't carry them (version 1 has none at all).
/// </summary>
public sealed class GmaFileInfo
{
    public required byte Version { get; init; }

    public required ulong SteamId { get; init; }

    public required DateTime Timestamp { get; init; }

    public required IReadOnlyList<string> RequiredContent { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public string? Author { get; init; }

    public required IReadOnlyList<GmaFileEntry> Entries { get; init; }
}

/// <summary>
/// Reads the GMA ("Garry's Mod Addon") archive format the Garry's Mod engine mounts. The layout
/// differs by version: the required-content list is absent in version 1, the inline name,
/// description and author exist only from version 3 on (version 2 writes them after the payload
/// instead), and every version ends with a CRC32 of the whole file.
/// </summary>
public static class GmaUtils
{
    public const string Magic = "GMAD";

    // The versions the Garry's Mod engine mounts; 3 is what today's gmad and workshop upload write.
    public const byte MinVersion = 1;
    public const byte MaxVersion = 3;

    private const int MaxStringBytes = 64 * 1024;
    private const int MaxRequiredContentCount = 4096;
    private const int MaxEntryCount = 1 << 20;

    /// <summary>
    /// Whether the file starts with the GMA magic. A name ending in .gma is not proof by itself:
    /// a legacy workshop payload is installed under that name while still LZMA-compressed.
    /// </summary>
    public static bool HasMagic(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[4];
            if (stream.Read(header) != 4)
            {
                return false;
            }
            return BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x44414D47; // "GMAD"
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool TryReadFileTable(string path, [NotNullWhen(true)] out GmaFileInfo? fileInfo)
    {
        ArgumentNullException.ThrowIfNull(path);

        try
        {
            fileInfo = ReadFileTable(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Exception occurred during reading the GMA file table: {Path}", path);
            fileInfo = null;
            return false;
        }
    }

    /// <exception cref="InvalidDataException">The file is not a readable GMA archive.</exception>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static GmaFileInfo ReadFileTable(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        // The magic is a fixed 4-byte field; the version byte right after it is not a terminator.
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != Magic)
        {
            throw new InvalidDataException($"The file is not a GMA archive: missing the \"{Magic}\" magic.");
        }
        byte version = reader.ReadByte();
        if (version is < MinVersion or > MaxVersion)
        {
            throw new InvalidDataException($"The GMA version {version} is not supported.");
        }

        ulong steamId = reader.ReadUInt64();
        DateTime timestamp = UnixTimeToDateTime(reader.ReadUInt64());

        // The required-content list is a sequence of null-terminated strings ended by an empty one.
        // Version 1 has no list at all.
        var requiredContent = new List<string>();
        if (version >= 2)
        {
            while (true)
            {
                string item = ReadCString(reader);
                if (item.Length == 0)
                {
                    break;
                }
                requiredContent.Add(item);
                if (requiredContent.Count > MaxRequiredContentCount)
                {
                    throw new InvalidDataException("The GMA required-content list is implausibly long.");
                }
            }
        }

        // Version 3 carries the workshop metadata inline; version 2 writes it after the payload.
        string? name = null;
        string? description = null;
        string? author = null;
        if (version >= 3)
        {
            name = ReadCString(reader);
            description = ReadCString(reader);
            author = ReadCString(reader);
            // The addon version, uninteresting here.
            reader.BaseStream.Seek(4, SeekOrigin.Current);
        }

        var entries = new List<GmaFileEntry>();
        long dataOffset = reader.BaseStream.Position;
        while (true)
        {
            uint id = reader.ReadUInt32();
            if (id == 0)
            {
                break;
            }
            string entryPath = ReadCString(reader);
            ulong size = reader.ReadUInt64();
            uint crc = reader.ReadUInt32();
            entries.Add(new GmaFileEntry { Path = entryPath, Size = size, Crc = crc, DataOffset = 0 });
            if (entries.Count > MaxEntryCount)
            {
                throw new InvalidDataException("The GMA file table is implausibly long.");
            }
        }
        long dataStart = reader.BaseStream.Position;
        long offset = dataStart;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            entries[i] = entry with { DataOffset = offset };
            offset += (long)entry.Size;
        }

        if (version == 2)
        {
            // The version 2 metadata sits after the payload. A truncated file leaves nothing to
            // read; the fields are optional, so a failed read just means no metadata.
            try
            {
                reader.BaseStream.Seek(offset, SeekOrigin.Begin);
                name = ReadCString(reader);
                description = ReadCString(reader);
                author = ReadCString(reader);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                Log.Debug(ex, "Failed to read the version 2 metadata of the GMA file: {Path}", path);
            }
        }

        return new GmaFileInfo
        {
            Version = version,
            SteamId = steamId,
            Timestamp = timestamp,
            RequiredContent = requiredContent,
            Name = name,
            Description = description,
            Author = author,
            Entries = entries,
        };
    }

    /// <summary>
    /// Extracts the <c>addonimage.jpg</c> entry of the archive, the conventional thumbnail a
    /// workshop upload carries, or null when the archive has none.
    /// </summary>
    public static byte[]? GetAddonImage(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (!TryReadFileTable(path, out var fileInfo))
        {
            return null;
        }
        var imageEntry = null as GmaFileEntry;
        foreach (var entry in fileInfo.Entries)
        {
            if (string.Equals(entry.Path, "addonimage.jpg", StringComparison.OrdinalIgnoreCase))
            {
                imageEntry = entry;
                break;
            }
        }
        if (imageEntry is null)
        {
            return null;
        }
        try
        {
            using var stream = File.OpenRead(path);
            stream.Seek(imageEntry.DataOffset, SeekOrigin.Begin);
            var bytes = new byte[imageEntry.Size];
            int read = 0;
            while (read < bytes.Length)
            {
                int count = stream.Read(bytes, read, bytes.Length - read);
                if (count == 0)
                {
                    return null;
                }
                read += count;
            }
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Exception in GmaUtils.GetAddonImage.");
            return null;
        }
    }

    private static string ReadCString(BinaryReader reader)
    {
        var bytes = new List<byte>(64);
        while (true)
        {
            byte b = reader.ReadByte();
            if (b == 0)
            {
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(b);
            if (bytes.Count > MaxStringBytes)
            {
                throw new InvalidDataException("The null-terminated string is implausibly long.");
            }
        }
    }

    private static DateTime UnixTimeToDateTime(ulong unixTime)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds((long)unixTime).UtcDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return default;
        }
    }
}
