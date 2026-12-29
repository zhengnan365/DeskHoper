using System.Buffers.Binary;
using System.IO;

namespace MonitorSwitch.Services;

/// 每条连接独立持有。PeerLink 在同一把锁内处理请求、分配序号和排入发送队列。
internal sealed class InputSession(int peerProtocol)
{
    internal const int Protocol = 1;
    internal bool SupportsSessions { get; } = peerProtocol >= Protocol;
    internal bool AcceptingInput { get; private set; }
    internal string? ActiveId => _active?.Id;

    private sealed record Request(int Mode, string? Id, Guid Token, bool Outgoing);
    private readonly HashSet<Guid> _seen = [];
    private Request? _outgoing;
    private Request? _incoming;
    private Request? _active;
    private ulong _sent;
    private ulong _received;

    // 兼容直接使用 SetAcceptingInput 的旧调用方。一旦发起正式接管，只能由匹配的 Ack 放行。
    internal void SetAcceptingInput(bool accepting)
    {
        if (!accepting || _seen.Count == 0) AcceptingInput = accepting;
    }

    internal bool Arm(int mode, string? requestId, bool outgoing)
    {
        // 旧调用方也可以收发无会话号的信令，但它不能建立正式会话。
        if (requestId is { Length: 32 } && Guid.TryParseExact(requestId, "N", out var token) && token != Guid.Empty)
        {
            if (!_seen.Add(token)) return false;
            if (_seen.Count == 1) _outgoing = _incoming = null;
            if (_active is null) AcceptingInput = false;
        }
        else
        {
            if (_seen.Count != 0) return false;
            token = Guid.Empty;
        }
        var request = new Request(mode, requestId, token, outgoing);
        if (outgoing) _outgoing = request;
        else _incoming = request;
        return true;
    }

    internal bool CanConfirm(int mode, string? requestId, bool outgoing)
    {
        var pending = outgoing ? _outgoing : _incoming;
        return pending is not null && pending.Id == requestId && pending.Mode == mode;
    }

    internal bool Confirm(int mode, string? requestId, bool outgoing)
    {
        if (!CanConfirm(mode, requestId, outgoing)) return false;
        var request = outgoing ? _outgoing : _incoming;
        _incoming = _outgoing = null;
        if (_seen.Count == 0) return true;
        _active = request;
        _sent = _received = 0;
        AcceptingInput = !outgoing;
        return true;
    }

    internal bool Reject(string? requestId, bool outgoing)
    {
        var pending = outgoing ? _outgoing : _incoming;
        if (pending is null || pending.Id != requestId) return false;
        if (outgoing) _outgoing = null;
        else _incoming = null;
        return true;
    }

    internal void End(string requestId)
    {
        if (_outgoing?.Id == requestId) _outgoing = null;
        if (_incoming?.Id == requestId) _incoming = null;
        if (_active?.Id != requestId) return;
        _active = null;
        AcceptingInput = false;
    }

    internal Frame? Data(string? requestId, FrameType type, byte[] body)
    {
        if (_active is null)
        {
            if (requestId is not null || _seen.Count != 0 || type == FrameType.InputSnapshot) return null;
            return new Frame(type, body);
        }
        if (!_active.Outgoing || (requestId is not null && _active.Id != requestId)) return null;
        if (!SupportsSessions) return type == FrameType.InputSnapshot ? null : new Frame(type, body);
        var wireType = type switch
        {
            FrameType.Keyboard => FrameType.SessionKeyboard,
            FrameType.Mouse => FrameType.SessionMouse,
            FrameType.InputSnapshot => FrameType.InputSnapshot,
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        return InputPayload.WithSession(wireType, _active.Token, checked(++_sent), body);
    }

    private Request? FindRequest(string? id)
    {
        if (id is null) return _active ?? _outgoing ?? _incoming;
        if (_active?.Id == id) return _active;
        if (_outgoing?.Id == id) return _outgoing;
        return _incoming?.Id == id ? _incoming : null;
    }

    internal Frame? Stop(string? requestId, ushort? returnPosition = null)
    {
        if (_seen.Count == 0)
        {
            if (requestId is not null) return null;
            _incoming = _outgoing = null;
            return new Frame(FrameType.InputStop, []);
        }
        var request = FindRequest(requestId);
        if (request?.Id is null) return null;
        var sequence = request == _active ? checked(_sent + 1) : 1;
        End(request.Id);
        if (!SupportsSessions) return new Frame(FrameType.InputStop, []);
        Span<byte> position = stackalloc byte[sizeof(ushort)];
        if (returnPosition is { } y) BinaryPrimitives.WriteUInt16LittleEndian(position, y);
        return InputPayload.WithSession(FrameType.InputStop, request.Token, sequence, returnPosition.HasValue ? position : []);
    }

    // 两个方向各自计数，受控端主动交回时，其首个发送序号也为 1。
    internal ReceivedInput? Receive(Frame frame)
    {
        ReadOnlySpan<byte> body = frame.Payload;
        if (frame.Type == FrameType.InputStop) return ReceiveStop(body);
        if (!AcceptingInput) return null;
        var tagged = SupportsSessions && _active is not null;
        if (tagged && _active is { } active)
        {
            if (!InputPayload.MatchesSession(body, active.Token, _received + 1)) return null;
            body = body[InputPayload.SessionHeaderSize..];
        }

        ReceivedInput input;
        switch (frame.Type)
        {
            case FrameType.SessionKeyboard when tagged && body.Length == InputPayload.KeyboardSize:
            case FrameType.Keyboard when !tagged && body.Length == InputPayload.KeyboardSize:
                input = new(ActiveId, Keyboard: InputPayload.ReadKeyboard(body));
                break;
            case FrameType.SessionMouse when tagged && body.Length == InputPayload.MouseSize:
            case FrameType.Mouse when !tagged && body.Length == InputPayload.MouseSize:
                input = new(ActiveId, Mouse: InputPayload.ReadMouse(body));
                break;
            case FrameType.InputSnapshot when tagged:
                try { input = new(ActiveId, Snapshot: InputPayload.ReadSnapshot(body)); }
                catch (InvalidDataException) { return null; }
                break;
            default:
                return null;
        }
        // 格式错误、迟到或跳号的帧不得消耗下一个序号。
        if (tagged) _received++;
        return input;
    }

    private ReceivedInput? ReceiveStop(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            if (SupportsSessions && _seen.Count != 0) return null;
            var id = _seen.Count == 0 ? null : FindRequest(null)?.Id;
            _active = _outgoing = _incoming = null;
            AcceptingInput = false;
            return new(id);
        }
        if (!SupportsSessions || _seen.Count == 0) return null;
        var length = body.Length - InputPayload.SessionHeaderSize;
        if (length is not (0 or sizeof(ushort))) return null;
        // 接管超时也可取消尚未确认的请求，随后到达的 Ack 不再有效。
        foreach (var request in new[] { _active, _outgoing, _incoming })
        {
            if (request?.Id is null) continue;
            var sequence = request == _active ? _received + 1 : 1;
            if (!InputPayload.MatchesSession(body, request.Token, sequence)) continue;
            End(request.Id);
            return new(request.Id, ReturnPosition: length == 0 ? null : BinaryPrimitives.ReadUInt16LittleEndian(body[InputPayload.SessionHeaderSize..]));
        }
        return null;
    }
}

internal readonly record struct ReceivedInput(string? RequestId, KeyboardInput? Keyboard = null,
    MouseInput? Mouse = null, InputSnapshot? Snapshot = null, ushort? ReturnPosition = null);
