using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using KidGuard.Core.Config;
using KidGuard.Core.Models;
using KidGuard.Core.Storage;

namespace KidGuard.Core.Ipc;

public static class NamedPipeTransport
{
    public static NamedPipeServerStream CreateServer(string pipeName = KidGuardPaths.DefaultPipeName)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        var isElevated = identity.IsSystem || principal.IsInRole(WindowsBuiltInRole.Administrator);

        if (!isElevated)
        {
            // 普通用户控制台调试模式：使用系统默认管道权限，简洁稳定
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 4,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }

        // SYSTEM / 管理员服务模式：显式授权跨会话用户读写与同步
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            security);
    }

    /// <summary>最近一次管道发送失败的异常信息（供诊断排查）</summary>
    public static string? LastSendError { get; private set; }

    public static async Task<IpcResponse?> SendAsync(
        IpcRequest request,
        string pipeName = KidGuardPaths.DefaultPipeName,
        int timeoutMs = 2500,
        CancellationToken ct = default)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutMs, ct);

            var utf8NoBom = new UTF8Encoding(false);
            using var writer = new StreamWriter(client, utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

            var payload = JsonSerializer.Serialize(request, AppConfig.CompactJsonOptions);
            await writer.WriteLineAsync(payload);

            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line))
            {
                LastSendError = "服务端返回空响应";
                return null;
            }

            LastSendError = null;
            return JsonSerializer.Deserialize<IpcResponse>(line, AppConfig.CompactJsonOptions);
        }
        catch (Exception ex)
        {
            LastSendError = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }
}
