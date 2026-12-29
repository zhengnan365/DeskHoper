using MonitorSwitch.Models;
using MonitorSwitch.Services;

internal static class InputLoopbackTests
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("deskhoper-input-");
        try
        {
            var receiverSettings = new PeerSettingsService(Path.Combine(root.FullName, "receiver.json"));
            var senderSettings = new PeerSettingsService(Path.Combine(root.FullName, "sender.json"));
            await receiverSettings.SaveSettingsAsync(new PeerSettings { Port = 0, AutoReconnect = false });
            await senderSettings.SaveSettingsAsync(new PeerSettings { Port = 0, AutoReconnect = false });
            await using var receiver = new PeerLink(receiverSettings, PeerIdentity.CreateEphemeral("input-receiver"));
            await using var sender = new PeerLink(senderSettings, PeerIdentity.CreateEphemeral("input-sender"));
            await receiver.StartAsync();
            Check(await sender.ConnectAsync("127.0.0.1", receiver.BeginPairing(), receiver.Port), "回环配对失败");
            Check(receiver.SupportsInputSessions && sender.SupportsInputSessions, "新版双方应协商输入会话");

            var id = Guid.NewGuid().ToString("N");
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var deadline = TimeSpan.FromSeconds(4);
            receiver.EdgeRequested += (request, edge, y) =>
            {
                if (request == id && edge == InputEdge.Right && y == 42000) received.TrySetResult();
            };
            sender.InputAcked += (mode, request) =>
            {
                if (request == id && mode == 1) confirmed.TrySetResult();
            };
            var events = new List<MonitorSwitch.Native.UserInput.InputEvent>();
            var ownership = new InputOwnership(e => { events.Add(e); return true; }, (_, _) => false);
            receiver.SessionKeyboardReceived += (request, key) =>
            {
                if (request == id) ownership.Apply(key);
            };
            receiver.InputSnapshotReceived += (request, state) =>
            {
                if (request == id && ownership.Reconcile(state) && state.Keys.Length == 0) reconciled.TrySetResult();
            };
            sender.EdgeReturned += (request, y) =>
            {
                if (request == id && y == 3000) returned.TrySetResult();
            };
            Check(await sender.SendEdgeRequestAsync(id, InputEdge.Right, 42000), "边缘交接请求发送失败");
            await received.Task.WaitAsync(deadline);
            var key = new KeyboardInput(true, false, 65, 30);
            Check(!await sender.SendKeyboardAsync(id, key), "未确认的边缘交接不能转发按键");
            Check(await receiver.SendInputAckAsync(1, id), "交接确认失败");
            await confirmed.Task.WaitAsync(deadline);
            Check(await sender.SendKeyboardAsync(id, key), "按键发送失败");
            Check(await sender.SendInputSnapshotAsync(id, new InputSnapshot([65], 0)), "按下快照发送失败");
            Check(await sender.SendInputSnapshotAsync(id, new InputSnapshot([], 0)), "空快照发送失败");
            await reconciled.Task.WaitAsync(deadline);
            Check(events.Count == 2 && events[0].keyVk == 65 && (events[1].keyFlags & 2) != 0, "空快照应补发一次释放");
            Check(await receiver.SendInputStopAsync(id, 3000), "边缘交回发送失败");
            await returned.Task.WaitAsync(deadline);
            Check(!receiver.AcceptingInput && !await sender.SendKeyboardAsync(id, key), "交回后不得继续使用旧会话");
            Console.WriteLine("Input handoff, reconciliation and return passed (TLS loopback, simulated injection).");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
