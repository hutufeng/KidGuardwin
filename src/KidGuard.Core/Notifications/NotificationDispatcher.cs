using KidGuard.Core.Config;

namespace KidGuard.Core.Notifications;

public interface INotificationDispatcher
{
    bool HasAnyConfiguredChannel { get; }
    bool SupportsRemoteApproval { get; }
    string EnabledChannelNames => string.Empty;
    Task<bool> SendToAllAsync(string title, string body, CancellationToken ct = default);
    async Task<(bool Success, string Detail)> SendToAllDetailedAsync(string title, string body, CancellationToken ct = default)
    {
        var ok = await SendToAllAsync(title, body, ct);
        return (ok, ok ? "发送成功" : "通知发送失败");
    }
    Task<NotificationSendResult> SendApprovalRequestAsync(
        string requestId,
        string deviceName,
        int requestedMinutes,
        int[] presetMinutes,
        string reason,
        CancellationToken ct = default);
    Task<IReadOnlyList<ApprovalDecision>> PollApprovalsAsync(CancellationToken ct = default);
}

public sealed class NotificationDispatcher : INotificationDispatcher
{
    private readonly List<INotificationChannel> _channels = [];
    private readonly IApprovalChannel? _approvalChannel;

    public bool HasAnyConfiguredChannel => _channels.Count > 0;
    public bool SupportsRemoteApproval => _approvalChannel is { SupportsApproval: true };
    public string EnabledChannelNames => _channels.Count == 0
        ? "（无）"
        : string.Join(", ", _channels.Select(c => c.Name));

    public NotificationDispatcher(AppConfig config)
    {
        if (config.Channels.Telegram.IsConfigured)
        {
            var tg = new TelegramChannel(config.Channels.Telegram);
            _channels.Add(tg);
            if (tg.SupportsApproval) _approvalChannel = tg;
        }

        if (config.Channels.WecomWebhook.IsConfigured)
            _channels.Add(new WeComWebhookChannel(config.Channels.WecomWebhook));

        if (config.Channels.PushPlus.IsConfigured)
            _channels.Add(new PushPlusChannel(config.Channels.PushPlus));

        if (config.Channels.ServerChan.IsConfigured)
            _channels.Add(new ServerChanChannel(config.Channels.ServerChan));
    }

    public NotificationDispatcher(IEnumerable<INotificationChannel> channels)
    {
        foreach (var ch in channels)
        {
            _channels.Add(ch);
            if (_approvalChannel is null && ch is IApprovalChannel ac && ac.SupportsApproval)
                _approvalChannel = ac;
        }
    }

    public async Task<bool> SendToAllAsync(string title, string body, CancellationToken ct = default)
    {
        var (ok, _) = await SendToAllDetailedAsync(title, body, ct);
        return ok;
    }

    public async Task<(bool Success, string Detail)> SendToAllDetailedAsync(string title, string body, CancellationToken ct = default)
    {
        if (_channels.Count == 0)
            return (false, "未启用任何通知通道（请检查 config.json 中对应 enabled 及密钥）");

        var pairs = await Task.WhenAll(_channels.Select(async ch =>
            (ch.Name, Result: await ch.SendAsync(title, body, ct))));

        var anyOk = pairs.Any(p => p.Result.Success);
        var errors = pairs
            .Where(p => !p.Result.Success)
            .Select(p => $"{p.Name}: {p.Result.Error ?? "未知错误"}")
            .ToList();

        if (anyOk)
            return (true, errors.Count == 0 ? "全部通道发送成功" : $"部分通道成功（失败：{string.Join("；", errors)}）");

        return (false, string.Join("；", errors));
    }

    public async Task<NotificationSendResult> SendApprovalRequestAsync(
        string requestId,
        string deviceName,
        int requestedMinutes,
        int[] presetMinutes,
        string reason,
        CancellationToken ct = default)
    {
        if (_approvalChannel is null || !_approvalChannel.SupportsApproval)
            return new NotificationSendResult(false, Error: "当前未启用支持审批的通道");

        return await _approvalChannel.SendApprovalRequestAsync(
            requestId, deviceName, requestedMinutes, presetMinutes, reason, ct);
    }

    public async Task<IReadOnlyList<ApprovalDecision>> PollApprovalsAsync(CancellationToken ct = default)
    {
        if (_approvalChannel is null || !_approvalChannel.SupportsApproval)
            return [];

        return await _approvalChannel.PollDecisionsAsync(ct);
    }
}
