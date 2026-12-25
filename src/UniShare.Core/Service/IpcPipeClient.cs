using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace UniShare.Core.Service
{
    /// <summary>
    /// 桌面端连接后台服务命名管道的轻量客户端
    /// </summary>
    public sealed class IpcPipeClient
    {
        private readonly string m_pipeName;

        public IpcPipeClient(string pipeName = ServiceConstants.PipeName)
        {
            m_pipeName = pipeName;
        }

        public async Task<IpcResponse> SendAsync(IpcRequest request, int connectTimeoutMs = 1500, int ioTimeoutMs = 5000, CancellationToken ct = default)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(connectTimeoutMs + ioTimeoutMs);

            using var pipe = new NamedPipeClientStream(".", m_pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(connectTimeoutMs, cts.Token).ConfigureAwait(false);
            await IpcProtocol.WriteMessageAsync(pipe, request, cts.Token).ConfigureAwait(false);
            var response = await IpcProtocol.ReadMessageAsync<IpcResponse>(pipe, cts.Token).ConfigureAwait(false);
            return response ?? new IpcResponse { Success = false, Error = "后台服务未返回有效响应。" };
        }
    }
}
