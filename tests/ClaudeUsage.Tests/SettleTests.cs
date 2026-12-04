using WinBackground;

namespace ClaudeUsage.Tests;

/// <summary>The machine's wakes, made up: the last wake and no logon.</summary>
internal sealed class FakeWakes(Func<DateTime?> wake) : IWakeSource
{
    public DateTime? LastWakeUtc() => wake();
    public DateTime? LogonUtc() => null;
}

/// <summary>Settling.Window is one per process (from settle_minutes), so these run on their own.</summary>
[CollectionDefinition("Settling", DisableParallelization = true)]
public sealed class SettlingCollection;

/// <summary>A run just after a wake or logon (background-tools-lib's Settle): a file lock or network failure is tried
/// again quietly within settle_minutes, and counted only once they've passed.</summary>
[Collection("Settling")]
public sealed class SettleTests
{
    /// <summary>For tests that aren't about settling: never a window, whatever the machine did a moment ago.</summary>
    internal static readonly SettleOptions Off = new() { Window = TimeSpan.Zero };

    private DateTime utc = new(2026, 11, 27, 16, 0, 0, DateTimeKind.Utc);
    private readonly List<TimeSpan> waits = [];

    /// <summary>Windows' "being used by another process".</summary>
    private static IOException InUse() => new("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020));

    private SettleOptions Settling(DateTime? wokeUtc = null)
    {
        var woke = wokeUtc ?? utc.AddMinutes(-1);
        return new SettleOptions
        {
            What = "run",
            Settling = new Settling(new FakeWakes(() => woke), () => utc, TimeSpan.Zero),
            Delay = (wait, _) =>
            {
                waits.Add(wait);
                utc += wait;
                return Task.CompletedTask;
            },
        };
    }

    private static string Log(Sandbox box) => File.ReadAllText(Path.Combine(box.Root, "log.txt"));

    [Fact]
    public void A_file_in_use_just_after_waking_is_retried_quietly_and_the_run_goes_through()
    {
        using var box = new Sandbox();
        box.Settle = Settling();
        var tries = 0;
        box.Answer = _ => ++tries <= 2 ? throw InUse() : new ProcessResult(0, Sandbox.Sessions(), "");
        Assert.Equal(0, box.Run("run"));
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], waits);
        Assert.Contains("settle: held, not notified: run failed", Log(box));
        Assert.Contains("settle: run worked on try 3", Log(box));
        Assert.DoesNotContain("run failed:", Log(box));
        Assert.Empty(box.Notified);
        Assert.True(File.Exists(box.Output));
    }

    [Fact]
    public void Still_failing_after_the_window_counts_once_with_when_it_started_and_outside_it_at_once()
    {
        using var box = new Sandbox();
        box.Settle = Settling();
        box.Answer = _ => throw InUse();
        Assert.Equal(1, box.Run("run"));
        Assert.True(utc >= new DateTime(2026, 11, 27, 16, 4, 0, DateTimeKind.Utc), "kept trying until the window had passed");
        Assert.Contains("run failed: IOException: The process cannot access the file because it is being used by another process. (in ", Log(box));
        Assert.Contains("(also failing since", Log(box));
        Assert.Empty(box.Notified);   // the first failure counted: notified on the third, as before

        waits.Clear();
        using var later = new Sandbox();
        later.Settle = Settling(wokeUtc: utc.AddMinutes(-20));
        later.Answer = _ => throw InUse();
        Assert.Equal(1, later.Run("run"));
        Assert.Empty(waits);
    }

    [Fact]
    public void Retries_stop_in_time_for_the_last_try_to_finish_inside_the_tasks_time_limit()
    {
        // The task stops a run after 5 minutes and one try can take about four: nothing is held after the first minute
        // (less the next wait).
        using var box = new Sandbox("settle_minutes = 10\n");
        var elapsed = TimeSpan.Zero;
        var woke = utc.AddMinutes(-1);
        box.Settle = Cli.RunSettle(Cli.TaskTimeLimit, () => elapsed, new Settling(new FakeWakes(() => woke), () => utc, TimeSpan.Zero),
            (wait, _) =>
            {
                waits.Add(wait);
                utc += wait;
                elapsed += wait;
                return Task.CompletedTask;
            });
        box.Answer = _ => throw InUse();
        Assert.Equal(1, box.Run("run"));
        Assert.Equal([15, 30], waits.Select(w => (int)w.TotalSeconds));   // tries at 0, 15 and 45 s
        Assert.Contains("(also failing since", Log(box));
    }

    [Fact]
    public void A_run_that_slept_85_minutes_mid_retry_is_settled_from_the_new_wake_not_failed()
    {
        // 3 Dec 2026, 18:05: two calendar tools' runs started in a battery-budget blip, failed, slept 85 minutes in
        // the 15-second wait, and on waking failed again: counted, because the guard's Stopwatch counted the sleep.
        // 0.2.3: the guard counts time awake (as Task Scheduler's limit does), here on an AwakeClock over a clock that
        // sleeps in the first wait, and Settle settles again from the new wake.
        using var box = new Sandbox();
        var woke = utc.AddSeconds(-4);
        var monotonic = TimeSpan.Zero;
        using var clock = new AwakeClock(() => monotonic, tick: TimeSpan.Zero);
        box.Settle = Cli.RunSettle(Cli.TaskTimeLimit, () => clock.Elapsed, new Settling(new FakeWakes(() => woke), () => utc, TimeSpan.Zero),
            (wait, _) =>
            {
                waits.Add(wait);
                if (waits.Count == 1)
                {
                    utc += TimeSpan.FromMinutes(85);
                    monotonic += TimeSpan.FromMinutes(85);
                    woke = utc;
                }
                for (var second = TimeSpan.Zero; second < wait; second += TimeSpan.FromSeconds(1))
                {
                    monotonic += TimeSpan.FromSeconds(1);
                    var tick = clock.Elapsed;   // the clock's own tick
                }
                utc += wait;
                return Task.CompletedTask;
            });
        var tries = 0;
        box.Answer = _ => ++tries <= 2 ? throw InUse() : new ProcessResult(0, Sandbox.Sessions(), "");
        Assert.Equal(0, box.Run("run"));
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], waits);
        Assert.Contains("settle: the machine slept during the retries and woke at", Log(box));
        Assert.Contains("settle: run worked on try 3", Log(box));
        Assert.DoesNotContain("run failed:", Log(box));
        Assert.Empty(box.Notified);
        Assert.True(File.Exists(box.Output));
    }

    [Fact]
    public void Settle_minutes_0_turns_it_off_and_out_of_range_is_a_settings_error()
    {
        using var box = new Sandbox("settle_minutes = 0\n");
        box.Settle = Settling();
        box.Answer = _ => throw InUse();
        Assert.Equal(1, box.Run("run"));
        Assert.Empty(waits);

        using var bad = new Sandbox("settle_minutes = 61\n");
        Assert.Equal(2, bad.Run("run"));
        Assert.Contains("settle_minutes should be a whole number of minutes from 0 to 60", bad.Err.ToString());
    }
}
