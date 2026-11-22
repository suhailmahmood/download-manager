using System.Diagnostics;

namespace EDM.Transfers;

/// <summary>Token-bucket style limiter shared by every connection of every job.</summary>
public sealed class SpeedLimiter
{
    readonly object _gate = new();
    long _bytesPerSec;
    long _next; // Stopwatch timestamp when the "pipe" is free again

    public long BytesPerSecond
    {
        get => Volatile.Read(ref _bytesPerSec);
        set
        {
            value = Math.Max(0, value);
            CancellationTokenSource old;
            lock (_gate)
            {
                if (value == _bytesPerSec) return;
                Volatile.Write(ref _bytesPerSec, value);
                _next = 0; // reservations made at the old rate no longer apply
                old = _wake; _wake = new();
            }
            // sleeping waiters re-reserve at the new rate; off this thread, because cancelling can run their code inline.
            // Disposing after Cancel is safe: a waiter that still holds the old token sees it canceled.
            Task.Run(() => { old.Cancel(); old.Dispose(); });
        }
    }

    CancellationTokenSource _wake = new();

    public bool Enabled => BytesPerSecond > 0;

    /// <summary>Another limiter every byte must also pass (a per-download cap chained to the global one).</summary>
    public SpeedLimiter? Parent { get; init; }

    /// <summary>Waits until <paramref name="bytes"/> may pass this limiter and its parents; completes at once when none of them has a limit.</summary>
    public ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        for (var l = this; l != null; l = l.Parent)
            if (l.Enabled) return WaitCoreAsync(bytes, ct);
        return ValueTask.CompletedTask;
    }

    async ValueTask WaitCoreAsync(int bytes, CancellationToken ct)
    {
        if (Parent != null) await Parent.WaitAsync(bytes, ct).ConfigureAwait(false);
        while (true)
        {
            long wait; CancellationToken wake;
            lock (_gate)
            {
                long rate = _bytesPerSec;
                if (rate <= 0) return;
                long now = Stopwatch.GetTimestamp();
                long burst = Stopwatch.Frequency / 10; // allow 100 ms of slack so bursts don't reset the clock
                if (_next < now - burst) _next = now - burst;
                wait = _next - now;
                _next += (long)(bytes * (double)Stopwatch.Frequency / rate);
                wake = _wake.Token;
            }
            if (wait <= 0) return;
            using var link = CancellationTokenSource.CreateLinkedTokenSource(ct, wake);
            try { await Task.Delay(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency), link.Token).ConfigureAwait(false); return; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } // the rate changed: reserve again
        }
    }
}
