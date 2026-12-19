using System.Net.Http.Json;
using System.Text.Json;
using KidGuard.Core.Config;

namespace KidGuard.Core.Notifications;

public sealed class TelegramChannel : IApprovalChannel
{
    private readonly TelegramConfig _config;
    private readonly HttpClient _http;
    private long _lastUpdateOffset;

    public string Name => "Telegram";
    public bool SupportsApproval => _config.IsConfigured && _config.EnableApprovalButtons;

    public TelegramChannel(TelegramConfig config, HttpClient? httpClient = null)
    {
        _config = config;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    }

    private string BaseUrl => $"{_config.ApiBaseUrl.TrimEnd('/')}/bot{_config.BotToken}";

    public async Task<NotificationSendResult> SendAsync(string title, string body, CancellationToken ct = default)
    {
        if (!_config.IsConfigured)
            return new NotificationSendResult(false, Error: "Telegram 未配置");

        try
        {
            var payload = new
            {
                chat_id = _config.ChatId,
                text = $"{title}\n\n{body}",
                disable_web_page_preview = true
            };

            using var resp = await _http.PostAsJsonAsync($"{BaseUrl}/sendMessage", payload, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new NotificationSendResult(false, Error: $"HTTP {(int)resp.StatusCode}: {json}");

            return new NotificationSendResult(true, ExtractMessageId(json));
        }
        catch (Exception ex)
        {
            return new NotificationSendResult(false, Error: ex.Message);
        }
    }

    public async Task<NotificationSendResult> SendApprovalRequestAsync(
        string requestId,
        string deviceName,
        int requestedMinutes,
        int[] presetMinutes,
        string reason,
        CancellationToken ct = default)
    {
        if (!_config.IsConfigured)
            return new NotificationSendResult(false, Error: "Telegram 未配置");

        try
        {
            var durations = presetMinutes
                .Append(requestedMinutes)
                .Where(m => m > 0)
                .Distinct()
                .OrderBy(m => m)
                .Take(4)
                .ToArray();

            var approveRow = durations
                .Select(m => new { text = $"同意 {m} 分钟", callback_data = $"kg:ok:{requestId}:{m}" })
                .ToArray();

            var keyboard = new
            {
                inline_keyboard = new object[]
                {
                    approveRow,
                    new[] { new { text = "拒绝本次申请", callback_data = $"kg:no:{requestId}:0" } }
                }
            };

            var text = $"[{deviceName}] 使用时间申请\n\n" +
                       $"申请时长：{requestedMinutes} 分钟\n" +
                       $"说明：{(string.IsNullOrWhiteSpace(reason) ? "未填写" : reason)}\n" +
                       $"申请时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n\n" +
                       "请点击下方按钮审批：";

            var payload = new
            {
                chat_id = _config.ChatId,
                text,
                reply_markup = keyboard
            };

            using var resp = await _http.PostAsJsonAsync($"{BaseUrl}/sendMessage", payload, ct);
            var json = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new NotificationSendResult(false, Error: $"HTTP {(int)resp.StatusCode}: {json}");

            return new NotificationSendResult(true, ExtractMessageId(json));
        }
        catch (Exception ex)
        {
            return new NotificationSendResult(false, Error: ex.Message);
        }
    }

    public async Task<IReadOnlyList<ApprovalDecision>> PollDecisionsAsync(CancellationToken ct = default)
    {
        if (!SupportsApproval)
            return [];

        var decisions = new List<ApprovalDecision>();
        try
        {
            var url = $"{BaseUrl}/getUpdates?timeout=10&allowed_updates=[\"callback_query\"]";
            if (_lastUpdateOffset > 0)
                url += $"&offset={_lastUpdateOffset}";

            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return decisions;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return decisions;
            if (!doc.RootElement.TryGetProperty("result", out var resultEl))
                return decisions;

            foreach (var update in resultEl.EnumerateArray())
            {
                if (update.TryGetProperty("update_id", out var uidEl))
                    _lastUpdateOffset = Math.Max(_lastUpdateOffset, uidEl.GetInt64() + 1);

                if (!update.TryGetProperty("callback_query", out var cbEl))
                    continue;

                var cbId = cbEl.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var data = cbEl.TryGetProperty("data", out var dataEl) ? dataEl.GetString() : null;
                var fromChat = cbEl.TryGetProperty("message", out var msgEl)
                    && msgEl.TryGetProperty("chat", out var chatEl)
                    && chatEl.TryGetProperty("id", out var chatIdEl)
                    ? chatIdEl.ToString()
                    : null;

                // 仅信任配置中的 chat_id，防止他人伪造回调
                if (!string.Equals(fromChat, _config.ChatId, StringComparison.Ordinal))
                    continue;

                if (string.IsNullOrEmpty(data) || !data.StartsWith("kg:", StringComparison.Ordinal))
                    continue;

                var parts = data.Split(':');
                if (parts.Length != 4) continue;

                var action = parts[1];
                var requestId = parts[2];
                if (!int.TryParse(parts[3], out var minutes)) continue;

                var sender = cbEl.TryGetProperty("from", out var fromEl)
                    && fromEl.TryGetProperty("first_name", out var fnEl)
                    ? fnEl.GetString() ?? "Telegram家长"
                    : "Telegram家长";

                var approved = action == "ok" && minutes > 0;
                decisions.Add(new ApprovalDecision(requestId, approved, minutes, sender));

                if (!string.IsNullOrEmpty(cbId))
                    await AnswerCallbackAsync(cbId, approved ? $"已同意 {minutes} 分钟" : "已拒绝申请", ct);
            }
        }
        catch
        {
            // 轮询网络波动属于常态，下一轮继续
        }

        return decisions;
    }

    private async Task AnswerCallbackAsync(string callbackQueryId, string text, CancellationToken ct)
    {
        try
        {
            await _http.PostAsJsonAsync(
                $"{BaseUrl}/answerCallbackQuery",
                new { callback_query_id = callbackQueryId, text },
                ct);
        }
        catch
        {
            // 忽略
        }
    }

    private static string? ExtractMessageId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("result", out var res)
                && res.TryGetProperty("message_id", out var mid))
                return mid.ToString();
        }
        catch
        {
            // 忽略
        }

        return null;
    }
}
