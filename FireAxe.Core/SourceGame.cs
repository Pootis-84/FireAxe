using Serilog;
using SteamDatabase.ValvePak;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace FireAxe;

public enum AddonPublishMode
{
    /// <summary>
    /// Writes symbolic links into <c>&lt;game&gt;/addons</c> and rewrites <c>addonlist.txt</c>.
    /// Only Left 4 Dead 2 does this.
    /// </summary>
    AddonList,

    /// <summary>
    /// Links the enabled addons into <c>&lt;game&gt;/custom</c>. The engine scans that folder on
    /// startup, sorts every subfolder and VPK directly inside it alphabetically, and appends them
    /// as search paths; a file is taken from the first matching search path, so the entry that
    /// sorts first wins and the link name carries an inverted priority.
    /// </summary>
    CustomFolder,

    /// <summary>
    /// Garry's Mod: links the enabled addons into <c>&lt;game&gt;/addons</c>. The engine mounts
    /// every subfolder of that directory as a search path in alphabetical order, and a <c>.gma</c>
    /// file inside a subfolder is mounted with it; a file is taken from the first matching search
    /// path, so the entry that sorts first wins and the link name carries an inverted priority.
    /// VPKs are not read by the Garry's Mod engine, so only folder addons are mountable.
    /// </summary>
    GmodAddons,
}

/// <summary>
/// Reads the descriptive metadata an addon carries. Left 4 Dead 2 uses <c>addoninfo.txt</c>;
/// the other Source games have no such convention, so they expose no provider.
/// </summary>
public interface IVpkMetadataProvider
{
    VpkAddonInfo? GetAddonInfo(Package pak);

    byte[]? GetAddonImage(Package pak);
}

internal sealed class AddonInfoVpkMetadataProvider : IVpkMetadataProvider
{
    public static AddonInfoVpkMetadataProvider Instance { get; } = new();

    public VpkAddonInfo? GetAddonInfo(Package pak) => VpkUtils.GetAddonInfo(pak);

    public byte[]? GetAddonImage(Package pak) => VpkUtils.GetAddonImage(pak);
}

/// <summary>
/// Describes one supported Source game: where its files live, how addons are mounted, and
/// which addon conventions it follows. A <see cref="AddonRoot"/> is bound to exactly one of
/// these, which is what makes the same library format work across games.
/// </summary>
public sealed class SourceGame
{
    public const string Left4Dead2Id = "l4d2";

