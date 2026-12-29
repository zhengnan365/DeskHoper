using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MonitorSwitch.Models;

namespace MonitorSwitch.Services;

public enum PeerLinkState { Unpaired, WaitingForPairing, Connecting, Connected, Disconnected, Failed }

/// 两台机器之间的加密链路。TLS 负责加密，身份由“自签证书 + 挑战签名 + 指纹 pin”在应用层确认，
/// 第一次配对靠屏幕上显示的 6 位码绑定（TOFU）。
public sealed class PeerLink : IAsyncDisposable
{
    private static readonly byte[] EmptyBody = [];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int HeartbeatIntervalMs = 5000;
    private const int HeartbeatTimeoutMs = 15000;
    private const int PairingCodeLifetimeMinutes = 5;
    private const int MaxPairingAttempts = 3;
    private const int ConnectTimeoutMs = 5000;
    private const int WriteTimeoutMs = 5000;
    private const int MaxChunkBytes = 64 * 1024;
    private const long MaxTotalFileBytes = 512L * 1024 * 1024;
    private const int MaxFileCount = 200;
    private const int OfferTimeoutSeconds = 90;
    private const int DiskAckTimeoutSeconds = 180;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _awaitingDecision = new();
    private readonly SemaphoreSlim _fileSendGate = new(1, 1);
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly object _sessionLock = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _awaitingCommit = new();
    private volatile bool _reconnectPaused;
    private string? _reconnectHost;
    private int? _reconnectPort;
    private int _reconnectRunning;
    private CancellationTokenSource? _connectionAttempt;
    private int _disconnectGeneration;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<long>> _awaitingChunk = new();
    // 隔离测试可模拟慢盘，不修改全局状态或实际阻塞磁盘。
    internal Func<CancellationToken, Task>? BeforeReceiveWriteAsync { get; set; }

    private readonly PeerSettingsService _settingsService;
    private readonly PeerIdentity _identity;
    private readonly PeerWriteScheduler _sendGate = new();
    internal (PeerWriteWaitStats Priority, PeerWriteWaitStats Normal) WriteWaitStats => _sendGate.GetWaitStats();
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private volatile PeerSession? _session;
    private string? _pairingCode;
    private DateTimeOffset _pairingExpiresAt = DateTimeOffset.MinValue;
    private int _pairingAttempts;

    public PeerLink(PeerSettingsService settingsService, PeerIdentity identity)
    {
        _settingsService = settingsService;
        _identity = identity;
    }

    public PeerLinkState State { get; private set; } = PeerLinkState.Unpaired;
    public string LocalName { get; private set; } = Environment.MachineName;
    public string? RemoteName { get; private set; }
    public string? RemoteFingerprint { get; private set; }
    public string? LastError { get; private set; }
    public string? LocalPairingCode => _pairingExpiresAt > DateTimeOffset.UtcNow ? _pairingCode : null;
    /// 配对码剩余有效期。没在配对时为 null，界面用它做倒计时并在到点时自己收起。
    public TimeSpan? PairingTimeLeft => LocalPairingCode is null ? null : _pairingExpiresAt - DateTimeOffset.UtcNow;
    public int Port { get; private set; }
    public bool IsConnected => _session is not null;
    public event Action? StateChanged;
    public event Action<string>? TextReceived;
    /// 对端发来的剪贴板图片（PNG 字节，已校验）。回调在读循环线程上触发。
    public event Action<byte[]>? ClipboardImageReceived;
    /// 对端要发文件时由界面决定收不收（后台线程调用，实现自己负责切回 UI 线程）。
    public Func<FileOffer, Task<bool>>? OfferHandler { get; set; }
    public event Action<IReadOnlyList<string>>? FilesReceived;
    /// 发送端进行中的进度，只报"等待对端接收…"和整数百分比。
    /// 终态不在这里发，由调用方拿到返回值后自己写，失败原因走 LastError。
    public event Action<string>? SendProgress;
    /// 接收端进度，和 SendProgress 对称：等待确认没有文案，一有字节进来就报百分比，收完报总量。
    public event Action<string>? ReceiveProgress;
    public event Action<KeyboardInput>? KeyboardReceived;
    public event Action<MouseInput>? MouseReceived;
    /// 已确认的请求同时触发带请求号和原有的键鼠事件，注入端只订阅其中一组。
    public event Action<string, KeyboardInput>? SessionKeyboardReceived;
    public event Action<string, MouseInput>? SessionMouseReceived;
    internal event Action<string, InputSnapshot>? InputSnapshotReceived;
    public event Action<string>? InputSessionStopped;
    internal event Action<string, InputEdge, ushort>? EdgeRequested;
    internal event Action<string, ushort>? EdgeReturned;
    /// 对端请求接管输入，带它选的键鼠模式。本机决定放不放行。
    public event Action<int, string?>? InputArmRequested;
    public event Action<int, string?>? InputAcked;
    public event Action<string, string?>? InputRejected;
    public event Action? InputStopped;
    /// 对端换了键鼠卡片。选"共用本端"会把这台切到"共用远端"，反之亦然，两台就不用各点一次。
    /// 选择控制端后发起接管，收到匹配的确认才开始拦截键鼠。
    public event Action<int>? InputModeChanged;
    /// 只有本机确实被选成被控端才置位，配对成功本身不等于能把输入注到这台机器上。
    public bool AcceptingInput { get { lock (_sessionLock) return _session?.Input.AcceptingInput == true; } }
    public bool SupportsInputSessions => _session?.Input.SupportsSessions == true;
    public bool SupportsClipboardImage => _session?.ClipboardImageProtocol >= 1;
    public void SetAcceptingInput(bool accepting)
    {
        lock (_sessionLock) _session?.Input.SetAcceptingInput(accepting);
    }

    /// 只撤销本地请求。需要通知对端时直接用 SendInputStopAsync(requestId)，它会同步撤销本地授权。
    public void EndInputSession(string requestId)
    {
        if (string.IsNullOrEmpty(requestId)) return;
        lock (_sessionLock) _session?.Input.End(requestId);
    }

