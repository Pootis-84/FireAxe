using Avalonia.Controls;
using FireAxe.ViewModels;
using ReactiveUI.Avalonia;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;

namespace FireAxe.Views;

public partial class GameManagementWindow : ReactiveWindow<GameManagementViewModel>
{
    public GameManagementWindow()
    {
        InitializeComponent();

        this.RegisterViewModelConnection((viewModel, disposables) =>
        {
            viewModel.CloseRequested += OnCloseRequested;
            Disposable.Create(() => viewModel.CloseRequested -= OnCloseRequested).DisposeWith(disposables);
        });
    }

    private void OnCloseRequested()
    {
        Close((object?)null);
    }
}
