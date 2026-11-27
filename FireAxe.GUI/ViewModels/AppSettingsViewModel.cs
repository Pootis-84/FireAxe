using ReactiveUI;
using System;
using System.Collections.Generic;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using FireAxe.Resources;
using System.IO;
using Serilog;

namespace FireAxe.ViewModels;

public class AppSettingsViewModel : ViewModelBase, IActivatableViewModel
{
    private readonly AppSettings _settings;
    private readonly MainWindowViewModel _mainWindowViewModel;

    private readonly IEnumerable<string?> _languageItemsSource;

    private bool _addonRootNotNull = false;

    public AppSettingsViewModel(AppSettings settings, MainWindowViewModel mainWindowViewModel)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(mainWindowViewModel);
        _settings = settings;
        _mainWindowViewModel = mainWindowViewModel;

        _languageItemsSource = [null, .. CultureManager.SupportedCultureStrings];

        this.WhenActivated((CompositeDisposable disposables) =>
        {
            _mainWindowViewModel.WhenAnyValue(x => x.AddonRoot)
                .Subscribe(addonRoot => AddonRootNotNull = addonRoot is not null)
                .DisposeWith(disposables);
            Disposable.Create(() => AddonRootNotNull = false)
                .DisposeWith(disposables);

            _settings.WhenAnyValue(x => x.MaxRetainedBackupFileCount)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(MaxRetainedBackupFileCount)));
            _settings.WhenAnyValue(x => x.FileBackupIntervalMinutes)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(FileBackupIntervalMinutes)));
            _settings.WhenAnyValue(x => x.DownloadChunkCount)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(DownloadChunkCount)));
            _settings.WhenAnyValue(x => x.MaxConcurrentDownloads)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(MaxConcurrentDownloads)));
        });

        ShowSettingsFileCommand = ReactiveCommand.Create(() => Utils.ShowInFileExplorer(_settings.SettingsFilePath));
        OpenCustomAddonConflictIgnoringFilesDirectory = ReactiveCommand.Create(() =>
        {
            var dirPath = _settings.CustomAddonConflictIgnoringFilesDirectoryPath;
            try
            {
                Directory.CreateDirectory(dirPath);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during creating the directory: {Path}", dirPath);
                return;
            }
            try
            {
                var readmeFilePath = Path.Join(dirPath, "readme.txt");
                if (!FileSystemUtils.Exists(readmeFilePath))
                {
                    using var sourceStream = File.OpenRead(Path.Join(AppGlobal.ExportedAssetsDirectoryName, "CustomAddonConflictIgnoringFiles_ReadMe.asset"));
                    using var targetStream = File.Create(readmeFilePath);
                    sourceStream.CopyTo(targetStream);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Exception occurred during creating CustomAddonConflictIgnoringFiles readme file.");
            }
            Utils.ShowInFileExplorer(dirPath, openDir: true);
        });
        OpenBackupDirectoryCommand = ReactiveCommand.Create(() =>
        {
            if (_mainWindowViewModel.AddonRoot?.BackupDirectoryPath is { } path)
            {
                Utils.ShowInFileExplorer(path, openDir: true);
            }
        }, this.WhenAnyValue(x => x.AddonRootNotNull));
    }

    public ViewModelActivator Activator { get; } = new();

    public AppSettings Settings => _settings;

    public IEnumerable<string?> LanguageItemsSource => _languageItemsSource;

    public string MaxRetainedBackupFileCount
    {
        get => _settings.MaxRetainedBackupFileCount.ToString();
        set
        {
            if (!int.TryParse(value, out int count))
            {
                throw new ArgumentException(Texts.ValueMustBeInteger);
            }

            _settings.MaxRetainedBackupFileCount = count;
        }
    }

    public string FileBackupIntervalMinutes
    {
        get => _settings.FileBackupIntervalMinutes.ToString();
        set
        {
            if (!int.TryParse(value, out int minutes))
            {
                throw new ArgumentException(Texts.ValueMustBeInteger);
            }

            _settings.FileBackupIntervalMinutes = minutes;
        }
    }

    public string DownloadChunkCount
    {
        get => _settings.DownloadChunkCount.ToString();
        set
        {
            if (!int.TryParse(value, out int count))
            {
                throw new ArgumentException(Texts.ValueMustBeInteger);
            }

            _settings.DownloadChunkCount = count;
        }
    }

    public string MaxConcurrentDownloads
    {
        get => _settings.MaxConcurrentDownloads.ToString();
        set
        {
            if (!int.TryParse(value, out int count))
            {
                throw new ArgumentException(Texts.ValueMustBeInteger);
            }

            _settings.MaxConcurrentDownloads = count;
        }
    }

    public ReactiveCommand<Unit, Unit> ShowSettingsFileCommand { get; }

    public ReactiveCommand<Unit, Unit> OpenCustomAddonConflictIgnoringFilesDirectory { get; }

    public ReactiveCommand<Unit, Unit> OpenBackupDirectoryCommand { get; }

    private bool AddonRootNotNull
    {
        get => _addonRootNotNull;
        set => this.RaiseAndSetIfChanged(ref _addonRootNotNull, value);
    }
}
