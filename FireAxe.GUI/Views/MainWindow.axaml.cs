using Avalonia.Controls;
using Avalonia.Threading;
using FireAxe.ViewModels;
using FireAxe.Resources;
using ReactiveUI;
using System;
using System.Reactive.Disposables;
using System.Reactive;
using MsBox.Avalonia;
using MsBox.Avalonia.Models;
using ReactiveUI.Avalonia;
using System.Reactive.Disposables.Fluent;

namespace FireAxe.Views;

public partial class MainWindow : ReactiveWindow<MainWindowViewModel>
{
    private WindowReference<CheckingUpdateWindow>? _checkingUpdateWindow = null;

    public MainWindow()
    {
        InitializeComponent();

        this.WhenAnyValue(x => x.ViewModel)
            .Subscribe(viewModel =>
            {
                if (viewModel is null)
                {
                    return;
                }

                var settings = viewModel.AppSettings;
                if (settings.MainWindowWidth is { } width)
                {
                    Width = width;
                }
                if (settings.MainWindowHeight is { } height)
                {
                    Height = height;
                }
            });
        this.WhenAnyValue(x => x.Width)
            .Subscribe(width =>
            {
                if (ViewModel is { } viewModel)
                {
                    if (WindowState == WindowState.Normal)
                    {
                        viewModel.AppSettings.MainWindowWidth = width;
                    }
                }
            });
        this.WhenAnyValue(x => x.Height)
            .Subscribe(height =>
            {
                if (ViewModel is { } viewModel)
                {
                    if (WindowState == WindowState.Normal)
                    {
                        viewModel.AppSettings.MainWindowHeight = height;
                    }
                }
            });
        this.WhenAnyValue(x => x.WindowState)
            .Subscribe(windowState => ViewModel?.AppSettings.IsMainWindowMaximized = windowState == WindowState.Maximized);

        this.WhenActivated((CompositeDisposable disposables) =>
        {
            this.WhenAnyValue(x => x.ViewModel)
                .Subscribe(viewModel =>
                {
                    if (viewModel is null)
                    {
                        return;
                    }

                    var settings = viewModel.AppSettings;
                    if (settings.IsMainWindowMaximized)
                    {
                        WindowState = WindowState.Maximized;
                    }
                })
                .DisposeWith(disposables);

            ViewModel?.InitIfNot();
        });

        this.RegisterViewModelConnection(ConnectViewModel);
    }

