using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using ValveKeyValue;

namespace FireAxe;

/// <summary>
/// Mounts the enabled addons of a library into a game installation. Each <see cref="SourceGame"/>
/// uses exactly one implementation, so the library itself stays game independent.
/// </summary>
public interface IAddonPublisher
{
    /// <summary>Whether this publisher can mount the given addon at all.</summary>
    bool SupportsAddon(AddonNode addon);

    /// <summary>Mounts every enabled addon into the game at <paramref name="gamePath"/>.</summary>
    void Publish(AddonRoot root, SourceGame game, string gamePath);
}

/// <summary>
/// Left 4 Dead 2: creates <c>fireaxe_link_*.vpk</c> symbolic links inside
/// <c>left4dead2/addons</c> and rewrites <c>addonlist.txt</c> with the enable state and priority.
/// </summary>
public sealed class AddonListPublisher : IAddonPublisher
{
    public static AddonListPublisher Instance { get; } = new();

    // A plain VPK link, or the directory file and data chunks of a multi-part VPK.
    private static readonly Regex s_pushedLinkVpkFileNameNoExtRegex = new(@"^fireaxe_link_[0-9A-Fa-f]+(_dir|_\d{3})?$");

    public bool SupportsAddon(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        // addonlist.txt only accepts VPK files; a loose-file folder can't be mounted.
        return addon is VpkAddon;
    }

    public void Publish(AddonRoot root, SourceGame game, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gamePath);

        string addonsPath = GamePathUtils.GetAddonsPath(game, gamePath);
        Directory.CreateDirectory(addonsPath);

        // Delete old link files.
        var remainingFilePaths = new List<string>();
        {
            var filePathsToDelete = new List<string>();
            foreach (string filePath in Directory.EnumerateFiles(addonsPath))
            {
                if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) == 0)
                {
                    continue;
                }

