using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace ApplyFlow.Desktop.Browser;

internal static class ScriptDialogs
{
    public static void Handle(CoreWebView2 core, Func<Window?> owner)
    {
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.ScriptDialogOpening += (_, e) =>
        {
            if (e.Kind is CoreWebView2ScriptDialogKind.Beforeunload or CoreWebView2ScriptDialogKind.Alert)
            {
                e.Accept();
                return;
            }
            var deferral = e.GetDeferral();
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                try { Show(e, owner()); }
                finally { deferral.Complete(); }
            });
        };
    }

    private static void Show(CoreWebView2ScriptDialogOpeningEventArgs e, Window? owner)
    {
        var title = Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) ? u.Host : Host.Paths.AppName;
        if (e.Kind == CoreWebView2ScriptDialogKind.Prompt)
        {
            if (AskText(title, e.Message, e.DefaultText, owner) is not { } text) return;
            e.ResultText = text;
            e.Accept();
            return;
        }
        var buttons = e.Kind == CoreWebView2ScriptDialogKind.Confirm ? MessageBoxButton.OKCancel : MessageBoxButton.OK;
        var answer = owner is null
            ? System.Windows.MessageBox.Show(e.Message, title, buttons)
            : System.Windows.MessageBox.Show(owner, e.Message, title, buttons);
        if (answer == MessageBoxResult.OK) e.Accept();
    }

    private static string? AskText(string title, string message, string text, Window? owner)
    {
        var input = new System.Windows.Controls.TextBox { Text = text, Margin = new Thickness(0, 8, 0, 12) };
        var ok = new System.Windows.Controls.Button { Content = "OK", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    input,
                    new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Children = { ok, cancel } },
                },
            },
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        input.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text : null;
    }
}
