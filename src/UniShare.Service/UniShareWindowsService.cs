using System;
using System.IO;
using System.ServiceProcess;
using System.Threading.Tasks;
using UniShare.Core;
using UniShare.Core.Service;

namespace UniShare.Service
{
    /// <summary>
    /// UniShare 后台 Windows 服务：开机即在 Session 0 以 LocalSystem 自动运行（无需用户登录），
    /// 持有 445 端口与 SMB 引擎，并通过受 ACL 保护的本地命名管道与桌面管理界面通信。
    /// </summary>
    internal sealed class UniShareWindowsService : ServiceBase
    {
        private ServiceRuntime? m_runtime;
        private IpcPipeServer? m_ipcServer;

        public UniShareWindowsService()
        {
            ServiceName = ServiceConstants.ServiceName;
            CanStop = true;
            CanShutdown = true;
            AutoLog = true;
        }

        public void StartInteractive()
        {
            OnStart(Array.Empty<string>());
        }

        public void StopInteractive()
        {
            OnStop();
        }

        protected override void OnStart(string[] args)
        {
            try
            {
                m_runtime = new ServiceRuntime();
                m_ipcServer = new IpcPipeServer(m_runtime);
                m_ipcServer.Start();

                // 绝不阻塞 OnStart（SCM 启动超时约 30 秒），端口接管与引擎启动在后台线程完成
                string? svcExe = Environment.ProcessPath;
                string? uiExe = ServiceHelper.GetSiblingExePath(ServiceConstants.UiExeName);
                _ = Task.Run(() => m_runtime.InitializeStartupAsync(uiExe, svcExe));
            }
            catch (Exception ex)
            {
                CrashLogger.Write("UniShare Windows 服务启动失败", ex);
                throw;
            }
        }

        protected override void OnStop()
        {
            try
            {
                m_ipcServer?.Dispose();
                m_ipcServer = null;

                // 显式停止服务（如服务管理器停止 / 卸载 / 托盘“停止服务并退出”）时，按记录还原系统原生 SMB
                m_runtime?.Shutdown(restoreSystemSmb: true);
                m_runtime = null;
            }
            catch (Exception ex)
            {
                CrashLogger.Write("UniShare Windows 服务停止异常", ex);
            }
        }

        protected override void OnShutdown()
        {
            try
            {
                m_ipcServer?.Dispose();
                m_ipcServer = null;

                // 系统关机/重启时：若服务仍设置为开机自动启动，不还原 LanmanServer，避免下次开机与本服务争抢 445；
                // 若服务已被改为手动/禁用，则按记录还原系统原生 SMB。
                bool shouldRestore = !ServiceHelper.IsAutoStartEnabled();
                m_runtime?.Shutdown(restoreSystemSmb: shouldRestore);
                m_runtime = null;
            }
            catch (Exception ex)
            {
                CrashLogger.Write("UniShare Windows 服务响应关机异常", ex);
            }
        }
    }
}