                if (filePath.EndsWith(".vpk"))
                {
                    string fileNameNoExt = Path.GetFileNameWithoutExtension(filePath);

                    if (TryParseLinkVpkFileNameNoExt(fileNameNoExt))
                    {
                        filePathsToDelete.Add(filePath);
                    }
                    else if (TryParseLegacyLocalVpkFileNameNoExt(fileNameNoExt, out _))
                    {
                        filePathsToDelete.Add(filePath);
                    }
                    else if (TryParseLegacyWorkshopVpkFileNameNoExt(fileNameNoExt, out _))
                    {
                        filePathsToDelete.Add(filePath);
                    }
                }
            }
            foreach (string filePath in filePathsToDelete)
            {
                try
                {
                    File.Delete(filePath);
                }
                catch (Exception ex)
                {
                    Log.Information(ex, "Exception occurred during deleting file {FilePath}.", filePath);
                }
                if (File.Exists(filePath))
                {
                    remainingFilePaths.Add(filePath);
                }
            }
        }

        // Read addonlist.txt.
        string addonListPath = GamePathUtils.GetAddonListPath(game, gamePath);
        KVObject? addonList = null;
        var kv = KVSerializer.Create(KVSerializationFormat.KeyValues1Text);
        if (File.Exists(addonListPath))
        {
            try
            {
                using (var stream = File.OpenRead(addonListPath))
                {
                    addonList = kv.Deserialize(stream);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Exception occurred during deserializing addonlist.txt.");
            }
        }

        var addonEntries = new Dictionary<string, (string IsEnabled, int Priority)>();
        // Load the content of the addonlist and ignore old entries in addonlist.
        if (addonList != null)
        {
            foreach (var obj in addonList)
            {
                string name = obj.Name;
                if (name.EndsWith(".vpk"))
                {
                    string nameNoExt = name.Substring(0, name.Length - ".vpk".Length);

                    if (TryParseLinkVpkFileNameNoExt(nameNoExt))
                    {
                        continue;
                    }
                    if (TryParseLegacyLocalVpkFileNameNoExt(nameNoExt, out _))
                    {
                        continue;
                    }
                    if (TryParseLegacyWorkshopVpkFileNameNoExt(nameNoExt, out _))
                    {
                        continue;
                    }
                }
                addonEntries[name] = ((string)obj.Value, 0);
            }
        }

        // Add remaining files to entries.
        foreach (string filePath in remainingFilePaths)
        {
            string fileName = Path.GetFileName(filePath);
            addonEntries[fileName] = ("0", 0);
        }

        // Add enabled addons to entries.
        int nextLinkVpkFileId = 1;
        foreach (var addon in root.Nodes.SelectMany(addon => addon.GetAllNodesEnabledInHierarchy()))
        {
            var actualAddon = addon;

            if (addon is RefAddonNode refAddon)
            {
                var sourceAddon = refAddon.ActualSourceAddon;
                if (sourceAddon is null)
                {
                    continue;
                }
                actualAddon = sourceAddon;
            }

            if (actualAddon is VpkAddon vpkAddon)
            {
                string? vpkPath = vpkAddon.VpkFilePath;

                if (vpkPath == null || !File.Exists(vpkPath))
                {
                    continue;
                }

                // A multi-part VPK is mounted through its _dir file and its data chunks, which the
                // engine resolves by the directory file's stem. Only the directory file is listed:
                // a chunk listed as an addon would be read as a broken VPK of its own.
                bool isDirectoryVpk = VpkUtils.TryGetDirectoryVpkStem(vpkPath, out _);
                var linkFilePath = BuildLinkVpkFilePath(addonsPath, ref nextLinkVpkFileId, isDirectoryVpk);
                File.CreateSymbolicLink(linkFilePath, vpkPath);
                var linkFileName = Path.GetFileName(linkFilePath);
                addonEntries[linkFileName] = ("1", addon.PriorityInHierarchy);

                if (isDirectoryVpk)
                {
                    string linkNameNoExt = Path.GetFileNameWithoutExtension(linkFilePath);
                    string stem = linkNameNoExt[..^"_dir".Length];
                    foreach (var (chunkPath, index) in VpkUtils.EnumerateVpkDataChunks(vpkPath))
                    {
                        File.CreateSymbolicLink(Path.Join(addonsPath, $"{stem}_{index}.vpk"), chunkPath);
                    }
                }
            }
        }

        // Finally update addonlist.txt.
        addonList = new KVObject("AddonList",
            addonEntries.Select(pair => new
            {
                Key = pair.Key,
                IsEnabled = pair.Value.IsEnabled,
                Priority = pair.Value.Priority
            })
            .OrderByDescending(obj => obj.Priority)
            .Select(obj => new KVObject(obj.Key, obj.IsEnabled)));
        using (var stream = File.Create(addonListPath))
        {
            kv.Serialize(stream, addonList);
        }

        // File name format-related functions
        string BuildLinkVpkFilePath(string addonsPath, ref int nextId, bool isDirectoryVpk)
        {
            while (true)
            {
                var path = Path.Join(addonsPath, isDirectoryVpk
                    ? $"fireaxe_link_{nextId:x}_dir.vpk"
                    : $"fireaxe_link_{nextId:x}.vpk");
                checked { nextId++; }
                if (!FileSystemUtils.Exists(path))
                {
                    return path;
                }
            }
        }

        bool TryParseLinkVpkFileNameNoExt(string nameNoExt)
        {
            return s_pushedLinkVpkFileNameNoExtRegex.IsMatch(nameNoExt);
        }

        // Legacy Formats
        bool TryParseLegacyLocalVpkFileNameNoExt(string nameNoExt, out Guid guid)
        {
            const int GuidLength = 32;
            const string Prefix = "local_";

            guid = default;
            if (nameNoExt.Length == (Prefix.Length + GuidLength) && nameNoExt.StartsWith(Prefix))
            {
                var guidStr = nameNoExt.AsSpan().Slice(Prefix.Length);
                if (Guid.TryParse(guidStr, out guid))
                {
                    return true;
                }
            }
            return false;
        }

        bool TryParseLegacyWorkshopVpkFileNameNoExt(string nameNoExt, out ulong publishedFileId)
        {
            const string Prefix = "workshop_";

            publishedFileId = 0;
            if (nameNoExt.Length > Prefix.Length && nameNoExt.StartsWith(Prefix))
            {
                var idStr = nameNoExt.AsSpan().Slice(Prefix.Length);
                if (ulong.TryParse(idStr, out publishedFileId))
                {
                    return true;
                }
            }
            return false;
        }
    }
}

