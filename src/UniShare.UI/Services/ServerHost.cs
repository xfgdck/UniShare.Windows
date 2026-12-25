using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using UniShare.Core;
using UniShare.Core.Models;
using UniShare.Core.Service;
using UniShare.UI.Helpers;
using UniShare.UI.ViewModels;

namespace UniShare.UI.Services
{
    /// <summary>
    /// SMB 服务宿主（界面层门面）：
    /// - 当后台 Windows 服务（UniShareService）已安装时，通过受 ACL 保护的本地命名管道与服务通信；
    /// - 未安装服务时（如本地开发直接运行），自动回退为进程内 ServiceRuntime 单机模式。
    /// </summary>
    public class ServerHost : ViewModelBase
    {
        private readonly IDialogService m_dialogs;
        private readonly bool m_isServiceMode;
        private readonly IpcPipeClient? m_ipcClient;
        private readonly ServiceRuntime? m_localRuntime;
        private readonly DispatcherTimer? m_pollTimer;
        private readonly DispatcherTimer m_networkRefreshTimer;

        private ServerConfig m_config;
        private bool m_isRunning;
        private bool m_isBusy;
        private string m_busyMessage = string.Empty;
        private string m_statusDetail = "正在准备...";
        private string? m_startupWarning;
        private long m_lastConfigVersion;
        private long m_lastErrorId;
        private string? m_lastShownWarning;
        private bool m_isShutdown;
        private bool m_isPolling;

        public bool IsServiceMode => m_isServiceMode;

        public ObservableCollection<ShareConfig> Shares { get; } = new ObservableCollection<ShareConfig>();

        /// <summary>
        /// 当前可用于访问本机的局域网 IPv4 网卡（首个为主地址）
        /// </summary>
        public IReadOnlyList<NetworkInterfaceInfo> NetworkInterfaces { get; private set; } = Array.Empty<NetworkInterfaceInfo>();

        /// <summary>
        /// 网卡地址变化后触发（界面线程）
        /// </summary>
        public event EventHandler? NetworkInterfacesChanged;

        public ServerConfig Config => m_config;

        /// <summary>
        /// 启动时配置文件读取失败的提示信息（无异常时为 null），由主窗口显示后清空
        /// </summary>
        public string? StartupWarning
        {
            get => m_startupWarning;
            set
            {
                if (SetProperty(ref m_startupWarning, value) && value == null && m_isServiceMode && m_ipcClient != null)
                {
                    _ = SendIpcSafeAsync(new IpcRequest { Command = IpcCommand.ClearStartupWarning });
                }
            }
        }

        public bool IsRunning
        {
            get => m_isRunning;
            private set => SetProperty(ref m_isRunning, value);
        }

        public bool IsBusy
        {
            get => m_isBusy;
            private set => SetProperty(ref m_isBusy, value);
        }

        public string BusyMessage
        {
            get => m_busyMessage;
            private set => SetProperty(ref m_busyMessage, value);
        }

        /// <summary>
        /// 面向普通用户的状态说明（不出现端口、协议等技术细节）
        /// </summary>
        public string StatusDetail
        {
            get => m_statusDetail;
            private set => SetProperty(ref m_statusDetail, value);
        }

