namespace KidGuard.Service;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var consoleMode = args.Any(a =>
            string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "-c", StringComparison.OrdinalIgnoreCase));

        var worker = new GuardServiceWorker(consoleMode);

        if (consoleMode)
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                worker.HandleGracefulSystemEvent("控制台手动停止");
                cts.Cancel();
            };

            Console.WriteLine($"[KidGuard.Service] 控制台调试模式运行中（服务名：{worker.Config.ServiceName}）");
            Console.WriteLine($"[KidGuard.Service] 配置文件：{worker.LoadedConfigPath}（存在：{File.Exists(worker.LoadedConfigPath)}）");
            Console.WriteLine($"[KidGuard.Service] 已启用通道：{worker.EnabledChannelNames}");
            Console.WriteLine("按 Ctrl+C 退出...");
            await worker.RunAsync(cts.Token);
            return 0;
        }

        var host = new NativeServiceHost(
            worker.Config.ServiceName,
            worker.RunAsync,
            worker.HandleGracefulSystemEvent,
            worker.HandleSessionActiveEvent,
            worker.HandleSessionLockedEvent);

        if (!host.Run())
        {
            Console.WriteLine("无法作为 Windows 服务启动。若要前台调试，请使用参数：--console");
            return 1;
        }

        return 0;
    }
}
