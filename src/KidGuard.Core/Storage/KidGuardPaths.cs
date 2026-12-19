namespace KidGuard.Core.Storage;

/// <summary>
/// 绿色便携版路径管理：
/// 配置文件位于 &lt;AppRoot&gt;\config.json，运行数据与日志全部位于 &lt;AppRoot&gt;\data\ 内。
/// 若传入显式 rootDir（如单元测试），则直接使用该目录。
/// </summary>
public sealed class KidGuardPaths
{
    public const string DefaultPipeName = "KidGuard.Control.v1";

    public string RootDir { get; }
    public string DataDir { get; }
    public string ConfigPath => Path.Combine(RootDir, "config.json");
    public string ExampleConfigPath => Path.Combine(RootDir, "config.example.json");
    public string StatePath => Path.Combine(DataDir, "state.json");
    public string PendingReportsPath => Path.Combine(DataDir, "pending_reports.json");
    public string DelayedAlertsPath => Path.Combine(DataDir, "delayed_alerts.json");
    public string ExitMarkerPath => Path.Combine(DataDir, "graceful_exit.json");
    public string ServiceRunningFlagPath => Path.Combine(DataDir, "service_running.flag");
    public string TempDir => Path.Combine(DataDir, "temp");
    public string LogDir => Path.Combine(DataDir, "logs");

    public KidGuardPaths(string? rootDir = null)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
        {
            RootDir = ResolvePortableRootDir();
            DataDir = Path.Combine(RootDir, "data");
        }
        else
        {
            RootDir = rootDir;
            DataDir = rootDir;
        }
    }

    /// <summary>
    /// 识别便携版软件根目录：
    /// - 绿色版单目录布局：直接使用 exe 所在目录
    /// - 兼容旧的 Service/ 或 Agent/ 双子目录布局：返回共同父目录
    /// </summary>
    public static string ResolvePortableRootDir()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var info = new DirectoryInfo(baseDir);

        if (info.Name.Equals("Service", StringComparison.OrdinalIgnoreCase)
            || info.Name.Equals("Agent", StringComparison.OrdinalIgnoreCase))
        {
            var parent = info.Parent;
            if (parent is not null)
            {
                var otherName = info.Name.Equals("Service", StringComparison.OrdinalIgnoreCase) ? "Agent" : "Service";
                if (Directory.Exists(Path.Combine(parent.FullName, otherName))
                    || File.Exists(Path.Combine(parent.FullName, "config.json")))
                {
                    return parent.FullName;
                }
            }
        }

        return baseDir;
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(LogDir);
    }

    public string ResolveConfigPathForLoad()
    {
        if (File.Exists(ConfigPath))
            return ConfigPath;

        var legacyInConfig = Path.Combine(RootDir, "config", "appsettings.json");
        if (File.Exists(legacyInConfig))
            return legacyInConfig;

        var baseConfig = Path.Combine(AppContext.BaseDirectory, "config.json");
        if (File.Exists(baseConfig))
            return baseConfig;

        return ConfigPath;
    }

    public void AppendLog(string source, string message)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            var file = Path.Combine(LogDir, $"{DateTime.Now:yyyy-MM-dd}.log");
            var line = $"[{DateTime.Now:HH:mm:ss}] [{source}] {message}{Environment.NewLine}";
            File.AppendAllText(file, line);
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
