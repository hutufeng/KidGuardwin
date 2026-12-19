using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace KidGuard.Core.Security;

public static class Win32Security
{
    private const int PROCESS_TERMINATE = 0x0001;
    private const int PROCESS_SUSPEND_RESUME = 0x0800;
    private const int PROCESS_SET_INFORMATION = 0x0200;
    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const int SE_KERNEL_OBJECT = 6;
    private const int SE_SERVICE = 2;

    /// <summary>获取本次 Windows 系统启动时间（用于 2 分钟延时告警判定是否已关机/重启）</summary>
    public static DateTimeOffset GetSystemBootTime()
    {
        var uptimeMs = Environment.TickCount64;
        return DateTimeOffset.Now - TimeSpan.FromMilliseconds(Math.Max(0, uptimeMs));
    }

    /// <summary>对当前进程应用 DACL 加固，拒绝普通/管理员令牌直接 TerminateProcess</summary>
    public static bool TryProtectCurrentProcess(out string message)
    {
        try
        {
            var currentPid = Environment.ProcessId;
            using var proc = Process.GetProcessById(currentPid);
            // 为自身 DACL 添加 Deny Rule（仅拦截常规结束/挂起，维护模式可正常退出）
            var sidEveryone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var sidSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

            var sd = new RawSecurityDescriptor("D:(D;;0x0A01;;;WD)(A;;0x1FFFFF;;;SY)");
            // 注意：0x0A01 = PROCESS_TERMINATE(0x0001) | PROCESS_SET_INFORMATION(0x0200) | PROCESS_SUSPEND_RESUME(0x0800)
            var daclBytes = new byte[sd.BinaryLength];
            sd.GetBinaryForm(daclBytes, 0);

            var ok = SetSecurityInfo(
                proc.Handle,
                SE_KERNEL_OBJECT,
                DACL_SECURITY_INFORMATION,
                IntPtr.Zero,
                IntPtr.Zero,
                ExtractDaclPointer(daclBytes, out var pinned),
                IntPtr.Zero);

            pinned.Free();
            if (ok == 0)
            {
                message = "进程 DACL 加固已启用。";
                return true;
            }

            message = $"进程 DACL 加固失败，错误码：{ok}";
            return false;
        }
        catch (Exception ex)
        {
            message = $"进程 DACL 加固异常：{ex.Message}";
            return false;
        }
    }

    /// <summary>放宽当前进程 DACL（用于维护模式正常退出）</summary>
    public static void RelaxCurrentProcessDacl()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var sd = new RawSecurityDescriptor("D:(A;;0x1FFFFF;;;SY)(A;;0x1FFFFF;;;BA)");
            var bytes = new byte[sd.BinaryLength];
            sd.GetBinaryForm(bytes, 0);
            var daclPtr = ExtractDaclPointer(bytes, out var pinned);
            SetSecurityInfo(proc.Handle, SE_KERNEL_OBJECT, DACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, daclPtr, IntPtr.Zero);
            pinned.Free();
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>从 Session 0 Windows 服务在当前活跃桌面会话中拉起 Agent 交互进程</summary>
    public static bool TryLaunchInActiveSession(string exePath, string arguments, out string message)
    {
        if (!File.Exists(exePath))
        {
            message = $"未找到桌面代理程序：{exePath}";
            return false;
        }

        // 优先使用活跃控制台会话，若无可用令牌则回退枚举所有 WTSActive 会话（兼容多会话/快启/远程桌面）
        var sessionIds = GetCandidateActiveSessionIds();
        if (sessionIds.Count == 0)
        {
            message = "当前无活跃桌面会话（等待用户登录）。";
            return false;
        }

        var lastError = string.Empty;
        foreach (var sessionId in sessionIds)
        {
            if (TryLaunchInSpecificSession(sessionId, exePath, arguments, out var attemptMsg))
            {
                message = attemptMsg;
                return true;
            }
            lastError = attemptMsg;
        }

        message = lastError;
        return false;
    }