        public ServerHost(IDialogService dialogs)
        {
            m_dialogs = dialogs;
            m_config = ConfigManager.CreateDefault();
            m_isServiceMode = ServiceHelper.IsServiceInstalled();

            NetworkInterfaces = NetworkHelper.GetActiveIPv4Interfaces();
            m_networkRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            m_networkRefreshTimer.Tick += (s, e) =>
            {
                m_networkRefreshTimer.Stop();
                NetworkInterfaces = NetworkHelper.GetActiveIPv4Interfaces();
                NetworkInterfacesChanged?.Invoke(this, EventArgs.Empty);
                Log($"[网络] 检测到网络环境变化，当前地址: {string.Join(", ", NetworkInterfaces.Select(n => n.IpAddress))}");
            };
            NetworkChange.NetworkAddressChanged += OnNetworkChangeEvent;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChangeEvent;

            if (m_isServiceMode)
            {
                m_ipcClient = new IpcPipeClient();
                m_pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                m_pollTimer.Tick += async (s, e) => await PollServiceStatusAsync();
                Log("[系统] 检测到 UniShare 后台服务已安装，界面运行于服务控制模式。");
            }
            else
            {
                m_localRuntime = new ServiceRuntime();
                m_localRuntime.LogMessage += (msg, sev) => Log(msg, sev);
                m_localRuntime.StateChanged += () =>
                {
                    Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        if (!m_isShutdown && m_localRuntime != null)
                        {
                            ApplySnapshot(m_localRuntime.GetSnapshot());
                        }
                    });
                };
                ApplySnapshot(m_localRuntime.GetSnapshot());
                Log("[系统] 未检测到后台服务，界面运行于单机回退模式。");
            }
        }

        // ==================== 启动与连接 ====================

        public async Task InitializeStartupPortAsync()
        {
            if (m_isServiceMode)
            {
                IsBusy = true;
                BusyMessage = "正在连接服务";
                StatusDetail = "正在连接后台共享服务...";

                // 清理旧版本创建的登录触发计划任务，避免升级后同时出现两套自启
                _ = Task.Run(ServiceHelper.RemoveLegacyAutoStartTask);

                var (ok, msg) = await Task.Run(() => ServiceHelper.StartService(timeoutSeconds: 20));
                if (!ok)
                {
                    Log($"[警告] {msg}", "Warning");
                    IsBusy = false;
                    BusyMessage = string.Empty;
                    StatusDetail = "后台共享服务未能启动，请重启软件或电脑后再试";
                    m_dialogs.ShowError(msg, "服务启动失败");
                    m_pollTimer?.Start();
                    return;
                }

                await PollServiceStatusAsync();
                m_pollTimer?.Start();
            }
            else if (m_localRuntime != null)
            {
                await m_localRuntime.InitializeStartupAsync();
            }
        }

        private async Task PollServiceStatusAsync()
        {
            if (m_isShutdown || !m_isServiceMode || m_ipcClient == null || m_isPolling) return;
            m_isPolling = true;
            try
            {
                var response = await m_ipcClient.SendAsync(new IpcRequest { Command = IpcCommand.GetStatus }, connectTimeoutMs: 1000, ioTimeoutMs: 3000);
                if (m_isShutdown) return;

                if (response.Success && response.Snapshot != null)
                {
                    ApplySnapshot(response.Snapshot);
                }
                else
                {
                    SetServiceDisconnectedState(response.Error ?? "无法获取后台服务状态");
                }
            }
            catch
            {
                if (!m_isShutdown)
                {
                    SetServiceDisconnectedState("后台共享服务未运行，请重新打开软件");
                }
            }
            finally
            {
                m_isPolling = false;
            }
        }

        private void SetServiceDisconnectedState(string detail)
        {
            IsRunning = false;
            IsBusy = false;
            BusyMessage = string.Empty;
            StatusDetail = detail;
        }

        private void ApplySnapshot(ServiceStatusSnapshot snapshot)
        {
            IsRunning = snapshot.IsRunning;
            IsBusy = snapshot.IsBusy;
            BusyMessage = snapshot.BusyMessage;
            StatusDetail = snapshot.StatusDetail;

            if (snapshot.ConfigVersion != m_lastConfigVersion || m_lastConfigVersion == 0)
            {
                m_lastConfigVersion = snapshot.ConfigVersion;
                m_config = snapshot.Config;
                SyncSharesCollection(m_config.Shares);
                OnPropertyChanged(nameof(Config));
            }

            if (!string.IsNullOrEmpty(snapshot.StartupWarning) &&
                !string.Equals(snapshot.StartupWarning, m_lastShownWarning, StringComparison.Ordinal))
            {
                m_lastShownWarning = snapshot.StartupWarning;
                StartupWarning = snapshot.StartupWarning;
            }

            if (snapshot.LastErrorId > m_lastErrorId && !string.IsNullOrEmpty(snapshot.LastError))
            {
                m_lastErrorId = snapshot.LastErrorId;
                m_dialogs.ShowError(snapshot.LastError, "启动失败");
            }
        }

        private void SyncSharesCollection(List<ShareConfig> shares)
        {
            Shares.Clear();
            foreach (var s in shares)
            {
                Shares.Add(s);
            }
        }

        private async Task<IpcResponse?> SendIpcSafeAsync(IpcRequest request)
        {
            if (m_ipcClient == null) return null;
            try
            {
                var response = await m_ipcClient.SendAsync(request);
                if (response.Success && response.Snapshot != null && !m_isShutdown)
                {
                    ApplySnapshot(response.Snapshot);
                }
                else if (!response.Success && !string.IsNullOrEmpty(response.Error))
                {
                    Log($"[IPC] {response.Error}", "Warning");
                }
                return response;
            }
            catch (Exception ex)
            {
                Log($"[IPC] 通信失败: {ex.Message}", "Warning");
                m_dialogs.ShowWarning("无法连接到后台共享服务，请确认服务正在运行后重试。", "操作失败");
                return null;
            }
        }

        // ==================== 服务控制 ====================

        public Task StartServerAsync()
        {
            if (m_isServiceMode)
            {
                return SendIpcSafeAsync(new IpcRequest { Command = IpcCommand.StartSharing });
            }
            return m_localRuntime?.StartSharingAsync() ?? Task.CompletedTask;
        }

        public Task StopServerAsync()
        {
            if (m_isServiceMode)
            {
                return SendIpcSafeAsync(new IpcRequest { Command = IpcCommand.StopSharing });
            }
            return m_localRuntime?.StopSharingAsync() ?? Task.CompletedTask;
        }

        // ==================== 共享目录 ====================

        public void AddShare(ShareConfig share)
        {
            if (m_isServiceMode)
            {
                _ = SendIpcSafeAsync(new IpcRequest { Command = IpcCommand.AddShare, Share = share });
            }
            else if (m_localRuntime != null)
            {
                ApplySnapshot(m_localRuntime.AddShare(share));
            }
        }

        public void UpdateShare(ShareConfig oldShare, ShareConfig newShare)
        {
            if (m_isServiceMode)
            {
                _ = SendIpcSafeAsync(new IpcRequest
                {
                    Command = IpcCommand.UpdateShare,
                    UpdateShare = new UpdateSharePayload
                    {
                        OldShareName = oldShare.ShareName,
                        Share = newShare
                    }
                });
            }
            else if (m_localRuntime != null)
            {
                ApplySnapshot(m_localRuntime.UpdateShare(oldShare.ShareName, newShare));
            }
        }

        public void RemoveShare(ShareConfig share)
        {
            if (m_isServiceMode)
            {
                _ = SendIpcSafeAsync(new IpcRequest { Command = IpcCommand.RemoveShare, ShareName = share.ShareName });
            }
            else if (m_localRuntime != null)
            {
                ApplySnapshot(m_localRuntime.RemoveShare(share.ShareName));
            }
        }

        // ==================== 设置项 ====================

        public void SetNetworkDiscoveryEnabled(bool enabled)
        {
            if (m_isServiceMode)
            {
                m_config.EnableNetworkDiscovery = enabled;
                _ = SendIpcSafeAsync(new IpcRequest { Command = IpcCommand.SetNetworkDiscovery, Flag = enabled });
            }
            else if (m_localRuntime != null)
            {
                ApplySnapshot(m_localRuntime.SetNetworkDiscoveryEnabled(enabled));
            }
        }

        public async Task<(bool Success, string Message)> SetAutoStartAsync(bool enable)
        {
            if (m_isServiceMode)
            {
                var (ok, msg) = await Task.Run(() => ServiceHelper.SetServiceAutoStart(enable));
                if (ok)
                {
                    if (enable)
                    {
                        _ = Task.Run(() => ServiceHelper.StartService(timeoutSeconds: 15));
                    }
                    await SendIpcSafeAsync(new IpcRequest { Command = IpcCommand.SetAutoStart, Flag = enable });
                }
                return (ok, msg);
            }
            else
            {
                var (ok, msg) = await Task.Run(() => AutoStartHelper.SetAutoStart(enable, startMinimized: true));
                if (ok && m_localRuntime != null)
                {
                    ApplySnapshot(m_localRuntime.SetAutoStartConfig(enable, startMinimized: true));
                }
                return (ok, msg);
            }
        }

        // ==================== 关闭与还原 ====================

        /// <summary>
        /// 退出界面：
        /// - 服务模式下仅断开 IPC 并退出界面，后台共享服务继续运行；
        /// - 单机回退模式下停止引擎并还原系统原生 SMB。
        /// </summary>
        public void ShutdownAndRestore()
        {
            if (m_isShutdown) return;
            m_isShutdown = true;

            try
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkChangeEvent;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkChangeEvent;
                m_networkRefreshTimer.Stop();
                m_pollTimer?.Stop();

                if (!m_isServiceMode)
                {
                    m_localRuntime?.Shutdown(restoreSystemSmb: true);
                }
            }
            catch { }
        }

        /// <summary>
        /// 停止后台服务（会按记录还原系统原生 SMB）并退出界面
        /// </summary>
        public void StopServiceAndShutdown()
        {
            ShutdownAndRestore();
            if (m_isServiceMode)
            {
                ServiceHelper.StopService(timeoutSeconds: 25);
            }
        }

        public static void RestoreSystemSmbFromConfig()
        {
            ServiceRuntime.RestoreSystemSmbFromConfig();
        }

        // ==================== 网络环境与日志 ====================

        private void OnNetworkChangeEvent(object? sender, EventArgs e)
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (m_isShutdown) return;
                m_networkRefreshTimer.Stop();
                m_networkRefreshTimer.Start();
            });
        }

        public void Log(string message, string severity = "Info")
        {
            Debug.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{severity}] {message}");
        }
    }
}
