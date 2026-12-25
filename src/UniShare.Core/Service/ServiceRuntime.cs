using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using UniShare.Core.Models;

namespace UniShare.Core.Service
{
    /// <summary>
    /// 无界面 SMB 共享服务运行时（供后台 Windows 服务与单机回退模式共用）。
    /// 负责配置单一写入、445 端口接管与占位、SMB 引擎生命周期、热重载、网络变化响应及系统 SMB 还原。
    /// </summary>
    public sealed class ServiceRuntime : IDisposable
    {
        private readonly string m_configPath;
        private readonly ServerConfig m_config;
        private readonly object m_configLock = new object();
        private readonly object m_stateLock = new object();
        private readonly SemaphoreSlim m_serviceLock = new SemaphoreSlim(1, 1);
        private readonly PortReservation m_portReservation = new PortReservation();
        private readonly Timer m_networkRefreshTimer;

        private SmbServerEngine? m_engine;
        private bool m_isRunning;
        private bool m_isBusy;
        private string m_busyMessage = string.Empty;
        private string m_statusDetail = "正在准备...";
        private string? m_startupWarning;
        private long m_lastErrorId;
        private string? m_lastError;
        private long m_configVersion = 1;
        private int m_shutdownFlag;

        public event Action? StateChanged;
        public event Action<string, string>? LogMessage;

        public bool IsShutdown => Volatile.Read(ref m_shutdownFlag) != 0;

        public ServiceRuntime(string? configPath = null)
        {
            m_configPath = configPath ?? ConfigManager.GetDefaultConfigPath();
            m_config = ConfigManager.LoadOrRecover(m_configPath, out string? recoveryMessage);
            m_startupWarning = recoveryMessage;
            m_config.ListenPort = PortHelper.DefaultSmbPort;

            if (ApplyLegacyUpgradeBackup(m_config))
            {
                SaveConfigInternal();
            }

            NormalizeAndCleanConfig();

            m_networkRefreshTimer = new Timer(_ => OnNetworkEnvironmentChanged(), null, Timeout.Infinite, Timeout.Infinite);
            NetworkChange.NetworkAddressChanged += OnNetworkChangeEvent;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChangeEvent;

            Log("[系统] UniShare 服务运行时初始化就绪，标准 TCP 445 端口模式");
            Log($"[配置] 已加载 {GetShareCount()} 个共享目录 (配置文件: {m_configPath})");
            if (recoveryMessage != null)
            {
                Log($"[警告] {recoveryMessage.Replace('\n', ' ')}", "Warning");
            }
        }

        // ==================== 状态快照 ====================

        public ServiceStatusSnapshot GetSnapshot()
        {
            ServerConfig configCopy;
            long version;
            lock (m_configLock)
            {
                configCopy = ConfigManager.Clone(m_config);
                version = m_configVersion;
            }

            lock (m_stateLock)
            {
                return new ServiceStatusSnapshot
                {
                    IsRunning = m_isRunning,
                    IsBusy = m_isBusy,
                    BusyMessage = m_busyMessage,
                    StatusDetail = m_statusDetail,
                    StartupWarning = m_startupWarning,
                    LastErrorId = m_lastErrorId,
                    LastError = m_lastError,
                    ConfigVersion = version,
                    Config = configCopy
                };
            }
        }

        public void ClearStartupWarning()
        {
            lock (m_stateLock)
            {
                m_startupWarning = null;
            }
            NotifyStateChanged();
        }

        // ==================== 启动与生命周期 ====================

