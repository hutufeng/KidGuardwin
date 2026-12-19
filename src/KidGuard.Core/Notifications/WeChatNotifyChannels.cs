using System.Net.Http.Json;
using System.Text.Json;
using KidGuard.Core.Config;

namespace KidGuard.Core.Notifications;

/// <summary>企业微信群机器人 Webhook（仅通知，不支持审批）</summary>
public sealed class WeComWebhookChannel : INotificationChannel
{
    private readonly WeComWebhookConfig _config;
    private readonly HttpClient _http;

    public string Name => "WeComWebhook";
    public bool SupportsApproval => false;

    public WeComWebhookChannel(WeComWebhookConfig config, HttpClient? httpClient = null)
    {
        _config = config;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<NotificationSendResult> SendAsync(string title, string body, CancellationToken ct = default)
    {
        if (!_config.IsConfigured)
            return new NotificationSendResult(false, Error: "企业微信 Webhook 未配置");

        try
        {
            var payload = new
            {
                msgtype = "text",
                text = new { content = $"{title}\n\n{body}" }
            };

            using var resp = await _http.PostAsJsonAsync(_config.WebhookUrl, payload, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new NotificationSendResult(false, Error: $"HTTP {(int)resp.StatusCode}: {text}");

            using var doc = JsonDocument.Parse(text);
            var errCode = doc.RootElement.TryGetProperty("errcode", out var ec) ? ec.GetInt32() : -1;
            return errCode == 0
                ? new NotificationSendResult(true)
                : new NotificationSendResult(false, Error: $"errcode={errCode}: {text}");
        }
        catch (Exception ex)
        {
            return new NotificationSendResult(false, Error: ex.Message);
        }
    }
}

/// <summary>PushPlus 微信推送（仅通知，不支持审批）</summary>
public sealed class PushPlusChannel : INotificationChannel
{
    private readonly PushPlusConfig _config;
    private readonly HttpClient _http;

    public string Name => "PushPlus";
    public bool SupportsApproval => false;

    public PushPlusChannel(PushPlusConfig config, HttpClient? httpClient = null)
    {
        _config = config;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<NotificationSendResult> SendAsync(string title, string body, CancellationToken ct = default)
    {
        if (!_config.IsConfigured)
            return new NotificationSendResult(false, Error: "PushPlus 未配置");

        try
        {
            var payload = new
            {
                token = _config.Token,
                title,
                content = body.Replace("\n", "<br/>"),
                template = "html"
            };

            using var resp = await _http.PostAsJsonAsync("https://www.pushplus.plus/send", payload, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new NotificationSendResult(false, Error: $"HTTP {(int)resp.StatusCode}: {text}");

            using var doc = JsonDocument.Parse(text);
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            return code == 200
                ? new NotificationSendResult(true)
                : new NotificationSendResult(false, Error: $"code={code}: {text}");
        }
        catch (Exception ex)
        {
            return new NotificationSendResult(false, Error: ex.Message);
        }
    }
}

/// <summary>Server酱 Turbo 微信推送（仅通知，不支持审批）</summary>
public sealed class ServerChanChannel : INotificationChannel
{
    private readonly ServerChanConfig _config;
    private readonly HttpClient _http;

    public string Name => "ServerChan";
    public bool SupportsApproval => false;

    public ServerChanChannel(ServerChanConfig config, HttpClient? httpClient = null)
    {
        _config = config;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<NotificationSendResult> SendAsync(string title, string body, CancellationToken ct = default)
    {
        if (!_config.IsConfigured)
            return new NotificationSendResult(false, Error: "Server酱 未配置");

        try
        {
            var url = $"https://sctapi.ftqq.com/{_config.SendKey}.send";
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["title"] = title,
                ["desp"] = body
            });

            using var resp = await _http.PostAsync(url, content, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new NotificationSendResult(false, Error: $"HTTP {(int)resp.StatusCode}: {text}");

            using var doc = JsonDocument.Parse(text);
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            return code == 0
                ? new NotificationSendResult(true)
                : new NotificationSendResult(false, Error: $"code={code}: {text}");
        }
        catch (Exception ex)
        {
            return new NotificationSendResult(false, Error: ex.Message);
        }
    }
}