    private string _receiveDirectory = AppPaths.ReceivedFilesDirectory;
    public string ReceiveDirectory => _receiveDirectory;
    public static string ResolveReceiveDirectory(string? directory) => string.IsNullOrWhiteSpace(directory) ? AppPaths.ReceivedFilesDirectory : directory.Trim();
    /// 界面上改了接收目录就立刻生效，不用等重开程序。
    public void ApplyReceiveDirectory(string? directory) => _receiveDirectory = ResolveReceiveDirectory(directory);

    public async Task StartAsync()
    {
        if (_listener is not null) return;
        var settings = await _settingsService.LoadAsync();
        LocalName = settings.LocalName;
        Port = settings.Port;
        ApplyReceiveDirectory(settings.ReceiveDirectory);
        _lifetime ??= new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, settings.Port);
        try
        {
            _listener.Start();
        }
        catch (SocketException ex)
        {
            // 端口被占用时必须只报告不能崩：界面此时已经显示出来了。
            _listener = null;
            LastError = $"端口 {settings.Port} 无法监听：{ex.Message}";
            SetState(PeerLinkState.Failed);
            await AppLogger.ErrorAsync("Peer listener failed to start", ex);
            return;
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_lifetime.Token);
        if (settings.AutoReconnect && !string.IsNullOrWhiteSpace(settings.LastPeerHost) && settings.PinnedPeers.Count > 0)
        {
            _reconnectHost = settings.LastPeerHost;
            _reconnectPort = settings.LastPeerPort ?? settings.Port;
            EnsureReconnectLoop();
        }
        await AppLogger.InfoAsync($"Peer link listening on port {settings.Port} as {LocalName}");
    }

    public string BeginPairing()
    {
        _pairingCode = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        _pairingAttempts = 0;
        _pairingExpiresAt = DateTimeOffset.UtcNow.AddMinutes(PairingCodeLifetimeMinutes);
        SetState(PeerLinkState.WaitingForPairing);
        return _pairingCode;
    }

    public void CancelPairing()
    {
        _pairingCode = null;
        _pairingExpiresAt = DateTimeOffset.MinValue;
        SetState(IsConnected ? PeerLinkState.Connected : PeerLinkState.Unpaired);
    }

    public Task<bool> ConnectAsync(string host, string? code, int? port = null)
    {
        _lifetime ??= new CancellationTokenSource();
        _reconnectPaused = false;
        return ConnectCoreAsync(host, code, rememberHost: true, port);
    }

    private async Task<bool> ConnectCoreAsync(string host, string? code, bool rememberHost, int? port = null)
    {
        var generation = Volatile.Read(ref _disconnectGeneration);
        if (!await _connectionGate.WaitAsync(0)) return false;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime?.Token ?? CancellationToken.None);
        lock (_sessionLock)
        {
            if (generation != _disconnectGeneration || (!rememberHost && _reconnectPaused)) { _connectionGate.Release(); return false; }
            _connectionAttempt = attempt;
        }
        if (_session is not null) { lock (_sessionLock) { if (ReferenceEquals(_connectionAttempt, attempt)) _connectionAttempt = null; } _connectionGate.Release(); LastError = "已经有一个连接在用。"; SetState(PeerLinkState.Failed); return false; }
        SetState(PeerLinkState.Connecting);
        TcpClient? client = null;
        SslStream? ssl = null;
        try
        {
            var settings = await _settingsService.LoadAsync(attempt.Token);
            client = new TcpClient { NoDelay = true };   // .NET 默认 Nagle 开着，几十字节的键鼠帧会等上一帧 ACK 才发，手感直接变成拖拽
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token))
            {
                timeout.CancelAfter(ConnectTimeoutMs);
                await client.ConnectAsync(host, port ?? settings.Port, timeout.Token);
                ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host, EnabledSslProtocols = SslProtocols.None,
                    ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => _identity.Certificate
                }, timeout.Token);
                if (!ssl.IsMutuallyAuthenticated) throw new AuthenticationException("对端未提供安全双向身份绑定，请将两端升级到最新版。");
            }
            var session = await HandshakeAsync(client, ssl, asServer: false, code, attempt.Token);
            if (session is null) { if (!attempt.IsCancellationRequested) SetState(PeerLinkState.Failed); return false; }
            // 必须重新读一次：握手过程中 PinAsync 已经把对端指纹写进来了，用握手前的旧对象回写会把 pin 抹掉。
            if (rememberHost)
            {
                _reconnectHost = host; _reconnectPort = port ?? settings.Port;
                await _settingsService.UpdateAsync(current => current with { LastPeerHost = host, LastPeerPort = _reconnectPort }, attempt.Token);
                EnsureReconnectLoop();
            }
            return true;
        }
        catch (Exception ex)
        {
            if (!attempt.IsCancellationRequested)
            {
                LastError = ex is AuthenticationException ? $"TLS身份验证失败，请确认两端均已升级到最新版：{ex.Message}" : ex.Message;
                SetState(PeerLinkState.Failed);
            }
            ssl?.Dispose();
            client?.Dispose();
            return false;
        }
        finally
        {
            lock (_sessionLock) { if (ReferenceEquals(_connectionAttempt, attempt)) _connectionAttempt = null; }
            _connectionGate.Release();
        }
    }

    private void EnsureReconnectLoop()
    {
        if (_lifetime is null || Interlocked.CompareExchange(ref _reconnectRunning, 1, 0) != 0) return;
        _ = ReconnectLoopAsync(_lifetime.Token);
    }

    private async Task ReconnectLoopAsync(CancellationToken cancellationToken)
    {
        var delay = 1000;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(delay, cancellationToken);
                if (IsConnected || _reconnectPaused || string.IsNullOrWhiteSpace(_reconnectHost)) { delay = 1000; continue; }
                var settings = await _settingsService.LoadAsync(cancellationToken);
                if (!settings.AutoReconnect || settings.PinnedPeers.Count == 0) continue;
                if (await ConnectCoreAsync(_reconnectHost, null, false, _reconnectPort)) delay = 1000;
                else delay = Math.Min(delay * 2, 30000);
            }
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref _reconnectRunning, 0); }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(cancellationToken); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) { LastError = ex.Message; continue; }
            client.NoDelay = true;   // 接受到的 socket 不会继承监听器的设置，两边都得各自关掉 Nagle
            _ = HandleIncomingAsync(client, cancellationToken);
        }
    }

    private async Task HandleIncomingAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var generation = Volatile.Read(ref _disconnectGeneration);
        if (!await _connectionGate.WaitAsync(0, cancellationToken)) { client.Dispose(); return; }
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sessionLock)
        {
            if (generation != _disconnectGeneration) { client.Dispose(); _connectionGate.Release(); return; }
            _connectionAttempt = attempt;
        }
        SslStream? ssl = null;
        try
        {
            if (IsConnected) { client.Dispose(); return; }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token);
            timeout.CancelAfter(ConnectTimeoutMs);
            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _identity.Certificate, ClientCertificateRequired = true, EnabledSslProtocols = SslProtocols.None }, timeout.Token);
            if (!ssl.IsMutuallyAuthenticated || ssl.RemoteCertificate is null) throw new AuthenticationException("对端缺少安全身份通道证书，请将两端升级到最新版。");
            await HandshakeAsync(client, ssl, asServer: true, code: null, attempt.Token);
        }
        catch (Exception ex)
        {
            if (!attempt.IsCancellationRequested)
                LastError = ex is AuthenticationException ? $"TLS身份验证失败，请确认两端均已升级到最新版：{ex.Message}" : ex.Message;
            ssl?.Dispose();
            client.Dispose();
        }
        finally
        {
            lock (_sessionLock) { if (ReferenceEquals(_connectionAttempt, attempt)) _connectionAttempt = null; }
            _connectionGate.Release();
        }
    }

    private async Task<PeerSession?> HandshakeAsync(TcpClient client, SslStream ssl, bool asServer, string? code, CancellationToken attemptToken)
    {
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
        handshakeTimeout.CancelAfter(ConnectTimeoutMs);
        var cancellationToken = handshakeTimeout.Token;
        // 广播的名字必须来自配置；纯客户端一侧不会走 StartAsync，所以这里补一次读取。
        LocalName = (await _settingsService.LoadAsync(cancellationToken)).LocalName;
        var nonce = RandomNumberGenerator.GetBytes(32);
        await WriteFrameAsync(ssl, FrameType.Identity, Body(new IdentityPayload(LocalName, Convert.ToBase64String(_identity.CertificateDer), Convert.ToBase64String(nonce), 3, 1, InputSession.Protocol, ClipboardImageProtocol: 1)), cancellationToken);
        X509Certificate2? peerCertificate = null;
        var peerName = "对端";
        var peerNonce = string.Empty;
        var outgoingCode = code;
        var fileProtocol = 0;
        var inputProtocol = 0;
        var clipboardImageProtocol = 0;
        var verified = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await FrameCodec.ReadAsync(ssl, cancellationToken);
                if (frame is null) { LastError = "对端在握手完成前断开。"; break; }
                switch (frame.Value.Type)
                {
                    case FrameType.Identity:
                    {
                        var payload = Read<IdentityPayload>(frame.Value.Payload);
                        if (payload is null) { await RejectAsync(ssl, client, "握手数据损坏。"); return null; }
                        if (payload.SecurityProtocol != 1) { await RejectAsync(ssl, client, "对端安全协议过旧，请将两端升级到最新版。"); return null; }
                        peerCertificate = new X509Certificate2(Convert.FromBase64String(payload.Certificate));
                        if (!MatchesTlsIdentity(ssl, peerCertificate.RawData)) { await RejectAsync(ssl, client, "应用身份与当前 TLS 通道证书不一致，连接已拒绝。"); return null; }
                        peerName = payload.Name;
                        fileProtocol = payload.FileProtocol;
                        inputProtocol = payload.InputProtocol;
                        clipboardImageProtocol = payload.ClipboardImageProtocol;
                        peerNonce = payload.Nonce;
                        await WriteFrameAsync(ssl, FrameType.Proof, Body(new ProofPayload(Convert.ToBase64String(_identity.Sign(Convert.FromBase64String(peerNonce))), outgoingCode)), cancellationToken);
                        outgoingCode = null;
                        break;
                    }
                    case FrameType.Proof:
                    {
                        if (peerCertificate is null) { await RejectAsync(ssl, client, "顺序错误：还没拿到对端证书。"); return null; }
                        var payload = Read<ProofPayload>(frame.Value.Payload);
                        var signature = payload is null ? null : Convert.FromBase64String(payload.Signature);
                        // 对端的 Proof 是对“我发出去的 nonce”签名，不是对它自己的 nonce；用错就永远验不过。
                        if (signature is null || !PeerIdentity.Verify(peerCertificate.RawData, nonce, signature))
                        { await RejectAsync(ssl, client, "对端证书私钥校验失败。"); return null; }
                        verified = true;
                        var fingerprint = PeerIdentity.FingerprintOf(peerCertificate.RawData);
                        if (!asServer && code is null && !(await _settingsService.LoadAsync(cancellationToken)).PinnedPeers.Any(peer => peer.Fingerprint == fingerprint))
                        { await RejectAsync(ssl, client, "对端身份与已配对设备不符，请重新配对。"); return null; }
                        if (asServer)
                        {
                            var settings = await _settingsService.LoadAsync(cancellationToken);
                            var pinned = settings.PinnedPeers.Any(peer => peer.Fingerprint == fingerprint);
                            var codeMatches = _pairingCode is { } expected && payload?.Code == expected && _pairingExpiresAt > DateTimeOffset.UtcNow;
                            if (codeMatches)
                            {
                                _pairingCode = null;
                                _pairingExpiresAt = DateTimeOffset.MinValue;
                                await _settingsService.PinAsync(fingerprint, peerName, cancellationToken);
                            }
                            else if (payload?.Code is not null)
                            {
                                _pairingAttempts++;
                                if (_pairingAttempts >= MaxPairingAttempts) { _pairingCode = null; _pairingExpiresAt = DateTimeOffset.MinValue; }
                            }
                            if (!pinned && !codeMatches) { await RejectAsync(ssl, client, "配对码不正确或已过期。"); return null; }
                            // 先 Adopt 再回 Paired：否则对端收到 Paired 时本机状态还没切过来，会短暂出现“已连接但发文本失败”。
                            // Connected 回调可能同步发起接管。让首个 Arm 排在 Paired 之后，避免被对端握手循环丢弃。
                            var paired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            Adopt(new PeerSession(client, ssl, peerName, fingerprint, fileProtocol, inputProtocol, clipboardImageProtocol)
                                { InputWrite = paired.Task }, cancellationToken);
                            try
                            {
                                await WriteFrameAsync(ssl, FrameType.Paired, EmptyBody, cancellationToken);
                                paired.SetResult(true);
                            }
                            finally { paired.TrySetResult(false); }
                            return _session;
                        }
                        await WriteFrameAsync(ssl, FrameType.Paired, EmptyBody, cancellationToken);
                        break;
                    }
                    case FrameType.Paired:
                    {
                        if (peerCertificate is null || !verified) throw new InvalidDataException("对端尚未完成身份校验。");
                        var fingerprint = PeerIdentity.FingerprintOf(peerCertificate.RawData);
                        await _settingsService.PinAsync(fingerprint, peerName, cancellationToken);
                        Adopt(new PeerSession(client, ssl, peerName, fingerprint, fileProtocol, inputProtocol, clipboardImageProtocol), cancellationToken);
                        return _session;
                    }
                    case FrameType.Rejected:
                    {
                        _reconnectPaused = true;
                        LastError = Read<RejectPayload>(frame.Value.Payload)?.Reason ?? "对端拒绝了配对。";
                        Close(ssl, client);
                        SetState(PeerLinkState.Failed);
                        return null;
                    }
                    case FrameType.Ping:
                        await WriteFrameAsync(ssl, FrameType.Pong, EmptyBody, cancellationToken);
                        break;
                }
            }
        }
        catch (Exception ex) { if (!attemptToken.IsCancellationRequested) LastError = ex.Message; }
        finally { peerCertificate?.Dispose(); }
        Close(ssl, client);
        return null;
    }

    private async Task RejectAsync(SslStream ssl, TcpClient client, string reason)
    {
        LastError = reason;
        try
        {
            // 必须先 flush + ShutdownAsync：直接 dispose 会把拒绝帧留在 TLS 缓冲区里，对端只能看到一个突然断开。
            await WriteFrameAsync(ssl, FrameType.Rejected, Body(new RejectPayload(reason)), CancellationToken.None);
            using var timeout = new CancellationTokenSource(WriteTimeoutMs);
            await ssl.FlushAsync(timeout.Token);
            await ssl.ShutdownAsync().WaitAsync(timeout.Token);
        } catch { }
        Close(ssl, client);
        SetState(PeerLinkState.Failed);
        await AppLogger.InfoAsync($"Pairing rejected: {reason}");
    }

    private static void Close(SslStream ssl, TcpClient client)
    {
        try { ssl.Dispose(); } catch { }
        try { client.Dispose(); } catch { }
    }

    internal static bool MatchesTlsIdentity(SslStream stream, byte[] applicationCertificate) =>
        stream.IsMutuallyAuthenticated && stream.RemoteCertificate is { } remote && remote.GetRawCertData().AsSpan().SequenceEqual(applicationCertificate);

    private void Adopt(PeerSession session, CancellationToken cancellationToken)
    {
        lock (_sessionLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_session is not null) throw new InvalidOperationException("已经有一个连接在用。");
            _session = session;
            _reconnectPaused = false;
            RemoteName = session.PeerName;
            RemoteFingerprint = session.PeerFingerprint;
            LastError = null;
            SetState(PeerLinkState.Connected);
        }
        _ = ReadLoopAsync(session);
        _ = HeartbeatLoopAsync(session);
        _ = AppLogger.InfoAsync($"Peer connected: {session.PeerName} ({session.PeerFingerprint[..Math.Min(8, session.PeerFingerprint.Length)]})");
    }

    private async Task ReadLoopAsync(PeerSession session)
    {
        try
        {
            while (!session.CancellationToken.IsCancellationRequested)
            {
                var frame = await FrameCodec.ReadAsync(session.Stream, session.CancellationToken);
                if (frame is null) break;
                session.LastSeenAt = DateTimeOffset.UtcNow;
                switch (frame.Value.Type)
                {
                    case FrameType.Ping:
                        await WriteFrameAsync(session.Stream, FrameType.Pong, EmptyBody, session.CancellationToken);
                        break;
                    case FrameType.Text:
                        if (Read<TextPayload>(frame.Value.Payload)?.Text is { } text)
                        {
                            _ = AppLogger.InfoAsync($"Text frame received: {text.Length} chars");
                            TextReceived?.Invoke(text);
                        }
                        break;
                    case FrameType.ClipboardImage:
                        if (ClipboardImagePolicy.CanSend(frame.Value.Payload))
                        {
                            _ = AppLogger.InfoAsync($"Clipboard image frame received: {frame.Value.Payload.Length} bytes");
                            try { ClipboardImageReceived?.Invoke(frame.Value.Payload); }
                            catch (Exception ex) { _ = AppLogger.ErrorAsync("Clipboard image handler failed", ex); }
                        }
                        else
                        {
                            _ = AppLogger.InfoAsync($"Clipboard image frame ignored: invalid payload ({frame.Value.Payload.Length} bytes).");
                        }
                        break;
                    case FrameType.Rejected:
                        _reconnectPaused = true;
                        LastError = Read<RejectPayload>(frame.Value.Payload)?.Reason ?? "对端关闭了连接。";
                        return;
                    case FrameType.FileHeader:
                        if (Read<FileOfferPayload>(frame.Value.Payload) is { } offer)
                        {
                            if (session.FileProtocol < 3) { LastError = "文件传输需要对端升级到新版。"; await WriteFrameAsync(session.Stream, FrameType.FileDone, Body(new FileDecisionPayload(offer.TransferId, false)), session.CancellationToken); break; }
                            if (Interlocked.CompareExchange(ref session.OfferPending, 1, 0) != 0) throw new InvalidDataException("文件传输重叠。");
                            _ = Task.Run(() => HandleFileOfferAsync(session, offer));
                        }
                        break;
                    case FrameType.FileChunk:
                        if (session.Incoming is not { } receiving) throw new InvalidDataException("没有已接受的文件传输。");
                        receiving.EnqueueChunk(frame.Value.Payload);
                        break;
                    case FrameType.FileEnd:
                        if (session.Incoming is not { } incoming || Read<FileEndPayload>(frame.Value.Payload)?.TransferId != session.TransferId)
                            throw new InvalidDataException("文件结束标识不匹配。");
                        incoming.EnqueueEnd();
                        break;
                    case FrameType.FileChunkAck:
                        if (Read<FileChunkAckPayload>(frame.Value.Payload) is { } chunkAck && _awaitingChunk.TryRemove(chunkAck.TransferId, out var chunkWaiter))
                            chunkWaiter.TrySetResult(chunkAck.ReceivedBytes);
                        break;
                    case FrameType.FileCommitted:
                        if (Read<FileDecisionPayload>(frame.Value.Payload) is { } commit && _awaitingCommit.TryRemove(commit.TransferId, out var completion)) completion.TrySetResult(commit.Accepted);
                        break;
                    case FrameType.FileDone:
                        if (Read<FileDecisionPayload>(frame.Value.Payload) is { } verdict && _awaitingDecision.TryRemove(verdict.TransferId, out var pending))
                            pending.TrySetResult(verdict.Accepted);
                        break;
                    case FrameType.InputArm:
                    case FrameType.InputAck:
                    case FrameType.InputReject:
                    case FrameType.InputMode:
                    case FrameType.InputStop:
                    case FrameType.Keyboard:
                    case FrameType.Mouse:
                    case FrameType.SessionKeyboard:
                    case FrameType.SessionMouse:
                    case FrameType.InputSnapshot:
                        await ReceiveInputAsync(session, frame.Value);
                        break;
                }
            }
        }
        catch (Exception ex) { if (ReferenceEquals(_session, session)) LastError = ex.Message; }
        finally { RetireIfCurrent(session); }
    }

    private async Task ReceiveInputAsync(PeerSession session, Frame frame)
    {
        // Ack 已到对端但本地写完成回调还没运行时，首个按键也必须等待确认结果。
        Task<bool> ack;
        lock (_sessionLock) ack = session.InputAckWrite;
        await ack.ConfigureAwait(false);
        lock (_sessionLock)
        {
            if (!ReferenceEquals(_session, session) || session.CancellationToken.IsCancellationRequested) return;
            var input = session.Input;
            switch (frame.Type)
            {
                case FrameType.InputArm:
                    if (Read<InputSignalPayload>(frame.Payload) is not { } arm) break;
                    if (arm.Edge == InputEdge.Off)
                    {
                        if (input.Arm(arm.Mode, arm.RequestId, outgoing: false))
                            InputArmRequested?.Invoke(arm.Mode, arm.RequestId);
                    }
                    else if (input.SupportsSessions && arm.Mode == (int)InputMode.LocalControlsPeer
                        && arm.Edge is InputEdge.Left or InputEdge.Right && arm.Position is { } position
                        && Guid.TryParseExact(arm.RequestId, "N", out var token) && token != Guid.Empty
                        && input.Arm(arm.Mode, arm.RequestId, outgoing: false))
                        EdgeRequested?.Invoke(arm.RequestId!, arm.Edge, position);
                    break;
                case FrameType.InputAck:
                    if (Read<InputSignalPayload>(frame.Payload) is { } acked && input.Confirm(acked.Mode, acked.RequestId, outgoing: true))
                        InputAcked?.Invoke(acked.Mode, acked.RequestId);
                    break;
                case FrameType.InputReject:
                    if (Read<InputSignalPayload>(frame.Payload) is { } rejected && input.Reject(rejected.RequestId, outgoing: true))
                        InputRejected?.Invoke(rejected.Reason ?? "对端没有放行输入接管。", rejected.RequestId);
                    break;
                case FrameType.InputMode:
                    if (Read<InputSignalPayload>(frame.Payload) is { } switched) InputModeChanged?.Invoke(switched.Mode);
                    break;
                default:
                    if (input.Receive(frame) is { } received) DispatchInput(received);
                    break;
            }
        }
    }

    private void DispatchInput(ReceivedInput input)
    {
        if (input.Keyboard is { } key)
        {
            if (input.RequestId is { } id) SessionKeyboardReceived?.Invoke(id, key);
            KeyboardReceived?.Invoke(key);
        }
        else if (input.Mouse is { } mouse)
        {
            if (input.RequestId is { } id) SessionMouseReceived?.Invoke(id, mouse);
            MouseReceived?.Invoke(mouse);
        }
        else if (input.Snapshot is { } snapshot)
        {
            InputSnapshotReceived?.Invoke(input.RequestId!, snapshot);
        }
        else
        {
            if (input.RequestId is { } id)
            {
                if (input.ReturnPosition is { } y) EdgeReturned?.Invoke(id, y);
                else InputSessionStopped?.Invoke(id);
            }
            InputStopped?.Invoke();
        }
    }

    private async Task HeartbeatLoopAsync(PeerSession session)
    {
        while (!session.CancellationToken.IsCancellationRequested)
        {
            try { await Task.Delay(HeartbeatIntervalMs, session.CancellationToken); } catch (OperationCanceledException) { return; }
            if (DateTimeOffset.UtcNow - session.LastSeenAt > TimeSpan.FromMilliseconds(HeartbeatTimeoutMs))
            {
                LastError = "对端长时间没有响应，已断开。";
                session.Close();
                return;
            }
            try { await WriteFrameAsync(session.Stream, FrameType.Ping, EmptyBody, session.CancellationToken); }
            catch { session.Close(); return; }
        }
    }

    private void RetireIfCurrent(PeerSession session)
    {
        session.Close();
        lock (session.ReceiveLock) { session.Incoming?.Stop(); session.Incoming = null; }
        lock (_sessionLock)
        {
            if (!ReferenceEquals(_session, session)) return;
            _session = null;
            foreach (var pending in _awaitingDecision.Values) pending.TrySetResult(false);
            foreach (var pending in _awaitingCommit.Values) pending.TrySetResult(false);
            foreach (var pending in _awaitingChunk.Values) pending.TrySetCanceled(session.CancellationToken);
            if (session.Input.ActiveId is { } id) InputSessionStopped?.Invoke(id);
            if (session.Input.AcceptingInput) InputStopped?.Invoke();
            RemoteName = null; RemoteFingerprint = null;
            SetState(PeerLinkState.Disconnected);
        }
    }

    public Task<bool> SendKeyboardAsync(KeyboardInput input) =>
        SendInput(session => session.Data(null, FrameType.Keyboard, InputPayload.Write(input)));
    public Task<bool> SendMouseAsync(MouseInput input) =>
        SendInput(session => session.Data(null, FrameType.Mouse, InputPayload.Write(input)));
    public Task<bool> SendKeyboardAsync(string requestId, KeyboardInput input) =>
        SendInput(session => requestId is null ? null : session.Data(requestId, FrameType.Keyboard, InputPayload.Write(input)));
    public Task<bool> SendMouseAsync(string requestId, MouseInput input) =>
        SendInput(session => requestId is null ? null : session.Data(requestId, FrameType.Mouse, InputPayload.Write(input)));
    internal Task<bool> SendInputSnapshotAsync(string requestId, InputSnapshot snapshot) =>
        SendInput(session => requestId is null ? null : session.Data(requestId, FrameType.InputSnapshot, InputPayload.Write(snapshot)));
    public Task<bool> SendInputStopAsync() => SendInput(session => session.Stop(null));
    public Task<bool> SendInputStopAsync(string requestId) => SendInputStopAsync(requestId, null);
    internal Task<bool> SendInputStopAsync(string requestId, ushort? returnPosition) =>
        SendInput(session => requestId is null ? null : session.Stop(requestId, returnPosition));
    public Task<bool> SendInputModeAsync(int mode) =>
        SendInput(_ => new Frame(FrameType.InputMode, Body(new InputSignalPayload(mode, null))));

    public Task<bool> SendInputArmAsync(int mode, string? requestId = null) =>
        SendInput(session => session.Arm(mode, requestId, outgoing: true)
            ? new Frame(FrameType.InputArm, Body(new InputSignalPayload(mode, null, requestId))) : null);

    internal Task<bool> SendEdgeRequestAsync(string requestId, InputEdge edge, ushort position)
    {
        const int mode = (int)InputMode.LocalControlsPeer;
        return SendInput(session => session.SupportsSessions && edge is InputEdge.Left or InputEdge.Right
            && session.Arm(mode, requestId, outgoing: true)
            ? new Frame(FrameType.InputArm, Body(new InputSignalPayload(mode, null, requestId, edge, position))) : null);
    }

    public Task<bool> SendInputRejectAsync(string reason, string? requestId = null) =>
        SendInput(session => session.Reject(requestId, outgoing: false)
            ? new Frame(FrameType.InputReject, Body(new InputSignalPayload(0, reason, requestId))) : null);

    public Task<bool> SendInputAckAsync(int mode, string? requestId = null)
    {
        lock (_sessionLock)
        {
            if (_session is not { } session || !session.Input.CanConfirm(mode, requestId, outgoing: false)
                || !session.InputAckWrite.IsCompleted) return Task.FromResult(false);
            var frame = new Frame(FrameType.InputAck, Body(new InputSignalPayload(mode, null, requestId)));
            var write = QueueInputWrite(session, frame);
            return session.InputAckWrite = ConfirmAsync();

            async Task<bool> ConfirmAsync()
            {
                if (!await write.ConfigureAwait(false)) return false;
                lock (_sessionLock)
                    return ReferenceEquals(session, _session) && session.Input.Confirm(mode, requestId, outgoing: false);
            }
        }
    }

    private Task<bool> SendInput(Func<InputSession, Frame?> prepare)
    {
        lock (_sessionLock)
        {
            if (_session is not { } session || session.CancellationToken.IsCancellationRequested ||
                prepare(session.Input) is not { } frame) return Task.FromResult(false);
            return QueueInputWrite(session, frame);
        }
    }

    // 分配序号和挂接前一笔写操作在同一临界区。即使底层调度器有不同优先级，
    // 键鼠、快照、交回也只会按本连接上的顺序逐一提交。
    private Task<bool> QueueInputWrite(PeerSession session, Frame frame)
    {
        var previous = session.InputWrite;
        return session.InputWrite = WriteAsync();

        async Task<bool> WriteAsync()
        {
            if (!await previous.ConfigureAwait(false) || session.CancellationToken.IsCancellationRequested) return false;
            try
            {
                await WriteFrameAsync(session.Stream, frame.Type, frame.Payload, session.CancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                RetireIfCurrent(session);
                return false;
            }
        }
    }

    public Task<bool> SendTextAsync(string text)
    {
        var session = _session;
        if (session is null) return Task.FromResult(false);
        return SendAsync(session, FrameType.Text, Body(new TextPayload(text)));

        async Task<bool> SendAsync(PeerSession target, FrameType type, byte[] body)
        {
            try { await WriteFrameAsync(target.Stream, type, body, target.CancellationToken); return true; }
            catch { return false; }
        }
    }

    public async Task<bool> SendClipboardImageAsync(byte[] png)
    {
        if (!ClipboardImagePolicy.IsValidPng(png))
        {
            LastError = "剪贴板图片数据无效。";
            await AppLogger.InfoAsync("Clipboard image send rejected: invalid PNG payload.");
            return false;
        }
        if (!ClipboardImagePolicy.IsWithinLimit(png.Length))
        {
            LastError = ClipboardImagePolicy.TooLargeMessage;
            await AppLogger.InfoAsync($"Clipboard image send rejected: {png.Length} bytes exceeds limit.");
            return false;
        }
        var session = _session;
        if (session is null) return false;
        if (session.ClipboardImageProtocol < 1)
        {
            LastError = "对端版本不支持图片剪贴板同步，请将两端升级到最新版。";
            await AppLogger.InfoAsync("Clipboard image send skipped: peer does not support clipboard images.");
            return false;
        }
        try
        {
            await WriteFrameAsync(session.Stream, FrameType.ClipboardImage, png, session.CancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session) && !session.CancellationToken.IsCancellationRequested)
                LastError = $"剪贴板图片发送失败：{ex.Message}";
            _ = AppLogger.ErrorAsync("Clipboard image send failed", ex);
            return false;
        }
    }

    public Task<bool> SendFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        SendFilesCoreAsync(paths, fromClipboard: false, cancellationToken);

    public Task<bool> SendClipboardFilesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        SendFilesCoreAsync(paths, fromClipboard: true, cancellationToken);

    private async Task<bool> SendFilesCoreAsync(IReadOnlyList<string> paths, bool fromClipboard, CancellationToken cancellationToken)
    {
        await _fileSendGate.WaitAsync(cancellationToken);
        var sources = new List<FileStream>();
        var transferId = Guid.NewGuid().ToString("N");
        PeerSession? session = null;
        var started = false;
        try
        {
            session = _session;
            if (session is null) return false;
            if (session.FileProtocol < 3) { LastError = "文件传输需要另一端升级到新版（支持完整性确认）。"; return false; }
            if (paths.Count == 0 || paths.Count > MaxFileCount) throw new InvalidDataException($"一次须发送 1–{MaxFileCount} 个文件。");
            // 在发出声明之前锁定所有源文件，禁止后续写入和删除导致边界变化。
            foreach (var path in paths) sources.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            var sizes = sources.Select(source => source.Length).ToList();
            var total = sizes.Aggregate(0L, (sum, size) => checked(sum + size));
            if (total > MaxTotalFileBytes) throw new InvalidDataException("文件总量超过 512 MB 上限。");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.CancellationToken);
            var token = linked.Token;
            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaitingDecision[transferId] = decision; _awaitingCommit[transferId] = completion;
            var offer = new FileOfferPayload(transferId, paths.Select((path, i) => new FileOfferItemPayload(Path.GetFileName(path), sizes[i])).ToList(), fromClipboard);
            started = true;
            await WriteFrameAsync(session.Stream, FrameType.FileHeader, Body(offer), token);
            SendProgress?.Invoke("等待对端接收…");
            if (!await decision.Task.WaitAsync(TimeSpan.FromSeconds(OfferTimeoutSeconds), token)) { LastError = "对端拒绝了这些文件。"; started = false; return false; }
            long done = 0;
            var buffer = new byte[MaxChunkBytes];
            SendProgress?.Invoke("发送中 0%");
            for (var i = 0; i < sources.Count; i++)
            {
                long remaining = sizes[i];
                while (remaining > 0)
                {
                    var read = await sources[i].ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
                    if (read == 0) throw new IOException("发送源文件大小发生变化。");
                    var chunkAck = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _awaitingChunk[transferId] = chunkAck;
                    await WriteFrameAsync(session.Stream, FrameType.FileChunk, buffer[..read], token);
                    var acknowledged = await chunkAck.Task.WaitAsync(TimeSpan.FromSeconds(DiskAckTimeoutSeconds), token);
                    if (acknowledged != done + read) throw new InvalidDataException("对端文件块确认长度不匹配。");
                    remaining -= read; done += read;
                    SendProgress?.Invoke($"发送中 {(total == 0 ? 100 : done * 100 / total)}%");
                }
                if (sources[i].Length != sizes[i]) throw new IOException("发送源文件大小发生变化。");
            }
            if (total == 0) SendProgress?.Invoke("发送中 100%");
            await WriteFrameAsync(session.Stream, FrameType.FileEnd, Body(new FileEndPayload(transferId)), token);
            if (!await completion.Task.WaitAsync(TimeSpan.FromSeconds(DiskAckTimeoutSeconds), token)) throw new IOException("对端未确认完整落盘。");
            started = false;
            return true;
        }
        catch (Exception ex) { LastError = ex.Message; if (started) session?.Close(); return false; }
        finally
        {
            foreach (var source in sources) source.Dispose();
            _awaitingDecision.TryRemove(transferId, out _); _awaitingCommit.TryRemove(transferId, out _); _awaitingChunk.TryRemove(transferId, out _);
            _fileSendGate.Release();
        }
    }

    private async Task HandleFileOfferAsync(PeerSession session, FileOfferPayload offer)
    {
        var accepted = false;
        try
        {
            if (string.IsNullOrWhiteSpace(offer.TransferId) || offer.Files is null || offer.Files.Count == 0 || offer.Files.Count > MaxFileCount || offer.Files.Any(f => f.Size < 0)) throw new InvalidDataException("文件声明无效。");
            var files = offer.Files.Select(item => new FileOfferFile(FileNameSafety.Sanitize(item.Name), item.Size)).ToList();
            var fileOffer = new FileOffer(files, offer.Clipboard);
            if (fileOffer.TotalBytes <= MaxTotalFileBytes && OfferHandler is { } handler)
                accepted = await handler(fileOffer).WaitAsync(TimeSpan.FromSeconds(OfferTimeoutSeconds), session.CancellationToken);
            if (accepted)
            {
                var context = new FileReceiveContext(fileOffer, ReceiveDirectory);
                var assigned = false;
                try
                {
                    lock (session.ReceiveLock)
                    {
                        session.CancellationToken.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(_session, session)) return;
                        var lastPercent = -1;
                        session.TransferId = offer.TransferId;
                        session.Incoming = new IncomingFileTransfer(context, session.CancellationToken, BeforeReceiveWriteAsync,
                            async (bytes, percent) =>
                            {
                                if (ReferenceEquals(_session, session) && percent != lastPercent)
                                {
                                    lastPercent = percent;
                                    ReceiveProgress?.Invoke($"接收中 {percent}%");
                                }
                                await WriteFrameAsync(session.Stream, FrameType.FileChunkAck, Body(new FileChunkAckPayload(offer.TransferId, bytes)), session.CancellationToken);
                            },
                            async (paths, bytes) =>
                            {
                                lock (session.ReceiveLock)
                                {
                                    session.CancellationToken.ThrowIfCancellationRequested();
                                    session.Incoming = null;
                                    Interlocked.Exchange(ref session.OfferPending, 0);
                                }
                                await WriteFrameAsync(session.Stream, FrameType.FileCommitted, Body(new FileDecisionPayload(offer.TransferId, true)), session.CancellationToken);
                                ReceiveProgress?.Invoke($"已接收 {paths.Count} 个文件 · {bytes / 1024.0 / 1024.0:0.##} MB");
                                FilesReceived?.Invoke(paths);
                            },
                            ex => { if (ReferenceEquals(_session, session)) LastError = ex.Message; session.Close(); });
                        assigned = true;
                    }
                }
                finally { if (!assigned) context.Dispose(); }
            }
            if (!accepted) Interlocked.Exchange(ref session.OfferPending, 0);
            await WriteFrameAsync(session.Stream, FrameType.FileDone, Body(new FileDecisionPayload(offer.TransferId, accepted)), session.CancellationToken);
        }
        catch (Exception ex) { if (ReferenceEquals(_session, session) && !session.CancellationToken.IsCancellationRequested) LastError = ex.Message; session.Close(); }
        finally { if (!accepted) Interlocked.Exchange(ref session.OfferPending, 0); }
    }

    public async Task DisconnectAsync()
    {
        PeerSession? session;
        lock (_sessionLock)
        {
            _reconnectPaused = true;
            _disconnectGeneration++;
            _connectionAttempt?.Cancel();
            session = _session;
        }
        if (session is not null)
        {
            try { await WriteFrameAsync(session.Stream, FrameType.Rejected, Body(new RejectPayload("本机主动断开。")), CancellationToken.None); } catch { }
            RetireIfCurrent(session);
        }
        RemoteName = null;
        RemoteFingerprint = null;
        SetState(PeerLinkState.Unpaired);
    }

    private async Task WriteFrameAsync(Stream stream, FrameType type, byte[] body, CancellationToken cancellationToken)
    {
        // 排队和实际写入共用同一个预算，堵塞的数据帧不能让心跳和交回永久等待。
        // 捕获流所属会话；超时时只退休这个会话，不能误伤已经重连的新会话。
        var target = _session;
        if (target is not null && !ReferenceEquals(target.Stream, stream)) target = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime?.Token ?? CancellationToken.None);
        timeout.CancelAfter(WriteTimeoutMs);
        var entered = false;
        try
        {
            await _sendGate.WaitAsync(type, timeout.Token).ConfigureAwait(false);
            entered = true;
            timeout.Token.ThrowIfCancellationRequested();
            await FrameCodec.WriteAsync(stream, type, body, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (target is not null) RetireIfCurrent(target);
            else { try { stream.Dispose(); } catch { } }
            throw;
        }
        finally { if (entered) _sendGate.Release(); }
    }

    private static byte[] Body<T>(T payload) => JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);

    private static T? Read<T>(byte[] payload)
    {
        try { return JsonSerializer.Deserialize<T>(payload, JsonOptions); } catch { return default; }
    }

    private void SetState(PeerLinkState state)
    {
        State = state;
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime?.Cancel();
        if (_session is { } session) RetireIfCurrent(session);
        try { _listener?.Stop(); } catch { }
        _identity.Dispose();
        await Task.CompletedTask;
    }

    private sealed record IdentityPayload(string Name, string Certificate, string Nonce, int FileProtocol = 0, int SecurityProtocol = 0, int InputProtocol = 0, int ClipboardImageProtocol = 0);
    private sealed record ProofPayload(string Signature, string? Code);
    private sealed record RejectPayload(string Reason);
    private sealed record TextPayload(string Text);
    private sealed record InputSignalPayload(int Mode, string? Reason, string? RequestId = null,
        InputEdge Edge = InputEdge.Off, ushort? Position = null);
    private sealed record FileChunkAckPayload(string TransferId, long ReceivedBytes);

    private sealed class PeerSession
    {
        private readonly CancellationTokenSource _lifetime = new();
        private int _closed;

        public PeerSession(TcpClient client, SslStream stream, string peerName, string peerFingerprint, int fileProtocol, int inputProtocol, int clipboardImageProtocol)
        {
            Client = client;
            Stream = stream;
            FileProtocol = fileProtocol;
            ClipboardImageProtocol = clipboardImageProtocol;
            Input = new InputSession(inputProtocol);
            PeerName = peerName;
            PeerFingerprint = peerFingerprint;
            LastSeenAt = DateTimeOffset.UtcNow;
        }

        public int FileProtocol { get; }
        public int ClipboardImageProtocol { get; }
        public InputSession Input { get; }
        public Task<bool> InputWrite = Task.FromResult(true);
        public Task<bool> InputAckWrite = Task.FromResult(true);
        public readonly object ReceiveLock = new();
        public int OfferPending;
        public IncomingFileTransfer? Incoming;
        public string? TransferId;
        public TcpClient Client { get; }
        public SslStream Stream { get; }
        public string PeerName { get; }
        public string PeerFingerprint { get; }
        public DateTimeOffset LastSeenAt { get; set; }
        public CancellationToken CancellationToken => _lifetime.Token;

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _lifetime.Cancel();
            try { Stream.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
        }
    }
}
