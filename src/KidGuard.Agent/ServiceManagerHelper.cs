using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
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
    // 默认 Administrators 完全控制（无 SACL 段，避免无 SeSecurityPrivilege 报错）
    private const string DefaultSddl =
        "D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;AU)";

    // 加固 SDDL：保留 Administrators 的 WRITE_DAC (WD) 避免永久自锁，仅移除任务管理器常规停止/删除/改配置权限
    private const string HardenedSddl =
        "D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)(A;;CCLCSWRPLORCWD;;;BA)(A;;CCLCSWLOCRRC;;;AU)";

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

        var agentExe = Path.Combine(appRootDir, "KidGuard.Agent.exe");
        var dataDir = Path.Combine(appRootDir, "data");
        var hardenLine = hardenDacl ? "sc.exe sdset $svcName '__HARDENED_SDDL__' 2>$null | Out-Null" : string.Empty;
        var ps = """
            $ErrorActionPreference = 'Continue'
            $svcName = '__SVC_NAME__'
            $svcExe = '__SVC_EXE__'
            $agentExe = '__AGENT_EXE__'
            $appDir = '__APP_DIR__'
            $dataDir = '__DATA_DIR__'
            New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

            sc.exe query $svcName 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) {
                sc.exe failure $svcName reset= 0 actions= "" 2>$null | Out-Null
                sc.exe sdset $svcName '__DEFAULT_SDDL__' 2>$null | Out-Null
                sc.exe stop $svcName 2>$null | Out-Null
                for ($i = 0; $i -lt 8; $i++) {
                    $q = sc.exe query $svcName 2>$null
                    if ($LASTEXITCODE -ne 0 -or ($q -match 'STOPPED')) { break }
                    Start-Sleep -Seconds 1
                }
                Get-Process -Name 'KidGuard.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
                sc.exe config $svcName binPath= "`"$svcExe`"" start= auto | Out-Null
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            } else {
                sc.exe create $svcName binPath= "`"$svcExe`"" start= auto DisplayName= "KidGuard PC Guard Service" | Out-Null
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            }

            sc.exe failure $svcName reset= 86400 actions= restart/30000/restart/60000/restart/60000 2>$null | Out-Null
            sc.exe failureflag $svcName 1 2>$null | Out-Null
            __HARDEN_LINE__
            sc.exe start $svcName 2>$null | Out-Null

            if (Test-Path $agentExe) {
                try {
                    $a = New-ScheduledTaskAction -Execute $agentExe -WorkingDirectory $appDir
                    $t = New-ScheduledTaskTrigger -AtLogOn
                    $s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
                    Register-ScheduledTask -TaskName 'KidGuardAgentLogon' -Action $a -Trigger $t -Settings $s -Force | Out-Null
                } catch { }
            }
            exit 0
            """
            .Replace("__SVC_NAME__", EscapePs(serviceName))
            .Replace("__SVC_EXE__", EscapePs(svcExe))
            .Replace("__AGENT_EXE__", EscapePs(agentExe))
            .Replace("__APP_DIR__", EscapePs(appRootDir))
            .Replace("__DATA_DIR__", EscapePs(dataDir))
            .Replace("__DEFAULT_SDDL__", DefaultSddl)
            .Replace("__HARDENED_SDDL__", HardenedSddl)
            .Replace("__HARDEN_LINE__", hardenLine);

        return RunElevatedCommandAsync(ps, "安装并启动服务");
    }

    public static Task<(bool Success, string Message)> StartServiceAsync(string serviceName, bool hardenDacl = true)
    {
        var hardenLine = hardenDacl ? "sc.exe sdset $svcName '__HARDENED_SDDL__' 2>$null | Out-Null" : string.Empty;
        var ps = """
            $ErrorActionPreference = 'Continue'
            $svcName = '__SVC_NAME__'
            sc.exe failure $svcName reset= 86400 actions= restart/30000/restart/60000/restart/60000 2>$null | Out-Null
            sc.exe failureflag $svcName 1 2>$null | Out-Null
            __HARDEN_LINE__
            sc.exe start $svcName 2>$null | Out-Null
            Start-Sleep -Seconds 1
            $q = sc.exe query $svcName 2>$null
            if ($q -match 'RUNNING' -or $q -match 'START_PENDING') { exit 0 }
            exit 1
            """
            .Replace("__SVC_NAME__", EscapePs(serviceName))
            .Replace("__HARDENED_SDDL__", HardenedSddl)
            .Replace("__HARDEN_LINE__", hardenLine);
        return RunElevatedCommandAsync(ps, "启动服务");
    }

    public static Task<(bool Success, string Message)> StopServiceAsync(string serviceName)
    {
        var ps = """
            $ErrorActionPreference = 'Continue'
            $svcName = '__SVC_NAME__'
            sc.exe failure $svcName reset= 0 actions= "" 2>$null | Out-Null
            sc.exe sdset $svcName '__DEFAULT_SDDL__' 2>$null | Out-Null
            sc.exe stop $svcName 2>$null | Out-Null
            for ($i = 0; $i -lt 8; $i++) {
                $q = sc.exe query $svcName 2>$null
                if ($LASTEXITCODE -ne 0 -or ($q -match 'STOPPED')) { break }
                Start-Sleep -Seconds 1
            }
            Get-Process -Name 'KidGuard.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 1
            $q2 = sc.exe query $svcName 2>$null
            if ($LASTEXITCODE -eq 1060 -or ($q2 -match 'STOPPED')) { exit 0 }
            exit 1
            """
            .Replace("__SVC_NAME__", EscapePs(serviceName))
            .Replace("__DEFAULT_SDDL__", DefaultSddl);
        return RunElevatedCommandAsync(ps, "停止服务");
    }

    public static Task<(bool Success, string Message)> UninstallServiceAsync(string serviceName, string appRootDir)
    {
        var scriptPath = FindScript(appRootDir, "uninstall-service.ps1");
        if (scriptPath is not null)
        {
            return RunElevatedPowerShellScriptAsync(scriptPath, $"-ServiceName \"{serviceName}\"", "卸载服务");
        }

        var ps = """
            $ErrorActionPreference = 'Continue'
            $svcName = '__SVC_NAME__'
            sc.exe failure $svcName reset= 0 actions= "" 2>$null | Out-Null
            sc.exe sdset $svcName '__DEFAULT_SDDL__' 2>$null | Out-Null
            sc.exe stop $svcName 2>$null | Out-Null
            for ($i = 0; $i -lt 8; $i++) {
                $q = sc.exe query $svcName 2>$null
                if ($LASTEXITCODE -ne 0 -or ($q -match 'STOPPED')) { break }
                Start-Sleep -Seconds 1
            }
            Get-Process -Name 'KidGuard.Service' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 1
            sc.exe delete $svcName 2>$null | Out-Null
            Unregister-ScheduledTask -TaskName 'KidGuardAgentLogon' -Confirm:$false -ErrorAction SilentlyContinue | Out-Null
            sc.exe query $svcName 2>$null | Out-Null
            if ($LASTEXITCODE -eq 1060) { exit 0 }
            exit 1
            """
            .Replace("__SVC_NAME__", EscapePs(serviceName))
            .Replace("__DEFAULT_SDDL__", DefaultSddl);
        return RunElevatedCommandAsync(ps, "卸载服务");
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

    private static string EscapePs(string value) => value.Replace("'", "''");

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
        var sameDir = Path.Combine(appRootDir, "KidGuard.Service.exe");
        if (File.Exists(sameDir)) return sameDir;

        var subDir = Path.Combine(appRootDir, "Service", "KidGuard.Service.exe");
        if (File.Exists(subDir)) return subDir;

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

    private static Task<(bool Success, string Message)> RunElevatedCommandAsync(string script, string actionName)
    {
        // 使用 UTF-16LE Base64 -EncodedCommand，彻底消除引号、空格、$ 变量与中文路径转义问题
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psArgs = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}";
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
