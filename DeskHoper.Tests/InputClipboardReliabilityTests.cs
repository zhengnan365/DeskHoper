using MonitorSwitch.Native;
using MonitorSwitch.Services;

static class InputClipboardReliabilityTests
{
    public static async Task RunAsync()
    {
        var requests = new InputControlRequests();
        var cancelled = requests.Begin();
        requests.Invalidate();
        Check(!requests.TryAccept(cancelled.Id, out _), "A late ACK after release cannot restart input");
        var current = requests.Begin();
        Check(!requests.TryAccept(cancelled.Id, out _) && !requests.TryAccept(null, out _), "Old or uncorrelated ACK cannot authorize the current request");
        Check(requests.TryAccept(current.Id, out var acceptedGeneration) && requests.IsCurrent(acceptedGeneration), "Only the current correlated ACK may start input");
        Check(!requests.TryAccept(current.Id, out _), "Duplicate ACK cannot create a second forwarder");
        requests.Invalidate();
        Check(!requests.IsCurrent(acceptedGeneration), "Mode change/disconnect invalidates an in-progress startup");

        var resources = 0;
        var loops = 0;
        using (var failed = FakeForwarder(new(() => { resources++; throw new InvalidOperationException("fake raw-input registration failure"); },
            () => loops++, () => resources--)))
        {
            var result = await failed.StartAsync();
            await failed.Completion;
            Check(!result.Success && result.Error!.Contains("fake raw-input") && resources == 0 && loops == 0 && !failed.IsRunning,
                "Startup failure rolls back partial resources and never enters the blocking input loop");
        }
        using (var stopped = new ManualResetEventSlim())
        using (var working = FakeForwarder(new(() => resources++, () => stopped.Wait(), () => resources--, stopped.Set)))
        {
            var result = await working.StartAsync();
            Check(result.Success && working.IsRunning && resources == 1, "Readiness is reported only after initialization succeeds");
            await working.StopAsync();
            Check(!working.IsRunning && resources == 0, "Stop waits for hook cleanup");
        }
        var initializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var finishInitialization = new ManualResetEventSlim())
        using (var cancelledStartup = FakeForwarder(new(() => { resources++; initializing.SetResult(); finishInitialization.Wait(); },
            () => loops++, () => resources--)))
        {
            var ready = cancelledStartup.StartAsync();
            await initializing.Task;
            cancelledStartup.Dispose();
            finishInitialization.Set();
            var result = await ready;
            await cancelledStartup.Completion;
            Check(!result.Success && !cancelledStartup.IsRunning && loops == 0 && resources == 0,
                "Release racing initialization cannot arm the input hook and still cleans resources");
        }
        using (var brokenLoop = FakeForwarder(new(() => resources++, () => throw new InvalidOperationException("fake message-loop failure"), () => resources--)))
        {
            await brokenLoop.StartAsync();
            await brokenLoop.Completion;
            Check(!brokenLoop.IsRunning && resources == 0 && brokenLoop.FailureReason == "fake message-loop failure",
                "Message-loop exceptions are contained and clean up hooks");
        }

        var sent = new List<UserInput.InputEvent>();
        var physical = new HashSet<int>();
        var succeeds = true;
        var owner = new InputOwnership(input => { if (!succeeds) return false; sent.Add(input); return true; }, (key, _) => physical.Contains(key));
        var a = new KeyboardInput(true, false, 65, 30);
        owner.Apply(a);
        owner.ReleaseAll();
        Check(sent.Count == 2 && (sent[1].keyFlags & 2) != 0, "Owned key must receive paired up");
        owner.ReleaseAll();
        Check(sent.Count == 2, "Release must be idempotent");
        physical.Add(65);
        owner.Apply(a);
        owner.Apply(a with { IsDown = false });
        owner.ReleaseAll();
        Check(sent.Count == 2, "A preexisting local key must not be injected or released");
        physical.Clear();
        succeeds = false;
        owner.Apply(a);
        succeeds = true;
        owner.ReleaseAll();
        Check(sent.Count == 2, "Failed down injection does not create ownership");
        owner.Apply(a);
        physical.Add(65);
        owner.ReleaseAll();
        Check(sent.Count == 3, "A physical key pressed during remote ownership must remain down");
        physical.Clear();
        owner.Apply(a);
        succeeds = false;
        owner.ReleaseAll();
        succeeds = true;
        owner.ReleaseAll();
        Check(sent.Count == 5, "Failed release keeps ownership for retry");
        owner.Apply(new MouseInput(0, 0, UserInput.MouseEventfLeftDown, 0));
        owner.ReleaseAll();
        Check(sent[^1].mouseFlags == UserInput.MouseEventfLeftUp, "Mouse down must receive paired up");
        Check(InputForwarder.IsInjectedKeyboard(0x10) && !InputForwarder.IsInjectedKeyboard(1), "Injected keyboard must bypass forwarding");

