using KidGuard.Core.Config;
using KidGuard.Core.Engine;
using KidGuard.Core.Models;
using KidGuard.Core.Notifications;
using KidGuard.Core.Security;
using KidGuard.Core.Storage;
using KidGuard.Core.Tracking;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KidGuard.Core.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly string _tempRoot;

    public CoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "KidGuardTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // 忽略测试目录清理瞬时锁定
        }
    }

    private sealed class FakeNotifier : INotificationDispatcher
    {
        public bool HasAnyConfiguredChannel { get; set; } = true;
        public bool SupportsRemoteApproval { get; set; }
        public bool Online { get; set; } = true;
        public List<(string Title, string Body)> Sent { get; } = [];
        public string? LastRequestId { get; private set; }

        public Task<bool> SendToAllAsync(string title, string body, CancellationToken ct = default)
        {
            if (!Online) return Task.FromResult(false);
            Sent.Add((title, body));
            return Task.FromResult(true);
        }

        public Task<NotificationSendResult> SendApprovalRequestAsync(
            string requestId, string deviceName, int requestedMinutes, int[] presetMinutes, string reason, CancellationToken ct = default)
        {
            if (!Online) return Task.FromResult(new NotificationSendResult(false, Error: "offline"));
            LastRequestId = requestId;
            Sent.Add(($"[Approval]{deviceName}", $"{requestedMinutes}m {reason}"));
            return Task.FromResult(new NotificationSendResult(true, "100"));
        }

        public Task<IReadOnlyList<ApprovalDecision>> PollApprovalsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ApprovalDecision>>([]);
    }

    [Fact]
    public void OtpManager_Generates4Digits_OneTimeUse_AndLocksAfter5Failures()
    {
        var otp = new OtpManager(validMinutes: 5, cooldownSeconds: 60, maxAttempts: 5, lockoutMinutes: 10);
        var now = DateTimeOffset.Now;

        var (ok, code, _) = otp.IssueCode(now);
        Assert.True(ok);
        Assert.NotNull(code);
        Assert.Equal(4, code!.Length);
        Assert.All(code, ch => Assert.True(char.IsDigit(ch)));

        // 冷却期内禁止重复发送
        var (okAgain, _, _) = otp.IssueCode(now.AddSeconds(10));
        Assert.False(okAgain);

        // 正确验证一次后立即作废
        Assert.True(otp.Verify(code, now.AddSeconds(30)).Valid);
        Assert.False(otp.Verify(code, now.AddSeconds(31)).Valid);

        // 重新获取并触发 5 次错误锁定
        var (ok2, _, _) = otp.IssueCode(now.AddSeconds(70));
        Assert.True(ok2);
        for (int i = 0; i < 5; i++)
            Assert.False(otp.Verify("9999", now.AddSeconds(75 + i)).Valid);

        var (allowedDuringLock, _, _) = otp.IssueCode(now.AddSeconds(200));
        Assert.False(allowedDuringLock);
    }

    [Fact]
    public async Task SessionEngine_OneWayChannel_StartsImmediatelyAndSendsReportThenAutoCleans()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "oneway"));
        var cfg = new AppConfig();
        var notifier = new FakeNotifier { SupportsRemoteApproval = false, Online = true };
        var engine = new SessionEngine(paths, cfg, notifier);
        var t0 = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.FromHours(8));

        var (accepted, _) = await engine.SubmitTimeRequestAsync(25, "查资料", null, t0);
        Assert.True(accepted);

        var snap = engine.GetSnapshot(t0.AddSeconds(1));
        Assert.Equal(GuardPhase.Active, snap.Phase);
        Assert.Equal(25, snap.GrantedMinutes);
        Assert.Single(notifier.Sent);
        Assert.Contains("开始使用", notifier.Sent[0].Title);

        engine.RecordUsageDelta(new UsageDeltaPayload
        {
            AppSeconds = new Dictionary<string, int> { ["msedge"] = 120 }
        }, null);

        // 到达 25 分钟：结算报告并推送，成功后队列自动清理
        await engine.TickAsync(t0.AddMinutes(25));
        var after = engine.GetSnapshot(t0.AddMinutes(25));
        Assert.Equal(GuardPhase.Unauthorized, after.Phase);
        Assert.Equal(0, after.PendingReportCount);
        Assert.Contains(notifier.Sent, m => m.Title.Contains("本次使用统计报告") && m.Body.Contains("msedge"));
    }

    [Fact]
    public async Task SessionEngine_Offline_AllowsUnlimitedDuration_QueuesAndAutoCleansOnReconnect()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "offline"));
        var notifier = new FakeNotifier { Online = false };
        var engine = new SessionEngine(paths, new AppConfig { MaxCustomMinutes = 480 }, notifier);
        var t0 = DateTimeOffset.Now;

        // 连续两次离线申请都允许正常解锁，不限制次数和时长
        var (ok1, _) = await engine.SubmitTimeRequestAsync(120, "离线看课程", null, t0);
        Assert.True(ok1);
        Assert.True(engine.GetSnapshot(t0).IsOfflineGrant);
        Assert.Equal(120, engine.GetSnapshot(t0).GrantedMinutes);

        // 到时离线无法发送，保留待补报队列
        await engine.TickAsync(t0.AddMinutes(120));
        Assert.True(engine.GetSnapshot(t0.AddMinutes(120)).PendingReportCount >= 1);

        // 再次离线申请 90 分钟
        var (ok2, _) = await engine.SubmitTimeRequestAsync(90, "继续离线", null, t0.AddMinutes(121));
        Assert.True(ok2);
        Assert.Equal(90, engine.GetSnapshot(t0.AddMinutes(121)).GrantedMinutes);

        // 恢复联网后补发并自动清理
        notifier.Online = true;
        var flushed = await engine.FlushPendingReportsAsync();
        Assert.True(flushed >= 1);
        Assert.Equal(0, engine.GetSnapshot(t0.AddMinutes(122)).PendingReportCount);
    }

    [Fact]
    public async Task SessionEngine_DelayedAlert_CancelledByGracefulExitOrReboot_SentAfterGraceIfAlive()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "delay"));
        var cfg = new AppConfig { DelayedAlertGraceSeconds = 120 };
        var notifier = new FakeNotifier { Online = true };
        var engine = new SessionEngine(paths, cfg, notifier);
        var t0 = new DateTimeOffset(2026, 12, 19, 13, 0, 0, TimeSpan.FromHours(8));

        // 场景 A：正常关机 -> 取消延时告警不误报
        engine.ScheduleDelayedAlert("Watchdog", "Agent 退出", t0);
        engine.MarkGracefulExit("系统关机");
        Assert.Equal(0, await engine.FlushDueDelayedAlertsAsync(t0.AddMinutes(5)));
        Assert.Empty(notifier.Sent);

        // 场景 B：开机发现 BootTime 晚于告警创建时间 -> 自动作废不误报
        engine.ScheduleDelayedAlert("Watchdog", "Agent 退出", t0);
        var removed = engine.PurgeStaleDelayedAlertsOnStartup(t0.AddSeconds(30));
        Assert.Equal(1, removed);
        Assert.Equal(0, await engine.FlushDueDelayedAlertsAsync(t0.AddMinutes(5)));

        // 场景 C：电脑一直开着超过 120 秒 -> 正式发出异常终止告警
        engine.ScheduleDelayedAlert("Watchdog", "Agent 被强杀", t0);
        Assert.Equal(0, await engine.FlushDueDelayedAlertsAsync(t0.AddSeconds(60)));
        Assert.Equal(1, await engine.FlushDueDelayedAlertsAsync(t0.AddSeconds(121)));
        Assert.Single(notifier.Sent);
        Assert.Contains("异常终止", notifier.Sent[0].Title);

        // 场景 D：维护模式下暂停一切通知（延时告警与待发报告都不发送）
        notifier.Sent.Clear();
        engine.ScheduleDelayedAlert("Watchdog", "维护测试告警", t0);
        var (otpOk, _) = await engine.RequestMaintenanceOtpAsync(t0.AddSeconds(130));
        Assert.True(otpOk);
        var otpCode = System.Text.RegularExpressions.Regex.Match(notifier.Sent.Last().Body, @"\d{4}").Value;
        notifier.Sent.Clear();
        Assert.True(engine.VerifyOtpAndEnterMaintenance(otpCode, t0.AddSeconds(135)).Success);
        Assert.Equal(0, await engine.FlushDueDelayedAlertsAsync(t0.AddMinutes(10)));
        Assert.Equal(0, await engine.FlushPendingReportsAsync());
        Assert.Empty(notifier.Sent);
    }

    [Fact]
    public async Task SessionEngine_DetectsPreviousAbnormalServiceExit_AndMergesDiskDelayedAlerts()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "abnormal_svc"));
        var notifier = new FakeNotifier { Online = true };
        var engine = new SessionEngine(paths, new AppConfig { DelayedAlertGraceSeconds = 120 }, notifier);
        var bootTime = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.FromHours(8));
        var now = bootTime.AddMinutes(30);

        // 首次启动：无旧 flag，不报警，仅写入 flag
        Assert.False(engine.DetectPreviousAbnormalServiceExit(bootTime, now));
        Assert.True(File.Exists(paths.ServiceRunningFlagPath));

        // 模拟进程被强杀后重新启动（flag 仍在且时间 >= bootTime，无合法退出标记）
        var restarted = new SessionEngine(paths, new AppConfig { DelayedAlertGraceSeconds = 120 }, notifier);
        Assert.True(restarted.DetectPreviousAbnormalServiceExit(bootTime, now.AddSeconds(30)));
        Assert.Equal(1, await restarted.FlushDueDelayedAlertsAsync(now.AddSeconds(160)));
        Assert.Single(notifier.Sent);
        Assert.Contains("异常终止", notifier.Sent[0].Title);

        // 模拟 Agent 外部直接追加一条延时告警到磁盘，Service 必须能合并并发送
        notifier.Sent.Clear();
        var externalAlerts = new List<DelayedAlert>
        {
            new()
            {
                Source = "Agent外部",
                Message = "服务停止告警",
                CreatedAt = now.AddMinutes(5),
                SendAfter = now.AddMinutes(7)
            }
        };
        AtomicJsonStore.Save(paths.DelayedAlertsPath, externalAlerts);
        Assert.Equal(1, await restarted.FlushDueDelayedAlertsAsync(now.AddMinutes(8)));
        Assert.Single(notifier.Sent);
        Assert.Contains("服务停止告警", notifier.Sent[0].Body);
    }

    [Fact]
    public async Task SessionEngine_SilencesAllNotifications_WhenLoggedOffOrLocked_AndResumesOnUnlock()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "silent"));
        var notifier = new FakeNotifier { Online = true };
        var engine = new SessionEngine(paths, new AppConfig { UnauthWarnIntervalSeconds = 120, DelayedAlertGraceSeconds = 120 }, notifier);
        var t0 = new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.FromHours(8));

        // 进入 Win+L 锁屏 / 注销静音状态
        engine.SetSessionSilent(true, "Win+L 锁屏");
        engine.ScheduleDelayedAlert("Watchdog", "锁屏期间告警", t0);

        await engine.TickAsync(t0.AddMinutes(5));
        Assert.Equal(0, await engine.FlushDueDelayedAlertsAsync(t0.AddMinutes(5)));
        Assert.Equal(0, await engine.FlushPendingReportsAsync());
        Assert.Empty(notifier.Sent);

        // 解锁桌面后恢复通知
        engine.SetSessionSilent(false, "解锁桌面");
        await engine.TickAsync(t0.AddMinutes(6));
        Assert.Equal(1, await engine.FlushDueDelayedAlertsAsync(t0.AddMinutes(6)));
        Assert.True(notifier.Sent.Count >= 2);
    }

    [Fact]
    public async Task SessionEngine_BlocksNotifications_WhenLiveDesktopGuardReturnsFalse()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "live_guard"));
        var notifier = new FakeNotifier { Online = true };
        var desktopUnlocked = false;
        var engine = new SessionEngine(
            paths,
            new AppConfig { UnauthWarnIntervalSeconds = 120, DelayedAlertGraceSeconds = 120 },
            notifier,
            () => desktopUnlocked);

        var t0 = new DateTimeOffset(2026, 12, 19, 17, 40, 0, TimeSpan.FromHours(8));
        engine.ScheduleDelayedAlert("Watchdog", "锁屏期间待发", t0);

        // 未调用 SetSessionSilent，但实时检测为锁定/未登录/注销 -> 全部拦截且不递增提醒次数
        await engine.TickAsync(t0.AddMinutes(5));
        Assert.Equal(0, await engine.FlushDueDelayedAlertsAsync(t0.AddMinutes(5)));
        Assert.Equal(0, await engine.FlushPendingReportsAsync());
        Assert.Empty(notifier.Sent);
        Assert.Equal(0, engine.GetSnapshot(t0.AddMinutes(5)).WarnSequence);

        // 解锁后实时检测为 true -> 立即正常发送
        desktopUnlocked = true;
        await engine.TickAsync(t0.AddMinutes(6));
        Assert.Equal(1, await engine.FlushDueDelayedAlertsAsync(t0.AddMinutes(6)));
        Assert.Equal(1, engine.GetSnapshot(t0.AddMinutes(6)).WarnSequence);
        Assert.True(notifier.Sent.Count >= 2);
    }

    [Fact]
    public async Task SessionEngine_Reboot_PreservesActiveSessionAndElapsedUsage_AndSettlesIfExpired()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "reboot_keep"));
        var notifier = new FakeNotifier { Online = true };
        var engine = new SessionEngine(paths, new AppConfig(), notifier);
        var t0 = new DateTimeOffset(2026, 12, 19, 15, 0, 0, TimeSpan.FromHours(8));

        // 申请 60 分钟并使用 15 分钟记录了软件时长
        await engine.SubmitTimeRequestAsync(60, "上网课", null, t0);
        engine.RecordUsageDelta(new UsageDeltaPayload
        {
            AppSeconds = new Dictionary<string, int> { ["msedge"] = 900 }
        }, null);
        engine.PersistStateForReboot();

        // 模拟电脑重启（花 3 分钟，15:18 开机）：重新加载 state.json
        var afterReboot = new SessionEngine(paths, new AppConfig(), notifier);
        var snap = afterReboot.GetSnapshot(t0.AddMinutes(18));
        Assert.Equal(GuardPhase.Active, snap.Phase);
        Assert.Equal(60, snap.GrantedMinutes);
        Assert.Equal(42 * 60, snap.RemainingSeconds);

        // 若关机到超过原结束时间才开机（16:05）：自动结算并推送含之前记录的报告
        notifier.Sent.Clear();
        await afterReboot.TickAsync(t0.AddMinutes(65));
        Assert.Equal(GuardPhase.Unauthorized, afterReboot.GetSnapshot(t0.AddMinutes(65)).Phase);
        Assert.Contains(notifier.Sent, m => m.Title.Contains("本次使用统计报告") && m.Body.Contains("msedge"));
    }

    [Fact]
    public void BrowserHistoryReader_AggregatesDomainsWithVisitDurationAndTitleFallback_AndDeletesTempCopy()
    {
        var dbPath = Path.Combine(_tempRoot, "History");
        var tempCopyDir = Path.Combine(_tempRoot, "hist_tmp");
        var webKitEpoch = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var sessionStart = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.FromHours(8));
        var visitTime = (sessionStart.AddMinutes(5).ToUniversalTime() - webKitEpoch).Ticks / 10;

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE urls (id INTEGER PRIMARY KEY, url TEXT, title TEXT);
                CREATE TABLE visits (id INTEGER PRIMARY KEY, url INTEGER, visit_time INTEGER, visit_duration INTEGER);
                INSERT INTO urls (id, url, title) VALUES (1, 'https://www.bilibili.com/video/BV1', '科普视频 - 哔哩哔哩');
                INSERT INTO urls (id, url, title) VALUES (2, 'https://learn.microsoft.com/zh-cn/dotnet', 'Microsoft Learn 文档');
                INSERT INTO visits (id, url, visit_time, visit_duration) VALUES (1, 1, $t, 180000000);
                INSERT INTO visits (id, url, visit_time, visit_duration) VALUES (2, 2, $t, 0);
                """;
            cmd.Parameters.AddWithValue("$t", visitTime);
            cmd.ExecuteNonQuery();
        }

        var titles = new Dictionary<string, int>
        {
            ["Microsoft Learn 文档 - Microsoft Edge"] = 95
        };

        var results = BrowserHistoryReader.CollectFromFiles([dbPath], sessionStart, titles, tempCopyDir);

        Assert.Equal(2, results.Count);
        var bili = results.Single(r => r.Domain == "www.bilibili.com");
        Assert.Equal(1, bili.Visits);
        Assert.Equal(180, bili.DurationSeconds);

        var learn = results.Single(r => r.Domain == "learn.microsoft.com");
        Assert.Equal(1, learn.Visits);
        Assert.Equal(95, learn.DurationSeconds);

        // 确认临时副本已自动清理
        Assert.Empty(Directory.GetFiles(tempCopyDir));
    }

    [Fact]
    public async Task NamedPipeTransport_RoundTrip_SucceedsForCurrentUser()
    {
        var pipeName = "KidGuard.Test." + Guid.NewGuid().ToString("N")[..8];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = KidGuard.Core.Ipc.NamedPipeTransport.CreateServer(pipeName);

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(cts.Token);
            var utf8 = new System.Text.UTF8Encoding(false);
            using var reader = new StreamReader(server, utf8, false, 4096, true);
            using var writer = new StreamWriter(server, utf8, 4096, true) { AutoFlush = true };
            var line = await reader.ReadLineAsync(cts.Token);
            Assert.Contains("get_snapshot", line);
            await writer.WriteLineAsync("{\"success\":true,\"message\":\"pong\"}");
        }, cts.Token);

        var resp = await KidGuard.Core.Ipc.NamedPipeTransport.SendAsync(
            new IpcRequest { Command = IpcCommands.GetSnapshot },
            pipeName,
            timeoutMs: 3000,
            ct: cts.Token);

        Assert.True(resp is not null, $"SendAsync 返回 null：{KidGuard.Core.Ipc.NamedPipeTransport.LastSendError}");
        await serverTask;
        Assert.True(resp!.Success);
        Assert.Equal("pong", resp.Message);
    }

    [Fact]
    public async Task SessionEngine_CancelActiveOrPendingSession_FromMaintenance_ResetsToUnauthorizedAndNotifies()
    {
        var paths = new KidGuardPaths(Path.Combine(_tempRoot, "cancel_session"));
        var notifier = new FakeNotifier { SupportsRemoteApproval = false, Online = true };
        var engine = new SessionEngine(paths, new AppConfig(), notifier);
        var t0 = DateTimeOffset.Now;

        // 先申请 60 分钟（填错了）
        var (accepted, _) = await engine.SubmitTimeRequestAsync(60, "填错时长", null, t0);
        Assert.True(accepted);
        Assert.Equal(GuardPhase.Active, engine.GetSnapshot(t0).Phase);

        // 通过 4 位 OTP 进入维护模式
        var (otpOk, _) = await engine.RequestMaintenanceOtpAsync(t0.AddSeconds(10));
        Assert.True(otpOk);
        var otpMsg = notifier.Sent.Last().Body;
        var match = System.Text.RegularExpressions.Regex.Match(otpMsg, @"\d{4}");
        Assert.True(match.Success);
        Assert.True(engine.VerifyOtpAndEnterMaintenance(match.Value, t0.AddSeconds(15)).Success);
        Assert.Equal(GuardPhase.Maintenance, engine.GetSnapshot(t0.AddSeconds(16)).Phase);

        // 在维护模式下取消原申请以便重新申请
        var (cancelled, _) = await engine.CancelActiveOrPendingSessionAsync(t0.AddSeconds(20));
        Assert.True(cancelled);

        var snap = engine.GetSnapshot(t0.AddSeconds(21));
        Assert.Equal(GuardPhase.Unauthorized, snap.Phase);
        Assert.Equal(0, snap.GrantedMinutes);
        Assert.Equal(0, snap.RemainingSeconds);
        Assert.Contains(notifier.Sent, m => m.Title.Contains("已取消本次使用申请"));

        // 可立即重新申请正确时长（如 30 分钟）
        var (reAccepted, _) = await engine.SubmitTimeRequestAsync(30, "修正为30分钟", null, t0.AddSeconds(25));
        Assert.True(reAccepted);
        Assert.Equal(30, engine.GetSnapshot(t0.AddSeconds(26)).GrantedMinutes);
    }
}
