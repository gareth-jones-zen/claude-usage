using System.Text.Json.Nodes;

namespace ClaudeUsage.Tests;

/// <summary>0.3.0: closed months kept (a run asks ccusage 4 times, not 9), the run's deadline, the $0-model line and
/// built-in prices by default.</summary>
public class MonthsTests
{
    private static readonly ProcessResult None = new(0, Sandbox.Sessions(), "");

    /// <summary>ccusage's answer by exact range ("20261001 20261031"), nothing for any other.</summary>
    private static Func<string, ProcessResult> ByRange(params (string Range, string Json)[] answers) => line =>
    {
        foreach (var (range, json) in answers)
        {
            var parts = range.Split(' ');
            if (line.Contains($"--since {parts[0]} --until {parts[1]}", StringComparison.Ordinal))
                return new ProcessResult(0, json, "");
        }
        return None;
    };

    private static List<string> SessionCalls(Sandbox box) => [.. box.Calls.Where(c => c.StartsWith("claude session", StringComparison.Ordinal))];

    private static JsonObject Month(Sandbox box, string label) =>
        (JsonObject)((JsonArray)box.Report()["months"]!).Single(m => (string?)m!["period"] == label)!;

    private static List<string> KeptLabels(Sandbox box) =>
        [.. KeptMonths.Read(box.KeptFile).Keys.Order(StringComparer.Ordinal)];

    [Fact]
    public void Closed_months_are_kept_from_the_2nd_and_not_asked_again_with_an_identical_report()
    {
        using var box = new Sandbox(months: 6) { Now = new DateTime(2026, 12, 1, 10, 0, 0) };
        box.Log("p", "s1", "cli", @"C:\work\assistant");
        box.Log("p", "s2", "sdk-cli", @"C:\work\assistant");
        box.Answer = ByRange(("20261001 20261031", Sandbox.Sessions(("s1", "p", 10.004, 100, "claude-opus-5-5"))),
            ("20260701 20260731", Sandbox.Sessions(("s2", "p", 1.5, 15, "claude-fable-5-2"))),
            ("20261201 20261231", Sandbox.Sessions(("s1", "p", 2, 20, "claude-opus-5-5"))));

        // The first run (no kept months yet): every month asked; on 1 Dec, November is still open.
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(8, SessionCalls(box).Count);
        Assert.Contains("kept months: none yet (claude-usage-months.json isn't there): all 6 months asked of ccusage", box.LogText);
        Assert.Equal(["2026-07", "2026-08", "2026-09", "2026-10"], KeptLabels(box));
        Assert.Contains("kept months: 2026-10 kept (1 session, $10.00, ccusage 20.1.2, built-in prices): not asked of ccusage again", box.LogText);
        var first = File.ReadAllText(box.Output);
        Assert.Equal("2026-12-01T10:00:00", (string?)Month(box, "2026-10")["kept"]);
        Assert.Null(Month(box, "2026-11")["kept"]);

        // The next run: this month, November, today and the last 7 days; the same report.
        box.Calls.Clear();
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(["claude session --json --since 20261201 --until 20261231 --offline", "claude session --json --since 20261101 --until 20261130 --offline",
            "claude session --json --since 20261201 --until 20261201 --offline", "claude session --json --since 20261125 --until 20261201 --offline"], SessionCalls(box));
        Assert.Equal(first, File.ReadAllText(box.Output));
        Assert.Contains("ccusage 20.1.2, 4 calls (4 kept months not asked) in ", box.Out.ToString());
        Assert.Single(box.LogText.Split('\n'), l => l.Contains("kept months: none yet"));

        // On the 2nd, November is asked once more and kept; after that it isn't asked.
        box.Now = new DateTime(2026, 12, 2, 10, 0, 0);
        box.Calls.Clear();
        Assert.Equal(0, box.Run("run"));
        Assert.Contains("claude session --json --since 20261101 --until 20261130 --offline", SessionCalls(box));
        Assert.Equal(4, SessionCalls(box).Count);
        Assert.Contains("kept months: 2026-11 kept (0 sessions, $0.00", box.LogText);
        box.Calls.Clear();
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(3, SessionCalls(box).Count);
        Assert.Equal(["2026-07", "2026-08", "2026-09", "2026-10", "2026-11"], KeptLabels(box));
    }

