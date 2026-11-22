using System.Runtime.InteropServices;

namespace EDM.Downloads;

/// <summary>
/// Keeps Windows from sleeping while downloads run. SetThreadExecutionState applies to the calling thread, so one
/// dedicated thread makes every call and stays alive for the lifetime of the object; the requirement is released
/// when <see cref="Wanted"/> turns false or the object is disposed (also when the thread ends with the process).
/// </summary>
public sealed class KeepAwake : IDisposable
{
    const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001;

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    readonly object _gate = new();
    readonly Thread _thread;
    bool _wanted, _disposed;
    /// <summary>What the thread last asked Windows for; lets tests and diagnostics see the effect without the OS.</summary>
    volatile bool _active;

    public KeepAwake()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "EDM keep-awake" };
        _thread.Start();
    }

    /// <summary>True while the system is being held awake.</summary>
    public bool Active => _active;

    /// <summary>Set to true while at least one download runs.</summary>
    public bool Wanted
    {
        get { lock (_gate) return _wanted; }
        set { lock (_gate) { if (_wanted == value) return; _wanted = value; Monitor.PulseAll(_gate); } }
    }

    void Loop()
    {
        bool applied = false;
        while (true)
        {
            bool want;
            lock (_gate)
            {
                while (!_disposed && _wanted == applied) Monitor.Wait(_gate);
                if (_disposed) break;
                want = _wanted;
            }
            try { SetThreadExecutionState(want ? EsContinuous | EsSystemRequired : EsContinuous); } catch { }
            applied = want; _active = want;
        }
        try { SetThreadExecutionState(EsContinuous); } catch { }
        _active = false;
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; Monitor.PulseAll(_gate); }
        _thread.Join(2000);
    }
}
