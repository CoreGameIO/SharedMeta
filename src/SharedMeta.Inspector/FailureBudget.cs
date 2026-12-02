using System.Collections.Concurrent;

namespace SharedMeta.Inspector;

/// <summary>
/// Per-minute allowance of recorded failures for one method and exception type. A bug that fails
/// every call would otherwise copy arguments and pack state on every one of them.
/// </summary>
internal sealed class FailureBudget
{
    private const int MaxKeys = 4096;

    private sealed class Window
    {
        public long Minute;
        public int Taken;
        public int Suppressed;
    }

    private readonly int _perMinute;
    private readonly Func<long> _minute;
    private readonly ConcurrentDictionary<(ushort MethodId, string ErrorType), Window> _windows = new();
    private long _suppressed;

    /// <param name="perMinute">Records per minute per key; 0 or less = no limit.</param>
    /// <param name="minuteClock">Current minute number; the process tick count by default.</param>
    public FailureBudget(int perMinute, Func<long>? minuteClock = null)
    {
        _perMinute = perMinute;
        _minute = minuteClock ?? (static () => Environment.TickCount64 / 60_000);
    }

    /// <summary>Failures counted but not recorded, since start.</summary>
    public long Suppressed => Interlocked.Read(ref _suppressed);

    /// <summary>
    /// True when this failure is recorded; <paramref name="suppressedBefore"/> is how many of the
    /// same kind were dropped since the last recorded one.
    /// </summary>
    public bool TryTake(ushort methodId, string errorType, out int suppressedBefore)
    {
        suppressedBefore = 0;
        if (_perMinute <= 0) return true;
        // Keys are methods × exception types: bounded in practice. The cap only guards against an
        // exception type minted per call; losing the windows then just restarts the counting.
        if (_windows.Count > MaxKeys) _windows.Clear();
        var window = _windows.GetOrAdd((methodId, errorType), static _ => new Window());
        var minute = _minute();
        lock (window)
        {
            if (window.Minute != minute)
            {
                window.Minute = minute;
                window.Taken = 0;
            }
            if (window.Taken >= _perMinute)
            {
                window.Suppressed++;
                Interlocked.Increment(ref _suppressed);
                return false;
            }
            window.Taken++;
            suppressedBefore = window.Suppressed;
            window.Suppressed = 0;
            return true;
        }
    }
}
