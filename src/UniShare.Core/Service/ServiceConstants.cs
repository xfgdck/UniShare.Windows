namespace UniShare.Core.Service
{
    /// <summary>
    /// 后台 Windows 服务与 IPC 通信共享常量
    /// </summary>
    public static class ServiceConstants
    {
        public const string ServiceName = "UniShareService";
        public const string ServiceDisplayName = "UniShare File Sharing Service";
        public const string ServiceDescription = "UniShare 局域网文件共享后台服务（支持未登录开机自动启动）";
        public const string PipeName = "UniShare_Service_Ipc_v1";
        public const string ServiceExeName = "UniShare.Service.exe";
        public const string UiExeName = "UniShare.exe";
        public const string LegacyAutoStartTaskName = "UniShare_AutoStart";
    }
}