/// <summary>
/// Mounts the enabled addons of a library as links into a folder the engine scans on startup and
/// sorts alphabetically: every entry becomes a search path and a file is resolved by walking the
/// search paths in order and taking the first hit, so the entry that sorts first wins. The link
/// name therefore carries an inverted priority. The publishers differ only in the folder they
/// link into (<c>&lt;game&gt;/custom</c> for most games, <c>garrysmod/addons</c> for Garry's Mod)
/// and in the addon shapes their engine can mount.
/// </summary>
public abstract class SearchPathPublisher : IAddonPublisher
{
    protected const int MaxPriority = 9999;

    protected static readonly Regex s_pushedNameRegex = new(@"^\d{4}_");

    /// <summary>The mount name built from the addon's name. Derived classes may normalize it further.</summary>
    protected virtual string GetMountName(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        return FileSystemUtils.SanitizeFileName(addon.Name);
    }

    /// <summary>The directory inside the game installation that the links are created in.</summary>
    protected abstract string GetMountDirectory(SourceGame game, string gamePath);

    /// <summary>Mounts one addon as a link named <paramref name="name"/>; failures are collected.</summary>
    protected abstract void MountAddon(AddonNode actualAddon, string mountDirectory, string name, List<string> failures);

    public abstract bool SupportsAddon(AddonNode addon);

    public void Publish(AddonRoot root, SourceGame game, string gamePath)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(gamePath);

        string mountDirectory = GetMountDirectory(game, gamePath);
        Directory.CreateDirectory(mountDirectory);

        DeleteOldLinks(mountDirectory);

        var addons = root.Nodes.SelectMany(addon => addon.GetAllNodesEnabledInHierarchy()).ToArray();

        // Only the order of the priorities matters, not their values: a priority is the sum of a
        // node's and its ancestors' priorities, so it is unbounded and can be negative. Encoding it
        // directly would collapse distinct priorities onto one prefix, and clamping would tie every
        // out-of-range addon with the boundary value. A dense rank keeps the order exact and the
        // prefix four digits wide, which the old-link pattern above depends on.
        // Ascending, so the highest priority gets the largest rank and therefore the smallest
        // prefix: the inverted rank is what decides which addon the engine reads first.
        var ranks = addons
            .Select(addon => addon.PriorityInHierarchy)
            .Distinct()
            .OrderBy(priority => priority)
            .Select((priority, rank) => (priority, rank))
            .ToDictionary(item => item.priority, item => item.rank);

        // A link that can't be created leaves the addon unmounted, so the first failure is
        // reported instead of being logged and swallowed: a push that did nothing must not look
        // like a success.
        var failures = new List<string>();
        foreach (var addon in addons)
        {
            var actualAddon = addon is RefAddonNode refAddon ? refAddon.ActualSourceAddon : addon;

            // The engine takes the first hit while walking the alphabetically sorted search paths,
            // so the rank is inverted: the highest priority gets the smallest number. Digits sort
            // before letters, so managed addons also win over loose folders the user put there.
            int rank = Math.Min(ranks[addon.PriorityInHierarchy], MaxPriority);
            string prefix = $"{MaxPriority - rank:D4}_";
            string name = prefix + GetMountName(addon);

            // An invalid reference has no source addon; it was already flagged as a problem, so
            // like the other unsupported shapes it is simply not mounted.
            if (actualAddon is not null)
            {
                MountAddon(actualAddon, mountDirectory, name, failures);
            }
        }

