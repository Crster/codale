using Codale.Core.Agents;

namespace Codale.Core.Tests;

public sealed class RateLimitSnapshotTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 5, 21, 0, TimeSpan.Zero);

    [Fact]
    public void A_window_that_has_reset_reads_empty()
    {
        // The last reading of a finished window is not the new window's use: 25% must not outlive its reset.
        var reading = new RateLimitSnapshot
        {
            FiveHourUtilization = 0.25, FiveHourResetsAt = Now.AddMinutes(-1),
            SevenDayUtilization = 0.85, SevenDayResetsAt = Now.AddDays(2),
        }.At(Now);

        Assert.Equal(0, reading.FiveHourUtilization);
        Assert.Null(reading.FiveHourResetsAt);
        Assert.Equal(0.85, reading.SevenDayUtilization);
        Assert.Equal(Now.AddDays(2), reading.SevenDayResetsAt);
        Assert.Equal(0.85, reading.WorstUtilization);
    }

    [Fact]
    public void A_window_still_running_or_without_a_reset_time_is_kept()
    {
        var running = new RateLimitSnapshot { FiveHourUtilization = 0.25, FiveHourResetsAt = Now.AddMinutes(1) };
        Assert.Equal(running, running.At(Now));

        var undated = new RateLimitSnapshot { FiveHourUtilization = 0.25, SevenDayUtilization = 0.5 };
        Assert.Equal(undated, undated.At(Now));
    }

    [Fact]
    public void A_window_never_read_stays_unknown_after_its_reset()
    {
        var reading = new RateLimitSnapshot { FiveHourResetsAt = Now.AddMinutes(-1) }.At(Now);

        Assert.Null(reading.FiveHourUtilization);
        Assert.Null(reading.FiveHourResetsAt);
    }
}
