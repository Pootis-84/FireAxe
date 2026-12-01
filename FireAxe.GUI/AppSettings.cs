using Avalonia.Styling;
using FireAxe.ViewModels;
using FireAxe.Resources;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using ReactiveUI;
using Serilog;
using System;
using System.IO;
using System.Net;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Collections.Frozen;
using System.Reactive;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;
using System.Diagnostics.CodeAnalysis;

namespace FireAxe;

[JsonObject(MemberSerialization = MemberSerialization.OptIn)]
public sealed class AppSettings : ObservableObject, ISaveable, IDisposable
{
    public const string SettingsFileName = "Settings.json";

    public const string CustomAddonConflictIgnoringFilesDirectoryName = "CustomAddonConflictIgnoringFiles";

    private static readonly JsonSerializerSettings s_jsonSettings = new()
    {
        Formatting = Formatting.Indented,
        Converters =
        {
            new StringEnumConverter()
        }
    };

    private bool _disposed = false;
    private CompositeDisposable _disposables = new();

    private readonly App _app;

    private readonly string _settingsFilePath;

    private AddonNodeSortMethod _addonNodeSortMethod = AddonNodeSortMethod.None;
    private bool _isAddonNodeAscendingOrder = true;
    private bool _isAddonGroupFirstEnabled = true;
    private AddonNodeListItemViewKind _addonNodeListItemViewKind = AddonNodeListItemViewKind.MediumTile;
    private string? _lastOpenDirectory = null;
    private string? _language = null;
    private string _gamePath = "";
    private bool _ignoreHalfLife2FilesForAddonConflicts = true;
    private bool _isAutoUpdateWorkshopItem = true;
    private string? _suppressedUpdateRequestVersion = null;
    private bool _isAutoCheckUpdateEnabled = true;
    private string _updateCheckRepository = AppGlobal.DefaultUpdateCheckRepository;
    private bool _isAutoDetectWorkshopItemLinkInClipboard = true;
    private bool _isAutoRedownload = false;
    private Uri? _webProxyUri = null;
    private string _steamCmdExecutablePath = "";
    private string _steamAccountUserName = "";
    private bool _isFileBackupEnabled = true;
    private int _maxRetainedBackupFileCount = 25;
    private int _fileBackupIntervalMinutes = 30;
    private string _customLaunchOptions = "";
    private bool _isParallelDownloadEnabled = true;
    private int _downloadChunkCount = 4;
    private int _maxConcurrentDownloads = 3;

    private FrozenSet<string>? _customAddonConflictIgnoringFiles = null;
    private readonly object _customAddonConflictIgnoringFilesLock = new();
    private bool _isLoadingCustomAddonConflictIgnoringFiles = false;

    public AppSettings(App app)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;

        _settingsFilePath = Path.Join(app.DocumentDirectoryPath, SettingsFileName);

