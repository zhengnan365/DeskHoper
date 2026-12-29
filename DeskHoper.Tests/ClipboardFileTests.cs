using System.Collections.Concurrent;
using System.Text.Json;
using MonitorSwitch.Models;
using MonitorSwitch.Services;

internal static class ClipboardFileTests
{
    public static async Task RunAsync()
    {
        // 协议字段与旧 JSON 兼容：缺省 Clipboard=false，FileOffer 默认 FromClipboard=false。
        var legacyOffer = new FileOffer([new FileOfferFile("a.txt", 3)]);
        Check(!legacyOffer.FromClipboard, "旧构造 FileOffer(files) 必须默认 FromClipboard=false");
        var clipboardOffer = new FileOffer([new FileOfferFile("a.txt", 3)], true);
        Check(clipboardOffer.FromClipboard, "FileOffer 必须保留 FromClipboard 标志");
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacyPayload = JsonSerializer.Deserialize<FileOfferPayload>(
            "{\"transferId\":\"t1\",\"files\":[{\"name\":\"a.txt\",\"size\":3}]}", jsonOptions);
        Check(legacyPayload is not null && !legacyPayload.Clipboard && legacyPayload.Files.Single().Name == "a.txt",
            "旧端 JSON 缺少 clipboard 字段时必须兼容且默认为 false");
        var clipboardPayload = JsonSerializer.Deserialize<FileOfferPayload>(
            "{\"transferId\":\"t2\",\"files\":[{\"name\":\"b.txt\",\"size\":4}],\"clipboard\":true}", jsonOptions);
        Check(clipboardPayload is not null && clipboardPayload.Clipboard, "新端 JSON 的 clipboard=true 必须能读回");

        // 签名/变化判断：忽略顺序、重复、大小写；空列表不算变化；相同内容不回声。
        var p1 = Path.Combine(Path.GetTempPath(), "deskhoper-clip", "A.txt");
        var p2 = Path.Combine(Path.GetTempPath(), "deskhoper-clip", "B.txt");
        var signature = ClipboardFilePolicy.Signature([p1, p2]);
        Check(signature.Length > 0, "非空文件列表必须产生签名");
        Check(ClipboardFilePolicy.Signature([p2, p1, p1]) == signature, "签名必须忽略顺序与重复");
        Check(ClipboardFilePolicy.Signature([p1.ToUpperInvariant(), p2.ToLowerInvariant()]) == signature, "签名必须忽略大小写差异");
        Check(ClipboardFilePolicy.HasChanged([p1], null), "首次出现的文件列表必须判为变化");
        Check(!ClipboardFilePolicy.HasChanged([p1], ClipboardFilePolicy.Signature([p1])), "相同文件列表必须判为未变化以抑制回声");
        Check(!ClipboardFilePolicy.HasChanged([], null) && !ClipboardFilePolicy.HasChanged(null, signature), "空或缺失文件列表不触发同步");
        Check(ClipboardFilePolicy.HasChanged([p1, p2], ClipboardFilePolicy.Signature([p1])), "新增文件必须判为变化");

        // 候选过滤：只留存在文件，目录单独列出以便提示跳过，缺失/空路径忽略。
        var policyRoot = Directory.CreateTempSubdirectory("deskhoper-fileclip-policy-");
        try
        {
            var realFile = Path.Combine(policyRoot.FullName, "keep.txt");
            var skippedFile = Path.Combine(policyRoot.FullName, "missing.txt");
            var realDir = Path.Combine(policyRoot.FullName, "folder");
            await File.WriteAllTextAsync(realFile, "x");
            Directory.CreateDirectory(realDir);
            var selection = ClipboardFilePolicy.SelectLocalFiles([realFile, realDir, skippedFile, realFile, "", "   "]);
            Check(selection.Files.Count == 1 && selection.Files[0] == Path.GetFullPath(realFile), "只同步存在的文件并去重");
            Check(selection.HasDirectories && selection.Directories.Count == 1 && selection.Directories[0] == Path.GetFullPath(realDir),
                "目录必须从候选文件中分离出来用于提示跳过，不能递归发送");
            var injectedFile = Path.GetFullPath("fake-file");
            var injectedDir = Path.GetFullPath("fake-dir");
            var injected = ClipboardFilePolicy.SelectLocalFiles([injectedFile, injectedDir],
                path => path == injectedFile, path => path == injectedDir);
            Check(injected.Files.SequenceEqual([injectedFile]) && injected.Directories.SequenceEqual([injectedDir]),
                "候选过滤必须可注入存在性判断以便纯逻辑测试");
            var none = ClipboardFilePolicy.SelectLocalFiles([skippedFile]);
            Check(none.Files.Count == 0 && !none.HasDirectories, "全部不存在时必须返回空结果，调用方应忽略");
        }
        finally { policyRoot.Delete(recursive: true); }

        // 设置持久化：默认开启，旧配置缺字段也默认为开启，关闭后能写回并重读。
        var settingsRoot = Directory.CreateTempSubdirectory("deskhoper-fileclip-settings-");
        try
        {
            var settingsPath = Path.Combine(settingsRoot.FullName, "peer.json");
            var service = new PeerSettingsService(settingsPath);
            Check((await service.LoadAsync()).AutoSyncClipboardFiles, "旧配置缺省时必须默认开启文件剪贴板自动同步");
            await service.SaveSettingsAsync(new PeerSettings { AutoSyncClipboardFiles = false });
            Check(!(await service.LoadAsync()).AutoSyncClipboardFiles, "关闭自动同步必须持久化");
            await service.SaveSettingsAsync(new PeerSettings());
            Check((await new PeerSettingsService(settingsPath).LoadAsync()).AutoSyncClipboardFiles, "新配置默认必须开启自动同步");
            await File.WriteAllTextAsync(settingsPath, "{\"localName\":\"legacy\",\"port\":47810,\"autoAcceptFiles\":true}");
            var legacy = await new PeerSettingsService(settingsPath).LoadAsync();
            Check(legacy.AutoAcceptFiles && legacy.AutoSyncClipboardFiles, "旧端 peer.json 缺少 AutoSyncClipboardFiles 时必须兼容为 true");
        }
        finally { settingsRoot.Delete(recursive: true); }

        await CheckCoordinatorFilesAsync();

        // TLS 回环：SendClipboardFilesAsync 必须带 Clipboard=true 到达、落盘且不改旧 SendFilesAsync 的 false 行为。
        var root = Directory.CreateTempSubdirectory("deskhoper-fileclip-loopback-");
        try
        {
            var receiveDir = Path.Combine(root.FullName, "receive");
            var receiverSettings = new PeerSettingsService(Path.Combine(root.FullName, "receiver.json"));
            var senderSettings = new PeerSettingsService(Path.Combine(root.FullName, "sender.json"));
            await receiverSettings.SaveSettingsAsync(new PeerSettings { Port = 0, AutoReconnect = false, ReceiveDirectory = receiveDir });
            await senderSettings.SaveSettingsAsync(new PeerSettings { Port = 0, AutoReconnect = false });
            await using var receiver = new PeerLink(receiverSettings, PeerIdentity.CreateEphemeral("fileclip-receiver"));
            await using var sender = new PeerLink(senderSettings, PeerIdentity.CreateEphemeral("fileclip-sender"));
            await receiver.StartAsync();
            var offers = new ConcurrentQueue<FileOffer>();
            var landed = new ConcurrentQueue<IReadOnlyList<string>>();
            var receivedCount = 0;
            var receivedSignal = new SemaphoreSlim(0);
            receiver.OfferHandler = offer => { offers.Enqueue(offer); return Task.FromResult(true); };
            receiver.FilesReceived += paths => { landed.Enqueue(paths); Interlocked.Increment(ref receivedCount); receivedSignal.Release(); };
            Check(await sender.ConnectAsync("127.0.0.1", receiver.BeginPairing(), receiver.Port), "文件剪贴板回环配对必须成功");

            var normalPath = Path.Combine(root.FullName, "normal.txt");
            var clipPath = Path.Combine(root.FullName, "clip 报告.txt");
            await File.WriteAllTextAsync(normalPath, "normal payload");
            await File.WriteAllTextAsync(clipPath, "clipboard payload 内容");
            Check(await sender.SendFilesAsync([normalPath]), $"拖放/现有 SendFilesAsync 必须保持可用：{sender.LastError}");
            Check(await receivedSignal.WaitAsync(TimeSpan.FromSeconds(10)), "普通文件发送必须落地");
            Check(await sender.SendClipboardFilesAsync([clipPath]), $"SendClipboardFilesAsync 必须发送成功：{sender.LastError}");
            Check(await receivedSignal.WaitAsync(TimeSpan.FromSeconds(10)), "剪贴板文件发送必须落地");
            var allOffers = offers.ToArray();
            var allLanded = landed.ToArray();
            Check(allOffers.Length == 2 && !allOffers[0].FromClipboard, "SendFilesAsync 到达时必须保持 FromClipboard=false");
            Check(allOffers[1].FromClipboard && allOffers[1].Files.Single().Name == "clip 报告.txt", "SendClipboardFilesAsync 到达时必须带 FromClipboard=true 和原文件名");
            Check(allLanded.Length == 2 && File.ReadAllText(allLanded[0][0]) == "normal payload", "普通文件内容必须一致");
            Check(allLanded[1].Count == 1 && File.ReadAllText(allLanded[1][0]) == "clipboard payload 内容", "剪贴板文件内容必须一致");
            Check(allLanded[1][0].StartsWith(Path.GetFullPath(receiveDir), StringComparison.Ordinal), "文件必须落在接收目录");
            Console.WriteLine("Clipboard file protocol, echo policy, settings and TLS loopback tests passed.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckCoordinatorFilesAsync()
    {
        var root = Directory.CreateTempSubdirectory("deskhoper-fileclip-coordinator-");
        try
        {
            var first = Path.Combine(root.FullName, "first.txt");
            var second = Path.Combine(root.FullName, "second.txt");
            await File.WriteAllTextAsync(first, "first");
            await File.WriteAllTextAsync(second, "second");
            var fake = new FakeErrorClipboard();
            using var coordinator = new ClipboardCoordinator(fake.Read, () => fake.Sequence,
                text => { fake.Text = text; fake.Files = []; fake.Sequence++; },
                paths => { fake.Text = null; fake.Files = paths.ToList(); fake.Sequence++; },
                _ => Task.CompletedTask);
            var localFiles = new List<IReadOnlyList<string>>();
            var localTexts = new List<string>();
            coordinator.LocalFilesChanged += paths => localFiles.Add(paths);
            coordinator.LocalTextChanged += text => localTexts.Add(text);

            await coordinator.ReadLocalAsync(true);
            fake.SetFiles([first], "synthesized path text");
            await coordinator.ReadLocalAsync(false);
            Check(localFiles.Count == 1 && localFiles[0].SequenceEqual([first]) && localTexts.Count == 0,
                "复制文件时必须只触发文件同步，不额外发送系统合成的文本");

            await coordinator.ApplyRemoteFilesAsync([second]);
            Check(fake.Files.SequenceEqual([second]), "远端文件列表必须写入本地剪贴板");
            await coordinator.ReadLocalAsync(false);
            Check(localFiles.Count == 1, "远端写入文件后的剪贴板通知不得回声发送");

            fake.SetText("plain text");
            await coordinator.ReadLocalAsync(false);
            Check(localTexts.SequenceEqual(["plain text"]) && localFiles.Count == 1,
                "文件切回文本后必须正常同步文本");

            fake.SetFiles([first], "synthesized path text");
            await coordinator.ReadLocalAsync(false);
            Check(localFiles.Count == 2 && localTexts.Count == 1, "文本切回文件后必须重新触发文件同步");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeErrorClipboard
    {
        public string? Text;
        public IReadOnlyList<string> Files = [];
        public uint Sequence = 1;
        public ClipboardRead Read() => new(true, Text, null, Files);
        public void SetText(string? text) { Text = text; Files = []; Sequence++; }
        public void SetFiles(IReadOnlyList<string> files, string? text = null) { Text = text; Files = files; Sequence++; }
    }
}
