using ReactiveUI;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Reactive.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FireAxe.Resources;

namespace FireAxe.ViewModels;

/// <summary>
/// The Game menu's management window: the names of the games, the settings of the selected one,
/// and adding and removing games the user describes himself.
/// </summary>
public class GameManagementViewModel : ViewModelBase, IActivatableViewModel
{
    private readonly AppSettings _settings;
    private readonly MainWindowViewModel _mainWindowViewModel;

    private readonly ObservableCollection<GameManagementEntryViewModel> _games = new();
    private readonly ReadOnlyObservableCollection<GameManagementEntryViewModel> _gamesReadOnly;

    private GameManagementEntryViewModel? _selectedGame = null;
    private SourceGame? _currentGame = null;

    public GameManagementViewModel(AppSettings settings, MainWindowViewModel mainWindowViewModel)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(mainWindowViewModel);
        _settings = settings;
        _mainWindowViewModel = mainWindowViewModel;
        _gamesReadOnly = new(_games);

        this.WhenActivated((CompositeDisposable disposables) =>
        {
            _mainWindowViewModel.WhenAnyValue(x => x.AddonRoot)
                .Select(addonRoot => addonRoot is null
                    ? Observable.Return<SourceGame?>(null)
                    : addonRoot.WhenAnyValue(x => x.Game).Select(game => (SourceGame?)game))
                .Switch()
                .Subscribe(game =>
                {
                    _currentGame = game;
                    Refresh();
                })
                .DisposeWith(disposables);

            // The rows are not rebuilt when a game is edited: that would destroy the text box
            // the user is typing in. A row is added by AddCustomGame and removed by
            // RemoveSelectedGame.
            Refresh();
        });

        var selectedEntry = this.WhenAnyValue(x => x.SelectedGame);
        AddCustomGameCommand = ReactiveCommand.Create(AddCustomGame);
        SelectGameCommand = ReactiveCommand.CreateFromTask(SelectGameAsync,
            selectedEntry.SelectMany(entry => entry is null ? Observable.Return(false) : entry.CanOpenLibrary));
        RemoveSelectedGameCommand = ReactiveCommand.Create(RemoveSelectedGame,
            selectedEntry.SelectMany(entry => entry is null ? Observable.Return(false) : entry.CanRemoveChanges));
    }

    public ViewModelActivator Activator { get; } = new();

    public ReadOnlyObservableCollection<GameManagementEntryViewModel> Games => _gamesReadOnly;

    public GameManagementEntryViewModel? SelectedGame
    {
        get => _selectedGame;
        set => this.RaiseAndSetIfChanged(ref _selectedGame, value);
    }

    /// <summary>Adds a row for a game the user describes.</summary>
    public ReactiveCommand<Unit, Unit> AddCustomGameCommand { get; }

    /// <summary>Opens the selected game's library and closes the window.</summary>
    public ReactiveCommand<Unit, Unit> SelectGameCommand { get; }

    /// <summary>Removes the selected game, when the user added it.</summary>
    public ReactiveCommand<Unit, Unit> RemoveSelectedGameCommand { get; }

    private void Refresh()
    {
        var selectedGame = _selectedGame?.Game;
        _games.Clear();
        foreach (var game in SourceGame.All)
        {
            _games.Add(new GameManagementEntryViewModel(this, game, game == _currentGame));
        }
        SelectedGame = _games.FirstOrDefault(entry => entry.Game == selectedGame)
            ?? _games.FirstOrDefault(entry => entry.IsCurrent)
            ?? _games.FirstOrDefault();
    }

    private void AddCustomGame()
    {
        // A row whose game isn't registered yet is selected again: a new row would only be a
        // second empty one.
        var row = _games.FirstOrDefault(row => row.Game is null);
        if (row is null)
        {
            row = new GameManagementEntryViewModel(this);
            _games.Add(row);
        }
        SelectedGame = row;
    }

    private async Task SelectGameAsync()
    {
        if (SelectedGame?.Game is not { } game)
        {
            return;
        }
        await _mainWindowViewModel.SelectGameAsync(game);
        CloseRequested?.Invoke();
    }

    private void RemoveSelectedGame()
    {
        if (SelectedGame is not { CanRemove: true, Game: { } game })
        {
            return;
        }
        _settings.RemoveCustomGame(game);
        Refresh();
    }

    /// <summary>Raised after a game was opened so the window can close.</summary>
    public event Action? CloseRequested = null;

    internal AppSettings Settings => _settings;

    internal MainWindowViewModel MainWindowViewModel => _mainWindowViewModel;
}

