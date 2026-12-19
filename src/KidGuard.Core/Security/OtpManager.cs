using System.Security.Cryptography;

namespace KidGuard.Core.Security;

public sealed class OtpManager
{
    private readonly object _lock = new();
    private readonly int _validMinutes;
    private readonly int _cooldownSeconds;
    private readonly int _maxAttempts;
    private readonly int _lockoutMinutes;

    private string? _currentCode;
    private DateTimeOffset? _expiresAt;
    private DateTimeOffset? _lastSentAt;
    private DateTimeOffset? _lockedUntil;
    private int _failedAttempts;

    public OtpManager(int validMinutes = 5, int cooldownSeconds = 60, int maxAttempts = 5, int lockoutMinutes = 10)
    {
        _validMinutes = Math.Clamp(validMinutes, 1, 30);
        _cooldownSeconds = Math.Clamp(cooldownSeconds, 10, 300);
        _maxAttempts = Math.Clamp(maxAttempts, 3, 10);
        _lockoutMinutes = Math.Clamp(lockoutMinutes, 1, 60);
    }

    /// <summary>生成 4 位数字一次性维护验证码</summary>
    public (bool Allowed, string? Code, string Message) IssueCode(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_lockedUntil.HasValue && now < _lockedUntil.Value)
            {
                var left = (int)Math.Ceiling((_lockedUntil.Value - now).TotalSeconds);
                return (false, null, $"尝试次数过多，请 {left} 秒后重试。");
            }

            if (_lastSentAt.HasValue)
            {
                var elapsed = (now - _lastSentAt.Value).TotalSeconds;
                if (elapsed < _cooldownSeconds)
                {
                    var wait = (int)Math.Ceiling(_cooldownSeconds - elapsed);
                    return (false, null, $"发送过于频繁，请 {wait} 秒后再获取。");
                }
            }

            var value = RandomNumberGenerator.GetInt32(0, 10000);
            _currentCode = value.ToString("D4");
            _expiresAt = now.AddMinutes(_validMinutes);
            _lastSentAt = now;
            _failedAttempts = 0;

            return (true, _currentCode, $"验证码已生成，{_validMinutes} 分钟内有效。");
        }
    }

    /// <summary>验证 4 位 OTP，成功后立即作废</summary>
    public (bool Valid, string Message) Verify(string? input, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_lockedUntil.HasValue && now < _lockedUntil.Value)
            {
                var left = (int)Math.Ceiling((_lockedUntil.Value - now).TotalSeconds);
                return (false, $"已锁定，请 {left} 秒后再试。");
            }

            if (string.IsNullOrEmpty(_currentCode) || !_expiresAt.HasValue)
                return (false, "尚未获取验证码，请先点击获取验证码。");

            if (now > _expiresAt.Value)
            {
                ClearInternal();
                return (false, "验证码已过期，请重新获取。");
            }

            var candidate = (input ?? string.Empty).Trim();
            if (candidate.Length == 4 && candidate == _currentCode)
            {
                ClearInternal();
                return (true, "验证通过。");
            }

            _failedAttempts++;
            if (_failedAttempts >= _maxAttempts)
            {
                _lockedUntil = now.AddMinutes(_lockoutMinutes);
                ClearInternal();
                return (false, $"连续错误 {_maxAttempts} 次，已锁定 {_lockoutMinutes} 分钟。");
            }

            return (false, $"验证码错误，还可尝试 {_maxAttempts - _failedAttempts} 次。");
        }
    }

    private void ClearInternal()
    {
        _currentCode = null;
        _expiresAt = null;
        _failedAttempts = 0;
    }
}
