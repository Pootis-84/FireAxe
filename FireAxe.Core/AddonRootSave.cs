using System;
using System.Diagnostics.CodeAnalysis;

namespace FireAxe;

public class AddonRootSave
{
    /// <summary>
    /// The game this library belongs to. Absent in libraries written before the game could be
    /// chosen, which are always Left 4 Dead 2 libraries.
    /// </summary>
    public string? GameId { get; set; } = null;

    [AllowNull]
    public AddonNodeSave[] Nodes { get; set => field = value.EliminateNull(); } = [];

    [AllowNull]
    public string[] CustomTags { get; set => field = value.EliminateNull(); } = [];
}
