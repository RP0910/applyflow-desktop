using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace ApplyFlow.Desktop.Browser;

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

    public void Place(System.Windows.Point topLeft, System.Windows.Point bottomRight)
    {
        const uint noZOrder = 0x0004, noActivate = 0x0010;
        var widthPx = Math.Max(1, (int)Math.Round(bottomRight.X - topLeft.X));
        var heightPx = Math.Max(1, (int)Math.Round(bottomRight.Y - topLeft.Y));
        if (!IsVisible) Show();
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

    public void ParkOffscreen()
    {
        if (!IsVisible) Show();
        Width = 1100;
        Height = 800;
        Left = OffScreen;
        Top = OffScreen;
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
