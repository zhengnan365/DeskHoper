using MonitorSwitch.Native;
using MonitorSwitch.Services;

internal static class InputSnapshotTests
{
    public static async Task RunAsync()
    {
        ProtectPhysicalInput();
        RetryMissingReleases();
        await ForwardInOrderAsync();
        await SendIdleSnapshotsAsync();
        Console.WriteLine("Input snapshot tests passed (fake hooks and injection).");
    }

    private static void ProtectPhysicalInput()
    {
        var sent = new List<UserInput.InputEvent>();
        var physical = new HashSet<int> { 65, 1 };
        var owner = new InputOwnership(input => { sent.Add(input); return true; }, (vk, _) => physical.Contains(vk));
        owner.Apply(new KeyboardInput(true, false, 65, 30));
        owner.Apply(new KeyboardInput(true, false, 66, 48));
        owner.Apply(new MouseInput(0, 0, UserInput.MouseEventfLeftDown | UserInput.MouseEventfRightDown, 0));
        Check(sent.Count == 2 && sent[0].keyVk == 66 && sent[1].mouseFlags == UserInput.MouseEventfRightDown,
            "Preexisting local keys and buttons must bypass injection");

        physical.UnionWith([66, 2]);
        Check(owner.Reconcile(new InputSnapshot([67], 4)), "Physical input takes over remote ownership");
        physical.Clear();
        owner.ReleaseAll();
        Check(sent.Count == 2, "Snapshots must neither release physical input nor acquire new keys or buttons");
    }

    private static void RetryMissingReleases()
    {
        var sent = new List<UserInput.InputEvent>();
        var fail = false;
        var owner = new InputOwnership(input =>
        {
            if (fail && (input.type == UserInput.InputKeyboard || input.mouseFlags == UserInput.MouseEventfMiddleUp))
                return false;
            sent.Add(input);
            return true;
        }, (_, _) => false);
        owner.Apply(new KeyboardInput(true, true, 0xA3, 0x1D));
        owner.Apply(new KeyboardInput(true, false, 65, 30));
        owner.Apply(new MouseInput(0, 0, UserInput.MouseEventfLeftDown | UserInput.MouseEventfRightDown | UserInput.MouseEventfMiddleDown, 0));
        sent.Clear();

        var held = new InputSnapshot([65], 2);
        fail = true;
        Check(!owner.Reconcile(held) && sent.Count == 1 && sent[0].mouseFlags == UserInput.MouseEventfLeftUp,
            "A failed release must not block other missing releases");
        fail = false;
        Check(owner.Reconcile(held) && owner.Reconcile(held) && sent.Count == 3,
            "Only failed releases are retried on consecutive snapshots");
        Check(sent[1].keyVk == 0xA3 && sent[1].keyScan == 0x1D && sent[1].keyFlags == (UserInput.KeyboardEventfExtendedKey | 2u)
            && sent[2].mouseFlags == UserInput.MouseEventfMiddleUp, "Retry preserves the original key metadata and button");
        Check(owner.Reconcile(new InputSnapshot([], 0)) && sent.Count == 5 && sent[3].keyVk == 65
            && sent[4].mouseFlags == UserInput.MouseEventfRightUp, "Only the retained inputs remain for an empty snapshot");
    }

    private static async Task ForwardInOrderAsync()
    {
        var frames = new List<object>();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = new KeyboardInput(true, false, 65, 30);
        var move = new MouseInput(1, -2, UserInput.MouseEventfMove, 0);
        var left = new MouseInput(0, 0, UserInput.MouseEventfLeftDown, 0);
        var middle = new MouseInput(0, 0, UserInput.MouseEventfMiddleDown, 0);
        InputForwarder sender = null!;
        void MessageLoop()
        {
            sender.TryForward(a);
            sender.TryForward(move);
            sender.TryForward(move);
            sender.TryForward(left);
            sender.TryForward(middle);
            sender.QueueSnapshot();
            sender.TryForward(a with { IsDown = false });
            sender.TryForward(left with { EventFlags = UserInput.MouseEventfLeftUp });
            sender.QueueSnapshot();
        }

        async Task SendKeyAsync(KeyboardInput key)
        {
            sending.TrySetResult();
            await resume.Task;
            frames.Add(key);
        }

        sender = new InputForwarder(SendKeyAsync,
            mouse => { frames.Add(mouse); return Task.CompletedTask; },
            () => { }, () => true, () => true, new(() => { }, MessageLoop, () => queued.SetResult()))
        {
            SendSnapshotAsync = snapshot => { frames.Add(snapshot); return Task.CompletedTask; }
        };
        using (sender)
        {
            await sender.StartAsync();
            try
            {
                await Task.WhenAll(queued.Task, sending.Task).WaitAsync(TimeSpan.FromSeconds(3));
                Check(frames.Count == 0, "Hook cleanup can finish while all sends wait for the first key");
            }
            finally { resume.TrySetResult(); }
            await sender.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }
        Check(frames.Count == 10 && frames[0].Equals(a) && frames[1].Equals(new MouseInput(2, -4, UserInput.MouseEventfMove, 0))
            && frames[2].Equals(left) && frames[3].Equals(middle) && frames[4] is InputSnapshot { Keys: [65], Buttons: 5 },
            "A snapshot behind a blocked key must reflect exactly the preceding frames");
        Check(frames[5].Equals(a with { IsDown = false }) && frames[6] is MouseInput { EventFlags: UserInput.MouseEventfLeftUp }
            && frames[7] is InputSnapshot { Keys: [], Buttons: 4 } && frames[8] is MouseInput { EventFlags: UserInput.MouseEventfMiddleUp }
            && frames[9] is InputSnapshot { Keys: [], Buttons: 0 }, "Stop must drain pending input and paired releases before the empty snapshot");
    }

    private static async Task SendIdleSnapshotsAsync()
    {
        using var stopped = new ManualResetEventSlim();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshots = new List<InputSnapshot>();
        using var sender = new InputForwarder(_ => Task.CompletedTask, _ => Task.CompletedTask,
            () => { }, () => true, () => true, new(() => { }, stopped.Wait, () => { }, stopped.Set))
        {
            SendSnapshotAsync = snapshot =>
            {
                snapshots.Add(snapshot);
                if (snapshots.Count == 2) second.SetResult();
                return Task.CompletedTask;
            }
        };
        await sender.StartAsync();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await sender.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Check(snapshots.Count >= 3 && snapshots.All(snapshot => snapshot is { Keys: [], Buttons: 0 }),
            "Idle input still sends periodic empty snapshots and a final empty snapshot");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
