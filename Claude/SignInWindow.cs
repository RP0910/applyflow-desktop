using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ApplyFlow.Desktop.Browser;

namespace ApplyFlow.Desktop.Claude;

/// <summary>
/// ApplyFlow's sign-in window: a header that says what is asked and which site is open, and Chrome's own Claude.ai page below.
/// The person signs in and answers any security check there; ApplyFlow does not. Ported from claudeSignInWindow.ts.
/// </summary>
internal sealed class SignInWindow : IDisposable
{
    private readonly Func<Window?> _owner;
    private readonly IntPtr _page;
    private readonly Func<string> _currentUrl;
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private readonly TextBlock _address = new() { Text = "claude.ai", TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ChildFrame _frame = new();
    private Window? _window;
    private Action? _onUserClose;
    private Win32.Inset? _inset;
    private bool _embedded;
    private bool _disposed;
    /// <summary>Goes up when the window is hidden, so an OpenAsync still in progress cannot show it again.</summary>
    private int _generation;
    private int _layoutPass;
    private (int Width, int Height) _laidOut;
    private readonly SemaphoreSlim _layoutLock = new(1, 1);

    public SignInWindow(Func<Window?> owner, IntPtr page, Func<string> currentUrl)
    {
        _owner = owner;
        _page = page;
        _currentUrl = currentUrl;
        _watch.Tick += async (_, _) => await WatchAsync();
    }

    /// <summary>False when Chrome's page could not be placed in the window. The window is then not shown.</summary>
    public async Task<bool> OpenAsync(Action onUserClose)
    {
        var generation = ++_generation;
        _onUserClose = onUserClose;
        var window = _window ??= Create();
        var first = !window.IsVisible;
        if (first) Center(window);
        window.Show();
        window.Activate();
        if (!_embedded)
        {
            try { await Win32.RunAsync(() => Win32.Embed(_page, _frame.Handle)); }
            catch (Win32Exception)
            {
                if (generation == _generation) Hide();
                return false;
            }
            _embedded = true;
        }
        if (generation != _generation) return false;
        await LayoutAsync();
        await FocusPageAsync();
        if (generation != _generation) return false;
        _watch.Start();
        return true;
    }

    public IntPtr Handle => _window is null ? IntPtr.Zero : new WindowInteropHelper(_window).Handle;

    public void BringToFront()
    {
        if (_window is null) return;
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Show();
        _window.Activate();
    }

    public void Hide()
    {
        _generation++;
        _watch.Stop();
        _onUserClose = null;
        _window?.Hide();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        _window?.Close();
    }

    private Window Create()
    {
        var header = new Border
        {
            Height = 56,
            Padding = new Thickness(16, 0, 16, 0),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFA, 0xFA, 0xFA)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE4, 0xE4, 0xE7)),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var row = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var address = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(12, 0, 0, 0),
            MaxWidth = 320,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xF0, 0xF2)),
            Child = _address,
        };
        DockPanel.SetDock(address, Dock.Right);
        row.Children.Add(address);
        row.Children.Add(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Sign in to Claude.ai", FontWeight = FontWeights.SemiBold, FontSize = 14 },
                new TextBlock
                {
                    Text = "ApplyFlow writes your resumes with your Claude.ai account. Finish signing in and any security check below; ApplyFlow never completes them for you.",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x52, 0x52, 0x5B)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            },
        });
        header.Child = row;
        DockPanel.SetDock(header, Dock.Top);

        var window = new Window
        {
            Title = "ApplyFlow — Sign in to Claude.ai",
            Width = 1100,
            Height = 860,
            MinWidth = 640,
            MinHeight = 520,
            Background = System.Windows.Media.Brushes.White,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Owner = _owner(),
            Content = new DockPanel { Children = { header, _frame } },
        };
        _frame.SizeChanged += (_, _) => QueueLayout();
        window.SizeChanged += (_, _) => QueueLayout();
        window.StateChanged += (_, _) => QueueLayout();
        window.DpiChanged += (_, _) => QueueLayout();
        window.Activated += async (_, _) =>
        {
            // The window's own controls get the focus first. Hand it to the page so typing works.
            await Task.Delay(30);
            await FocusPageAsync();
        };
        window.Closing += (_, e) =>
        {
            if (_disposed) return;
            // Closing would destroy Chrome's page with it. It is hidden and used again.
            e.Cancel = true;
            var closed = _onUserClose;
            Hide();
            closed?.Invoke();
        };
        return window;
    }

    private void Center(Window window)
    {
        var area = _owner() is { IsVisible: true, WindowState: not WindowState.Minimized } o ? new Rect(o.Left, o.Top, o.ActualWidth, o.ActualHeight) : SystemParameters.WorkArea;
        window.Left = area.Left + Math.Max(0, (area.Width - window.Width) / 2);
        window.Top = area.Top + Math.Max(0, (area.Height - window.Height) / 2);
    }

    private bool Shown => _embedded && _window is { IsVisible: true, WindowState: not WindowState.Minimized };

    /// <summary>
    /// Maximize and restore change the WPF size before the native host has caught up. Layout now, then again after
    /// the next render so Chrome's page fills the frame instead of leaving the old rectangle.
    /// </summary>
    private void QueueLayout()
    {
        var pass = ++_layoutPass;
        _ = LayoutSoonAsync(pass);
    }

    private async Task LayoutSoonAsync(int pass)
    {
        await LayoutAsync();
        if (_window is null || pass != _layoutPass) return;
        await _window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (pass != _layoutPass) return;
        await LayoutAsync();
        await _window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        if (pass != _layoutPass) return;
        await LayoutAsync();
    }

    /// <summary>Sizes Chrome's window so that its page fills the frame and its title bar and borders are cut off.</summary>
    private async Task LayoutAsync()
    {
        await _layoutLock.WaitAsync();
        try
        {
            if (!Shown) return;
            _inset ??= await Win32.RunAsync(() => Win32.PageInset(_page));
            for (var attempt = 0; attempt < 3 && Shown; attempt++)
            {
                var (width, height) = _frame.PixelSize();
                if (width < 2 || height < 2) return;
                var inset = _inset;
                await Win32.RunAsync(() =>
                {
                    if (inset is null)
                    {
                        Win32.Place(_page, 0, 0, width, height);
                    }
                    else
                    {
                        Win32.Place(_page, -inset.Left, -inset.Top, width + inset.Left + inset.Right, height + inset.Top + inset.Bottom);
                        Win32.Crop(_page, inset.Left, inset.Top, inset.Left + width, inset.Top + height);
                    }
                    Win32.ShowWithoutFocus(_page);
                    Win32.Raise(_page);
                });
                _laidOut = (width, height);
                if (_frame.PixelSize() == (width, height)) return;
            }
        }
        finally { _layoutLock.Release(); }
    }

    private async Task WatchAsync()
    {
        if (!Shown) return;
        _address.Text = Uri.TryCreate(_currentUrl(), UriKind.Absolute, out var u) && u.Scheme == "https" ? u.Host : "claude.ai";
        var size = _frame.PixelSize();
        var now = await Win32.RunAsync(() => Win32.PageInset(_page));
        if ((now != null && now != _inset) || size != _laidOut)
        {
            if (now != null) _inset = now;
            await LayoutAsync();
        }
        await FocusPageAsync();
    }

    private async Task FocusPageAsync()
    {
        if (Shown) await Win32.RunAsync(() => Win32.FocusEmbedded(_page));
    }

    /// <summary>An empty native window inside the WPF window, for Chrome's window to live in.</summary>
    private sealed class ChildFrame : HwndHost
    {
        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            const int child = 0x40000000, visible = 0x10000000, clipChildren = 0x02000000, center = 0x1, centerImage = 0x200;
            var handle = CreateWindowEx(0, "static", "Opening Claude.ai…", child | visible | clipChildren | center | centerImage, 0, 0, 0, 0, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            return handle == IntPtr.Zero ? throw new Win32Exception(Marshal.GetLastWin32Error()) : new HandleRef(this, handle);
        }

        protected override void DestroyWindowCore(HandleRef window) => DestroyWindow(window.Handle);

        public (int Width, int Height) PixelSize()
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var width = Math.Max(0, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
            var height = Math.Max(0, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
            // WPF's size is the frame the page must fill. The native host can still have the previous size after maximize or restore.
            if (width > 1 && height > 1) return (width, height);
            return Handle != IntPtr.Zero && GetClientRect(Handle, out var r) ? (r.Right, r.Bottom) : (0, 0);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ClientRect
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int extendedStyle, string className, string text, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out ClientRect rect);
    }
}
