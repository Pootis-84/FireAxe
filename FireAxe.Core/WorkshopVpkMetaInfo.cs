using System;

namespace FireAxe;

public class WorkshopVpkMetaInfo
{
    public ulong PublishedFileId { get; init; }

    public ulong TimeUpdated { get; init; }

    /// <summary>
    /// The VPK file of the item, relative to the addon directory. Null when the item is a folder
    /// of loose files, which is how every game except Left 4 Dead 2 mounts its addons.
    /// </summary>
    public string? CurrentFile { get; init; }

    /// <summary>
    /// The directory of the item's loose files, relative to the addon directory. Null when the
    /// item is a VPK.
    /// </summary>
    public string? CurrentDirectory { get; init; }
}
