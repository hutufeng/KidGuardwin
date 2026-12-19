using System;
using System.Threading.Tasks;
using KidGuard.Core.Ipc;
using KidGuard.Core.Models;

namespace KidGuard.Agent;

public sealed class AgentClient
{
    private readonly string _userLocalAppData;

    public AgentClient()
    {
        _userLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    public Task<IpcResponse?> SendAsync(string command, Action<IpcRequest>? configure = null)
    {
        var req = new IpcRequest
        {
            Command = command,
            UserLocalAppData = _userLocalAppData
        };
        configure?.Invoke(req);
        return NamedPipeTransport.SendAsync(req);
    }

    public Task<IpcResponse?> HeartbeatAsync(UsageDeltaPayload? delta)
        => SendAsync(IpcCommands.Heartbeat, r => r.UsageDelta = delta);

    public Task<IpcResponse?> RequestTimeAsync(int minutes, string reason)
        => SendAsync(IpcCommands.RequestTime, r =>
        {
            r.Minutes = minutes;
            r.Reason = reason;
        });

    public Task<IpcResponse?> RequestOtpAsync()
        => SendAsync(IpcCommands.RequestOtp);

    public Task<IpcResponse?> VerifyOtpEnterMaintenanceAsync(string code)
        => SendAsync(IpcCommands.VerifyOtpEnterMaintenance, r => r.OtpCode = code);

    public Task<IpcResponse?> ExitMaintenanceAsync()
        => SendAsync(IpcCommands.ExitMaintenance);

    public Task<IpcResponse?> NotifyGracefulExitAsync(string reason)
        => SendAsync(IpcCommands.NotifyGracefulExit, r => r.Reason = reason);

    public Task<IpcResponse?> RequestShutdownAsync()
        => SendAsync(IpcCommands.RequestShutdown);

    public Task<IpcResponse?> CancelPendingAsync()
        => SendAsync(IpcCommands.CancelPendingRequest);

    public Task<IpcResponse?> CancelActiveSessionAsync()
        => SendAsync(IpcCommands.CancelActiveSession);
}
