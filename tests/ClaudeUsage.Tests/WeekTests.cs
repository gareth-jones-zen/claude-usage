using System.Text.Json.Nodes;
using WinBackground;

namespace ClaudeUsage.Tests;

/// <summary>The last 7 days, the limit week and where its reset comes from, the model split, the timeout fallback.</summary>
public class WeekTests
{
    private static readonly TimeZoneInfo London = Sandbox.London;

    /// <summary>Fri 4 Dec 2026 09:00 UTC (GMT), as the probe and a statusline give it: epoch seconds.</summary>
    private static readonly long FridayReset = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    /// <summary>What a one-word headless run writes with --output-format stream-json --verbose (trimmed).</summary>
    private static string Stream(long resetsAt, string utilization = "0.56") =>
        "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"x\",\"model\":\"claude-haiku-4-5\"}\n"
        + "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Hi!\"}]}}\n"
        + "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\",\"resetsAt\":1796256600,\"rateLimitType\":\"five_hour\","
        + "\"unifiedWindows\":{\"five_hour\":{\"utilization\":0.12,\"resetsAt\":1796256600,\"status\":\"allowed\"},"
        + "\"seven_day\":{\"utilization\":" + utilization + ",\"resetsAt\":" + resetsAt + ",\"status\":\"allowed\"}}}}\n"
        + "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"Hi!\"}\n";

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute = 0) =>
        WeekLimit.Instant(new DateTime(year, month, day, hour, minute, 0), London);

    [Fact]
    public void The_week_is_today_and_the_six_days_before()
    {
        Assert.Equal((new DateOnly(2026, 11, 26), new DateOnly(2026, 12, 2)), Report.WeekRange(new DateOnly(2026, 12, 2)));
        Assert.Equal((new DateOnly(2026, 11, 25), new DateOnly(2026, 12, 1)), Report.WeekRange(new DateOnly(2026, 12, 1)));
        Assert.Equal((new DateOnly(2026, 12, 28), new DateOnly(2027, 1, 3)), Report.WeekRange(new DateOnly(2027, 1, 3)));
    }

    [Theory]
    // now (London, Dec: GMT)   from                 next                 since       until
    [InlineData("2026-12-02 12:00", "2026-11-26 18:00", "2026-12-03 18:00", "2026-11-27", "2026-12-02")]
    [InlineData("2026-12-03 17:59", "2026-11-26 18:00", "2026-12-03 18:00", "2026-11-27", "2026-12-03")]
    [InlineData("2026-12-03 18:00", "2026-12-03 18:00", "2026-12-10 18:00", "2026-12-04", "2026-12-04")]
    [InlineData("2026-12-04 10:00", "2026-12-03 18:00", "2026-12-10 18:00", "2026-12-04", "2026-12-04")]
    public void The_limit_week_starts_at_the_last_reset(string now, string from, string next, string since, string until)
    {
        static DateTime T(string s) => DateTime.ParseExact(s, "yyyy-MM-dd HH:mm", null);
        var window = WeekLimit.Window(WeekLimit.ParseWeekResets("Thu 18:00"), WeekLimit.Instant(T(now), London), London);
        Assert.Equal(WeekLimit.Instant(T(from), London), window.From);
        Assert.Equal(WeekLimit.Instant(T(next), London), window.Next);
        Assert.Equal("Etc/GMT-6", window.Zone);
        Assert.Equal(DateOnly.Parse(since), window.Since);
        Assert.Equal(DateOnly.Parse(until), window.Until);
        Assert.Equal("week_resets", window.Source);
    }

    [Fact]
    public void The_reset_zone_puts_the_reset_hour_at_midnight()
    {
        Assert.Equal("Etc/GMT-6", WeekLimit.Zone(new DateTimeOffset(2026, 12, 3, 18, 0, 0, TimeSpan.Zero)).Name);
        Assert.Equal("Etc/GMT+6", WeekLimit.Zone(new DateTimeOffset(2026, 12, 3, 6, 0, 0, TimeSpan.Zero)).Name);
        Assert.Equal("Etc/GMT+9", WeekLimit.Zone(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero)).Name);
        Assert.Equal("UTC", WeekLimit.Zone(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero)).Name);
        Assert.Equal("Etc/GMT-12", WeekLimit.Zone(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)).Name);
        // A reset a few seconds off the hour is taken to the nearest hour.
        Assert.Equal("Etc/GMT+9", WeekLimit.Zone(new DateTimeOffset(2026, 12, 4, 8, 59, 58, TimeSpan.Zero)).Name);

        // 18:00 in summer (BST) is 17:00 UTC.
        var thu = WeekLimit.ParseWeekResets("Thu 18:00");
        Assert.Equal("Etc/GMT-7", WeekLimit.Window(thu, At(2027, 7, 2, 12), London).Zone);
        // The week after the spring change (28 Mar 2027): BST.
        Assert.Equal("Etc/GMT-7", WeekLimit.Window(thu, At(2027, 4, 2, 12), London).Zone);
        // The week that holds it began in GMT.
        Assert.Equal("Etc/GMT-6", WeekLimit.Window(thu, At(2027, 3, 28, 12), London).Zone);
        // 01:00 on 28 Mar 2027 doesn't happen in London: the hour after (02:00 BST, 01:00 UTC).
        var sunday = WeekLimit.Window(WeekLimit.ParseWeekResets("Sun 01:00"), At(2027, 3, 28, 12), London);
        Assert.Equal(new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero), sunday.From);
        // 01:00 on 31 Oct 2027 happens twice: the first (BST, 00:00 UTC).
        var autumn = WeekLimit.Window(WeekLimit.ParseWeekResets("Sun 01:00"), At(2027, 10, 31, 12), London);
        Assert.Equal(new DateTimeOffset(2027, 10, 31, 0, 0, 0, TimeSpan.Zero), autumn.From);
        Assert.Equal("UTC", autumn.Zone);
    }

    [Fact]
    public void A_read_reset_is_rolled_forward_to_the_week_now()
    {
        var reading = new LimitReading(DateTimeOffset.FromUnixTimeSeconds(FridayReset), 56, At(2026, 12, 2, 22, 52), WeekLimit.Probe);
        var window = WeekLimit.Window(reading, At(2026, 12, 2, 22, 52));
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero), window.From);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero), window.Next);
        Assert.Equal("Etc/GMT+9", window.Zone);
        Assert.Equal(new DateOnly(2026, 11, 27), window.Since);
        Assert.Equal(new DateOnly(2026, 12, 2), window.Until);
        // No session since: a reset in the past moves on in 7-day steps.
        var later = WeekLimit.Window(reading, At(2026, 12, 12, 8));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), later.Next);
        Assert.Equal(new DateOnly(2026, 12, 11), later.Since);
        // The reset instant itself begins the new week.
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero), WeekLimit.Window(reading, new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero)).Next);
    }

    [Theory]
    [InlineData("Thu 18:00", DayOfWeek.Thursday, 18)]
    [InlineData("thursday 18:00", DayOfWeek.Thursday, 18)]
    [InlineData("FRI 9:00", DayOfWeek.Friday, 9)]
    public void Week_resets_is_read_strictly(string text, DayOfWeek day, int hour) =>
        Assert.Equal(new WeekResets(day, hour), WeekLimit.ParseWeekResets(text));

    [Theory]
    [InlineData("Thu 18:30", "on the hour")]
    [InlineData("Thx 18:00", "isn't a day")]
    [InlineData("18:00", "a day and a time")]
    [InlineData("Thu 25:00", "isn't a time")]
    public void Week_resets_that_cant_be_read_is_a_settings_error(string text, string says)
    {
        using var box = new Sandbox($"week_resets = \"{text}\"\n");
        Assert.Equal(2, box.Run("run"));
        Assert.Contains("week_resets", box.Err.ToString());
        Assert.Contains(says, box.Err.ToString());
    }

    [Fact]
    public void Model_rows_carry_share_and_the_split()
    {
        using var box = new Sandbox();
        var config = Config.Load(box.ConfigPath, box.Host().Env);
        static ModelCost M(string model, double cost) => new(model, cost, 10);
        var sessions = new List<SessionCost>
        {
            new("a", "p", 7, 30, [M("opus", 6), M("haiku", 1)]),
            new("b", "p", 3, 10, [M("fable", 3)]),
            new("c", "p", 0.004, 10, [M("sonnet", 0.004)]),
        };
        var kinds = new Dictionary<string, SessionInfo> { ["a"] = new("cli", "C:\\x"), ["b"] = new("sdk-cli", "C:\\x"), ["c"] = new("cli", "C:\\x") };
        var period = Report.Period(config, "p", sessions, s => kinds[s.SessionId]);
        var rows = ((JsonArray)period["by_model"]!).Select(r => (JsonObject)r!).ToDictionary(r => (string)r["model"]!);
        Assert.Equal(0.6, rows["opus"]["share"]!.GetValue<double>(), 3);
        Assert.Equal(0.3, rows["fable"]["share"]!.GetValue<double>(), 3);
        Assert.Equal(1.0, rows.Values.Sum(r => r["share"]!.GetValue<double>()), 2);
        Assert.Equal(6.0, rows["opus"]["interactive"]!.GetValue<double>(), 2);
        Assert.Equal(0.0, rows["opus"]["unattended"]!.GetValue<double>(), 2);
        Assert.Equal(3.0, rows["fable"]["unattended"]!.GetValue<double>(), 2);
        Assert.All(rows.Values, r => Assert.Equal(r["cost"]!.GetValue<double>(), r["interactive"]!.GetValue<double>() + r["unattended"]!.GetValue<double>(), 2));

        var nothing = Report.Period(config, "p", [new("z", "p", 0, 0, [M("opus", 0)])], _ => new("cli", "C:\\x"));
        Assert.Equal(0.0, nothing["by_model"]![0]!["share"]!.GetValue<double>());

        Report.AddUsedShares(period, 55);
        Assert.Equal(33.0, rows["opus"]["used_share"]!.GetValue<double>(), 1);
        Assert.Equal(16.5, rows["fable"]["used_share"]!.GetValue<double>(), 1);
    }

    /// <summary>Every key a 0.1.0 reader could use.</summary>
    private static readonly string[] OldKeys = ["written", "tool", "ccusage", "prices", "cost_is", "today", "months"];

    private static readonly string[] PeriodKeys =
        ["period", "cost", "tokens", "sessions", "interactive", "unattended", "by_kind", "by_group", "by_entrypoint", "by_model", "other_folders"];

    [Fact]
    public void A_run_writes_week_and_limit_week()
    {
        // Friday 27 Nov 2026 16:00 (GMT); the limit resets Thursdays at 18:00.
        using var box = new Sandbox("week_resets = \"Thu 18:00\"\n");
        box.Log("p", "s1", "cli", @"C:\work");
        box.Log("p", "s2", "sdk-cli", @"C:\work");
        box.Answer = line => line.Contains("--since 20261121 --until 20261127")
            ? new ProcessResult(0, Sandbox.Sessions(("s1", "p", 6, 60, "claude-opus-5-5"), ("s2", "p", 4, 40, "claude-fable-5-2")), "")
            : line.Contains("--timezone")
                ? new ProcessResult(0, Sandbox.Sessions(("s1", "p", 2, 20, "claude-opus-5-5")), "")
                : new ProcessResult(0, Sandbox.Sessions(), "");
        Assert.Equal(0, box.Run("run"));

        Assert.Contains("claude session --json --since 20261121 --until 20261127 --offline", box.Calls);
        Assert.Contains("claude session --json --since 20261127 --until 20261127 --timezone Etc/GMT-6 --offline", box.Calls);
        var report = box.Report();
        Assert.All(OldKeys, k => Assert.True(report.ContainsKey(k), k));
        var week = (JsonObject)report["week"]!;
        Assert.All(PeriodKeys, k => Assert.True(week.ContainsKey(k), k));
        Assert.Equal("2026-11-21", (string?)week["from"]);
        Assert.Equal("2026-11-27", (string?)week["to"]);
        Assert.Equal(10.0, week["cost"]!.GetValue<double>(), 2);
        Assert.Equal(0.6, week["by_model"]![0]!["share"]!.GetValue<double>(), 3);
        Assert.Equal(4.0, week["by_model"]![1]!["unattended"]!.GetValue<double>(), 2);
        var limit = (JsonObject)report["limit_week"]!;
        Assert.Equal("Thu 18:00", (string?)limit["resets"]);
        Assert.Equal("week_resets", (string?)limit["resets_from"]);
        Assert.Equal("2026-11-26T18:00", (string?)limit["from"]);
        Assert.Equal("2026-12-03T18:00", (string?)limit["next"]);
        Assert.Equal("Etc/GMT-6", (string?)limit["zone"]);
        Assert.False(limit.ContainsKey("used"));
        Assert.Equal(2.0, limit["cost"]!.GetValue<double>(), 2);
        Assert.Contains("last 7 days $10.00 (Opus 60.0%, Fable 40.0%)", box.Out.ToString());
        // No reset known: no probe either, as nothing was ever read.
        Assert.Empty(box.Claude.Calls);

        using var plain = new Sandbox();
        Assert.Equal(0, plain.Run("run"));
        Assert.False(plain.Report().ContainsKey("limit_week"));
        Assert.True(plain.Report().ContainsKey("week"));
        Assert.Empty(plain.Claude.Calls);
    }

    [Fact]
    public void The_probe_reads_the_seven_day_window_and_anything_else_is_unknown()
    {
        var now = At(2026, 12, 2, 22, 52);
        var reading = WeekLimit.ParseProbe(Stream(FridayReset), now)!;
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(FridayReset), reading.ResetsAt);
        Assert.Equal(56.0, reading.UsedPercent);
        Assert.Equal("probe", reading.Source);

        Assert.Null(WeekLimit.ParseProbe("", now));
        Assert.Null(WeekLimit.ParseProbe("not json rate_limit_event\n", now));
        Assert.Null(WeekLimit.ParseProbe(Stream(FridayReset).Replace("seven_day", "weekly"), now));
        Assert.Null(WeekLimit.ParseProbe(Stream(FridayReset * 1000), now));   // milliseconds: a changed meaning
        Assert.Null(WeekLimit.ParseProbe(Stream(FridayReset).Replace("\"resetsAt\":" + FridayReset, "\"resetsAt\":\"soon\""), now));
        // A utilization it can't read leaves the percentage unknown, not the reset.
        Assert.Null(WeekLimit.ParseProbe(Stream(FridayReset, "\"high\""), now)!.UsedPercent);
    }

    [Fact]
    public void Limits_runs_the_probe_and_stores_what_it_read_for_the_run()
    {
        using var box = new Sandbox { Now = new DateTime(2026, 12, 2, 22, 52, 0), ProbeAnswer = new Completed(0, Stream(FridayReset), "") };
        Assert.Equal(0, box.Run("limits"));
        Assert.Contains("the weekly limit resets Fri 4 Dec 09:00; 56% used", box.Out.ToString());
        var call = Assert.Single(box.Claude.Calls);
        Assert.Equal(@"C:\fake\claude.cmd", call.Exe);
        Assert.Equal(["-p", "--model", "haiku", "--output-format", "stream-json", "--verbose", "--tools", ""], call.Args);
        Assert.Equal("hi", call.Input);
        Assert.Equal("1", call.Env["CLAUDE_HEADLESS"]);
        Assert.Equal(box.ClaudeDir, call.Env["CLAUDE_CONFIG_DIR"], ignoreCase: true);
        Assert.Equal(TimeSpan.FromSeconds(60), call.Timeout);
        var stored = (JsonObject)Cli.LoadState(Path.Combine(box.Root, "state.json"))["limits"]!;
        Assert.Equal(FridayReset, stored["resets_at"]!.GetValue<long>());
        Assert.Equal(56.0, stored["used"]!.GetValue<double>());

        box.Answer = line => line.Contains("--timezone")
            ? new ProcessResult(0, Sandbox.Sessions(("s1", "p", 3, 30, "claude-opus-5-5"), ("s2", "p", 1, 10, "claude-fable-5-2")), "")
            : new ProcessResult(0, Sandbox.Sessions(), "");
        Assert.Equal(0, box.Run("run"));
        Assert.Contains("claude session --json --since 20261127 --until 20261202 --timezone Etc/GMT+9 --offline", box.Calls);
        var limit = (JsonObject)box.Report()["limit_week"]!;
        Assert.Equal("probe", (string?)limit["resets_from"]);
        Assert.Equal("Fri 09:00", (string?)limit["resets"]);
        Assert.Contains("\"zone\": \"Etc/GMT+9\"", File.ReadAllText(box.Output));
        Assert.Equal("2026-11-27T09:00", (string?)limit["from"]);
        Assert.Equal(56.0, limit["used"]!.GetValue<double>());
        Assert.Equal("2026-12-02T22:52:00", (string?)limit["used_read"]);
        Assert.Equal(42.0, limit["by_model"]![0]!["used_share"]!.GetValue<double>(), 1);
        Assert.Equal(14.0, limit["by_model"]![1]!["used_share"]!.GetValue<double>(), 1);
        // Not probed again before the reset.
        Assert.Single(box.Claude.Calls);
    }

    [Fact]
    public void A_probe_without_the_window_stores_nothing_and_no_claude_is_a_failure()
    {
        using var box = new Sandbox { ProbeAnswer = new Completed(0, "{\"type\":\"result\",\"result\":\"Hi\"}\n", "") };
        Assert.Equal(0, box.Run("limits"));
        Assert.Contains("didn't report a weekly limit", box.Out.ToString());
        Assert.Contains("unless week_resets is set", box.Out.ToString());
        Assert.Null(Cli.LoadState(Path.Combine(box.Root, "state.json"))["limits"]);

        using var signedOut = new Sandbox();
        Assert.Equal(0, signedOut.Run("limits"));
        Assert.Contains("Claude exited 1 without saying the weekly limit (Not logged in). Nothing stored", signedOut.Out.ToString());

        using var none = new Sandbox();
        var host = none.Host();
        var noClaude = new CliHost
        {
            Out = host.Out, Err = host.Err, Env = host.Env, Now = host.Now, Zone = host.Zone, Start = host.Start, Notify = host.Notify,
            ProgramDir = host.ProgramDir, Lock = false, Claude = host.Claude, FindClaude = () => null,
        };
        Assert.Equal(1, Cli.Run(["--config", none.ConfigPath, "limits"], noClaude));
        Assert.Contains("isn't on the PATH", none.Err.ToString());
    }

    [Fact]
    public void A_run_probes_again_once_the_stored_reset_has_passed_and_once_a_day_at_most()
    {
        // Stored last week (Fri 27 Nov 09:00 reset); now Wed 2 Dec, so it has passed.
        using var box = new Sandbox { Now = new DateTime(2026, 12, 2, 7, 30, 0) };
        var lastWeek = FridayReset - 7 * 86400;
        Cli.SaveState(Path.Combine(box.Root, "state.json"), new JsonObject
        {
            ["limits"] = new JsonObject { ["resets_at"] = lastWeek, ["used"] = 80.0, ["read_at"] = lastWeek - 3600, ["source"] = "probe" },
        });
        // The probe fails (signed out): the run still succeeds, from the stored reset rolled forward, with no percentage.
        Assert.Equal(0, box.Run("run"));
        Assert.Single(box.Claude.Calls);
        var limit = (JsonObject)box.Report()["limit_week"]!;
        Assert.Equal("2026-11-27T09:00", (string?)limit["from"]);
        Assert.False(limit.ContainsKey("used"));
        Assert.Contains("limits: claude exited 1", File.ReadAllText(Path.Combine(box.Root, "log.txt")));
        // Not again the same day.
        Assert.Equal(0, box.Run("run"));
        Assert.Single(box.Claude.Calls);
        // The next day it is, and this time it reads a new reset.
        box.Now = box.Now.AddDays(1);
        box.ProbeAnswer = new Completed(0, Stream(FridayReset), "");
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(2, box.Claude.Calls.Count);
        Assert.Equal(56.0, box.Report()["limit_week"]!["used"]!.GetValue<double>());
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(2, box.Claude.Calls.Count);
    }

    [Fact]
    public void A_statusline_record_under_an_hour_old_is_read_first()
    {
        using var box = new Sandbox("limits_file = \"limits.json\"\n") { Now = new DateTime(2026, 12, 2, 22, 52, 0) };
        var record = Path.Combine(box.Root, "limits.json");
        var readAt = At(2026, 12, 2, 22, 40).ToUnixTimeSeconds();
        File.WriteAllText(record, "{\"read_at\": " + readAt + ".42, \"rate_limits\": {\"five_hour\": {\"used_percentage\": 11, \"resets_at\": 1796256600}, "
                                  + "\"seven_day\": {\"used_percentage\": 55, \"resets_at\": " + FridayReset + "}}}");
        Assert.Equal(0, box.Run("run"));
        var limit = (JsonObject)box.Report()["limit_week"]!;
        Assert.Equal("statusline", (string?)limit["resets_from"]);
        Assert.Equal(55.0, limit["used"]!.GetValue<double>());
        Assert.Equal("2026-12-02T22:40:00", (string?)limit["used_read"]);
        Assert.Empty(box.Claude.Calls);
        // Kept, so the next run has it when the record has gone stale.
        Assert.Equal("statusline", (string?)Cli.LoadState(Path.Combine(box.Root, "state.json"))["limits"]!["source"]);

        // Two hours old, nothing stored, no setting: no limit week, and no probe.
        using var stale = new Sandbox("limits_file = \"limits.json\"\n") { Now = new DateTime(2026, 12, 3, 0, 41, 0) };
        File.WriteAllText(Path.Combine(stale.Root, "limits.json"), File.ReadAllText(record));
        Assert.Equal(0, stale.Run("run"));
        Assert.False(stale.Report().ContainsKey("limit_week"));
        Assert.Empty(stale.Claude.Calls);

        // A record of another shape is no record.
        using var odd = new Sandbox("limits_file = \"limits.json\"\n") { Now = new DateTime(2026, 12, 2, 22, 52, 0) };
        File.WriteAllText(Path.Combine(odd.Root, "limits.json"), "{\"read_at\": " + readAt + ", \"rate_limits\": {\"weekly\": {}}}");
        Assert.Equal(0, odd.Run("run"));
        Assert.False(odd.Report().ContainsKey("limit_week"));
    }

    [Fact]
    public void A_timeout_with_fetched_prices_is_tried_again_with_the_built_in_ones()
    {
        using var box = new Sandbox("offline = false\n");
        box.Answer = line => line.Contains("--offline") ? new ProcessResult(0, Sandbox.Sessions(), "") : throw new TimeoutException("hung");
        Assert.Equal(0, box.Run("run"));
        Assert.Equal("ccusage's built-in", (string?)box.Report()["prices"]);
        Assert.Equal(1, box.Calls.Count(c => c.StartsWith("claude session") && !c.Contains("--offline")));
        Assert.Contains("ccusage didn't answer in 60 s with fetched prices; using its built-in prices for this run",
            File.ReadAllText(Path.Combine(box.Root, "log.txt")));
        // The fetched-price call had 60 s; the built-in ones three minutes.
        var sessions = box.Calls.Select((c, i) => (c, i)).Where(p => p.c.StartsWith("claude session")).ToList();
        Assert.Equal(TimeSpan.FromSeconds(60), box.Timeouts[sessions[0].i]);
        Assert.All(sessions.Skip(1), p => Assert.Equal(TimeSpan.FromMinutes(3), box.Timeouts[p.i]));
        Assert.Matches(@"ccusage 20\.1\.2, 5 calls in \d+ s\. Written to", File.ReadAllText(Path.Combine(box.Root, "log.txt")));
    }

    [Fact]
    public void Show_prints_the_week_and_limit_week_blocks()
    {
        using var box = new Sandbox { Now = new DateTime(2026, 12, 2, 22, 52, 0), ProbeAnswer = new Completed(0, Stream(FridayReset), "") };
        Assert.Equal(0, box.Run("limits"));
        box.Answer = _ => new ProcessResult(0, Sandbox.Sessions(("s1", "p", 626, 30, "claude-opus-5-5"), ("s2", "p", 373.6, 10, "claude-fable-5-2"),
            ("s3", "p", 0.4, 10, "claude-haiku-4-5")), "");
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(0, box.Run("show"));
        var shown = box.Out.ToString();
        Assert.Contains("7 days to 2 Dec", shown);
        Assert.Contains("Last 7 days (26 Nov to 2 Dec) by model", shown);
        Assert.Contains("Limit week (since Fri 27 Nov 09:00; resets Fri 4 Dec 09:00; 56% used at Wed 2 Dec 22:52): $1,000.00, by model", shown);
        Assert.Contains("Of limit", shown);
        Assert.Matches(@"claude-opus-5-5\s+\$626\.00\s+62\.6%", shown);
        Assert.Matches(@"others \(1\)\s+\$0\.40\s+0\.0%", shown);
        Assert.DoesNotContain("claude-haiku-4-5", shown);
        Assert.Contains("Shares are of cost at API prices, this PC's Claude Code only.", shown);
        Assert.Contains("2026-12 by model:", shown);

        // A 0.1.0 report still shows: no week, no error.
        using var old = new Sandbox();
        File.WriteAllText(old.Output, "{\"written\":\"2026-11-27T07:30:04\",\"tool\":\"0.1.0\",\"ccusage\":\"20.1.2\",\"prices\":\"fetched by ccusage\","
            + "\"today\":{\"period\":\"2026-11-27\",\"cost\":1,\"tokens\":1,\"sessions\":1,\"interactive\":1,\"unattended\":0},"
            + "\"months\":[{\"period\":\"2026-11\",\"cost\":2,\"tokens\":2,\"sessions\":2,\"interactive\":2,\"unattended\":0,\"by_group\":[],"
            + "\"by_model\":[{\"model\":\"opus\",\"cost\":2,\"tokens\":2}]}]}");
        Assert.Equal(0, old.Run("show"));
        Assert.DoesNotContain("7 days", old.Out.ToString());
        Assert.Contains("opus", old.Out.ToString());
    }

    [Theory]
    [InlineData("claude-opus-5-5", "Opus")]
    [InlineData("claude-haiku-4-5-20251001", "Haiku")]
    [InlineData("claude-3-5-sonnet-20241022", "claude-3-5-sonnet-20241022")]
    [InlineData("<synthetic>", "<synthetic>")]
    public void Model_names_are_shortened_for_the_log_line(string model, string shortened) =>
        Assert.Equal(shortened, Cli.ShortModel(model));
}
