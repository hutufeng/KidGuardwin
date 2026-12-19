namespace KidGuard.Core.Models;

public sealed class IpcRequest
{
    public string Command { get; set; } = string.Empty;
    public int Minutes { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string OtpCode { get; set; } = string.Empty;
    public string UserLocalAppData { get; set; } = string.Empty;
    public UsageDeltaPayload? UsageDelta { get; set; }
}

public sealed class UsageDeltaPayload
{
    public Dictionary<string, int> AppSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> BrowserTitleSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class IpcResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public ServiceSnapshot? Snapshot { get; set; }
}

public static class IpcCommands
{
    public const string GetSnapshot = "get_snapshot";
    public const string Heartbeat = "heartbeat";
    public const string RequestTime = "request_time";
    public const string RequestOtp = "request_otp";
    public const string VerifyOtpEnterMaintenance = "verify_otp_maintenance";
    public const string ExitMaintenance = "exit_maintenance";
    public const string NotifyGracefulExit = "graceful_exit";
    public const string RequestShutdown = "request_shutdown";
    public const string CancelPendingRequest = "cancel_pending";
    public const string CancelActiveSession = "cancel_active_session";
}
