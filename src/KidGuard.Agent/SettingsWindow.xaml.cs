using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using KidGuard.Core.Config;
using KidGuard.Core.Engine;
using KidGuard.Core.Models;
using KidGuard.Core.Notifications;
using KidGuard.Core.Security;
using KidGuard.Core.Storage;

namespace KidGuard.Agent;

public partial class SettingsWindow : Window
{
    private readonly AgentClient _client;
    private readonly AppConfig _config;
    private readonly KidGuardPaths _paths;
    private readonly Action _onEnterMaintenance;
    private readonly Action _onExitMaintenance;
    private readonly Func<Task> _onShowPromptForReapply;
    private readonly OtpManager _localOtp;

    private GuardPhase? _currentPhase;
    private bool _localMaintenance;
    private MaintenanceWindow? _maintenanceWindow;

    public bool IsInLocalMaintenance => _localMaintenance;

    public SettingsWindow(
        AgentClient client,
        AppConfig config,
        KidGuardPaths paths,
        Action onEnterMaintenance,
        Action onExitMaintenance,
        Func<Task> onShowPromptForReapply)
    {
        InitializeComponent();
        _client = client;
        _config = config;
        _paths = paths;
        _onEnterMaintenance = onEnterMaintenance;
        _onExitMaintenance = onExitMaintenance;
        _onShowPromptForReapply = onShowPromptForReapply;
        _localOtp = new OtpManager(
            config.OtpValidMinutes,
            config.OtpCooldownSeconds,
            config.OtpMaxAttempts,
            config.OtpLockoutMinutes);
    }

    public void UpdateSnapshot(ServiceSnapshot snapshot)
    {
        _currentPhase = snapshot.Phase;

        var phaseLabel = snapshot.Phase switch
        {
            GuardPhase.Unauthorized => "未授权（每 2 分钟提醒）",
            GuardPhase.PendingApproval => "等待家长审批",
            GuardPhase.Active => snapshot.IsOfflineGrant ? "正常使用中（离线放行）" : "正常使用中",
            GuardPhase.Maintenance => "维护模式（已暂停监控与告警）",
            _ => snapshot.Phase.ToString()
        };

        PhaseText.Text = $"设备：{snapshot.DeviceName} | 状态：{phaseLabel}";
        RemainingText.Text = snapshot.Phase == GuardPhase.Active
            ? $"剩余时间：{SessionEngine.FormatDuration(snapshot.RemainingSeconds)} / 授权 {snapshot.GrantedMinutes} 分钟"
            : "剩余时间：--";
        QueueText.Text = $"待补报记录：{snapshot.PendingReportCount} 条 | 待确认延时告警：{snapshot.PendingDelayedAlertCount} 条";

        var inMaintenance = snapshot.Phase == GuardPhase.Maintenance || _localMaintenance;
        OpenMaintenanceBtn.Visibility = inMaintenance ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetDisconnectedState()
    {
        _currentPhase = null;
        PhaseText.Text = _localMaintenance
            ? "当前状态：本地维护模式（服务未连接）"
            : "当前状态：无服务模式（未连接到守护服务）";
        RemainingText.Text = "提示：通过上方 4 位验证码后，可打开独立窗口安装/管理服务或退出软件。";
        OpenMaintenanceBtn.Visibility = _localMaintenance ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SendOtpBtn_Click(object sender, RoutedEventArgs e)
    {
        SendOtpBtn.IsEnabled = false;
        MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        MaintenanceFeedback.Text = "正在发送 4 位验证码…";

        var resp = await _client.RequestOtpAsync();
        if (resp is not null)
        {
            SendOtpBtn.IsEnabled = true;
            MaintenanceFeedback.Foreground = resp.Success
                ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
                : new SolidColorBrush(Color.FromRgb(220, 38, 38));
            MaintenanceFeedback.Text = resp.Message;
            return;
        }

        // 无服务模式：直接复用本地 OtpManager + NotificationDispatcher 发送
        var (ok, msg) = await SendLocalOtpAsync();
        SendOtpBtn.IsEnabled = true;
        MaintenanceFeedback.Foreground = ok
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(220, 38, 38));
        MaintenanceFeedback.Text = msg;
    }

    private async Task<(bool Success, string Message)> SendLocalOtpAsync()
    {
        var latestConfig = AppConfig.LoadOrDefault(_paths.ResolveConfigPathForLoad());
        var notifier = new NotificationDispatcher(latestConfig);
        if (!notifier.HasAnyConfiguredChannel)
            return (false, $"[无服务模式] 未启用任何通知通道，请先编辑 {_paths.ConfigPath}。");

        var (allowed, code, issueMsg) = _localOtp.IssueCode(DateTimeOffset.Now);
        if (!allowed || code is null)
            return (false, $"[无服务模式] {issueMsg}");

        var (sent, detail) = await notifier.SendToAllDetailedAsync(
            $"[{latestConfig.DeviceName}] 维护验证码（无服务模式）",
            $"本次 4 位维护验证码：{code}\n有效期：{latestConfig.OtpValidMinutes} 分钟（用后即焚）\n如非家长本人操作，请忽略。");

        _paths.AppendLog("AgentOTP", sent ? $"无服务模式验证码发送成功（{detail}）" : $"无服务模式验证码发送失败：{detail}");
        return sent
            ? (true, $"[无服务模式] 已发送 4 位维护验证码至 {notifier.EnabledChannelNames}（{latestConfig.OtpValidMinutes} 分钟内有效）。")
            : (false, $"[无服务模式] 通知发送失败：{detail}");
    }

    private async void VerifyOtpBtn_Click(object sender, RoutedEventArgs e)
    {
        var code = OtpBox.Text.Trim();
        if (code.Length != 4)
        {
            MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            MaintenanceFeedback.Text = "请输入 4 位数字验证码。";
            return;
        }

        var resp = await _client.VerifyOtpEnterMaintenanceAsync(code);
        if (resp is not null)
        {
            MaintenanceFeedback.Foreground = resp.Success
                ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
                : new SolidColorBrush(Color.FromRgb(220, 38, 38));
            MaintenanceFeedback.Text = resp.Message;

            if (resp.Success)
            {
                OtpBox.Clear();
                _onEnterMaintenance();
                if (resp.Snapshot is not null)
                    UpdateSnapshot(resp.Snapshot);
                OpenMaintenanceWindow(isLocalMode: false);
            }
            return;
        }

        // 无服务模式：本地校验 4 位 OTP
        var (valid, msg) = _localOtp.Verify(code, DateTimeOffset.Now);
        MaintenanceFeedback.Foreground = valid
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(220, 38, 38));
        MaintenanceFeedback.Text = valid
            ? "[无服务模式] 验证通过，正在打开维护与服务管理窗口…"
            : $"[无服务模式] {msg}";

        if (valid)
        {
            _localMaintenance = true;
            OtpBox.Clear();
            _onEnterMaintenance();
            SetDisconnectedState();
            OpenMaintenanceWindow(isLocalMode: true);
        }
    }