    private const string Groups =
        "unattended_entrypoints = [\"cli\"]\n\n[[group]]\nname = \"Assistant\"\nfolders = ['assistant$']\n\n[[group]]\nname = \"Test runs\"\nfolders = ['[\\\\/]Temp[\\\\/]']\n";

    [Fact]
    public void Changed_groups_and_entrypoints_apply_to_kept_months_with_no_new_call()
    {
        using var box = new Sandbox();
        box.Log("p", "s1", "cli", @"C:\work\assistant");
        box.Log("p", "s2", "sdk-cli", @"C:\Users\x\AppData\Local\Temp\run1");
        box.Answer = ByRange(("20261001 20261031", Sandbox.Sessions(("s1", "p", 10, 100, "claude-opus-5-5"), ("s2", "p", 2, 20, "claude-fable-5-2"))));
        Assert.Equal(0, box.Run("run"));
        var before = (JsonArray)Month(box, "2026-10")["by_group"]!;
        Assert.Equal("Other", (string?)Assert.Single(before)!["group"]);
        Assert.Equal(2.0, Month(box, "2026-10")["unattended"]!.GetValue<double>(), 2);

        // New groups, and "cli" counted as unattended; the session logs gone too: the kept sessions carry where and how.
        box.Settings(Groups);
        Directory.Delete(Path.Combine(box.ClaudeDir, "projects"), recursive: true);
        box.Calls.Clear();
        Assert.Equal(0, box.Run("run"));
        Assert.DoesNotContain(SessionCalls(box), c => c.Contains("--since 20261001"));
        var october = Month(box, "2026-10");
        var groups = ((JsonArray)october["by_group"]!).ToDictionary(g => (string)g!["group"]!, g => g!["cost"]!.GetValue<double>());
        Assert.Equal(10.0, groups["Assistant"], 2);
        Assert.Equal(2.0, groups["Test runs"], 2);
        Assert.Equal(10.0, october["unattended"]!.GetValue<double>(), 2);
        Assert.Equal(2.0, october["interactive"]!.GetValue<double>(), 2);
    }

    [Fact]
    public void An_unreadable_file_is_moved_aside_and_every_month_asked_with_one_line()
    {
        using var box = new Sandbox();
        File.WriteAllText(box.KeptFile, "not json");
        box.Answer = ByRange(("20261001 20261031", Sandbox.Sessions(("s1", "p", 10, 100, "claude-opus-5-5"))));
        Assert.Equal(0, box.Run("run"));
        Assert.Contains("claude session --json --since 20261001 --until 20261031 --offline", SessionCalls(box));
        Assert.Single(box.LogText.Split('\n'), l => l.Contains("can't be read (not JSON"));
        Assert.Contains("; moved aside to claude-usage-months.json.unreadable: all 2 months asked of ccusage, from the logs Claude Code still has", box.LogText);
        Assert.Equal("not json", File.ReadAllText(box.KeptFile + ".unreadable"));
        Assert.Equal(["2026-10"], KeptLabels(box));
        Assert.Equal(10.0, Month(box, "2026-10")["cost"]!.GetValue<double>(), 2);
    }

