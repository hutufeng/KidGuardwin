using System.Text;
using System.Text.Json;
using KidGuard.Core.Config;
using KidGuard.Core.Engine;
using KidGuard.Core.Ipc;
using KidGuard.Core.Models;
using KidGuard.Core.Notifications;
using KidGuard.Core.Security;
using KidGuard.Core.Storage;

namespace KidGuard.Service;

public sealed class GuardServiceWorker
{
    private readonly KidGuardPaths _paths;
    private readonly AppConfig _config;
    private readonly INotificationDispatcher _notifier;
    private readonly SessionEngine _engine;
    private readonly bool _isConsoleMode;
    private readonly SemaphoreSlim _watchdogWake = new(0, 1);
    private volatile bool _isShuttingDown;
    private volatile bool _agentEverObserved;
    private volatile bool _explicitlyLockedOrLoggedOff;
    private string _lastUserLocalAppData = string.Empty;

    public AppConfig Config => _config;
    public string LoadedConfigPath { get; }
    public string EnabledChannelNames => _notifier.EnabledChannelNames;

    public GuardServiceWorker(bool isConsoleMode)
    {
        _isConsoleMode = isConsoleMode;
        _paths = new KidGuardPaths();
        _paths.EnsureDirectories();
        LoadedConfigPath = _paths.ResolveConfigPathForLoad();
        _config = AppConfig.LoadOrDefault(LoadedConfigPath);
        _notifier = new NotificationDispatcher(_config);
        _engine = new SessionEngine(
            _paths,
            _config,
            _notifier,
            _isConsoleMode ? null : Win32Security.IsUserDesktopActiveAndUnlocked);
        _paths.AppendLog("Service", $"配置加载路径：{LoadedConfigPath}（存在：{File.Exists(LoadedConfigPath)}），已启用通道：{_notifier.EnabledChannelNames}");
    }

