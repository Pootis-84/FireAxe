using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using ValveKeyValue;

namespace FireAxe;

public static class GamePathUtils
{
    private const string LibraryFoldersFileName = "libraryfolders.vdf";

    /// <summary>
    /// A game path is valid when it is a rooted directory containing this game's own
    /// subfolder (<c>left4dead2</c>, <c>tf</c>, <c>hl2</c>, ...).
    /// </summary>
    public static bool CheckValidity(SourceGame game, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gamePath);

        if (!FileSystemUtils.IsValidPath(gamePath) || !Path.IsPathRooted(gamePath))
        {
            return false;
        }

        try
        {
            return Directory.Exists(Path.Join(gamePath, game.GameDirectoryName));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during GamePathUtils.CheckValidity.");
        }

        return false;
    }

    /// <summary>
    /// Returns the game whose managed directory (<c>&lt;game&gt;/addons</c> or
    /// <c>&lt;game&gt;/custom</c>) contains <paramref name="path"/>, or null.
    /// Opening one of those as a library would make the tool manage its own output.
    /// </summary>
    public static SourceGame? TryGetManagedGame(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        foreach (var game in SourceGame.All)
        {
            try
            {
                if (IsManagedPath(game, path))
                {
                    return game;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during checking whether the path is managed by {Game}: {Path}", game.Id, path);
            }
        }
        return null;
    }

    public static string? TryFind(SourceGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        foreach (var libraryDirectory in EnumerateSteamLibraryDirectories())
        {
            string gamePath = Path.Join(libraryDirectory, "steamapps", "common", game.SteamFolderName);
            if (CheckValidity(game, gamePath))
            {
                return gamePath;
            }
        }

        return null;
    }

    /// <summary>
    /// Steam may install games outside its own directory. The library list in
    /// <c>steamapps/libraryfolders.vdf</c> is the authoritative record of where to look.
    /// </summary>
    public static IEnumerable<string> EnumerateSteamLibraryDirectories()
    {
        var steamDirectory = SteamUtils.TryGetSteamDirectory();
        if (steamDirectory is null)
        {
            yield break;
        }
        yield return steamDirectory;

        string libraryFoldersPath = Path.Join(steamDirectory, "steamapps", LibraryFoldersFileName);
        if (!File.Exists(libraryFoldersPath))
        {
            yield break;
        }

        KVObject? root = null;
        try
        {
            using var stream = File.OpenRead(libraryFoldersPath);
            var serializer = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
            root = serializer.Deserialize(stream);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during deserializing the Steam library folders file: {FilePath}", libraryFoldersPath);
        }
        if (root is null)
        {
            yield break;
        }

        // Format: libraryfolders { "0" { "path" "/path/to/library" ... } ... }
        foreach (var child in root.Children)
        {
            string? path = null;
            foreach (var property in child.Children)
            {
                if (string.Equals(property.Name, "path", StringComparison.OrdinalIgnoreCase))
                {
                    path = property.Value.ToString();
                    break;
                }
            }
            if (path is null || !FileSystemUtils.IsValidPath(path) || !Directory.Exists(path))
            {
                continue;
            }
            path = FileSystemUtils.NormalizePath(path);
            if (string.Equals(path, steamDirectory, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            yield return path;
        }
    }

    /// <summary>
    /// Where Steam downloads the subscribed workshop items of a game:
    /// <c>&lt;library&gt;/steamapps/workshop/content/&lt;appId&gt;</c>. The game path is
    /// <c>&lt;library&gt;/steamapps/common/&lt;folder&gt;</c>, so the library root is three levels up.
    /// </summary>
    public static string? GetWorkshopContentPath(SourceGame game, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gamePath);

        var commonDirectory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(gamePath));
        var steamAppsDirectory = commonDirectory is null ? null : Path.GetDirectoryName(commonDirectory);
        var libraryDirectory = steamAppsDirectory is null ? null : Path.GetDirectoryName(steamAppsDirectory);
        if (libraryDirectory is null)
        {
            return null;
        }
        return Path.Join(libraryDirectory, "steamapps", "workshop", "content", game.AppId.ToString());
    }

    public static string GetAddonsPath(SourceGame game, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gamePath);

        return Path.Join(gamePath, game.GameDirectoryName, "addons");
    }

    public static string GetAddonListPath(SourceGame game, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gamePath);

        return Path.Join(gamePath, game.GameDirectoryName, "addonlist.txt");
    }

    /// <summary>
    /// The folder the engine scans on startup. Every supported Source game has one; each
    /// subfolder or VPK directly inside it becomes a search path.
    /// </summary>
    public static string GetCustomPath(SourceGame game, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gamePath);

        return Path.Join(gamePath, game.GameDirectoryName, "custom");
    }

    /// <summary>
    /// True when <paramref name="directoryPath"/> is this game's own directory and its parent is
    /// a valid install root.
    /// </summary>
    private static bool IsGameDirectory(SourceGame game, string directoryPath)
    {
        if (!string.Equals(Path.GetFileName(directoryPath), game.GameDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return CheckValidity(game, Path.GetDirectoryName(directoryPath) ?? "");
    }

    /// <summary>
    /// True when <paramref name="path"/> is inside <c>&lt;gamePath&gt;/&lt;game&gt;/addons</c> or
    /// <c>&lt;gamePath&gt;/&lt;game&gt;/custom</c>.
    /// </summary>
    private static bool IsManagedPath(SourceGame game, string path)
    {
        var current = Path.TrimEndingDirectorySeparator(path);
        for (int depth = 0; depth < 8; depth++)
        {
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                return false;
            }

            var name = Path.GetFileName(current);
            if ((string.Equals(name, "addons", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "custom", StringComparison.OrdinalIgnoreCase))
                && IsGameDirectory(game, parent))
            {
                return true;
            }

            current = parent;
        }
        return false;
    }
}
