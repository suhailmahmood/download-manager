namespace EDM.Transfers;

/// <summary>
/// Stall watchdog of one connection. <see cref="Token"/> is canceled when a read stays armed for longer than the
/// limit without returning. Arming is two plain writes per read; a coarse timer does the checking.
/// </summary>
sealed class StallWatch : IDisposable
{
    readonly CancellationTokenSource _cts;
    readonly Timer _timer;
    readonly long _limitMs;
    long _deadline = long.MaxValue; // Environment.TickCount64 by which the armed read must return; MaxValue while disarmed

    public StallWatch(CancellationToken ct, TimeSpan limit)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _limitMs = Math.Max(1, (long)limit.TotalMilliseconds);
        long period = Math.Clamp(_limitMs / 4, 50, 1000);
        _timer = new Timer(static s => ((StallWatch)s!).Check(), this, period, period);
    }

    public CancellationToken Token => _cts.Token;
    public void Arm() => Volatile.Write(ref _deadline, Environment.TickCount64 + _limitMs);
    public void Disarm() => Volatile.Write(ref _deadline, long.MaxValue);

    void Check()
    {
        if (Environment.TickCount64 < Volatile.Read(ref _deadline)) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose() { _timer.Dispose(); _cts.Dispose(); }
}