    [Fact]
    public void Refresh_months_asks_for_them_all_and_never_loses_a_session_whose_logs_have_gone()
    {
        using var box = new Sandbox();
        box.Log("p", "s1", "cli", @"C:\work");
        box.Log("p", "s2", "sdk-cli", @"C:\work");
        box.Answer = ByRange(("20261001 20261031", Sandbox.Sessions(("s1", "p", 10, 100, "claude-opus-5-5"), ("s2", "p", 2, 20, "claude-fable-5-2"))));
        Assert.Equal(0, box.Run("run"));

        // Since: s2's logs deleted (ccusage no longer has it), s1's first log too (only a sub-agent's left, say), and
        // a newer ccusage prices s1 at $11.
        Directory.Delete(Path.Combine(box.ClaudeDir, "projects"), recursive: true);
        box.Answer = ByRange(("20261001 20261031", Sandbox.Sessions(("s1", "p", 11, 100, "claude-opus-5-5"))));
        box.Calls.Clear();
        Assert.Equal(0, box.Run("run", "--refresh-months"));
        Assert.Contains("claude session --json --since 20261001 --until 20261031 --offline", SessionCalls(box));
        var october = Month(box, "2026-10");
        Assert.Equal(13.0, october["cost"]!.GetValue<double>(), 2);
        Assert.Equal(2, october["sessions"]!.GetValue<int>());
        Assert.DoesNotContain((JsonArray)october["by_kind"]!, k => (string?)k!["kind"] == "unknown");
        Assert.Contains("kept months: 2026-10 read again (2 sessions, $13.00", box.LogText);

        box.Calls.Clear();
        Assert.Equal(0, box.Run("run"));
        Assert.DoesNotContain(SessionCalls(box), c => c.Contains("--since 20261001"));
        Assert.Equal(13.0, Month(box, "2026-10")["cost"]!.GetValue<double>(), 2);

        Assert.Equal(2, box.Run("show", "--refresh-months"));
    }

    [Fact]
    public void Months_outside_the_setting_are_dropped_from_the_file()
    {
        using var box = new Sandbox(months: 6);
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(["2026-06", "2026-07", "2026-08", "2026-09", "2026-10"], KeptLabels(box));
        box.Settings(months: 2);
        box.Calls.Clear();
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(["2026-10"], KeptLabels(box));
        Assert.Contains("kept months: 2026-06, 2026-07, 2026-08, 2026-09 dropped, outside months = 2", box.LogText);
        Assert.Equal(3, SessionCalls(box).Count);
    }

    [Fact]
    public void Out_of_time_is_a_clean_counted_failure_and_no_report()
    {
        // Each call takes 100 s: the first has its 3 minutes, the second the 170 s left (of 5 minutes less 30 s), the
        // third the 70 s left, which runs out.
        using var box = new Sandbox { CallTakes = TimeSpan.FromSeconds(100) };
        Assert.Equal(1, box.Run("run"));
        var sessions = box.Calls.Select((c, i) => (c, i)).Where(p => p.c.StartsWith("claude session", StringComparison.Ordinal)).Select(p => box.Timeouts[p.i]);
        Assert.Equal([180, 170, 70], sessions.Select(t => (int)t.TotalSeconds));
        const string said = "ran out of time: 2 of 4 periods done after 4 min 30 s awake (the task stops a run at 5 min); the last good report stays";
        Assert.Contains("RunOutOfTimeException: " + said, box.Err.ToString());
        Assert.Contains("run failed: RunOutOfTimeException: " + said, box.LogText);
        Assert.False(File.Exists(box.Output));
        Assert.False(File.Exists(box.KeptFile));
        Assert.Equal(1, Cli.LoadState(Path.Combine(box.Root, "state.json"))["failures"]!.GetValue<int>());
        Assert.Empty(box.Notified);

        // Counted like any failure: the third in a row is notified.
        for (var i = 0; i < 2; i++)
        {
            box.Elapsed = TimeSpan.Zero;
            Assert.Equal(1, box.Run("run"));
        }
        Assert.Contains("ran out of time", Assert.Single(box.Notified));

        // With fast calls nothing is shortened, and the next run succeeds and clears the count.
        box.Elapsed = TimeSpan.Zero;
        box.CallTakes = TimeSpan.FromSeconds(1);
        box.Timeouts.Clear();
        Assert.Equal(0, box.Run("run"));
        Assert.All(box.Timeouts, t => Assert.Equal(TimeSpan.FromMinutes(3), t));
        Assert.Null(Cli.LoadState(Path.Combine(box.Root, "state.json"))["failures"]);
    }

