using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;

namespace UniShare.Core.Service
{
    /// <summary>
    /// Windows 后台服务（SCM）管理工具类：查询状态、读取/修改开机自启类型、启停服务、清理旧版登录自启任务
    /// </summary>
    public static class ServiceHelper
    {
        private static string ServiceRegistryPath => $@"SYSTEM\CurrentControlSet\Services\{ServiceConstants.ServiceName}";

        public static bool IsServiceInstalled()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath);
                return key != null;
            }
            catch
            {
                return false;
            }
        }

        public static ServiceControllerStatus? GetServiceStatus()
        {
            try
            {
                using var sc = new ServiceController(ServiceConstants.ServiceName);
                return sc.Status;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 获取服务在注册表中的启动类型（2: 自动, 3: 手动, 4: 禁用；未安装或读取失败返回 -1）
        /// </summary>
        public static int GetServiceStartType()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath);
                if (key?.GetValue("Start") is int start)
                {
                    return start;
                }
                return -1;
            }
            catch
            {
                return -1;
            }
        }

        public static bool IsAutoStartEnabled()
        {
            return GetServiceStartType() == 2;
        }

        /// <summary>
        /// 设置后台服务启动类型：开启时设为“自动”（无论用户是否登录均开机启动），关闭时设为“手动”
        /// </summary>
        public static (bool Success, string Message) SetServiceAutoStart(bool autoStart)
        {
            if (!IsServiceInstalled())
            {
                return (false, "未检测到后台共享服务，请使用安装包重新安装程序。");
            }

            string startMode = autoStart ? "auto" : "demand";
            var (exitCode, output) = RunCommand("sc.exe", $"config {ServiceConstants.ServiceName} start= {startMode}");
            if (exitCode == 0)
            {
                return (true, autoStart ? "已开启开机自动启动（无需登录系统）。" : "已关闭开机自动启动。");
            }

            return (false, $"修改开机自启动设置失败: {output}");
        }

        public static (bool Success, string Message) StartService(int timeoutSeconds = 20)
        {
            try
            {
                using var sc = new ServiceController(ServiceConstants.ServiceName);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Running)
                {
                    return (true, "后台共享服务已在运行。");
                }
                if (sc.Status == ServiceControllerStatus.StartPending)
                {
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(timeoutSeconds));
                    return (true, "后台共享服务已启动。");
                }
                if (sc.Status == ServiceControllerStatus.StopPending)
                {
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(timeoutSeconds));
                }

                // 若服务被手动禁用，直接启动会失败，提示用户先开启
                if (GetServiceStartType() == 4)
                {
                    return (false, "后台共享服务当前处于禁用状态，请先在服务管理中改为手动或自动。");
                }

                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(timeoutSeconds));
                return (true, "后台共享服务已启动。");
            }
            catch (Exception ex)
            {
                return (false, $"启动后台共享服务失败: {ex.Message}");
            }
        }

        public static (bool Success, string Message) StopService(int timeoutSeconds = 25)
        {
            try
            {
                using var sc = new ServiceController(ServiceConstants.ServiceName);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Stopped)
                {
                    return (true, "后台共享服务已停止。");
                }
                if (sc.Status != ServiceControllerStatus.StopPending)
                {
                    sc.Stop();
                }
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(timeoutSeconds));
                return (true, "后台共享服务已停止。");
            }
            catch (Exception ex)
            {
                return (false, $"停止后台共享服务失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 清理旧版本创建的登录触发计划任务，避免升级后仍弹出第二套 UI 自启
        /// </summary>
        public static void RemoveLegacyAutoStartTask()
        {
            try
            {
                var (queryCode, _) = RunCommand("schtasks.exe", $"/Query /TN \"{ServiceConstants.LegacyAutoStartTaskName}\"");
                if (queryCode == 0)
                {
                    RunCommand("schtasks.exe", $"/Delete /TN \"{ServiceConstants.LegacyAutoStartTaskName}\" /F");
                }
            }
            catch { }
        }

        /// <summary>
        /// 查找与指定可执行文件同目录下的另一个可执行文件
        /// </summary>
        public static string? GetSiblingExePath(string exeName)
        {
            string? current = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(current)) return null;
            string? dir = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(dir)) return null;
            string candidate = Path.Combine(dir, exeName);
            return File.Exists(candidate) ? candidate : null;
        }

        private static (int ExitCode, string Output) RunCommand(string fileName, string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null) return (-1, $"无法启动 {fileName}");

                var stderrTask = proc.StandardError.ReadToEndAsync();
                string stdOut = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(10000))
                {
                    try { proc.Kill(); } catch { }
                    return (-1, $"{fileName} 执行超时");
                }
                stderrTask.Wait(1000);
                string stdErr = stderrTask.Result;
                string combined = string.IsNullOrWhiteSpace(stdErr) ? stdOut.Trim() : $"{stdOut} {stdErr}".Trim();
                return (proc.ExitCode, combined);
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }
    }
}