        if (failures.Count > 0)
        {
            throw new AddonPublishException(failures);
        }
    }

    protected virtual void DeleteOldLinks(string mountDirectory)
    {
        foreach (var entry in new DirectoryInfo(mountDirectory).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                continue;
            }
            if (!s_pushedNameRegex.IsMatch(entry.Name))
            {
                continue;
            }
            try
            {
                FileSystemUtils.Delete(entry.FullName);
            }
            catch (Exception ex)
            {
                Log.Information(ex, "Exception occurred during deleting the pushed addon link {Path}.", entry.FullName);
            }
        }
    }

    /// <summary>
    /// Creates a symbolic link at <paramref name="linkPath"/> pointing at a file or directory.
    /// </summary>
    protected static void LinkFile(string sourcePath, string linkPath, List<string> failures)
    {
        try
        {
            if (FileSystemUtils.Exists(linkPath))
            {
                // Only a link of ours may be replaced: the mount directory is shared with the
                // user, and deleting a real file there would lose their data.
                if ((File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) == 0)
                {
                    Log.Warning("The addon path {LinkPath} already exists and is not a link; skipping it.", linkPath);
                    failures.Add($"{linkPath}: the path already exists and is not a link.");
                    return;
                }
                FileSystemUtils.Delete(linkPath);
            }
            if (Directory.Exists(sourcePath))
            {
                Directory.CreateSymbolicLink(linkPath, sourcePath);
            }
            else
            {
                File.CreateSymbolicLink(linkPath, sourcePath);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during linking the addon file {SourcePath} to {LinkPath}.", sourcePath, linkPath);
            failures.Add($"{linkPath}: {ex.Message}");
        }
    }
}

/// <summary>
/// Every Source game except Left 4 Dead 2 and Garry's Mod: the engine scans <c>&lt;game&gt;/custom</c>
/// on startup, expands every subfolder or VPK directly inside it, sorts the results alphabetically
/// and appends them as search paths. A file is resolved by walking the search paths in order and
/// taking the first hit, so the entry that sorts first wins. Mounting an addon therefore means
/// creating a link directly in that folder, named so that a higher priority sorts earlier.
/// </summary>
public sealed class CustomFolderPublisher : SearchPathPublisher
{
    public static CustomFolderPublisher Instance { get; } = new();

    public override bool SupportsAddon(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        // The engine mounts a subfolder of custom just like a VPK, so both shapes are pushable.
        // Left 4 Dead 2 has no custom folder; its publisher rejects folder addons.
        return addon is VpkAddon or FolderAddon;
    }

    protected override string GetMountDirectory(SourceGame game, string gamePath)
    {
        return GamePathUtils.GetCustomPath(game, gamePath);
    }

    protected override void MountAddon(AddonNode actualAddon, string mountDirectory, string name, List<string> failures)
    {
        ArgumentNullException.ThrowIfNull(actualAddon);

        if (actualAddon is VpkAddon vpkAddon)
        {
            if (vpkAddon.VpkFilePath is { } vpkPath && File.Exists(vpkPath))
            {
                LinkVpk(vpkPath, mountDirectory, name, failures);
            }
            else if (actualAddon is WorkshopVpkAddon { ContentDirectoryPath: { } contentPath } && Directory.Exists(contentPath))
            {
                LinkFile(contentPath, Path.Join(mountDirectory, name), failures);
            }
        }
        else if (actualAddon is FolderAddon folderAddon)
        {
            string folderPath = folderAddon.FullFilePath;
            if (Directory.Exists(folderPath))
            {
                LinkFile(folderPath, Path.Join(mountDirectory, name), failures);
            }
        }
    }

    /// <summary>
    /// Links a VPK, plus the data chunks of a multi-part VPK. The engine recognizes a directory
    /// VPK by its <c>_dir.vpk</c> suffix and resolves its chunks as <c>&lt;stem&gt;_NNN.vpk</c>, so
    /// the suffix and the stem have to be kept while the prefix is added.
    /// </summary>
    private static void LinkVpk(string vpkPath, string targetDirectory, string nameNoExt, List<string> failures)
    {
        if (!VpkUtils.TryGetDirectoryVpkStem(vpkPath, out _))
        {
            LinkFile(vpkPath, Path.Join(targetDirectory, nameNoExt + ".vpk"), failures);
            return;
        }

        LinkFile(vpkPath, Path.Join(targetDirectory, nameNoExt + "_dir.vpk"), failures);
        foreach (var (chunkPath, index) in VpkUtils.EnumerateVpkDataChunks(vpkPath))
        {
            LinkFile(chunkPath, Path.Join(targetDirectory, $"{nameNoExt}_{index}.vpk"), failures);
        }
    }
}

/// <summary>
/// Garry's Mod: the engine mounts every subfolder of <c>garrysmod/addons</c> as a search path in
/// alphabetical order, and a <c>.gma</c> file directly inside a subfolder is mounted with it. A
/// file is resolved by taking the first hit among the search paths, so the entry that sorts first
/// wins and the link name carries an inverted priority. The Garry's Mod engine reads no VPKs, so
/// a VPK addon cannot be mounted; a workshop item is mounted once its content is a folder.
/// </summary>
public sealed class GmodAddonsPublisher : SearchPathPublisher
{
    public static GmodAddonsPublisher Instance { get; } = new();

