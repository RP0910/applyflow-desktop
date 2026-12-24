using System.ComponentModel;
using System.Diagnostics;

namespace ApplyFlow.Desktop.Host;

internal static class Shell
{
    public static string Open(string target)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return "";
        }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return e.Message;
        }
    }

    public static void ShowInFolder(string path)
    {
        using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }
}
