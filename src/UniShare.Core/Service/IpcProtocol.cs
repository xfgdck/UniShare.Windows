using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UniShare.Core.Models;

namespace UniShare.Core.Service
{
    public enum IpcCommand
    {
        GetStatus = 0,
        StartSharing = 1,
        StopSharing = 2,
        AddShare = 3,
        UpdateShare = 4,
        RemoveShare = 5,
        SetNetworkDiscovery = 6,
        SetAutoStart = 7,
        ClearStartupWarning = 8
    }

    public class UpdateSharePayload
    {
        public string OldShareName { get; set; } = string.Empty;
        public ShareConfig Share { get; set; } = new ShareConfig();
    }

    public class IpcRequest
    {
        public IpcCommand Command { get; set; }
        public ShareConfig? Share { get; set; }
        public UpdateSharePayload? UpdateShare { get; set; }
        public string? ShareName { get; set; }
        public bool? Flag { get; set; }
    }

    public class ServiceStatusSnapshot
    {
        public bool IsRunning { get; set; }
        public bool IsBusy { get; set; }
        public string BusyMessage { get; set; } = string.Empty;
        public string StatusDetail { get; set; } = string.Empty;
        public string? StartupWarning { get; set; }
        public long LastErrorId { get; set; }
        public string? LastError { get; set; }
        public long ConfigVersion { get; set; }
        public ServerConfig Config { get; set; } = new ServerConfig();
    }

    public class IpcResponse
    {
        public bool Success { get; set; } = true;
        public string? Error { get; set; }
        public ServiceStatusSnapshot? Snapshot { get; set; }
    }

    /// <summary>
    /// 长度前缀（4 字节小端 Int32 + UTF-8 JSON）的消息帧编解码工具
    /// </summary>
    public static class IpcProtocol
    {
        public const int MaxMessageBytes = 4 * 1024 * 1024;

        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = true
        };

        public static async Task WriteMessageAsync<T>(Stream stream, T payload, CancellationToken ct)
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            if (body.Length > MaxMessageBytes)
            {
                throw new InvalidDataException($"IPC 消息过大 ({body.Length} 字节)。");
            }

            byte[] header = BitConverter.GetBytes(body.Length);
            await stream.WriteAsync(header.AsMemory(0, 4), ct).ConfigureAwait(false);
            await stream.WriteAsync(body.AsMemory(0, body.Length), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static async Task<T?> ReadMessageAsync<T>(Stream stream, CancellationToken ct)
        {
            byte[] header = new byte[4];
            if (!await ReadExactAsync(stream, header, 4, ct).ConfigureAwait(false))
            {
                return default;
            }

            int length = BitConverter.ToInt32(header, 0);
            if (length <= 0 || length > MaxMessageBytes)
            {
                throw new InvalidDataException($"IPC 消息长度无效 ({length})。");
            }

            byte[] body = new byte[length];
            if (!await ReadExactAsync(stream, body, length, ct).ConfigureAwait(false))
            {
                throw new EndOfStreamException("IPC 连接在读取消息体时中断。");
            }

            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }

        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    if (offset == 0) return false;
                    throw new EndOfStreamException("IPC 流提前结束。");
                }
                offset += read;
            }
            return true;
        }
    }
}
