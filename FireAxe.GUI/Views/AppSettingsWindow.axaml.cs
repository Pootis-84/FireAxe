using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using FireAxe.ViewModels;
using ReactiveUI;
using System.Reactive.Disposables;
using ReactiveUI.Avalonia;

namespace FireAxe.Views;

public partial class AppSettingsWindow : ReactiveWindow<AppSettingsViewModel>
{
    public AppSettingsWindow()
    {
        InitializeComponent();

        this.WhenActivated((CompositeDisposable disposables) =>
        {

        });

        this.RegisterViewModelConnection((viewModel, disposables) =>
        {

        });
    }
}