        _app.WhenAnyValue(x => x.RequestedThemeVariant)
            .Subscribe(_ => NotifyChanged(nameof(ColorTheme)))
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.ColorTheme)
            .Subscribe(_ => RequestSave = true);

        // Keep the download service in sync with the download-related settings.
        this.WhenAnyValue(
                x => x.IsParallelDownloadEnabled,
                x => x.DownloadChunkCount,
                x => x.MaxConcurrentDownloads,
                x => x.WebProxyAddress,
                x => x.WebProxyCredentialUserName,
                x => x.WebProxyCredentialPassword)
            .Throttle(TimeSpan.FromMilliseconds(300))
            .Subscribe(_ => DownloadService?.Settings = this.GetDownloadServiceSettings())
            .DisposeWith(_disposables);

        LoadCustomAddonConflictIgnoringFilesCommand = ReactiveCommand.CreateFromTask(LoadCustomAddonConflictIgnoringFilesAsync);

        LoadFile();
        LoadCustomGames();
        LoadCustomAddonConflictIgnoringFilesCommand.Execute().Subscribe();
    }

    public bool RequestSave { get; set; } = true;

    /// <summary>
    /// The download service to keep in sync with the download settings. Set once after construction.
    /// </summary>
    public DownloadService? DownloadService
    {
        get => field;
        set
        {
            field = value;
            if (value is not null)
            {
                value.Settings = this.GetDownloadServiceSettings();
            }
        }
    }

    public string SettingsFilePath => _settingsFilePath;

    public string CustomAddonConflictIgnoringFilesDirectoryPath => Path.Join(_app.DocumentDirectoryPath, CustomAddonConflictIgnoringFilesDirectoryName);

    public IReadOnlySet<string>? CustomAddonConflictIgnoringFiles
    {
        get
        {
            IReadOnlySet<string>? result = null;
            if (Monitor.TryEnter(_customAddonConflictIgnoringFilesLock))
            {
                result = _customAddonConflictIgnoringFiles;
                Monitor.Exit(_customAddonConflictIgnoringFilesLock);
            }
            return result;
        }
    }

    public bool IsLoadingCustomAddonConflictIgnoringFiles
    {
        get => _isLoadingCustomAddonConflictIgnoringFiles;
        private set => NotifyAndSetIfChanged(ref _isLoadingCustomAddonConflictIgnoringFiles, value);
    }

    [JsonProperty]
    public AddonNodeSortMethod AddonNodeSortMethod
    {
        get => _addonNodeSortMethod;
        set
        {
            if (NotifyAndSetIfChanged(ref _addonNodeSortMethod, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public bool IsAddonNodeAscendingOrder
    {
        get => _isAddonNodeAscendingOrder;
        set
        {
            if (NotifyAndSetIfChanged(ref _isAddonNodeAscendingOrder, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public bool IsAddonGroupFirstEnabled
    {
        get => _isAddonGroupFirstEnabled;
        set
        {
            if (NotifyAndSetIfChanged(ref _isAddonGroupFirstEnabled, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public AddonNodeListItemViewKind AddonNodeListItemViewKind
    {
        get => _addonNodeListItemViewKind;
        set
        {
            if (NotifyAndSetIfChanged(ref _addonNodeListItemViewKind, value))
            {
                RequestSave = true;
            }
        }
    }

    /// <summary>
    /// The directory a library was opened from, before libraries were bound to games. Only read
    /// to migrate that binding on startup; new builds write <see cref="GameLibraryDirectories"/>.
    /// </summary>
    [JsonProperty]
    public string? LastOpenDirectory
    {
        get => _lastOpenDirectory;
        set
        {
            if (value == _lastOpenDirectory)
            {
                return;
            }
            if (value != null)
            {
                if (!FileSystemUtils.IsValidPath(value) || !Path.IsPathRooted(value))
                {
                    throw new ArgumentException("The path is invalid.");
                }
            }
            _lastOpenDirectory = value;
            NotifyChanged();
            RequestSave = true;
        }
    }

    /// <summary>
    /// The game the user picked last. It is the game a new library is created for, and the game
    /// the Game menu marks as current when no library is open.
    /// </summary>
    [JsonProperty]
    public string? LastGameId
    {
        get => field;
        set
        {
            if (value == field)
            {
                return;
            }
            field = value;
            NotifyChanged();
            RequestSave = true;
        }
    } = null;

    /// <summary>
    /// The addon library directory of each game, keyed by game id. A game appears in the Game menu
    /// exactly when it has one, and selecting it there opens that directory.
    /// </summary>
    [AllowNull]
    [JsonProperty]
    public Dictionary<string, string> GameLibraryDirectories
    {
        get => field;
        set
        {
            field = value ?? [];
            NotifyChanged();
            RequestSave = true;
        }
    } = [];

    /// <summary>
    /// The games the user described himself, and his changes to the descriptive fields of
    /// built-in games. Applied to <see cref="SourceGame"/> on load so a library of one of them
    /// can be opened again on the next start.
    /// </summary>
    [AllowNull]
    [JsonProperty]
    public List<CustomGameSave> CustomGames
    {
        get => field;
        set
        {
            field = value ?? [];
            NotifyChanged();
            RequestSave = true;
        }
    } = [];

    public string GetLibraryDirectory(SourceGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        return GameLibraryDirectories.TryGetValue(game.Id, out var path) ? path : "";
    }

    public void SetLibraryDirectory(SourceGame game, string? path)
    {
        ArgumentNullException.ThrowIfNull(game);
        path ??= "";
        if (path.Length > 0)
        {
            if (!FileSystemUtils.IsValidPath(path) || !Path.IsPathRooted(path))
            {
                throw new ArgumentException(Texts.InvalidFilePath);
            }
            path = FileSystemUtils.NormalizePath(path);
        }
        if (GetLibraryDirectory(game) == path)
        {
            return;
        }
        // The dictionary is replaced instead of mutated so observers see the change.
        var directories = new Dictionary<string, string>(GameLibraryDirectories);
        if (path.Length == 0)
        {
            directories.Remove(game.Id);
        }
        else
        {
            directories[game.Id] = path;
        }
        GameLibraryDirectories = directories;
    }

    public void RemoveLibraryDirectory(SourceGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        SetLibraryDirectory(game, null);
    }

    /// <summary>Applies the saved game descriptions: a custom game is registered, a built-in one is changed.</summary>
    private void LoadCustomGames()
    {
        foreach (var save in CustomGames)
        {
            try
            {
                if (SourceGame.TryGet(save.Id) is { } game)
                {
                    game.Update(save.DisplayName, save.AppId, save.GameDirectoryName, save.ExecutableName);
                }
                else
                {
                    SourceGame.RegisterCustom(save.Id, save.DisplayName, save.AppId, save.GameDirectoryName, save.ExecutableName);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during applying the saved description of the game {GameId}.", save.Id);
            }
        }
    }

    /// <summary>Registers a game the user described and persists its description.</summary>
    public SourceGame AddCustomGame(CustomGameSave save)
    {
        ArgumentNullException.ThrowIfNull(save);

        var game = SourceGame.RegisterCustom(save.Id, save.DisplayName, save.AppId, save.GameDirectoryName, save.ExecutableName);
        var games = new List<CustomGameSave>(CustomGames) { save };
        CustomGames = games;
        NotifyChanged(nameof(GameLibraryDirectories));
        return game;
    }

    /// <summary>Changes the descriptive fields of a registered game and persists them.</summary>
    public void UpdateCustomGame(SourceGame game, CustomGameSave save)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(save);

        game.Update(save.DisplayName, save.AppId, save.GameDirectoryName, save.ExecutableName);
        // The list is replaced instead of mutated so observers see the change.
        var games = new List<CustomGameSave>(CustomGames);
        int index = games.FindIndex(existing => existing.Id == game.Id);
        if (index < 0)
        {
            games.Add(save);
        }
        else
        {
            games[index] = save;
        }
        CustomGames = games;
    }

    public void RemoveCustomGame(SourceGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        if (!game.IsCustom)
        {
            return;
        }
        RemoveLibraryDirectory(game);
        SourceGame.UnregisterCustom(game.Id);
        CustomGames = [.. System.Linq.Enumerable.Where(CustomGames, save => save.Id != game.Id)];
    }

    [JsonProperty]
    public string? Language
    {
        get => _language;
        set
        {
            if (value is not null && !CultureManager.SupportedCultureStrings.Contains(value))
            {
                value = null;
            }
            if (value == _language)
            {
                return;
            }

            CultureManager.Instance.SetCurrentCulture(value);
            _language = value;
            NotifyChanged();
            RequestSave = true;
        }
    }

    [JsonProperty]
    public AppColorTheme ColorTheme
    {
        get
        {
            var themeVariant = _app.RequestedThemeVariant;
            if (ThemeVariant.Light.Equals(themeVariant))
            {
                return AppColorTheme.Light;
            }
            else if (ThemeVariant.Dark.Equals(themeVariant))
            {
                return AppColorTheme.Dark;
            }
            else
            {
                return AppColorTheme.Default;
            }
        }
        set
        {
            _app.RequestedThemeVariant = value switch
            {
                AppColorTheme.Light => ThemeVariant.Light,
                AppColorTheme.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };
        }
    }

    [JsonProperty]
    public double? MainWindowWidth
    {
        get;
        set
        {
            if (value is not null)
            {
                value = Math.Max(0, value.Value);
            }
            if (value == field)
            {
                return;
            }

            field = value;
            NotifyChanged();

            RequestSave = true;
        }
    } = null;

    [JsonProperty]
    public double? MainWindowHeight
    {
        get;
        set
        {
            if (value is not null)
            {
                value = Math.Max(0, value.Value);
            }
            if (value == field)
            {
                return;
            }

            field = value;
            NotifyChanged();

            RequestSave = true;
        }
    } = null;

    [JsonProperty]
    public bool IsMainWindowMaximized
    {
        get;
        set
        {
            if (NotifyAndSetIfChanged(ref field, value))
            {
                RequestSave = true;
            }
        }
    } = false;

    [JsonProperty]
    public string GamePath
    {
        get => _gamePath;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Length > 0)
            {
                if (!FileSystemUtils.IsValidPath(value) || !Path.IsPathRooted(value))
                {
                    throw new ArgumentException(Texts.InvalidFilePath);
                }
                value = FileSystemUtils.NormalizePath(value);
            }
            if (value == _gamePath)
            {
                return;
            }

            _gamePath = value;
            NotifyChanged();
            NotifyChanged(nameof(GamePaths));
            RequestSave = true;
        }
    }

    /// <summary>
    /// Install directory per game id, for every game except Left 4 Dead 2, whose path stays in
    /// <see cref="GamePath"/> so libraries and settings files remain readable by older builds.
    /// </summary>
    [AllowNull]
    [JsonProperty]
    public Dictionary<string, string> GamePaths
    {
        get => field;
        set
        {
            field = value ?? [];
            NotifyChanged();
            RequestSave = true;
        }
    } = [];

    public string GetGamePath(SourceGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        if (game.Id == SourceGame.Left4Dead2Id)
        {
            return GamePath;
        }
        return GamePaths.TryGetValue(game.Id, out var path) ? path : "";
    }

    public void SetGamePath(SourceGame game, string? path)
    {
        ArgumentNullException.ThrowIfNull(game);
        path ??= "";
        if (path.Length > 0)
        {
            if (!FileSystemUtils.IsValidPath(path) || !Path.IsPathRooted(path))
            {
                throw new ArgumentException(Texts.InvalidFilePath);
            }
            path = FileSystemUtils.NormalizePath(path);
        }

        if (game.Id == SourceGame.Left4Dead2Id)
        {
            GamePath = path;
            return;
        }
        if (GetGamePath(game) == path)
        {
            return;
        }
        // The dictionary is replaced instead of mutated: observers compare the value, and a
        // mutated instance keeps its identity, so no change would be reported.
        var gamePaths = new Dictionary<string, string>(GamePaths);
        if (path.Length == 0)
        {
            gamePaths.Remove(game.Id);
        }
        else
        {
            gamePaths[game.Id] = path;
        }
        GamePaths = gamePaths;
    }

    // The stored name keeps "Vpk": renaming it would silently reset the setting of every
    // existing settings file, which is deserialized by property name.
    [JsonProperty("IgnoreHalfLife2FilesForVpkAddonConflicts")]
    public bool IgnoreHalfLife2FilesForAddonConflicts
    {
        get => _ignoreHalfLife2FilesForAddonConflicts;
        set
        {
            if (NotifyAndSetIfChanged(ref _ignoreHalfLife2FilesForAddonConflicts, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public bool IsAutoUpdateWorkshopItem
    {
        get => _isAutoUpdateWorkshopItem;
        set
        {
            if (NotifyAndSetIfChanged(ref _isAutoUpdateWorkshopItem, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public string? SuppressedUpdateRequestVersion
    {
        get => _suppressedUpdateRequestVersion;
        set
        {
            if (NotifyAndSetIfChanged(ref _suppressedUpdateRequestVersion, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public bool IsAutoCheckUpdateEnabled
    {
        get => _isAutoCheckUpdateEnabled;
        set
        {
            if (NotifyAndSetIfChanged(ref _isAutoCheckUpdateEnabled, value))
            {
                RequestSave = true;
            }
        }
    }

    [AllowNull]
    [JsonProperty]
    public string UpdateCheckRepository
    {
        get => _updateCheckRepository;
        set
        {
            value = NormalizeRepository(value);
            if (value == _updateCheckRepository)
            {
                return;
            }

            _updateCheckRepository = value;
            NotifyChanged();
            RequestSave = true;
        }
    }

    // Accepts "owner/name", and also tolerates a pasted GitHub url or stray slashes and whitespace.
    private static string NormalizeRepository(string? value)
    {
        value ??= "";
        value = value.Trim();

        const string UrlPrefix = "https://github.com/";
        const string HttpUrlPrefix = "http://github.com/";
        if (value.StartsWith(UrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value.Substring(UrlPrefix.Length);
        }
        else if (value.StartsWith(HttpUrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value.Substring(HttpUrlPrefix.Length);
        }

        value = value.Trim('/');

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return AppGlobal.DefaultUpdateCheckRepository;
        }
        return $"{segments[0]}/{segments[1]}";
    }

    [JsonProperty]
    public bool IsAutoDetectWorkshopItemLinkInClipboard
    {
        get => _isAutoDetectWorkshopItemLinkInClipboard;
        set
        {
            if (NotifyAndSetIfChanged(ref _isAutoDetectWorkshopItemLinkInClipboard, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public bool IsAutoRedownload
    {
        get => _isAutoRedownload;
        set
        {
            if (NotifyAndSetIfChanged(ref _isAutoRedownload, value))
            {
                RequestSave = true;
            }
        }
    }

    /// <summary>
    /// Launch options of Left 4 Dead 2. When empty, the options configured in Steam are used. It
    /// stays a single value, and stays here, so older settings files keep loading; the other games
    /// use <see cref="CustomLaunchOptionsByGame"/>.
    /// </summary>
    [AllowNull]
    [JsonProperty]
    public string CustomLaunchOptions
    {
        get => _customLaunchOptions;
        set
        {
            value ??= "";
            if (NotifyAndSetIfChanged(ref _customLaunchOptions, value))
            {
                RequestSave = true;
            }
        }
    }

    /// <summary>
    /// Launch options per game id, for every game except Left 4 Dead 2, whose options stay in
    /// <see cref="CustomLaunchOptions"/>.
    /// </summary>
    [AllowNull]
    [JsonProperty]
    public Dictionary<string, string> CustomLaunchOptionsByGame
    {
        get => field;
        set
        {
            field = value ?? [];
            NotifyChanged();
            RequestSave = true;
        }
    } = [];

    public string GetCustomLaunchOptions(SourceGame game)
    {
        ArgumentNullException.ThrowIfNull(game);

        if (game.Id == SourceGame.Left4Dead2Id)
        {
            return CustomLaunchOptions;
        }
        return CustomLaunchOptionsByGame.TryGetValue(game.Id, out var options) ? options : "";
    }

    public void SetCustomLaunchOptions(SourceGame game, string? options)
    {
        ArgumentNullException.ThrowIfNull(game);
        options ??= "";

        if (game.Id == SourceGame.Left4Dead2Id)
        {
            CustomLaunchOptions = options;
            return;
        }
        if (GetCustomLaunchOptions(game) == options)
        {
            return;
        }
        // Replaced instead of mutated for the same reason as GamePaths.
        var launchOptions = new Dictionary<string, string>(CustomLaunchOptionsByGame);
        if (options.Length == 0)
        {
            launchOptions.Remove(game.Id);
        }
        else
        {
            launchOptions[game.Id] = options;
        }
        CustomLaunchOptionsByGame = launchOptions;
    }

    /// <summary>
    /// Whether a single download is split into multiple parallel chunks.
    /// </summary>
    [JsonProperty]
    public bool IsParallelDownloadEnabled
    {
        get => _isParallelDownloadEnabled;
        set
        {
            if (NotifyAndSetIfChanged(ref _isParallelDownloadEnabled, value))
            {
                RequestSave = true;
            }
        }
    }

    /// <summary>
    /// The number of parallel chunks per download when <see cref="IsParallelDownloadEnabled"/> is on.
    /// </summary>
    [JsonProperty]
    public int DownloadChunkCount
    {
        get => _downloadChunkCount;
        set
        {
            value = Math.Clamp(value, 1, 16);
            if (NotifyAndSetIfChanged(ref _downloadChunkCount, value))
            {
                RequestSave = true;
            }
        }
    }

    /// <summary>
    /// The maximum number of downloads that run at the same time.
    /// </summary>
    [JsonProperty]
    public int MaxConcurrentDownloads
    {
        get => _maxConcurrentDownloads;
        set
        {
            value = Math.Clamp(value, 1, 16);
            if (NotifyAndSetIfChanged(ref _maxConcurrentDownloads, value))
            {
                RequestSave = true;
            }
        }
    }

    /// <summary>
    /// The SteamCMD used for the workshop items Steam gives no direct url for. Empty means it is
    /// detected automatically (next to the application, in the usual install directories or in PATH).
    /// </summary>
    [AllowNull]
    [JsonProperty]
    public string SteamCmdExecutablePath
    {
        get => _steamCmdExecutablePath;
        set
        {
            value ??= "";
            value = value.Trim();
            if (NotifyAndSetIfChanged(ref _steamCmdExecutablePath, value))
            {
                RequestSave = true;
            }
        }
    }

    /// <summary>
    /// The Steam account SteamCMD logs in with. Its login must already be cached by SteamCMD
    /// itself: FireAxe never holds the password. Empty means an anonymous login, which some games
    /// refuse.
    /// </summary>
    [AllowNull]
    [JsonProperty]
    public string SteamAccountUserName
    {
        get => _steamAccountUserName;
        set
        {
            value ??= "";
            value = value.Trim();
            if (NotifyAndSetIfChanged(ref _steamAccountUserName, value))
            {
                RequestSave = true;
            }
        }
    }

    [AllowNull]
    [JsonProperty]
    public string WebProxyAddress
    {
        get => _webProxyUri?.OriginalString ?? "";
        set
        {
            value ??= "";
            if (value == WebProxyAddress)
            {
                return;
            }

            Uri? uri = null;
            if (value.Length > 0)
            {
                try
                {
                    uri = new Uri(value);
                }
                catch (UriFormatException)
                {
                    throw new ArgumentException(Texts.InvalidUri);
                }
            }

            _webProxyUri = uri;
            NotifyChanged();

            RequestSave = true;
        }
    }

    [AllowNull]
    [JsonProperty]
    public string WebProxyCredentialUserName
    {
        get;
        set
        {
            value ??= "";
            if (NotifyAndSetIfChanged(ref field, value))
            {
                RequestSave = true;
            }
        }
    } = "";

    [AllowNull]
    [JsonProperty]
    public string WebProxyCredentialPassword
    {
        get;
        set
        {
            value ??= "";
            if (NotifyAndSetIfChanged(ref field, value))
            {
                RequestSave = true;
            }
        }
    } = "";

    [JsonProperty]
    public bool IsFileBackupEnabled
    {
        get => _isFileBackupEnabled;
        set
        {
            if (NotifyAndSetIfChanged(ref _isFileBackupEnabled, value))
            {
                RequestSave = true;
            }
        }
    }

    [JsonProperty]
    public int MaxRetainedBackupFileCount
    {
        get => _maxRetainedBackupFileCount;
        set
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException();
            }

            if (value == _maxRetainedBackupFileCount)
            {
                return;
            }

            _maxRetainedBackupFileCount = value;
            NotifyChanged();

            RequestSave = true;
        }
    }

    [JsonProperty]
    public int FileBackupIntervalMinutes
    {
        get => _fileBackupIntervalMinutes;
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException();
            }

            if (value == _fileBackupIntervalMinutes)
            {
                return;
            }

            _fileBackupIntervalMinutes = value;
            NotifyChanged();

            RequestSave = true;
        }
    }

    [AllowNull]
    [JsonProperty]
    public string OpenDirectoryCustomProcessFileName
    {
        get;
        set
        {
            value ??= "";
            if (NotifyAndSetIfChanged(ref field, value))
            {
                Utils.OpenDirectoryCustomProcessFileName = value;
                RequestSave = true;
            }
        }
    } = "";

    [AllowNull]
    [JsonProperty]
    public string OpenDirectoryCustomProcessArguments
    {
        get;
        set
        {
            value ??= "";
            if (NotifyAndSetIfChanged(ref field, value))
            {
                Utils.OpenDirectoryCustomProcessArguments = value;
                RequestSave = true;
            }
        }
    } = "";

    [AllowNull]
    [JsonProperty]
    public string ShowFileCustomProcessFileName
    {
        get;
        set
        {
            value ??= "";
            if (NotifyAndSetIfChanged(ref field, value))
            {
                Utils.ShowFileCustomProcessFileName = value;
                RequestSave = true;
            }
        }
    } = "";

    [AllowNull]
    [JsonProperty]
    public string ShowFileCustomProcessArguments
    {
        get;
        set
        {
            value ??= "";
            if (NotifyAndSetIfChanged(ref field, value))
            {
                Utils.ShowFileCustomProcessArguments = value;
                RequestSave = true;
            }
        }
    } = "";

    public ReactiveCommand<Unit, IReadOnlySet<string>?> LoadCustomAddonConflictIgnoringFilesCommand { get; }

    public IReadOnlySet<string>? WaitCustomAddonConflictIgnoringFiles()
    {
        lock (_customAddonConflictIgnoringFilesLock)
        {
            return _customAddonConflictIgnoringFiles;
        }
    }

    private async Task<IReadOnlySet<string>?> LoadCustomAddonConflictIgnoringFilesAsync()
    {
        if (IsLoadingCustomAddonConflictIgnoringFiles)
        {
            return await Task.Run(WaitCustomAddonConflictIgnoringFiles);
        }

        IsLoadingCustomAddonConflictIgnoringFiles = true;
        try
        {
            var dirPath = CustomAddonConflictIgnoringFilesDirectoryPath;

            var oldValue = CustomAddonConflictIgnoringFiles;
            try
            {
                await Task.Run(() =>
                {
                    lock (_customAddonConflictIgnoringFilesLock)
                    {
                        _customAddonConflictIgnoringFiles = null;
                        _customAddonConflictIgnoringFiles = FrozenSet.ToFrozenSet(LoadCustomAddonConflictIgnoringFiles(dirPath));
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during loading custom VPK addon conflict ignoring files.");
            }
            var newValue = CustomAddonConflictIgnoringFiles;
            if (oldValue != newValue)
            {
                NotifyChanged(nameof(CustomAddonConflictIgnoringFiles));
            }
            return newValue;
        }
        finally
        {
            IsLoadingCustomAddonConflictIgnoringFiles = false;
        }
    }

    private static IEnumerable<string> LoadCustomAddonConflictIgnoringFiles(string dirPath)
    {
        if (!Directory.Exists(dirPath))
        {
            yield break;
        }
        foreach (var file in Directory.EnumerateFiles(dirPath))
        {
            if (!file.EndsWith(".txt"))
            {
                continue;
            }
            var fileName = Path.GetFileName(file);
            if (fileName == "readme.txt")
            {
                continue;
            }

            using (var reader = File.OpenText(file))
            {
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    line = line.Trim().Replace('\\', '/');
                    yield return line;
                }
            }
        }
    }

    public void LoadFile()
    {
        try
        {
            if (File.Exists(_settingsFilePath))
            {
                JsonConvert.PopulateObject(File.ReadAllText(_settingsFilePath), this, s_jsonSettings);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during AppSettings.LoadFile.");
        }
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(_settingsFilePath, JsonConvert.SerializeObject(this, s_jsonSettings));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Exception occurred during AppSettings.Save.");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _disposables.Dispose();
    }
}
