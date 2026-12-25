using System;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using UniShare.Core;

namespace UniShare.Service
{
    internal static class Program
    {
        static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                CrashLogger.Write("UniShare.Service 致命未处理异常", e.ExceptionObject as Exception);
            };

            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                CrashLogger.Write("UniShare.Service 后台任务未观察到的异常", e.Exception);
                e.SetObserved();
            };

            bool consoleMode = args.Any(a => string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase));
            using var service = new UniShareWindowsService();

            if (consoleMode)
            {
                using var exitEvent = new ManualResetEventSlim(false);
                Console.CancelKeyPress += (s, e) =>
                {
                    e.Cancel = true;
                    exitEvent.Set();
                };

                Console.WriteLine("UniShare 后台服务正在控制台模式下运行，按 Ctrl+C 停止...");
                service.StartInteractive();
                exitEvent.Wait();
                service.StopInteractive();
                Console.WriteLine("已停止。");
                return;
            }

            ServiceBase.Run(service);
        }
    }
}