    /// <summary>
    /// 实时检测电脑当前是否处于「已登录用户 + 未锁定（非 Win+L / 非注销 / 非登录界面）」状态。
    /// 用于在发送任何通知前的最后一道硬校验闸门，不依赖事件顺序或回调延迟。
    /// </summary>
    public static bool IsUserDesktopActiveAndUnlocked()
    {
        try
        {
            var currentSessionId = Process.GetCurrentProcess().SessionId;
            if (currentSessionId != 0)
            {
                // 桌面代理进程（Session 1+）：同时校验输入桌面名与同会话 LogonUI.exe
                if (IsCurrentDesktopLocked())
                    return false;
                return !IsLogonUiRunningInSession((uint)currentSessionId);
            }

            // Windows 服务进程（Session 0）：查找活跃控制台/WTSActive 会话，
            // 必须存在已登录用户令牌，且该会话内不存在 LogonUI.exe（锁屏/登录界面）
            foreach (var sessionId in GetCandidateActiveSessionIds())
            {
                if (!WTSQueryUserToken(sessionId, out var token))
                    continue;

                CloseHandle(token);
                if (!IsLogonUiRunningInSession(sessionId))
                    return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLogonUiRunningInSession(uint sessionId)
    {
        try
        {
            var procs = Process.GetProcessesByName("LogonUI");
            try
            {
                foreach (var p in procs)
                {
                    if ((uint)p.SessionId == sessionId)
                        return true;
                }
            }
            finally
            {
                foreach (var p in procs)
                    p.Dispose();
            }
        }
        catch
        {
            // 忽略瞬时权限或进程退出异常
        }

        return false;
    }

    /// <summary>检查当前交互会话输入桌面是否处于锁屏/登录界面（Winlogon），用于 Agent 端实时防漏报</summary>
    public static bool IsCurrentDesktopLocked()
    {
        var hDesktop = IntPtr.Zero;
        try
        {
            hDesktop = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (hDesktop == IntPtr.Zero)
                return true; // 无权打开输入桌面时通常正是处于 Winlogon 安全锁屏界面

            var buf = new byte[256];
            if (!GetUserObjectInformation(hDesktop, UOI_NAME, buf, buf.Length, out var needed))
                return false;

            var name = System.Text.Encoding.Unicode.GetString(buf, 0, Math.Min(needed, buf.Length)).TrimEnd('\0');
            return !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hDesktop != IntPtr.Zero)
                CloseDesktop(hDesktop);
        }
    }

    /// <summary>检查当前是否存在已登录用户的活跃桌面会话（用于开机未登录密码界面静音）</summary>
    public static bool HasActiveLoggedInUserSession()
    {
        try
        {
            foreach (var sessionId in GetCandidateActiveSessionIds())
            {
                if (WTSQueryUserToken(sessionId, out var token))
                {
                    CloseHandle(token);
                    return true;
                }
            }
        }
        catch
        {
            // 忽略查询异常
        }

        return false;
    }

    private static List<uint> GetCandidateActiveSessionIds()
    {
        var ids = new List<uint>();
        var consoleId = WTSGetActiveConsoleSessionId();
        if (consoleId != 0xFFFFFFFF)
            ids.Add(consoleId);

        if (WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var pSessions, out var count))
        {
            try
            {
                var stride = Marshal.SizeOf<WTS_SESSION_INFO>();
                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(IntPtr.Add(pSessions, i * stride));
                    if (info.State == WTS_CONNECTSTATE_CLASS.WTSActive
                        && info.SessionId != 0
                        && !ids.Contains(info.SessionId))
                    {
                        ids.Add(info.SessionId);
                    }
                }
            }
            finally
            {
                WTSFreeMemory(pSessions);
            }
        }

        return ids;
    }

