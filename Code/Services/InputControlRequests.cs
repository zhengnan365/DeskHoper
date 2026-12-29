namespace MonitorSwitch.Services;

/// An acknowledgement authorizes exactly one still-current request, never a cancelled request.
internal sealed class InputControlRequests(TimeProvider? clock = null)
{
    internal static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(3);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private long _generation;
    private long _startedAt;
    private string? _pending;
    internal bool HasPending { get { lock (_gate) return _pending is not null; } }
    internal (long Generation, string Id) Begin()
    {
        lock (_gate)
        {
            _generation++;
            _startedAt = _clock.GetTimestamp();
            _pending = Guid.NewGuid().ToString("N");
            return (_generation, _pending);
        }
    }
    internal long Invalidate()
    {
        lock (_gate) { _pending = null; return ++_generation; }
    }
    internal bool IsCurrent(long generation) { lock (_gate) return generation == _generation; }

    internal async Task<bool> WaitForTimeoutAsync(long generation, CancellationToken token)
    {
        while (true)
        {
            TimeSpan remaining;
            lock (_gate)
            {
                // An old timeout must not tear down an acknowledged or a newer request.
                if (generation != _generation || _pending is null) return false;
                remaining = AckTimeout - _clock.GetElapsedTime(_startedAt);
                if (remaining <= TimeSpan.Zero)
                {
                    _pending = null;
                    _generation++;
                    return true;
                }
            }
            await Task.Delay(remaining, _clock, token);
        }
    }

    internal bool TryAccept(string? id, out long generation)
    {
        lock (_gate)
        {
            generation = _generation;
            if (string.IsNullOrEmpty(id) || !string.Equals(_pending, id, StringComparison.Ordinal)) return false;
            if (_clock.GetElapsedTime(_startedAt) >= AckTimeout) return false;
            _pending = null;
            return true;
        }
    }
}
