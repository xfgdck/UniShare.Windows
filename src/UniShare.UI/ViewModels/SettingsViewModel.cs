using System.ComponentModel;
using System.Threading.Tasks;
using UniShare.Core.Service;
using UniShare.UI.Helpers;
using UniShare.UI.Services;

namespace UniShare.UI.ViewModels
{
    /// <summary>
    /// “设置”页：开机自启动与局域网设备自发现
    /// </summary>
    public class SettingsViewModel : ViewModelBase
    {
        private readonly ServerHost m_host;
        private readonly IDialogService m_dialogs;
        private bool m_isAutoStart;

        public bool IsAutoStart
        {
            get => m_isAutoStart;
            set
            {
                if (m_isAutoStart != value)
                {
                    ApplyAutoStartSetting(value);
                }
            }
        }

        public bool IsNetworkDiscoveryEnabled
        {
            get => m_host.Config.EnableNetworkDiscovery;
            set
            {
                if (m_host.Config.EnableNetworkDiscovery != value)
                {
                    m_host.SetNetworkDiscoveryEnabled(value);
                    OnPropertyChanged();
                }
            }
        }

        public SettingsViewModel(ServerHost host, IDialogService dialogs)
        {
            m_host = host;
            m_dialogs = dialogs;
            m_host.PropertyChanged += OnHostPropertyChanged;

            _ = InitializeAutoStartStateAsync();
        }

        private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ServerHost.Config))
            {
                OnPropertyChanged(nameof(IsNetworkDiscoveryEnabled));
            }
        }

        /// <summary>
        /// 以系统实际状态为准校准开关：
        /// - 服务模式读取 Windows 服务（UniShareService）的实际启动类型（自动/手动）；
        /// - 单机模式回退读取任务计划状态。
        /// </summary>
        private async Task InitializeAutoStartStateAsync()
        {
            bool actualEnabled = await Task.Run(() =>
            {
                if (m_host.IsServiceMode)
                {
                    return ServiceHelper.IsAutoStartEnabled();
                }

                bool wantAutoStart = m_host.Config.AutoStart;
                bool exists = AutoStartHelper.IsAutoStartEnabled();
                if (wantAutoStart && !exists)
                {
                    var (ok, _) = AutoStartHelper.SetAutoStart(true, startMinimized: true);
                    exists = ok;
                }
                return exists;
            });

            SetProperty(ref m_isAutoStart, actualEnabled, nameof(IsAutoStart));
        }

        private async void ApplyAutoStartSetting(bool enable)
        {
            SetProperty(ref m_isAutoStart, enable, nameof(IsAutoStart));

            var (success, msg) = await m_host.SetAutoStartAsync(enable);
            if (success)
            {
                m_host.Log($"[设置] {msg}");
            }
            else
            {
                SetProperty(ref m_isAutoStart, !enable, nameof(IsAutoStart));
                m_dialogs.ShowWarning(msg, "开机自启动设置失败");
            }
        }
    }
}
