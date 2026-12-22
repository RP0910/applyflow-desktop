namespace ApplyFlow.Desktop.Host;

internal static class Paths
{
    public const string AppName = "ApplyFlow";
    public const string SettingsKey = "applyflow.settings.v1";
    public const string SecretKey = "applyflow.secret.anthropicApiKey.enc";
    public const string RemindersKey = "applyflow.reminders";
    public const string LastSearchKey = "applyflow.dice.lastSearchUrl";
    public const string TrayHintKey = "applyflow.trayHintShown";
    public const string JobrightHome = "https://jobright.ai/jobs/recommend";
    public const string DiceHome = "https://www.dice.com/";
    public const string DiceSearchHome = "https://www.dice.com/jobs";

    /// <summary>The project's version number, so it is written in one place (ApplyFlow.csproj).</summary>
    public static string Version { get; } = typeof(Paths).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Developer tools and test switches are only for builds made with -c Debug.</summary>
#if DEBUG
    public static bool IsDevelopment => true;
#else
    public static bool IsDevelopment => false;
#endif

    public static string DataDir { get; private set; } = DefaultDataDir();
    public static string RendererDir => Path.Combine(AppContext.BaseDirectory, "www");
    public static string AssetsDir => Path.Combine(AppContext.BaseDirectory, "Assets");
    public static string IconPath => Path.Combine(AppContext.BaseDirectory, "icon.ico");

    /// <summary>Written by the Electron version of ApplyFlow. Holds the key its saved secrets are encrypted with.</summary>
    public static string ElectronLocalState => Path.Combine(DataDir, "Local State");

    public static void SetDataDir(string dir)
    {
        DataDir = Path.GetFullPath(dir);
        Directory.CreateDirectory(DataDir);
    }

    public static string DefaultDataDir()
    {
        var fromEnv = Environment.GetEnvironmentVariable("APPLYFLOW_USER_DATA");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return Path.GetFullPath(fromEnv);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);
    }

    public static string DocumentsDir() => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
}
