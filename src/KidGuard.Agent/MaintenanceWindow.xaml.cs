using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using KidGuard.Core.Config;
using KidGuard.Core.Storage;

namespace KidGuard.Agent;

/// <summary>
/// 独立维护与服务管理窗口：仅在通过 4 位 OTP 维护验证码校验后才允许打开。
/// </summary>
public partial class MaintenanceWindow : Window
{
    private readonly AgentClient _client;
    private readonly AppConfig _config;
    private readonly KidGuardPaths _paths;
    private readonly Func<Task> _onResumeMonitor;
    private readonly Func<Task> _onCancelAndReapply;
    private readonly Action _onQuitAgent;

    private WindowsServiceState _serviceState = WindowsServiceState.Unknown;
    private bool _serviceBusy;

    public MaintenanceWindow(
        AgentClient client,
        AppConfig config,
        KidGuardPaths paths,
        bool isLocalMode,
        Func<Task> onResumeMonitor,
        Func<Task> onCancelAndReapply,
        Action onQuitAgent)
    {
        InitializeComponent();
        _client = client;
        _config = config;
        _paths = paths;
        _onResumeMonitor = onResumeMonitor;
        _onCancelAndReapply = onCancelAndReapply;
        _onQuitAgent = onQuitAgent;

        ModeBannerText.Text = isLocalMode
            ? "无服务模式验证通过：已进入本地维护模式，可在此安装/管理服务或退出软件。"
            : "维护验证已通过：已暂停提醒与看门狗保护，可在此取消当前申请、管理服务或退出软件。";

        CancelSessionBtn.Visibility = isLocalMode ? Visibility.Collapsed : Visibility.Visible;
        RefreshServiceStatus();
    }

    private void RefreshServiceStatus()
    {
        _serviceState = ServiceManagerHelper.QueryStatus(_config.ServiceName);
        var daclLabel = _config.EnableDaclProtection ? "DACL 加固：开启" : "DACL 加固：关闭";
        ServiceStatusText.Text = $"服务名：{_config.ServiceName} | 状态：{ServiceManagerHelper.DescribeState(_serviceState)} | {daclLabel}";

        var installed = _serviceState is WindowsServiceState.Running
            or WindowsServiceState.Stopped
            or WindowsServiceState.Pending;
        var running = _serviceState == WindowsServiceState.Running;

        InstallServiceBtn.Content = installed ? "重新安装/更新服务" : "安装并启动服务";
        InstallServiceBtn.IsEnabled = !_serviceBusy;
        StartServiceBtn.IsEnabled = !_serviceBusy && installed && !running;
        StopServiceBtn.IsEnabled = !_serviceBusy && running;
        UninstallServiceBtn.IsEnabled = !_serviceBusy && installed;
        OpenDataDirBtn.IsEnabled = !_serviceBusy;
    }

    private async Task ExecuteServiceActionAsync(Func<Task<(bool Success, string Message)>> action, string workingText)
    {
        _serviceBusy = true;
        RefreshServiceStatus();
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
            () => ServiceManagerHelper.StartServiceAsync(_config.ServiceName, _config.EnableDaclProtection),
            "正在启动服务…");
    }

    private async void StopServiceBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteServiceActionAsync(
            async () =>
            {
                await _client.NotifyGracefulExitAsync("维护窗口停止服务");
                return await ServiceManagerHelper.StopServiceAsync(_config.ServiceName);
            },
            "正在停止服务…");
    }

    private async void UninstallServiceBtn_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            $"确认卸载 Windows 服务「{_config.ServiceName}」及开机自启任务吗？\n\n软件目录内的 config.json 与 data\\ 将会保留。",
            "卸载确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        await ExecuteServiceActionAsync(
            async () =>
            {
                await _client.NotifyGracefulExitAsync("维护窗口卸载服务");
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

    private async void CancelSessionBtn_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            "确认取消当前的使用申请/计时，并立即重新打开申请窗口吗？",
            "取消申请确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        CancelSessionBtn.IsEnabled = false;
        await _onCancelAndReapply();
        Close();
    }

    private async void ResumeMonitorBtn_Click(object sender, RoutedEventArgs e)
    {
        await _onResumeMonitor();
        Close();
    }

    private void QuitAgentBtn_Click(object sender, RoutedEventArgs e)
    {
        _onQuitAgent();
        Close();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
