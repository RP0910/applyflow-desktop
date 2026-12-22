using System.Windows;
using ApplyFlow.Desktop.Host;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ApplyFlow.Desktop.Browser;

/// <summary>
/// A real window for window.open(). It is handed back to the page that asked, so that page can steer it and hear from it.
/// Sign-in with Google, Microsoft or LinkedIn needs that link; opening the address in a separate tab breaks it.
/// </summary>
internal sealed class PopupWindow : Window
{
    private const double OffScreen = -32000;
    private readonly WebView2 _view = new();

    public PopupWindow(Window? owner, double width, double height, bool hidden)
    {
        Title = Paths.AppName;
        Width = width;
        Height = height;
        Content = _view;
        Owner = owner;
        ShowInTaskbar = !hidden;
        ShowActivated = !hidden;
        // A WebView2 only starts in a window that is shown, so a hidden pop-up waits outside the screen.
        WindowStartupLocation = hidden || owner is null ? WindowStartupLocation.Manual : WindowStartupLocation.CenterOwner;
        if (hidden) Left = Top = OffScreen;
        Closed += (_, _) => _view.Dispose();
    }

    public bool IsClosed { get; private set; }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        base.OnClosed(e);
    }

    public async Task<CoreWebView2> StartAsync(CoreWebView2Environment environment)
    {
        Show();
        await _view.EnsureCoreWebView2Async(environment);
        var core = _view.CoreWebView2;
        core.WindowCloseRequested += (_, _) => Close();
        core.DocumentTitleChanged += (_, _) => Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? Paths.AppName : core.DocumentTitle;
        return core;
    }

    public void Reveal()
    {
        var area = Owner is { WindowState: not WindowState.Minimized } o ? new Rect(o.Left, o.Top, o.ActualWidth, o.ActualHeight) : SystemParameters.WorkArea;
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        ShowInTaskbar = true;
        Activate();
    }
}
