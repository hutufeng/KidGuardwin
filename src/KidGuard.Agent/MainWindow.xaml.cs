using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KidGuard.Core.Engine;
using KidGuard.Core.Models;

namespace KidGuard.Agent;

public partial class MainWindow : Window
{
    private readonly AgentClient _client;
    private readonly Action _onShutdown;
    private int[] _currentPresets = [];
    private int _maxCustomMinutes = 480;
    private GuardPhase _currentPhase = GuardPhase.Unauthorized;
    private bool _allowRealClose;

    public MainWindow(AgentClient client, Action onShutdown)
    {
        InitializeComponent();
        _client = client;
        _onShutdown = onShutdown;
        RebuildPresets([15, 30, 60]);
    }

    public void UpdateSnapshot(ServiceSnapshot snapshot)
    {
        _currentPhase = snapshot.Phase;
        _maxCustomMinutes = snapshot.MaxCustomMinutes;
        MaxMinutesHint.Text = $"（1 ~ {_maxCustomMinutes}）";

        if (!_currentPresets.SequenceEqual(snapshot.PresetDurationsMinutes))
            RebuildPresets(snapshot.PresetDurationsMinutes);

        switch (snapshot.Phase)
        {
            case GuardPhase.Active:
                TitleText.Text = "正在使用电脑（计时中）";
                var modeNote = snapshot.IsOfflineGrant ? "（离线放行，联网后补报）" : string.Empty;
                StatusText.Text =
                    $"本次授权：{snapshot.GrantedMinutes} 分钟{modeNote}\n" +
                    $"剩余时间：{SessionEngine.FormatDuration(snapshot.RemainingSeconds)}\n\n" +
                    "如需取消或修改本次申请，请在系统托盘右键「设置与维护」通过 4 位验证码操作。";
                DurationSection.Visibility = Visibility.Collapsed;
                ReasonSection.Visibility = Visibility.Collapsed;
                SubmitBtn.IsEnabled = true;
                SubmitBtn.Content = "隐藏窗口";
                CancelWaitBtn.Visibility = Visibility.Collapsed;
                FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
                FeedbackText.Text = snapshot.ShouldShowWarningBanner
                    ? "提醒：使用时间即将结束，请提前保存工作。"
                    : "计时正常进行中，可放心隐藏此窗口。";
                break;

            case GuardPhase.PendingApproval:
                TitleText.Text = "正在等待家长审批";
                StatusText.Text = "已推送审批按钮到家长 Telegram，请耐心等待。关闭窗口后每 2 分钟会再次提醒。";
                DurationSection.Visibility = Visibility.Visible;
                DurationSection.IsEnabled = false;
                ReasonSection.Visibility = Visibility.Visible;
                ReasonSection.IsEnabled = false;
                SubmitBtn.IsEnabled = false;
                SubmitBtn.Content = "等待审批中…";
                CancelWaitBtn.Visibility = Visibility.Visible;
                if (!string.IsNullOrWhiteSpace(snapshot.StatusMessage))
                {
                    FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
                    FeedbackText.Text = snapshot.StatusMessage;
                }
                break;

            case GuardPhase.Maintenance:
                TitleText.Text = "当前处于维护模式";
                StatusText.Text = "提醒与看门狗保护已暂停，请在「设置与维护」中打开管理窗口操作。";
                DurationSection.Visibility = Visibility.Collapsed;
                ReasonSection.Visibility = Visibility.Collapsed;
                SubmitBtn.IsEnabled = true;
                SubmitBtn.Content = "隐藏窗口";
                CancelWaitBtn.Visibility = Visibility.Collapsed;
                FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
                FeedbackText.Text = snapshot.StatusMessage;
                break;

            default:
                TitleText.Text = snapshot.WarnSequence > 1
                    ? $"使用提醒（第 {snapshot.WarnSequence} 次）"
                    : "尚未获得电脑使用授权";
                StatusText.Text = snapshot.SupportsRemoteApproval
                    ? "请选择或输入时长提交审批；若网络不可用将自动放行并在联网后补报。"
                    : "请选择或输入时长并点击开始使用（将自动通知家长）；关闭或最小化后每 2 分钟再次提醒。";
                DurationSection.Visibility = Visibility.Visible;
                DurationSection.IsEnabled = true;
                ReasonSection.Visibility = Visibility.Visible;
                ReasonSection.IsEnabled = true;
                SubmitBtn.IsEnabled = true;
                SubmitBtn.Content = snapshot.SupportsRemoteApproval ? "申请使用时间" : "开始使用";
                CancelWaitBtn.Visibility = Visibility.Collapsed;
                if (!string.IsNullOrWhiteSpace(snapshot.StatusMessage))
                {
                    FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
                    FeedbackText.Text = snapshot.StatusMessage;
                }
                break;
        }
    }

    public void SetDisconnectedState()
    {
        FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        FeedbackText.Text = "暂未连接到守护服务：请先启动 KidGuard.Service（调试加 --console）或安装启动服务。";
    }

    private void RebuildPresets(int[] presets)
    {
        _currentPresets = presets.ToArray();
        PresetPanel.Children.Clear();
        foreach (var minutes in _currentPresets)
        {
            var btn = new Button
            {
                Content = $"{minutes} 分钟",
                Tag = minutes,
                Margin = new Thickness(0, 0, 8, 6),
                Padding = new Thickness(12, 6, 12, 6),
                Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253)),
                Foreground = new SolidColorBrush(Color.FromRgb(29, 78, 216))
            };
            btn.Click += (_, _) => CustomMinutesBox.Text = minutes.ToString();
            PresetPanel.Children.Add(btn);
        }
    }

    private async void SubmitBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPhase is GuardPhase.Active or GuardPhase.Maintenance)
        {
            Hide();
            return;
        }

        if (!int.TryParse(CustomMinutesBox.Text.Trim(), out var minutes)
            || minutes < 1
            || minutes > _maxCustomMinutes)
        {
            FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            FeedbackText.Text = $"请输入 1 ~ {_maxCustomMinutes} 之间的整数分钟数。";
            return;
        }

        SubmitBtn.IsEnabled = false;
        FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        FeedbackText.Text = "正在提交…";

        var resp = await _client.RequestTimeAsync(minutes, ReasonBox.Text.Trim());
        if (resp is null)
        {
            FeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            FeedbackText.Text = "暂未连接到守护服务，请稍后重试。";
            SubmitBtn.IsEnabled = true;
            return;
        }

        FeedbackText.Foreground = resp.Success
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(220, 38, 38));
        FeedbackText.Text = resp.Message;

        if (resp.Snapshot is not null)
        {
            UpdateSnapshot(resp.Snapshot);
            if (resp.Snapshot.Phase == GuardPhase.Active)
            {
                ReasonBox.Clear();
                Hide();
                return;
            }
        }

        if (resp.Snapshot?.Phase != GuardPhase.PendingApproval)
            SubmitBtn.IsEnabled = true;
    }

    private async void CancelWaitBtn_Click(object sender, RoutedEventArgs e)
    {
        var resp = await _client.CancelPendingAsync();
        if (resp?.Snapshot is not null)
            UpdateSnapshot(resp.Snapshot);
    }

    private void ShutdownBtn_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            this,
            "确认立即保存内容并关闭电脑吗？",
            "关机确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            _allowRealClose = true;
            _onShutdown();
            Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 允许关闭窗口以释放桌面视线，但保持后台驻留；2 分钟后未授权会自动重新弹出
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }
}
