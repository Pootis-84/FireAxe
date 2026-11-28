using Avalonia.Controls;
using System;

namespace FireAxe.Views;

public partial class SteamGuardWindow : Window
{
    public SteamGuardWindow()
    {
        InitializeComponent();

        okButton.Click += (sender, args) => Close(Code.Length == 0 ? null : Code);
        cancelButton.Click += (sender, args) => Close(null);
    }

    public string Prompt
    {
        get => promptTextBlock.Text ?? "";
        set => promptTextBlock.Text = value;
    }

    public string Code
    {
        get => (codeBox.Text ?? "").Trim();
        set => codeBox.Text = value;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        codeBox.Focus();
    }
}