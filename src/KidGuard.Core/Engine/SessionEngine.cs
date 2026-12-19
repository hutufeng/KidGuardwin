using System.Text;
using KidGuard.Core.Config;
using KidGuard.Core.Models;
using KidGuard.Core.Notifications;
using KidGuard.Core.Security;
using KidGuard.Core.Storage;
using KidGuard.Core.Tracking;

namespace KidGuard.Core.Engine;

/// <summary>
/// 核心状态机与持久化引擎：
/// - 单向通道（企微/PushPlus/Server酱）：提交即开始计时并通知
/// - 双向通道（Telegram Bot）：发送内联按钮等待审批
/// - 离线（发送失败）：不限制次数与时长，正常开始计时并入队待补报
/// - 2 分钟延时告警：持久化到磁盘，关机/注销或重启(CreatedAt < BootTime)自动作废不误报
/// - 单次任务统计：送达成功后立即自动清理
/// </summary>
public sealed class SessionEngine
{
    private readonly object _lock = new();
    private readonly KidGuardPaths _paths;
    private readonly AppConfig _config;
    private readonly INotificationDispatcher _notifier;
    private readonly OtpManager _otp;
    private readonly Func<bool>? _canSendNotification;

    private GuardState _state;
    private List<SessionReport> _pendingReports;
    private List<DelayedAlert> _delayedAlerts;
    private int _warnSequence;
    private bool _isSessionSilent;
    private string _statusMessage = "请申请使用时间";

    public AppConfig Config => _config;
    public KidGuardPaths Paths => _paths;
    public bool IsSessionSilent
    {
        get { lock (_lock) return _isSessionSilent; }
    }

    /// <summary>设置会话静音状态（注销或 Win+L 锁屏期间禁止发送一切通知）</summary>
    public void SetSessionSilent(bool silent, string reason)
    {
        lock (_lock)
        {
            if (_isSessionSilent == silent) return;
            _isSessionSilent = silent;
        }

        _paths.AppendLog("Engine", silent
            ? $"进入静音状态（{reason}），暂停一切通知。"
            : $"退出静音状态（{reason}），恢复正常通知。");
    }

    public SessionEngine(
        KidGuardPaths paths,
        AppConfig config,
        INotificationDispatcher notifier,
        Func<bool>? canSendNotification = null)
    {
        _paths = paths;
        _config = config;
        _notifier = notifier;
        _canSendNotification = canSendNotification;
        _otp = new OtpManager(
            config.OtpValidMinutes,
            config.OtpCooldownSeconds,
            config.OtpMaxAttempts,
            config.OtpLockoutMinutes);

        _paths.EnsureDirectories();
        _state = AtomicJsonStore.LoadOrCreate(_paths.StatePath, () => new GuardState());
        _pendingReports = AtomicJsonStore.LoadOrCreate(_paths.PendingReportsPath, () => new List<SessionReport>());
        _delayedAlerts = AtomicJsonStore.LoadOrCreate(_paths.DelayedAlertsPath, () => new List<DelayedAlert>());
    }

    /// <summary>启动时检查上次是否留有跨重启的 2 分钟延时告警，若有且发生在本次开机之前则作废</summary>
    public int PurgeStaleDelayedAlertsOnStartup(DateTimeOffset bootTime)
    {
        lock (_lock)
        {
            var before = _delayedAlerts.Count;
            _delayedAlerts.RemoveAll(a => a.CreatedAt < bootTime);
            var removed = before - _delayedAlerts.Count;
            if (removed > 0)
            {
                AtomicJsonStore.Save(_paths.DelayedAlertsPath, _delayedAlerts);
                _paths.AppendLog("Engine", $"检测到关机/重启，已作废 {removed} 条延时告警，避免误报。");
            }

            // 顺手清理上次残留的合法退出标记
            AtomicJsonStore.TryDelete(_paths.ExitMarkerPath);
            return removed;
        }
    }