    public override bool SupportsAddon(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        // VPKs of any shape are unreadable by Garry's Mod; a workshop item mounts only when its
        // payload is the GMA archive such items download as.
        if (addon is WorkshopVpkAddon workshop)
        {
            return workshop.IsGmaPayload;
        }
        return addon is FolderAddon or GmaAddon;
    }

    protected override string GetMountDirectory(SourceGame game, string gamePath)
    {
        return GamePathUtils.GetAddonsPath(game, gamePath);
    }

    protected override string GetMountName(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        // Garry's Mod's filesystem can't open addon paths containing consecutive spaces: the
        // mount normalizes them and the open misses the real file. Collapse every run of spaces;
        // the name inside the library keeps its original form.
        string name = base.GetMountName(addon);
        var sb = new System.Text.StringBuilder(name.Length);
        bool lastSpace = false;
        foreach (char c in name)
        {
            if (c == ' ')
            {
                if (lastSpace)
                {
                    continue;
                }
                lastSpace = true;
            }
            else
            {
                lastSpace = false;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    protected override void MountAddon(AddonNode actualAddon, string mountDirectory, string name, List<string> failures)
    {
        ArgumentNullException.ThrowIfNull(actualAddon);

        if (actualAddon is WorkshopVpkAddon { IsGmaPayload: true } workshopGma)
        {
            if (workshopGma.VpkFilePath is { } gmaPath && File.Exists(gmaPath))
            {
                LinkGma(gmaPath, mountDirectory, name, failures);
            }
        }
        else if (actualAddon is GmaAddon gmaAddon)
        {
            string gmaPath = gmaAddon.FullFilePath;
            if (File.Exists(gmaPath))
            {
                LinkGma(gmaPath, mountDirectory, name, failures);
            }
        }
        else if (actualAddon is FolderAddon folderAddon)
        {
            string folderPath = folderAddon.FullFilePath;
            if (Directory.Exists(folderPath))
            {
                LinkFile(folderPath, Path.Join(mountDirectory, name), failures);
            }
        }
    }

    /// <summary>
    /// Links a GMA archive. The engine mounts a .gma only from inside a subfolder of addons,
    /// never from the folder root, so the archive gets a subdirectory of its own.
    /// </summary>
    private static void LinkGma(string gmaPath, string mountDirectory, string name, List<string> failures)
    {
        string subDirectoryPath = Path.Join(mountDirectory, name);
        try
        {
            Directory.CreateDirectory(subDirectoryPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during creating the addon subdirectory {Path}.", subDirectoryPath);
            failures.Add($"{subDirectoryPath}: {ex.Message}");
            return;
        }
        LinkFile(gmaPath, Path.Join(subDirectoryPath, name + ".gma"), failures);
    }

    protected override void DeleteOldLinks(string mountDirectory)
    {
        base.DeleteOldLinks(mountDirectory);

        // A .gma addon mounts as a real subdirectory holding the .gma link, which the
        // reparse-point filter above can't see. A stale one contains a link of ours; a directory
        // the user put there never does.
        foreach (var directory in new DirectoryInfo(mountDirectory).EnumerateDirectories())
        {
            if (!s_pushedNameRegex.IsMatch(directory.Name))
            {
                continue;
            }
            bool containsOwnLink = false;
            try
            {
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        containsOwnLink = true;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Information(ex, "Exception occurred during checking the pushed addon subdirectory {Path}.", directory.FullName);
                continue;
            }
            if (!containsOwnLink)
            {
                continue;
            }
            try
            {
                // The tree can't be deleted recursively: .NET refuses to descend into the .gma
                // reparse point inside. Remove the children first, then the empty directory.
                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    FileSystemUtils.Delete(entry.FullName);
                }
                Directory.Delete(directory.FullName);
            }
            catch (Exception ex)
            {
                Log.Information(ex, "Exception occurred during deleting the pushed addon subdirectory {Path}.", directory.FullName);
            }
        }
    }
}
