using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace ApplyFlow.Desktop.Browser;

/// <summary>
/// A borderless window over the job pane. The UI is a web page too, and WPF cannot place one WebView2 on top of another
/// inside the same window.
/// </summary>
internal sealed class BrowserOverlay : Window
{
    private const double OffScreen = -32000;

    public Grid Host { get; } = new();

    public BrowserOverlay()
    {
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = System.Windows.Media.Brushes.White;
        Content = Host;
        Width = 1;
        Height = 1;
        Left = OffScreen;
        Top = OffScreen;
    }

    /// <summary>Takes real screen pixels. WPF units depend on the screen a window is on, so they go wrong between two screens.</summary>
    public void Place(System.Windows.Point topLeft, System.Windows.Point bottomRight)
    {
        const uint noZOrder = 0x0004, noActivate = 0x0010;
        var widthPx = Math.Max(1, (int)Math.Round(bottomRight.X - topLeft.X));
        var heightPx = Math.Max(1, (int)Math.Round(bottomRight.Y - topLeft.Y));
        if (!IsVisible) Show();
        // Keep WPF's layout size in step with the HWND. WebView2 follows the WPF size, and a stale 1×1 layout
        // makes the page paint wider than the pane, which looks clipped and slower than Electron.
        var dpi = VisualTreeHelper.GetDpi(this);
        Width = widthPx / dpi.DpiScaleX;
        Height = heightPx / dpi.DpiScaleY;
        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero,
            (int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y), widthPx, heightPx, noZOrder | noActivate);
    }

    public void Park()
    {
        if (IsVisible) Hide();
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