    private static readonly FrozenSet<string> s_l4d2IgnoredVpkFiles = FrozenSet.ToFrozenSet([
        "addoninfo.txt", "addoninfo.jpg", "addonimage.jpg", "addonimage.vtf",
        "sound/sound.cache",
        "scripts/vscripts/mapspawn_addon.nut", "scripts/vscripts/response_testbed_addon.nut",
        "scripts/vscripts/scriptedmode_addon.nut", "scripts/vscripts/director_base_addon.nut"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly SourceGame s_left4Dead2 = new(
        id: Left4Dead2Id,
        displayName: "Left 4 Dead 2",
        appId: 550,
        gameDirectoryName: "left4dead2",
        steamFolderName: "Left 4 Dead 2",
        executableName: "left4dead2.exe",
        publishMode: AddonPublishMode.AddonList,
        metadataProvider: AddonInfoVpkMetadataProvider.Instance,
        ignoredVpkFiles: s_l4d2IgnoredVpkFiles,
        hasReplacementSlots: true);

    private static readonly List<SourceGame> s_all = [
        s_left4Dead2,
        new("hl2", "Half-Life 2", 220, "hl2", "Half-Life 2", "hl2.exe"),
        new("hl2dm", "Half-Life 2: Deathmatch", 320, "hl2mp", "Half-Life 2 Deathmatch", "hl2.exe"),
        new("tf2", "Team Fortress 2", 440, "tf", "Team Fortress 2", "hl2.exe"),
        new("portal", "Portal", 400, "portal", "Portal", "hl2.exe"),
        new("portal2", "Portal 2", 620, "portal2", "Portal 2", "portal2.exe"),
        new("css", "Counter-Strike: Source", 240, "cstrike", "Counter-Strike Source", "hl2.exe"),
        new("dods", "Day of Defeat: Source", 30, "dod", "Day of Defeat Source", "hl2.exe"),
        new("gmod", "Garry's Mod", 4000, "garrysmod", "GarrysMod", "gmod.exe",
            publishMode: AddonPublishMode.GmodAddons),
    ];

    private static readonly Dictionary<string, SourceGame> s_idToGame =
        new(s_all.ToDictionary(game => game.Id, StringComparer.OrdinalIgnoreCase));

    private SourceGame(
        string id,
        string displayName,
        uint appId,
        string gameDirectoryName,
        string steamFolderName,
        string executableName,
        AddonPublishMode publishMode = AddonPublishMode.CustomFolder,
        IVpkMetadataProvider? metadataProvider = null,
        IReadOnlySet<string>? ignoredVpkFiles = null,
        bool hasReplacementSlots = false,
        bool isCustom = false)
    {
        Id = id;
        DisplayName = displayName;
        AppId = appId;
        GameDirectoryName = gameDirectoryName;
        SteamFolderName = steamFolderName;
        ExecutableName = executableName;
        PublishMode = publishMode;
        MetadataProvider = metadataProvider;
        IgnoredVpkFiles = ignoredVpkFiles ?? FrozenSet<string>.Empty;
        HasReplacementSlots = hasReplacementSlots;
        IsCustom = isCustom;
    }

    /// <summary>Stable identifier written into the library save file.</summary>
    public string Id { get; }

    public string DisplayName { get; private set; }

    public uint AppId { get; private set; }

    /// <summary>Folder inside the game directory, e.g. <c>left4dead2</c> or <c>tf</c>.</summary>
    public string GameDirectoryName { get; private set; }

    /// <summary>Folder inside <c>steamapps/common</c>.</summary>
    public string SteamFolderName { get; private set; }

    public string ExecutableName { get; private set; }

    /// <summary>
    /// True when the executable is shared by several games and needs <c>-game &lt;directory&gt;</c>
    /// to know which one to run; hl2.exe is the shared launcher of the Source 2006/2013 titles.
    /// </summary>
    public bool RequiresGameArgument => ExecutableName.Equals("hl2.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Applies the descriptive fields the user edited. The id is not among them: it identifies
    /// the game in library files.
    /// </summary>
    public void Update(string displayName, uint appId, string gameDirectoryName, string executableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectoryName);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);

        DisplayName = displayName;
        AppId = appId;
        GameDirectoryName = gameDirectoryName;
        ExecutableName = executableName;
        // A custom game is installed in a folder named after it, so the name finds its install.
        if (IsCustom)
        {
            SteamFolderName = displayName;
        }
    }

    public AddonPublishMode PublishMode { get; }

    public IVpkMetadataProvider? MetadataProvider { get; }

    /// <summary>Files that every addon of this game ships, so they never count as a conflict.</summary>
    public IReadOnlySet<string> IgnoredVpkFiles { get; }

    /// <summary>Whether the replacement overview catalog is meaningful for this game.</summary>
    public bool HasReplacementSlots { get; }

    /// <summary>True for a game the user described himself; built-in games can't be removed.</summary>
    public bool IsCustom { get; }

    /// <summary>
    /// Half-Life 2 and Deathmatch share the base game's assets, so the exported Half-Life 2 file
    /// list is a valid vanilla-file list for both.
    /// </summary>
    public bool IsHalfLife2Family => Id is "hl2" or "hl2dm";

    public static SourceGame Left4Dead2 => s_left4Dead2;

    public static IReadOnlyList<SourceGame> All => s_all;

    /// <summary>
    /// Registers a game the user described. The id must not collide with a built-in game; the
    /// caller persists it and calls this again on the next start.
    /// </summary>
    public static SourceGame RegisterCustom(
        string id,
        string displayName,
        uint appId,
        string gameDirectoryName,
        string executableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectoryName);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);

        if (s_idToGame.ContainsKey(id))
        {
            throw new ArgumentException($"A game with the id \"{id}\" already exists.", nameof(id));
        }

        // A custom game is a plain Source game: its addons are mounted through custom/ and it has
        // no game-specific addon conventions, so no metadata provider and no ignore list.
        var game = new SourceGame(
            id: id,
            displayName: displayName,
            appId: appId,
            gameDirectoryName: gameDirectoryName,
            steamFolderName: displayName,
            executableName: executableName,
            publishMode: AddonPublishMode.CustomFolder,
            isCustom: true);
        s_all.Add(game);
        s_idToGame[game.Id] = game;
        return game;
    }

    public static void UnregisterCustom(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        if (!s_idToGame.TryGetValue(id, out var game) || !game.IsCustom)
        {
            return;
        }
        s_idToGame.Remove(id);
        s_all.Remove(game);
    }

    public static SourceGame? TryGet(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        return s_idToGame.TryGetValue(id, out var game) ? game : null;
    }

    public static SourceGame Get(string id)
    {
        ArgumentNullException.ThrowIfNull(id);

        if (!s_idToGame.TryGetValue(id, out var game))
        {
            throw new ArgumentException($"Unknown Source game id \"{id}\".", nameof(id));
        }
        return game;
    }

    /// <summary>
    /// Resolves a game id read from a library file. Unknown ids fall back to Left 4 Dead 2 so a
    /// library created by a newer build stays usable instead of failing to open.
    /// </summary>
    public static SourceGame GetOrFallback(string? id)
    {
        var game = TryGet(id);
        if (game is null)
        {
            if (!string.IsNullOrEmpty(id))
            {
                Log.Warning("Unknown Source game id \"{GameId}\" in the library file; falling back to {Fallback}.", id, Left4Dead2Id);
            }
            return Left4Dead2;
        }
        return game;
    }

    public override string ToString() => DisplayName;
}
