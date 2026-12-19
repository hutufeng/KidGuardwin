namespace KidGuard.Core.Notifications;

public sealed record NotificationSendResult(bool Success, string? MessageId = null, string? Error = null);

public sealed record ApprovalDecision(string RequestId, bool Approved, int GrantedMinutes, string DecidedBy);

public interface INotificationChannel
{
    string Name { get; }
    bool SupportsApproval { get; }
    Task<NotificationSendResult> SendAsync(string title, string body, CancellationToken ct = default);
}

public interface IApprovalChannel : INotificationChannel
{
    Task<NotificationSendResult> SendApprovalRequestAsync(
        string requestId,
        string deviceName,
        int requestedMinutes,
        int[] presetMinutes,
        string reason,
        CancellationToken ct = default);

    Task<IReadOnlyList<ApprovalDecision>> PollDecisionsAsync(CancellationToken ct = default);
}
