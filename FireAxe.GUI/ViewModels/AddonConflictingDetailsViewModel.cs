using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using DynamicData;
using DynamicData.Binding;
using ReactiveUI;

namespace FireAxe.ViewModels;

public class AddonConflictingDetailsViewModel : ViewModelBase, IActivatableViewModel, IValidity
{
    private bool _isValid = true;

    private ReadOnlyObservableCollection<ConflictingAddonWithFilesViewModel> _conflictingAddonWithFilesViewModels = ReadOnlyObservableCollection<ConflictingAddonWithFilesViewModel>.Empty;
    private ReadOnlyObservableCollection<ConflictingFileWithAddonsViewModel> _conflictingFileWithAddonsViewModels = ReadOnlyObservableCollection<ConflictingFileWithAddonsViewModel>.Empty;

    public AddonConflictingDetailsViewModel(AddonNode addon)
    {
        ArgumentNullException.ThrowIfNull(addon);
        Addon = addon;

        this.WhenActivated((CompositeDisposable disposables) =>
        {
            var addon = Addon;
            addon.RegisterInvalidHandler(() => IsValid = false)
                .DisposeWith(disposables);
            if (!IsValid)
            {
                return;
            }

            var addonRoot = addon.Root;

            addon.ConflictingAddonIdsWithFiles
                .ToObservableChangeSet()
                .Transform(item => new ConflictingAddonWithFilesViewModel(addonRoot, item.AddonId, item.Files))
                .Bind(out ReadOnlyObservableCollection<ConflictingAddonWithFilesViewModel> conflictingAddonWithFilesViewModels)
                .Subscribe()
                .DisposeWith(disposables);
            ConflictingAddonWithFilesViewModels = conflictingAddonWithFilesViewModels;

            addon.ConflictingFilesWithAddonIds
                .ToObservableChangeSet()
                .Transform(item => new ConflictingFileWithAddonsViewModel(item.File, addonRoot, item.AddonIds))
                .Bind(out ReadOnlyObservableCollection<ConflictingFileWithAddonsViewModel> conflictingFileWithAddonsViewModels)
                .Subscribe()
                .DisposeWith(disposables);
            ConflictingFileWithAddonsViewModels = conflictingFileWithAddonsViewModels;

            Disposable.Create(() =>
            {
                ConflictingAddonWithFilesViewModels = ReadOnlyObservableCollection<ConflictingAddonWithFilesViewModel>.Empty;
                ConflictingFileWithAddonsViewModels = ReadOnlyObservableCollection<ConflictingFileWithAddonsViewModel>.Empty;
            }).DisposeWith(disposables);
        });

        IgnoreAllConflictingFilesCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            bool confirm = await ConfirmIgnoreAllConflictingFilesInteraction.Handle(Unit.Default);
            if (!confirm)
            {
                return;
            }

            IgnoreAllConflictingFiles();
        });
        RemoveAllConflictIgnoringFilesCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            bool confirm = await ConfirmRemoveAllConflictIgnoringFilesInteraction.Handle(Unit.Default);
            if (!confirm)
            {
                return;
            }

            var addon = Addon;
            if (addon is null)
            {
                return;
            }

            addon.ClearConflictIgnoringFiles();
        });
    }

    public ViewModelActivator Activator { get; } = new();

    public bool IsValid
    {
        get => _isValid;
        private set => this.RaiseAndSetIfChanged(ref _isValid, value);
    }

    public AddonNode Addon { get; }

    public ReadOnlyObservableCollection<ConflictingAddonWithFilesViewModel> ConflictingAddonWithFilesViewModels
    {
        get => _conflictingAddonWithFilesViewModels;
        private set => this.RaiseAndSetIfChanged(ref _conflictingAddonWithFilesViewModels, value); 
    }

    public ReadOnlyObservableCollection<ConflictingFileWithAddonsViewModel> ConflictingFileWithAddonsViewModels
    {
        get => _conflictingFileWithAddonsViewModels;
        private set => this.RaiseAndSetIfChanged(ref _conflictingFileWithAddonsViewModels, value);
    }

    public ReactiveCommand<Unit, Unit> IgnoreAllConflictingFilesCommand { get; }

    public ReactiveCommand<Unit, Unit> RemoveAllConflictIgnoringFilesCommand { get; }

    public Interaction<Unit, bool> ConfirmIgnoreAllConflictingFilesInteraction { get; } = new();

    public Interaction<Unit, bool> ConfirmRemoveAllConflictIgnoringFilesInteraction { get; } = new();

    public void IgnoreConflictingFile(string? file)
    {
        if (file is null)
        {
            return;
        }

        var addon = Addon;
        if (addon is null)
        {
            return;
        }

        addon.AddConflictIgnoringFile(file);
    }

    public void RemoveConflictIgnoringFile(string? file)
    {
        if (file is null)
        {
            return;
        }

        var addon = Addon;
        if (addon is null)
        {
            return;
        }

        addon.RemoveConflictIgnoringFile(file);
    }

    public void IgnoreAllConflictingFiles()
    {
        var addon = Addon;
        if (addon is null)
        {
            return;
        }

        string[] files = [.. addon.ConflictingFilesWithAddonIds.Select(item => item.File)];
        foreach (var file in files)
        {
            addon.AddConflictIgnoringFile(file);
        }
    }
}