    [Fact]
    public void Under_30_s_left_stops_before_the_next_call()
    {
        var awake = TimeSpan.FromSeconds(271);
        var deadline = new RunDeadline(() => awake, Cli.TaskTimeLimit) { Done = 3, Total = 4 };
        var error = Assert.Throws<RunOutOfTimeException>(() => deadline.Timeout(TimeSpan.FromMinutes(3), out _));
        Assert.Equal("ran out of time: 3 of 4 periods done after 4 min 31 s awake (the task stops a run at 5 min); the last good report stays", error.Message);
        awake = TimeSpan.FromSeconds(200);
        Assert.Equal(TimeSpan.FromSeconds(70), deadline.Timeout(TimeSpan.FromMinutes(3), out var capped));
        Assert.True(capped);
        awake = TimeSpan.Zero;
        Assert.Equal(TimeSpan.FromMinutes(3), deadline.Timeout(TimeSpan.FromMinutes(3), out capped));
        Assert.False(capped);
        Assert.StartsWith("ran out of time before any period was asked", new RunOutOfTimeException(0, 0, TimeSpan.FromSeconds(280), Cli.TaskTimeLimit).Message);
    }

    [Fact]
    public void A_model_with_tokens_and_no_cost_is_logged_and_listed_as_unpriced()
    {
        using var box = new Sandbox();
        box.Answer = ByRange(("20261121 20261127", Sandbox.Sessions(("s1", "p", 0, 500, "claude-x-9"), ("s2", "p", 0, 0, "<synthetic>"), ("s3", "p", 4, 40, "claude-opus-5-5"))),
            ("20261001 20261031", Sandbox.Sessions(("s4", "p", 0, 1234, "claude-y-1"))));
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(["claude-x-9", "claude-y-1"], ((JsonArray)box.Report()["unpriced"]!).Select(m => (string?)m));
        Assert.Contains("priced at $0: claude-x-9 (500 tokens), claude-y-1 (1,234 tokens): unknown to ccusage 20.1.2's prices; `claude-usage upstream` says whether a newer one is out",
            box.LogText);

        // Later only the kept month has one: it says so, and how to price it again.
        box.Answer = _ => None;
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(["claude-y-1"], ((JsonArray)box.Report()["unpriced"]!).Select(m => (string?)m));
        Assert.Contains("priced at $0: claude-y-1 (1,234 tokens): in kept months only, priced by the ccusage that kept them; `claude-usage run --refresh-months` prices them again", box.LogText);

        using var priced = new Sandbox();
        priced.Answer = _ => new ProcessResult(0, Sandbox.Sessions(("s3", "p", 4, 40, "claude-opus-5-5")), "");
        Assert.Equal(0, priced.Run("run"));
        Assert.False(priced.Report().ContainsKey("unpriced"));
        Assert.DoesNotContain("priced at $0", priced.LogText);
    }

    [Fact]
    public void Built_in_prices_are_the_default()
    {
        using var box = new Sandbox();
        Assert.Equal(0, box.Run("run"));
        Assert.NotEmpty(SessionCalls(box));
        Assert.All(SessionCalls(box), c => Assert.EndsWith(" --offline", c));
        Assert.Equal("ccusage's built-in", (string?)box.Report()["prices"]);
        Assert.Contains("\noffline = true ", Config.Template);

        using var made = new Sandbox();
        var path = Path.Combine(made.Root, "made", "config.toml");
        Assert.Equal(0, Cli.Run(["--config", path, "config"], made.Host()));
        Assert.True(Config.Load(path, made.Host().Env).Offline);
    }
}
