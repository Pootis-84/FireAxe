using Newtonsoft.Json;
using Serilog;
using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace FireAxe;

public class WorkshopVpkAddon : VpkAddon
{
    public const string MetaInfoFileName = ".workshop";

    /// <summary>
    /// The folder, inside the addon directory, that holds an item whose payload is not a VPK.
    /// </summary>
    public const string ContentDirectoryName = "content";

    public static readonly object ForceUseWorkshopTitle = new();

    internal static readonly JsonSerializerSettings s_metaInfoJsonSettings = new()
    {
        Formatting = Formatting.Indented,
    }; 

    private ulong? _publishedFileId = null;

    private bool? _isAutoUpdate = null;

    private readonly WeakReference<PublishedFileDetails?> _publishedFileDetailsCache = new(null);
    private Task<GetPublishedFileDetailsResult>? _getPublishedFileDetailsTask = null;

    private string? _currentVpkFileName = null;

    private string? _currentContentDirectoryName = null;

    private IDownloadItem? _download = null;

    private bool _requestAutoSetName = false;

    private bool _requestApplyTagsFromWorkshop = true;

    protected WorkshopVpkAddon()
    {
        PropertyChanged += OnPropertyChanged;
    }

    public override Type SaveType => typeof(WorkshopVpkAddonSave);

    public override bool IsDirectory => true;

    public override string FileExtension => ".workshop";

    public override string? VpkFilePath
    {
        get
        {
            this.ThrowIfInvalid();

            var currentFile = CurrentVpkFileName;
            if (currentFile is null)
            {
                return null;
            }
            return Path.Join(FullFilePath, currentFile);
        }
    }

    /// <summary>
    /// The directory of the item's loose files, relative to the addon directory, when the item is
    /// not a VPK. Null when the item is a VPK or has not been downloaded.
    /// </summary>
    public string? ContentDirectoryPath
    {
        get
        {
            this.ThrowIfInvalid();

            var currentDirectory = CurrentContentDirectoryName;
            if (currentDirectory is null)
            {
                return null;
            }
            return Path.Join(FullFilePath, currentDirectory);
        }
    }

    /// <summary>
    /// True when the item's payload file is a GMA archive: Garry's Mod items download as one, and
    /// Garry's Mod is the only game that can mount it. A VPK payload or no payload gives false.
    /// </summary>
    public bool IsGmaPayload => CurrentVpkFileName is not null
        && CurrentVpkFileName.EndsWith(".gma", StringComparison.OrdinalIgnoreCase);

    /// <summary>The path of the item's GMA payload file, or null when the payload is not a GMA.</summary>
    public string? GmaFilePath => IsGmaPayload ? VpkFilePath : null;

    public Task? CheckGmaValidityTask { get; private set => NotifyAndSetIfChanged(ref field, value); } = null;

    protected override Task CheckFileValidity()
    {
        // A GMA payload is not a VPK: the VPK reader would flag every valid Garry's Mod item as
        // an invalid VPK, so the file is validated as a GMA archive instead.
        if (IsGmaPayload)
        {
            return CheckGmaFileValidity();
        }
        return base.CheckFileValidity();
    }

