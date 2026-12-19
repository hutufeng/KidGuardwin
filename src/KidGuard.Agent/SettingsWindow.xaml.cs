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
    private readonly OtpManager _localOtp;

    private GuardPhase? _currentPhase;
    private bool _localMaintenance;
    private WindowsServiceState _serviceState = WindowsServiceState.Unknown;
    private bool _serviceBusy;

    public bool IsInLocalMaintenance => _localMaintenance;

    public SettingsWindow(
        AgentClient client,
        AppConfig config,
        KidGuardPaths paths,
        Action onEnterMaintenance,
        Action onExitMaintenance)
    {
        InitializeComponent();
        _client = client;
        _config = config;
        _paths = paths;
        _onEnterMaintenance = onEnterMaintenance;
        _onExitMaintenance = onExitMaintenance;
        _localOtp = new OtpManager(
            config.OtpValidMinutes,
            config.OtpCooldownSeconds,
            config.OtpMaxAttempts,
            config.OtpLockoutMinutes);

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RefreshServiceStatus();
        };
        RefreshServiceStatus();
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
        ExitMaintenanceBtn.Visibility = inMaintenance ? Visibility.Visible : Visibility.Collapsed;
        QuitAgentBtn.Visibility = inMaintenance ? Visibility.Visible : Visibility.Collapsed;
        UpdateServiceButtonStates();
    }

    public void SetDisconnectedState()
    {
        _currentPhase = null;
        PhaseText.Text = _localMaintenance
            ? "当前状态：本地维护模式（服务未连接）"
            : "当前状态：无服务模式（未连接到守护服务，仍可使用 4 位验证码测试与维护）";
        RemainingText.Text = "提示：可在下方安装并启动服务，或直接点击「获取 4 位维护验证码」测试通知通道。";
        ExitMaintenanceBtn.Visibility = _localMaintenance ? Visibility.Visible : Visibility.Collapsed;
        QuitAgentBtn.Visibility = _localMaintenance ? Visibility.Visible : Visibility.Collapsed;
        UpdateServiceButtonStates();
    }

    public void RefreshServiceStatus()
    {
        _serviceState = ServiceManagerHelper.QueryStatus(_config.ServiceName);
        var daclLabel = _config.EnableDaclProtection ? "DACL 加固：开启" : "DACL 加固：关闭";
        ServiceStatusText.Text = $"服务名：{_config.ServiceName} | 状态：{ServiceManagerHelper.DescribeState(_serviceState)} | {daclLabel}";
        UpdateServiceButtonStates();
    }

    private void UpdateServiceButtonStates()
    {
        var installed = _serviceState != WindowsServiceState.NotInstalled;
        var running = _serviceState == WindowsServiceState.Running;
        var inMaintenance = _currentPhase == GuardPhase.Maintenance || _localMaintenance;

        // 服务正在运行且尚未通过 4 位 OTP 进入维护模式时，隐藏安装/更新/启动/停止/卸载按钮
        var lockedByProtection = running && _currentPhase.HasValue && !inMaintenance;

        // 首次未安装或已进入维护模式时显示「安装/更新服务」
        InstallServiceBtn.Content = installed ? "重新安装/更新服务" : "安装并启动服务";
        InstallServiceBtn.Visibility = (!installed || inMaintenance || !running) && !lockedByProtection
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 仅在已安装且未运行时显示「启动服务」
        StartServiceBtn.Visibility = (installed && !running && !lockedByProtection)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 「停止服务」「卸载服务」仅在维护模式下可见（防止未验证前误操作或被小孩看到）
        StopServiceBtn.Visibility = (inMaintenance && running)
            ? Visibility.Visible
            : Visibility.Collapsed;

        UninstallServiceBtn.Visibility = (inMaintenance && installed)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 配置目录入口同样在未安装或维护模式下可见
        OpenDataDirBtn.Visibility = (!installed || inMaintenance)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (_serviceBusy)
        {
            InstallServiceBtn.IsEnabled = false;
            StartServiceBtn.IsEnabled = false;
            StopServiceBtn.IsEnabled = false;
            UninstallServiceBtn.IsEnabled = false;
            return;
        }

        InstallServiceBtn.IsEnabled = true;
        StartServiceBtn.IsEnabled = true;
        StopServiceBtn.IsEnabled = true;
        UninstallServiceBtn.IsEnabled = true;

        ServiceHintText.Text = lockedByProtection
            ? "服务运行保护中：停止、更新、卸载及配置目录入口已隐藏，请先在上方通过 4 位验证码进入维护模式。"
            : !installed
                ? "首次使用请先打开配置目录配置 config.json，再点击「安装并启动服务」（会弹出管理员 UAC 确认框）。"
                : "说明：安装/启动/停止/卸载会弹出 Windows 管理员授权确认框（UAC）；数据目录不会随卸载删除。";
    }

    private async Task ExecuteServiceActionAsync(Func<Task<(bool Success, string Message)>> action, string workingText)
    {
        _serviceBusy = true;
        UpdateServiceButtonStates();
        ServiceFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        ServiceFeedbackText.Text = workingText;

        var (ok, msg) = await action();

        _serviceBusy = false;
        ServiceFeedbackText.Foreground = ok
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(220, 38, 38));
        ServiceFeedbackText.Text = msg;

        RefreshServiceStatus();
    }

    private async void InstallServiceBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteServiceActionAsync(
            () => ServiceManagerHelper.InstallAndStartAsync(_config.ServiceName, _config.EnableDaclProtection, _paths.RootDir),
            "正在请求管理员权限安装并启动服务…");
    }

    private async void StartServiceBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteServiceActionAsync(
            () => ServiceManagerHelper.StartServiceAsync(_config.ServiceName),
            "正在启动服务…");
    }

    private async void StopServiceBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteServiceActionAsync(
            async () =>
            {
                await _client.NotifyGracefulExitAsync("设置页手动停止服务");
                return await ServiceManagerHelper.StopServiceAsync(_config.ServiceName);
            },
            "正在停止服务…");
    }

    private async void UninstallServiceBtn_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            $"确认卸载 Windows 服务「{_config.ServiceName}」吗？\n\n配置与日志目录（{_paths.RootDir}）将会保留。",
            "卸载确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        await ExecuteServiceActionAsync(
            async () =>
            {
                await _client.NotifyGracefulExitAsync("设置页卸载服务");
                return await ServiceManagerHelper.UninstallServiceAsync(_config.ServiceName, _paths.RootDir);
            },
            "正在请求管理员权限卸载服务…");
    }

    private void OpenDataDirBtn_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = ServiceManagerHelper.OpenAppDirectory(_paths.RootDir);
        ServiceFeedbackText.Foreground = ok
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(220, 38, 38));
        ServiceFeedbackText.Text = msg;
    }

    private void RefreshServiceBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshServiceStatus();
        ServiceFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        ServiceFeedbackText.Text = $"已刷新状态（{DateTime.Now:HH:mm:ss}）。";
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

        // 无服务模式：直接复用本地 OtpManager + NotificationDispatcher 发送（同时便于测试通道配置）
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
            }
            return;
        }

        // 无服务模式：本地校验 4 位 OTP 并进入本地维护模式
        var (valid, msg) = _localOtp.Verify(code, DateTimeOffset.Now);
        MaintenanceFeedback.Foreground = valid
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(220, 38, 38));
        MaintenanceFeedback.Text = valid
            ? "[无服务模式] 验证通过，已进入本地维护模式（服务管理与退出按钮已解锁）。"
            : $"[无服务模式] {msg}";

        if (valid)
        {
            _localMaintenance = true;
            OtpBox.Clear();
            _onEnterMaintenance();
            SetDisconnectedState();
        }
    }

    private async void ExitMaintenanceBtn_Click(object sender, RoutedEventArgs e)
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

    private async void QuitAgentBtn_Click(object sender, RoutedEventArgs e)
    {
        _onEnterMaintenance();
        await _client.NotifyGracefulExitAsync("维护模式手动退出");
        Application.Current.Shutdown();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Hide();

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }
}
