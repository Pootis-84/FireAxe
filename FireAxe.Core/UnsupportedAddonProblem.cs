using System;

namespace FireAxe;

/// <summary>
/// The addon's shape can't be mounted by the current game: Left 4 Dead 2 reads
/// <c>addonlist.txt</c>, which only knows VPK files, so a loose-file folder addon can be managed
/// and checked but not pushed.
/// </summary>
public class UnsupportedAddonProblem : AddonProblem
{
    public UnsupportedAddonProblem(AddonNode addon, SourceGame game) : base(addon)
    {
        ArgumentNullException.ThrowIfNull(game);
        Game = game;
    }

    public SourceGame Game { get; }
}