    private void ConnectViewModel(MainWindowViewModel viewModel, CompositeDisposable disposables)
    {
        BuildGameMenu(viewModel);

        viewModel.ChooseOpenDirectoryInteraction.RegisterHandler(async (context) =>
        {
            string title = Texts.SelectAddonDirectoryForGame.FormatNoThrow(context.Input.DisplayName);
            context.SetOutput(await CommonMessageBoxes.ChooseDirectory(this, new ChooseDirectoryOptions { Title = title }));
        }).DisposeWith(disposables);
        viewModel.ChooseDirectoryInteraction.RegisterHandler(async (context) =>
        {
            context.SetOutput(await CommonMessageBoxes.ChooseDirectory(this, new ChooseDirectoryOptions { Title = context.Input }));
        }).DisposeWith(disposables);
        viewModel.ChooseAddonRootFileToImportInteraction.RegisterHandler(async context =>
        {
            context.SetOutput(await CommonMessageBoxes.ChooseFile(this, new ChooseFileOptions
            {
                Title = Texts.ImportAddonRootFile,
                FilePatterns = ["*.addonroot"]
            }));
        }).DisposeWith(disposables);
        viewModel.SaveAddonRootFileInteraction.RegisterHandler(async context =>
        {
            context.SetOutput(await CommonMessageBoxes.SaveFile(this, new SaveFileOptions
            {
                Title = Texts.SaveAddonRootFile,
                FilePatterns = ["*.addonroot"],
                DefaultFileExtension = ".addonroot"
            }));
        }).DisposeWith(disposables);

        viewModel.ShowAddonRootDeserializationExceptionInteraction.RegisterHandler(async context =>
        {
            await CommonMessageBoxes.ShowException(this, context.Input, Texts.AddonRootDeserializationExceptionMessage);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);

        viewModel.ShowImportResultInteraction.RegisterHandler(async context =>
        {
            var importResult = context.Input;
            var window = new AddonImportResultWindow
            {
                DataContext = new AddonImportResultViewModel(importResult)
            };
            await window.ShowDialog(this);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);
        viewModel.ShowImportErrorInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowException(this, context.Input, Texts.ImportErrorMessage);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);

        viewModel.ShowPushSuccessInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowInfo(this, Texts.PushSuccessMessage, Texts.Success);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);
        viewModel.ShowPushErrorInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowException(this, context.Input, Texts.PushErrorMessage);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);
        viewModel.ShowInvalidGamePathInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowInfo(this, string.Format(Texts.InvalidGamePathMessage, context.Input), Texts.Error);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);

        viewModel.ConfirmDeleteRedundantVpkFilesInteraction.RegisterHandler(async context =>
        {
            var report = context.Input;
            if (report.IsEmpty)
            {
                await CommonMessageBoxes.ShowInfo(this, Texts.WorkshopVpkAddonDeleteRedundantVpkFilesReportEmptyMessage);
                context.SetOutput(false);
                return;
            }
            var count = report.Files.Count;
            var totalFileSize = Utils.GetReadableBytes(report.TotalFileSize);
            bool confirm = await CommonMessageBoxes.Confirm(this, Texts.WorkshopVpkAddonDeleteRedundantVpkFilesReportConfirmMessage.FormatNoThrow(count, totalFileSize));
            context.SetOutput(confirm);
        }).DisposeWith(disposables);
        viewModel.ShowDeleteRedundantVpkFilesSuccessInteraction.RegisterHandler(async context =>
        {
            var report = context.Input;
            var count = report.Files.Count;
            var totalFileSize = Utils.GetReadableBytes(report.TotalFileSize);
            await CommonMessageBoxes.ShowInfo(this, Texts.WorkshopVpkAddonDeleteRedundantVpkFilesReportSuccessMessage.FormatNoThrow(count, totalFileSize));
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);

        viewModel.SteamGuardCodeInteraction.RegisterHandler(async context =>
        {
            var promptRequest = context.Input;
            var cancellationToken = promptRequest.CancellationToken;
            if (cancellationToken.IsCancellationRequested)
            {
                context.SetOutput(null);
                return;
            }

            var window = new SteamGuardWindow
            {
                Prompt = promptRequest.Request.Prompt
            };
            // The callback targets this window instance only, so a stale cancellation can never
            // close a later prompt. Closing on the dispatcher keeps the window operation on the UI
            // thread; ShowDialog below runs on that same thread, so the close is processed once the
            // dialog is actually open.
            var registration = cancellationToken.Register(() =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (window.IsVisible)
                    {
                        window.Close(null);
                    }
                });
            });
            try
            {
                // Cancellation can arrive between creating the window and registering above; do not
                // show a dialog whose download already stopped waiting.
                if (cancellationToken.IsCancellationRequested)
                {
                    context.SetOutput(null);
                    return;
                }
                context.SetOutput(await window.ShowDialog<string?>(this));
            }
            finally
            {
                registration.Dispose();
                if (window.IsVisible)
                {
                    window.Close(null);
                }
            }
        }).DisposeWith(disposables);

        viewModel.ShowExceptionInteraction.RegisterHandler(async context =>
        {
            await CommonMessageBoxes.ShowException(this, context.Input);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);

        var showCheckingUpdateWindow = () =>
        {
            if (_checkingUpdateWindow == null || _checkingUpdateWindow.Get() == null)
            {
                var window = new CheckingUpdateWindow();
                window.Closed += (sender, args) =>
                {
                    ViewModel?.CancelCheckUpdate();
                };
                _checkingUpdateWindow = new(window);
            }
            var checkingUpdateWindow = _checkingUpdateWindow.Get()!;
            checkingUpdateWindow.Show();
            checkingUpdateWindow.Activate();
        };
        var closeCheckingUpdateWindow = () =>
        {
            _checkingUpdateWindow?.Get()?.Close();
        };
        viewModel.ShowCheckingUpdateWindow += showCheckingUpdateWindow;
        viewModel.CloseCheckingUpdateWindow += closeCheckingUpdateWindow;
        Disposable.Create(() =>
        {
            viewModel.ShowCheckingUpdateWindow -= showCheckingUpdateWindow;
            viewModel.CloseCheckingUpdateWindow -= closeCheckingUpdateWindow;
        })
        .DisposeWith(disposables);

        viewModel.ShowCheckUpdateFailedInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowInfo(this, Texts.FailedToGetLatestVersion, Texts.Error);
            context.SetOutput(Unit.Default);
        })
        .DisposeWith(disposables);
        viewModel.ShowUpdateRequestInteraction.RegisterHandler(async (context) =>
        {
            var version = context.Input;
            var reply = UpdateRequestReply.None;
            var textIgnore = Texts.Ignore;
            var textGoToDownload = Texts.GoToDownload;
            var result = await MessageBoxManager.GetMessageBoxCustom(new MsBox.Avalonia.Dto.MessageBoxCustomParams()
            {
                ButtonDefinitions =
                [
                    new ButtonDefinition{ Name = textGoToDownload },
                    new ButtonDefinition{ Name = textIgnore }
                ],
                ContentTitle = Texts.Update,
                ContentMessage = string.Format(Texts.NewVersionAvailable, version),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            }).ShowWindowDialogAsync(this);
            if (result == textGoToDownload)
            {
                reply = UpdateRequestReply.GoToDownload;
            }
            else if (result == textIgnore)
            {
                reply = UpdateRequestReply.Ignore;
            }
            context.SetOutput(reply);
        })
        .DisposeWith(disposables);
        viewModel.ShowCurrentVersionLatestInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowInfo(this, Texts.CurrentVersionLatestMessage, Texts.Update);
            context.SetOutput(Unit.Default);
        })
        .DisposeWith(disposables);

        viewModel.ShowDontOpenGameAddonsDirectoryInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowInfo(this, Texts.DontOpenGameAddonsDirectory.FormatNoThrow(context.Input.DisplayName), Texts.Error);
            context.SetOutput(Unit.Default);
        })
        .DisposeWith(disposables);

        viewModel.GameMenuEntriesChanged += BuildGameMenu;
        Disposable.Create(() => viewModel.GameMenuEntriesChanged -= BuildGameMenu).DisposeWith(disposables);

        viewModel.ShowLibraryDirectoryMissingInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowInfo(this, Texts.LibraryDirectoryMissingMessage.FormatNoThrow(context.Input), Texts.Warning);
            context.SetOutput(Unit.Default);
        })
        .DisposeWith(disposables);

        viewModel.ConfirmLibraryGameMismatchInteraction.RegisterHandler(async (context) =>
        {
            context.SetOutput(await CommonMessageBoxes.Confirm(this, context.Input, Texts.Warning));
        })
        .DisposeWith(disposables);

        viewModel.ShowAutoDetectWorkshopItemLinkDialogInteraction.RegisterHandler(async (context) =>
        {
            var link = context.Input;
            bool confirm = await CommonMessageBoxes.Confirm(this, string.Format(Texts.AutoDetectWorkshopItemLinkDialogMessage, link), "");
            context.SetOutput(confirm);
        })
        .DisposeWith(disposables);

        viewModel.ShowWorkshopCollectionLinkDetectedInteraction.RegisterHandler(async (context) =>
        {
            var link = context.Input;
            await CommonMessageBoxes.ShowInfo(this, string.Format(Texts.WorkshopCollectionLinkDetectedMessage, link), Texts.Warning);
            context.SetOutput(Unit.Default);
        })
        .DisposeWith(disposables);

        viewModel.ShowRunGameFailedInteraction.RegisterHandler(async (context) =>
        {
            await CommonMessageBoxes.ShowError(this, context.Input, Texts.Error);
            context.SetOutput(Unit.Default);
        })
        .DisposeWith(disposables);

        viewModel.ShowCannotReadLaunchOptionsInteraction.RegisterHandler(async (context) =>
        {
            bool confirm = await CommonMessageBoxes.Confirm(this, Texts.CannotReadSteamLaunchOptionsMessage, Texts.Warning);
            context.SetOutput(confirm);
        })
        .DisposeWith(disposables);

        viewModel.ConfirmOpenHigherVersionFileInteraction.RegisterHandler(async (context) =>
        {
            var path = context.Input;
            bool confirm = await CommonMessageBoxes.Confirm(this, $"{Texts.ConfirmOpenHigherVersionFileMessage}\n({path})", Texts.Warning);
            context.SetOutput(confirm);
        })
        .DisposeWith(disposables);

        viewModel.ShowSaveAddonRootFileSuccessInteraction.RegisterHandler(async context =>
        {
            var filePath = context.Input;
            await CommonMessageBoxes.ShowInfo(this, Texts.SaveAddonRootFileSuccess.FormatNoThrow(filePath));
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);

        viewModel.ShowItemsRandomSelectedInteraction.RegisterHandler(async context =>
        {
            int count = context.Input;
            if (count == 0)
            {
                await CommonMessageBoxes.ShowInfo(this, Texts.NoItemRandomSelected);
            }
            else
            {
                await CommonMessageBoxes.ShowInfo(this, Texts.ItemsRandomSelectedWithCount.FormatNoThrow(count));
            }
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);

        viewModel.ConfirmDeleteAddonsWithMissingFilesInteraction.RegisterHandler(async context =>
        {
            int count = context.Input;
            bool confirm = await CommonMessageBoxes.Confirm(this, Texts.ConfirmDeleteAddonsWithMissingFilesWithCount.FormatNoThrow(count));
            context.SetOutput(confirm);
        }).DisposeWith(disposables);
        viewModel.ShowAddonsWithMissingFilesNotFoundInteraction.RegisterHandler(async context =>
        {
            await CommonMessageBoxes.ShowInfo(this, Texts.AddonsWithMissingFilesNotFound);
            context.SetOutput(Unit.Default);
        }).DisposeWith(disposables);
    }

    /// <summary>
    /// Rebuilds the Game menu from the view model. The menu lists exactly the games that have a
    /// library directory, plus the entry that opens the management window; a MenuItem can't mix
    /// generated and static children, so the items are built here.
    /// </summary>
    private void BuildGameMenu(MainWindowViewModel viewModel)
    {
        var menu = gameMenu;
        menu.Items.Clear();

        menu.Items.Add(new MenuItem
        {
            Header = Texts.Manage,
            Command = viewModel.OpenGameManagementWindowCommand,
        });
        menu.Items.Add(new Separator());

        foreach (var entry in viewModel.GameMenuEntries)
        {
            var item = new MenuItem
            {
                Header = entry.DisplayName,
                Command = entry.SelectCommand,
                Icon = entry.IsCurrent ? CurrentGameIcon() : null,
            };
            menu.Items.Add(item);
        }
    }

    private static Avalonia.Controls.Shapes.Path CurrentGameIcon()
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse("M9,16.17L4.83,12l-1.42,1.41L9,19 21,7l-1.41,-1.41z"),
            Width = 12,
            Height = 12,
            Stretch = Avalonia.Media.Stretch.Uniform,
        };
        return icon;
    }
}
