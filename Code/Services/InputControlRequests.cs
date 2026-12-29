namespace MonitorSwitch.Services;

/// An acknowledgement authorizes exactly one still-current request, never a cancelled request.
internal sealed class InputControlRequests
{
    private readonly object _gate = new();
    private long _generation;
    private string? _pending;
    internal bool HasPending { get { lock (_gate) return _pending is not null; } }
    internal (long Generation, string Id) Begin()
    {
        lock (_gate)
        {
            _generation++;
            _pending = Guid.NewGuid().ToString("N");
            return (_generation, _pending);
        }
    }
    internal long Invalidate()
    {
        lock (_gate) { _pending = null; return ++_generation; }
    }
    internal bool IsCurrent(long generation) { lock (_gate) return generation == _generation; }
    internal bool TryAccept(string? id, out long generation)
    {
        lock (_gate)
        {
            generation = _generation;
            if (string.IsNullOrEmpty(id) || !string.Equals(_pending, id, StringComparison.Ordinal)) return false;
            _pending = null;
            return true;
        }
    }
}
