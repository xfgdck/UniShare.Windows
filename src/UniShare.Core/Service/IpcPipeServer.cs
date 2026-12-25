using System;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace UniShare.Core.Service
{
    /// <summary>
    /// 后台服务命名管道 IPC 服务端。
    /// 管道 ACL 严格限定为 SYSTEM 与 Administrators 完全控制，禁止普通用户读写配置或操控服务。
    /// </summary>
    public sealed class IpcPipeServer : IDisposable
    {
        private readonly ServiceRuntime m_runtime;
        private readonly string m_pipeName;
        private readonly CancellationTokenSource m_cts = new CancellationTokenSource();
        private Task? m_listenTask;

        public IpcPipeServer(ServiceRuntime runtime, string pipeName = ServiceConstants.PipeName)
        {
            m_runtime = runtime;
            m_pipeName = pipeName;
        }

        public void Start()
        {
            if (m_listenTask != null) return;
            m_listenTask = Task.Run(() => ListenLoopAsync(m_cts.Token));
        }

        public void Stop()
        {
            try
            {
                m_cts.Cancel();
            }
            catch { }

            // 主动发起一次空连接唤醒阻塞中的 WaitForConnectionAsync（Windows 上一般已支持取消，此处作为兜底）
            try
            {
                using var wake = new NamedPipeClientStream(".", m_pipeName, PipeDirection.InOut);
                wake.Connect(200);
            }
            catch { }

            try
            {
                m_listenTask?.Wait(TimeSpan.FromSeconds(2));
            }
            catch { }
        }

        public void Dispose()
        {
            Stop();
            m_cts.Dispose();
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = CreateSecuredPipe(m_pipeName);
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    // 移交给后台任务处理，立即进入下一轮监听避免客户端遭遇 PIPE_BUSY
                    var connectedPipe = server;
                    server = null;
                    _ = Task.Run(() => HandleClientAsync(connectedPipe, ct), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    break;
                }
                catch (Exception ex)
                {
                    server?.Dispose();
                    CrashLogger.Write("IPC 管道监听异常", ex);
                    try { await Task.Delay(200, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
        {
            using (pipe)
            {
                try
                {
                    using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    requestCts.CancelAfter(TimeSpan.FromSeconds(10));

                    var request = await IpcProtocol.ReadMessageAsync<IpcRequest>(pipe, requestCts.Token).ConfigureAwait(false);
                    if (request == null) return;

                    IpcResponse response = DispatchRequest(request);
                    await IpcProtocol.WriteMessageAsync(pipe, response, requestCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException || ex is System.IO.IOException)
                {
                    // 客户端断开或超时属于正常现象
                }
                catch (Exception ex)
                {
                    CrashLogger.Write("IPC 请求处理异常", ex);
                    try
                    {
                        await IpcProtocol.WriteMessageAsync(pipe, new IpcResponse
                        {
                            Success = false,
                            Error = ex.Message
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }

        private IpcResponse DispatchRequest(IpcRequest request)
        {
            switch (request.Command)
            {
                case IpcCommand.GetStatus:
                    return new IpcResponse { Success = true, Snapshot = m_runtime.GetSnapshot() };

                case IpcCommand.StartSharing:
                    _ = m_runtime.StartSharingAsync();
                    return new IpcResponse { Success = true, Snapshot = m_runtime.GetSnapshot() };

                case IpcCommand.StopSharing:
                    _ = m_runtime.StopSharingAsync();
                    return new IpcResponse { Success = true, Snapshot = m_runtime.GetSnapshot() };

                case IpcCommand.AddShare:
                    if (request.Share == null)
                    {
                        return new IpcResponse { Success = false, Error = "缺少共享配置。" };
                    }
                    return new IpcResponse { Success = true, Snapshot = m_runtime.AddShare(request.Share) };

                case IpcCommand.UpdateShare:
                    if (request.UpdateShare?.Share == null)
                    {
                        return new IpcResponse { Success = false, Error = "缺少更新后的共享配置。" };
                    }
                    return new IpcResponse
                    {
                        Success = true,
                        Snapshot = m_runtime.UpdateShare(request.UpdateShare.OldShareName, request.UpdateShare.Share)
                    };

                case IpcCommand.RemoveShare:
                    if (string.IsNullOrWhiteSpace(request.ShareName))
                    {
                        return new IpcResponse { Success = false, Error = "缺少要移除的共享名称。" };
                    }
                    return new IpcResponse { Success = true, Snapshot = m_runtime.RemoveShare(request.ShareName) };

                case IpcCommand.SetNetworkDiscovery:
                    return new IpcResponse
                    {
                        Success = true,
                        Snapshot = m_runtime.SetNetworkDiscoveryEnabled(request.Flag == true)
                    };

                case IpcCommand.SetAutoStart:
                    return new IpcResponse
                    {
                        Success = true,
                        Snapshot = m_runtime.SetAutoStartConfig(request.Flag == true)
                    };

                case IpcCommand.ClearStartupWarning:
                    m_runtime.ClearStartupWarning();
                    return new IpcResponse { Success = true, Snapshot = m_runtime.GetSnapshot() };

                default:
                    return new IpcResponse { Success = false, Error = $"不支持的指令: {request.Command}" };
            }
        }

        private static NamedPipeServerStream CreateSecuredPipe(string pipeName)
        {
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            return NamedPipeServerStreamAcl.Create(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 0,
                security);
        }
    }
}