        public Task InitializeStartupAsync(string? uiExePath = null, string? serviceExePath = null)
        {
            return RunServiceOperationAsync("正在准备", async () =>
            {
                SetStatus(statusDetail: "正在准备共享服务...");

                // 后台确保防火墙放行规则（覆盖 UI 程序与后台服务程序）
                string? resolvedUiExe = uiExePath ?? ServiceHelper.GetSiblingExePath(ServiceConstants.UiExeName) ?? Environment.ProcessPath;
                string? resolvedSvcExe = serviceExePath ?? ServiceHelper.GetSiblingExePath(ServiceConstants.ServiceExeName);
                if (!string.IsNullOrEmpty(resolvedUiExe))
                {
                    _ = Task.Run(() =>
                    {
                        var (ok, msg) = FirewallHelper.EnsureRules(resolvedUiExe, resolvedSvcExe);
                        Log($"[防火墙] {msg}", ok ? "Info" : "Warning");
                    });
                }

                // 检测 445 端口与系统 SMB 驱动状态
                bool canBindDirectly = await Task.Run(() => PortHelper.CanBindPort(PortHelper.DefaultSmbPort)).ConfigureAwait(false);
                bool sysSmbActive = await Task.Run(PortHelper.IsSystemSmbActive).ConfigureAwait(false);

                if (!canBindDirectly || sysSmbActive)
                {
                    Log("[445端口] 启动检测到系统原生 SMB 服务或驱动占用，自动执行解绑接管...");
                    var (success, msg) = await TakeOverPort445Async().ConfigureAwait(false);
                    Log(msg);
                    if (!success)
                    {
                        Log("[警告] 解绑系统 SMB 驱动链未完全成功，445 端口可能仍被占用。", "Warning");
                    }
                }
                else
                {
                    Log("[445端口] 检测到 445 端口空闲，可直接由本服务接管绑定。");
                }

                bool shouldAutoStartSharing;
                lock (m_configLock)
                {
                    shouldAutoStartSharing = m_config.Shares.Count > 0 && m_config.IsServiceEnabled;
                }

                if (shouldAutoStartSharing)
                {
                    Log("[445端口] 正在恢复上次运行状态，直接绑定 445 端口并启动共享...");
                    await StartServerCoreAsync().ConfigureAwait(false);
                }
                else
                {
                    await HoldPortWhileStoppedAsync().ConfigureAwait(false);
                }
            });
        }

        public Task StartSharingAsync()
        {
            return RunServiceOperationAsync("正在启动服务", async () =>
            {
                if (GetIsRunning() || GetShareCount() == 0) return;
                SetStatus(statusDetail: "请稍候...");
                await StartServerCoreAsync().ConfigureAwait(false);
            });
        }

        public Task StopSharingAsync()
        {
            return RunServiceOperationAsync("正在停止服务", async () =>
            {
                if (!GetIsRunning()) return;
                await StopServerCoreAsync(persistStoppedState: true).ConfigureAwait(false);
            });
        }

        // ==================== 共享与设置管理 ====================

        public ServiceStatusSnapshot AddShare(ShareConfig share)
        {
            ArgumentNullException.ThrowIfNull(share);
            bool wasEmpty;
            lock (m_configLock)
            {
                wasEmpty = m_config.Shares.Count == 0;
                m_config.Shares.Add(share);
                SaveConfigInternal();
                m_configVersion++;
            }

            int userCount = share.Users?.Count ?? 0;
            Log($"[共享] 已添加新共享目录: [{share.ShareName}] -> {share.LocalPath} (匿名: {(share.AllowGuest ? share.GuestAccess.ToString() : "禁止")}, 用户: {userCount}个)");
            NotifyStateChanged();

            _ = ApplyRuntimeConfigAsync(autoStartIfFirstShare: wasEmpty);
            return GetSnapshot();
        }

