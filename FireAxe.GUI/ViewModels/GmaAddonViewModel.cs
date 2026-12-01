using FireAxe;
using ReactiveUI;
using System;
using System.Threading;

namespace FireAxe.ViewModels;

public class GmaAddonViewModel : AddonNodeViewModel
{
    private GmaFileInfo? _info = null;

    public GmaAddonViewModel(GmaAddon addon) : base(addon)
    {
    }

    public new GmaAddon? Addon => (GmaAddon?)base.Addon;

    public override Type AddonType => typeof(GmaAddon);

    public GmaFileInfo? Info
    {
        get => _info;
        private set => this.RaiseAndSetIfChanged(ref _info, value);
    }

    protected override void OnRefresh(CancellationToken cancellationToken)
    {
        base.OnRefresh(cancellationToken);

        var addon = Addon;

        Info = addon?.RetrieveInfo();
    }

    protected override void OnClearCaches()
    {
        base.OnClearCaches();

        Info = null;
    }
}
