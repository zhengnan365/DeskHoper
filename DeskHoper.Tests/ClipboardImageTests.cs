using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using MonitorSwitch.Models;
using MonitorSwitch.Services;

internal static class ClipboardImageTests
{
    public static async Task RunAsync()
    {
        CheckPolicy();
        await CheckFrameCodecAsync();
        await CheckCoordinatorAsync();
        await CheckPeerLinkLoopbackAsync();
        Console.WriteLine("Clipboard image policy, coordinator and TLS loopback tests passed.");
    }

    private static void CheckPolicy()
    {
        var signature = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Check(ClipboardImagePolicy.MaxImageBytes == 8 * 1024 * 1024, "图片上限必须是 8 MiB");
        Check(ClipboardImagePolicy.IsValidPng(signature), "完整的 PNG 签名应判为合法");
        Check(!ClipboardImagePolicy.IsValidPng(null) && !ClipboardImagePolicy.IsValidPng([]), "空数据不是合法 PNG");
        Check(!ClipboardImagePolicy.IsValidPng(signature[..7]), "截断的 PNG 签名必须拒绝");
        Check(!ClipboardImagePolicy.IsValidPng(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x00 }), "错误的 PNG 签名必须拒绝");
        Check(!ClipboardImagePolicy.IsValidPng(new byte[64]), "全零坏数据必须拒绝");
        Check(ClipboardImagePolicy.IsValidPng(MakePng(8, 0)), "仅含签名的边界数据按签名校验通过");
        Check(ClipboardImagePolicy.IsWithinLimit(ClipboardImagePolicy.MaxImageBytes), "8 MiB 边界必须允许");
        Check(ClipboardImagePolicy.IsWithinLimit(MakePng(ClipboardImagePolicy.MaxImageBytes, 1)), "8 MiB 数组必须允许");
        Check(!ClipboardImagePolicy.IsWithinLimit(ClipboardImagePolicy.MaxImageBytes + 1), "超过 8 MiB 必须拒绝");
        Check(!ClipboardImagePolicy.IsWithinLimit(-1) && !ClipboardImagePolicy.IsWithinLimit((byte[]?)null), "非法长度必须拒绝");
        Check(ClipboardImagePolicy.CanSend(MakePng(ClipboardImagePolicy.MaxImageBytes, 2)), "8 MiB 合法 PNG 可发送");
        Check(!ClipboardImagePolicy.CanSend(MakePng(ClipboardImagePolicy.MaxImageBytes + 1, 2)), "超限 PNG 不可发送");
        Check(!ClipboardImagePolicy.CanSend(new byte[64]), "非 PNG 不可发送");
        Check(ClipboardImagePolicy.HasImageChanged(MakePng(32, 1), null), "首次图片算变化");
        Check(!ClipboardImagePolicy.HasImageChanged(MakePng(32, 1), MakePng(32, 1)), "相同图片不算变化（防回声）");
        Check(ClipboardImagePolicy.HasImageChanged(MakePng(32, 2), MakePng(32, 1)), "不同图片算变化");
        Check(!ClipboardImagePolicy.HasImageChanged([], null), "空图片不算变化");
    }

    private static async Task CheckFrameCodecAsync()
    {
        Check(FrameCodec.MaxPayloadBytes >= ClipboardImagePolicy.MaxImageBytes, "帧上限必须容纳 8 MiB 图片");
        Check((byte)FrameType.ClipboardImage == 30, "剪贴板图片帧类型必须为 30");
        var payload = MakePng(65536 + 17, 5);
        using var stream = new MemoryStream();
        await FrameCodec.WriteAsync(stream, FrameType.ClipboardImage, payload, default);
        stream.Position = 0;
        var frame = await FrameCodec.ReadAsync(stream, default);
        Check(frame is { Type: FrameType.ClipboardImage } && ClipboardImagePolicy.BytesEqual(frame.Value.Payload, payload), "图片帧必须原样往返");
        // 超过协议上限的长度头必须被拒绝。
        var header = new byte[5];
        header[0] = (byte)FrameType.ClipboardImage;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), FrameCodec.MaxPayloadBytes + 1);
        using var oversize = new MemoryStream();
        oversize.Write(header);
        oversize.Position = 0;
        var rejected = false;
        try { await FrameCodec.ReadAsync(oversize, default); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "超过 MaxPayloadBytes 的帧长度必须抛出 InvalidDataException");
        // 头部被截断的帧仍返回 null，不破坏既有文件分块测试依赖的行为。
        using var truncated = new MemoryStream([(byte)FrameType.ClipboardImage, 0, 0]);
        Check(await FrameCodec.ReadAsync(truncated, default) is null, "截断的图片帧头必须返回 null");
    }

    private static async Task CheckCoordinatorAsync()
    {
        var fake = new FakeClipboard();
        var coordinator = fake.Create();

        await coordinator.ReadLocalAsync(true);
        fake.SetText("hello");
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalTexts.SequenceEqual(["hello"]) && fake.LocalImages.Count == 0, "本地文本变化必须发送文本");

        var png1 = MakePng(128, 11);
        // 剪贴板同时提供文字和图片时，图片优先，不能同时发文字。
        fake.SetImage(png1, text: "html alt");
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalImages.Count == 1 && ClipboardImagePolicy.BytesEqual(fake.LocalImages[0], png1), "本地图片必须发送");
        Check(fake.LocalTexts.Count == 1, "同时含文字和图片时不得再发文字");

        // 图片 -> 文本 : 之前发过的同一段文字必须重新视为变化。
        fake.SetText("hello");
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalTexts.Count == 2 && fake.LocalTexts[^1] == "hello", "图片切回文本后，旧文本基线必须已清除");

        // 文本 -> 图片 : 之前发过的同一张图片必须重新视为变化。
        fake.SetImage(png1.ToArray());
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalImages.Count == 2, "文本切回图片后，旧图片基线必须已清除");

        // 再次复制同一张图片但序号变化，按内容判断没有变化，不重复发送。
        fake.SetImage(png1.ToArray());
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalImages.Count == 2, "相同图片副本不得重复发送");

        // 远端图片写入后，本机剪贴板通知必须被抑制；即使重新编码后字节不同也不能回声。
        var remote = MakePng(512, 21);
        await coordinator.ApplyRemoteImageAsync(remote);
        Check(fake.ImageWrites.Count == 1 && ClipboardImagePolicy.BytesEqual(fake.ImageWrites[0], remote), "远端图片必须写入剪贴板");
        Check(fake.Image is not null && ClipboardImagePolicy.BytesEqual(fake.Image, remote) && fake.Text is null, "远端图片写入后剪贴板应为图片");
        Check(fake.Rejections.Count == 0, "合法远端图片不得报错");
        var reencoded = MakePng(512, 21);
        reencoded[^1] ^= 0xFF;
        fake.Image = reencoded; // 模拟 WPF 解码再编码的字节差异，序号仍是远端写入后的值。
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalImages.Count == 2, "远端图片带来的剪贴板通知不得回声发送");
        fake.SetImage(reencoded.ToArray());
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalImages.Count == 2, "回声后基线应对齐为实际读到的图片");

        var localNext = MakePng(256, 22);
        fake.SetImage(localNext);
        await coordinator.ReadLocalAsync(false);
        Check(fake.LocalImages.Count == 3 && ClipboardImagePolicy.BytesEqual(fake.LocalImages[^1], localNext), "远端图片之后的本地新图片必须发送");

        // 远端图片写入成功后，再收到同一张远端图片的畸形/非法数据不会写入。
        await coordinator.ApplyRemoteImageAsync(new byte[32]);
        Check(fake.ImageWrites.Count == 1, "非法远端图片不得写入剪贴板");

        // 忙时重试期间出现本地新图片：本地优先，丢弃远端重试。
        var pendingRemote = MakePng(160, 31);
        fake.WritesFail = true;
        var stale = coordinator.ApplyRemoteImageAsync(pendingRemote);
        Check(!stale.IsCompleted && fake.Waits.Count == 1, "剪贴板占用时图片写入必须异步重试");
        var localDuringRetry = MakePng(170, 32);
        fake.SetImage(localDuringRetry);
        fake.WritesFail = false;
        fake.ReleaseOneWait();
        await stale;
        Check(ClipboardImagePolicy.BytesEqual(fake.Image, localDuringRetry) && fake.ImageWrites.Count == 1, "重试期间本地新图片优先，不得被远端覆盖");
        Check(fake.LocalImages.Count == 4 && ClipboardImagePolicy.BytesEqual(fake.LocalImages[^1], localDuringRetry), "本地新图片仍要通知发送");

        // 新的远端图片取代还在重试的旧远端图片。
        fake.WritesFail = true;
        var obsolete = coordinator.ApplyRemoteImageAsync(MakePng(100, 41));
        fake.WritesFail = false;
        var latest = MakePng(100, 42);
        await coordinator.ApplyRemoteImageAsync(latest);
        fake.ReleaseOneWait();
        await obsolete;
        Check(fake.ImageWrites.Count == 2 && ClipboardImagePolicy.BytesEqual(fake.ImageWrites[^1], latest) && ClipboardImagePolicy.BytesEqual(fake.Image!, latest), "新的远端图片必须取代待重试的旧图片");

        // 断开连接取消旧会话重试，之后新会话仍可写入。
        fake.WritesFail = true;
        var oldSession = coordinator.ApplyRemoteImageAsync(MakePng(100, 51));
        coordinator.CancelPendingOperations();
        fake.WritesFail = false;
        fake.ReleaseOneWait();
        await oldSession;
        Check(fake.ImageWrites.Count == 2, "断开连接必须取消旧会话图片重试且不修改剪贴板");
        var newSession = MakePng(100, 52);
        await coordinator.ApplyRemoteImageAsync(newSession);
        Check(fake.ImageWrites.Count == 3 && ClipboardImagePolicy.BytesEqual(fake.Image!, newSession), "新会话必须能在旧重试失效后写入图片");

        // 释放取消待处理图片重试。
        fake.WritesFail = true;
        var afterDispose = coordinator.ApplyRemoteImageAsync(MakePng(100, 61));
        coordinator.Dispose();
        fake.WritesFail = false;
        fake.ReleaseOneWait();
        await afterDispose;
        Check(fake.ImageWrites.Count == 3, "Dispose 必须取消待处理图片重试");

        // 超限提示与边界。单独建一个协调器，避免受前面基线影响。
        var sized = new FakeClipboard();
        using var sizeCoordinator = sized.Create();
        await sizeCoordinator.ReadLocalAsync(true);
        var exactLimit = MakePng(ClipboardImagePolicy.MaxImageBytes, 71);
        sized.SetImage(exactLimit);
        await sizeCoordinator.ReadLocalAsync(false);
        Check(sized.LocalImages.Count == 1 && ClipboardImagePolicy.BytesEqual(sized.LocalImages[0], exactLimit), "刚好 8 MiB 的图片必须允许同步");
        sized.LocalImages.Clear();
        var oversized = MakePng(ClipboardImagePolicy.MaxImageBytes + 1, 72);
        sized.SetImage(oversized);
        await sizeCoordinator.ReadLocalAsync(false);
        Check(sized.LocalImages.Count == 0, "超过 8 MiB 的图片不得发送");
        Check(sized.Rejections.Count == 1 && sized.Rejections[0] == "剪贴板图片超过 8 MB，没有同步。", $"超限提示文案必须准确（实际：{string.Join(" | ", sized.Rejections)}）");
        var oversizedRemote = MakePng(ClipboardImagePolicy.MaxImageBytes + 1, 73);
        await sizeCoordinator.ApplyRemoteImageAsync(oversizedRemote);
        Check(sized.ImageWrites.Count == 0 && sized.Rejections.Count == 2 && sized.Rejections[^1] == "剪贴板图片超过 8 MB，没有同步。", "超限远端图片不得写入并给出同一提示");
    }

    private static async Task CheckPeerLinkLoopbackAsync()
    {
        var root = Directory.CreateTempSubdirectory("deskhoper-image-");
        try
        {
            var receiverSettings = new PeerSettingsService(Path.Combine(root.FullName, "receiver.json"));
            var senderSettings = new PeerSettingsService(Path.Combine(root.FullName, "sender.json"));
            await receiverSettings.SaveSettingsAsync(new PeerSettings { Port = 0, AutoReconnect = false });
            await senderSettings.SaveSettingsAsync(new PeerSettings { Port = 0, AutoReconnect = false });
            await using var receiver = new PeerLink(receiverSettings, PeerIdentity.CreateEphemeral("image-receiver"));
            await using var sender = new PeerLink(senderSettings, PeerIdentity.CreateEphemeral("image-sender"));
            await receiver.StartAsync();
            Check(await sender.ConnectAsync("127.0.0.1", receiver.BeginPairing(), receiver.Port), $"回环配对失败：{sender.LastError} / {receiver.LastError}");
            Check(receiver.SupportsClipboardImage && sender.SupportsClipboardImage, "新版双方应协商支持图片剪贴板");

            var received = new ConcurrentQueue<byte[]>();
            var signal = new SemaphoreSlim(0);
            receiver.ClipboardImageReceived += png => { received.Enqueue(png); signal.Release(); };
            async Task<byte[]> NextAsync(TimeSpan timeout)
            {
                Check(await signal.WaitAsync(timeout), "等待对端图片超时");
                Check(received.TryDequeue(out var png), "图片队列为空");
                return png!;
            }

            var images = new[] { MakePng(256, 81), MakePng(4096, 82), MakePng(128 * 1024, 83) };
            foreach (var image in images)
            {
                Check(await sender.SendClipboardImageAsync(image), $"顺序发送图片失败：{sender.LastError}");
                var got = await NextAsync(TimeSpan.FromSeconds(5));
                Check(ClipboardImagePolicy.BytesEqual(got, image), "顺序图片内容必须逐字节一致");
            }

            // 上限大小的大图必须能跨 TLS 帧完整到达。
            var large = MakePng(ClipboardImagePolicy.MaxImageBytes, 84);
            Check(await sender.SendClipboardImageAsync(large), $"8 MiB 图片发送失败：{sender.LastError}");
            var gotLarge = await NextAsync(TimeSpan.FromSeconds(15));
            Check(ClipboardImagePolicy.BytesEqual(gotLarge, large), "8 MiB 图片必须完整到达");

            // 超限和坏数据在发送端直接失败，连接保持可用。
            var tooLarge = MakePng(ClipboardImagePolicy.MaxImageBytes + 1, 85);
            Check(!await sender.SendClipboardImageAsync(tooLarge), "超过上限的图片必须发送失败");
            Check(sender.LastError == ClipboardImagePolicy.TooLargeMessage, $"超限发送的 LastError 应给出提示（实际：{sender.LastError ?? "无"}）");
            Check(!await sender.SendClipboardImageAsync(new byte[64]), "非 PNG 图片必须发送失败");
            Check(sender.LastError!.Contains("无效"), "坏 PNG 发送失败应设置 LastError");
            Check(sender.IsConnected && receiver.IsConnected, "发送端校验失败不能断开连接");
            var afterReject = MakePng(300, 86);
            Check(await sender.SendClipboardImageAsync(afterReject), "校验失败后连接必须仍可发送图片");
            Check(ClipboardImagePolicy.BytesEqual(await NextAsync(TimeSpan.FromSeconds(5)), afterReject), "校验失败后的下一张图片必须到达");

            // 绕过发送端校验，直接往链路上注入坏图片帧与空帧：接收端必须忽略且不断开连接。
            var session = typeof(PeerLink).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
            var stream = (Stream)session.GetType().GetProperty("Stream")!.GetValue(session)!;
            await FrameCodec.WriteAsync(stream, FrameType.ClipboardImage, [1, 2, 3], CancellationToken.None);
            await FrameCodec.WriteAsync(stream, FrameType.ClipboardImage, [], CancellationToken.None);
            var afterBadFrames = MakePng(400, 87);
            Check(await sender.SendClipboardImageAsync(afterBadFrames), "注入坏帧后发送端应仍可发送");
            Check(ClipboardImagePolicy.BytesEqual(await NextAsync(TimeSpan.FromSeconds(5)), afterBadFrames), "坏图片帧之后的合法图片仍必须到达");
            Check(sender.IsConnected && receiver.IsConnected, "单张坏图片帧不能让整个 TLS 连接崩溃");

            // 发送端未连接时返回 false。
            await sender.DisconnectAsync();
            Check(!await sender.SendClipboardImageAsync(MakePng(64, 88)), "未连接时发送图片必须返回 false");
        }
        finally { root.Delete(recursive: true); }
    }

    private static byte[] MakePng(int length, byte marker)
    {
        var data = new byte[length];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(data, 0);
        if (length > 8) data[8] = marker;
        if (length > 9) data[^1] = marker;
        return data;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeClipboard
    {
        public string? Text;
        public byte[]? Image;
        public uint Sequence = 1;
        public bool WritesFail;
        public readonly List<byte[]> ImageWrites = [];
        public readonly List<string> LocalTexts = [];
        public readonly List<byte[]> LocalImages = [];
        public readonly List<string> Rejections = [];
        public readonly Queue<TaskCompletionSource> Waits = new();

        public void SetText(string? text) { Text = text; Image = null; Sequence++; }
        public void SetImage(byte[]? image, string? text = null) { Text = text; Image = image; Sequence++; }
        public void ReleaseOneWait() => Waits.Dequeue().SetResult();

        public ClipboardCoordinator Create()
        {
            var coordinator = new ClipboardCoordinator(Read, () => Sequence,
                value =>
                {
                    EnsureWritable();
                    Text = value; Image = null; Sequence++;
                },
                _ =>
                {
                    EnsureWritable();
                    Text = null; Image = null; Sequence++;
                },
                Delay,
                png =>
                {
                    EnsureWritable();
                    Text = null; Image = png.ToArray(); Sequence++;
                    ImageWrites.Add(png.ToArray());
                });
            coordinator.LocalTextChanged += text => LocalTexts.Add(text);
            coordinator.LocalImageChanged += png => LocalImages.Add(png.ToArray());
            coordinator.Rejected += message => Rejections.Add(message);
            return coordinator;
        }

        private ClipboardRead Read() => new(true, Text, Image);
        private void EnsureWritable() { if (WritesFail) throw new InvalidOperationException("busy"); }
        private Task Delay(CancellationToken token)
        {
            var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Waits.Enqueue(wait);
            return wait.Task.WaitAsync(token);
        }
    }
}
