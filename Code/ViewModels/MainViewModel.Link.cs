using MonitorSwitch.Models;
using MonitorSwitch.Services;

namespace MonitorSwitch.ViewModels;

public sealed partial class MainViewModel
{
    private readonly ProfileLinkCoordinator _profileLinkCoordinator = new();
    private readonly object _linkTakeoverGate = new();
    private LinkTakeoverAttempt? _linkTakeoverAttempt;

    private async Task ExecuteLinkedProfileAsync(ProfileViewModel profile)
    {
        if (IsSwitching)
        {
            Status = "正在切换中，已忽略本次联动请求";
            return;
        }
        if (!profile.IsConfigured)
        {
            Status = "切换配置尚未完成，请点击编辑选择显示器输入源";
            return;
        }
        IsSwitching = true;
        try
        {
            var request = new ProfileLinkRequest(
                profile.Name,
                _ => Task.FromResult(CheckLinkPeerAvailable()),
                async token =>
                {
                    var result = await SwitchProfileDisplayAsync(profile, token, keepStatusAfterRevalidate: true);
                    return result.Succeeded
                        ? ProfileLinkSwitchResult.Success
                        : ProfileLinkSwitchResult.Failed(string.IsNullOrWhiteSpace(result.FailureDetails) ? "Windows 未完成切换" : result.FailureDetails);
                },
                TakeOverInputForLinkAsync);
            var result = await _profileLinkCoordinator.ExecuteAsync(request, _lifetimeCancellation.Token);
            if (result.DisplaySwitched && !result.Succeeded)
                profile.LastSwitchResult = result.Status == ProfileLinkStatus.TakeoverRejected ? "显示器已切换，键鼠接管被拒" : "显示器已切换，键鼠未接管";
            Status = result.Message;
            InputErrorText = result.Succeeded ? null : result.Message;
        }
        finally
        {
            IsSwitching = false;
        }
    }

    private ProfileLinkPrecheckResult CheckLinkPeerAvailable()
    {
        var link = _peerLink;
        if (link is null || !link.IsConnected)
            return ProfileLinkPrecheckResult.Unavailable("对端未连接，未切换显示器");
        if (!link.SupportsInputSessions)
            return ProfileLinkPrecheckResult.Unavailable("对端版本不支持键鼠联动，未切换显示器");
        if (IsReceivingInput)
            return ProfileLinkPrecheckResult.Unavailable("正在接收对端键鼠，未切换显示器");
        if (_inputRequests.HasPending || (TakingControl && !(IsForwarding && _activeInputMode?.Mode == InputMode.LocalControlsPeer)))
            return ProfileLinkPrecheckResult.Unavailable("键鼠接管尚未结束，未切换显示器");
        return ProfileLinkPrecheckResult.Ready;
    }

    private async Task<ProfileLinkTakeoverResult> TakeOverInputForLinkAsync(CancellationToken cancellationToken)
    {
        var link = _peerLink;
        if (link is null || !link.IsConnected)
            return ProfileLinkTakeoverResult.Disconnected("对端未连接");
        if (!link.SupportsInputSessions)
            return ProfileLinkTakeoverResult.Failed("对端版本不支持键鼠联动");
        if (IsForwarding && _activeInputMode?.Mode == InputMode.LocalControlsPeer)
            return ProfileLinkTakeoverResult.Accepted("已接管对端键鼠");
        if (cancellationToken.IsCancellationRequested)
            return ProfileLinkTakeoverResult.Cancelled("键鼠联动已取消");
        if (TakingControl || IsReceivingInput)
            return ProfileLinkTakeoverResult.Failed("键鼠正在使用中，无法接管");

        var attempt = new LinkTakeoverAttempt();
        lock (_linkTakeoverGate)
        {
            if (_linkTakeoverAttempt is not null)
                return ProfileLinkTakeoverResult.Failed("已有键鼠接管请求进行中");
            _linkTakeoverAttempt = attempt;
        }
        using var registration = cancellationToken.Register(() =>
        {
            lock (_linkTakeoverGate) attempt.TryComplete(ProfileLinkTakeoverStatus.Cancelled, "键鼠联动已取消");
        });
        try
        {
            // 复用现有“选卡片 -> 释放旧会话 -> 通告模式 -> 发 Arm -> 等 Ack/Reject/超时”流程。
            await ApplyInputModeAsync((int)InputMode.LocalControlsPeer, announce: true);
            if (!attempt.HasRequest && !attempt.Task.IsCompleted)
            {
                if (IsForwarding && _activeInputMode?.Mode == InputMode.LocalControlsPeer)
                    attempt.TryComplete(ProfileLinkTakeoverStatus.Accepted, "已接管对端键鼠");
                else if (cancellationToken.IsCancellationRequested)
                    attempt.TryComplete(ProfileLinkTakeoverStatus.Cancelled, "键鼠联动已取消");
                else if (_peerLink is not { IsConnected: true })
                    attempt.TryComplete(ProfileLinkTakeoverStatus.Disconnected, "对端已断线");
                else
                    attempt.TryComplete(ProfileLinkTakeoverStatus.Failed, "键鼠接管未能启动");
            }
            var result = await attempt.Task;
            if (result.Status != ProfileLinkTakeoverStatus.Accepted)
                await ReleaseLinkTakeoverIfOwnedAsync(attempt);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            attempt.TryComplete(ProfileLinkTakeoverStatus.Cancelled, "键鼠联动已取消");
            await ReleaseLinkTakeoverIfOwnedAsync(attempt);
            return ProfileLinkTakeoverResult.Cancelled("键鼠联动已取消");
        }
        finally
        {
            lock (_linkTakeoverGate)
            {
                if (ReferenceEquals(_linkTakeoverAttempt, attempt)) _linkTakeoverAttempt = null;
            }
        }
    }

