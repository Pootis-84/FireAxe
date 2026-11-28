using System;
using System.Threading;
using System.Threading.Tasks;

namespace FireAxe;

public interface IAddonRootParentSettings
{
    bool IsAutoUpdateWorkshopItem { get; }

    AddonConflictCheckSettings AddonConflictCheckSettings { get; }

    /// <summary>
    /// The SteamCMD used for the workshop items the web api gives no direct url for.
    /// </summary>
    SteamCmdSettings SteamCmdSettings { get; }

    /// <summary>
    /// Asks the user for a Steam Guard code when Steam asks SteamCMD for one. Returns null when
    /// the user cancels.
    /// </summary>
    Task<string?> RequestSteamGuardCodeAsync(SteamGuardCodeRequest request, CancellationToken cancellationToken);
}