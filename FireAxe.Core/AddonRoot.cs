using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Serilog;
using System;
using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace FireAxe;

public sealed class AddonRoot : ObservableObject, IAsyncDisposable, IAddonNodeContainer, IAddonNodeContainerInternal, ISaveable, IValidity
{
    public const string SaveFileName = ".addonroot";
    public const string VersionFileName = ".addonrootversion";
    public const string AddonRootDirectoryName = ".addonrootdir";
    public const string CacheDirectoryName = "caches";
    public const string BackupDirectoryName = "backups";

    private static readonly JsonSerializerSettings s_jsonSettings = new()
    {
        Formatting = Formatting.Indented,
        TypeNameHandling = TypeNameHandling.Auto,
        Converters =
        {
            new StringEnumConverter()
        }
    };

    private static readonly Regex s_backupFileNameRegex = new(@"^backup_(\d+)-(\d+)-(\d+)_(\d+)-(\d+)\.addonroot$");

    private bool _disposed = false;

    private DirectoryInfo? _directory = null;

    private string _gamePath = "";

    private readonly ObservableCollection<string> _customTags = new();
    private readonly ReadOnlyObservableCollection<string> _customTagsReadOnly;
    private readonly HashSet<string> _customTagSet = new();

    private readonly Dictionary<Guid, AddonNode> _idToNode = new();

    private int _problemCount = 0;

    private Task? _checkTask = null; 
    private CancellationTokenSource? _checkConflictsCts = null;
    private Task<AddonConflictResult>? _checkConflictsTask = null;

    private TaskScheduler? _taskScheduler = null;

    private IDownloadService? _downloadService = null;

    private HttpClient? _httpClient = null;

    private readonly AddonNodeContainerService _containerService;

    private int _blockAutoCheck = 0;
    
    public AddonRoot()
    {
        _containerService = new(this);
        _customTagsReadOnly = new(_customTags);

        ((INotifyCollectionChanged)Nodes).CollectionChanged += OnCollectionChanged;
        ((INotifyCollectionChanged)_customTags).CollectionChanged += OnCustomTagsCollectionChanged;
    }

    public event Action<IDownloadItem>? NewDownloadItem = null;

    public bool IsValid => !_disposed;

    public TaskScheduler TaskScheduler
    {
        get
        {
            return _taskScheduler ?? throw new InvalidOperationException($"{nameof(TaskScheduler)} is not set.");
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            this.ThrowIfInvalid();
            if (_taskScheduler is not null)
            {
                throw new InvalidOperationException($"{nameof(TaskScheduler)} is already set.");
            }

            _taskScheduler = value;
        }
    }

    public IDownloadService DownloadService
    {
        get
        {
            return _downloadService ?? throw new InvalidOperationException($"{nameof(DownloadService)} is not set.");
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            this.ThrowIfInvalid();

            _downloadService = value;
        }
    }

    public HttpClient HttpClient
    {
        get
        {
            return _httpClient ?? throw new InvalidOperationException($"{nameof(HttpClient)} is not set.");
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            this.ThrowIfInvalid();

            _httpClient = value;
        }
    }

    public bool RequestSave { get; set; } = true;

    public ReadOnlyObservableCollection<AddonNode> Nodes => _containerService.Nodes;

    public int ProblemCount
    {
        get => _problemCount;
        internal set => NotifyAndSetIfChanged(ref _problemCount, value);
    }

    public Task? CheckTask
    {
        get => _checkTask;
        private set => NotifyAndSetIfChanged(ref _checkTask, value);
    }

    public Task<AddonConflictResult>? CheckAddonConflictsTask
    {
        get => _checkConflictsTask;
        private set => NotifyAndSetIfChanged(ref _checkConflictsTask, value);
    }

