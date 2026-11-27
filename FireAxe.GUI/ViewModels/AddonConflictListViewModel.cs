using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using ReactiveUI;

namespace FireAxe.ViewModels;

public sealed class AddonConflictListViewModel : ViewModelBase, IActivatableViewModel, IValidity, IDisposable
{
    private bool _disposed = false;
    private bool _valid = true;
    private bool _active = false;
    private bool _refreshing = false;

    private ObservableValidRefCollection<AddonConflictingDetailsViewModel> _conflictingDetailsViewModels = new();
    private ReadOnlyObservableCollection<AddonConflictingDetailsViewModel> _conflictingDetailsViewModelsReadOnly;

    private IEnumerable<ConflictingFileWithAddonsViewModel> _conflictingFileWithAddonsViewModels = [];

    private readonly CancellationTokenSource _cts = new();

    public AddonConflictListViewModel(AddonRoot addonRoot)
    {
        ArgumentNullException.ThrowIfNull(addonRoot);
        AddonRoot = addonRoot;

        _conflictingDetailsViewModelsReadOnly = _conflictingDetailsViewModels.AsReadOnlyObservableCollection();

        RefreshCommand = ReactiveCommand.CreateFromTask(RefreshAsync);

        this.WhenActivated((CompositeDisposable disposables) =>
        {
            addonRoot.RegisterInvalidHandler(() => IsValid = false)
                .DisposeWith(disposables);
            if (!IsValid)
            {
                return;
            }

            _active = true;

            Disposable.Create(() =>
            {
                _active = false;
            }).DisposeWith(disposables);

            RefreshCommand.Execute().Subscribe();
        });
    }

    public ViewModelActivator Activator { get; } = new();

    public bool IsValid
    {
        get => _valid;
        private set => this.RaiseAndSetIfChanged(ref _valid, value);
    }

    public AddonRoot AddonRoot { get; }

    public bool IsRefreshing
    {
        get => _refreshing;
        private set => this.RaiseAndSetIfChanged(ref _refreshing, value);
    }

    public ReadOnlyObservableCollection<AddonConflictingDetailsViewModel> ConflictingDetailsViewModels => _conflictingDetailsViewModelsReadOnly;

    public IEnumerable<ConflictingFileWithAddonsViewModel> ConflictingFileWithAddonsViewModels
    {
        get => _conflictingFileWithAddonsViewModels;
        private set => this.RaiseAndSetIfChanged(ref _conflictingFileWithAddonsViewModels, value);
    }

    public ReactiveCommand<Unit, Unit> RefreshCommand { get; }

    public Interaction<Exception, Unit> ShowExceptionInteraction { get; } = new();

    public void Dispose()
    {
        if (!_disposed)
        {
            IsValid = false;

            _conflictingDetailsViewModels.Dispose();

            _cts.Cancel();
            _cts.Dispose();

            _disposed = true;
        }
    }

    private async Task RefreshAsync()
    {
        this.ThrowIfInvalid();

        if (IsRefreshing)
        {
            return;
        }

        IsRefreshing = true;
        try
        {
            _conflictingDetailsViewModels.Clear();
            ConflictingFileWithAddonsViewModels = [];

            var cancellationToken = _cts.Token;
            var addonRoot = AddonRoot;

            AddonConflictResult conflictResult;
            try
            {
                conflictResult = await addonRoot.CheckAddonConflictsAsync().WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (_active)
                {
                    await ShowExceptionInteraction.Handle(ex);
                }
                return;
            }

            if (!IsValid)
            {
                return;
            }

            _conflictingDetailsViewModels.Reset(
                conflictResult.ConflictingAddons.Select(addon => new AddonConflictingDetailsViewModel(addon)));
            ConflictingFileWithAddonsViewModels = conflictResult.ConflictingFiles
                .Select(file => new ConflictingFileWithAddonsViewModel(file, addonRoot, conflictResult.GetConflictingAddons(file).Select(addon => addon.Id)))
                .ToArray();
        }
        finally
        {
            IsRefreshing = false;
        }
    }
}