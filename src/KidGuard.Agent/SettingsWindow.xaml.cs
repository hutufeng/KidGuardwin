using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using KidGuard.Core.Config;
using KidGuard.Core.Engine;
using KidGuard.Core.Models;
using KidGuard.Core.Storage;

namespace KidGuard.Agent;

public partial class SettingsWindow : Window
{
    private readonly AgentClient _client;
    private readonly AppConfig _config;
    private readonly KidGuardPaths _paths;
    private readonly Action _onEnterMaintenance;
    private readonly Action _onExitMaintenance;

    private GuardPhase? _currentPhase;
    private WindowsServiceState _serviceState = WindowsServiceState.Unknown;
    private bool _serviceBusy;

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

        var inMaintenance = snapshot.Phase == GuardPhase.Maintenance;
        ExitMaintenanceBtn.Visibility = inMaintenance ? Visibility.Visible : Visibility.Collapsed;
        QuitAgentBtn.Visibility = inMaintenance ? Visibility.Visible : Visibility.Collapsed;
        UpdateServiceButtonStates();
    }

    public void SetDisconnectedState()
    {
        _currentPhase = null;
        PhaseText.Text = "当前状态：未连接到守护服务";
        RemainingText.Text = "提示：可在下方点击「安装并启动服务」或先启动 KidGuard.Service.exe --console。";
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
        if (_serviceBusy)
        {
            InstallServiceBtn.IsEnabled = false;
            StartServiceBtn.IsEnabled = false;
            StopServiceBtn.IsEnabled = false;
            UninstallServiceBtn.IsEnabled = false;
            return;
        }

        var installed = _serviceState != WindowsServiceState.NotInstalled;
        var running = _serviceState == WindowsServiceState.Running;
        var inMaintenance = _currentPhase == GuardPhase.Maintenance;

        // 若服务正在运行且已连上并处于非维护模式，要求先通过 4 位 OTP 验证后再允许停止或卸载
        var guardedByOtp = running && _currentPhase.HasValue && !inMaintenance;

        InstallServiceBtn.Content = installed ? "重新安装/更新服务" : "安装并启动服务";
        InstallServiceBtn.IsEnabled = !guardedByOtp;
        StartServiceBtn.IsEnabled = installed && !running;
        StopServiceBtn.IsEnabled = running && !guardedByOtp;
        UninstallServiceBtn.IsEnabled = installed && !guardedByOtp;

        ServiceHintText.Text = guardedByOtp
            ? "安全提示：服务运行中，如需停止、更新或卸载，请先在上方通过 4 位维护验证码进入维护模式。"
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
        SendOtpBtn.IsEnabled = true;

        if (resp is null)
        {
            MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            MaintenanceFeedback.Text = "无法连接守护服务，请先在下方安装并启动服务。";
            return;
        }

        MaintenanceFeedback.Foreground = resp.Success
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(220, 38, 38));
        MaintenanceFeedback.Text = resp.Message;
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
        if (resp is null)
        {
            MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            MaintenanceFeedback.Text = "无法连接守护服务。";
            return;
        }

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
    }

    private async void ExitMaintenanceBtn_Click(object sender, RoutedEventArgs e)
    {
        var resp = await _client.ExitMaintenanceAsync();
        if (resp?.Success == true)
        {
            _onExitMaintenance();
            MaintenanceFeedback.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            MaintenanceFeedback.Text = resp.Message;
            if (resp.Snapshot is not null)
                UpdateSnapshot(resp.Snapshot);
        }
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
