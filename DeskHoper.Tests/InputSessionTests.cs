using MonitorSwitch.Services;

internal static class InputSessionTests
{
    private static readonly KeyboardInput Key = new(true, true, 0xA3, 0x1D);
    private static readonly MouseInput Mouse = new(-12, 40, 1, -120);

    public static Task RunAsync()
    {
        var controller = new InputSession(InputSession.Protocol);
        var receiver = new InputSession(InputSession.Protocol);
        Check(receiver.Arm(1, null, false) && receiver.Confirm(1, null, false) && !receiver.AcceptingInput &&
              receiver.ActiveId is null, "旧接口无请求号的信令不得建立正式会话");
        var cancelled = Request(controller, receiver);
        receiver.SetAcceptingInput(true);
        Check(!receiver.AcceptingInput && controller.Data(cancelled, FrameType.Keyboard, InputPayload.Write(Key)) is null,
            "接管确认之前不得收发输入");
        Check(!receiver.Confirm(2, cancelled, false) && !controller.Confirm(1, Guid.NewGuid().ToString("N"), true),
            "模式和请求号必须同时匹配");
        Check(receiver.Receive(controller.Stop(cancelled)!.Value)?.RequestId == cancelled &&
              !receiver.Confirm(1, cancelled, false) && !controller.Confirm(1, cancelled, true), "撤销后的 Ack 不能恢复接管");
        var rejected = Request(controller, receiver);
        Check(receiver.Reject(rejected, false) && controller.Reject(rejected, true) && !controller.Confirm(1, rejected, true),
            "拒绝后的 Ack 不能重新授权");

        var old = Confirm(controller, receiver);
        var lateKey = controller.Data(old, FrameType.Keyboard, InputPayload.Write(Key))!.Value;
        var lateSnapshot = controller.Data(old, FrameType.InputSnapshot, InputPayload.Write(new InputSnapshot([], 0)))!.Value;
        var lateStop = controller.Stop(old)!.Value;
        var current = Confirm(controller, receiver);
        Check(!receiver.Arm(1, old, false) && controller.Stop(old) is null &&
              controller.Data(old, FrameType.Mouse, InputPayload.Write(Mouse)) is null, "旧请求不得再次接管或向新会话写入");
        Check(receiver.Receive(lateKey) is null &&
              receiver.Receive(new(FrameType.InputStop, [])) is null &&
              receiver.Receive(new(FrameType.Keyboard, InputPayload.Write(Key))) is null && receiver.AcceptingInput,
              "旧会话和无标记的帧不得注入或停止新会话");

        var key = controller.Data(current, FrameType.Keyboard, InputPayload.Write(Key))!.Value;
        var mouse = controller.Data(current, FrameType.Mouse, InputPayload.Write(Mouse))!.Value;
        var snapshot = controller.Data(current, FrameType.InputSnapshot, InputPayload.Write(new InputSnapshot([0x41, 0xA3], 5)))!.Value;
        var stop = controller.Stop(current)!.Value;
        Check(receiver.Receive(mouse) is null && receiver.Receive(stop) is null && receiver.Receive(key)?.Keyboard == Key &&
              receiver.Receive(key) is null && receiver.Receive(lateSnapshot) is null && receiver.Receive(mouse)?.Mouse == Mouse,
              "不同输入类型共用序号，拒收跳号、重复和提前的 Stop");
        Check(receiver.Receive(lateStop) is null && receiver.AcceptingInput, "即使序号恰好匹配，旧 Stop 也不能终止新会话");
        Check(receiver.Receive(snapshot with { Payload = snapshot.Payload[..^1] }) is null &&
              receiver.Receive(snapshot) is { Snapshot: { Keys: [0x41, 0xA3], Buttons: 5 } } &&
              receiver.Receive(mouse) is null, "错误快照不能消耗序号，快照应保留 VK 和按键掩码");
        Check(receiver.Receive(stop)?.RequestId == current && !receiver.AcceptingInput && receiver.Receive(stop) is null,
            "Stop 仅对当前会话生效一次");

        var next = Confirm(controller, receiver);
        Check(receiver.Receive(controller.Data(next, FrameType.Mouse, InputPayload.Write(Mouse))!.Value)?.Mouse == Mouse &&
              controller.Receive(receiver.Stop(next)!.Value)?.RequestId == next && controller.ActiveId is null, "受控端也能主动交回");
        var reconnected = new InputSession(InputSession.Protocol);
        Check(reconnected.Receive(key) is null && reconnected.Data(next, FrameType.Mouse, InputPayload.Write(Mouse)) is null &&
              !reconnected.Confirm(1, next, true), "新连接不继承输入、请求或授权");

        var legacy = new InputSession(0);
        var fallback = new InputSession(0);
        var id = Confirm(legacy, fallback);
        var raw = legacy.Data(id, FrameType.Keyboard, InputPayload.Write(Key))!.Value;
        Check(!legacy.SupportsSessions && raw.Type == FrameType.Keyboard && raw.Payload.SequenceEqual(InputPayload.Write(Key)) &&
              fallback.Receive(raw)?.RequestId == id && legacy.Data(id, FrameType.InputSnapshot, [0]) is null,
              "旧端沿用原始键鼠帧，快照不可用");
        var emptyStop = legacy.Stop(id)!.Value;
        Check(emptyStop.Payload.Length == 0 && fallback.Receive(emptyStop)?.RequestId == id && !fallback.AcceptingInput,
            "旧端兼容空 Stop");
        return Task.CompletedTask;
    }

    private static string Request(InputSession sender, InputSession receiver)
    {
        var id = Guid.NewGuid().ToString("N");
        Check(sender.Arm(1, id, true) && receiver.Arm(1, id, false), "双方应登记同一请求");
        return id;
    }

    private static string Confirm(InputSession sender, InputSession receiver)
    {
        var id = Request(sender, receiver);
        Check(receiver.Confirm(1, id, false) && sender.Confirm(1, id, true) && !sender.Confirm(1, id, true),
            "只有首次匹配的 Ack 可以生效");
        return id;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
