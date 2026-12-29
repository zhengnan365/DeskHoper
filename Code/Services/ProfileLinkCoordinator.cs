namespace MonitorSwitch.Services;

public enum ProfileLinkStatus
{
    Success,
    Busy,
    PeerUnavailable,
    SwitchFailed,
    TakeoverRejected,
    TakeoverTimeout,
    TakeoverFailed,
    Disconnected,
    Cancelled
}

public enum ProfileLinkTakeoverStatus
{
    Accepted,
    Rejected,
    TimedOut,
    Disconnected,
    Cancelled,
    Failed
}

public sealed record ProfileLinkPrecheckResult(bool Available, string Reason)
{
    public static ProfileLinkPrecheckResult Ready { get; } = new(true, string.Empty);
    public static ProfileLinkPrecheckResult Unavailable(string reason) => new(false, reason);
}

public sealed record ProfileLinkSwitchResult(bool Succeeded, string? FailureReason = null)
{
    public static ProfileLinkSwitchResult Success { get; } = new(true);
    public static ProfileLinkSwitchResult Failed(string? reason = null) => new(false, string.IsNullOrWhiteSpace(reason) ? null : reason);
}

public sealed record ProfileLinkTakeoverResult(ProfileLinkTakeoverStatus Status, string Message = "")
{
    public static ProfileLinkTakeoverResult Accepted(string message = "") => new(ProfileLinkTakeoverStatus.Accepted, message);
    public static ProfileLinkTakeoverResult Rejected(string message = "") => new(ProfileLinkTakeoverStatus.Rejected, message);
    public static ProfileLinkTakeoverResult TimedOut(string message = "") => new(ProfileLinkTakeoverStatus.TimedOut, message);
    public static ProfileLinkTakeoverResult Disconnected(string message = "") => new(ProfileLinkTakeoverStatus.Disconnected, message);
    public static ProfileLinkTakeoverResult Cancelled(string message = "") => new(ProfileLinkTakeoverStatus.Cancelled, message);
    public static ProfileLinkTakeoverResult Failed(string message = "") => new(ProfileLinkTakeoverStatus.Failed, message);
}

public sealed record ProfileLinkRequest(
    string ProfileName,
    Func<CancellationToken, Task<ProfileLinkPrecheckResult>> CheckPeerAsync,
    Func<CancellationToken, Task<ProfileLinkSwitchResult>> SwitchDisplayAsync,
    Func<CancellationToken, Task<ProfileLinkTakeoverResult>> TakeOverInputAsync);

public sealed record ProfileLinkResult(ProfileLinkStatus Status, string Message, bool DisplaySwitched, bool InputTakenOver)
{
    public bool Succeeded => Status == ProfileLinkStatus.Success;
}

/// 显示器与键鼠一键联动的纯逻辑状态机：预检 -> 切换显示器 -> 确认结果 -> 发起并等待键鼠接管 -> 汇总。
/// 所有副作用都通过委托注入，方便测试，也不依赖任何界面类型。
public sealed class ProfileLinkCoordinator
{
    private int _busy;

    public bool IsBusy => Volatile.Read(ref _busy) == 1;

    public async Task<ProfileLinkResult> ExecuteAsync(ProfileLinkRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return new(ProfileLinkStatus.Busy, "已有联动切换正在进行中，已忽略本次请求", false, false);
        try
        {
            var name = string.IsNullOrWhiteSpace(request.ProfileName) ? "该配置" : request.ProfileName;
            if (cancellationToken.IsCancellationRequested)
                return new(ProfileLinkStatus.Cancelled, "已取消联动切换，未切换显示器", false, false);

            ProfileLinkPrecheckResult precheck;
            try { precheck = await request.CheckPeerAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(ProfileLinkStatus.Cancelled, "已取消联动切换，未切换显示器", false, false);
            }
            catch (Exception ex)
            {
                return new(ProfileLinkStatus.PeerUnavailable, $"对端状态检查失败，未切换显示器：{ex.Message}", false, false);
            }
            if (!precheck.Available)
                return new(ProfileLinkStatus.PeerUnavailable, string.IsNullOrWhiteSpace(precheck.Reason) ? "对端不可用，未切换显示器" : precheck.Reason, false, false);
            if (cancellationToken.IsCancellationRequested)
                return new(ProfileLinkStatus.Cancelled, "已取消联动切换，未切换显示器", false, false);

            ProfileLinkSwitchResult switchResult;
            try { switchResult = await request.SwitchDisplayAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(ProfileLinkStatus.Cancelled, "已取消联动切换，显示器切换未完成", false, false);
            }
            catch (Exception ex)
            {
                return new(ProfileLinkStatus.SwitchFailed, $"显示器切换失败，未接管键鼠：{ex.Message}", false, false);
            }
            if (!switchResult.Succeeded)
            {
                var detail = string.IsNullOrWhiteSpace(switchResult.FailureReason) ? "Windows 未完成切换" : switchResult.FailureReason;
                return new(ProfileLinkStatus.SwitchFailed, $"显示器切换失败，未接管键鼠：{detail}", false, false);
            }
            if (cancellationToken.IsCancellationRequested)
                return new(ProfileLinkStatus.Cancelled, $"已切换到{name}，但联动已取消，未接管键鼠", true, false);

            ProfileLinkTakeoverResult takeover;
            try { takeover = await request.TakeOverInputAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(ProfileLinkStatus.Cancelled, $"已切换到{name}，但联动已取消，未接管键鼠", true, false);
            }
            catch (Exception ex)
            {
                return new(ProfileLinkStatus.TakeoverFailed, $"已切换到{name}，但键鼠接管失败：{ex.Message}", true, false);
            }

            return takeover.Status switch
            {
                ProfileLinkTakeoverStatus.Accepted => new(ProfileLinkStatus.Success, $"已切换到{name}，并已接管对端键鼠", true, true),
                ProfileLinkTakeoverStatus.Rejected => new(ProfileLinkStatus.TakeoverRejected, $"已切换到{name}，但键鼠接管被拒：{ReasonOr(takeover.Message, "对端拒绝接管")}", true, false),
                ProfileLinkTakeoverStatus.TimedOut => new(ProfileLinkStatus.TakeoverTimeout, $"已切换到{name}，但键鼠接管超时，本机键鼠可用", true, false),
                ProfileLinkTakeoverStatus.Disconnected => new(ProfileLinkStatus.Disconnected, $"已切换到{name}，但对端已断线，未接管键鼠", true, false),
                ProfileLinkTakeoverStatus.Cancelled => new(ProfileLinkStatus.Cancelled, $"已切换到{name}，但联动已取消，未接管键鼠", true, false),
                _ => new(ProfileLinkStatus.TakeoverFailed, $"已切换到{name}，但键鼠接管失败：{ReasonOr(takeover.Message, "接管未能启动")}", true, false)
            };
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    private static string ReasonOr(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