    /// <summary>写入合法关机/注销/维护退出标记，并取消所有挂起中的延时告警</summary>
    public void MarkGracefulExit(string reason)
    {
        lock (_lock)
        {
            AtomicJsonStore.Save(_paths.ExitMarkerPath, new GracefulExitMarker
            {
                Reason = reason,
                MarkedAt = DateTimeOffset.Now
            });

            if (_delayedAlerts.Count > 0)
            {
                _paths.AppendLog("Engine", $"收到合法退出（{reason}），已取消 {_delayedAlerts.Count} 条挂起告警。");
                _delayedAlerts.Clear();
                AtomicJsonStore.Save(_paths.DelayedAlertsPath, _delayedAlerts);
            }
        }
    }

    /// <summary>关机/重启前仅确保当前会话状态原子落盘（保留 Active 状态、已记录时长与结束时间，重启后继续计时）</summary>
    public void PersistStateForReboot()
    {
        lock (_lock)
        {
            SaveStateLocked();
        }
    }

    /// <summary>若存在活动会话且因关机/注销结束，先结算并入队待补报，等下次开机联网送达后自动清理</summary>
    public void FinalizeSessionForShutdown(DateTimeOffset now)
    {
        SessionReport? report = null;
        lock (_lock)
        {
            if (_state.Phase == GuardPhase.Active && _state.CurrentSession is not null)
            {
                report = BuildAndClearSessionLocked(_state.CurrentSession, now, "关机/注销结束");
                _state.Phase = GuardPhase.Unauthorized;
                SaveStateLocked();
            }
        }

        if (report is not null)
        {
            EnqueueReport(report);
            _paths.AppendLog("Engine", "关机前已保存本次使用统计，待下次联网推送后自动清理。");
        }
    }

    public bool HasRecentGracefulExit(TimeSpan maxAge, DateTimeOffset now)
    {
        if (!File.Exists(_paths.ExitMarkerPath))
            return false;

        var marker = AtomicJsonStore.LoadOrCreate(_paths.ExitMarkerPath, () => new GracefulExitMarker());
        return (now - marker.MarkedAt) <= maxAge;
    }

    /// <summary>登记一条 2 分钟延时告警（防关机/注销误报）</summary>
    public DelayedAlert ScheduleDelayedAlert(string source, string message, DateTimeOffset now)
    {
        lock (_lock)
        {
            var alert = new DelayedAlert
            {
                Source = source,
                Message = message,
                CreatedAt = now,
                SendAfter = now.AddSeconds(_config.DelayedAlertGraceSeconds)
            };
            _delayedAlerts.Add(alert);
            AtomicJsonStore.Save(_paths.DelayedAlertsPath, _delayedAlerts);
            _paths.AppendLog("Engine", $"已挂起延时告警（{_config.DelayedAlertGraceSeconds}s 后发送）：{message}");
            return alert;
        }
    }

    /// <summary>发送前统一实时状态校验：维护/静音/锁定/注销/未登录时一律禁止发送通知</summary>
    private bool CanEmitAutomaticNotification()
    {
        lock (_lock)
        {
            if (_state.Phase == GuardPhase.Maintenance || _isSessionSilent)
                return false;
        }

        if (_canSendNotification is not null && !_canSendNotification())
        {
            _paths.AppendLog("Engine", "发送前实时检测到锁定/注销/未登录状态，已拦截通知。");
            return false;
        }

        return true;
    }

    /// <summary>处理已到期且未因关机/注销取消的延时告警（维护/注销/锁屏/未登录状态下禁止发送）；每次同步磁盘以接收 Agent 写入的反向告警</summary>
    public async Task<int> FlushDueDelayedAlertsAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        if (!CanEmitAutomaticNotification())
            return 0;

        List<DelayedAlert> due;
        lock (_lock)
        {
            if (_state.Phase == GuardPhase.Maintenance || _isSessionSilent)
                return 0;

            MergeDelayedAlertsFromDiskLocked();
            due = _delayedAlerts.Where(a => now >= a.SendAfter).ToList();
        }

        if (due.Count == 0) return 0;