    public void HandleGracefulSystemEvent(string reason)
    {
        if (reason.Contains("关机", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("SHUTDOWN", StringComparison.OrdinalIgnoreCase))
        {
            _isShuttingDown = true;
            // 重启/关机时保留当前申请使用状态与结束时间（EndsAt），开机后自动延续；若已超时则自动结算报告
            _engine.PersistStateForReboot();
            _paths.AppendLog("Service", "关机/重启前已保存当前使用状态与剩余时间，开机后将继续延续。");
        }

        if (reason.Contains("注销", StringComparison.OrdinalIgnoreCase))
        {
            _explicitlyLockedOrLoggedOff = true;
            _engine.SetSessionSilent(true, reason);
        }

        _engine.ClearServiceRunningFlag();
        _engine.MarkGracefulExit(reason);
        _paths.AppendLog("Service", $"记录合法系统事件：{reason}");
    }

    public void HandleSessionLockedEvent(string reason)
    {
        _explicitlyLockedOrLoggedOff = true;
        _engine.SetSessionSilent(true, reason);
        _paths.AppendLog("Service", $"检测到会话锁定：{reason}，已禁止一切通知。");
    }

    public void HandleSessionActiveEvent(string reason)
    {
        _explicitlyLockedOrLoggedOff = false;
        _engine.SetSessionSilent(false, reason);
        _paths.AppendLog("Service", $"检测到活跃桌面事件：{reason}，恢复通知并唤醒看门狗检查。");
        try
        {
            if (_watchdogWake.CurrentCount == 0)
                _watchdogWake.Release();
        }
        catch
        {
            // 忽略
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _paths.AppendLog("Service", $"KidGuard 服务启动（模式：{(_isConsoleMode ? "控制台" : "Windows服务")}）。");

        // 启动时自动作废上一次开机前的 2 分钟延时告警（避免关机/重启误报）
        var bootTime = Win32Security.GetSystemBootTime();
        var now = DateTimeOffset.Now;
        // 注意：先检测上次服务是否异常退出（此时 ExitMarker 还未被清理），再清理陈旧标记
        _engine.DetectPreviousAbnormalServiceExit(bootTime, now);
        _engine.PurgeStaleDelayedAlertsOnStartup(bootTime);

        // 若服务启动时尚无已登录桌面用户（例如刚开机停在密码界面），先进入静音状态防止误发通知
        if (!_isConsoleMode && !Win32Security.HasActiveLoggedInUserSession())
            _engine.SetSessionSilent(true, "启动检测尚无已登录桌面用户");

        var tasks = new List<Task>
        {
            RunPipeServerLoopAsync(ct),
            RunSchedulerLoopAsync(ct),
            RunWatchdogLoopAsync(ct)
        };

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        finally
        {
            _engine.PersistStateForReboot();
            _paths.AppendLog("Service", "KidGuard 服务已停止。");
        }
    }

    private async Task RunPipeServerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeTransport.CreateServer();
                await server.WaitForConnectionAsync(ct);

                var utf8 = new UTF8Encoding(false);
                using var reader = new StreamReader(server, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                using var writer = new StreamWriter(server, utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                IpcResponse resp;
                try
                {
                    var req = JsonSerializer.Deserialize<IpcRequest>(line, AppConfig.CompactJsonOptions);
                    resp = req is null
                        ? new IpcResponse { Success = false, Message = "空请求" }
                        : await HandleIpcRequestAsync(req, ct);
                }
                catch (Exception ex)
                {
                    resp = new IpcResponse { Success = false, Message = ex.Message };
                }

                await writer.WriteLineAsync(JsonSerializer.Serialize(resp, AppConfig.CompactJsonOptions));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _paths.AppendLog("IPC", $"管道处理异常：{ex.Message}");
                await Task.Delay(500, ct);
            }
        }
    }

    private async Task<IpcResponse> HandleIpcRequestAsync(IpcRequest req, CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        if (!string.IsNullOrWhiteSpace(req.UserLocalAppData))
            _lastUserLocalAppData = req.UserLocalAppData;

        switch (req.Command)
        {
            case IpcCommands.GetSnapshot:
                return new IpcResponse { Success = true, Snapshot = _engine.GetSnapshot(now) };

            case IpcCommands.Heartbeat:
                _agentEverObserved = true;
                // 绝对禁止用 Agent 心跳覆盖明确的 Win+L 锁屏 / 注销静音状态（防止竞态冲掉静音标志！）
                if (!_explicitlyLockedOrLoggedOff && _engine.IsSessionSilent)
                    _engine.SetSessionSilent(false, "收到桌面代理心跳（未处于锁定/注销）");
                _engine.RecordUsageDelta(req.UsageDelta, req.UserLocalAppData);
                return new IpcResponse { Success = true, Snapshot = _engine.GetSnapshot(now) };

            case IpcCommands.RequestTime:
            {
                var (ok, msg) = await _engine.SubmitTimeRequestAsync(req.Minutes, req.Reason, req.UserLocalAppData, now, ct);
                return new IpcResponse { Success = ok, Message = msg, Snapshot = _engine.GetSnapshot(now) };
            }

            case IpcCommands.CancelActiveSession:
            {
                var (ok, msg) = await _engine.CancelActiveOrPendingSessionAsync(now, ct);
                return new IpcResponse { Success = ok, Message = msg, Snapshot = _engine.GetSnapshot(now) };
            }

            case IpcCommands.RequestOtp:
            {
                var (ok, msg) = await _engine.RequestMaintenanceOtpAsync(now, ct);
                return new IpcResponse { Success = ok, Message = msg, Snapshot = _engine.GetSnapshot(now) };
            }

            case IpcCommands.VerifyOtpEnterMaintenance:
            {
                var (ok, msg) = _engine.VerifyOtpAndEnterMaintenance(req.OtpCode, now);
                if (ok) _engine.ClearServiceRunningFlag();
                return new IpcResponse { Success = ok, Message = msg, Snapshot = _engine.GetSnapshot(now) };
            }

            case IpcCommands.ExitMaintenance:
                _engine.ExitMaintenance(now);
                _engine.DetectPreviousAbnormalServiceExit(Win32Security.GetSystemBootTime(), now);
                return new IpcResponse { Success = true, Message = "已退出维护模式", Snapshot = _engine.GetSnapshot(now) };

            case IpcCommands.NotifyGracefulExit:
                HandleGracefulSystemEvent(string.IsNullOrWhiteSpace(req.Reason) ? "桌面代理正常退出" : req.Reason);
                return new IpcResponse { Success = true, Snapshot = _engine.GetSnapshot(now) };

            case IpcCommands.RequestShutdown:
                HandleGracefulSystemEvent("用户点击关机按钮");
                Win32Security.InitiateShutdown(5);
                return new IpcResponse { Success = true, Message = "电脑将在 5 秒后关机…", Snapshot = _engine.GetSnapshot(now) };

            default:
                return new IpcResponse { Success = false, Message = $"未知指令：{req.Command}" };
        }
    }

    private async Task RunSchedulerLoopAsync(CancellationToken ct)
    {
        var lastRetryAt = DateTimeOffset.MinValue;
        var lastDelayedCheckAt = DateTimeOffset.MinValue;

        while (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.Now;
            try
            {
                await _engine.TickAsync(now, ct);

                if ((now - lastDelayedCheckAt).TotalSeconds >= 5)
                {
                    lastDelayedCheckAt = now;
                    if (!_isShuttingDown)
                        await _engine.FlushDueDelayedAlertsAsync(now, ct);
                }

                if ((now - lastRetryAt).TotalSeconds >= 60)
                {
                    lastRetryAt = now;
                    await _engine.FlushPendingReportsAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _paths.AppendLog("Scheduler", $"调度异常：{ex.Message}");
            }

            await Task.Delay(1000, ct);
        }
    }

    private async Task RunWatchdogLoopAsync(CancellationToken ct)
    {
        // 启动后先等待一小会，让用户桌面就绪（也可被登录/解锁事件提前唤醒）
        await WaitWatchdogAsync(TimeSpan.FromSeconds(5), ct);

        while (!ct.IsCancellationRequested)
        {
            var nextDelaySeconds = _config.WatchdogIntervalSeconds;
            try
            {
                var now = DateTimeOffset.Now;
                var snap = _engine.GetSnapshot(now);

                var desktopReady = _isConsoleMode || Win32Security.IsUserDesktopActiveAndUnlocked();
                if (!_isShuttingDown && snap.Phase != GuardPhase.Maintenance && !_engine.IsSessionSilent && desktopReady)
                {
                    var agentRunning = Win32Security.IsProcessRunning("KidGuard.Agent");
                    if (agentRunning)
                    {
                        _agentEverObserved = true;
                    }
                    else
                    {
                        var recentGraceful = _engine.HasRecentGracefulExit(TimeSpan.FromMinutes(3), now);
                        var agentPath = ResolveAgentExePath();

                        // 仅在确认 Agent 曾运行过且中途异常消失时，才挂起 2 分钟延时告警（避免开机首次拉起误报）
                        if (_agentEverObserved && !recentGraceful)
                        {
                            _engine.ScheduleDelayedAlert(
                                "KidGuard.Service 看门狗",
                                "检测到桌面代理 KidGuard.Agent 异常结束，已尝试自动拉起。",
                                now);
                        }
                        else if (_agentEverObserved && recentGraceful)
                        {
                            _paths.AppendLog("Watchdog", "检测到 Agent 退出，但 3 分钟内存在合法退出标记，已跳过告警。");
                        }

                        if (!string.IsNullOrEmpty(agentPath) && File.Exists(agentPath))
                        {
                            if (_isConsoleMode)
                            {
                                _paths.AppendLog("Watchdog", $"[控制台模式] 跳过跨会话拉起，请手动启动：{agentPath}");
                            }
                            else
                            {
                                var launched = Win32Security.TryLaunchInActiveSession(agentPath, string.Empty, out var msg);
                                _paths.AppendLog("Watchdog", launched ? msg : $"拉起失败：{msg}");
                                if (!launched && !_agentEverObserved)
                                {
                                    // 刚开机用户尚未登录或桌面未就绪时，每 15 秒快速重试（而不是干等 90 秒）
                                    nextDelaySeconds = Math.Min(15, _config.WatchdogIntervalSeconds);
                                }
                            }
                        }
                        else
                        {
                            _paths.AppendLog("Watchdog", $"未找到 KidGuard.Agent.exe：{agentPath}");
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _paths.AppendLog("Watchdog", $"看门狗异常：{ex.Message}");
            }

            await WaitWatchdogAsync(TimeSpan.FromSeconds(nextDelaySeconds), ct);
        }
    }

    private async Task WaitWatchdogAsync(TimeSpan timeout, CancellationToken ct)
    {
        var woken = await _watchdogWake.WaitAsync(timeout, ct);
        if (woken)
        {
            // 登录/解锁事件到达时稍等 3 秒让 Explorer 外壳初始化完毕
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
    }

    private string ResolveAgentExePath()
    {
        if (!string.IsNullOrWhiteSpace(_config.AgentExePath))
            return _config.AgentExePath;

        // 绿色单目录布局优先
        var sameDir = Path.Combine(_paths.RootDir, "KidGuard.Agent.exe");
        if (File.Exists(sameDir)) return sameDir;

        var baseSameDir = Path.Combine(AppContext.BaseDirectory, "KidGuard.Agent.exe");
        if (File.Exists(baseSameDir)) return baseSameDir;

        var sibling = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Agent", "KidGuard.Agent.exe"));
        if (File.Exists(sibling)) return sibling;

        return sameDir;
    }
}