    private async Task ReleaseLinkTakeoverIfOwnedAsync(LinkTakeoverAttempt attempt)
    {
        var requestId = attempt.RequestId;
        if (requestId is null) return;
        var ownsSession = _inputId == requestId;
        var ownsPending = _inputRequests.IsCurrent(attempt.Generation) && _inputRequests.HasPending;
        if (!ownsSession && !ownsPending) return;
        await ReleaseInputCoreAsync(false);
    }

    private void AttachLinkTakeoverRequest(string requestId, long generation)
    {
        lock (_linkTakeoverGate)
        {
            if (_linkTakeoverAttempt is { HasRequest: false } attempt)
                attempt.Attach(requestId, generation);
        }
    }

    private void NotifyLinkTakeoverAccepted(string? requestId)
    {
        if (requestId is null) return;
        lock (_linkTakeoverGate)
        {
            if (_linkTakeoverAttempt is { } attempt && attempt.RequestId == requestId)
                attempt.TryComplete(ProfileLinkTakeoverStatus.Accepted, "已接管对端键鼠");
        }
    }

    private void NotifyLinkTakeoverRejected(string? requestId, string reason)
    {
        if (requestId is null) return;
        lock (_linkTakeoverGate)
        {
            if (_linkTakeoverAttempt is { } attempt && attempt.RequestId == requestId)
                attempt.TryComplete(ProfileLinkTakeoverStatus.Rejected, reason);
        }
    }

    private void NotifyLinkTakeoverTimedOut(long generation, string message)
    {
        lock (_linkTakeoverGate)
        {
            if (_linkTakeoverAttempt is { HasRequest: true } attempt && attempt.Generation == generation)
                attempt.TryComplete(ProfileLinkTakeoverStatus.TimedOut, message);
        }
    }

    private void NotifyLinkTakeoverFailed(string? requestId, string reason)
    {
        if (requestId is null) return;
        lock (_linkTakeoverGate)
        {
            if (_linkTakeoverAttempt is { } attempt && attempt.RequestId == requestId)
                attempt.TryComplete(ProfileLinkTakeoverStatus.Failed, reason);
        }
    }

    private void NotifyLinkTakeoverCancelled(string? requestId, string reason)
    {
        if (requestId is null) return;
        lock (_linkTakeoverGate)
        {
            if (_linkTakeoverAttempt is { } attempt && attempt.RequestId == requestId)
                attempt.TryComplete(ProfileLinkTakeoverStatus.Cancelled, reason);
        }
    }

    private void NotifyLinkTakeoverDisconnected()
    {
        lock (_linkTakeoverGate)
        {
            _linkTakeoverAttempt?.TryComplete(ProfileLinkTakeoverStatus.Disconnected, "对端已断线");
        }
    }

    private sealed class LinkTakeoverAttempt
    {
        private readonly TaskCompletionSource<ProfileLinkTakeoverResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ProfileLinkTakeoverResult> Task => _completion.Task;
        public string? RequestId { get; private set; }
        public long Generation { get; private set; }
        public bool HasRequest => RequestId is not null;

        public void Attach(string requestId, long generation)
        {
            RequestId = requestId;
            Generation = generation;
        }

        public bool TryComplete(ProfileLinkTakeoverStatus status, string message) =>
            _completion.TrySetResult(new ProfileLinkTakeoverResult(status, message));
    }
}