        string? text = "baseline";
        uint sequence = 1;
        var readsFail = false;
        var writesFail = false;
        var writes = new List<string>();
        var local = new List<string>();
        var waits = new Queue<TaskCompletionSource>();
        Task Delay(CancellationToken token)
        {
            var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Enqueue(wait);
            return wait.Task.WaitAsync(token);
        }
        using var clipboard = new ClipboardCoordinator(() => new(!readsFail, readsFail ? null : text), () => sequence,
            value => { if (writesFail) throw new InvalidOperationException("busy"); text = value; sequence++; writes.Add(value); },
            _ => { text = null; sequence++; }, Delay);
        clipboard.LocalTextChanged += local.Add;
        await clipboard.ReadLocalAsync(true);
        readsFail = true;
        var readRetry = clipboard.ReadLocalAsync(false);
        Check(!readRetry.IsCompleted && waits.Count == 1, "Busy clipboard read yields asynchronously");
        readsFail = false; text = "local copy"; sequence++;
        waits.Dequeue().SetResult();
        await readRetry;
        Check(local.SequenceEqual(["local copy"]), "Read failure gets a delayed reread");
        await clipboard.ApplyRemoteTextAsync("remote");
        await clipboard.ReadLocalAsync(false);
        Check(local.Count == 1, "Remote write must not echo");
        text = null; sequence++;
        await clipboard.ReadLocalAsync(false);
        text = "remote"; sequence++;
        await clipboard.ReadLocalAsync(false);
        Check(local.Count == 2, "Successful empty clipboard clears old baseline");

        writesFail = true;
        var staleRemote = clipboard.ApplyRemoteTextAsync("stale remote");
        Check(!staleRemote.IsCompleted, "Busy clipboard write must yield");
        text = "new local"; sequence++;
        writesFail = false;
        waits.Dequeue().SetResult();
        await staleRemote;
        Check(text == "new local" && local[^1] == "new local" && !writes.Contains("stale remote"), "New local copy wins over a remote retry");

        writesFail = true;
        var superseded = clipboard.ApplyRemoteTextAsync("obsolete");
        writesFail = false;
        await clipboard.ApplyRemoteTextAsync("latest");
        waits.Dequeue().SetResult();
        await superseded;
        Check(text == "latest" && !writes.Contains("obsolete"), "New remote content supersedes the pending write");

        writesFail = true;
        var disconnectedWrite = clipboard.ApplyRemoteTextAsync("old session");
        clipboard.CancelPendingOperations();
        writesFail = false;
        waits.Dequeue().SetResult();
        await disconnectedWrite;
        Check(text == "latest" && !writes.Contains("old session"), "Disconnect cancels the old session retry without changing the clipboard");
        await clipboard.ApplyRemoteTextAsync("new session");
        Check(text == "new session", "A new session can write after old retries have been invalidated");

        writesFail = true;
        var disposing = clipboard.ApplyRemoteTextAsync("after disposal");
        clipboard.Dispose();
        await disposing;
        Check(!writes.Contains("after disposal"), "Disposal cancels pending retries");
        Console.WriteLine("Input ownership and clipboard retry tests passed (fake input and clipboard only).");
    }

    private static InputForwarder FakeForwarder(InputHookCallbacks hooks) => new(_ => Task.CompletedTask, _ => Task.CompletedTask,
        () => { }, () => true, () => true, hooks);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
