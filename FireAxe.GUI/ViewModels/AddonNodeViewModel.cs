using System;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using FireAxe.Resources;
using ReactiveUI;

namespace FireAxe.ViewModels;

public class AddonNodeViewModel : AddonNodeSimpleViewModel
{
    private readonly ObservableAsPropertyHelper<AddonNodeDependenciesViewModel?> _dependenciesViewModel;
    private readonly ObservableAsPropertyHelper<AddonConflictingDetailsViewModel?> _conflictingDetailsViewModel;

    public AddonNodeViewModel(AddonNode addon) : base(addon)
    {
        _dependenciesViewModel = this.WhenAnyValue(x => x.Addon)
            .Select(addon => addon is null ? null : new AddonNodeDependenciesViewModel(addon))
            .ToProperty(this, nameof(DependenciesViewModel), deferSubscription: true);
        // Every content addon takes part in the conflict check, whatever shape it has.
        _conflictingDetailsViewModel = this.WhenAnyValue(x => x.Addon)
            .Select(addon => addon is VpkAddon or GmaAddon or FolderAddon ? new AddonConflictingDetailsViewModel(addon) : null)
            .ToProperty(this, nameof(ConflictingDetailsViewModel), deferSubscription: true);
    }

    public string? AddonIdString
    {
        get => Addon?.Id.ToString();
        set
        {
            if (!Guid.TryParse(value, out var guid) || guid == Guid.Empty)
            {
                throw new ArgumentException(Texts.InvalidGuid);
            }

            var addon = Addon;
            if (addon is null)
            {
                return;
            }

            addon.Id = guid;
        }
    }

    public string? Priority
    {
        get => Addon?.Priority.ToString();
        set
        {
            if (!int.TryParse(value, out int priority))
            {
                throw new ArgumentException(Texts.ValueMustBeInteger);
            }

            var addon = Addon;
            if (addon == null)
            {
                return;
            }

            addon.Priority = priority;
        }
    }

    public AddonNodeDependenciesViewModel? DependenciesViewModel => _dependenciesViewModel.Value;

    /// <summary>The conflicts of a content addon, or null for a node that ships no files.</summary>
    public AddonConflictingDetailsViewModel? ConflictingDetailsViewModel => _conflictingDetailsViewModel.Value;

    public static AddonNodeViewModel Create(AddonNode addonNode)
    {
        ArgumentNullException.ThrowIfNull(addonNode);

        if (addonNode is AddonGroup group)
        {
            return new AddonGroupViewModel(group);
        }
        else if (addonNode is RefAddonNode refAddon)
        {
            return new RefAddonNodeViewModel(refAddon);
        }
        else if (addonNode is LocalVpkAddon localVpkAddon)
        {
            return new LocalVpkAddonViewModel(localVpkAddon);
        }
        else if (addonNode is GmaAddon gmaAddon)
        {
            return new GmaAddonViewModel(gmaAddon);
        }
        else if (addonNode is WorkshopVpkAddon workshopVpkAddon)
        {
            return new WorkshopVpkAddonViewModel(workshopVpkAddon);
        }
        else
        {
            return new AddonNodeViewModel(addonNode);
        }
    }

    protected override void OnNewAddon(AddonNode addon, CompositeDisposable disposables)
    {
        base.OnNewAddon(addon, disposables);

        addon.WhenAnyValue(x => x.Id)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(AddonIdString)))
            .DisposeWith(disposables);
        addon.WhenAnyValue(x => x.Priority)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(Priority)))
            .DisposeWith(disposables);
    }

    protected override void OnNullAddon()
    {
        base.OnNullAddon();

        this.RaisePropertyChanged(nameof(AddonIdString));
        this.RaisePropertyChanged(nameof(Priority));
    }
}
