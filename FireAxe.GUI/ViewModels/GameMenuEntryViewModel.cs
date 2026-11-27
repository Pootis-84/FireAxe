using ReactiveUI;
using System;
using System.Reactive;

namespace FireAxe.ViewModels;

/// <summary>
/// One entry of the Game menu: a game that has a library directory, plus the command that
/// switches to it.
/// </summary>
public class GameMenuEntryViewModel : ViewModelBase
{
    public GameMenuEntryViewModel(SourceGame game, bool isCurrent, Action<SourceGame> select)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(select);

        Game = game;
        IsCurrent = isCurrent;
        SelectCommand = ReactiveCommand.Create(() => select(Game));
    }

    public SourceGame Game { get; }

    /// <summary>Whether this is the game of the open library.</summary>
    public bool IsCurrent { get; }

    public string DisplayName => Game.DisplayName;

    public ReactiveCommand<Unit, Unit> SelectCommand { get; }
}
