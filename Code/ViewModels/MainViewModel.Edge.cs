using MonitorSwitch.Models;
using MonitorSwitch.Services;

namespace MonitorSwitch.ViewModels;

public sealed partial class MainViewModel
{
    private readonly EdgeHandoffService _edgeDetector = new();
    private InputEdge _handoffEdge;
    private bool _edgeSession;

    public int HandoffEdgeIndex
    {
        get => (int)_handoffEdge;
        set
        {
            if (value is < 0 or > 2 || !SetProperty(ref _handoffEdge, (InputEdge)value)) return;
            ResetEdgeHandoff();
            var edge = _handoffEdge;
            _ = TryUpdatePeerSettingsAsync(settings => settings with { HandoffEdge = edge }, "穿越方向");
        }
    }

    private bool CanStartForwarding => _edgeSession
        ? ShareMouse && _handoffEdge != InputEdge.Off
        : _activeInputMode?.Mode == InputMode.LocalControlsPeer;

    private void ClearInputSession()
    {
        _inputId = null;
        _edgeSession = false;
        _edgeDetector.Reset();
    }

    private void ResetEdgeHandoff()
    {
        _edgeDetector.Reset();
        if (_edgeSession) ObserveInputAsync(() => ReleaseInputCoreAsync(true));
    }

    // A crossing is temporary. The next connection still uses the user's selected card.
    internal void PollInputEdge()
    {
        if (_lifetimeCancellation.IsCancellationRequested || !ShareMouse || _handoffEdge == InputEdge.Off
            || _peerLink is not { IsConnected: true } link || IsSwitching || TakingControl
            || !_inputModeRelease.IsCompleted || _inputReleaseGate.CurrentCount == 0
            || (IsReceivingInput && !_edgeSession) || _activeInputMode?.Mode != InputMode.Off)
        {
            _edgeDetector.Reset();
            return;
        }

        if (_edgeDetector.Poll(_handoffEdge) is not { } position) return;
        if (!link.SupportsInputSessions)
        {
            InputErrorText = "请先将两台电脑升级到支持边缘穿越的版本。";
            return;
        }
        InputErrorText = null;
        if (IsReceivingInput)
            ObserveInputAsync(() => ReleaseInputCoreAsync(true, returnPosition: position));
        else
            ObserveInputAsync(() => BeginInputRequestAsync(link, position));
    }

    private async Task ReceiveEdgeAsync(string requestId, InputEdge from, ushort position)
    {
        var link = _peerLink;
        if (link is null || !link.SupportsInputSessions || _lifetimeCancellation.IsCancellationRequested) return;
        if (_handoffEdge == InputEdge.Off || _handoffEdge == from || !ShareMouse || _activeInputMode?.Mode != InputMode.Off)
        {
            await link.SendInputRejectAsync("穿越需要两端选择「各用各的键鼠」、共享鼠标，并配置相反的边缘。", requestId);
            return;
        }
        if (TakingControl || IsReceivingInput || IsSwitching || !_inputModeRelease.IsCompleted
            || _inputReleaseGate.CurrentCount == 0 || EdgeHandoffService.IsBusy())
        {
            await link.SendInputRejectAsync("对端正在操作，稍后可重新穿越。", requestId);
            return;
        }
        if (!EdgeHandoffService.Place(_handoffEdge, position))
        {
            await link.SendInputRejectAsync("无法在对端定位鼠标。", requestId);
            return;
        }
        _edgeDetector.Reset();
        InputErrorText = null;
        await AcceptInputAsync(link, requestId, edge: true);
    }

    private void HandlePeerStop(string requestId, ushort? position = null)
    {
        if (_inputId != requestId) return;
        var placeCursor = _edgeSession && IsForwarding;
        StopForwarding();
        StopReceiving();
        if (placeCursor && position is { } y && !EdgeHandoffService.Place(_handoffEdge, y))
            InputErrorText = "键鼠已交回，请手动移动本机光标。";
    }
}
