using System.Text.Json;
using System.Text.Json.Serialization;

namespace KidGuard.Core.Config;

public sealed class AppConfig
{
    public string DeviceName { get; set; } = "家里电脑";
    public string ServiceName { get; set; } = "KidGuardService";

    /// <summary>看门狗检查间隔（秒），默认 90 秒（1~2 分钟）</summary>
    public int WatchdogIntervalSeconds { get; set; } = 90;

    /// <summary>未授权状态警告与通知间隔（秒），默认 120 秒（2 分钟）</summary>
    public int UnauthWarnIntervalSeconds { get; set; } = 120;

    /// <summary>结束前多少分钟开始弹出提醒</summary>
    public int WarningBeforeEndMinutes { get; set; } = 5;

    /// <summary>临期提醒重复间隔（秒），默认 60 秒（1 分钟）</summary>
    public int WarningRepeatSeconds { get; set; } = 60;

    /// <summary>异常结束延时告警缓冲（秒），默认 15 秒（支持设为 0 即时发送），用于避开关机/重启瞬间竞态</summary>
    public int DelayedAlertGraceSeconds { get; set; } = 15;

    public int[] PresetDurationsMinutes { get; set; } = [15, 30, 60];
    public int MaxCustomMinutes { get; set; } = 480;

    /// <summary>4 位维护验证码参数</summary>
    public int OtpValidMinutes { get; set; } = 5;
    public int OtpCooldownSeconds { get; set; } = 60;
    public int OtpMaxAttempts { get; set; } = 5;
    public int OtpLockoutMinutes { get; set; } = 10;

    /// <summary>是否启用 DACL 加固防护（阻拦任务管理器直接结束/停止）</summary>
    public bool EnableDaclProtection { get; set; } = true;

    /// <summary>Agent 可执行文件路径；为空则自动探测同目录或兄弟目录</summary>
    public string AgentExePath { get; set; } = string.Empty;

    public NotificationChannelsConfig Channels { get; set; } = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>单行紧凑 JSON 选项，专用于 Named Pipe 行协议，避免 ReadLineAsync 截断多行 JSON</summary>
    public static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public void Normalize()
    {
        if (string.IsNullOrWhiteSpace(DeviceName)) DeviceName = "家里电脑";
        if (string.IsNullOrWhiteSpace(ServiceName)) ServiceName = "KidGuardService";
        WatchdogIntervalSeconds = Math.Clamp(WatchdogIntervalSeconds, 30, 300);
        UnauthWarnIntervalSeconds = Math.Clamp(UnauthWarnIntervalSeconds, 30, 600);
        WarningBeforeEndMinutes = Math.Clamp(WarningBeforeEndMinutes, 1, 30);
        WarningRepeatSeconds = Math.Clamp(WarningRepeatSeconds, 15, 300);
        DelayedAlertGraceSeconds = Math.Clamp(DelayedAlertGraceSeconds, 0, 600);
        MaxCustomMinutes = Math.Clamp(MaxCustomMinutes, 15, 1440);
        OtpValidMinutes = Math.Clamp(OtpValidMinutes, 1, 30);
        OtpCooldownSeconds = Math.Clamp(OtpCooldownSeconds, 10, 300);
        OtpMaxAttempts = Math.Clamp(OtpMaxAttempts, 3, 10);
        OtpLockoutMinutes = Math.Clamp(OtpLockoutMinutes, 1, 60);
        if (PresetDurationsMinutes is null || PresetDurationsMinutes.Length == 0)
            PresetDurationsMinutes = [15, 30, 60];
    }

    public static AppConfig LoadOrDefault(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg is not null)
                {
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch
        {
            // 配置损坏时回退默认值，避免服务无法启动
        }

        var fallback = new AppConfig();
        fallback.Normalize();
        return fallback;
    }

    public void Save(string path)
    {
        Normalize();
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class NotificationChannelsConfig
{
    public TelegramConfig Telegram { get; set; } = new();
    public WeComWebhookConfig WecomWebhook { get; set; } = new();
    public PushPlusConfig PushPlus { get; set; } = new();
    public ServerChanConfig ServerChan { get; set; } = new();
}

public sealed class TelegramConfig
{
    public bool Enabled { get; set; }
    public string BotToken { get; set; } = string.Empty;
    public string ChatId { get; set; } = string.Empty;
    public bool EnableApprovalButtons { get; set; } = true;
    public string ApiBaseUrl { get; set; } = "https://api.telegram.org";

    public bool IsConfigured => Enabled
        && !string.IsNullOrWhiteSpace(BotToken)
        && !string.IsNullOrWhiteSpace(ChatId);
}

public sealed class WeComWebhookConfig
{
    public bool Enabled { get; set; }
    public string WebhookUrl { get; set; } = string.Empty;
    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(WebhookUrl);
}

public sealed class PushPlusConfig
{
    public bool Enabled { get; set; }
    public string Token { get; set; } = string.Empty;
    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(Token);
}

public sealed class ServerChanConfig
{
    public bool Enabled { get; set; }
    public string SendKey { get; set; } = string.Empty;
    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(SendKey);
}
