using Serilog;
using SteamDatabase.ValvePak;
using System;
using System.Collections.Immutable;

namespace FireAxe;

public interface IAddonConflictIgnoringFileSet
{
    bool ShouldIgnore(string file);
}

public class AddonConflictIgnoringFileSet : IAddonConflictIgnoringFileSet
{
    private readonly IReadOnlySet<string>[] _sets;
    private readonly Func<IReadOnlySet<string>?>[] _setProviders;

    public AddonConflictIgnoringFileSet(IEnumerable<IReadOnlySet<string>> sets, IEnumerable<Func<IReadOnlySet<string>?>>? setProviders = null)
    {
        ArgumentNullException.ThrowIfNull(sets);
        setProviders ??= [];

        _sets = [.. sets];
        _setProviders = [.. setProviders];
    }

    public static AddonConflictIgnoringFileSet Empty { get; } = new([]);

    public bool ShouldIgnore(string file)
    {
        ArgumentNullException.ThrowIfNull(file);

        foreach (var set in _sets)
        {
            if (set.Contains(file))
            {
                return true;
            }
        }
        foreach (var setProvider in _setProviders)
        {
            if (setProvider()?.Contains(file) ?? false)
            {
                return true;
            }
        }
        return false;
    }
}

public class AddonConflictCheckSettings
{
    public IAddonConflictIgnoringFileSet IgnoringFileSet { get; init; } = AddonConflictIgnoringFileSet.Empty;

    /// <summary>
    /// The game the addons belong to. Its own always-identical files (for example Left 4 Dead 2's
    /// <c>addoninfo.txt</c>) are never reported as conflicts.
    /// </summary>
    public SourceGame? Game { get; init; } = null;

    public static AddonConflictCheckSettings Default { get; } = new();
}

/// <summary>
/// Finds the files two addons of the same priority both ship. The engine resolves a file from the
/// first search path that has it, and addons of equal priority have no order between them, so the
/// winner is undefined.
/// </summary>
public static class AddonConflictUtils
{
    public static Task<AddonConflictResult> CheckConflictsAsync(IEnumerable<AddonNode> addons, AddonConflictCheckSettings? settings = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addons);
        settings ??= AddonConflictCheckSettings.Default;

        var items = new List<ContentItem>();
        foreach (var addon in addons.SelectMany(addon => addon.GetAllNodesEnabledInHierarchy()))
        {
            AddonNode? actualAddon;
            if (addon is RefAddonNode refAddon)
            {
                actualAddon = refAddon.ActualSourceAddon;
            }
            else
            {
                actualAddon = addon;
            }
            // Groups, references without a source and placeholder nodes ship no files.
            if (actualAddon is not (VpkAddon or GmaAddon or FolderAddon))
            {
                continue;
            }
            // An addon the game can't mount never reaches the game's search paths, so it can't
            // shadow anything: Left 4 Dead 2's addonlist.txt, for instance, only takes VPKs.
            if (!actualAddon.Root.Publisher.SupportsAddon(actualAddon))
            {
                continue;
            }

            // The same addon can be enabled on its own and through several references at
            // different priorities. Its files are read once, and the highest priority decides the
            // group it is compared in, because that is the search path the engine reads first.
            bool itemPresent = false;
            foreach (var item in items)
            {
                if (item.Addon == actualAddon)
                {
                    itemPresent = true;
                    item.Priority = Math.Max(item.Priority, addon.PriorityInHierarchy);
                    break;
                }
            }

            if (!itemPresent)
            {
                items.Add(new ContentItem(addon, actualAddon));
            }
        }