/// <summary>
/// One row of the game list: the game and its settings. The descriptive fields are written to
/// the game as soon as they are usable; a row added with the add button has no game until then.
/// </summary>
public class GameManagementEntryViewModel : ViewModelBase
{
    private static readonly Regex s_idChars = new(@"[^a-z0-9]", RegexOptions.Compiled);

    private readonly GameManagementViewModel _owner;

    private SourceGame? _game = null;
    private string _displayName = "";
    private string _gameDirectoryName = "";
    private string _executableName = "hl2.exe";
    private string _appId = "";

    /// <summary>Paths typed before the game is registered; written to it once it exists.</summary>
    private string _pendingGamePath = "";
    private string _pendingLibraryDirectory = "";
    private string _pendingCustomLaunchOptions = "";

    /// <summary>A path the settings accept: valid characters and rooted, like their setters require.</summary>
    private static bool IsStoreablePath(string path) =>
        path.Length > 0 && FileSystemUtils.IsValidPath(path) && System.IO.Path.IsPathRooted(path);

    /// <summary>Creates the row of a new game the user hasn't described yet.</summary>
    public GameManagementEntryViewModel(GameManagementViewModel owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        _owner = owner;

        ChooseLibraryDirectoryCommand = ReactiveCommand.CreateFromTask(ChooseLibraryDirectoryAsync);
        ChooseGamePathCommand = ReactiveCommand.CreateFromTask(ChooseGamePathAsync);
    }

