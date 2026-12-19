using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using KidGuard.Core.Config;
using KidGuard.Core.Engine;
using KidGuard.Core.Models;
using KidGuard.Core.Security;
using KidGuard.Core.Storage;
using Forms = System.Windows.Forms;

namespace KidGuard.Agent;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _promptWindow;
    private SettingsWindow? _settingsWindow;
    private WarningBannerWindow? _bannerWindow;

    private readonly AgentClient _client = new();
    private readonly ForegroundTracker _tracker = new();
    private readonly KidGuardPaths _paths = new();
    private AppConfig _config = new();
    private ServiceSnapshot? _latestSnapshot;

    private DispatcherTimer? _sampleTimer;
    private DispatcherTimer? _syncTimer;
    private DispatcherTimer? _serviceWatchdogTimer;

    private DateTimeOffset _lastPromptPopupAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastBannerShownAt = DateTimeOffset.MinValue;
    private bool _hasShownInitialPrompt;
    private int _consecutivePipeFailures;
    private bool _isSessionLocked;
    private bool _isExiting;
    private bool _daclApplied;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _paths.EnsureDirectories();
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _paths.AppendLog("AgentFatal", $"未捕获异常：{args.ExceptionObject}");
        DispatcherUnhandledException += (_, args) =>
        {
            _paths.AppendLog("AgentUIError", $"界面异常：{args.Exception}");
            args.Handled = true;
        };

        _paths.AppendLog("Agent", $"桌面代理启动（Session: {System.Diagnostics.Process.GetCurrentProcess().SessionId}，PID: {Environment.ProcessId}）。");

        _singleInstanceMutex = new Mutex(true, "Local\\KidGuard.Agent.SingleInstance", out var isNew);
        if (!isNew)
        {
            _paths.AppendLog("Agent", "检测到已有实例运行，退出重复进程。");
            Shutdown();
            return;
        }

        _config = AppConfig.LoadOrDefault(_paths.ResolveConfigPathForLoad());

        if (_config.EnableDaclProtection)
        {
            if (Win32Security.TryProtectCurrentProcess(out var msg))
            {
                _daclApplied = true;
                _paths.AppendLog("Agent", msg);
            }
            else
            {
                _paths.AppendLog("Agent", msg);
            }
        }

        SessionEnding += OnSessionEnding;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;

        InitializeTrayIcon();
        _promptWindow = new MainWindow(_client, HandleShutdownRequested);
        _settingsWindow = new SettingsWindow(
            _client,
            _config,
            _paths,
            EnterMaintenanceCleanup,
            RestoreDaclIfNeeded,
            async () =>
            {
                await SyncWithServiceAsync();
                ShowPromptWindow();
            });

        // 每 2 秒采样一次前台窗口与浏览器标题停留时长
        _sampleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _sampleTimer.Tick += (_, _) =>
        {
            if (_latestSnapshot?.Phase == GuardPhase.Active)
                _tracker.Sample(2);
        };
        _sampleTimer.Start();

        // 每 3 秒与服务同步状态并上报采集增量
        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _syncTimer.Tick += async (_, _) => await SyncWithServiceAsync();
        _syncTimer.Start();

        // 反向检查 Windows 服务存活状态（服务未连接时加快到 30 秒，便于及时感知强杀并代发延时告警）
        _serviceWatchdogTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Min(30, _config.WatchdogIntervalSeconds))
        };
        _serviceWatchdogTimer.Tick += (_, _) => CheckServiceHealth();
        _serviceWatchdogTimer.Start();

        _ = SyncWithServiceAsync();
    }

    private void InitializeTrayIcon()
    {
        try
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开申请窗口", null, (_, _) => Dispatcher.Invoke(ShowPromptWindow));
            menu.Items.Add("设置与维护", null, (_, _) => Dispatcher.Invoke(ShowSettingsWindow));

            _trayIcon = new Forms.NotifyIcon
            {
                Icon = SystemIcons.Shield,
                Visible = true,
                Text = "KidGuard 电脑管理",
                ContextMenuStrip = menu
            };

            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowPromptWindow);
        }
        catch (Exception ex)
        {
            _paths.AppendLog("Agent", $"初始化系统托盘失败（不影响弹窗运行）：{ex.Message}");
        }
    }

    private bool IsLockedOrSilent()
        => _isSessionLocked || !Win32Security.IsUserDesktopActiveAndUnlocked();

    private async Task SyncWithServiceAsync()
    {
        if (_isExiting || IsLockedOrSilent()) return;

        var delta = _tracker.FlushDelta();
        var resp = await _client.HeartbeatAsync(delta);
        if (resp?.Snapshot is null)
        {
            _consecutivePipeFailures++;
            // 连续 2 次心跳失败（约 6 秒）才切为无服务模式，避免服务忙碌/重启时界面来回闪烁
            if (_consecutivePipeFailures >= 2)
            {
                UpdateTrayText("KidGuard（无服务模式）");
                _promptWindow?.SetDisconnectedState();
                _settingsWindow?.SetDisconnectedState();
            }
            return;
        }

        _consecutivePipeFailures = 0;

        var prevPhase = _latestSnapshot?.Phase;
        _latestSnapshot = resp.Snapshot;

        _promptWindow?.UpdateSnapshot(_latestSnapshot);
        _settingsWindow?.UpdateSnapshot(_latestSnapshot);

        switch (_latestSnapshot.Phase)
        {
            case GuardPhase.Active:
                UpdateTrayText($"剩余 {SessionEngine.FormatDuration(_latestSnapshot.RemainingSeconds)}");
                _hasShownInitialPrompt = false;

                if (_latestSnapshot.ShouldShowWarningBanner)
                {
                    var now = DateTimeOffset.Now;
                    if ((now - _lastBannerShownAt).TotalSeconds >= _config.WarningRepeatSeconds)
                    {
                        _lastBannerShownAt = now;
                        ShowWarningBanner(_latestSnapshot.RemainingSeconds);
                    }
                }
                else
                {
                    _bannerWindow?.Hide();
                }

                if (prevPhase == GuardPhase.Unauthorized)
                    _promptWindow?.Hide();
                break;

            case GuardPhase.Unauthorized:
                UpdateTrayText("未授权（每2分钟提醒）");
                _bannerWindow?.Hide();

                var nowTime = DateTimeOffset.Now;
                var needPopup = !_hasShownInitialPrompt
                    || (prevPhase == GuardPhase.Active)
                    || ((nowTime - _lastPromptPopupAt).TotalSeconds >= _config.UnauthWarnIntervalSeconds);

                if (needPopup)
                {
                    _hasShownInitialPrompt = true;
                    _lastPromptPopupAt = nowTime;
                    ShowPromptWindow();
                }
                break;

            case GuardPhase.Maintenance:
                UpdateTrayText("维护模式（已暂停通知与监控）");
                _bannerWindow?.Hide();
                _promptWindow?.Hide();
                break;
        }
    }

    private async void ShowPromptWindow()
    {
        if (_promptWindow is null) return;

        // 打开前主动拉取一次最新状态，避免看到几秒前的旧界面
        var resp = await _client.SendAsync(IpcCommands.GetSnapshot);
        if (resp?.Snapshot is not null)
        {
            _latestSnapshot = resp.Snapshot;
            _promptWindow.UpdateSnapshot(_latestSnapshot);
            _settingsWindow?.UpdateSnapshot(_latestSnapshot);
        }
        else if (_latestSnapshot is not null)
        {
            _promptWindow.UpdateSnapshot(_latestSnapshot);
        }

        // 维护模式不显示申请窗口，直接打开「设置与维护」
        if (_latestSnapshot?.Phase == GuardPhase.Maintenance || _settingsWindow?.IsInLocalMaintenance == true)
        {
            ShowSettingsWindow();
            return;
        }

        if (!_promptWindow.IsVisible)
            _promptWindow.Show();

        if (_promptWindow.WindowState == WindowState.Minimized)
            _promptWindow.WindowState = WindowState.Normal;

        _promptWindow.Activate();
    }

    private void ShowSettingsWindow()
    {
        if (_settingsWindow is null) return;
        if (_latestSnapshot is not null)
            _settingsWindow.UpdateSnapshot(_latestSnapshot);

        if (!_settingsWindow.IsVisible)
            _settingsWindow.Show();

        if (_settingsWindow.WindowState == WindowState.Minimized)
            _settingsWindow.WindowState = WindowState.Normal;

        _settingsWindow.Activate();
    }

    private void ShowWarningBanner(int remainingSeconds)
    {
        _bannerWindow ??= new WarningBannerWindow();
        _bannerWindow.UpdateMessage($"提醒：本次电脑使用时间还剩 {SessionEngine.FormatDuration(remainingSeconds)}，请提前保存内容。");
        if (!_bannerWindow.IsVisible)
            _bannerWindow.Show();
    }

    private void UpdateTrayText(string text)
    {
        if (_trayIcon is null) return;
        _trayIcon.Text = text.Length > 60 ? text[..60] : text;
    }

    private void CheckServiceHealth()
    {
        if (_isExiting || IsLockedOrSilent()) return;
        if (_latestSnapshot?.Phase == GuardPhase.Maintenance || _settingsWindow?.IsInLocalMaintenance == true) return;

        // 若服务尚未安装或正在运行，则无需报警
        var svcState = ServiceManagerHelper.QueryStatus(_config.ServiceName);
        if (svcState is WindowsServiceState.NotInstalled or WindowsServiceState.Running)
        {
            // 若服务已经恢复但仍有服务尚未消费的到期告警（极少见），不重复处理
            return;
        }

        // 服务未运行：检查是否刚发生合法关机/注销/维护退出
        var now = DateTimeOffset.Now;
        if (File.Exists(_paths.ExitMarkerPath))
        {
            var marker = AtomicJsonStore.LoadOrCreate(_paths.ExitMarkerPath, () => new GracefulExitMarker());
            if ((now - marker.MarkedAt) <= TimeSpan.FromMinutes(3))
            {
                _paths.AppendLog("Agent", $"检测到服务未运行，但存在近期合法退出标记（{marker.Reason}），跳过告警。");
                return;
            }
        }

        _paths.AppendLog("Agent", $"反向看门狗检测到服务 {_config.ServiceName} 未运行，尝试启动并挂起延时告警…");
        var started = Win32Security.TryStartWindowsService(_config.ServiceName);
        _paths.AppendLog("Agent", started ? "已触发启动服务。" : "尝试启动服务失败（可能权限不足或被禁用），仍挂起延时告警。");

        // 无论拉起成功或失败，都写入 2 分钟延时告警（避免静默漏报）
        var alerts = AtomicJsonStore.LoadOrCreate(_paths.DelayedAlertsPath, () => new System.Collections.Generic.List<DelayedAlert>());
        var recentDup = alerts.Exists(a => a.Source == "KidGuard.Agent 反向看门狗" && (now - a.CreatedAt).TotalSeconds < 120);
        if (!recentDup)
        {
            alerts.Add(new DelayedAlert
            {
                Source = "KidGuard.Agent 反向看门狗",
                Message = started
                    ? $"检测到服务 {_config.ServiceName} 异常停止，已尝试重新拉起。"
                    : $"检测到服务 {_config.ServiceName} 异常停止（且自动拉起失败，请及时检查）。",
                CreatedAt = now,
                SendAfter = now.AddSeconds(_config.DelayedAlertGraceSeconds)
            });
            AtomicJsonStore.Save(_paths.DelayedAlertsPath, alerts);
        }

        // 若服务仍未起来，检查并由 Agent 代发已到期的 2 分钟延时告警
        _ = FlushLocalDelayedAlertsIfDueAsync(now);
    }

    private async Task FlushLocalDelayedAlertsIfDueAsync(DateTimeOffset now)
    {
        if (_isExiting || IsLockedOrSilent()) return;
        if (_latestSnapshot?.Phase == GuardPhase.Maintenance || _settingsWindow?.IsInLocalMaintenance == true) return;

        try
        {
            if (!File.Exists(_paths.DelayedAlertsPath)) return;
            var alerts = AtomicJsonStore.LoadOrCreate(_paths.DelayedAlertsPath, () => new System.Collections.Generic.List<DelayedAlert>());
            var due = alerts.FindAll(a => now >= a.SendAfter && a.CreatedAt >= Win32Security.GetSystemBootTime());
            if (due.Count == 0) return;

            var latestConfig = AppConfig.LoadOrDefault(_paths.ResolveConfigPathForLoad());
            var notifier = new KidGuard.Core.Notifications.NotificationDispatcher(latestConfig);
            if (!notifier.HasAnyConfiguredChannel) return;

            var remaining = new System.Collections.Generic.List<DelayedAlert>(alerts);
            foreach (var alert in due)
            {
                var title = $"[{latestConfig.DeviceName}] 异常终止/强杀告警";
                var body = $"来源：{alert.Source}\n" +
                           $"事件：{alert.Message}\n" +
                           $"发生时间：{alert.CreatedAt:yyyy-MM-dd HH:mm:ss}\n" +
                           $"确认说明：超过 {latestConfig.DelayedAlertGraceSeconds} 秒仍未关机/注销，判定为异常结束。";

                var (ok, detail) = await notifier.SendToAllDetailedAsync(title, body);
                _paths.AppendLog("AgentAlert", ok ? $"已代发延时告警：{alert.Message}" : $"代发延时告警失败：{detail}");
                if (ok)
                    remaining.RemoveAll(a => a.AlertId == alert.AlertId);
            }

            AtomicJsonStore.Save(_paths.DelayedAlertsPath, remaining);
        }
        catch (Exception ex)
        {
            _paths.AppendLog("AgentAlert", $"代发延时告警异常：{ex.Message}");
        }
    }

    private void EnterMaintenanceCleanup()
    {
        if (_daclApplied)
        {
            Win32Security.RelaxCurrentProcessDacl();
            _daclApplied = false;
        }
    }

    private void RestoreDaclIfNeeded()
    {
        if (_config.EnableDaclProtection && !_daclApplied)
        {
            if (Win32Security.TryProtectCurrentProcess(out _))
                _daclApplied = true;
        }
    }

    private async void HandleShutdownRequested()
    {
        _isExiting = true;
        EnterMaintenanceCleanup();
        try
        {
            await _client.RequestShutdownAsync();
        }
        catch
        {
            Win32Security.InitiateShutdown(5);
        }
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _isExiting = true;
        EnterMaintenanceCleanup();

        var reason = e.ReasonSessionEnding == ReasonSessionEnding.Shutdown ? "系统关机" : "用户注销";
        try
        {
            AtomicJsonStore.Save(_paths.ExitMarkerPath, new GracefulExitMarker
            {
                Reason = reason,
                MarkedAt = DateTimeOffset.Now
            });
            _ = Task.Run(() => _client.NotifyGracefulExitAsync(reason));
        }
        catch
        {
            // 忽略
        }
    }

    private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case Microsoft.Win32.SessionSwitchReason.SessionLock:
            case Microsoft.Win32.SessionSwitchReason.SessionLogoff:
                _isSessionLocked = true;
                _bannerWindow?.Hide();
                _paths.AppendLog("Agent", $"会话进入静音状态（{e.Reason}），暂停通知与提醒。");
                break;

            case Microsoft.Win32.SessionSwitchReason.SessionUnlock:
            case Microsoft.Win32.SessionSwitchReason.SessionLogon:
                _isSessionLocked = false;
                _paths.AppendLog("Agent", $"会话恢复活跃（{e.Reason}），恢复通知与提醒。");
                _ = SyncWithServiceAsync();
                break;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        _sampleTimer?.Stop();
        _syncTimer?.Stop();
        _serviceWatchdogTimer?.Stop();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
