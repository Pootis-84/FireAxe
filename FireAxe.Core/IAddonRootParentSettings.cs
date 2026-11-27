using System;

namespace FireAxe;

public interface IAddonRootParentSettings
{
    bool IsAutoUpdateWorkshopItem { get; }

    AddonConflictCheckSettings AddonConflictCheckSettings { get; }
}