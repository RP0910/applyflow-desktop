using System.Runtime.InteropServices;
using System.Text;

namespace ApplyFlow.Desktop.Claude;

/// <summary>
/// Window calls on Chrome's windows. Ported from win32Embed.ts, which needed a PowerShell helper because Electron cannot call
/// user32 itself. Use <see cref="RunAsync{T}"/>: a call to another program's window waits for that program.
/// </summary>
internal static class Win32
{
    public sealed record WindowInfo(IntPtr Handle, int Left, int Top, int Width, int Height, string Title);

    /// <summary>How much of Chrome's window is not the page: its own title bar and borders.</summary>
    public sealed record Inset(int Left, int Top, int Right, int Bottom);

    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static async Task<T> RunAsync<T>(Func<T> call)
    {
        await OneAtATime.WaitAsync();
        try { return await Task.Run(call); }
        finally { OneAtATime.Release(); }
    }

    public static Task RunAsync(Action call) => RunAsync(() =>
    {
        call();
        return true;
    });

    public static List<WindowInfo> ChromeWindows(int processId)
    {
        var found = new List<WindowInfo>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != processId || ClassName(window) != "Chrome_WidgetWin_1" || !GetWindowRect(window, out var r)) return true;
            if (r.Right - r.Left >= 200 && r.Bottom - r.Top >= 200)
                found.Add(new WindowInfo(window, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, WindowTitle(window)));
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Makes a top-level window a child of another window, without its frame.</summary>
    public static void Embed(IntPtr window, IntPtr parent)
    {
        const long caption = 0x00C00000, thickFrame = 0x00040000, popup = 0x80000000, child = 0x40000000;
        var style = GetWindowLongPtr(window, GwlStyle).ToInt64();
        SetWindowLongPtr(window, GwlStyle, new IntPtr(style & ~(caption | thickFrame | popup) | child));
        SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, NoSize | NoMove | NoZOrder | FrameChanged | NoActivate);
        if (SetParent(window, parent) == IntPtr.Zero && Marshal.GetLastWin32Error() is var error and not 0)
            throw new System.ComponentModel.Win32Exception(error);
    }

    public static void Place(IntPtr window, int x, int y, int width, int height) => MoveWindow(window, x, y, Math.Max(0, width), Math.Max(0, height), true);

    public static void Crop(IntPtr window, int left, int top, int right, int bottom) => SetWindowRgn(window, CreateRectRgn(left, top, right, bottom), true);

    public static void ShowWithoutFocus(IntPtr window) => ShowWindow(window, 8);

    /// <summary>Puts an embedded window above the other windows inside its parent.</summary>
    public static void Raise(IntPtr window)
    {
        const uint previousSibling = 3;
        if (GetWindow(window, previousSibling) != IntPtr.Zero) SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
    }

    /// <summary>Null while Chrome has not drawn a page in this window yet.</summary>
    public static Inset? PageInset(IntPtr window)
    {
        if (!GetWindowRect(window, out var outer)) return null;
        var page = new Rect();
        long largest = 0;
        EnumChildWindows(window, (child, _) =>
        {
            if (ClassName(child) != "Chrome_RenderWidgetHostHWND" || !IsWindowVisible(child) || !GetWindowRect(child, out var r)) return true;
            var area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
            if (area <= largest) return true;
            largest = area;
            page = r;
            return true;
        }, IntPtr.Zero);
        return largest == 0 ? null : new Inset(page.Left - outer.Left, page.Top - outer.Top, outer.Right - page.Right, outer.Bottom - page.Bottom);
    }

    /// <summary>
    /// Gives an embedded window the keyboard while its host is in front. Windows does not move the focus into a window of
    /// another program when it is clicked, so typing would go to the host.
    /// </summary>
    public static void FocusEmbedded(IntPtr window)
    {
        const uint root = 2;
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero || GetAncestor(window, root) != front) return;
        var frontThread = GetWindowThreadProcessId(front, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(frontThread, ref info) && (info.Focus == window || IsChild(window, info.Focus))) return;
        var me = GetCurrentThreadId();
        var pageThread = GetWindowThreadProcessId(window, out _);
        AttachThreadInput(me, frontThread, true);
        if (pageThread != frontThread) AttachThreadInput(me, pageThread, true);
        SetFocus(window);
        if (pageThread != frontThread) AttachThreadInput(me, pageThread, false);
        AttachThreadInput(me, frontThread, false);
    }

    public static void BringToFront(IntPtr window, IntPtr owner)
    {
        const int ownerSlot = -8, restore = 9;
        const uint showWindow = 0x0040;
        const byte alt = 0x12;
        IntPtr topmost = new(-1), notTopmost = new(-2);
        if (owner != IntPtr.Zero) SetWindowLongPtr(window, ownerSlot, owner);
        ShowWindow(window, restore);
        SetWindowPos(window, topmost, 0, 0, 0, 0, NoSize | NoMove | showWindow);
        SetWindowPos(window, notTopmost, 0, 0, 0, 0, NoSize | NoMove | showWindow);
        // Windows lets a program change the front window only after input. A tap of Alt counts as input.
        keybd_event(alt, 0, 0, UIntPtr.Zero);
        keybd_event(alt, 0, 2, UIntPtr.Zero);
        BringWindowToTop(window);
        SetForegroundWindow(window);
    }

    public static void HideFromTaskbar(IntPtr window)
    {
        const int extendedStyle = -20;
        const long toolWindow = 0x00000080, appWindow = 0x00040000;
        ShowWindow(window, 0);
        SetWindowLongPtr(window, extendedStyle, new IntPtr(GetWindowLongPtr(window, extendedStyle).ToInt64() & ~appWindow | toolWindow));
        ShowWindow(window, 4);
    }

    /// <summary>Screen pixels of a window, or null when it is gone.</summary>
    public static WindowInfo? Bounds(IntPtr window)
    {
        if (window == IntPtr.Zero || !GetWindowRect(window, out var r)) return null;
        return new WindowInfo(window, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, WindowTitle(window));
    }

    private static string WindowTitle(IntPtr window)
    {
        var title = new StringBuilder(512);
        GetWindowText(window, title, title.Capacity);
        return title.ToString();
    }

    private static string ClassName(IntPtr window)
    {
        var name = new StringBuilder(256);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    private const int GwlStyle = -16;
    private const uint NoSize = 0x0001, NoMove = 0x0002, NoZOrder = 0x0004, NoActivate = 0x0010, FrameChanged = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretRect;
    }

    private delegate bool EnumProc(IntPtr window, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder title, int length);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint relation);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint which);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