        var sentCount = 0;
        foreach (var alert in due)
        {
            var title = $"[{_config.DeviceName}] 异常终止/强杀告警";
            var body = $"来源：{alert.Source}\n" +
                       $"事件：{alert.Message}\n" +
                       $"发生时间：{alert.CreatedAt:yyyy-MM-dd HH:mm:ss}\n" +
                       $"确认说明：超过 {_config.DelayedAlertGraceSeconds} 秒仍未关机/注销，判定为异常结束。";

            var sent = await _notifier.SendToAllAsync(title, body, ct);
            lock (_lock)
            {
                _delayedAlerts.RemoveAll(a => a.AlertId == alert.AlertId);
                AtomicJsonStore.Save(_paths.DelayedAlertsPath, _delayedAlerts);
            }

            if (sent)
            {
                sentCount++;
            }
            else
            {
                // 当前离线，转入待补报队列，联网恢复后再发
                EnqueueReport(new SessionReport
                {
                    Title = title,
                    Body = body + "\n（产生时网络不可用，联网后补报）",
                    CreatedAt = alert.CreatedAt
                });
            }
        }

        return sentCount;
    }

    /// <summary>提交使用时间申请（支持自定义分钟数与说明）</summary>
    public async Task<(bool Accepted, string Message)> SubmitTimeRequestAsync(
        int minutes,
        string reason,
        string? userLocalAppData,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        if (minutes < 1 || minutes > _config.MaxCustomMinutes)
            return (false, $"请输入 1 ~ {_config.MaxCustomMinutes} 之间的分钟数。");

        var cleanReason = (reason ?? string.Empty).Trim();

        lock (_lock)
        {
            if (_state.Phase == GuardPhase.Maintenance)
                return (false, "当前处于维护模式。");
            if (_state.Phase == GuardPhase.Active)
                return (false, "当前已在计时使用中。");
        }

        // 提交即开始计时并通知家长；若离线/发送失败则不限制次数和时长，入队待补报
        var startTitle = $"[{_config.DeviceName}] 开始使用电脑";
        var endsAt = now.AddMinutes(minutes);
        var startBody = $"使用时长：{minutes} 分钟\n" +
                        $"说明：{(string.IsNullOrWhiteSpace(cleanReason) ? "未填写" : cleanReason)}\n" +
                        $"开始时间：{now:yyyy-MM-dd HH:mm:ss}\n" +
                        $"预计结束：{endsAt:yyyy-MM-dd HH:mm:ss}";

        var notified = await _notifier.SendToAllAsync(startTitle, startBody, ct);
        if (!notified)
        {
            EnqueueReport(new SessionReport
            {
                Title = startTitle + "（离线补报）",
                Body = startBody + "\n（开始时网络不可用，联网后补报）",
                CreatedAt = now
            });
        }

        return StartSessionDirect(
            minutes,
            cleanReason,
            notified ? "开始使用通知" : "离线自动放行",
            isOffline: !notified,
            userLocalAppData,
            now);
    }

    private (bool Accepted, string Message) StartSessionDirect(
        int minutes,
        string reason,
        string approvedBy,
        bool isOffline,
        string? userLocalAppData,
        DateTimeOffset now)
    {
        lock (_lock)
        {
            _state.Phase = GuardPhase.Active;
            _state.LastUnauthWarnAt = null;
            _state.LastExpireWarnAt = null;
            _state.CurrentSession = new ActiveSession
            {
                StartedAt = now,
                EndsAt = now.AddMinutes(minutes),
                GrantedMinutes = minutes,
                Reason = reason,
                ApprovedBy = approvedBy,
                IsOfflineGrant = isOffline,
                BrowserUserProfileDir = userLocalAppData ?? string.Empty
            };
            _statusMessage = isOffline
                ? $"网络不可用，已离线放行 {minutes} 分钟（联网后自动补报）"
                : $"已开始计时，本次可用 {minutes} 分钟";
            SaveStateLocked();
        }

        // 开始新会话意味着已处于正常运行态，清理残留的合法退出标记避免后续强杀被跳过告警
        AtomicJsonStore.TryDelete(_paths.ExitMarkerPath);
        _paths.AppendLog("Engine", $"开始使用会话：{minutes} 分钟，方式：{approvedBy}，原因：{reason}");
        return (true, _statusMessage);
    }

    /// <summary>
    /// 通过维护验证码后取消当前申请/正在计时的会话，直接回到未授权状态以便重新申请。
    /// </summary>
    public async Task<(bool Success, string Message)> CancelActiveOrPendingSessionAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        int? prevMinutes = null;
        string prevReason = string.Empty;

        lock (_lock)
        {
            if (_state.CurrentSession is not null)
            {
                prevMinutes = _state.CurrentSession.GrantedMinutes;
                prevReason = _state.CurrentSession.Reason;
                _state.CurrentSession = null;
            }

            _state.Phase = GuardPhase.Unauthorized;
            _state.MaintenanceStartedAt = null;
            _state.LastUnauthWarnAt = now;
            _state.LastExpireWarnAt = null;
            _statusMessage = "已取消原申请，请重新选择时长并提交。";
            SaveStateLocked();
        }

        AtomicJsonStore.TryDelete(_paths.ExitMarkerPath);

        if (prevMinutes.HasValue)
        {
            await _notifier.SendToAllAsync(
                $"[{_config.DeviceName}] 已取消本次使用申请",
                $"原申请时长：{prevMinutes} 分钟\n原说明：{(string.IsNullOrWhiteSpace(prevReason) ? "未填写" : prevReason)}\n操作方式：维护验证码取消（可重新申请）\n时间：{now:yyyy-MM-dd HH:mm:ss}",
                ct);
            _paths.AppendLog("Engine", $"已通过维护验证码取消原申请（{prevMinutes} 分钟），切回未授权状态。");
            return (true, "已取消原申请并恢复监控，现在可以重新申请。");
        }

        _paths.AppendLog("Engine", "当前无活动申请，已重置为未授权状态。");
        return (true, "当前没有进行中的申请，已切回未授权状态。");
    }

    /// <summary>接收来自桌面代理的前台使用时长与浏览器标题停留时长增量</summary>
    public void RecordUsageDelta(UsageDeltaPayload? delta, string? userLocalAppData)
    {
        if (delta is null) return;
        lock (_lock)
        {
            if (_state.Phase != GuardPhase.Active || _state.CurrentSession is null)
                return;

            if (!string.IsNullOrWhiteSpace(userLocalAppData) && string.IsNullOrWhiteSpace(_state.CurrentSession.BrowserUserProfileDir))
                _state.CurrentSession.BrowserUserProfileDir = userLocalAppData;

            foreach (var kv in delta.AppSeconds)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value <= 0) continue;
                _state.CurrentSession.AppUsageSeconds.TryGetValue(kv.Key, out var cur);
                _state.CurrentSession.AppUsageSeconds[kv.Key] = cur + kv.Value;
            }

            foreach (var kv in delta.BrowserTitleSeconds)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value <= 0) continue;
                _state.CurrentSession.BrowserTitleSeconds.TryGetValue(kv.Key, out var cur);
                _state.CurrentSession.BrowserTitleSeconds[kv.Key] = cur + kv.Value;
            }

            SaveStateLocked();
        }
    }

    /// <summary>周期性 tick：处理到时结算报告 + 未授权每 2 分钟警告与通知</summary>
    public async Task TickAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        SessionReport? finishedReport = null;
        bool shouldSendUnauthWarn = false;

        lock (_lock)
        {
            if (_state.Phase == GuardPhase.Active && _state.CurrentSession is not null)
            {
                if (now >= _state.CurrentSession.EndsAt)
                {
                    finishedReport = BuildAndClearSessionLocked(_state.CurrentSession, now, "时间到达");
                    _state.Phase = GuardPhase.Unauthorized;
                    _state.LastUnauthWarnAt = now;
                    _warnSequence++;
                    _statusMessage = "使用时间已到，请继续申请或关机。";
                    SaveStateLocked();
                }
            }
            else if (_state.Phase == GuardPhase.Unauthorized && !_isSessionSilent)
            {
                if (_canSendNotification is not null && !_canSendNotification())
                {
                    // 发送前实时检测到锁定/注销/未登录，不递增提醒次数也不发通知
                }
                else if (!_state.LastUnauthWarnAt.HasValue
                    || (now - _state.LastUnauthWarnAt.Value).TotalSeconds >= _config.UnauthWarnIntervalSeconds)
                {
                    shouldSendUnauthWarn = true;
                    _state.LastUnauthWarnAt = now;
                    _warnSequence++;
                    _statusMessage = "尚未获得使用授权，请申请时间或关机。";
                    SaveStateLocked();
                }
            }
        }

        if (finishedReport is not null)
        {
            EnqueueReport(finishedReport);
            await FlushPendingReportsAsync(ct);
        }

        if (shouldSendUnauthWarn)
        {
            if (CanEmitAutomaticNotification())
            {
                await _notifier.SendToAllAsync(
                    $"[{_config.DeviceName}] 未授权使用提醒",
                    $"电脑当前处于未授权状态（第 {_warnSequence} 次提醒）。\n时间：{now:yyyy-MM-dd HH:mm:ss}",
                    ct);
            }
        }
    }

    /// <summary>推送待发送报告队列（维护/注销/锁屏/未登录状态下禁止发送）；每条发送成功后立即删除并清理临时文件</summary>
    public async Task<int> FlushPendingReportsAsync(CancellationToken ct = default)
    {
        if (!CanEmitAutomaticNotification())
            return 0;

        List<SessionReport> snapshot;
        lock (_lock)
        {
            if (_state.Phase == GuardPhase.Maintenance || _isSessionSilent || _pendingReports.Count == 0)
                return 0;
            snapshot = _pendingReports.ToList();
        }

        var delivered = 0;
        foreach (var report in snapshot)
        {
            var ok = await _notifier.SendToAllAsync(report.Title, report.Body, ct);
            if (ok)
            {
                delivered++;
                if (!string.IsNullOrWhiteSpace(report.TempArtifactPath))
                    AtomicJsonStore.TryDelete(report.TempArtifactPath);

                lock (_lock)
                {
                    _pendingReports.RemoveAll(r => r.ReportId == report.ReportId);
                    AtomicJsonStore.Save(_paths.PendingReportsPath, _pendingReports);
                }

                _paths.AppendLog("Engine", $"报告推送成功并已自动清理记录：{report.Title}");
            }
            else
            {
                lock (_lock)
                {
                    var item = _pendingReports.FirstOrDefault(r => r.ReportId == report.ReportId);
                    if (item is not null)
                    {
                        item.RetryCount++;
                        AtomicJsonStore.Save(_paths.PendingReportsPath, _pendingReports);
                    }
                }
            }
        }

        return delivered;
    }

    /// <summary>申请 4 位数字维护验证码并通过通知通道发送</summary>
    public async Task<(bool Success, string Message)> RequestMaintenanceOtpAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        if (!_notifier.HasAnyConfiguredChannel)
            return (false, "尚未配置任何通知通道，无法发送维护验证码。");

        var (allowed, code, msg) = _otp.IssueCode(now);
        if (!allowed || code is null)
            return (false, msg);

        var (ok, detail) = await _notifier.SendToAllDetailedAsync(
            $"[{_config.DeviceName}] 维护验证码",
            $"本次 4 位维护验证码：{code}\n有效期：{_config.OtpValidMinutes} 分钟（用后即焚）\n如非家长本人操作，请忽略。",
            ct);

        _paths.AppendLog("OTP", ok ? $"维护验证码发送成功（{detail}）" : $"维护验证码发送失败：{detail}");
        return ok
            ? (true, $"已发送 4 位维护验证码至通知通道（{_config.OtpValidMinutes} 分钟内有效）。")
            : (false, $"通知发送失败：{detail}");
    }

    /// <summary>校验 4 位维护验证码并进入维护模式</summary>
    public (bool Success, string Message) VerifyOtpAndEnterMaintenance(string? code, DateTimeOffset now)
    {
        var (valid, msg) = _otp.Verify(code, now);
        if (!valid)
            return (false, msg);

        lock (_lock)
        {
            _state.Phase = GuardPhase.Maintenance;
            _state.MaintenanceStartedAt = now;
            _statusMessage = "已进入维护模式（已暂停一切通知与看门狗监控）。";
            SaveStateLocked();
        }

        MarkGracefulExit("维护模式");
        return (true, "验证通过，已进入维护模式。");
    }

    public void ExitMaintenance(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_state.Phase != GuardPhase.Maintenance) return;
            _state.Phase = _state.CurrentSession is not null && now < _state.CurrentSession.EndsAt
                ? GuardPhase.Active
                : GuardPhase.Unauthorized;
            _state.MaintenanceStartedAt = null;
            _state.LastUnauthWarnAt = now;
            _statusMessage = _state.Phase == GuardPhase.Active ? "已恢复计时监控。" : "已恢复未授权提醒监控。";
            SaveStateLocked();
        }

        AtomicJsonStore.TryDelete(_paths.ExitMarkerPath);
    }

    public ServiceSnapshot GetSnapshot(DateTimeOffset now)
    {
        lock (_lock)
        {
            var remaining = 0;
            var granted = 0;
            var isOffline = false;
            var showWarningBanner = false;

            if (_state.Phase == GuardPhase.Active && _state.CurrentSession is not null)
            {
                remaining = (int)Math.Max(0, Math.Ceiling((_state.CurrentSession.EndsAt - now).TotalSeconds));
                granted = _state.CurrentSession.GrantedMinutes;
                isOffline = _state.CurrentSession.IsOfflineGrant;
                showWarningBanner = remaining > 0 && remaining <= _config.WarningBeforeEndMinutes * 60;
            }

            return new ServiceSnapshot
            {
                Phase = _state.Phase,
                DeviceName = _config.DeviceName,
                ServerTime = now,
                RemainingSeconds = remaining,
                GrantedMinutes = granted,
                IsOfflineGrant = isOffline,
                PresetDurationsMinutes = _config.PresetDurationsMinutes,
                MaxCustomMinutes = _config.MaxCustomMinutes,
                PendingReportCount = _pendingReports.Count,
                PendingDelayedAlertCount = _delayedAlerts.Count,
                WarnSequence = _warnSequence,
                StatusMessage = _statusMessage,
                ShouldShowPrompt = _state.Phase == GuardPhase.Unauthorized,
                ShouldShowWarningBanner = showWarningBanner,
                EnableDaclProtection = _config.EnableDaclProtection
            };
        }
    }

    private SessionReport BuildAndClearSessionLocked(ActiveSession session, DateTimeOffset endedAt, string endReason)
    {
        var websites = BrowserHistoryReader.CollectSessionWebsites(
            session.BrowserUserProfileDir,
            session.StartedAt,
            session.BrowserTitleSeconds,
            _paths.TempDir);

        var body = FormatSessionReport(session, endedAt, endReason, websites);
        _state.CurrentSession = null;

        return new SessionReport
        {
            Title = $"[{_config.DeviceName}] 本次使用统计报告（{endReason}）",
            Body = body,
            CreatedAt = endedAt
        };
    }

    private static string FormatSessionReport(
        ActiveSession session,
        DateTimeOffset endedAt,
        string endReason,
        List<WebsiteUsageEntry> websites)
    {
        var sb = new StringBuilder();
        var actualMinutes = Math.Max(0, (int)Math.Round((endedAt - session.StartedAt).TotalMinutes));

        sb.AppendLine($"结束原因：{endReason}");
        sb.AppendLine($"授权方式：{session.ApprovedBy}{(session.IsOfflineGrant ? "（离线）" : "")}");
        sb.AppendLine($"申请说明：{(string.IsNullOrWhiteSpace(session.Reason) ? "未填写" : session.Reason)}");
        sb.AppendLine($"时间范围：{session.StartedAt:HH:mm:ss} ~ {endedAt:HH:mm:ss}（约 {actualMinutes} 分钟 / 授权 {session.GrantedMinutes} 分钟）");
        sb.AppendLine();

        sb.AppendLine("【使用软件 Top 10】");
        var topApps = session.AppUsageSeconds
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .ToList();
        if (topApps.Count == 0)
        {
            sb.AppendLine("- 无前台软件记录");
        }
        else
        {
            foreach (var app in topApps)
                sb.AppendLine($"- {app.Key}：{FormatDuration(app.Value)}");
        }

        sb.AppendLine();
        sb.AppendLine("【访问网站与时长 Top 15】");
        if (websites.Count == 0)
        {
            sb.AppendLine("- 无新增浏览器访问记录");
        }
        else
        {
            foreach (var site in websites.Take(15))
                sb.AppendLine($"- {site.Domain}：访问 {site.Visits} 次，停留 {FormatDuration(site.DurationSeconds)}");
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds < 60) return $"{Math.Max(0, totalSeconds)} 秒";
        var hours = totalSeconds / 3600;
        var mins = (totalSeconds % 3600) / 60;
        var secs = totalSeconds % 60;
        if (hours > 0) return $"{hours}小时{mins}分";
        return secs > 0 ? $"{mins}分{secs}秒" : $"{mins}分钟";
    }

    private void MergeDelayedAlertsFromDiskLocked()
    {
        try
        {
            if (!File.Exists(_paths.DelayedAlertsPath))
                return;

            var diskAlerts = AtomicJsonStore.LoadOrCreate(_paths.DelayedAlertsPath, () => new List<DelayedAlert>());
            var existingIds = _delayedAlerts.Select(a => a.AlertId).ToHashSet(StringComparer.Ordinal);
            foreach (var item in diskAlerts)
            {
                if (!existingIds.Contains(item.AlertId))
                {
                    _delayedAlerts.Add(item);
                    existingIds.Add(item.AlertId);
                }
            }
        }
        catch
        {
            // 忽略磁盘瞬时读取异常
        }
    }

    /// <summary>服务正常启动时检查上次是否未正常退出（排除关机/重启），若是则挂起 2 分钟延时告警</summary>
    public bool DetectPreviousAbnormalServiceExit(DateTimeOffset bootTime, DateTimeOffset now)
    {
        var flagPath = _paths.ServiceRunningFlagPath;
        var hadAbnormalExit = false;

        try
        {
            if (File.Exists(flagPath))
            {
                var prev = AtomicJsonStore.LoadOrCreate(flagPath, () => new GracefulExitMarker());
                // 只有在本次开机之后写入、且没有配套合法退出标记时，才判定为进程被强杀/崩溃
                if (prev.MarkedAt >= bootTime && !HasRecentGracefulExit(TimeSpan.FromMinutes(3), now))
                {
                    hadAbnormalExit = true;
                    ScheduleDelayedAlert(
                        "KidGuard.Service 自检",
                        $"检测到服务上次在 {prev.MarkedAt:HH:mm:ss} 后异常终止或被强杀，现已恢复运行。",
                        now);
                }
            }

            // 写入本次运行中标记（仅正常关机/注销/维护退出时清除）
            AtomicJsonStore.Save(flagPath, new GracefulExitMarker
            {
                Reason = "service_running",
                MarkedAt = now
            });
        }
        catch (Exception ex)
        {
            _paths.AppendLog("Engine", $"服务异常退出自检异常：{ex.Message}");
        }

        return hadAbnormalExit;
    }

    public void ClearServiceRunningFlag()
    {
        AtomicJsonStore.TryDelete(_paths.ServiceRunningFlagPath);
    }

    private void EnqueueReport(SessionReport report)
    {
        lock (_lock)
        {
            _pendingReports.Add(report);
            AtomicJsonStore.Save(_paths.PendingReportsPath, _pendingReports);
        }
    }

    private void SaveStateLocked()
    {
        AtomicJsonStore.Save(_paths.StatePath, _state);
    }
}