    /// <summary>Creates the row of a registered game.</summary>
    public GameManagementEntryViewModel(GameManagementViewModel owner, SourceGame game, bool isCurrent)
        : this(owner)
    {
        ArgumentNullException.ThrowIfNull(game);

        _game = game;
        IsCurrent = isCurrent;

        _displayName = game.DisplayName;
        _gameDirectoryName = game.GameDirectoryName;
        _executableName = game.ExecutableName;
        _appId = game.AppId == 0 ? "" : game.AppId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The game, or null while the descriptive fields of a new game are not usable yet.</summary>
    public SourceGame? Game
    {
        get => _game;
        private set
        {
            if (ReferenceEquals(_game, value))
            {
                return;
            }
            _game = value;
            this.RaisePropertyChanged(nameof(Game));
            this.RaisePropertyChanged(nameof(CanRemove));
            if (value is null)
            {
                return;
            }
            if (IsStoreablePath(_pendingGamePath))
            {
                _owner.Settings.SetGamePath(value, _pendingGamePath);
            }
            if (IsStoreablePath(_pendingLibraryDirectory))
            {
                _owner.Settings.SetLibraryDirectory(value, _pendingLibraryDirectory);
            }
            if (_pendingCustomLaunchOptions.Length > 0)
            {
                _owner.Settings.SetCustomLaunchOptions(value, _pendingCustomLaunchOptions);
            }
            this.RaisePropertyChanged(nameof(GamePath));
            this.RaisePropertyChanged(nameof(LibraryDirectory));
            this.RaisePropertyChanged(nameof(CustomLaunchOptions));
        }
    }

    public bool IsCurrent { get; }

    /// <summary>The name shown in the list and above the settings.</summary>
    public string Title => DisplayName.Trim().Length > 0 ? DisplayName : Texts.NewGame;

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (Set(ref _displayName, value))
            {
                this.RaisePropertyChanged(nameof(Title));
                ApplyDescription();
            }
        }
    }

    /// <summary>Folder inside the install directory that holds the gameinfo.txt, e.g. <c>hl2</c>.</summary>
    public string GameDirectoryName
    {
        get => _gameDirectoryName;
        set
        {
            if (Set(ref _gameDirectoryName, value))
            {
                ApplyDescription();
            }
        }
    }

    public string ExecutableName
    {
        get => _executableName;
        set
        {
            if (Set(ref _executableName, value))
            {
                ApplyDescription();
            }
        }
    }

    /// <summary>Steam app id, used to find the install and to accept workshop items.</summary>
    public string AppId
    {
        get => _appId;
        set
        {
            if (Set(ref _appId, value))
            {
                ApplyDescription();
            }
        }
    }

    /// <summary>Stores an edited field and notifies the property it belongs to.</summary>
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        this.RaisePropertyChanged(propertyName);
        return true;
    }

    /// <summary>Only a registered game the user added can be removed.</summary>
    public bool CanRemove => Game is { IsCustom: true };

    /// <summary>Whether the row's game is registered, so that its library can be opened.</summary>
    public System.IObservable<bool> CanOpenLibrary => this.WhenAnyValue(x => x.Game).Select(game => game is not null);

    /// <summary>Whether the row's game can be removed.</summary>
    public System.IObservable<bool> CanRemoveChanges => this.WhenAnyValue(x => x.CanRemove);

    /// <summary>The library directory this game's addons are managed in, or empty.</summary>
    public string LibraryDirectory
    {
        get => Game is null ? _pendingLibraryDirectory : _owner.Settings.GetLibraryDirectory(Game);
        set
        {
            if (Game is null)
            {
                Set(ref _pendingLibraryDirectory, value, nameof(LibraryDirectory));
                return;
            }
            _owner.Settings.SetLibraryDirectory(Game, value);
            this.RaisePropertyChanged();
        }
    }

    /// <summary>The install directory of the game, or empty.</summary>
    public string GamePath
    {
        get => Game is null ? _pendingGamePath : _owner.Settings.GetGamePath(Game);
        set
        {
            if (Game is null)
            {
                Set(ref _pendingGamePath, value, nameof(GamePath));
                return;
            }
            _owner.Settings.SetGamePath(Game, value);
            this.RaisePropertyChanged();
        }
    }

    /// <summary>
    /// Launch options used instead of the ones configured in Steam, or empty for Steam's own.
    /// Per game, like <see cref="GamePath"/>.
    /// </summary>
    public string CustomLaunchOptions
    {
        get => Game is null ? _pendingCustomLaunchOptions : _owner.Settings.GetCustomLaunchOptions(Game);
        set
        {
            if (Game is null)
            {
                Set(ref _pendingCustomLaunchOptions, value, nameof(CustomLaunchOptions));
                return;
            }
            _owner.Settings.SetCustomLaunchOptions(Game, value);
            this.RaisePropertyChanged();
        }
    }

    public ReactiveCommand<Unit, Unit> ChooseLibraryDirectoryCommand { get; }

    public ReactiveCommand<Unit, Unit> ChooseGamePathCommand { get; }

    /// <summary>The game folder without the separators around it, as it is stored.</summary>
    private string NormalizedGameDirectoryName => GameDirectoryName.Trim().Replace('\\', '/').Trim('/');

    private bool IsDescriptionUsable =>
        DisplayName.Trim().Length > 0
        && NormalizedGameDirectoryName.Length > 0
        && ExecutableName.Trim().Length > 0
        && (AppId.Trim().Length == 0 || uint.TryParse(AppId.Trim(), out _));

    /// <summary>
    /// Writes the descriptive fields to the game once they are usable. Until then the text the
    /// user typed is only shown. A new game is registered here, so that its id never changes.
    /// </summary>
    private void ApplyDescription()
    {
        if (!IsDescriptionUsable)
        {
            return;
        }

        var save = CreateSave();
        if (Game is { } game)
        {
            if (game.DisplayName == save.DisplayName
                && game.AppId == save.AppId
                && game.GameDirectoryName == save.GameDirectoryName
                && game.ExecutableName == save.ExecutableName)
            {
                return;
            }
            _owner.Settings.UpdateCustomGame(game, save);
        }
        else
        {
            Game = _owner.Settings.AddCustomGame(save);
        }
    }

    /// <summary>
    /// Builds the save for the descriptive fields. The id of a new game is derived from its
    /// name so it stays readable in the settings file.
    /// </summary>
    private CustomGameSave CreateSave()
    {
        string id;
        if (Game is { } game)
        {
            id = game.Id;
        }
        else
        {
            string baseId = s_idChars.Replace(DisplayName.Trim().ToLowerInvariant(), "");
            if (baseId.Length == 0)
            {
                baseId = "custom";
            }
            id = baseId;
            for (int suffix = 2; SourceGame.TryGet(id) is not null; suffix++)
            {
                id = $"{baseId}{suffix}";
            }
        }

        return new CustomGameSave
        {
            Id = id,
            DisplayName = DisplayName.Trim(),
            GameDirectoryName = NormalizedGameDirectoryName,
            ExecutableName = ExecutableName.Trim(),
            AppId = AppId.Trim().Length == 0 ? 0 : uint.Parse(AppId.Trim()),
        };
    }

    private async Task ChooseLibraryDirectoryAsync()
    {
        string? path = await _owner.MainWindowViewModel.ChooseDirectoryInteraction.Handle(
            Texts.SelectAddonDirectoryForGame.FormatNoThrow(Title));
        if (path is not null)
        {
            LibraryDirectory = path;
        }
    }

    private async Task ChooseGamePathAsync()
    {
        string? path = await _owner.MainWindowViewModel.ChooseDirectoryInteraction.Handle(
            Texts.SelectGamePathForGame.FormatNoThrow(Title));
        if (path is not null)
        {
            GamePath = path;
        }
    }
}