    public string DirectoryPath
    {
        get => _directory?.FullName ?? throw new InvalidOperationException($"{nameof(DirectoryPath)} is not set.");
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            this.ThrowIfInvalid();
            if (_directory is not null)
            {
                throw new InvalidOperationException($"{nameof(DirectoryPath)} is already set.");
            }

            _directory = new(value);
            _directory.Create();
            RequestSave = true;

            Directory.CreateDirectory(CacheDirectoryPath);
        }
    }

    public bool IsDirectoryPathSet => _directory is not null;

    string? IAddonNodeContainer.FileSystemPath => IsDirectoryPathSet ? DirectoryPath : null;

    public string CacheDirectoryPath => Path.Join(DirectoryPath, AddonRootDirectoryName, CacheDirectoryName);

    public string BackupDirectoryPath => Path.Join(DirectoryPath, AddonRootDirectoryName, BackupDirectoryName);

    public string GamePath
    {
        get => _gamePath;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            _gamePath = value;
        }
    }

    /// <summary>
    /// The game this library belongs to. It decides how addons are read (metadata provider),
    /// checked (ignored files, workshop app id) and published, so changing it resets everything
    /// derived from the old game. Defaults to Left 4 Dead 2, which is what a library without a
    /// recorded game is.
    /// </summary>
    public SourceGame Game
    {
        get => _game ?? SourceGame.Left4Dead2;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            this.ThrowIfInvalid();
            if (_game == value)
            {
                return;
            }
            _game = value;

            // A running conflict check uses the old game's ignore list and app id, and cached VPK
            // metadata came from the old game's provider, so both have to be dropped.
            CancelCheckConflicts();
            foreach (var node in this.GetDescendants())
            {
                if (node.IsValid)
                {
                    node.ClearCaches();
                }
            }

            RequestSave = true;
            NotifyChanged();
        }
    }

    public bool IsGameSet => _game is not null;

    private SourceGame? _game = null;

    public ReadOnlyObservableCollection<string> CustomTags => _customTagsReadOnly;

    public bool IsAutoCheckEnabled => _blockAutoCheck == 0;

    public IAddonRootParentSettings? ParentSettings { get; set; } = null;

    public bool IsAutoUpdateWorkshopItem => ParentSettings?.IsAutoUpdateWorkshopItem ?? false;

    public AddonConflictCheckSettings AddonConflictCheckSettings => ParentSettings?.AddonConflictCheckSettings ?? AddonConflictCheckSettings.Default;

    IAddonNodeContainer? IAddonNodeContainer.Parent => null;

    AddonRoot IAddonNodeContainer.Root => this;

    internal bool IsUnstable { get; set; } = false;

    public event Action<AddonNode>? DescendantNodeMoved = null;

    public event Action<AddonNode>? DescendantNodeCreated = null;

    public event Action<AddonNode>? DescendantNodeDestructionStarted = null;

    public event Action<AddonNode>? DescendantNodeDestroyed = null;

    public event Action<AddonNode>? NewNodeIdRegistered = null;

    public event Action<AddonProblem>? ProblemProduced = null;

    public event Action? Pushed = null;

    public bool TryGetNodeById(Guid id, [NotNullWhen(true)] out AddonNode? node)
    {
        this.ThrowIfInvalid();

        return _idToNode.TryGetValue(id, out node);
    }

    public bool ContainsNodeId(Guid id)
    {
        this.ThrowIfInvalid();

        return _idToNode.ContainsKey(id);
    }

    public AddonNode? TryGetNodeByName(string name)
    {
        this.ThrowIfInvalid();

        return _containerService.TryGetByName(name);
    }

    public AddonNode? TryGetNodeByPath(string path)
    {
        this.ThrowIfInvalid();

        return _containerService.TryGetByPath(path);
    }

    public string ConvertFilePathToNodePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        this.ThrowIfInvalid();

        path = Path.ChangeExtension(path, null);
        path = Path.GetRelativePath(DirectoryPath, path);
        path = FileSystemUtils.NormalizePath(path);
        return path;
    }

    public bool AddCustomTag(string? tag)
    {
        this.ThrowIfInvalid();

        if (string.IsNullOrEmpty(tag))
        {
            return false;
        }

        if (AddonTags.BuiltInTags.Contains(tag))
        {
            return false;
        }

        if (!_customTagSet.Add(tag))
        {
            return false;
        }
        _customTags.Add(tag);
        return true;
    }

    public bool RemoveCustomTag(string? tag)
    {
        this.ThrowIfInvalid();

        if (string.IsNullOrEmpty(tag))
        {
            return false;
        }

        bool result = _customTagSet.Remove(tag);
        if (result)
        {
            _customTags.Remove(tag);
        }
        return result;
    }

    public bool RemoveCustomTagCompletely(string tag)
    {
        ArgumentNullException.ThrowIfNull(tag);

        this.ThrowIfInvalid();

        if (RemoveCustomTag(tag))
        {
            foreach (var node in this.GetDescendants())
            {
                node.RemoveTag(tag);
            }
            return true;
        }
        else
        {
            return false;
        }
    }

    public void MoveCustomTag(int oldIndex, int newIndex)
    {
        this.ThrowIfInvalid();

        _customTags.Move(oldIndex, newIndex);
    }

    public void RefreshCustomTags()
    {
        this.ThrowIfInvalid();

        foreach (var node in this.GetDescendants())
        {
            foreach (var tag in node.Tags)
            {
                AddCustomTag(tag);
            }
        }
    }

    public void RenameCustomTag(string oldTag, string newTag)
    {
        ArgumentNullException.ThrowIfNull(oldTag);
        ArgumentNullException.ThrowIfNull(newTag);
        if (newTag.Length == 0)
        {
            throw new ArgumentException("empty tag string");
        }

        this.ThrowIfInvalid();

        if (oldTag == newTag)
        {
            return;
        }

        int idx = _customTags.Count;
        if (_customTagSet.Remove(oldTag))
        {
            idx = _customTags.IndexOf(oldTag);
            _customTags.RemoveAt(idx);
        }
        if (_customTagSet.Add(newTag))
        {
            _customTags.Insert(idx, newTag);
        }

        foreach (var node in this.GetDescendants())
        {
            node.RenameTag(oldTag, newTag);
        }
    }

    public string GetUniqueChildName(string name, bool ignoreFileSystem = false)
    {
        this.ThrowIfInvalid();

        return _containerService.GetUniqueChildName(name, ignoreFileSystem);
    }

    public void Check()
    {
        this.ThrowIfInvalid();

        var tasks = new List<Task>();

        this.CheckDescendants();
        CheckPublishSupport();
        foreach (var node in this.GetDescendants())
        {
            if (node.CheckTask is { } task)
            {
                tasks.Add(task);
            }
        }

        tasks.Add(CheckAddonConflictsAsync());

        var checkTask = Task.WhenAll(tasks);
        CheckTask = checkTask;
        checkTask.ContinueWith(_ =>
        {
            if (CheckTask == checkTask)
            {
                CheckTask = null;
            }

            if (checkTask.Exception is { } ex)
            {
                Log.Error(ex, "Exception occurred during checking the AddonRoot.");
            }
        }, TaskScheduler);
    }

    /// <summary>
    /// Flags every addon the current game's publisher can't mount, so the problem surfaces
    /// before the user pushes instead of silently dropping the addon.
    /// </summary>
    private void CheckPublishSupport()
    {
        var publisher = Publisher;
        var game = Game;
        foreach (var node in this.GetDescendants())
        {
            // Groups, references and placeholder nodes are not mounted on their own.
            if (node is AddonGroup or RefAddonNode || !node.RequireFile)
            {
                continue;
            }
            if (publisher.SupportsAddon(node))
            {
                node.InvalidateProblem<UnsupportedAddonProblem>();
            }
            else
            {
                node.SetProblem(new UnsupportedAddonProblem(node, game));
            }
        }
    }

    public Task<AddonConflictResult> CheckAddonConflictsAsync()
    {
        this.ThrowIfInvalid();

        if (CheckAddonConflictsTask is { } task)
        {
            return task;
        }

        _checkConflictsCts ??= new();
        var cancellationToken = _checkConflictsCts.Token;

        var conflictSettings = AddonConflictCheckSettings;
        if (conflictSettings.Game is null)
        {
            conflictSettings = new()
            {
                IgnoringFileSet = conflictSettings.IgnoringFileSet,
                Game = Game
            };
        }

        var rawTask = AddonConflictUtils.CheckConflictsAsync(Nodes, conflictSettings, cancellationToken);

        foreach (var addon in this.GetDescendants())
        {
            addon.InvalidateProblem<AddonConflictProblem>();
            addon._conflictingAddonIdsWithFiles.Clear();
            addon._conflictingFilesWithAddonIds.Clear();
        }

        var addonTaskCreator = this.GetValidTaskCreator();

        var checkTask = Task.Run(async () =>
        {
            var conflictResult = await rawTask.ConfigureAwait(false);
            await addonTaskCreator.StartNew(self =>
            {
                if (conflictResult.HasConflict)
                {
                    foreach (var conflictingAddon in conflictResult.ConflictingAddons)
                    {
                        conflictingAddon.SetProblem(new AddonConflictProblem(conflictingAddon));

                        conflictingAddon._conflictingFilesWithAddonIds.Clear();
                        foreach (var (file, addons) in conflictResult.GetConflictingFilesWithAddons(conflictingAddon))
                        {
                            conflictingAddon._conflictingFilesWithAddonIds.Add((file, addons.Select(addon => addon.Id).ToArray()));
                        }

                        conflictingAddon._conflictingAddonIdsWithFiles.Clear();
                        foreach (var (addon, files) in conflictResult.GetConflictingAddonsWithFiles(conflictingAddon))
                        {
                            conflictingAddon._conflictingAddonIdsWithFiles.Add((addon.Id, files));
                        }
                    }
                }
            }).ConfigureAwait(false);
            return conflictResult;
        }, cancellationToken);
        CheckAddonConflictsTask = checkTask;
        checkTask.ContinueWith(_ =>
        {
            if (CheckAddonConflictsTask == checkTask)
            {
                CheckAddonConflictsTask = null;
            }

            if (checkTask.Exception is { } ex)
            {
                Log.Error(ex, "Exception occurred during checking addon conflicts.");
            }
        }, TaskScheduler);
        return checkTask;
    }

    public void CancelCheckConflicts()
    {
        CheckAddonConflictsTask = null;
        if (_checkConflictsCts is not null)
        {
            _checkConflictsCts.Cancel();
            _checkConflictsCts.Dispose();
            _checkConflictsCts = null;
        }
    }

    private abstract class ImportItem
    {
        protected ImportItem(string filePath, AddonGroup? group)
        {
            FilePath = filePath;
            Group = group;
        }

        public string FilePath { get; }

        public AddonGroup? Group { get; }

        public abstract AddonNode Create(AddonRoot addonRoot, out string? newFilePath);
    }

    private abstract class ImportItem<T> : ImportItem where T : AddonNode
    {
        public ImportItem(string filePath, AddonGroup? group) : base(filePath, group)
        {

        }

        public sealed override AddonNode Create(AddonRoot addonRoot, out string? newFilePath)
        {
            newFilePath = null;

            var addon = AddonNode.Create<T>(addonRoot, Group);

            var name = Path.GetFileNameWithoutExtension(FilePath);
            name = addon.Parent.GetUniqueChildName(name, true);
            addon.Name = name;

            OnCreate(addon);

            var currentFilePath = addon.FullFilePath;
            if (!FileSystemUtils.IsSamePath(FilePath, currentFilePath))
            {
                FileSystemUtils.Move(FilePath, currentFilePath);
                newFilePath = currentFilePath;
            }

            return addon;
        }

        protected abstract void OnCreate(T addon);
    }

    private class LocalVpkImportItem : ImportItem<LocalVpkAddon>
    {
        public LocalVpkImportItem(string filePath, AddonGroup? group) : base(filePath, group)
        {

        }

        protected override void OnCreate(LocalVpkAddon addon)
        {
            
        }
    }

    private class WorkshopVpkImportItem : ImportItem<WorkshopVpkAddon>
    {
        public WorkshopVpkImportItem(string filePath, AddonGroup? group, ulong publishedFileId) : base(filePath, group)
        {
            PublishedFileId = publishedFileId;
        }

        public ulong PublishedFileId { get; }

        protected override void OnCreate(WorkshopVpkAddon addon)
        {
            addon.PublishedFileId = PublishedFileId;
        }
    }

    private class GmaImportItem : ImportItem<GmaAddon>
    {
        public GmaImportItem(string filePath, AddonGroup? group) : base(filePath, group)
        {

        }

        protected override void OnCreate(GmaAddon addon)
        {

        }
    }

    private class FolderAddonImportItem : ImportItem<FolderAddon>
    {
        public FolderAddonImportItem(string filePath, AddonGroup? group) : base(filePath, group)
        {

        }

        protected override void OnCreate(FolderAddon addon)
        {

        }
    }

    public abstract class ImportResultItem
    {
        internal ImportResultItem(AddonRoot addonRoot, string filePath, string? newFilePath)
        {
            var addonRootDirPath = addonRoot.DirectoryPath;
            RelativeFilePath = Path.GetRelativePath(addonRootDirPath, filePath);
            if (newFilePath is not null)
            {
                NewRelativeFilePath = Path.GetRelativePath(addonRootDirPath, newFilePath);
            }
        }

        public abstract bool Success { get; }

        public string RelativeFilePath { get; }

        public string? NewRelativeFilePath { get; } = null;

        public abstract AddonNode Addon { get; }

        public abstract Exception Exception { get; }
    }

    private class SuccessfulImportResultItem : ImportResultItem
    {
        internal SuccessfulImportResultItem(AddonRoot addonRoot, string filePath, string? newFilePath, AddonNode addon) : base(addonRoot, filePath, newFilePath)
        {
            Addon = addon;
        }

        public override bool Success => true;

        public override AddonNode Addon { get; }

        public override Exception Exception => throw new InvalidOperationException($"{nameof(Exception)} is not set.");
    }

    private class FailedImportResultItem : ImportResultItem
    {
        internal FailedImportResultItem(AddonRoot addonRoot, string filePath, string? newFilePath, Exception exception) : base(addonRoot, filePath, newFilePath)
        {
            Exception = exception;
        }

        public override bool Success => false;

        public override AddonNode Addon => throw new InvalidOperationException($"{nameof(Addon)} is not set.");

        public override Exception Exception { get; }
    }

    public class ImportResult
    {
        internal ImportResult(IReadOnlyList<ImportResultItem> items)
        {
            Items = items;
        }

        public IReadOnlyList<ImportResultItem> Items { get; }

        public bool HasFailure
        {
            get
            {
                foreach (var item in Items)
                {
                    if (!item.Success)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public int SuccessCount
        {
            get
            {
                int count = 0;
                foreach (var item in Items)
                {
                    if (item.Success)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public int FailureCount
        {
            get
            {
                int count = 0;
                foreach (var item in Items)
                {
                    if (!item.Success)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    public ImportResult Import(AddonGroup? group = null)
    {
        this.ThrowIfInvalid();

        if (group is not null)
        {
            group.ThrowIfInvalid();
            if (group.Root != this)
            {
                throw new InvalidOperationException($"different {nameof(AddonRoot)}");
            }
        }

        var fileFinder = group == null ? new AddonNodeFileFinder(this) : new AddonNodeFileFinder(group);
        var importItems = new List<ImportItem>();
        bool skipDir = false;
        while (fileFinder.MoveNext(skipDir))
        {
            skipDir = false;
            if (fileFinder.CurrentNodeExists)
            {
                continue;
            }

            var filePath = fileFinder.CurrentFilePath;
            var fileExtension = Path.GetExtension(filePath);
            if (fileFinder.IsCurrentDirectory)
            {
                if (fileExtension == ".workshop")
                {
                    string metaInfoFilePath = Path.Join(filePath, WorkshopVpkAddon.MetaInfoFileName);
                    WorkshopVpkMetaInfo? metaInfo = null;
                    try
                    {
                        if (File.Exists(metaInfoFilePath))
                        {
                            metaInfo = JsonConvert.DeserializeObject<WorkshopVpkMetaInfo>(File.ReadAllText(metaInfoFilePath), WorkshopVpkAddon.s_metaInfoJsonSettings);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Exception occurred during reading workshop meta info file: {FilePath}", metaInfoFilePath);
                    }
                    if (metaInfo != null)
                    {
                        skipDir = true;
                        importItems.Add(new WorkshopVpkImportItem(filePath, fileFinder.GetOrCreateCurrentGroup(), metaInfo.PublishedFileId));
                    }
                }
                else if (LooksLikeAddonFolder(filePath))
                {
                    skipDir = true;
                    importItems.Add(new FolderAddonImportItem(filePath, fileFinder.GetOrCreateCurrentGroup()));
                }
            }
            else
            {
                if (fileExtension == ".vpk" && !VpkUtils.IsVpkDataChunk(filePath))
                {
                    importItems.Add(new LocalVpkImportItem(filePath, fileFinder.GetOrCreateCurrentGroup()));
                }
                else if (fileExtension == ".gma")
                {
                    importItems.Add(new GmaImportItem(filePath, fileFinder.GetOrCreateCurrentGroup()));
                }
            }
        }

        var resultItems = new ImportResultItem[importItems.Count];
        for (int i = 0, len = importItems.Count; i < len; i++)
        {
            var importItem = importItems[i];
            string? newFilePath = null;
            AddonNode addon;
            try
            {
                addon = importItem.Create(this, out newFilePath);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to import the addon file: {FilePath}", importItem.FilePath);
                resultItems[i] = new FailedImportResultItem(this, importItem.FilePath, newFilePath, ex);
                continue;
            }
            resultItems[i] = new SuccessfulImportResultItem(this, importItem.FilePath, newFilePath, addon);
        }

        return new ImportResult(resultItems);
    }

    /// <summary>
    /// How the current game mounts addons. Chosen by the game, never by the library.
    /// </summary>
    public IAddonPublisher Publisher => Game.PublishMode switch
    {
        AddonPublishMode.AddonList => AddonListPublisher.Instance,
        AddonPublishMode.GmodAddons => GmodAddonsPublisher.Instance,
        _ => CustomFolderPublisher.Instance,
    };

    public void Push()
    {
        this.ThrowIfInvalid();

        var game = Game;
        var gamePath = EnsureValidGamePath();

        Publisher.Publish(this, game, gamePath);

        Pushed?.Invoke();
    }

    public bool BackUpIfNeed(int maxRetainedFileCount, int backupIntervalMinutes, DateTime? overrideCurrentDateTime = null)
    {
        if (maxRetainedFileCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetainedFileCount));
        }
        if (backupIntervalMinutes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(backupIntervalMinutes));
        }

        var dir = BackupDirectoryPath;
        Directory.CreateDirectory(dir);

        DateTime currentDateTime = overrideCurrentDateTime ?? DateTime.Now;

        // Find existing backup files.
        var existingItems = new List<(string Path, DateTime DateTime)>();
        foreach (var path in Directory.EnumerateFiles(dir))
        {
            var fileName = Path.GetFileName(path);
            if (TryParseBackupFileName(fileName, out var dateTime))
            {
                existingItems.Add((path, dateTime));
            }
        }

        // Sort existing items by date time, check the backup interval, and compare self to the latest backup file.
        string? content = null;
        if (existingItems.Count > 0)
        {
            existingItems.Sort((a, b) => a.DateTime.Ticks.CompareTo(b.DateTime.Ticks));

            // Ignore future items.
            while (existingItems.Count > 0 && existingItems[existingItems.Count - 1].DateTime > currentDateTime)
            {
                existingItems.RemoveAt(existingItems.Count - 1);
            }

            if (existingItems.Count > 0)
            {
                // Check the backup interval.
                var latestDateTime = existingItems[existingItems.Count - 1].DateTime;
                if (currentDateTime - latestDateTime < TimeSpan.FromMinutes(backupIntervalMinutes))
                {
                    return false;
                }

                // The backup file won't be created if it's the same as the latest one.
                content = Serialize(CreateSave());
                var latestFilePath = existingItems[existingItems.Count - 1].Path;
                var latestContent = File.ReadAllText(latestFilePath);
                if (content == latestContent)
                {
                    return false;
                }
            }
        }

        // Delete overflowed items.
        int overflowedCount = existingItems.Count + 1 - maxRetainedFileCount;
        if (overflowedCount > 0)
        {
            for (int i = 0; i < overflowedCount; i++)
            {
                var path = existingItems[i].Path;
                if (File.Exists(path))
                {
                    FileSystemUtils.MoveToRecycleBin(path);
                }
            }
        }

        // Finally create the backup.
        content ??= Serialize(CreateSave());
        var backupPath = Path.Join(dir, BuildBackupFileName(currentDateTime));
        File.WriteAllText(backupPath, content);
        return true;
    }

    public static string BuildBackupFileName(DateTime dateTime)
    {
        return $"backup_{dateTime.Year}-{dateTime.Month:D2}-{dateTime.Day:D2}_{dateTime.Hour:D2}-{dateTime.Minute:D2}.addonroot";
    }

    public static bool TryParseBackupFileName(string? input, out DateTime dateTime)
    {
        dateTime = default;
        if (input is null)
        {
            return false;
        }
        var match = s_backupFileNameRegex.Match(input);
        if (match.Success)
        {
            var groups = match.Groups;
            if (int.TryParse(groups[1].ValueSpan, out int year)
                && int.TryParse(groups[2].ValueSpan, out int month)
                && int.TryParse(groups[3].ValueSpan, out int day)
                && int.TryParse(groups[4].ValueSpan, out int hour)
                && int.TryParse(groups[5].ValueSpan, out int minute))
            {
                try
                {
                    dateTime = new DateTime(year, month, day, hour, minute, 0);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return false;
                }
                return true;
            }
        }
        return false;
    }

    public IEnumerable<string> EnumerateUserFileSystemEntries()
    {
        if (!IsDirectoryPathSet)
        {
            yield break;
        }
        var dirPath = DirectoryPath;

        foreach (var path in Directory.EnumerateFileSystemEntries(dirPath))
        {
            var name = Path.GetFileName(path);
            if (name != SaveFileName && name != VersionFileName && name != AddonRootDirectoryName)
            {
                yield return path;
            }
        }

        bool ShouldEnterDirectory(string path)
            => TryGetNodeByPath(ConvertFilePathToNodePath(path)) is null or AddonGroup;

        var dirQueue = new Queue<string>();
        foreach (var topDirPath in Directory.EnumerateDirectories(dirPath))
        {
            var topDirName = Path.GetFileName(topDirPath);
            if (topDirName != AddonRootDirectoryName && ShouldEnterDirectory(topDirPath))
            {
                dirQueue.Enqueue(topDirPath);
            }
        }

        while (dirQueue.Count > 0)
        {
            var subDirPath = dirQueue.Dequeue();

            foreach (var subDirPath2 in Directory.EnumerateDirectories(subDirPath))
            {
                yield return subDirPath2;
                if (ShouldEnterDirectory(subDirPath2))
                {
                    dirQueue.Enqueue(subDirPath2);
                }
            }

            foreach (var filePath in Directory.EnumerateFiles(subDirPath))
            {
                yield return filePath;
            }
        }
    }

    public void LoadFile()
    {
        this.ThrowIfInvalid();

        var save = LoadFileFromDirectory(DirectoryPath);
        if (save == null)
        {
            return;
        }
        LoadSave(save);
    }

    public void Save()
    {
        this.ThrowIfInvalid();

        SaveFileToDirectory(DirectoryPath, CreateSave());
    }

    public static void SaveFileToDirectory(string dirPath, AddonRootSave save)
    {
        ArgumentNullException.ThrowIfNull(dirPath);
        ArgumentNullException.ThrowIfNull(save);

        string path = Path.Join(dirPath, SaveFileName);
        string content = Serialize(save); 
        File.WriteAllText(path, content);

        string versionPath = Path.Join(dirPath, VersionFileName);
        string version = typeof(AddonRoot).Assembly.GetName().Version!.ToString(3);
        File.WriteAllText(versionPath, version);
    }

    public static AddonRootSave? LoadFileFromDirectory(string dirPath)
    {
        ArgumentNullException.ThrowIfNull(dirPath);

        string path = Path.Join(dirPath, SaveFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        string content = File.ReadAllText(path);
        return Deserialize(content);
    }

    public static string Serialize(AddonRootSave save)
    {
        ArgumentNullException.ThrowIfNull(save);

        return JsonConvert.SerializeObject(save, s_jsonSettings);
    }

    public static AddonRootSave Deserialize(string str)
    {
        ArgumentNullException.ThrowIfNull(str);

        JObject jobj;
        try
        {
            jobj = JObject.Parse(str);
        }
        catch (Exception ex)
        {
            throw new AddonRootDeserializationException("Exception occurred during parsing the JSON text.", ex);
        }

        // handle old version content
        foreach (var jtoken in jobj.Descendants())
        {
            if (jtoken is JProperty jproperty)
            {
                if (jproperty.Name == "$type" && jproperty.Value is JValue jvalue && jvalue.Value is string typeValue)
                {
                    jvalue.Value = typeValue.Replace("L4D2AddonAssistant", "FireAxe");
                }
            }
        }

        AddonRootSave? save;
        try
        {
            save = jobj.ToObject<AddonRootSave>(JsonSerializer.Create(s_jsonSettings));
        }
        catch (Exception ex)
        {
            throw new AddonRootDeserializationException($"Exception occurred during converting {nameof(JObject)} to {nameof(AddonRootSave)}.", ex);
        }
        if (save is null)
        {
            throw new AddonRootDeserializationException($"The result {nameof(AddonRootSave)} is null.");
        }
        return save;
    }

    public AddonRootSave CreateSave()
    {
        this.ThrowIfInvalid();

        var save = new AddonRootSave();
        save.GameId = Game.Id;
        save.Nodes = Nodes.Select(node => node.CreateSave()).ToArray();
        save.CustomTags = [.. CustomTags];
        return save;
    }

    public void LoadSave(AddonRootSave save)
    {
        ArgumentNullException.ThrowIfNull(save);

        this.ThrowIfInvalid();

        // The game must be known before any node is created, because node paths and the
        // publisher both depend on it. A save without a game id predates multi-game support.
        if (!IsGameSet)
        {
            Game = SourceGame.GetOrFallback(save.GameId);
        }

        foreach (var nodeSave in save.Nodes)
        {
            AddonNode.LoadSave(nodeSave, this);
        }
        foreach (var tag in save.CustomTags)
        {
            AddCustomTag(tag);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            BlockAutoCheck();

            CancelCheckConflicts();

            var tasks = new List<Task>();

            if (CheckTask is { } checkTask)
            {
                tasks.Add(checkTask);
            }

            foreach (var node in Nodes.ToArray())
            {
                tasks.Add(node.DestroyAsync());
            }

            _disposed = true;
            NotifyChanged(nameof(IsValid));

            await TaskUtils.WhenAllIgnoreCanceled(tasks).ConfigureAwait(false);
        }
    }

    public IDisposable BlockAutoCheck()
    {
        this.ThrowIfInvalid();

        _blockAutoCheck++;
        bool disposed = false;
        return DisposableUtils.Create(() =>
        {
            if (!disposed)
            {
                disposed = true;
                _blockAutoCheck--;
            }
        });
    }

    public void NotifyDownloadItem(IDownloadItem downloadItem)
    {
        ArgumentNullException.ThrowIfNull(downloadItem);

        this.ThrowIfInvalid();

        NewDownloadItem?.Invoke(downloadItem);
    }

    internal void RunUnstable(Action action)
    {
        ThrowIfUnstable();
        IsUnstable = true;
        try
        {
            action();
        }
        finally
        {
            IsUnstable = false;
        }
    }

    internal async Task RunUnstableAsync(Func<Task> action)
    {
        ThrowIfUnstable();
        IsUnstable = true;
        try
        {
            await action();
        }
        finally
        {
            IsUnstable = false;
        }
    }

    internal void ThrowIfUnstable()
    {
        if (IsUnstable)
        {
            throw new InvalidOperationException($"The {nameof(AddonRoot)} instance is unstable now.");
        }
    }
    
    internal void AddNode(AddonNode node)
    {
        _containerService.AddUnchecked(node);
    }

    internal void RemoveNode(AddonNode node)
    {
        _containerService.Remove(node);
    }

    void IAddonNodeContainerInternal.ThrowIfChildNewNameDisallowed(string name, AddonNode child)
    {
        _containerService.ThrowIfChildNewNameDisallowed(name, child);
    }

    void IAddonNodeContainerInternal.ChangeChildNameUnchecked(string? oldName, string newName, AddonNode child)
    {
        _containerService.ChangeChildNameUnchecked(oldName, newName, child);
    }

    void IAddonNodeContainerInternal.NotifyDescendantNodeMoved(AddonNode node)
    {
        DescendantNodeMoved?.Invoke(node);
    }

    internal void NotifyDescendantNodeCreated(AddonNode node)
    {
        DescendantNodeCreated?.Invoke(node);
    }

    internal void NotifyDescendantNodeDestructionStarted(AddonNode node)
    {
        DescendantNodeDestructionStarted?.Invoke(node);
    }

    internal void NotifyDescendantNodeDestroyed(AddonNode node)
    {
        DescendantNodeDestroyed?.Invoke(node);
    }

    internal void RegisterNodeId(Guid newId, Guid oldId, AddonNode node)
    {
        if (newId != Guid.Empty)
        {
            if (_idToNode.ContainsKey(newId))
            {
                throw new AddonNodeIdExistsException(newId, node);
            }
            _idToNode[newId] = node;
        }
        if (oldId != Guid.Empty)
        {
            _idToNode.Remove(oldId);
        }
    }

    internal void UnregisterNodeId(Guid id)
    {
        if (id == Guid.Empty)
        {
            return;
        }

        _idToNode.Remove(id);
    }

    internal void NotifyNewNodeIdRegistered(AddonNode node)
    {
        NewNodeIdRegistered?.Invoke(node);
    }

    internal void NotifyProblemProduced(AddonProblem problem)
    {
        ProblemProduced?.Invoke(problem);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RequestSave = true;
    }

    private void OnCustomTagsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RequestSave = true;
    }

    private string EnsureValidGamePath()
    {
        if (!GamePathUtils.CheckValidity(Game, _gamePath))
        {
            throw new InvalidGamePathException();
        }
        return _gamePath;
    }

    /// <summary>
    /// Content roots the engine resolves from a mount point. A directory holding one of them is
    /// a mountable addon; a directory holding only other directories is a container of addons.
    /// </summary>
    private static readonly FrozenSet<string> s_addonContentRootNames = FrozenSet.ToFrozenSet([
        "materials", "models", "sound", "scripts", "maps", "resource", "particles", "cfg", "scenes",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether an unmanaged directory holds an addon worth importing as a
    /// <see cref="FolderAddon"/>. A folder that merely groups other addons is left to the
    /// finder, which descends into it and creates a group instead.
    /// </summary>
    private static bool LooksLikeAddonFolder(string directoryPath)
    {
        try
        {
            bool hasEntry = false;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                hasEntry = true;
                // A VPK is an addon of its own, not content of this folder.
                if (Path.GetExtension(entry).Equals(".vpk", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                if (s_addonContentRootNames.Contains(Path.GetFileName(entry)))
                {
                    return true;
                }
            }
            // No content root: loose files are content, directories alone are a group.
            return hasEntry && Directory.EnumerateFiles(directoryPath).Any();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during inspecting the directory for a folder addon: {Path}", directoryPath);
        }
        return false;
    }
}
