using System.Runtime.InteropServices;

namespace KidGuard.Service;

/// <summary>
/// 轻量原生 Win32 SCM 托管（零外部 NuGet 依赖），
/// 原生支持 PRESHUTDOWN、SHUTDOWN、SESSIONCHANGE（注销/锁屏识别）
/// </summary>
public sealed class NativeServiceHost
{
    private readonly string _serviceName;
    private readonly Func<CancellationToken, Task> _runAsync;
    private readonly Action<string> _onGracefulEvent;
    private readonly Action<string>? _onSessionActive;
    private readonly Action<string>? _onSessionLocked;

    private IntPtr _statusHandle;
    private SERVICE_STATUS _status;
    private CancellationTokenSource? _cts;
    private ManualResetEventSlim? _stopEvent;
    private ServiceMainDelegate? _serviceMainKeepAlive;
    private HandlerExDelegate? _handlerKeepAlive;
    private Task? _workerTask;

    public NativeServiceHost(
        string serviceName,
        Func<CancellationToken, Task> runAsync,
        Action<string> onGracefulEvent,
        Action<string>? onSessionActive = null,
        Action<string>? onSessionLocked = null)
    {
        _serviceName = serviceName;
        _runAsync = runAsync;
        _onGracefulEvent = onGracefulEvent;
        _onSessionActive = onSessionActive;
        _onSessionLocked = onSessionLocked;
    }

    public bool Run()
    {
        _serviceMainKeepAlive = ServiceMain;
        var table = new SERVICE_TABLE_ENTRY[]
        {
            new() { lpServiceName = _serviceName, lpServiceProc = _serviceMainKeepAlive },
            new() { lpServiceName = null, lpServiceProc = null }
        };

        return StartServiceCtrlDispatcher(table);
    }

    private void ServiceMain(int argc, IntPtr argv)
    {
        _handlerKeepAlive = ControlHandlerEx;
        _statusHandle = RegisterServiceCtrlHandlerEx(_serviceName, _handlerKeepAlive, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;

        _status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = SERVICE_START_PENDING,
            dwControlsAccepted = SERVICE_ACCEPT_STOP
                | SERVICE_ACCEPT_SHUTDOWN
                | SERVICE_ACCEPT_PRESHUTDOWN
                | SERVICE_ACCEPT_SESSIONCHANGE,
            dwWaitHint = 10000
        };
        ReportStatus(SERVICE_START_PENDING);

        _cts = new CancellationTokenSource();
        _stopEvent = new ManualResetEventSlim(false);
        _workerTask = Task.Run(() => _runAsync(_cts.Token));

        ReportStatus(SERVICE_RUNNING);

        // 正常运行时持续等待停止信号（绝不能用带超时的 _workerTask.Wait，否则启动 5 秒后会自杀！）
        _stopEvent.Wait();

        try
        {
            // 仅在收到停止/关机信号后，最多等待 5 秒收尾，避免 HTTP 超时或管道阻塞导致卡在 STOP_PENDING
            _workerTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // 忽略停止收尾异常
        }

        ReportStatus(SERVICE_STOPPED);
        if (!_workerTask.IsCompleted)
            Environment.Exit(0);
    }

    private int ControlHandlerEx(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
                ReportStatus(SERVICE_STOP_PENDING);
                _cts?.Cancel();
                _stopEvent?.Set();
                return NO_ERROR;

            case SERVICE_CONTROL_PRESHUTDOWN:
                _onGracefulEvent("系统关机(PRESHUTDOWN)");
                ReportStatus(SERVICE_STOP_PENDING);
                _cts?.Cancel();
                _stopEvent?.Set();
                return NO_ERROR;

            case SERVICE_CONTROL_SHUTDOWN:
                _onGracefulEvent("系统关机(SHUTDOWN)");
                ReportStatus(SERVICE_STOP_PENDING);
                _cts?.Cancel();
                _stopEvent?.Set();
                return NO_ERROR;

            case SERVICE_CONTROL_SESSIONCHANGE:
                if (eventType == WTS_SESSION_LOGOFF)
                    _onGracefulEvent("用户注销");
                else if (eventType == WTS_SESSION_LOCK)
                    _onSessionLocked?.Invoke("Win+L 锁屏");
                else if (eventType == WTS_SESSION_LOGON)
                    _onSessionActive?.Invoke("用户登录");
                else if (eventType == WTS_SESSION_UNLOCK)
                    _onSessionActive?.Invoke("解锁桌面");
                return NO_ERROR;

            case SERVICE_CONTROL_INTERROGATE:
                SetServiceStatus(_statusHandle, ref _status);
                return NO_ERROR;

            default:
                return ERROR_CALL_NOT_IMPLEMENTED;
        }
    }

    private void ReportStatus(int state)
    {
        _status.dwCurrentState = state;
        _status.dwCheckPoint = state is SERVICE_START_PENDING or SERVICE_STOP_PENDING ? _status.dwCheckPoint + 1 : 0;
        SetServiceStatus(_statusHandle, ref _status);
    }

    private const int NO_ERROR = 0;
    private const int ERROR_CALL_NOT_IMPLEMENTED = 120;
    private const int SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const int SERVICE_START_PENDING = 0x00000002;
    private const int SERVICE_RUNNING = 0x00000004;
    private const int SERVICE_STOP_PENDING = 0x00000003;
    private const int SERVICE_STOPPED = 0x00000001;

    private const int SERVICE_ACCEPT_STOP = 0x00000001;
    private const int SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const int SERVICE_ACCEPT_SESSIONCHANGE = 0x00000080;
    private const int SERVICE_ACCEPT_PRESHUTDOWN = 0x00000100;

    private const int SERVICE_CONTROL_STOP = 0x00000001;
    private const int SERVICE_CONTROL_INTERROGATE = 0x00000004;
    private const int SERVICE_CONTROL_SHUTDOWN = 0x00000005;
    private const int SERVICE_CONTROL_SESSIONCHANGE = 0x0000000E;
    private const int SERVICE_CONTROL_PRESHUTDOWN = 0x0000000F;

    private const int WTS_SESSION_LOGON = 0x5;
    private const int WTS_SESSION_LOGOFF = 0x6;
    private const int WTS_SESSION_LOCK = 0x7;
    private const int WTS_SESSION_UNLOCK = 0x8;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ServiceMainDelegate(int argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HandlerExDelegate(int control, int eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public ServiceMainDelegate? lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public int dwServiceType;
        public int dwCurrentState;
        public int dwControlsAccepted;
        public int dwWin32ExitCode;
        public int dwServiceSpecificExitCode;
        public int dwCheckPoint;
        public int dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcher(SERVICE_TABLE_ENTRY[] lpServiceTable);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(
        string lpServiceName,
        HandlerExDelegate lpHandlerProc,
        IntPtr lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);
}
