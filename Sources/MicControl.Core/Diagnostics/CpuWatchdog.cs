namespace MicControl.Diagnostics;

public enum CpuWatchdogState
{
    Normal,

    /// <summary>The process used at least the busy threshold since the last check.</summary>
    Busy,

    /// <summary>The process stayed busy for several checks in a row: something is spinning and won't stop by itself.</summary>
    Runaway,
}

/// <summary>
/// Detects a process that keeps burning CPU (a spinning render loop or retry loop) while its UI may still answer
/// pings, so <see cref="UiWatchdog"/> can't see it. Call <see cref="Check"/> on a background timer with the process's
/// total CPU time and a monotonic clock. MicControl is idle almost all the time, so a full core for minutes is never
/// normal work. Time asleep only lowers the measured use, so sleep or hibernation never looks busy.
/// </summary>
public sealed class CpuWatchdog(double busyCores, int busyChecksBeforeRunaway)
{
    private TimeSpan? lastCpu;
    private TimeSpan lastClock;

    /// <summary>Average CPU use since the previous check, in cores (1.0 is one core fully busy).</summary>
    public double Cores { get; private set; }

    /// <summary>Consecutive checks at or above the busy threshold.</summary>
    public int BusyChecks { get; private set; }

    public CpuWatchdogState Check(TimeSpan totalCpu, TimeSpan clock)
    {
        if (lastCpu is not { } previousCpu || clock <= lastClock)
        {
            lastCpu = totalCpu;
            lastClock = clock;
            Cores = 0;
            BusyChecks = 0;
            return CpuWatchdogState.Normal;
        }

        Cores = Math.Max(0, (totalCpu - previousCpu).TotalSeconds / (clock - lastClock).TotalSeconds);
        lastCpu = totalCpu;
        lastClock = clock;
        BusyChecks = Cores >= busyCores ? BusyChecks + 1 : 0;

        return BusyChecks switch
        {
            0 => CpuWatchdogState.Normal,
            _ when BusyChecks >= busyChecksBeforeRunaway => CpuWatchdogState.Runaway,
            _ => CpuWatchdogState.Busy,
        };
    }
}
