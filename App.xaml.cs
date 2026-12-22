using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop;

public partial class App : System.Windows.Application
{
    private const string DataDirArgument = "--user-data-dir=";
    private static Mutex? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault(a => a.StartsWith(DataDirArgument, StringComparison.OrdinalIgnoreCase)) is { } folder)
            Paths.SetDataDir(folder[DataDirArgument.Length..]);

        // One ApplyFlow per data folder. A second start brings the first one to the front.
        var name = "ApplyFlow.Desktop." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Paths.DataDir.ToUpperInvariant())))[..16];
        _instance = new Mutex(true, name, out var isFirst);
        var focus = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Focus");
        if (!isFirst)
        {
            AllowSetForegroundWindow(-1);
            focus.Set();
            Shutdown();
            return;
        }

        // One failed event (a browser tab that just closed, a full disk) should be reported, not end the whole app.
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            System.Windows.MessageBox.Show($"Something went wrong: {error.Exception.Message}", Paths.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        var window = new MainWindow();
        MainWindow = window;
        new Thread(() =>
        {
            while (focus.WaitOne()) Dispatcher.BeginInvoke(window.FocusWindow);
        })
        { IsBackground = true }.Start();
        window.Show();
    }

    /// <summary>Windows only lets the program in front pass that right on. Without it the first window just blinks in the taskbar.</summary>
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
}
