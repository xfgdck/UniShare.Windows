using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UniShare.Core.Models;
using UniShare.Core.Service;

namespace UniShare.Core.Tests
{
    [TestClass]
    public class ServiceIpcTests
    {
        [TestMethod]
        public async Task IpcProtocol_RoundTrip_PreservesUnicodeAndPasswords()
        {
            using var stream = new MemoryStream();
            var request = new IpcRequest
            {
                Command = IpcCommand.AddShare,
                Share = new ShareConfig
                {
                    ShareName = "电影分享",
                    LocalPath = @"D:\Media\电影",
                    AllowGuest = false,
                    Users = { new ShareUserConfig { Username = "admin", Password = "P@ss!中文", AccessLevel = ShareAccessLevel.ReadWrite } }
                }
            };

            await IpcProtocol.WriteMessageAsync(stream, request, CancellationToken.None);
            stream.Position = 0;

            var decoded = await IpcProtocol.ReadMessageAsync<IpcRequest>(stream, CancellationToken.None);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(IpcCommand.AddShare, decoded.Command);
            Assert.IsNotNull(decoded.Share);
            Assert.AreEqual("电影分享", decoded.Share.ShareName);
            Assert.AreEqual(@"D:\Media\电影", decoded.Share.LocalPath);
            Assert.AreEqual("P@ss!中文", decoded.Share.Users[0].Password);
        }

        [TestMethod]
        public async Task IpcProtocol_InvalidLength_Throws()
        {
            using var zeroStream = new MemoryStream(BitConverter.GetBytes(0));
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
                IpcProtocol.ReadMessageAsync<IpcRequest>(zeroStream, CancellationToken.None));

            using var hugeStream = new MemoryStream(BitConverter.GetBytes(IpcProtocol.MaxMessageBytes + 1));
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
                IpcProtocol.ReadMessageAsync<IpcRequest>(hugeStream, CancellationToken.None));
        }

        [TestMethod]
        public async Task IpcPipeServerAndClient_ShareCrudAndSettings_WorkEndToEnd()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"UniShare_IpcTest_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string configPath = Path.Combine(tempDir, "config.json");
            string pipeName = $"UniShare_Test_Pipe_{Guid.NewGuid():N}";

            try
            {
                using var runtime = new ServiceRuntime(configPath);
                using var server = new IpcPipeServer(runtime, pipeName);
                server.Start();

                var client = new IpcPipeClient(pipeName);

                // 1. 初始状态查询
                var statusResp = await client.SendAsync(new IpcRequest { Command = IpcCommand.GetStatus });
                Assert.IsTrue(statusResp.Success);
                Assert.IsNotNull(statusResp.Snapshot);
                Assert.AreEqual(0, statusResp.Snapshot.Config.Shares.Count);

                // 2. 添加共享
                var share = new ShareConfig
                {
                    ShareName = "test_share",
                    LocalPath = tempDir,
                    AllowGuest = true,
                    GuestAccess = ShareAccessLevel.ReadOnly
                };
                var addResp = await client.SendAsync(new IpcRequest { Command = IpcCommand.AddShare, Share = share });
                Assert.IsTrue(addResp.Success);
                Assert.AreEqual(1, addResp.Snapshot!.Config.Shares.Count);
                Assert.AreEqual("test_share", addResp.Snapshot.Config.Shares[0].ShareName);

                // 3. 更新共享
                var updated = new ShareConfig
                {
                    ShareName = "test_share_v2",
                    LocalPath = tempDir,
                    AllowGuest = true,
                    GuestAccess = ShareAccessLevel.ReadWrite
                };
                var updateResp = await client.SendAsync(new IpcRequest
                {
                    Command = IpcCommand.UpdateShare,
                    UpdateShare = new UpdateSharePayload { OldShareName = "test_share", Share = updated }
                });
                Assert.IsTrue(updateResp.Success);
                Assert.AreEqual("test_share_v2", updateResp.Snapshot!.Config.Shares[0].ShareName);
                Assert.AreEqual(ShareAccessLevel.ReadWrite, updateResp.Snapshot.Config.Shares[0].GuestAccess);

                // 4. 修改局域网发现与自启配置标记
                var discResp = await client.SendAsync(new IpcRequest { Command = IpcCommand.SetNetworkDiscovery, Flag = false });
                Assert.IsTrue(discResp.Success);
                Assert.IsFalse(discResp.Snapshot!.Config.EnableNetworkDiscovery);

                var autoOffResp = await client.SendAsync(new IpcRequest { Command = IpcCommand.SetAutoStart, Flag = false });
                Assert.IsTrue(autoOffResp.Success);
                Assert.IsFalse(autoOffResp.Snapshot!.Config.AutoStart);

                var autoResp = await client.SendAsync(new IpcRequest { Command = IpcCommand.SetAutoStart, Flag = true });
                Assert.IsTrue(autoResp.Success);
                Assert.IsTrue(autoResp.Snapshot!.Config.AutoStart);

                // 5. 移除共享
                var removeResp = await client.SendAsync(new IpcRequest { Command = IpcCommand.RemoveShare, ShareName = "test_share_v2" });
                Assert.IsTrue(removeResp.Success);
                Assert.AreEqual(0, removeResp.Snapshot!.Config.Shares.Count);

                // 6. 验证已持久化到磁盘
                var loaded = ConfigManager.Load(configPath);
                Assert.AreEqual(0, loaded.Shares.Count);
                Assert.IsFalse(loaded.EnableNetworkDiscovery);
                Assert.IsTrue(loaded.AutoStart);

                runtime.Shutdown(restoreSystemSmb: false);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
