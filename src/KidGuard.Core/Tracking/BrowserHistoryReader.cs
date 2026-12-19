using KidGuard.Core.Models;
using KidGuard.Core.Storage;
using Microsoft.Data.Sqlite;

namespace KidGuard.Core.Tracking;

public static class BrowserHistoryReader
{
    private static readonly DateTimeOffset WebKitEpoch = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>收集 Chromium（Edge / Chrome）在本次会话内新增的访问域名与停留时长</summary>
    public static List<WebsiteUsageEntry> CollectSessionWebsites(
        string? userLocalAppData,
        DateTimeOffset sessionStart,
        IReadOnlyDictionary<string, int> browserTitleSeconds,
        string tempDir)
    {
        var candidates = DiscoverHistoryFiles(userLocalAppData);
        if (candidates.Count == 0)
            return [];

        return CollectFromFiles(candidates, sessionStart, browserTitleSeconds, tempDir);
    }

    /// <summary>从指定 History SQLite 文件集合提取访问域名 + 时长（便于单元测试）</summary>
    public static List<WebsiteUsageEntry> CollectFromFiles(
        IEnumerable<string> historyFilePaths,
        DateTimeOffset sessionStart,
        IReadOnlyDictionary<string, int> browserTitleSeconds,
        string tempDir)
    {
        Directory.CreateDirectory(tempDir);
        var aggregated = new Dictionary<string, WebsiteUsageEntry>(StringComparer.OrdinalIgnoreCase);
        var startWebKitMicros = (sessionStart.ToUniversalTime() - WebKitEpoch).Ticks / 10;

        // 防止同一个窗口标题重复匹配累加到多个域名
        var unmatchedTitles = browserTitleSeconds
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        foreach (var file in historyFilePaths)
        {
            if (!File.Exists(file)) continue;

            var tempCopy = Path.Combine(tempDir, $"hist_{Guid.NewGuid():N}.db");
            try
            {
                CopyFileShared(file, tempCopy);
                ReadSingleHistoryDb(tempCopy, startWebKitMicros, aggregated, unmatchedTitles);
            }
            catch
            {
                // 单个浏览器 Profile 异常不影响其余统计
            }
            finally
            {
                AtomicJsonStore.TryDelete(tempCopy);
            }
        }

        return aggregated.Values
            .OrderByDescending(v => v.DurationSeconds)
            .ThenByDescending(v => v.Visits)
            .ToList();
    }

    private static void ReadSingleHistoryDb(
        string dbPath,
        long startWebKitMicros,
        Dictionary<string, WebsiteUsageEntry> aggregated,
        Dictionary<string, int> unmatchedTitles)
    {
        // Pooling=False 确保 Close/Dispose 后立即释放文件句柄，方便马上删除临时副本
        var connStr = $"Data Source={dbPath};Mode=ReadOnly;Pooling=False";
        using var conn = new SqliteConnection(connStr);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT u.url, u.title, COUNT(v.id) AS visit_count, COALESCE(SUM(v.visit_duration), 0) AS total_duration_us
            FROM visits v
            INNER JOIN urls u ON u.id = v.url
            WHERE v.visit_time >= $start
            GROUP BY u.url, u.title
            """;
        cmd.Parameters.AddWithValue("$start", startWebKitMicros);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var url = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var title = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var visits = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
            var durationMicros = reader.IsDBNull(3) ? 0L : reader.GetInt64(3);

            var domain = ExtractDomain(url);
            if (string.IsNullOrEmpty(domain)) continue;

            if (!aggregated.TryGetValue(domain, out var entry))
            {
                entry = new WebsiteUsageEntry { Domain = domain };
                aggregated[domain] = entry;
            }

            entry.Visits += visits;
            var sqliteSeconds = (int)Math.Max(0, durationMicros / 1_000_000L);

            // 若浏览器数据库自带时长则优先使用，同时若为 0 则尝试用前台窗口标题累计秒数回填
            if (sqliteSeconds > 0)
            {
                entry.DurationSeconds += sqliteSeconds;
            }
            else if (!string.IsNullOrWhiteSpace(title))
            {
                var matched = unmatchedTitles
                    .Where(kv => TitleMatches(kv.Key, title))
                    .ToList();
                foreach (var kv in matched)
                {
                    entry.DurationSeconds += kv.Value;
                    unmatchedTitles.Remove(kv.Key);
                }
            }
        }
    }

    private static bool TitleMatches(string windowTitle, string pageTitle)
    {
        var w = windowTitle.Trim();
        var p = pageTitle.Trim();
        if (p.Length < 2) return false;
        return w.Contains(p, StringComparison.OrdinalIgnoreCase)
            || (p.Length >= 6 && w.Length >= 6 && p.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractDomain(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return string.Empty;

        if (uri.Scheme is not ("http" or "https"))
            return string.Empty;

        return uri.Host.ToLowerInvariant();
    }

    private static List<string> DiscoverHistoryFiles(string? userLocalAppData)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(userLocalAppData))
        {
            roots.Add(userLocalAppData);
        }
        else
        {
            var usersDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "..", "Users");
            try
            {
                foreach (var dir in Directory.GetDirectories(Path.GetFullPath(usersDir)))
                {
                    var lad = Path.Combine(dir, "AppData", "Local");
                    if (Directory.Exists(lad)) roots.Add(lad);
                }
            }
            catch
            {
                // 忽略无权限目录
            }
        }

        var result = new List<string>();
        foreach (var localAppData in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddChromiumProfiles(Path.Combine(localAppData, "Microsoft", "Edge", "User Data"), result);
            AddChromiumProfiles(Path.Combine(localAppData, "Google", "Chrome", "User Data"), result);
        }

        return result;
    }

    private static void AddChromiumProfiles(string userDataDir, List<string> output)
    {
        if (!Directory.Exists(userDataDir)) return;

        var defaultHist = Path.Combine(userDataDir, "Default", "History");
        if (File.Exists(defaultHist)) output.Add(defaultHist);

        try
        {
            foreach (var dir in Directory.GetDirectories(userDataDir, "Profile *"))
            {
                var p = Path.Combine(dir, "History");
                if (File.Exists(p)) output.Add(p);
            }
        }
        catch
        {
            // 忽略
        }
    }

    private static void CopyFileShared(string source, string destination)
    {
        using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }
}