    private Task CheckGmaFileValidity()
    {
        if (CheckGmaValidityTask is { IsCompleted: false })
        {
            return CheckGmaValidityTask;
        }

        Task GetTask()
        {
            var addonTaskCreator = this.GetValidTaskCreator();
            return Task.Run(async () =>
            {
                InvalidGmaFileProblem? problem = null;
                try
                {
                    if (File.Exists(GmaFilePath) && !GmaUtils.TryReadFileTable(GmaFilePath, out _))
                    {
                        problem = new(this);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Exception occurred during checking the workshop GMA file: {FilePath}", GmaFilePath);
                    problem = new(this);
                }
                await addonTaskCreator.StartNew(self => self.SetProblem(problem)).ConfigureAwait(false);
            });
        }

        var checkTask = GetTask();
        CheckGmaValidityTask = checkTask;
        checkTask.ContinueWith(_ =>
        {
            if (CheckGmaValidityTask == checkTask)
            {
                CheckGmaValidityTask = null;
            }
        }, Root.TaskScheduler);

        return checkTask;
    }

    /// <summary>
    /// Whether the payload of the item is on disk: a VPK file, or a folder of loose files.
    /// </summary>
    public bool HasContent => VpkFilePath is not null || CurrentContentDirectoryName is not null;

    [DisallowNull]
    public ulong? PublishedFileId
    {
        get => _publishedFileId;
        set
        {
            ArgumentNullException.ThrowIfNull(value);

            this.ThrowIfInvalid();

            if (value == _publishedFileId)
            {
                return;
            }

            ClearCaches();

            _publishedFileId = value;
            NotifyChanged();

            _download?.Cancel();
            AutoCheck();
            Root.RequestSave = true;
        }
    }

    public bool? IsAutoUpdate
    {
        get => _isAutoUpdate;
        set
        {
            this.ThrowIfInvalid();

            if (NotifyAndSetIfChanged(ref _isAutoUpdate, value))
            {
                Root.RequestSave = true;
            }
        }
    }

    public bool IsAutoUpdateActually
    {
        get
        {
            this.ThrowIfInvalid();

            var raw = IsAutoUpdate;
            if (raw.HasValue)
            {
                return raw.Value;
            }
            else
            {
                return Root.IsAutoUpdateWorkshopItem;
            }
        }
    }

    public PublishedFileDetails? PublishedFileDetailsCache
    {
        get
        {
            if (_publishedFileDetailsCache.TryGetTarget(out var target))
            {
                return target;
            }
            return null;
        }
        private set
        {
            _publishedFileDetailsCache.SetTarget(value);
            NotifyChanged();
        }
    }

    public Task? DownloadCheckTask { get; private set => NotifyAndSetIfChanged(ref field, value); } = null;

    public IDownloadItem? DownloadItem
    {
        get => _download;
        private set 
        { 
            if (NotifyAndSetIfChanged(ref _download, value))
            {
                if (value != null)
                {
                    Root.NotifyDownloadItem(value);
                }
            }
        }
    }

    public bool RequestAutoSetName
    {
        get => _requestAutoSetName;
        set
        {
            this.ThrowIfInvalid();

            if (NotifyAndSetIfChanged(ref _requestAutoSetName, value))
            {
                Root.RequestSave = true;
            }
        }
    }

    public bool RequestApplyTagsFromWorkshop
    {
        get => _requestApplyTagsFromWorkshop;
        set
        {
            this.ThrowIfInvalid();

            if (NotifyAndSetIfChanged(ref _requestApplyTagsFromWorkshop, value))
            {
                Root.RequestSave = true;
            }
        }
    }

    private string? CurrentVpkFileName
    {
        get => _currentVpkFileName;
        set
        {
            if (value == _currentVpkFileName)
            {
                return;
            }

            _currentVpkFileName = value;
            NotifyChanged();
            NotifyChanged(nameof(VpkFilePath));
            NotifyChanged(nameof(HasContent));
        }
    }

    private string? CurrentContentDirectoryName
    {
        get => _currentContentDirectoryName;
        set
        {
            if (value == _currentContentDirectoryName)
            {
                return;
            }

            _currentContentDirectoryName = value;
            NotifyChanged();
            NotifyChanged(nameof(ContentDirectoryPath));
            NotifyChanged(nameof(HasContent));
        }
    }

    public Task<GetPublishedFileDetailsResult> GetPublishedFileDetailsAsync(CancellationToken cancellationToken = default)
    {
        this.ThrowIfInvalid();

        var task = _getPublishedFileDetailsTask;
        if (task == null)
        {
            var addonTaskCreator = this.GetValidTaskCreator();
            var rawTask = DoGetPublishedFileDetailsAsync(DestructionCancellationToken);
            async Task<GetPublishedFileDetailsResult> RunTask()
            {
                var result = await rawTask.ConfigureAwait(false);
                // Only cache downloadable item details. The download check treats a non-null cache as
                // "this is a valid downloadable addon" and skips the api call, so caching a collection's
                // details here would let it proceed to download the entry (which is a preview image).
                await addonTaskCreator.StartNew(self => self.PublishedFileDetailsCache = result.IsDownloadable ? result.Content : null).ConfigureAwait(false);
                return result;
            }
            task = RunTask();
            _getPublishedFileDetailsTask = task;
            _getPublishedFileDetailsTask.ContinueWith(_ => addonTaskCreator.StartNew(self =>
            {
                if (self._getPublishedFileDetailsTask == task)
                {
                    self._getPublishedFileDetailsTask = null;
                }
            }));
        }
        return task.WaitAsync(cancellationToken);
    }

    public async Task<PublishedFileDetails?> GetPublishedFileDetailsAllowCacheAsync(CancellationToken cancellationToken = default)
    {
        this.ThrowIfInvalid();

        var cache = PublishedFileDetailsCache;
        if (cache != null)
        {
            return cache;
        }
        var result = await GetPublishedFileDetailsAsync(cancellationToken).ConfigureAwait(false);
        return result.Details;
    }

    protected override void OnClearCaches()
    {
        base.OnClearCaches();

        PublishedFileDetailsCache = null;
    }

    protected override void OnClearCacheFiles()
    {
        base.OnClearCacheFiles();

        string imagePath = GetImageCacheFilePath();
        try
        {
            if (File.Exists(imagePath))
            {
                File.Delete(imagePath);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during deleting the image cache file: {FilePath}", imagePath);
        }
    }

    public class DeleteRedundantVpkFilesReport
    {
        internal static readonly DeleteRedundantVpkFilesReport Empty = new([]);

        private long _totalFileSize = -1;

        internal DeleteRedundantVpkFilesReport(IReadOnlyCollection<string> files)
        {
            Files = files;
        }

        public bool IsEmpty => Files.Count == 0;

        public IReadOnlyCollection<string> Files { get; }

        public long TotalFileSize 
        {
            get
            {
                if (_totalFileSize <= 0)
                {
                    _totalFileSize = 0;
                    foreach (string file in Files)
                    {
                        try
                        {
                            if (File.Exists(file))
                            {
                                _totalFileSize += new FileInfo(file).Length;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Exception occurred during getting the size of the file {FilePath}", file);
                        }
                    }
                }

                return _totalFileSize;
            }
        }

        public static DeleteRedundantVpkFilesReport Combine(IEnumerable<DeleteRedundantVpkFilesReport> reports)
        {
            ArgumentNullException.ThrowIfNull(reports);

            return new DeleteRedundantVpkFilesReport(reports.SelectMany(report => report.Files).ToArray());
        }

        public void Execute()
        {
            foreach (string file in Files)
            {
                if (File.Exists(file))
                {
                    FileSystemUtils.MoveToRecycleBin(file);
                }
            }
        }
    }

    public DeleteRedundantVpkFilesReport RequestDeleteRedundantVpkFiles()
    {
        this.ThrowIfInvalid();

        string dirPath = FullFilePath;
        if (!Directory.Exists(dirPath))
        {
            return DeleteRedundantVpkFilesReport.Empty;
        }

        var vpks = new List<string>(Directory.EnumerateFiles(dirPath, "*.vpk"));
        if (vpks.Count == 0)
        {
            return DeleteRedundantVpkFilesReport.Empty;
        }

        WorkshopVpkMetaInfo? metaInfo = null;
        string metaInfoPath = Path.Join(dirPath, MetaInfoFileName);
        if (File.Exists(metaInfoPath))
        {
            string metaInfoJson = File.ReadAllText(metaInfoPath);
            try
            {
                metaInfo = JsonConvert.DeserializeObject<WorkshopVpkMetaInfo>(metaInfoJson, s_metaInfoJsonSettings);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during deserializing json file {FilePath}", metaInfoPath);
            }
        }
        bool currentVpkPresent = false;
        if (metaInfo?.CurrentFile is { } currentVpk)
        {
            for (int i = 0, len = vpks.Count; i < len; i++)
            {
                if (Path.GetFileName(vpks[i]) == currentVpk)
                {
                    vpks.RemoveAt(i);
                    currentVpkPresent = true;
                    break;
                }
            }
        }

        if (!currentVpkPresent)
        {
            int latestVpkIndex = -1;
            long maxTicks = 0;
            for (int i = 0, len = vpks.Count; i < len; i++)
            {
                long ticks = File.GetCreationTimeUtc(vpks[i]).Ticks;
                if (latestVpkIndex < 0 || ticks > maxTicks)
                {
                    latestVpkIndex = i;
                    maxTicks = ticks;
                }
            }

            if (latestVpkIndex >= 0)
            {
                vpks.RemoveAt(latestVpkIndex);
            }
        }

        return new DeleteRedundantVpkFilesReport(vpks);
    }

    public override async Task<string?> TryGetSuggestedNameAsync(object? arg = null, CancellationToken cancellationToken = default)
    {
        this.ThrowIfInvalid();

        var addonTaskCreator = this.GetValidTaskCreator();

        if ((await GetPublishedFileDetailsAllowCacheAsync(cancellationToken).ConfigureAwait(false))?.Title is { } title)
        {
            title = SanitizeName(title, out bool empty);
            if (!empty)
            {
                return title;
            }
        }

        if (arg == ForceUseWorkshopTitle)
        {
            return null;
        }

        var baseTask = Task.FromResult<string?>(null);
        await addonTaskCreator.StartNew(_ =>
        {
            try
            {
                baseTask = base.TryGetSuggestedNameAsync(cancellationToken);
            }
            catch (OperationCanceledException) { }
        }).ConfigureAwait(false);
        return await baseTask.ConfigureAwait(false);
    }

    public Task CheckDownloadAsync()
    {
        this.ThrowIfInvalid();

        if (_publishedFileId.HasValue)
        {
            if (DownloadCheckTask is null)
            {
                var addonTaskCreator = this.GetValidTaskCreator();
                var checkTask = RunDownloadCheckTask(_publishedFileId.Value, addonTaskCreator);
                DownloadCheckTask = checkTask;
                checkTask.ContinueWith(_ =>
                {
                    if (DownloadCheckTask == checkTask)
                    {
                        DownloadCheckTask = null;
                    }
                }, Root.TaskScheduler);
            }
        }

        WorkshopVpkNotLoadedProblem? vpkNotLoadedProblem = null;
        if (!HasContent)
        {
            vpkNotLoadedProblem = new(this);
        }
        SetProblem(vpkNotLoadedProblem);

        return DownloadCheckTask ?? Task.CompletedTask;
    }

    protected override void OnCheck(Action<Task> taskSubmitter)
    {
        base.OnCheck(taskSubmitter);

        taskSubmitter(CheckDownloadAsync());
    }

    private async Task RunDownloadCheckTask(ulong publishedFileId, ValidTaskCreator<WorkshopVpkAddon> addonTaskCreator)
    {
        IDisposable blockMove = BlockMove();
        string dirPath = null!;
        string metaInfoPath = null!;
        void UpdatePaths(WorkshopVpkAddon self)
        {
            dirPath = self.FullFilePath;
            metaInfoPath = Path.Join(dirPath, MetaInfoFileName);
        }
        UpdatePaths(this);

        string imageCacheFilePath = GetImageCacheFilePath();
        var httpClient = Root.HttpClient;
        var cancellationToken = DestructionCancellationToken;
        var pfd = PublishedFileDetailsCache;
        Task<GetPublishedFileDetailsResult>? getPfdTask = null;
        if (pfd is null)
        {
            getPfdTask = GetPublishedFileDetailsAsync(cancellationToken);
        }
        var downloadService = Root.DownloadService;
        bool invalid = false;
        bool pfdUnavailable = false;

        try
        {
            Directory.CreateDirectory(dirPath);

            // Try to read the meta info file.
            WorkshopVpkMetaInfo? metaInfo = null;
            if (File.Exists(metaInfoPath))
            {
                try
                {
                    metaInfo = JsonConvert.DeserializeObject<WorkshopVpkMetaInfo>(File.ReadAllText(metaInfoPath), s_metaInfoJsonSettings);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Exception occurred during reading meta info file: {FilePath}", metaInfoPath);
                }
            }

            // A record whose payload is gone must not count as loaded: HasContent drives the automatic
            // re-download, and a stale name would make it skip this addon.
            bool payloadPresent = metaInfo is not null && IsPayloadPresent(dirPath, metaInfo);
            CurrentVpkFileName = payloadPresent ? metaInfo!.CurrentFile : null;
            CurrentContentDirectoryName = payloadPresent ? metaInfo!.CurrentDirectory : null;

            if (getPfdTask is not null)
            {
                invalid = await addonTaskCreator.StartNew(self => blockMove.Dispose()).ConfigureAwait(false);
                if (invalid)
                {
                    return;
                }
                var result = await getPfdTask.ConfigureAwait(false);
                invalid = await addonTaskCreator.StartNew(self =>
                {
                    blockMove = self.BlockMove();
                    UpdatePaths(self);
                }).ConfigureAwait(false);
                if (invalid)
                {
                    return;
                }

                if (result.IsSucceeded)
                {
                    pfd = result.Content;
                }
                else
                {
                    if (result.Status == GetPublishedFileDetailsResultStatus.InvalidPublishedFileId)
                    {
                        invalid = await addonTaskCreator.StartNew(self => self.SetProblem(new InvalidPublishedFileIdProblem(self, publishedFileId)))
                            .ConfigureAwait(false);
                        if (invalid)
                        {
                            return;
                        }
                    }
                    // The Steam web API is not reachable, but SteamCMD does not need it. A missing
                    // payload is still downloaded; only the title, tags and update detection have
                    // to wait for a check that succeeds.
                    pfdUnavailable = result.Status == GetPublishedFileDetailsResultStatus.Failed;
                }
            }

            if (pfd is not null)
            {
                invalid = await addonTaskCreator.StartNew(self => self.InvalidateProblem<InvalidPublishedFileIdProblem>())
                    .ConfigureAwait(false);
                if (invalid)
                {
                    return;
                }
            }

            void DeleteDownloadTempFiles(bool all)
            {
                IEnumerable<string> targetDownloadingFiles;
                var downloadingFiles = Directory.EnumerateFiles(dirPath, $"*{IDownloadService.DownloadingFileExtension}");
                if (all)
                {
                    targetDownloadingFiles = downloadingFiles;
                }
                else
                {
                    var downloadingFileList = new List<string>(downloadingFiles);
                    int latestIndex = -1;
                    long maxTicks = 0;
                    for (int i = 0, len = downloadingFileList.Count; i < len; i++)
                    {
                        long ticks = File.GetCreationTimeUtc(downloadingFileList[i]).Ticks;
                        if (latestIndex < 0 || ticks > maxTicks)
                        {
                            latestIndex = i;
                            maxTicks = ticks;
                        }
                    }
                    if (latestIndex >= 0)
                    {
                        downloadingFileList.RemoveAt(latestIndex);
                    }
                    targetDownloadingFiles = downloadingFileList;
                }

                foreach (string downloadingFile in targetDownloadingFiles)
                {
                    string downloadInfoFile = downloadingFile.Substring(0, downloadingFile.Length - IDownloadService.DownloadingFileExtension.Length) + IDownloadService.DownloadInfoFileExtension;
                    if (File.Exists(downloadingFile))
                    {
                        File.Delete(downloadingFile);
                    }
                    if (File.Exists(downloadInfoFile))
                    {
                        File.Delete(downloadInfoFile);
                    }
                }
            }

            if (pfd is not null || pfdUnavailable)
            {
                if (pfd is not null)
                {
                    invalid = await addonTaskCreator.StartNew(self =>
                    {
                        if (self.RequestAutoSetName)
                        {
                            blockMove.Dispose();

                            var name = self.Parent.GetUniqueChildName(pfd.Title);
                            try
                            {
                                self.Name = name;
                            }
                            catch (Exception ex)
                            {
                                Log.Error(ex, "Exception occurred during setting the name of the workshop vpk addon.");
                            }

                            blockMove = self.BlockMove();
                            UpdatePaths(self);
                        }

                        if (self.RequestApplyTagsFromWorkshop)
                        {
                            var tags = pfd.Tags;
                            if (tags is not null)
                            {
                                foreach (var tagObj in tags)
                                {
                                    self.AddTag(tagObj?.Tag);
                                }
                                self.RequestApplyTagsFromWorkshop = false;
                            }
                        }
                    }).ConfigureAwait(false);
                    if (invalid)
                    {
                        return;
                    }
                }

                byte[]? image = null;
                string imageUrl = pfd?.PreviewUrl ?? "";
                try
                {
                    invalid = await addonTaskCreator.StartNew(self => blockMove.Dispose()).ConfigureAwait(false);
                    if (invalid)
                    {
                        return;
                    }
                    if (!string.IsNullOrWhiteSpace(imageUrl))
                    {
                        image = await httpClient.GetByteArrayAsync(imageUrl, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Exception occurred during downloading the image: {Url}", imageUrl);
                }
                finally
                {
                    if (!invalid)
                    {
                        invalid = await addonTaskCreator.StartNew(self =>
                        {
                            blockMove = self.BlockMove();
                            UpdatePaths(self);
                        }).ConfigureAwait(false);
                    }
                }
                if (invalid)
                {
                    return;
                }
                if (image is not null)
                {
                    try
                    {
                        await File.WriteAllBytesAsync(imageCacheFilePath, image).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Exception occurred during writing the image cache file: {FilePath}", imageCacheFilePath);
                    }
                }

                bool needDownload = false;

                if (pfd is not null)
                {
                    if (metaInfo is null)
                    {
                        needDownload = true;
                    }
                    else
                    {
                        if (metaInfo.PublishedFileId != publishedFileId)
                        {
                            needDownload = true;
                        }
                        if (metaInfo.TimeUpdated != pfd.TimeUpdated)
                        {
                            bool isAutoUpdate = false;
                            invalid = await addonTaskCreator.StartNew(self => isAutoUpdate = self.IsAutoUpdateActually).ConfigureAwait(false);
                            if (invalid)
                            {
                                return;
                            }
                            if (isAutoUpdate)
                            {
                                needDownload = true;
                            }
                        }
                        if (!IsPayloadPresent(dirPath, metaInfo))
                        {
                            needDownload = true;
                        }
                    }
                }
                else
                {
                    // The details are unreachable, but SteamCMD does not need them: the presence of
                    // the payload alone decides whether to download. The title, tags and update
                    // detection are picked up by a later check that reaches the web API.
                    needDownload = metaInfo is null
                        || metaInfo.PublishedFileId != publishedFileId
                        || !IsPayloadPresent(dirPath, metaInfo);
                }

                if (needDownload)
                {
                    string? downloadedFileName = null;
                    string? downloadedDirectoryName = null;
                    Exception? downloadException = null;
                    string downloadUrl = pfd?.FileUrl ?? "";
                    string downloadFilePath = dirPath;

                    if (!string.IsNullOrWhiteSpace(downloadUrl))
                    {
                        string downloadFileName = $"{pfd!.Title}-time_updated-{pfd.TimeUpdated}.vpk";
                        downloadFileName = FileSystemUtils.SanitizeFileName(downloadFileName);
                        if (downloadFileName == "")
                        {
                            downloadFileName = "UNNAMED.vpk";
                        }
                        downloadFileName = FileSystemUtils.GetUniqueFileName(downloadFileName, dirPath);
                        downloadFilePath = Path.Join(dirPath, downloadFileName);

                        using (var download = downloadService.Download(downloadUrl, downloadFilePath))
                        {
                            invalid = await addonTaskCreator.StartNew(self => self.DownloadItem = download).ConfigureAwait(false);
                            if (invalid)
                            {
                                return;
                            }
                            await download.WaitAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                            invalid = await addonTaskCreator.StartNew(self => self.DownloadItem = null).ConfigureAwait(false);
                            if (invalid)
                            {
                                return;
                            }
                            var status = download.Status;
                            if (status == DownloadStatus.Succeeded)
                            {
                                downloadedFileName = downloadFileName;
                            }
                            else if (status == DownloadStatus.Failed)
                            {
                                downloadException = download.Exception;
                            }
                        }
                    }
                    else
                    {
                        // Steam returns no direct url for items uploaded through SteamPipe: they are
                        // only reachable through SteamCMD, and some games only serve them to an
                        // account that owns the game.
                        downloadUrl = $"https://steamcommunity.com/sharedfiles/filedetails/?id={publishedFileId}";
                        using var steamCmdDownload = new SteamCmdDownloadItem(
                            downloadUrl, dirPath, pfd is null ? 0 : (long)Math.Min(pfd.FileSize, long.MaxValue));
                        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(
                            cancellationToken, steamCmdDownload.CancellationToken);
                        invalid = await addonTaskCreator.StartNew(self => self.DownloadItem = steamCmdDownload).ConfigureAwait(false);
                        if (invalid)
                        {
                            return;
                        }
                        try
                        {
                            (downloadedFileName, downloadedDirectoryName) = await DownloadPayloadWithSteamCmdAsync(
                                publishedFileId, dirPath, steamCmdDownload, downloadCts.Token).ConfigureAwait(false);
                            steamCmdDownload.Complete(DownloadStatus.Succeeded);
                        }
                        catch (OperationCanceledException)
                        {
                            steamCmdDownload.Complete(DownloadStatus.Cancelled);
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Exception occurred during downloading the workshop item {PublishedFileId} with SteamCMD.", publishedFileId);
                            steamCmdDownload.Complete(DownloadStatus.Failed, ex);
                            downloadException = ex;
                        }
                        finally
                        {
                            invalid = await addonTaskCreator.StartNew(self => self.DownloadItem = null).ConfigureAwait(false);
                        }
                        if (invalid)
                        {
                            return;
                        }
                    }

                    // Steam serves a few workshop items over a direct URL whose payload type the
                    // title-based file name can't know in advance: a Garry's Mod item is a GMA
                    // archive, not a VPK, and a legacy one is that archive LZMA-compressed. Give
                    // the file the extension the rest of the pipeline dispatches on.
                    if (downloadedFileName is { } payloadName)
                    {
                        try
                        {
                            downloadedFileName = NormalizePayloadFile(dirPath, payloadName);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                        {
                            Log.Error(ex, "Exception occurred during normalizing the payload of the workshop item {PublishedFileId}.", publishedFileId);
                            downloadedFileName = null;
                            downloadException = ex;
                        }
                    }

                    if (downloadException is null && (downloadedFileName is not null || downloadedDirectoryName is not null))
                    {
                        metaInfo = new WorkshopVpkMetaInfo()
                        {
                            PublishedFileId = publishedFileId,
                            TimeUpdated = pfd?.TimeUpdated ?? 0,
                            CurrentFile = downloadedFileName,
                            CurrentDirectory = downloadedDirectoryName
                        };
                        File.WriteAllText(metaInfoPath, JsonConvert.SerializeObject(metaInfo, s_metaInfoJsonSettings));
                        DeleteDownloadTempFiles(true);

                        invalid = await addonTaskCreator.StartNew(self => self.InvalidateProblem<AddonDownloadFailedProblem>())
                            .ConfigureAwait(false);
                        if (invalid)
                        {
                            return;
                        }
                    }
                    else if (downloadException is not null)
                    {
                        invalid = await addonTaskCreator.StartNew(
                            self => self.SetProblem(new AddonDownloadFailedProblem(self)
                            {
                                Url = downloadUrl,
                                FilePath = downloadFilePath,
                                Exception = downloadException
                            })).ConfigureAwait(false);
                        if (invalid)
                        {
                            return;
                        }
                    }
                }
                else
                {
                    DeleteDownloadTempFiles(true);

                    invalid = await addonTaskCreator.StartNew(self => self.InvalidateProblem<AddonDownloadFailedProblem>())
                        .ConfigureAwait(false);
                    if (invalid)
                    {
                        return;
                    }
                }
            }

            if (metaInfo is not null)
            {
                // Only a payload that is on disk counts as loaded. A failed download leaves the old
                // record behind, and publishing it would make HasContent claim content that isn't
                // there, which in turn makes the automatic re-download skip this addon.
                bool payloadOnDisk = IsPayloadPresent(dirPath, metaInfo);
                invalid = await addonTaskCreator.StartNew(self =>
                {
                    self.CurrentVpkFileName = payloadOnDisk ? metaInfo.CurrentFile : null;
                    self.CurrentContentDirectoryName = payloadOnDisk ? metaInfo.CurrentDirectory : null;
                    if (payloadOnDisk)
                    {
                        self.InvalidateProblem<WorkshopVpkNotLoadedProblem>();
                    }
                    else
                    {
                        self.SetProblem(new WorkshopVpkNotLoadedProblem(self));
                    }
                }).ConfigureAwait(false);
                if (invalid)
                {
                    return;
                }
            }

            DeleteDownloadTempFiles(false);
        }
        catch (OperationCanceledException) 
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during WorkshopVpkAddon.RunDownloadCheckTask.");
        }
        finally
        {
            if (!invalid)
            {
                invalid = await addonTaskCreator.StartNew(self =>
                {
                    blockMove.Dispose();
                }).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Downloads the item with SteamCMD and moves its payload into the addon directory, either as
    /// the single VPK such an item ships (Left 4 Dead 2) or as the folder of loose files that the
    /// other games mount from <c>&lt;game&gt;/custom</c>.
    /// </summary>
    private async Task<(string? FileName, string? DirectoryName)> DownloadPayloadWithSteamCmdAsync(
        ulong publishedFileId, string dirPath, SteamCmdDownloadItem download, CancellationToken cancellationToken)
    {
        var parentSettings = Root.ParentSettings
            ?? throw new InvalidOperationException("The parent settings of the addon root are not set.");

        // The lease holds the SteamCMD run lock until this method returns: the payload is imported
        // while no other download can reuse chunks from it, and disposing deletes SteamCMD's copy
        // together with its record.
        using var lease = await SteamCmdUtils.DownloadWorkshopItemAsync(
            Root.Game.AppId,
            publishedFileId,
            parentSettings.SteamCmdSettings,
            (request, ct) => parentSettings.RequestSteamGuardCodeAsync(request, ct),
            cancellationToken,
            progress => download.ReportProgress(progress.DownloadedBytes, progress.BytesPerSecondSpeed)).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        return InstallPayload(lease.ContentPath, dirPath);
    }

    /// <summary>
    /// Moves a downloaded payload into the addon directory: the single VPK or GMA it consists of
    /// stays a file, anything else becomes the content folder.
    /// </summary>
    private static (string? FileName, string? DirectoryName) InstallPayload(string contentPath, string dirPath)
    {
        string[] rootFiles = Directory.EnumerateFiles(contentPath).ToArray();
        if (rootFiles.Length == 1)
        {
            string rootFile = rootFiles[0];
            string extension = Path.GetExtension(rootFile);
            // A legacy workshop item arrives as a single LZMA-compressed archive carrying no real
            // extension: Steam itself decompresses it, SteamCMD does not.
            bool isLegacy = Path.GetFileName(rootFile).EndsWith("_legacy.bin", StringComparison.OrdinalIgnoreCase);
            if (isLegacy
                || extension.Equals(".vpk", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".gma", StringComparison.OrdinalIgnoreCase))
            {
                string fileName = isLegacy
                    ? "addon.gma"
                    : FileSystemUtils.SanitizeFileName(Path.GetFileName(rootFile));
                if (fileName.Length == 0)
                {
                    fileName = "UNNAMED" + extension;
                }
                fileName = FileSystemUtils.GetUniqueFileName(fileName, dirPath);
                string payloadPath = Path.Join(dirPath, fileName);
                File.Move(rootFile, payloadPath);
                if (isLegacy && !LzmaUtils.IsLzmaAloneFile(payloadPath))
                {
                    FileSystemUtils.Delete(payloadPath);
                    throw new InvalidDataException($"The legacy payload {Path.GetFileName(rootFile)} is not a valid LZMA stream.");
                }

                // A previous version of the item may have been a folder.
                DeleteContentDirectory(dirPath);
                return (NormalizePayloadFile(dirPath, fileName), null);
            }
        }

        // The engine mounts a folder of loose files from custom/ exactly like a VPK, so the files
        // are moved as they are. Packing them would need the whole item in memory.
        string contentDirectoryName = ContentDirectoryName;
        string targetPath = Path.Join(dirPath, contentDirectoryName);
        if (FileSystemUtils.Exists(targetPath))
        {
            FileSystemUtils.Delete(targetPath);
        }
        MoveDirectory(contentPath, targetPath);
        return (null, contentDirectoryName);
    }

    /// <summary>
    /// Gives a downloaded payload file the extension the rest of the pipeline dispatches on: a VPK
    /// stays one, a GMA archive becomes <c>.gma</c>, and a legacy item's payload — the archive
    /// Steam serves LZMA-compressed and decompresses on its own — is decompressed into one.
    /// Returns the payload's file name afterwards.
    /// </summary>
    /// <exception cref="InvalidDataException">The legacy payload does not decompress to an archive.</exception>
    private static string NormalizePayloadFile(string dirPath, string fileName)
    {
        string filePath = Path.Join(dirPath, fileName);
        if (fileName.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase) && VpkUtils.IsVpkFile(filePath))
        {
            return fileName;
        }
        if (!LzmaUtils.IsLzmaAloneFile(filePath))
        {
            if (fileName.EndsWith(".gma", StringComparison.OrdinalIgnoreCase) || !GmaUtils.TryReadFileTable(filePath, out _))
            {
                return fileName;
            }
            string gmaName = FileSystemUtils.GetUniqueFileName(Path.ChangeExtension(fileName, ".gma"), dirPath);
            File.Move(filePath, Path.Join(dirPath, gmaName));
            return gmaName;
        }

        // The decompressed archive is written next to the compressed payload, which keeps its own
        // name until the stream is read: a legacy payload is installed under a .gma name already.
        string tempPath = Path.Join(dirPath, fileName + ".tmp");
        string? targetExtension = null;
        if (LzmaUtils.TryDecompressFile(filePath, tempPath))
        {
            targetExtension = VpkUtils.IsVpkFile(tempPath) ? ".vpk"
                : GmaUtils.TryReadFileTable(tempPath, out _) ? ".gma"
                : null;
        }
        if (targetExtension is null)
        {
            FileSystemUtils.Delete(tempPath);
            FileSystemUtils.Delete(filePath);
            throw new InvalidDataException($"The legacy payload {fileName} does not decompress to a VPK or GMA archive.");
        }
        FileSystemUtils.Delete(filePath);
        string targetName = FileSystemUtils.GetUniqueFileName(
            Path.GetFileNameWithoutExtension(fileName) + targetExtension, dirPath);
        File.Move(tempPath, Path.Join(dirPath, targetName));
        return targetName;
    }

    /// <summary>
    /// True when the payload the meta info points at is on disk, in the shape it describes.
    /// </summary>
    private static bool IsPayloadPresent(string dirPath, WorkshopVpkMetaInfo metaInfo)
    {
        if (metaInfo.CurrentFile is { Length: > 0 } currentFile)
        {
            // A single-file payload always carries its extension; a record without one is stale,
            // and the engine could not mount such a file either.
            string filePath = Path.Join(dirPath, currentFile);
            if (currentFile.EndsWith(".gma", StringComparison.OrdinalIgnoreCase))
            {
                return File.Exists(filePath);
            }
            // A name ending in .vpk is not proof: an earlier version recorded a Garry's Mod item's
            // GMA or its LZMA-compressed legacy payload under such a name, and no engine mounts
            // those, so the item has to download again.
            return currentFile.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)
                && VpkUtils.IsVpkFile(filePath);
        }
        if (metaInfo.CurrentDirectory is { Length: > 0 } currentDirectory)
        {
            return Directory.Exists(Path.Join(dirPath, currentDirectory));
        }
        return false;
    }

    private static void DeleteContentDirectory(string dirPath)
    {
        string contentPath = Path.Join(dirPath, ContentDirectoryName);
        try
        {
            if (Directory.Exists(contentPath))
            {
                FileSystemUtils.Delete(contentPath);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Exception occurred during deleting the content directory: {Path}", contentPath);
        }
    }

    /// <summary>
    /// Moves a directory, copying across volumes because <see cref="Directory.Move(string, string)"/>
    /// can't (the library and the SteamCMD installation usually sit on different drives).
    /// </summary>
    private static void MoveDirectory(string sourcePath, string targetPath)
    {
        try
        {
            Directory.Move(sourcePath, targetPath);
            return;
        }
        catch (IOException)
        {
        }

        Directory.CreateDirectory(targetPath);
        foreach (string file in Directory.EnumerateFiles(sourcePath, "*", SearchOption.AllDirectories))
        {
            string targetFilePath = Path.Join(targetPath, Path.GetRelativePath(sourcePath, file));
            Directory.CreateDirectory(Path.GetDirectoryName(targetFilePath)!);
            File.Move(file, targetFilePath, overwrite: true);
        }
        Directory.Delete(sourcePath, true);
    }

    protected override long? GetFileSize()
    {
        if (ContentDirectoryPath is { } contentDirectoryPath)
        {
            try
            {
                if (!Directory.Exists(contentDirectoryPath))
                {
                    return null;
                }
                long size = 0;
                foreach (string file in Directory.EnumerateFiles(contentDirectoryPath, "*", SearchOption.AllDirectories))
                {
                    size += new FileInfo(file).Length;
                }
                return size;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during WorkshopVpkAddon.GetFileSize.");
            }
            return null;
        }
        return base.GetFileSize();
    }

    protected override async Task<byte[]?> DoGetImageAsync(CancellationToken cancellationToken)
    {
        byte[]? image = null;
        var httpClient = Root.HttpClient;

        string imageCacheFilePath = GetImageCacheFilePath();
        try
        {
            if (File.Exists(imageCacheFilePath))
            {
                image = await File.ReadAllBytesAsync(imageCacheFilePath, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during reading the image cache file: {FilePath}", imageCacheFilePath);
        }
        if (image != null)
        {
            return image;
        }

        var publishedFileDetails = await GetPublishedFileDetailsAllowCacheAsync(cancellationToken).ConfigureAwait(false);
        if (publishedFileDetails != null)
        {
            string imageUrl = publishedFileDetails.PreviewUrl;
            try
            {
                if (!string.IsNullOrWhiteSpace(imageUrl))
                {
                    image = await httpClient.GetByteArrayAsync(imageUrl, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during downloading the image: {Url}", imageUrl);
            }
            if (image != null)
            {
                try
                {
                    await File.WriteAllBytesAsync(imageCacheFilePath, image).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Exception occurred during writing the image cache file: {FilePath}", imageCacheFilePath);
                }
            }
        }

        return image;
    }

    private string GetImageCacheFilePath()
    {
        return Path.Join(Root.CacheDirectoryPath, GetImageCacheFileName());
    }

    private string GetImageCacheFileName()
    {
        return $"workshop_image_{PublishedFileId.GetValueOrDefault(0)}";
    }

    protected override Task OnDestroyAsync()
    {
        var tasks = new List<Task>();

        _download?.Cancel();
        if (DownloadCheckTask is { } downloadCheckTask)
        {
            tasks.Add(downloadCheckTask);
        }

        if (CheckGmaValidityTask is { } gmaTask)
        {
            tasks.Add(gmaTask);
        }

        if (_getPublishedFileDetailsTask != null)
        {
            tasks.Add(_getPublishedFileDetailsTask);
        }

        var baseTask = base.OnDestroyAsync();
        tasks.Add(baseTask);

        return TaskUtils.WhenAllIgnoreCanceled(tasks);
    }

    protected override void OnCreateSave(AddonNodeSave save0)
    {
        base.OnCreateSave(save0);

        var save = (WorkshopVpkAddonSave)save0;
        save.PublishedFileId = PublishedFileId;
        save.IsAutoUpdate = IsAutoUpdate;
        save.RequestAutoSetName = RequestAutoSetName;
        save.RequestApplyTagsFromWorkshop = RequestApplyTagsFromWorkshop;
    }

    protected override void OnLoadSave(AddonNodeSave save0)
    {
        base.OnLoadSave(save0);

        var save = (WorkshopVpkAddonSave)save0;
        if (save.PublishedFileId.HasValue)
        {
            PublishedFileId = save.PublishedFileId;
        }
        IsAutoUpdate = save.IsAutoUpdate;
        RequestAutoSetName = save.RequestAutoSetName;
        RequestApplyTagsFromWorkshop = save.RequestApplyTagsFromWorkshop;

        // The payload shape lives in the .workshop meta file, not in the save. Read it here so
        // the node carries its payload from the start instead of after the first download check:
        // the publisher and the problem checks all dispatch on the payload shape.
        try
        {
            string dirPath = FullFilePath;
            string metaInfoPath = Path.Join(dirPath, MetaInfoFileName);
            if (File.Exists(metaInfoPath))
            {
                var metaInfo = JsonConvert.DeserializeObject<WorkshopVpkMetaInfo>(
                    File.ReadAllText(metaInfoPath), s_metaInfoJsonSettings);
                bool payloadPresent = metaInfo is not null && IsPayloadPresent(dirPath, metaInfo);
                _currentVpkFileName = payloadPresent ? metaInfo!.CurrentFile : null;
                _currentContentDirectoryName = payloadPresent ? metaInfo!.CurrentDirectory : null;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during reading meta info file at load: {Name}", Name);
        }
    }

    private Task<GetPublishedFileDetailsResult> DoGetPublishedFileDetailsAsync(CancellationToken cancellationToken)
    {
        if (!_publishedFileId.HasValue)
        {
            return Task.FromResult(new GetPublishedFileDetailsResult(null, false, GetPublishedFileDetailsResultStatus.Failed));
        }
        return PublishedFileUtils.GetPublishedFileDetailsAsync(_publishedFileId.Value, Root.Game.AppId, Root.HttpClient, cancellationToken);
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var name = e.PropertyName;
        if (name == nameof(Name))
        {
            RequestAutoSetName = false;
        }
        else if (name == nameof(FullFilePath))
        {
            NotifyChanged(nameof(VpkFilePath));
            NotifyChanged(nameof(ContentDirectoryPath));
        }
    }
}
