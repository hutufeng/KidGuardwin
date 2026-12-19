namespace KidGuard.Core.Models;

public enum GuardPhase
{
    /// <summary>未授权（开机未申请或时间已到），每 2 分钟警告并通知</summary>
    Unauthorized,

    /// <summary>已提交申请，正在等待 Telegram 审批按钮</summary>
    PendingApproval,

    /// <summary>正常使用中（计时运行）</summary>
    Active,

    /// <summary>维护模式（通过 4 位 OTP 验证码解锁）</summary>
    Maintenance
}

public sealed class GuardState
{
    public GuardPhase Phase { get; set; } = GuardPhase.Unauthorized;
    public ActiveSession? CurrentSession { get; set; }
    public PendingRequest? PendingRequest { get; set; }
    public DateTimeOffset? LastUnauthWarnAt { get; set; }
    public DateTimeOffset? LastExpireWarnAt { get; set; }
    public DateTimeOffset? MaintenanceStartedAt { get; set; }
}

public sealed class PendingRequest
{
    public string RequestId { get; set; } = string.Empty;
    public int RequestedMinutes { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTimeOffset RequestedAt { get; set; }
    public string? TelegramMessageId { get; set; }
}

public sealed class ActiveSession
{
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public int GrantedMinutes { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string ApprovedBy { get; set; } = string.Empty;
    public bool IsOfflineGrant { get; set; }
    public string BrowserUserProfileDir { get; set; } = string.Empty;

    /// <summary>进程名 -> 累计前台秒数</summary>
    public Dictionary<string, int> AppUsageSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>浏览器窗口标题 -> 累计前台秒数（用于在无 visit_duration 时回填网站停留时长）</summary>
    public Dictionary<string, int> BrowserTitleSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class WebsiteUsageEntry
{
    public string Domain { get; set; } = string.Empty;
    public int Visits { get; set; }
    public int DurationSeconds { get; set; }
}

public sealed class SessionReport
{
    public string ReportId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public int RetryCount { get; set; }
    public string? TempArtifactPath { get; set; }
}

public sealed class DelayedAlert
{
    public string AlertId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Source { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset SendAfter { get; set; }
}

public sealed class GracefulExitMarker
{
    public string Reason { get; set; } = string.Empty;
    public DateTimeOffset MarkedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class ServiceSnapshot
{
    public GuardPhase Phase { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public DateTimeOffset ServerTime { get; set; } = DateTimeOffset.Now;
    public int RemainingSeconds { get; set; }
    public int GrantedMinutes { get; set; }
    public bool IsOfflineGrant { get; set; }
    public bool SupportsRemoteApproval { get; set; }
    public int[] PresetDurationsMinutes { get; set; } = [15, 30, 60];
    public int MaxCustomMinutes { get; set; } = 480;
    public int PendingReportCount { get; set; }
    public int PendingDelayedAlertCount { get; set; }
    public int WarnSequence { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
    public bool ShouldShowPrompt { get; set; }
    public bool ShouldShowWarningBanner { get; set; }
    public bool EnableDaclProtection { get; set; }
}