        return Task.Run(
            () =>
            {
                var fileComparer = StringComparer.OrdinalIgnoreCase;
                var priorityGroups = new Dictionary<int, (Dictionary<string, HashSet<AddonNode>> FileToAddons, Dictionary<AddonNode, HashSet<string>> AddonToFiles)>();

                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var addon = item.Addon;
                    var priority = item.Priority;
                    if (!priorityGroups.TryGetValue(priority, out var priorityGroup))
                    {
                        priorityGroup = (new(fileComparer), new());
                        priorityGroups[priority] = priorityGroup;
                    }
                    var (fileToAddons, addonToFiles) = priorityGroup;

                    // Files are streamed, not collected first: a VPK can hold tens of thousands of
                    // entries and the list would be pure garbage.
                    void AddFile(string file)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if ((settings.Game?.IgnoredVpkFiles.Contains(file) ?? false) || item.IgnoredFiles.Contains(file) || settings.IgnoringFileSet.ShouldIgnore(file))
                        {
                            return;
                        }
                        if (!fileToAddons.TryGetValue(file, out var addons2))
                        {
                            addons2 = new();
                            fileToAddons[file] = addons2;
                        }
                        addons2.Add(addon);
                        if (addons2.Count > 1)
                        {
                            foreach (var addon2 in addons2)
                            {
                                if (!addonToFiles.TryGetValue(addon2, out var addonFiles))
                                {
                                    addonFiles = new();
                                    addonToFiles[addon2] = addonFiles;
                                }
                                addonFiles.Add(file);
                            }
                        }
                    }

                    if (addon is VpkAddon vpkAddon)
                    {
                        if (addon is WorkshopVpkAddon { IsGmaPayload: true } workshopGma)
                        {
                            // The item's payload is a GMA archive; the file list comes from the
                            // GMA file table, not from a VPK.
                            if (workshopGma.GmaFilePath is { } workshopGmaPath
                                && GmaUtils.TryReadFileTable(workshopGmaPath, out var workshopGmaInfo))
                            {
                                foreach (var entry in workshopGmaInfo.Entries)
                                {
                                    AddFile(entry.Path);
                                }
                            }
                            continue;
                        }
                        if (vpkAddon.VpkFilePath is not { } vpkPath || !File.Exists(vpkPath))
                        {
                            // A workshop item of another game is a folder of loose files inside
                            // the addon directory; it overlaps like a folder addon.
                            if (addon is WorkshopVpkAddon { ContentDirectoryPath: { } contentPath } && Directory.Exists(contentPath))
                            {
                                try
                                {
                                    foreach (var file in EnumerateFolderFiles(contentPath))
                                    {
                                        AddFile(file);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Log.Error(ex, "Exception occurred during enumerating the workshop addon content: {FolderPath}", contentPath);
                                }
                            }
                            continue;
                        }
                        // A workshop item of Garry's Mod is a GMA archive, which the VPK reader
                        // can't parse.
                        if (vpkPath.EndsWith(".gma", StringComparison.OrdinalIgnoreCase))
                        {
                            if (GmaUtils.TryReadFileTable(vpkPath, out var gmaFileInfo))
                            {
                                foreach (var entry in gmaFileInfo.Entries)
                                {
                                    AddFile(entry.Path);
                                }
                            }
                            continue;
                        }
                        using var pak = new Package();
                        try
                        {
                            pak.Read(vpkPath);
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Exception occurred during reading the VPK file: {VpkPath}", vpkPath);
                        }
                        if (pak.Entries is null)
                        {
                            continue;
                        }
                        foreach (var entries in pak.Entries.Values)
                        {
                            foreach (var entry in entries)
                            {
                                AddFile(entry.GetFullPath());
                            }
                        }
                    }
                    else if (addon is GmaAddon gmaAddon)
                    {
                        string gmaPath = gmaAddon.FullFilePath;
                        if (!File.Exists(gmaPath) || !GmaUtils.TryReadFileTable(gmaPath, out var fileInfo))
                        {
                            continue;
                        }
                        foreach (var entry in fileInfo.Entries)
                        {
                            AddFile(entry.Path);
                        }
                    }
                    else if (addon is FolderAddon folderAddon)
                    {
                        string folderPath = folderAddon.FullFilePath;
                        if (!Directory.Exists(folderPath))
                        {
                            continue;
                        }
                        try
                        {
                            foreach (var file in EnumerateFolderFiles(folderPath))
                            {
                                AddFile(file);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Exception occurred during enumerating the folder addon: {FolderPath}", folderPath);
                        }
                    }
                }

                var resultFileToAddons = new Dictionary<string, HashSet<AddonNode>>(fileComparer);
                var resultAddonToFiles = new Dictionary<AddonNode, HashSet<string>>();

                foreach (var (fileToAddons, addonToFiles) in priorityGroups.Values)
                {
                    foreach (var (file, addons2) in fileToAddons)
                    {
                        if (addons2.Count <= 1)
                        {
                            continue;
                        }
                        if (!resultFileToAddons.TryGetValue(file, out var resultAddons))
                        {
                            resultAddons = new();
                            resultFileToAddons[file] = resultAddons;
                        }
                        resultAddons.UnionWith(addons2);
                    }
                    foreach (var (addon, files) in addonToFiles)
                    {
                        if (!resultAddonToFiles.TryGetValue(addon, out var resultFiles))
                        {
                            resultFiles = new();
                            resultAddonToFiles[addon] = resultFiles;
                        }
                        resultFiles.UnionWith(files);
                    }
                }

                var priorities = items.ToDictionary(item => item.Addon, item => item.Priority);

                return new AddonConflictResult(
                    resultFileToAddons.Select(kvp => (kvp.Key, (IEnumerable<AddonNode>)kvp.Value.ToArray())).ToDictionary(fileComparer),
                    resultAddonToFiles.Select(kvp => (kvp.Key, (IEnumerable<string>)kvp.Value.ToArray())).ToDictionary(),
                    priorities
                );
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Files of a folder addon, relative to the folder and separated by '/' the way a VPK entry
    /// path is. The case is kept: the comparers above decide whether two paths are the same file.
    /// </summary>
    private static IEnumerable<string> EnumerateFolderFiles(string folderPath)
    {
        foreach (var filePath in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
        {
            yield return Path.GetRelativePath(folderPath, filePath).Replace('\\', '/');
        }
    }

    private class ContentItem
    {
        /// <summary>The addon whose files are compared, and which is reported as conflicting.</summary>
        public readonly AddonNode Addon;

        public int Priority;

        public readonly IReadOnlySet<string> IgnoredFiles;

        public ContentItem(AddonNode hierarchyNode, AddonNode addon)
        {
            Addon = addon;
            Priority = hierarchyNode.PriorityInHierarchy;
            IgnoredFiles = addon.ConflictIgnoringFiles.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }
}

public class AddonConflictResult
{
    private readonly IReadOnlyDictionary<string, IEnumerable<AddonNode>> _fileToAddons;
    private readonly IReadOnlyDictionary<AddonNode, IEnumerable<string>> _addonToFiles;
    private readonly IReadOnlyDictionary<AddonNode, int> _priorities;

    internal AddonConflictResult(
        IReadOnlyDictionary<string, IEnumerable<AddonNode>> fileToAddons,
        IReadOnlyDictionary<AddonNode, IEnumerable<string>> addonToFiles,
        IReadOnlyDictionary<AddonNode, int> priorities)
    {
        _fileToAddons = fileToAddons;
        _addonToFiles = addonToFiles;
        _priorities = priorities;
    }

    /// <summary>
    /// The priority an addon was compared at. An addon mounted through a reference is compared at
    /// the reference's priority, not at its own place in the tree.
    /// </summary>
    public int GetPriority(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        return _priorities.TryGetValue(addon, out int priority) ? priority : addon.PriorityInHierarchy;
    }

    public bool HasConflict => _addonToFiles.Count > 0;

    public IEnumerable<AddonNode> ConflictingAddons => _addonToFiles.Keys;

    public IEnumerable<string> ConflictingFiles => _fileToAddons.Keys;

    public IEnumerable<AddonNode> GetConflictingAddons(string file)
    {
        ArgumentNullException.ThrowIfNull(file);

        if (_fileToAddons.TryGetValue(file, out var addons))
        {
            return addons;
        }

        return [];
    }

    public IEnumerable<string> GetConflictingFiles(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        if (_addonToFiles.TryGetValue(addon, out var files))
        {
            return files;
        }

        return [];
    }

    public IEnumerable<AddonNode> GetConflictingAddons(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        IEnumerable<AddonNode> GetRaw()
        {
            if (_addonToFiles.TryGetValue(addon, out var files))
            {
                foreach (var file in files)
                {
                    if (_fileToAddons.TryGetValue(file, out var addons))
                    {
                        foreach (var addon2 in addons)
                        {
                            if (addon2 != addon && GetPriority(addon2) == GetPriority(addon))
                            {
                                yield return addon2;
                            }
                        }
                    }
                }
            }
        }

        return GetRaw().Distinct();
    }

    public IEnumerable<string> GetConflictingFiles(AddonNode addon1, AddonNode addon2)
    {
        ArgumentNullException.ThrowIfNull(addon1);
        ArgumentNullException.ThrowIfNull(addon2);

        if (GetPriority(addon1) != GetPriority(addon2))
        {
            return [];
        }

        return GetConflictingFiles(addon1).Intersect(GetConflictingFiles(addon2));
    }

    public IEnumerable<AddonNode> GetConflictingAddons(AddonNode addon, string file)
    {
        ArgumentNullException.ThrowIfNull(addon);
        ArgumentNullException.ThrowIfNull(file);

        var priority = GetPriority(addon);
        return GetConflictingAddons(file).Where(addon0 => addon0 != addon && GetPriority(addon0) == priority);
    }

    public IEnumerable<(AddonNode Addon, IEnumerable<string> Files)> GetConflictingAddonsWithFiles(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        return GetConflictingAddons(addon).Select(addon0 => (addon0, (IEnumerable<string>)(GetConflictingFiles(addon0, addon).ToArray())));
    }

    public IEnumerable<(string File, IEnumerable<AddonNode> Addons)> GetConflictingFilesWithAddons(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);

        return GetConflictingFiles(addon).Select(file => (file, (IEnumerable<AddonNode>)(GetConflictingAddons(addon, file).ToArray())));
    }
}
