using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace KidGuard.Agent;

public enum WindowsServiceState
{
    NotInstalled,
    Running,
    Stopped,
    Pending,
    Unknown
}

public static class ServiceManagerHelper
{
    public static WindowsServiceState QueryStatus(string serviceName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"query \"{serviceName}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (p is null) return WindowsServiceState.Unknown;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);

            if (p.ExitCode == 1060 || output.Contains("1060", StringComparison.Ordinal))
                return WindowsServiceState.NotInstalled;

            if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                return WindowsServiceState.Running;

            if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                return WindowsServiceState.Stopped;

            if (output.Contains("PENDING", StringComparison.OrdinalIgnoreCase))
                return WindowsServiceState.Pending;

            return WindowsServiceState.Unknown;
        }
        catch
        {
            return WindowsServiceState.Unknown;
        }
    }

    public static string DescribeState(WindowsServiceState state) => state switch
    {
        WindowsServiceState.NotInstalled => "未安装",
        WindowsServiceState.Running => "运行中",
        WindowsServiceState.Stopped => "已停止",
        WindowsServiceState.Pending => "正在切换状态…",
        _ => "未知"
    };

    /// <summary>绿色便携版：直接就地将软件目录内的 KidGuard.Service.exe 注册为 Windows 服务</summary>
    public static Task<(bool Success, string Message)> InstallAndStartAsync(
        string serviceName,
        bool hardenDacl,
        string appRootDir)
    {
        var svcExe = ResolveServiceExePath(appRootDir);
        if (string.IsNullOrEmpty(svcExe) || !File.Exists(svcExe))
            return Task.FromResult((false, "未找到 KidGuard.Service.exe，请确保与 KidGuard.Agent.exe 位于同一绿色目录。"));

        var scriptPath = FindScript(appRootDir, "install-service.ps1");
        if (scriptPath is not null)
        {
            var args = $"-ServiceName \"{serviceName}\" -AppDir \"{appRootDir}\" -ServiceExePath \"{svcExe}\" -StartNow";
            if (hardenDacl) args += " -HardenDacl";
            return RunElevatedPowerShellScriptAsync(scriptPath, args, "安装并启动服务");
        }

        // 无 scripts 目录时直接内置提权 sc.exe 就地安装
        var daclCmd = hardenDacl
            ? $"sc.exe sdset \"{serviceName}\" \"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCLCSWRPLORC;;;BA)(A;;CCLCSWLOCRRC;;;AU)S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)\";"
            : string.Empty;

        var agentExe = Path.Combine(appRootDir, "KidGuard.Agent.exe");
        var taskCmd = File.Exists(agentExe)
            ? $"try {{ $a = New-ScheduledTaskAction -Execute '{agentExe}' -WorkingDirectory '{appRootDir}'; $t = New-ScheduledTaskTrigger -AtLogOn; $s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Seconds 0); Register-ScheduledTask -TaskName 'KidGuardAgentLogon' -Action $a -Trigger $t -Settings $s -Force | Out-Null }} catch {{}};"
            : string.Empty;

        var inlineCmd =
            $"$ErrorActionPreference='Stop';" +
            $"New-Item -ItemType Directory -Path '{Path.Combine(appRootDir, "data")}' -Force | Out-Null;" +
            $"sc.exe query \"{serviceName}\" 2>$null | Out-Null;" +
            $"if ($LASTEXITCODE -eq 0) {{" +
            $"  sc.exe sdset \"{serviceName}\" \"D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)\" 2>$null | Out-Null;" +
            $"  sc.exe stop \"{serviceName}\" 2>$null | Out-Null; Start-Sleep -Seconds 2;" +
            $"  sc.exe config \"{serviceName}\" binPath= \"\\\"{svcExe}\\\"\" start= auto;" +
            $"}} else {{" +
            $"  sc.exe create \"{serviceName}\" binPath= \"\\\"{svcExe}\\\"\" start= auto DisplayName= \"KidGuard PC Guard Service\";" +
            $"}};" +
            $"sc.exe failure \"{serviceName}\" reset= 86400 actions= restart/30000/restart/60000/restart/60000;" +
            $"sc.exe failureflag \"{serviceName}\" 1;" +
            daclCmd +
            taskCmd +
            $"sc.exe start \"{serviceName}\"";

        return RunElevatedCommandAsync(inlineCmd, "安装并启动服务");
    }

    public static Task<(bool Success, string Message)> StartServiceAsync(string serviceName)
    {
        var cmd = $"sc.exe start \"{serviceName}\"; Start-Sleep -Seconds 1";
        return RunElevatedCommandAsync(cmd, "启动服务");
    }

    public static Task<(bool Success, string Message)> StopServiceAsync(string serviceName)
    {
        var defaultSddl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";
        var cmd = $"sc.exe sdset \"{serviceName}\" \"{defaultSddl}\" | Out-Null; sc.exe stop \"{serviceName}\" | Out-Null; Start-Sleep -Seconds 3; Get-Process -Name 'KidGuard.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue";
        return RunElevatedCommandAsync(cmd, "停止服务");
    }

    public static Task<(bool Success, string Message)> UninstallServiceAsync(string serviceName, string appRootDir)
    {
        var scriptPath = FindScript(appRootDir, "uninstall-service.ps1");
        if (scriptPath is not null)
        {
            return RunElevatedPowerShellScriptAsync(scriptPath, $"-ServiceName \"{serviceName}\"", "卸载服务");
        }

        var defaultSddl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";
        var cmd = $"sc.exe sdset \"{serviceName}\" \"{defaultSddl}\" | Out-Null; sc.exe stop \"{serviceName}\" | Out-Null; Start-Sleep -Seconds 3; Get-Process -Name 'KidGuard.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue; sc.exe delete \"{serviceName}\"; Unregister-ScheduledTask -TaskName 'KidGuardAgentLogon' -Confirm:$false -ErrorAction SilentlyContinue | Out-Null";
        return RunElevatedCommandAsync(cmd, "卸载服务");
    }

    public static (bool Success, string Message) OpenAppDirectory(string appRootDir)
    {
        try
        {
            Directory.CreateDirectory(appRootDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{appRootDir}\"",
                UseShellExecute = true
            });
            return (true, $"已打开绿色软件目录：{appRootDir}");
        }
        catch (Exception ex)
        {
            return (false, $"打开目录失败：{ex.Message}");
        }
    }

    private static string? FindScript(string appRootDir, string fileName)
    {
        var direct = Path.Combine(appRootDir, "scripts", fileName);
        if (File.Exists(direct))
            return direct;

        var dir = new DirectoryInfo(appRootDir);
        for (int i = 0; i < 4 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", fileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return null;
    }

    private static string? ResolveServiceExePath(string appRootDir)
    {
        // 1) 绿色单目录布局（推荐）：与 Agent 同目录
        var sameDir = Path.Combine(appRootDir, "KidGuard.Service.exe");
        if (File.Exists(sameDir)) return sameDir;

        // 2) 兼容双子目录布局（Service/ 与 Agent/）
        var subDir = Path.Combine(appRootDir, "Service", "KidGuard.Service.exe");
        if (File.Exists(subDir)) return subDir;

        // 3) 开发目录兜底
        var baseDir = AppContext.BaseDirectory;
        var baseSame = Path.Combine(baseDir, "KidGuard.Service.exe");
        if (File.Exists(baseSame)) return baseSame;

        var sibling = Path.GetFullPath(Path.Combine(baseDir, "..", "Service", "KidGuard.Service.exe"));
        if (File.Exists(sibling)) return sibling;

        return null;
    }

    private static Task<(bool Success, string Message)> RunElevatedPowerShellScriptAsync(
        string scriptPath,
        string scriptArgs,
        string actionName)
    {
        var psArgs = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" {scriptArgs}";
        return RunElevatedProcessAsync("powershell.exe", psArgs, actionName);
    }

    private static Task<(bool Success, string Message)> RunElevatedCommandAsync(string command, string actionName)
    {
        var escaped = command.Replace("\"", "\\\"");
        var psArgs = $"-NoProfile -ExecutionPolicy Bypass -Command \"{escaped}\"";
        return RunElevatedProcessAsync("powershell.exe", psArgs, actionName);
    }

    private static async Task<(bool Success, string Message)> RunElevatedProcessAsync(
        string fileName,
        string arguments,
        string actionName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Normal
            };

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, $"{actionName}启动失败。");

            await Task.Run(() => proc.WaitForExit());
            return proc.ExitCode == 0
                ? (true, $"{actionName}完成。")
                : (false, $"{actionName}失败（退出码：{proc.ExitCode}）。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, $"已取消管理员授权，未执行{actionName}。");
        }
        catch (Exception ex)
        {
            return (false, $"{actionName}异常：{ex.Message}");
        }
    }
}