    private static bool TryLaunchInSpecificSession(uint sessionId, string exePath, string arguments, out string message)
    {
        if (!WTSQueryUserToken(sessionId, out var userToken))
        {
            var err = Marshal.GetLastWin32Error();
            message = $"会话 {sessionId} WTSQueryUserToken 失败（可能尚无用户登录），错误码：{err}";
            return false;
        }

        var primaryToken = IntPtr.Zero;
        var envBlock = IntPtr.Zero;
        try
        {
            if (!DuplicateTokenEx(userToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
            {
                message = $"会话 {sessionId} DuplicateTokenEx 失败，错误码：{Marshal.GetLastWin32Error()}";
                return false;
            }

            var hasEnv = CreateEnvironmentBlock(out envBlock, primaryToken, false) && envBlock != IntPtr.Zero;

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = @"winsta0\default",
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_SHOW
            };

            var cmdText = string.IsNullOrWhiteSpace(arguments) ? $"\"{exePath}\"" : $"\"{exePath}\" {arguments}";
            var cmdLine = new System.Text.StringBuilder(cmdText);
            var workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            var flags = NORMAL_PRIORITY_CLASS | (hasEnv ? CREATE_UNICODE_ENVIRONMENT : 0u);

            if (!CreateProcessAsUser(
                    primaryToken,
                    exePath,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    flags,
                    hasEnv ? envBlock : IntPtr.Zero,
                    workDir,
                    ref si,
                    out var pi))
            {
                message = $"会话 {sessionId} CreateProcessAsUser 失败，错误码：{Marshal.GetLastWin32Error()}";
                return false;
            }

            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
            message = $"已在会话 {sessionId} 拉起 {Path.GetFileName(exePath)}（PID: {pi.dwProcessId}）。";
            return true;
        }
        finally
        {
            if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            CloseHandle(userToken);
        }
    }

    public static void InitiateShutdown(int delaySeconds = 5)
    {
        try
        {
            var sec = Math.Clamp(delaySeconds, 1, 60);
            Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = $"/s /t {sec} /c \"KidGuard：时间已到，按用户操作关机\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>尝试启动指定 Windows 服务</summary>
    public static bool TryStartWindowsService(string serviceName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"start \"{serviceName}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(5000);
            return p is not null && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>检测指定进程名是否存活</summary>
    public static bool IsProcessRunning(string processNameWithoutExt)
    {
        try
        {
            return Process.GetProcessesByName(processNameWithoutExt).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>检查 Windows 服务是否处于 RUNNING 状态</summary>
    public static bool IsWindowsServiceRunning(string serviceName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"query \"{serviceName}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true
            });
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr ExtractDaclPointer(byte[] sdBytes, out GCHandle handle)
    {
        handle = GCHandle.Alloc(sdBytes, GCHandleType.Pinned);
        var sdPtr = handle.AddrOfPinnedObject();
        if (!GetSecurityDescriptorDacl(sdPtr, out var present, out var daclPtr, out _) || !present)
            throw new Win32Exception("无法解析 DACL 指针");
        return daclPtr;
    }

    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_SHOW = 5;

    private enum WTS_CONNECTSTATE_CLASS
    {
        WTSActive,
        WTSConnected,
        WTSConnectQuery,
        WTSShadow,
        WTSDisconnected,
        WTSIdle,
        WTSListen,
        WTSReset,
        WTSDown,
        WTSInit
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public uint SessionId;
        public IntPtr pWinStationName;
        public WTS_CONNECTSTATE_CLASS State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int SetSecurityInfo(
        IntPtr handle,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        out bool lpbDaclPresent,
        out IntPtr pDacl,
        out bool lpbDaclDefaulted);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessions(
        IntPtr hServer,
        int reserved,
        int version,
        out IntPtr ppSessionInfo,
        out int pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(
        IntPtr hToken,
        string? lpApplicationName,
        System.Text.StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const int UOI_NAME = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(
        IntPtr hObj,
        int nIndex,
        byte[] pvInfo,
        int nLength,
        out int lpnLengthNeeded);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
}
