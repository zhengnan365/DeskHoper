namespace MonitorSwitch.Services;

// One instance per accepted input request. Only the negotiated snapshot protocol
// renews this lease. Clipboard and file traffic must never keep held keys alive.
internal sealed class InputReceiveLease(TimeProvider? clock = null)
{
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(3);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private long _lastSnapshot = (clock ?? TimeProvider.System).GetTimestamp();
    private bool _ended;

    internal bool Renew()
    {
        lock (_gate)
        {
            if (_ended || Remaining <= TimeSpan.Zero) return false;
            _lastSnapshot = _clock.GetTimestamp();
            return true;
        }
    }

    private TimeSpan Remaining => SilenceLimit - _clock.GetElapsedTime(_lastSnapshot);

    internal void End()
    {
        lock (_gate) _ended = true;
    }

    internal async Task<bool> WaitForExpiryAsync(CancellationToken token)
    {
        while (true)
        {
            TimeSpan remaining;
            lock (_gate)
            {
                if (_ended) return false;
                remaining = Remaining;
                if (remaining <= TimeSpan.Zero)
                {
                    _ended = true;
                    return true;
                }
            }
            await Task.Delay(remaining, _clock, token);
        }
    }
}
