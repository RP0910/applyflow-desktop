using System.ComponentModel;
using System.Diagnostics;

namespace ApplyFlow.Desktop.Host;

/// <summary>Hands files, folders and links to Windows.</summary>
internal static class Shell
{
    /// <summary>Opens it with its usual program. Returns "" or the reason it could not be opened.</summary>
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
