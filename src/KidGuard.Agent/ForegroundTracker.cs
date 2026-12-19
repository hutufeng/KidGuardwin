using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using KidGuard.Core.Models;

namespace KidGuard.Agent;

public sealed class ForegroundTracker
{
    private readonly object _lock = new();
    private readonly HashSet<string> _browserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "brave", "firefox", "opera", "vivaldi"
    };

    private Dictionary<string, int> _appSeconds = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _browserTitleSeconds = new(StringComparer.OrdinalIgnoreCase);

    public void Sample(int elapsedSeconds)
    {
        if (elapsedSeconds <= 0) return;

        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return;

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return;

        string processName;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            processName = proc.ProcessName;
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(processName)) return;

        var title = ReadWindowTitle(hwnd);

        lock (_lock)
        {
            _appSeconds.TryGetValue(processName, out var cur);
            _appSeconds[processName] = cur + elapsedSeconds;

            if (_browserProcesses.Contains(processName) && !string.IsNullOrWhiteSpace(title))
            {
                _browserTitleSeconds.TryGetValue(title, out var tCur);
                _browserTitleSeconds[title] = tCur + elapsedSeconds;
            }
        }
    }

    public UsageDeltaPayload? FlushDelta()
    {
        lock (_lock)
        {
            if (_appSeconds.Count == 0 && _browserTitleSeconds.Count == 0)
                return null;

            var payload = new UsageDeltaPayload
            {
                AppSeconds = _appSeconds,
                BrowserTitleSeconds = _browserTitleSeconds
            };

            _appSeconds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _browserTitleSeconds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            return payload;
        }
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        var len = GetWindowText(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString().Trim() : string.Empty;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
}