    private void OpenMaintenanceBtn_Click(object sender, RoutedEventArgs e)
    {
        var inMaintenance = _currentPhase == GuardPhase.Maintenance || _localMaintenance;
        if (!inMaintenance) return;
        OpenMaintenanceWindow(isLocalMode: _localMaintenance && _currentPhase != GuardPhase.Maintenance);
    }

    private void OpenMaintenanceWindow(bool isLocalMode)
    {
        if (_maintenanceWindow is { IsLoaded: true })
        {
            _maintenanceWindow.Activate();
            return;
        }

        _maintenanceWindow = new MaintenanceWindow(
            _client,
            _config,
            _paths,
            isLocalMode,
            ResumeMonitorAsync,
            CancelActiveAndReapplyAsync,
            QuitAgent);
        _maintenanceWindow.Closed += (_, _) => _maintenanceWindow = null;
        _maintenanceWindow.Show();
        _maintenanceWindow.Activate();
    }

    private async Task ResumeMonitorAsync()
    {
        _localMaintenance = false;
        var resp = await _client.ExitMaintenanceAsync();
        if (resp?.Success == true)
        {
            _onExitMaintenance();
            MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            MaintenanceFeedback.Text = resp.Message;
            if (resp.Snapshot is not null)
                UpdateSnapshot(resp.Snapshot);
            return;
        }

        _onExitMaintenance();
        MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
        MaintenanceFeedback.Text = "已退出本地维护模式。";
        SetDisconnectedState();
    }

    private async Task CancelActiveAndReapplyAsync()
    {
        _localMaintenance = false;
        var resp = await _client.CancelActiveSessionAsync();
        _onExitMaintenance();

        if (resp?.Success == true)
        {
            MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            MaintenanceFeedback.Text = resp.Message;
            if (resp.Snapshot is not null)
                UpdateSnapshot(resp.Snapshot);
            Hide();
            await _onShowPromptForReapply();
            return;
        }

        MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        MaintenanceFeedback.Text = resp?.Message ?? "取消申请失败，请检查服务连接。";
    }

    private async void QuitAgent()
    {
        _onEnterMaintenance();
        await _client.NotifyGracefulExitAsync("维护窗口手动退出");
        Application.Current.Shutdown();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Hide();

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }
}
