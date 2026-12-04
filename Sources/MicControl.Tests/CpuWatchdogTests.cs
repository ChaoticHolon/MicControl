using MicControl.Diagnostics;

namespace MicControl.Tests;

public sealed class CpuWatchdogTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    [Fact]
    public void Normal_WhileIdle()
    {
        var watchdog = new CpuWatchdog(busyCores: 1, busyChecksBeforeRunaway: 3);
        var cpu = TimeSpan.Zero;

        for (var i = 0; i < 20; i++)
        {
            cpu += TimeSpan.FromMilliseconds(50);
            Assert.Equal(CpuWatchdogState.Normal, watchdog.Check(cpu, Interval * i));
        }
    }

    [Fact]
    public void Runaway_AfterConsecutiveBusyChecks()
    {
        var watchdog = new CpuWatchdog(busyCores: 1, busyChecksBeforeRunaway: 3);

        Assert.Equal(CpuWatchdogState.Normal, watchdog.Check(TimeSpan.Zero, TimeSpan.Zero));
        Assert.Equal(CpuWatchdogState.Busy, watchdog.Check(Interval * 1.5, Interval));
        Assert.Equal(1.5, watchdog.Cores, 3);
        Assert.Equal(CpuWatchdogState.Busy, watchdog.Check(Interval * 3, Interval * 2));
        Assert.Equal(CpuWatchdogState.Runaway, watchdog.Check(Interval * 4.5, Interval * 3));
        Assert.Equal(3, watchdog.BusyChecks);
    }

    [Fact]
    public void ShortBurst_ResetsTheCount()
    {
        var watchdog = new CpuWatchdog(busyCores: 1, busyChecksBeforeRunaway: 3);
        watchdog.Check(TimeSpan.Zero, TimeSpan.Zero);
        watchdog.Check(Interval, Interval);
        watchdog.Check(Interval * 2, Interval * 2);

        // One quiet interval (e.g. a burst of device changes ended).
        Assert.Equal(CpuWatchdogState.Normal, watchdog.Check(Interval * 2, Interval * 3));
        Assert.Equal(0, watchdog.BusyChecks);
        Assert.Equal(CpuWatchdogState.Busy, watchdog.Check(Interval * 3, Interval * 4));
    }

    [Fact]
    public void ClockNotMoving_IsIgnored()
    {
        var watchdog = new CpuWatchdog(busyCores: 1, busyChecksBeforeRunaway: 2);
        watchdog.Check(TimeSpan.Zero, Interval);

        Assert.Equal(CpuWatchdogState.Normal, watchdog.Check(Interval * 10, Interval));
        Assert.Equal(CpuWatchdogState.Normal, watchdog.Check(Interval * 10, Interval * 2));
    }

    [Fact]
    public void LongSleep_NeverLooksBusy()
    {
        var watchdog = new CpuWatchdog(busyCores: 1, busyChecksBeforeRunaway: 2);
        watchdog.Check(TimeSpan.Zero, TimeSpan.Zero);

        // The timer fires late after hibernation: a lot of clock time, little CPU.
        Assert.Equal(CpuWatchdogState.Normal, watchdog.Check(TimeSpan.FromSeconds(2), TimeSpan.FromHours(8)));
        Assert.True(watchdog.Cores < 0.01);
    }
}