        public ServiceStatusSnapshot UpdateShare(string oldShareName, ShareConfig newShare)
        {
            ArgumentNullException.ThrowIfNull(newShare);
            lock (m_configLock)
            {
                int index = m_config.Shares.FindIndex(s =>
                    string.Equals(s.ShareName, oldShareName, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    m_config.Shares[index] = newShare;
                }
                else
                {
                    m_config.Shares.Add(newShare);
                }
                SaveConfigInternal();
                m_configVersion++;
            }

            Log($"[共享] 共享目录 [{newShare.ShareName}] 配置与用户权限已更新！");
            NotifyStateChanged();

            _ = ApplyRuntimeConfigAsync(autoStartIfFirstShare: false);
            return GetSnapshot();
        }

        public ServiceStatusSnapshot RemoveShare(string shareName)
        {
            lock (m_configLock)
            {
                m_config.Shares.RemoveAll(s =>
                    string.Equals(s.ShareName, shareName, StringComparison.OrdinalIgnoreCase));
                SaveConfigInternal();
                m_configVersion++;
            }

            Log($"[共享] 已移除共享: [{shareName}]");
            NotifyStateChanged();

            _ = ApplyRuntimeConfigAsync(autoStartIfFirstShare: false);
            return GetSnapshot();
        }

        public ServiceStatusSnapshot SetNetworkDiscoveryEnabled(bool enabled)
        {
            bool changed;
            lock (m_configLock)
            {
                changed = m_config.EnableNetworkDiscovery != enabled;
                if (changed)
                {
                    m_config.EnableNetworkDiscovery = enabled;
                    SaveConfigInternal();
                    m_configVersion++;
                }
            }

            if (changed)
            {
                Log($"[设置] 局域网设备自发现已{(enabled ? "开启" : "关闭")}");
                NotifyStateChanged();

                var engine = m_engine;
                if (engine != null && GetIsRunning())
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            engine.SetNetworkDiscoveryEnabled(enabled);
                        }
                        catch (Exception ex)
                        {
                            Log($"[设置] 切换自发现服务异常: {ex.Message}", "Warning");
                        }
                    });
                }
            }

            return GetSnapshot();
        }

        public ServiceStatusSnapshot SetAutoStartConfig(bool enabled, bool startMinimized = true)
        {
            lock (m_configLock)
            {
                if (m_config.AutoStart != enabled || m_config.StartMinimized != startMinimized)
                {
                    m_config.AutoStart = enabled;
                    m_config.StartMinimized = startMinimized;
                    SaveConfigInternal();
                    m_configVersion++;
                }
            }
            NotifyStateChanged();
            return GetSnapshot();
        }

        // ==================== 关闭与还原 ====================

        /// <summary>
        /// 停止运行时：释放 445 端口，按需还原系统原生 SMB 服务。
        /// 显式停止 / 卸载时 restoreSystemSmb = true；系统关机且服务仍设为自动启动时传 false，避免下次开机争抢 445。
        /// 可重复调用，仅首次生效。
        /// </summary>
        public void Shutdown(bool restoreSystemSmb)
        {
            if (Interlocked.Exchange(ref m_shutdownFlag, 1) != 0) return;

            bool lockAcquired = false;
            try
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkChangeEvent;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkChangeEvent;
                try { m_networkRefreshTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                try { m_networkRefreshTimer.Dispose(); } catch { }

                // 等待进行中的启停操作收尾，避免还原的同时有新引擎绑定 445
                lockAcquired = m_serviceLock.Wait(TimeSpan.FromSeconds(5));

                try { StopEngine(); } catch { }
                m_portReservation.Release();

                if (restoreSystemSmb)
                {
                    SystemSmbState? backup;
                    lock (m_configLock)
                    {
                        backup = m_config.SystemSmbBackup;
                    }

                    if (backup != null)
                    {
                        PortHelper.RestoreSystemSmb(backup, s => Log(s));
                        lock (m_configLock)
                        {
                            m_config.SystemSmbBackup = null;
                            SaveConfigInternal();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CrashLogger.Write("停止 ServiceRuntime 失败", ex);
            }
            finally
            {
                if (lockAcquired)
                {
                    try { m_serviceLock.Release(); } catch { }
                }
            }
        }

        /// <summary>
        /// 供卸载程序调用（UniShare.exe --restore-system-smb）：按配置中记录的原始状态还原系统共享服务并清除记录
        /// </summary>
        public static void RestoreSystemSmbFromConfig()
        {
            if (!File.Exists(ConfigManager.GetDefaultConfigPath()) && !File.Exists(ConfigManager.GetLegacyConfigPath()))
            {
                return;
            }

            ServerConfig config = ConfigManager.LoadOrRecover(null, out _);
            ApplyLegacyUpgradeBackup(config);
            if (config.SystemSmbBackup != null)
            {
                PortHelper.RestoreSystemSmb(config.SystemSmbBackup);
                config.SystemSmbBackup = null;
                try { ConfigManager.Save(config); } catch { }
            }
        }

        public void Dispose()
        {
            Shutdown(restoreSystemSmb: false);
            // 注意：不 Dispose m_serviceLock，避免后台尚未退出的异步任务触发 ObjectDisposedException
        }

        // ==================== 内部服务操作 ====================

        private async Task RunServiceOperationAsync(string busyMessage, Func<Task> operation)
        {
            await m_serviceLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (IsShutdown) return;
                SetStatus(isBusy: true, busyMessage: busyMessage);
                await operation().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[异常] {busyMessage.TrimEnd('.', '。')} 失败: {ex.Message}", "Error");
                CrashLogger.Write(busyMessage, ex);
            }
            finally
            {
                SetStatus(isBusy: false, busyMessage: string.Empty);
                m_serviceLock.Release();
            }
        }

        private async Task<(bool Success, string Message)> TakeOverPort445Async()
        {
            bool needBackup;
            lock (m_configLock)
            {
                needBackup = m_config.SystemSmbBackup == null;
            }

            if (needBackup)
            {
                var state = await Task.Run(PortHelper.CaptureSystemSmbState).ConfigureAwait(false);
                lock (m_configLock)
                {
                    if (m_config.SystemSmbBackup == null)
                    {
                        m_config.SystemSmbBackup = state;
                        SaveConfigInternal();
                    }
                }
                Log($"[445端口] 已记录系统共享服务原始状态 (启动类型: {state.LanmanStartType}{(state.LanmanDelayedAutoStart ? " 延迟" : "")}, 运行中: {state.WasRunning})，停止服务或卸载时将按原样还原。");
            }

            return await Task.Run(() => PortHelper.TryStopLanmanServer(s => Log(s))).ConfigureAwait(false);
        }

        private async Task StartServerCoreAsync()
        {
            var sw = Stopwatch.StartNew();
            try
            {
                m_portReservation.Release();

                bool canBind = await Task.Run(() => PortHelper.CanBindPort(PortHelper.DefaultSmbPort)).ConfigureAwait(false);
                bool sysSmbActive = await Task.Run(PortHelper.IsSystemSmbActive).ConfigureAwait(false);
                if (!canBind || sysSmbActive)
                {
                    Log("[445端口] 检测到 445 端口未就绪或系统 SMB 服务活跃，正在重新接管端口...");
                    var (stopOk, stopMsg) = await TakeOverPort445Async().ConfigureAwait(false);
                    Log(stopMsg);
                    if (!stopOk)
                    {
                        throw new InvalidOperationException($"无法接管 TCP 445 端口：{stopMsg}");
                    }
                }

                ServerConfig snapshot;
                lock (m_configLock)
                {
                    snapshot = ConfigManager.Clone(m_config);
                }

                await Task.Run(() =>
                {
                    var engine = new SmbServerEngine(snapshot);
                    engine.LogReceived += OnEngineLogReceived;
                    try
                    {
                        engine.Start();
                    }
                    catch
                    {
                        engine.LogReceived -= OnEngineLogReceived;
                        throw;
                    }
                    m_engine = engine;
                }).ConfigureAwait(false);

                sw.Stop();
                lock (m_configLock)
                {
                    if (!m_config.IsServiceEnabled)
                    {
                        m_config.IsServiceEnabled = true;
                        SaveConfigInternal();
                        m_configVersion++;
                    }
                }

                SetStatus(isRunning: true, statusDetail: "局域网内的设备现在可以访问共享");
                Log($"[服务] SMB 文件共享已成功启动 (端口: 445，就绪耗时: {sw.ElapsedMilliseconds} ms)！");
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log($"[错误] 启动服务失败 (耗时: {sw.ElapsedMilliseconds} ms): {ex.Message}", "Error");
                await Task.Run(() => m_portReservation.TryHold(PortHelper.DefaultSmbPort)).ConfigureAwait(false);
                CrashLogger.Write("启动共享服务失败", ex);
                SetError("共享服务启动失败，可能被系统或其他软件占用。\n请重启软件或电脑后再试。");
                SetStatus(isRunning: false, statusDetail: "启动失败，请重启软件后再试");
            }
        }

        private async Task StopServerCoreAsync(bool persistStoppedState)
        {
            SetStatus(statusDetail: "请稍候...");
            var sw = Stopwatch.StartNew();

            bool held = await Task.Run(() =>
            {
                StopEngine();
                return m_portReservation.TryHold(PortHelper.DefaultSmbPort);
            }).ConfigureAwait(false);

            sw.Stop();
            if (persistStoppedState)
            {
                lock (m_configLock)
                {
                    if (m_config.IsServiceEnabled)
                    {
                        m_config.IsServiceEnabled = false;
                        SaveConfigInternal();
                        m_configVersion++;
                    }
                }
            }

            SetStatus(isRunning: false, statusDetail: StoppedDetail);
            Log($"[服务] UniShare SMB 服务已停止 (耗时: {sw.ElapsedMilliseconds} ms)。");
            if (held)
            {
                Log("[445端口] 服务已停止，TCP 445 端口继续由本服务保持独占绑定。");
            }
            else
            {
                Log("[警告] 服务停止后重新绑定 445 端口失败。", "Warning");
            }
        }

        private async Task RestartServerCoreAsync()
        {
            SetStatus(statusDetail: "正在应用新的共享设置...");
            var sw = Stopwatch.StartNew();

            await Task.Run(StopEngine).ConfigureAwait(false);
            SetStatus(isRunning: false);

            if (GetShareCount() > 0)
            {
                await StartServerCoreAsync().ConfigureAwait(false);
                sw.Stop();
                if (GetIsRunning())
                {
                    Log($"[服务] UniShare SMB 服务已成功重新启动 (总耗时: {sw.ElapsedMilliseconds} ms)！");
                }
            }
            else
            {
                await HoldPortWhileStoppedAsync().ConfigureAwait(false);
            }
        }

        private async Task HoldPortWhileStoppedAsync()
        {
            bool held = await Task.Run(() => m_portReservation.TryHold(PortHelper.DefaultSmbPort)).ConfigureAwait(false);
            if (held)
            {
                Log("[445端口] 服务未运行，TCP 445 端口由本服务保持独占绑定。");
                SetStatus(statusDetail: StoppedDetail);
            }
            else
            {
                Log("[警告] 绑定 445 端口失败，可能仍有驱动残留占用。", "Warning");
                SetStatus(statusDetail: "共享服务准备失败，请重启软件后再试");
            }
        }

        private Task ApplyRuntimeConfigAsync(bool autoStartIfFirstShare)
        {
            return RunServiceOperationAsync("正在应用设置", async () =>
            {
                if (GetIsRunning())
                {
                    if (GetShareCount() == 0)
                    {
                        await StopServerCoreAsync(persistStoppedState: false).ConfigureAwait(false);
                        return;
                    }

                    var engine = m_engine;
                    ServerConfig snapshot;
                    lock (m_configLock)
                    {
                        snapshot = ConfigManager.Clone(m_config);
                    }

                    bool reloaded = engine != null && await Task.Run(() => engine.ReloadConfig(snapshot)).ConfigureAwait(false);
                    if (reloaded)
                    {
                        Log("[提示] 共享配置已动态热加载生效！");
                    }
                    else
                    {
                        Log("[提示] 当前变更无法热加载，正在重启服务使其生效...");
                        await RestartServerCoreAsync().ConfigureAwait(false);
                    }
                }
                else
                {
                    bool shouldAutoStart;
                    lock (m_configLock)
                    {
                        shouldAutoStart = autoStartIfFirstShare && m_config.Shares.Count > 0 && m_config.IsServiceEnabled;
                    }

                    if (shouldAutoStart)
                    {
                        Log("[提示] 已添加首个共享目录，自动启动共享服务...");
                        await StartServerCoreAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        SetStatus(statusDetail: StoppedDetail);
                    }
                }
            });
        }

        private void StopEngine()
        {
            var engine = m_engine;
            m_engine = null;
            if (engine != null)
            {
                engine.Stop();
                engine.LogReceived -= OnEngineLogReceived;
            }
        }

        // ==================== 配置辅助 ====================

        private static bool ApplyLegacyUpgradeBackup(ServerConfig config)
        {
            if (ConfigManager.MigratedFromLegacy && config.SystemSmbBackup == null &&
                PortHelper.CaptureSystemSmbState().LanmanStartType == 4)
            {
                config.SystemSmbBackup = new SystemSmbState { LanmanStartType = 2, WasRunning = true };
                return true;
            }
            return false;
        }

        private void NormalizeAndCleanConfig()
        {
            lock (m_configLock)
            {
                bool dirty = false;
                var validShares = m_config.Shares
                    .Where(s => s.AllowGuest || ShareAccessEvaluator.HasConfiguredUsers(s))
                    .ToList();

                foreach (var s in validShares)
                {
                    bool hasWrite = (s.AllowGuest && s.GuestAccess == ShareAccessLevel.ReadWrite) ||
                                    (s.Users != null && s.Users.Any(u => u.AccessLevel == ShareAccessLevel.ReadWrite)) ||
                                    (s.UserPermissions != null && s.UserPermissions.Any(p => p.AccessLevel == ShareAccessLevel.ReadWrite));
                    if ((s.Users != null && s.Users.Count > 0) || (s.UserPermissions != null && s.UserPermissions.Count > 0) || s.AllowGuest)
                    {
                        s.IsReadOnly = !hasWrite;
                    }
                }

                if (validShares.Count != m_config.Shares.Count)
                {
                    m_config.Shares = validShares;
                    dirty = true;
                }

                var cleanedUsers = m_config.Users
                    .Where(u => !string.IsNullOrWhiteSpace(u.Username) &&
                                !string.Equals(u.Username, "guest", StringComparison.OrdinalIgnoreCase) &&
                                !u.IsGuest)
                    .ToList();

                if (cleanedUsers.Count != m_config.Users.Count)
                {
                    m_config.Users = cleanedUsers;
                    dirty = true;
                }

                if (dirty)
                {
                    SaveConfigInternal();
                }
            }
        }

        private void SaveConfigInternal()
        {
            try
            {
                ConfigManager.Save(m_config, m_configPath);
            }
            catch (Exception ex)
            {
                Log($"[错误] 保存配置文件失败: {ex.Message}", "Error");
                CrashLogger.Write("保存配置文件失败", ex);
            }
        }

        private int GetShareCount()
        {
            lock (m_configLock)
            {
                return m_config.Shares.Count;
            }
        }

        private string StoppedDetail => GetShareCount() > 0
            ? "局域网设备暂时无法访问共享"
            : "新建共享目录后即可开启服务";

        private bool GetIsRunning()
        {
            lock (m_stateLock)
            {
                return m_isRunning;
            }
        }

        private void SetStatus(bool? isRunning = null, bool? isBusy = null, string? busyMessage = null, string? statusDetail = null)
        {
            lock (m_stateLock)
            {
                if (isRunning.HasValue) m_isRunning = isRunning.Value;
                if (isBusy.HasValue) m_isBusy = isBusy.Value;
                if (busyMessage != null) m_busyMessage = busyMessage;
                if (statusDetail != null) m_statusDetail = statusDetail;
            }
            NotifyStateChanged();
        }

        private void SetError(string message)
        {
            lock (m_stateLock)
            {
                m_lastErrorId++;
                m_lastError = message;
            }
            NotifyStateChanged();
        }

        private void NotifyStateChanged()
        {
            try { StateChanged?.Invoke(); } catch { }
        }

        // ==================== 网络变化 ====================

        private void OnNetworkChangeEvent(object? sender, EventArgs e)
        {
            if (IsShutdown) return;
            try { m_networkRefreshTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan); } catch { }
        }

        private void OnNetworkEnvironmentChanged()
        {
            if (IsShutdown) return;
            var engine = m_engine;
            if (engine != null && GetIsRunning())
            {
                Task.Run(() =>
                {
                    try
                    {
                        engine.RefreshNetworkDiscovery();
                    }
                    catch (Exception ex)
                    {
                        Log($"[网络] 刷新自发现服务异常: {ex.Message}", "Warning");
                    }
                });
            }
        }

        // ==================== 日志 ====================

        private void OnEngineLogReceived(object? sender, LogMessageEventArgs e)
        {
            Log($"[{e.Source}] {e.Message}", e.Severity);
        }

        private void Log(string message, string severity = "Info")
        {
            Debug.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{severity}] {message}");
            try { LogMessage?.Invoke(message, severity); } catch { }
        }
    }
}
