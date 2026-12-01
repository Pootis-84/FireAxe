using Avalonia.Threading;
using ReactiveUI;
using Serilog;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using FireAxe.Resources;
using System.Reactive.Disposables.Fluent;
using Avalonia.Input.Platform;

namespace FireAxe.ViewModels;

/// <summary>
/// Input of <see cref="MainWindowViewModel.SteamGuardCodeInteraction"/>: the Steam Guard prompt
/// together with the cancellation token of the download that asked for the code.
/// </summary>
public sealed record SteamGuardCodePromptRequest(SteamGuardCodeRequest Request, CancellationToken CancellationToken);

public sealed class MainWindowViewModel : ViewModelBase, IActivatableViewModel, ISaveable, IDisposable
{
    private class AddonRootParentSettings : IAddonRootParentSettings
    {
        private readonly MainWindowViewModel _mainWindowViewModel;

        internal AddonRootParentSettings(MainWindowViewModel mainWindowViewModel)
        {
            _mainWindowViewModel = mainWindowViewModel;
        }

        public bool IsAutoUpdateWorkshopItem => _mainWindowViewModel._appSettings.IsAutoUpdateWorkshopItem;

        public AddonConflictCheckSettings AddonConflictCheckSettings => _mainWindowViewModel._addonConflictCheckSettings;

        public SteamCmdSettings SteamCmdSettings => _mainWindowViewModel._appSettings.GetSteamCmdSettings();

        public Task<string?> RequestSteamGuardCodeAsync(SteamGuardCodeRequest request, CancellationToken cancellationToken)
        {
            return _mainWindowViewModel.RequestSteamGuardCodeAsync(request, cancellationToken);
        }
    }

    private static readonly TimeSpan CheckClipboardInterval = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan AutoRedownloadInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BackupInterval = TimeSpan.FromMinutes(1);

    private bool _disposed = false;

    private CompositeDisposable _disposables = new();
    private CompositeDisposable? _addonNodeExplorerViewModelDisposables = null;

    private bool _inited = false;

    private readonly AppSettings _appSettings;
    private readonly IAppWindowManager _windowManager;
    private readonly IDownloadService _downloadService;
    private readonly HttpClient _httpClient;
    private readonly DownloadItemListViewModel _downloadItemListViewModel;

    private AddonRoot? _addonRoot = null;
    private readonly IObservable<bool> _addonRootNotNullObservable;

    private bool _isOpeningDirectory = false;
    private readonly ObservableAsPropertyHelper<bool> _isEmptyDirectory; 

    private readonly AddonRootParentSettings _addonRootParentSettings;
    private AddonConflictCheckSettings _addonConflictCheckSettings = AddonConflictCheckSettings.Default;

    private DateTime? _lastPushDateTime = null;

    private AddonNodeExplorerViewModel? _addonNodeExplorerViewModel = null;

    private readonly ObservableAsPropertyHelper<string> _titleExtraInfo;

    private readonly ObservableAsPropertyHelper<bool> _hasSelection;

    private bool _isCheckingUpdate = false;
    private object? _checkUpdateActivity = null;
    private CancellationTokenSource? _checkUpdateCts = null;

    private IDisposable _checkClipboardTimer;
    private bool _isCheckingClipboard = false;
    private string? _lastClipboardText = null;

    private IDisposable _autoRedownloadTimer;

    private IDisposable _backupTimer;

