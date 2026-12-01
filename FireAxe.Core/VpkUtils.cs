using Serilog;
using SteamDatabase.ValvePak;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.RegularExpressions;
using ValveKeyValue;

namespace FireAxe;

public static class VpkUtils
{
    private const string DirectoryVpkSuffix = "_dir.vpk";

    private static readonly Regex s_vpkChunkFileNameRegex = new(@"^(?<stem>.+)_(?<index>\d{3})\.vpk$", RegexOptions.IgnoreCase);

    /// <summary>
    /// Whether the file starts with the VPK magic. A name ending in .vpk is not proof by itself:
    /// a Garry's Mod workshop item downloaded through a direct URL carries GMA bytes.
    /// </summary>
    public static bool IsVpkFile(string vpkFilePath)
    {
        ArgumentNullException.ThrowIfNull(vpkFilePath);

        try
        {
            using var stream = File.OpenRead(vpkFilePath);
            Span<byte> header = stackalloc byte[4];
            if (stream.Read(header) != 4)
            {
                return false;
            }
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x55AA1234;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the file is a data chunk of a multi-part VPK: <c>X_NNN.vpk</c> next to
    /// <c>X_dir.vpk</c>. The engine reads such a chunk only through its directory VPK, so it is
    /// not an addon of its own and must not be imported or mounted separately.
    /// </summary>
    public static bool IsVpkDataChunk(string vpkFilePath)
    {
        ArgumentNullException.ThrowIfNull(vpkFilePath);

        var match = s_vpkChunkFileNameRegex.Match(Path.GetFileName(vpkFilePath));
        if (!match.Success)
        {
            return false;
        }
        string directoryVpkPath = Path.Join(
            Path.GetDirectoryName(vpkFilePath) ?? "",
            match.Groups["stem"].Value + DirectoryVpkSuffix);
        return File.Exists(directoryVpkPath);
    }

    /// <summary>
    /// Splits <c>X_dir.vpk</c> into <c>X</c> and returns false for any other file name.
    /// </summary>
    public static bool TryGetDirectoryVpkStem(string vpkFilePath, [NotNullWhen(true)] out string? stem)
    {
        ArgumentNullException.ThrowIfNull(vpkFilePath);

        var fileName = Path.GetFileName(vpkFilePath);
        if (!fileName.EndsWith(DirectoryVpkSuffix, StringComparison.OrdinalIgnoreCase))
        {
            stem = null;
            return false;
        }
        stem = fileName[..^DirectoryVpkSuffix.Length];
        return true;
    }

    /// <summary>
    /// The data chunks of the multi-part VPK whose directory file is <paramref name="vpkFilePath"/>,
    /// as <c>(path, index)</c> pairs where the index is the three-digit part number.
    /// </summary>
    public static IEnumerable<(string Path, string Index)> EnumerateVpkDataChunks(string vpkFilePath)
    {
        ArgumentNullException.ThrowIfNull(vpkFilePath);

        if (!TryGetDirectoryVpkStem(vpkFilePath, out var stem))
        {
            yield break;
        }
        string directory = Path.GetDirectoryName(vpkFilePath) ?? "";
        string[] siblingPaths;
        try
        {
            siblingPaths = Directory.GetFiles(directory, stem + "_*.vpk");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Exception occurred during enumerating the VPK chunks of {VpkPath}.", vpkFilePath);
            yield break;
        }
        foreach (var siblingPath in siblingPaths)
        {
            var match = s_vpkChunkFileNameRegex.Match(Path.GetFileName(siblingPath));
            if (!match.Success || !match.Groups["stem"].Value.Equals(stem, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            yield return (siblingPath, match.Groups["index"].Value);
        }
    }

    public static VpkAddonInfo? GetAddonInfo(Package pak)
    {
        VpkAddonInfo? addonInfo = null;

        try
        {
            var addonInfoEntry = pak.FindEntry("addoninfo.txt");
            if (addonInfoEntry != null)
            {
                pak.ReadEntry(addonInfoEntry, out byte[] data);
                var kv = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
                var stream = new MemoryStream(data);
                var document = kv.Deserialize(stream);

                var version = document.TryGetChildValueIgnoreCase("addonversion");
                var title = document.TryGetChildValueIgnoreCase("addontitle");
                var author = document.TryGetChildValueIgnoreCase("addonauthor");
                var desc = document.TryGetChildValueIgnoreCase("addondescription");

                string? versionStr = version?.ToString();
                string? titleStr = title?.ToString();
                string? authorStr = author?.ToString();
                string? descStr = desc?.ToString();

                addonInfo = new VpkAddonInfo
                {
                    Version = versionStr,
                    Title = titleStr,
                    Author = authorStr,
                    Description = descStr
                };
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Exception occurred during VpkUtils.GetAddonInfo.");
        }

        return addonInfo;
    }

    public static byte[]? GetAddonImage(Package pak)
    {
        byte[]? image = null;
        try
        {
            var imageEntry = pak.FindEntry("addonimage.jpg");
            if (imageEntry != null)
            {
                pak.ReadEntry(imageEntry, out image);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Exception in VpkUtils.GetAddonImage.");
        }
        return image;
    }
}
