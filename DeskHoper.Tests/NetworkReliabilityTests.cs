using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Reflection;
using System.Text.Json;
using MonitorSwitch.Models;
using MonitorSwitch.Services;

internal static class NetworkReliabilityTests
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "deskhoper-network-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var partial = Path.Combine(root, "partial");
            using (var context = new FileReceiveContext(new FileOffer([new("test.bin", 10)]), partial))
            {
                context.Write([1, 2, 3]);
                Throws<InvalidDataException>(() => context.Complete(), "提前结束必须失败");
                Check(!File.Exists(Path.Combine(partial, "test.bin")), "残缺文件不能成为正式文件");
            }
            Check(Directory.GetFiles(partial).Length == 0, "失败临时文件必须清理");
            Throws<InvalidDataException>(() => new FileReceiveContext(new FileOffer([new("negative", -1)]), partial), "负长度必须拒绝");
            using (var context = new FileReceiveContext(new FileOffer([new("empty-a", 0), new("data", 2), new("empty-b", 0)]), partial))
            {
                Throws<InvalidDataException>(() => context.Write([1, 2, 3]), "多余数据必须拒绝");
                context.Write([7, 8]);
                var paths = context.Complete();
                Check(paths.Count == 3 && paths.Select(p => new FileInfo(p).Length).SequenceEqual([0L, 2L, 0L]), "零长度文件及混合批次必须完整提交");
            }
            using (var context = new FileReceiveContext(new FileOffer([new("occupied", 1)]), partial))
            {
                context.Write([1]);
                File.WriteAllText(Path.Combine(partial, "occupied"), "existing");
                Throws<IOException>(() => context.Complete(), "改名失败必须向调用方传播");
            }

            using (var context = new FileReceiveContext(new FileOffer([new("Report.txt", 1), new("report.txt", 1), new("Report.txt", 1)]), partial))
            {
                context.Write([1, 2, 3]);
                var paths = context.Complete();
                Check(paths.Select(Path.GetFileName).SequenceEqual(["Report.txt", "report (1).txt", "Report (2).txt"]), "Windows大小写同名文件必须统一按序号预留");
                Check(paths.Select(File.ReadAllBytes).Select(bytes => bytes.Single()).SequenceEqual(new byte[] { 1, 2, 3 }), "同名批次内容不能丢失");
            }

            var settingsA = new PeerSettingsService(Path.Combine(root, "a.json"));
            var settingsB = new PeerSettingsService(Path.Combine(root, "b.json"));
            await settingsA.SaveSettingsAsync(new PeerSettings { Port = 0, LocalName = "A" });
            await settingsB.SaveSettingsAsync(new PeerSettings { Port = 0, LocalName = "B" });
            await using var a = new PeerLink(settingsA, PeerIdentity.CreateEphemeral("network-a"));
            await using var b = new PeerLink(settingsB, PeerIdentity.CreateEphemeral("network-b"));
            a.ApplyReceiveDirectory(Path.Combine(root, "receive-a"));
            b.ApplyReceiveDirectory(Path.Combine(root, "receive-b"));
            await a.StartAsync();
            a.ApplyReceiveDirectory(Path.Combine(root, "receive-a"));
            // TLS身份与应用身份证书不一致必须在接受配对/写pin之前拒绝。
            using (var transport = PeerIdentity.CreateEphemeral("transport-certificate"))
            using (var substituted = PeerIdentity.CreateEphemeral("substituted-certificate"))
            {
                using var fakeClient = new TcpClient();
                await fakeClient.ConnectAsync(IPAddress.Loopback, a.Port);
                using var tls = new SslStream(fakeClient.GetStream(), false, (_, _, _, _) => true);
                await tls.AuthenticateAsClientAsync(ClientOptions(transport));
                Check(PeerLink.MatchesTlsIdentity(tls, ((X509Certificate2)tls.RemoteCertificate!).RawData), "合法mTLS通道必须可匹配证书");
                Check(!PeerLink.MatchesTlsIdentity(tls, substituted.CertificateDer), "通道不能匹配另一个应用身份证书");
                Check((await FrameCodec.ReadAsync(tls, default))?.Type == FrameType.Identity, "应收到服务端身份");
                await FrameCodec.WriteAsync(tls, FrameType.Identity, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    name = "substitute", certificate = Convert.ToBase64String(substituted.CertificateDer),
                    nonce = Convert.ToBase64String(new byte[32]), fileProtocol = 3, securityProtocol = 1
                }), default);
                var rejected = await FrameCodec.ReadAsync(tls, default);
                Check(rejected?.Type == FrameType.Rejected && System.Text.Encoding.UTF8.GetString(rejected.Value.Payload).Contains("TLS"), "证书替换必须明确拒绝");
            }
            await UntilAsync(() => !a.IsConnected && a.LastError?.Contains("TLS") == true);
            Check((await settingsA.LoadAsync()).PinnedPeers.Count == 0, "不匹配的证书不能被pin");
            await Task.Delay(100);
            // 已有TLS但缺少新版应用能力也必须要求升级。
            using (var legacy = PeerIdentity.CreateEphemeral("legacy-client"))
            {
                using var legacyClient = new TcpClient();
                await legacyClient.ConnectAsync(IPAddress.Loopback, a.Port);
                using var tls = new SslStream(legacyClient.GetStream(), false, (_, _, _, _) => true);
                await tls.AuthenticateAsClientAsync(ClientOptions(legacy));
                await FrameCodec.ReadAsync(tls, default);
                await FrameCodec.WriteAsync(tls, FrameType.Identity, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    name = "legacy", certificate = Convert.ToBase64String(legacy.CertificateDer), nonce = Convert.ToBase64String(new byte[32]), fileProtocol = 2
                }), default);
                var rejected = await FrameCodec.ReadAsync(tls, default);
                Check(rejected?.Type == FrameType.Rejected && JsonDocument.Parse(rejected.Value.Payload).RootElement.GetProperty("reason").GetString()!.Contains("升级"), "不安全旧协议必须提示升级");
            }
            await Task.Delay(100);
            var paired = await b.ConnectAsync("127.0.0.1", a.BeginPairing(), a.Port);
            Check(paired, $"回环配对失败 A={a.LastError}; B={b.LastError}; port={a.Port}");
            Check((await settingsB.LoadAsync()).LastPeerPort == a.Port, "必须记住实际目标端口");
            a.OfferHandler = _ => Task.FromResult(true);
            b.OfferHandler = _ => Task.FromResult(true);
            var data = Path.Combine(root, "source.bin");
            var empty = Path.Combine(root, "source-empty");
            await File.WriteAllBytesAsync(data, Enumerable.Range(0, 600000).Select(i => (byte)i).ToArray());
            await File.WriteAllBytesAsync(empty, []);
            var received = new List<IReadOnlyList<string>>();
            a.FilesReceived += paths => { lock (received) received.Add(paths); };
            Check((await Task.WhenAll(b.SendFilesAsync([empty, data]), b.SendFilesAsync([empty]))).All(v => v), "并发调用必须串行完整发送，收到落盘 ACK 才成功");
            await UntilAsync(() => { lock (received) return received.Count == 2; });
            Check(Directory.GetFiles(a.ReceiveDirectory).Length == 3 && !Directory.GetFiles(a.ReceiveDirectory).Any(p => p.EndsWith(".part")), "全部文件必须已提交");
            Check(File.ReadAllBytes(received[0][1]).SequenceEqual(File.ReadAllBytes(data)), "多块文件内容必须一致");
            // 在接收确认界面尝试改写源文件，发送端必须已锁住稳定的源。
            var locked = false;
            a.OfferHandler = _ =>
            {
                try { using var write = new FileStream(data, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
                catch (IOException) { locked = true; }
                return Task.FromResult(true);
            };
            Check(await b.SendFilesAsync([data]) && locked, "发出声明前必须锁定源文件");
            // 慢IO等待超过心跳窗口期间，网络读循环仍须响应文本、输入控制和心跳。
            var diskEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDisk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hookCalls = 0;
            a.BeforeReceiveWriteAsync = async token =>
            {
                if (Interlocked.Increment(ref hookCalls) != 1) return;
                diskEntered.TrySetResult();
                await releaseDisk.Task.WaitAsync(token);
            };
            var textDuringDisk = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var armDuringDisk = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            a.TextReceived += text => textDuringDisk.TrySetResult(text);
            a.InputArmRequested += (_, id) => armDuringDisk.TrySetResult(id);
            var slowSend = b.SendFilesAsync([data]);
            try
            {
                await diskEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(await b.SendTextAsync("disk-still-writing"), "慢盘时应能发送文本");
                Check(await textDuringDisk.Task.WaitAsync(TimeSpan.FromSeconds(2)) == "disk-still-writing", "慢盘不能堵住文本接收");
                Check(await b.SendInputArmAsync(1, "during-disk"), "慢盘时应能发送控制请求");
                Check(await armDuringDisk.Task.WaitAsync(TimeSpan.FromSeconds(2)) == "during-disk", "慢盘不能堵住输入控制接收");
                await Task.Delay(17000);
                Check(a.IsConnected && b.IsConnected && !slowSend.IsCompleted && hookCalls == 1, "慢盘跨过心跳超时仍应连接，发送方应按块等待确认");
            }
            finally { releaseDisk.TrySetResult(); }
            Check(await slowSend.WaitAsync(TimeSpan.FromSeconds(10)), "解除慢盘后必须完成传输");
            a.BeforeReceiveWriteAsync = null;
            // 接收路径被普通文件占用：必须返回失败，不能误报发送成功。
            var blocked = Path.Combine(root, "blocked");
            File.WriteAllText(blocked, "not a directory");
            a.ApplyReceiveDirectory(blocked);
            Check(!await b.SendFilesAsync([data]), "接收落盘失败必须返回 false");
            a.ApplyReceiveDirectory(Path.Combine(root, "receive-a"));
            await UntilAsync(() => a.IsConnected && b.IsConnected, 12000);
            var old = Session(b);
            old.GetType().GetMethod("Close")!.Invoke(old, null);
            await UntilAsync(() => a.IsConnected && b.IsConnected && !ReferenceEquals(Session(b), old), 12000);
            typeof(PeerLink).GetMethod("RetireIfCurrent", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(b, [old]);
            Check(b.IsConnected, "旧会话清理不能清除新会话");
            b.SetAcceptingInput(true);
            await b.DisconnectAsync();
            await Task.Delay(1400);
            Check(!b.IsConnected && !a.IsConnected && !b.AcceptingInput, "主动断开必须暂停重连并清除接管状态");
            Check(await b.ConnectAsync("127.0.0.1", null, a.Port), "再次手动连接须免配对");
            // 即使另一个写入一直持有 gate，排队写也应超时退出并退休旧会话。
            var stalledSession = Session(b);
            var sendGate = (PeerWriteScheduler)typeof(PeerLink).GetField("_sendGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(b)!;
            await sendGate.WaitAsync(FrameType.FileChunk);
            try
            {
                Check(!await b.SendTextAsync("blocked-write").WaitAsync(TimeSpan.FromSeconds(7)), "等待发送 gate 必须有超时");
                Check(((CancellationToken)stalledSession.GetType().GetProperty("CancellationToken")!.GetValue(stalledSession)!).IsCancellationRequested, "写入超时必须关闭所属旧会话");
            }
            finally { sendGate.Release(); }
            await UntilAsync(() => a.IsConnected && b.IsConnected, 12000);
            // 仿真旧版能力字段缺失。文本仍可发送，文件立即拒绝而不等待 90 秒。
            typeof(PeerLink).GetNestedType("PeerSession", BindingFlags.NonPublic)!.GetField("<FileProtocol>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(Session(b), 0);
            Check(!await b.SendFilesAsync([data]) && b.LastError!.Contains("升级"), "旧版对端文件传输必须明确提示升级");
            Check(await b.SendTextAsync("legacy-text"), "旧版连接仍应支持文本");
            await b.DisconnectAsync();
            Check(await b.ConnectAsync("127.0.0.1", null, a.Port), "恶意结束测试重新连接失败");
            // 直接发送错误 TransferId，读循环应拒绝并清理临时文件。
            var session = Session(b);
            var stream = (Stream)session.GetType().GetProperty("Stream")!.GetValue(session)!;
            await FrameCodec.WriteAsync(stream, FrameType.FileHeader, JsonSerializer.SerializeToUtf8Bytes(new { transferId = "correct", files = new[] { new { name = "malformed", size = 100 } } }), default);
            await Task.Delay(150);
            await FrameCodec.WriteAsync(stream, FrameType.FileEnd, JsonSerializer.SerializeToUtf8Bytes(new { transferId = "wrong" }), default);
            await UntilAsync(() => !a.IsConnected, 2000);
            Check(!File.Exists(Path.Combine(a.ReceiveDirectory, "malformed")), "错误结束 ID 不能提交文件");
            await b.DisconnectAsync();
            // 模拟不请求客户端证书的旧版TLS服务，必须明确提示升级，不能降级连接。
            using (var legacyServerIdentity = PeerIdentity.CreateEphemeral("legacy-server"))
            {
                var legacyListener = new TcpListener(IPAddress.Loopback, 0);
                legacyListener.Start();
                try
                {
                    var legacyServer = Task.Run(async () =>
                    {
                        using var client = await legacyListener.AcceptTcpClientAsync();
                        using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = legacyServerIdentity.Certificate, ClientCertificateRequired = false });
                        try { await FrameCodec.ReadAsync(tls, default); } catch (IOException) { }
                    });
                    Check(!await b.ConnectAsync("127.0.0.1", null, ((IPEndPoint)legacyListener.LocalEndpoint).Port) && b.LastError!.Contains("升级"), "不提供mTLS的旧服务必须明确要求升级");
                    await legacyServer.WaitAsync(TimeSpan.FromSeconds(3));
                }
                finally { legacyListener.Stop(); }
            }
            // 只有TCP连接而无TLS响应的对端：主动断开应立刻取消连接尝试。
            var stalledListener = new TcpListener(IPAddress.Loopback, 0);
            stalledListener.Start();
            try
            {
                var accepted = stalledListener.AcceptTcpClientAsync();
                var connect = b.ConnectAsync("127.0.0.1", null, ((IPEndPoint)stalledListener.LocalEndpoint).Port);
                using var stalledClient = await accepted.WaitAsync(TimeSpan.FromSeconds(2));
                await b.DisconnectAsync();
                Check(!await connect.WaitAsync(TimeSpan.FromSeconds(2)) && !b.IsConnected && b.State == PeerLinkState.Unpaired, "主动断开必须取消TLS握手且不能迟到进入已连接");
            }
            finally { stalledListener.Stop(); }
            await UntilAsync(() => !Directory.GetFiles(a.ReceiveDirectory).Any(path => path.EndsWith(".part")));
            Console.WriteLine("Network reliability tests passed (isolated loopback, ephemeral identities).");
        }
        finally { Directory.Delete(root, true); }
    }
    private static SslClientAuthenticationOptions ClientOptions(PeerIdentity identity) => new()
    {
        TargetHost = "localhost", ClientCertificates = new X509CertificateCollection { identity.Certificate },
        LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate
    };
    private static object Session(PeerLink link) => typeof(PeerLink).GetField("_session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(link)!;
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Throws<T>(Action action, string message) where T : Exception { try { action(); } catch (T) { return; } throw new InvalidOperationException(message); }
    private static async Task UntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate()) { if (DateTime.UtcNow >= end) throw new TimeoutException("等待网络状态超时"); await Task.Delay(30); }
    }
}