    public MainWindowViewModel(AppSettings appSettings, IAppWindowManager windowManager, IDownloadService downloadService, HttpClient httpClient, DownloadItemListViewModel downloadItemListViewModel)
    {
        ArgumentNullException.ThrowIfNull(appSettings);
        ArgumentNullException.ThrowIfNull(windowManager);
        ArgumentNullException.ThrowIfNull(downloadService);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(downloadItemListViewModel);
        _appSettings = appSettings;
        _windowManager = windowManager;
        _downloadService = downloadService;
        _httpClient = httpClient;
        _downloadItemListViewModel = downloadItemListViewModel;

        _addonRootNotNullObservable = this.WhenAnyValue(x => x.AddonRoot).Select(root => root != null);

        _isEmptyDirectory = this.WhenAnyValue(x => x.AddonRoot, x => x.IsOpeningDirectory, (addonRoot, isOpeningDirectory) => addonRoot is null && !isOpeningDirectory)
            .ToProperty(this, nameof(IsEmptyDirectory));

        _addonRootParentSettings = new(this);

        _titleExtraInfo = this.WhenAnyValue(x => x.AddonRoot)
            .Select((addonRoot) =>
            {
                if (addonRoot == null)
                {
                    return "";
                }
                return " - " + addonRoot.DirectoryPath;
            })
            .ToProperty(this, nameof(TitleExtraInfo));

        _hasSelection =
            this.WhenAnyValue(x => x.AddonNodeExplorerViewModel, x => x.AddonNodeExplorerViewModel!.HasSelection, (viewModel, _) => viewModel?.HasSelection ?? false)
            .ToProperty(this, nameof(HasSelection));

        OpenDirectoryCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            // A library belongs to exactly one game, and every node path, workshop id and push
            // target is interpreted against it. The game is the one picked in the Game menu.
            var game = CurrentGame;
            var path = await ChooseOpenDirectoryInteraction.Handle(game);
            if (path == null)
            {
                return;
            }
            if (GamePathUtils.TryGetManagedGame(path) is { } managedGame)
            {
                await ShowDontOpenGameAddonsDirectoryInteraction.Handle(managedGame);
                return;
            }
            await OpenDirectoryAsync(path, game);
        });
        CloseDirectoryCommand = ReactiveCommand.Create(CloseDirectory, _addonRootNotNullObservable);
        ImportCommand = ReactiveCommand.CreateFromTask(ImportAsync, _addonRootNotNullObservable);
        ImportAddonRootFileCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var filePath = await ChooseAddonRootFileToImportInteraction.Handle(Unit.Default);
            if (filePath is null)
            {
                return;
            }

            var explorerViewModel = AddonNodeExplorerViewModel;
            if (explorerViewModel is null)
            {
                return;
            }
            var addonRoot = explorerViewModel.AddonRoot;
            using var blockAutoCheck = addonRoot.BlockAutoCheck();

            IEnumerable<AddonNodeSave> nodeSaves;
            try
            {
                nodeSaves = AddonRoot.Deserialize(File.ReadAllText(filePath)).Nodes;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception ocurred during importing .addonroot file: {FilePath}", filePath);
                await ShowExceptionInteraction.Handle(ex);
                return;
            }

            var importedGroup = AddonNode.Create<AddonGroup>(addonRoot, explorerViewModel.CurrentGroup);
            importedGroup.Name = importedGroup.Parent.GetUniqueChildName(Texts.ImportedGroup);
            explorerViewModel.SelectNode(importedGroup);
            foreach (var nodeSave in nodeSaves)
            {
                AddonNode.LoadSave(nodeSave, addonRoot, importedGroup);
            }
            addonRoot.Check();
        }, _addonRootNotNullObservable);

        OpenSettingsWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenSettingsWindow());
        OpenGameManagementWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenGameManagementWindow());
        OpenProblemListWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenProblemListWindow(), _addonRootNotNullObservable);
        OpenDownloadListWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenDownloadListWindow());
        OpenTagManagerWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenTagManagerWindow(), _addonRootNotNullObservable);
        OpenAddonConflictListWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenAddonConflictListWindow(), _addonRootNotNullObservable);
        OpenReplacementOverviewWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenReplacementOverviewWindow(),
            this.WhenAnyValue(x => x.AddonRoot)
                .Select(root => root?.Game.HasReplacementSlots == true));
        OpenWorkshopVpkFinderWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenWorkshopVpkFinderWindow());
        OpenFileCleanerWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenFileCleanerWindow(), _addonRootNotNullObservable);
        OpenAddonNameAutoSetterWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenAddonNameAutoSetterWindow(), _addonRootNotNullObservable);
        OpenFileNameFixerWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenFileNameFixerWindow(), _addonRootNotNullObservable);

        PushCommand = ReactiveCommand.CreateFromTask(PushAsync, _addonRootNotNullObservable);
        CheckCommand = ReactiveCommand.Create(Check, _addonRootNotNullObservable);
        ClearCachesCommand = ReactiveCommand.Create(ClearCaches, _addonRootNotNullObservable);
        RandomlySelectCommand = 
            ReactiveCommand.CreateFromTask(async () => await ShowItemsRandomSelectedInteraction.Handle(RandomlySelect()), _addonRootNotNullObservable);
        RandomlySelectForSelectedItemsCommand = 
            ReactiveCommand.CreateFromTask(async () => await ShowItemsRandomSelectedInteraction.Handle(RandomlySelect(true)), this.WhenAnyValue(x => x.HasSelection));
        DeleteRedundantVpkFilesCommand = ReactiveCommand.CreateFromTask(() => DeleteRedundantVpkFilesAsync(), _addonRootNotNullObservable);
        DeleteRedundantVpkFilesForSelectedItemsCommand = ReactiveCommand.CreateFromTask(() => DeleteRedundantVpkFilesAsync(true), this.WhenAnyValue(x => x.HasSelection));
        ExportSelectedItemsAsAddonRootFile = ReactiveCommand.CreateFromTask(async () =>
        {
            var filePath = await SaveAddonRootFileInteraction.Handle(Unit.Default);
            if (filePath is null)
            {
                return;
            }

            try
            {
                var explorerViewModel = AddonNodeExplorerViewModel;
                if (explorerViewModel is null)
                {
                    return;
                }

                var save = new AddonRootSave
                {
                    Nodes = [.. explorerViewModel.SelectedNodes.Select(node => node.CreateSave())]
                };
                await Task.Run(() => File.WriteAllText(filePath, AddonRoot.Serialize(save)));

                await ShowSaveAddonRootFileSuccessInteraction.Handle(filePath);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during exporting .addonroot file: {FilePath}", filePath);
                await ShowExceptionInteraction.Handle(ex);
                return;
            }
        }, this.WhenAnyValue(x => x.HasSelection));
        DeleteAddonsWithMissingFilesCommand = ReactiveCommand.CreateFromTask(() => DeleteAddonsWithMissingFilesAsync(), _addonRootNotNullObservable);
        DeleteAddonsWithMissingFilesForSelectedItemsCommand = ReactiveCommand.CreateFromTask(() => DeleteAddonsWithMissingFilesAsync(true), this.WhenAnyValue(x => x.HasSelection));

        OpenAboutWindowCommand = ReactiveCommand.Create(() => _windowManager.OpenAboutWindow());
        CheckUpdateCommand = ReactiveCommand.Create(() => CheckUpdate(false));
        RunGameCommand = ReactiveCommand.CreateFromTask(RunGameAsync, _addonRootNotNullObservable);

        // The game path of the open library follows both the settings and the library's game, so
        // switching the game picks up the path configured for that game.
        this.WhenAnyValue(x => x.AddonRoot)
            .Select(addonRoot => addonRoot is null
                ? Observable.Empty<(AddonRoot Root, SourceGame Game)>()
                : _appSettings.WhenAnyValue(x => x.GamePath, x => x.GamePaths)
                    .CombineLatest(addonRoot.WhenAnyValue(x => x.Game), (_, game) => (Root: addonRoot, Game: game)))
            .Switch()
            .Subscribe(pair => pair.Root.GamePath = _appSettings.GetGamePath(pair.Game))
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.AddonRoot)
            .Select(addonRoot => addonRoot is null
                ? Observable.Return(false)
                : addonRoot.WhenAnyValue(x => x.Game).Select(game => game.IsHalfLife2Family))
            .Switch()
            .CombineLatest(_appSettings.WhenAnyValue(x => x.IgnoreHalfLife2FilesForAddonConflicts),
                (isHalfLife2Family, ignoreHalfLife2) => (IsHalfLife2Family: isHalfLife2Family, IgnoreHalfLife2: ignoreHalfLife2))
            .Subscribe(args =>
            {
                _addonConflictCheckSettings = new()
                {
                    // The Half-Life 2 asset list only describes Half-Life 2's own files, so it is
                    // only meaningful for a Half-Life 2 family library.
                    IgnoringFileSet = new AddonConflictIgnoringFileSet([], [
                        () => _appSettings.WaitCustomAddonConflictIgnoringFiles(),
                        () => args.IgnoreHalfLife2 && args.IsHalfLife2Family ? CommonAddonConflictIgnoringFiles.HalfLife2 : null
                    ])
                };
            })
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.AddonNodeExplorerViewModel)
            .Subscribe(explorerViewModel =>
            {
                if (_addonNodeExplorerViewModelDisposables != null)
                {
                    _addonNodeExplorerViewModelDisposables.Dispose();
                    _addonNodeExplorerViewModelDisposables = null;
                }
                if (explorerViewModel == null)
                {
                    return;
                }
                _addonNodeExplorerViewModelDisposables = new();
                var disposables = _addonNodeExplorerViewModelDisposables;
                explorerViewModel.DisposeWith(disposables);
                explorerViewModel.SortMethod = _appSettings.AddonNodeSortMethod;
                explorerViewModel.IsAscendingOrder = _appSettings.IsAddonNodeAscendingOrder;
                explorerViewModel.IsGroupFirstEnabled = _appSettings.IsAddonGroupFirstEnabled;
                explorerViewModel.ListItemViewKind = _appSettings.AddonNodeListItemViewKind;
                explorerViewModel.WhenAnyValue(x => x.SortMethod)
                    .BindTo(_appSettings, x => x.AddonNodeSortMethod)
                    .DisposeWith(disposables);
                explorerViewModel.WhenAnyValue(x => x.IsAscendingOrder)
                    .BindTo(_appSettings, x => x.IsAddonNodeAscendingOrder)
                    .DisposeWith(disposables);
                explorerViewModel.WhenAnyValue(x => x.IsGroupFirstEnabled)
                    .BindTo(_appSettings, x => x.IsAddonGroupFirstEnabled)
                    .DisposeWith(disposables);
                explorerViewModel.WhenAnyValue(x => x.ListItemViewKind)
                    .BindTo(_appSettings, x => x.AddonNodeListItemViewKind)
                    .DisposeWith(disposables);
                _appSettings.WhenAnyValue(x => x.AddonNodeSortMethod)
                    .BindTo(explorerViewModel, x => x.SortMethod)
                    .DisposeWith(disposables);
                _appSettings.WhenAnyValue(x => x.IsAddonNodeAscendingOrder)
                    .BindTo(explorerViewModel, x => x.IsAscendingOrder)
                    .DisposeWith(disposables);
                _appSettings.WhenAnyValue(x => x.IsAddonGroupFirstEnabled)
                    .BindTo(explorerViewModel, x => x.IsGroupFirstEnabled)
                    .DisposeWith(disposables);
                _appSettings.WhenAnyValue(x => x.AddonNodeListItemViewKind)
                    .BindTo(explorerViewModel, x => x.ListItemViewKind)
                    .DisposeWith(disposables);
            });

        this.WhenAnyValue(x => x.AddonRoot)
            .Select(addonRoot => addonRoot is null
                ? Observable.Return<SourceGame?>(null)
                : addonRoot.WhenAnyValue(x => x.Game).Select(game => (SourceGame?)game))
            .Switch()
            .Subscribe(_ =>
            {
                RefreshGameMenuEntries();
            });

        this.WhenAnyValue(x => x.AddonRoot)
            .Subscribe(_ => LastPushDateTime = null);

        _appSettings.WhenAnyValue(x => x.GameLibraryDirectories, x => x.CustomGames)
            .Subscribe(_ => RefreshGameMenuEntries())
            .DisposeWith(_disposables);

        this.WhenActivated((CompositeDisposable disposables) =>
        {
            
        });

        _checkClipboardTimer = DispatcherTimer.Run(() =>
        {
            CheckClipboard();
            return true;
        }, CheckClipboardInterval);

        _autoRedownloadTimer = DispatcherTimer.Run(() =>
        {
            AutoRedownload();
            return true;
        }, AutoRedownloadInterval);

        _backupTimer = DispatcherTimer.Run(() =>
        {
            BackUpIfNeed();
            return true;
        }, BackupInterval);
        this.WhenAnyValue(x => x.AddonRoot)
            .Subscribe(_ => BackUpIfNeed());

        MessageBus.Current.Listen<AddonNodeJumpMessage>()
            .Subscribe(msg =>
            {
                var explorerViewModel = AddonNodeExplorerViewModel;
                if (explorerViewModel is null)
                {
                    return;
                }

                explorerViewModel.GotoNode(msg.Target);
                _windowManager.MainWindow?.Activate();
            })
            .DisposeWith(_disposables);
    }

    public event Action? ShowCheckingUpdateWindow = null;

    public event Action? CloseCheckingUpdateWindow = null;

    public ViewModelActivator Activator { get; } = new();

    public AppSettings AppSettings => _appSettings; 

    public bool RequestSave
    {
        get
        {
            if (_addonRoot == null)
            {
                return false;
            }
            return _addonRoot.RequestSave;
        }
        set
        {
            if (_addonRoot != null)
            {
                _addonRoot.RequestSave = value;
            }
        }
    }

    public AddonRoot? AddonRoot
    {
        get => _addonRoot;
        private set
        {
            if (value == _addonRoot)
            {
                return;
            }

            if (_addonRoot != null)
            {
                _addonRoot.Save();

                DisposeAddonRoot();
            }

            _addonRoot = value;

            AddonNodeExplorerViewModel = null;
            
            if (_addonRoot is not null)
            {
                using var blockAutoCheck = _addonRoot.BlockAutoCheck();

                _addonRoot.NewDownloadItem += OnAddonRootNewDownloadItem;
                _addonRoot.Pushed += OnAddonRootPushed;
                _addonRoot.ParentSettings = _addonRootParentSettings;
                _addonRoot.TaskScheduler = TaskScheduler.FromCurrentSynchronizationContext();
                _addonRoot.DownloadService = _downloadService;
                _addonRoot.HttpClient = _httpClient;

                try
                {
                    _addonRoot.LoadFile();
                }
                catch (AddonRootDeserializationException)
                {
                    DisposeAddonRoot();
                    this.RaisePropertyChanged();
                    throw;
                }

                _addonRoot.Check();

                AddonNodeExplorerViewModel = new(_addonRoot);
            }

            this.RaisePropertyChanged();

            void DisposeAddonRoot()
            {
                _addonRoot.NewDownloadItem -= OnAddonRootNewDownloadItem;
                _addonRoot.Pushed -= OnAddonRootPushed;
                _addonRoot.DisposeAsync().AsTask(); // TODO
                _addonRoot = null;
            }
        }
    }

    public bool IsOpeningDirectory
    {
        get => _isOpeningDirectory;
        private set => this.RaiseAndSetIfChanged(ref _isOpeningDirectory, value);
    }

    public bool IsEmptyDirectory => _isEmptyDirectory.Value;

    public AddonNodeExplorerViewModel? AddonNodeExplorerViewModel
    {
        get => _addonNodeExplorerViewModel;
        private set => this.RaiseAndSetIfChanged(ref _addonNodeExplorerViewModel, value);
    }

    public string TitleExtraInfo => _titleExtraInfo.Value;

    public bool HasSelection => _hasSelection.Value;

    public DateTime? LastPushDateTime
    {
        get => _lastPushDateTime;
        private set => this.RaiseAndSetIfChanged(ref _lastPushDateTime, value);
    }

    public ReactiveCommand<Unit, Unit> OpenDirectoryCommand { get; }

    public ReactiveCommand<Unit, Unit> CloseDirectoryCommand { get; }

    public ReactiveCommand<Unit, Unit> ImportCommand { get; }

    public ReactiveCommand<Unit, Unit> ImportAddonRootFileCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenSettingsWindowCommand { get; }

    /// <summary>
    /// Opens the window that manages the library's game: which game it is, where it is installed
    /// and how it is launched.
    /// </summary>
    public ReactiveCommand<Unit, Unit> OpenGameManagementWindowCommand { get; }

    /// <summary>
    /// The games listed in the Game menu: every game that has a library directory, so the menu is
    /// exactly the set of games the user configured.
    /// </summary>
    public IReadOnlyList<GameMenuEntryViewModel> GameMenuEntries => _gameMenuEntries;

    /// <summary>Raised when the Game menu has to be rebuilt (games or current game changed).</summary>
    public event Action<MainWindowViewModel>? GameMenuEntriesChanged = null;

    /// <summary>
    /// The game the next library is created for and the one the Game menu marks as current: the
    /// open library's game, or the last one picked when no library is open.
    /// </summary>
    public SourceGame CurrentGame => _addonRoot?.Game ?? SourceGame.GetOrFallback(_appSettings.LastGameId);

    private IReadOnlyList<GameMenuEntryViewModel> _gameMenuEntries = [];

    private void RefreshGameMenuEntries()
    {
        var current = CurrentGame;
        _gameMenuEntries = [.. SourceGame.All
            .Where(game => _appSettings.GetLibraryDirectory(game).Length > 0)
            .Select(game => new GameMenuEntryViewModel(game, game == current, game => _ = SelectGameAsync(game)))];
        this.RaisePropertyChanged(nameof(GameMenuEntries));
        this.RaisePropertyChanged(nameof(CurrentGame));
        GameMenuEntriesChanged?.Invoke(this);
    }

    public ReactiveCommand<Unit, Unit> OpenDownloadListWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenProblemListWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenTagManagerWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenAddonConflictListWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenReplacementOverviewWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenWorkshopVpkFinderWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenFileCleanerWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenAddonNameAutoSetterWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenFileNameFixerWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> PushCommand { get; } 

    public ReactiveCommand<Unit, Unit> CheckCommand { get; }

    public ReactiveCommand<Unit, Unit> ClearCachesCommand { get; } 

    public ReactiveCommand<Unit, Unit> RandomlySelectCommand { get; }

    public ReactiveCommand<Unit, Unit> RandomlySelectForSelectedItemsCommand { get; }

    public ReactiveCommand<Unit, Unit> DeleteRedundantVpkFilesCommand { get; }

    public ReactiveCommand<Unit, Unit> DeleteRedundantVpkFilesForSelectedItemsCommand { get; }

    public ReactiveCommand<Unit, Unit> ExportSelectedItemsAsAddonRootFile { get; }

    public ReactiveCommand<Unit, Unit> DeleteAddonsWithMissingFilesCommand { get; }

    public ReactiveCommand<Unit, Unit> DeleteAddonsWithMissingFilesForSelectedItemsCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenAboutWindowCommand { get; }

    public ReactiveCommand<Unit, Unit> CheckUpdateCommand { get; }

    public ReactiveCommand<Unit, Unit> RunGameCommand { get; }

    public Interaction<Exception, Unit> ShowExceptionInteraction { get; } = new();

    /// <summary>Picks the addon directory of the game the user already chose.</summary>
    public Interaction<SourceGame, string?> ChooseOpenDirectoryInteraction { get; } = new();

    /// <summary>Picks a directory; the input is the dialog title, so any window can ask.</summary>
    public Interaction<string, string?> ChooseDirectoryInteraction { get; } = new();

    public Interaction<Unit, string?> ChooseAddonRootFileToImportInteraction { get; } = new();

    public Interaction<Unit, string?> SaveAddonRootFileInteraction { get; } = new();

    public Interaction<AddonRootDeserializationException, Unit> ShowAddonRootDeserializationExceptionInteraction { get; } = new();

    public Interaction<AddonRoot.ImportResult, Unit> ShowImportResultInteraction { get; } = new();

    public Interaction<Exception, Unit> ShowImportErrorInteraction { get; } = new();

    public Interaction<Unit, Unit> ShowPushSuccessInteraction { get; } = new();

    public Interaction<Exception, Unit> ShowPushErrorInteraction { get; } = new();

    public Interaction<string, Unit> ShowInvalidGamePathInteraction { get; } = new();

    public Interaction<Unit, Unit> ShowCheckUpdateFailedInteraction { get; } = new();

    public Interaction<string, UpdateRequestReply> ShowUpdateRequestInteraction { get; } = new();

    public Interaction<Unit, Unit> ShowCurrentVersionLatestInteraction { get; } = new();

    public Interaction<SourceGame, Unit> ShowDontOpenGameAddonsDirectoryInteraction { get; } = new();

    /// <summary>
    /// Confirms opening a directory that already belongs to another game. The input is the
    /// message naming that game.
    /// </summary>
    public Interaction<string, bool> ConfirmLibraryGameMismatchInteraction { get; } = new();

    /// <summary>Reports a game whose bound library directory no longer exists.</summary>
    public Interaction<string, Unit> ShowLibraryDirectoryMissingInteraction { get; } = new();

    public Interaction<string, bool> ShowAutoDetectWorkshopItemLinkDialogInteraction { get; } = new();

    public Interaction<string, Unit> ShowWorkshopCollectionLinkDetectedInteraction { get; } = new();

    public Interaction<string, Unit> ShowRunGameFailedInteraction { get; } = new();

    public Interaction<Unit, bool> ShowCannotReadLaunchOptionsInteraction { get; } = new();

    public Interaction<string, bool> ConfirmOpenHigherVersionFileInteraction { get; } = new();

    public Interaction<WorkshopVpkAddon.DeleteRedundantVpkFilesReport, bool> ConfirmDeleteRedundantVpkFilesInteraction { get; } = new();

    /// <summary>
    /// Asks the user for the code Steam Guard demands while SteamCMD logs in. Null cancels the
    /// download. The input carries the download's cancellation token so the prompt is skipped or
    /// closed when the download is cancelled.
    /// </summary>
    public Interaction<SteamGuardCodePromptRequest, string?> SteamGuardCodeInteraction { get; } = new();

    public Interaction<WorkshopVpkAddon.DeleteRedundantVpkFilesReport, Unit> ShowDeleteRedundantVpkFilesSuccessInteraction { get; } = new();

    public Interaction<string, Unit> ShowSaveAddonRootFileSuccessInteraction { get; } = new();

    public Interaction<int, Unit> ShowItemsRandomSelectedInteraction { get; } = new();

    public Interaction<int, bool> ConfirmDeleteAddonsWithMissingFilesInteraction { get; } = new();

    public Interaction<Unit, Unit> ShowAddonsWithMissingFilesNotFoundInteraction { get; } = new();

    public async void InitIfNot()
    {
        if (_inited)
        {
            return;
        }
        _inited = true;

        if (_appSettings.IsAutoCheckUpdateEnabled)
        {
            CheckUpdate(true);
        }

        // Reopen the library of the game picked last. A build before per-game libraries only
        // recorded one directory, so that value is migrated into the game it belongs to.
        var legacyDirectory = _appSettings.LastOpenDirectory;
        if (legacyDirectory != null)
        {
            _appSettings.LastOpenDirectory = null;
            if (Directory.Exists(legacyDirectory))
            {
                var save = AddonRoot.LoadFileFromDirectory(legacyDirectory);
                var legacyGame = SourceGame.GetOrFallback(save?.GameId);
                _appSettings.SetLibraryDirectory(legacyGame, legacyDirectory);
                _appSettings.LastGameId = legacyGame.Id;
            }
            _appSettings.Save();
        }

        var lastGame = SourceGame.TryGet(_appSettings.LastGameId);
        if (lastGame is not null && _appSettings.GetLibraryDirectory(lastGame) is { Length: > 0 } directory
            && Directory.Exists(directory))
        {
            await OpenDirectoryAsync(directory, lastGame);
        }
    }

    /// <summary>
    /// Opens a library directory. <paramref name="game"/> is the game the user picked first;
    /// null means the caller has none (the startup reopen), so it is read from the save file or
    /// asked for.
    /// </summary>
    public async Task OpenDirectoryAsync(string dirPath, SourceGame? game = null)
    {
        ArgumentNullException.ThrowIfNull(dirPath);

        if (IsOpeningDirectory)
        {
            return;
        }

        IsOpeningDirectory = true;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (GamePathUtils.TryGetManagedGame(dirPath) is not null)
                {
                    return;
                }

                string versionFilePath = Path.Join(dirPath, AddonRoot.VersionFileName);
                if (File.Exists(versionFilePath))
                {
                    if (Version.TryParse(File.ReadAllText(versionFilePath), out var version))
                    {
                        if (version > AppGlobal.Version)
                        {
                            if (!(await ConfirmOpenHigherVersionFileInteraction.Handle($"{dirPath} v{version.ToString(3)}")))
                            {
                                return;
                            }
                        }
                    }
                }

                // A library belongs to one game, recorded in its save file. When the user already
                // picked one, a library that belongs to another game is opened as that game after
                // confirmation, because the addons on disk are that game's addons.
                var existingSave = AddonRoot.LoadFileFromDirectory(dirPath);
                if (existingSave is not null)
                {
                    var savedGame = SourceGame.GetOrFallback(existingSave.GameId);
                    if (game is null)
                    {
                        game = savedGame;
                    }
                    else if (game != savedGame)
                    {
                        if (!await ConfirmLibraryGameMismatchInteraction.Handle(
                            Texts.ConfirmLibraryGameMismatchMessage.FormatNoThrow(savedGame.DisplayName)))
                        {
                            return;
                        }
                        game = savedGame;
                    }
                }
                else if (game is null)
                {
                    // A brand-new library belongs to the game picked in the Game menu.
                    game = CurrentGame;
                }

                var addonRoot = new AddonRoot();
                addonRoot.Game = game;
                addonRoot.DirectoryPath = dirPath;
                AddonRoot = addonRoot;

                // The game now owns this directory: selecting it in the Game menu reopens it.
                _appSettings.LastGameId = game.Id;
                _appSettings.SetLibraryDirectory(game, dirPath);
            }, DispatcherPriority.Default);
        }
        catch (AddonRootDeserializationException ex)
        {
            Log.Error(ex, "Exception occurred during the deserialization of the AddonRoot. Directory Path: {DirectoryPath}", dirPath);
            await ShowAddonRootDeserializationExceptionInteraction.Handle(ex);
        }
        finally
        {
            IsOpeningDirectory = false;
        }
    }

    public void CloseDirectory()
    {
        AddonRoot = null;
    }

    /// <summary>
    /// Switches to a game from the Game menu: opens the library directory bound to that game.
    /// A game without a bound directory is a no-op; the user binds one in the management window.
    /// </summary>
    public async Task SelectGameAsync(SourceGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        string directory = _appSettings.GetLibraryDirectory(game);
        if (directory.Length == 0)
        {
            return;
        }
        if (_addonRoot is { } addonRoot && addonRoot.Game == game
            && string.Equals(addonRoot.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar),
                directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!Directory.Exists(directory))
        {
            await ShowLibraryDirectoryMissingInteraction.Handle(directory);
            return;
        }
        await OpenDirectoryAsync(directory, game);
    }

    public void Save()
    {
        if (_addonRoot != null)
        {
            _addonRoot.Save();
        }
    }

    private async Task ImportAsync()
    {
        if (_addonRoot is null)
        {
            return;
        }

        using var blockAutoCheck = _addonRoot.BlockAutoCheck();
        AddonRoot.ImportResult result;
        try
        {
            result = _addonRoot.Import();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during the import of the AddonRoot.");
            await ShowImportErrorInteraction.Handle(ex);
            return;
        }
        _addonRoot.Check();
        await ShowImportResultInteraction.Handle(result);
    }

    private async Task PushAsync()
    {
        if (_addonRoot == null)
        {
            return;
        }
        
        _addonRoot.Check();
        try
        {
            _addonRoot.Push();
        }
        catch (InvalidGamePathException)
        {
            await ShowInvalidGamePathInteraction.Handle(_addonRoot.GamePath);
            return;
        }
        catch (AddonPublishException ex)
        {
            Log.Error(ex, "Exception occurred during the push of the AddonRoot.");
            await ShowPushErrorInteraction.Handle(
                new InvalidOperationException($"{Texts.PushLinkFailedMessage}\n{string.Join('\n', ex.Failures)}", ex));
            return;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during the push of the AddonRoot.");
            await ShowPushErrorInteraction.Handle(ex);
            return;
        }
        await ShowPushSuccessInteraction.Handle(Unit.Default);
    }

    private async Task RunGameAsync()
    {
        if (_addonRoot is null)
        {
            return;
        }

        var game = _addonRoot.Game;
        var gamePath = _addonRoot.GamePath;
        if (gamePath.Length == 0 || !GamePathUtils.CheckValidity(game, gamePath))
        {
            await ShowInvalidGamePathInteraction.Handle(gamePath);
            return;
        }

        string? launchOptions;
        var customLaunchOptions = _appSettings.GetCustomLaunchOptions(game);
        if (customLaunchOptions.Length > 0)
        {
            launchOptions = customLaunchOptions;
        }
        else
        {
            launchOptions = SteamUtils.TryGetLaunchOptions(game.AppId);
            if (launchOptions is null)
            {
                // The steam launch options couldn't be read; let the user decide instead of refusing.
                bool confirm = await ShowCannotReadLaunchOptionsInteraction.Handle(Unit.Default);
                if (!confirm)
                {
                    return;
                }
                launchOptions = "";
            }
        }

        var errorMessage = Utils.RunGame(game, gamePath, launchOptions);
        if (errorMessage is not null)
        {
            await ShowRunGameFailedInteraction.Handle(errorMessage);
        }
    }

    public void Check()
    {
        AddonRoot?.Check();
    }

    public void ClearCaches()
    {
        if (_addonRoot != null)
        {
            foreach (var addonNode in _addonRoot.GetDescendants())
            {
                addonNode.ClearCaches();
            }
        }
    }

    public int RandomlySelect(bool forSelectedItems = false)
    {
        IEnumerable<AddonGroup>? targets = forSelectedItems ?
            AddonNodeExplorerViewModel?.SelectedNodes.SelectMany(node => node.GetSelfAndDescendants()).OfType<AddonGroup>() :
            AddonRoot?.GetDescendants().OfType<AddonGroup>();
        if (targets is null)
        {
            return 0;
        }
        int count = 0;
        foreach (var group in targets)
        {
            if (group.EnableOneChildRandomlyIfSingleRandom())
            {
                count++;
            }
        }
        return count;
    }

    public async void CheckUpdate(bool silenced)
    {
        if (!silenced)
        {
            ShowCheckingUpdateWindow?.Invoke();
        }
        if (_isCheckingUpdate)
        {
            return;
        }

        _isCheckingUpdate = true;
        var activity = new object();
        _checkUpdateActivity = activity;
        _checkUpdateCts = new();
        string? latestVersion = null;
        try
        {
            latestVersion = await AppGlobal.GetLatestVersionAsync(_appSettings.UpdateCheckRepository, _httpClient, _checkUpdateCts.Token);
        }
        catch (OperationCanceledException) { }
        if (activity == _checkUpdateActivity)
        {
            _isCheckingUpdate = false;
            _checkUpdateActivity = null;
            _checkUpdateCts.Dispose();
            _checkUpdateCts = null;
        }

        CloseCheckingUpdateWindow?.Invoke();
        if (silenced)
        {
            if (latestVersion == null)
            {
                return;
            }
            if (latestVersion == _appSettings.SuppressedUpdateRequestVersion)
            {
                return;
            }
            if (latestVersion == AppGlobal.VersionString)
            {
                return;
            }
        }

        if (latestVersion == null)
        {
            await ShowCheckUpdateFailedInteraction.Handle(Unit.Default);
        }
        else if (latestVersion == AppGlobal.VersionString)
        {
            await ShowCurrentVersionLatestInteraction.Handle(Unit.Default);
        }
        else
        {
            var reply = await ShowUpdateRequestInteraction.Handle(latestVersion);
            if (reply == UpdateRequestReply.GoToDownload)
            {
                Utils.OpenWebsite(AppGlobal.GetGithubReleasesUrl(_appSettings.UpdateCheckRepository));
            }
            else if (reply == UpdateRequestReply.Ignore)
            {
                _appSettings.SuppressedUpdateRequestVersion = latestVersion;
            }
        }
    }

    public void CancelCheckUpdate()
    {
        if (!_isCheckingUpdate)
        {
            return;
        }

        _isCheckingUpdate = false;
        _checkUpdateActivity = null;
        _checkUpdateCts!.Cancel();
        _checkUpdateCts!.Dispose();
        _checkUpdateCts = null;
    }

    public async void CheckClipboard()
    {
        if (_isCheckingClipboard)
        {
            return;
        }
        _isCheckingClipboard = true;

        async Task Check()
        {
            string? clipboardText = await GetClipboardText();
            if (_disposed)
            {
                return;
            }
            if (clipboardText == _lastClipboardText)
            {
                return;
            }
            _lastClipboardText = clipboardText;

            var explorerViewModel = AddonNodeExplorerViewModel;

            if (explorerViewModel != null && _appSettings.IsAutoDetectWorkshopItemLinkInClipboard)
            {
                if (clipboardText != null)
                {
                    if (PublishedFileUtils.TryParsePublishedFileIdLink(clipboardText, out var id))
                    {
                        // A collection link can't be added as a single addon, so tell the user
                        // how to import it instead of creating an addon that would fail to download.
                        bool? isCollection = null;
                        try
                        {
                            isCollection = await WorkshopCollectionUtils.IsWorkshopCollectionAsync(id, _httpClient, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Exception occurred during checking whether the published file is a collection.");
                        }
                        if (isCollection == true)
                        {
                            await ShowWorkshopCollectionLinkDetectedInteraction.Handle(clipboardText);
                            return;
                        }

                        bool confirm = await ShowAutoDetectWorkshopItemLinkDialogInteraction.Handle(clipboardText);
                        if (confirm)
                        {
                            var addon = explorerViewModel.NewWorkshopAddon();
                            addon.PublishedFileId = id;
                        }
                    }
                }
            }
        }
        async Task<string?> GetClipboardText()
        {
            var clipboard = _windowManager.MainWindow?.Clipboard;
            if (clipboard == null)
            {
                return null;
            }
            try
            {
                return await clipboard.TryGetTextAsync();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during opening clipboard");
            }
            return null;
        }
        await Check();

        _isCheckingClipboard = false;
    }

    public void AutoRedownload()
    {
        if (_addonRoot == null)
        {
            return;
        }
        if (!_appSettings.IsAutoRedownload)
        {
            return;
        }

        foreach (var addonNode in _addonRoot.GetDescendants())
        {
            if (addonNode is WorkshopVpkAddon workshopVpkAddon)
            {
                if (!workshopVpkAddon.HasContent)
                {
                    workshopVpkAddon.Check();
                }
            }
        }
    }

    /// <summary>
    /// Shows the Steam Guard prompt of a SteamCMD download. The download runs on a background
    /// thread, so the dialog is opened on the UI thread.
    /// </summary>
    internal Task<string?> RequestSteamGuardCodeAsync(SteamGuardCodeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<string?>(cancellationToken);
        }

        var completionSource = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            // The download may have been cancelled while this request waited in the dispatcher
            // queue; do not open a prompt nobody is waiting for anymore.
            if (cancellationToken.IsCancellationRequested)
            {
                completionSource.TrySetCanceled(cancellationToken);
                return;
            }
            try
            {
                completionSource.TrySetResult(await SteamGuardCodeInteraction.Handle(
                    new SteamGuardCodePromptRequest(request, cancellationToken)));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completionSource.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                completionSource.TrySetException(ex);
            }
        });
        return completionSource.Task.WaitAsync(cancellationToken);
    }

    public void BackUpIfNeed()
    {
        if (!_appSettings.IsFileBackupEnabled)
        {
            return;
        }
        AddonRoot?.BackUpIfNeed(_appSettings.MaxRetainedBackupFileCount, _appSettings.FileBackupIntervalMinutes);
    }

    public void DummyCrash()
    {
        throw new Exception("dummy crash");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _disposables.Dispose();
        _addonNodeExplorerViewModelDisposables?.Dispose();
        AddonRoot = null;
        _checkClipboardTimer.Dispose();
        _autoRedownloadTimer.Dispose();
        _backupTimer.Dispose();
    }

    private async Task DeleteRedundantVpkFilesAsync(bool selectedItems = false)
    {
        var addonRoot = AddonRoot;
        if (addonRoot is null)
        {
            return;
        }

        IEnumerable<AddonNode>? targetAddons = selectedItems ?
            AddonNodeExplorerViewModel?.SelectedNodes?.SelectMany(addon => addon.GetSelfAndDescendants()) :
            addonRoot.GetDescendants();
        if (targetAddons is null)
        {
            return;
        }

        try
        {
            var report = WorkshopVpkAddon.DeleteRedundantVpkFilesReport.Combine(
                targetAddons.OfType<WorkshopVpkAddon>().Select(addon => addon.RequestDeleteRedundantVpkFiles()));
            bool confirm = await ConfirmDeleteRedundantVpkFilesInteraction.Handle(report);
            if (!confirm)
            {
                return;
            }
            report.Execute();
            await ShowDeleteRedundantVpkFilesSuccessInteraction.Handle(report);
        }
        catch (Exception ex)
        {
            await ShowExceptionInteraction.Handle(ex);
        }
    }

    private async Task DeleteAddonsWithMissingFilesAsync(bool selectedItems = false)
    {
        var explorerViewModel = AddonNodeExplorerViewModel;
        if (explorerViewModel is null)
        {
            return;
        }

        IEnumerable<AddonNode> targetAddons = selectedItems ?
            explorerViewModel.SelectedNodes.SelectMany(addon => addon.GetSelfAndDescendants()) :
            explorerViewModel.AddonRoot.GetDescendants();
        var addonsToDelete = new List<AddonNode>();
        foreach (var addon in targetAddons)
        {
            if (addon.RequireFile)
            {
                bool filePresent = true;
                var filePath = addon.FullFilePath;
                try
                {
                    filePresent = FileSystemUtils.Exists(filePath);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Exception occurred during getting the existence of the file system entry: {Path}", filePath);
                }
                if (!filePresent)
                {
                    addonsToDelete.Add(addon);
                }
            }
        }
        int count = addonsToDelete.Count;
        if (count == 0)
        {
            await ShowAddonsWithMissingFilesNotFoundInteraction.Handle(Unit.Default);
            return;
        }
        bool confirm = await ConfirmDeleteAddonsWithMissingFilesInteraction.Handle(count);
        if (!confirm)
        {
            return;
        }
        var deletionTasks = new (Task, string)[count];
        for (int i = 0; i < count; i++)
        {
            var addon = addonsToDelete[i];
            var nodePath = addon.NodePath;
            deletionTasks[i] = (addon.DestroyAsync(), nodePath);
        }
        await explorerViewModel.ShowDeletionProgressInteraction.Handle(deletionTasks);
    }

    private void OnAddonRootNewDownloadItem(IDownloadItem downloadItem)
    {
        _downloadItemListViewModel.Add(downloadItem);
    }

    private void OnAddonRootPushed()
    {
        LastPushDateTime = DateTime.Now;
    }
}
