using System.Text.Json.Nodes;

namespace ClaudeUsage.Tests;

/// <summary>`claude-usage statusline`: the line, the record (retried, the temp file always gone, blank and unchanged
/// writes skipped), and never failing.</summary>
public class StatuslineTests
{
    /// <summary>Thu 17 Dec 2026 14:06 UTC (GMT) and Fri 18 Dec 09:00 UTC, as Claude Code gives them: epoch seconds.</summary>
    private static readonly long FiveReset = new DateTimeOffset(2026, 12, 17, 14, 6, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    private static readonly long WeekReset = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    /// <summary>What Claude Code passes a status line once a session has had its first reply (trimmed).</summary>
    private static string Input(double week = 22, double opus = 30, string session = "session-a") =>
        "{\"session_id\": \"" + session + "\", \"model\": {\"id\": \"claude-opus-5-5\", \"display_name\": \"Opus\"}, "
        + "\"workspace\": {\"current_dir\": \"C:\\\\work\\\\example\"}, \"rate_limits\": {"
        + "\"five_hour\": {\"used_percentage\": 12.4, \"resets_at\": " + FiveReset + "}, "
        + "\"seven_day\": {\"used_percentage\": " + week + ", \"resets_at\": " + WeekReset + "}, "
        + "\"seven_day_opus\": {\"used_percentage\": " + opus + ", \"resets_at\": " + WeekReset + "}}}";

    /// <summary>Before a session's first reply: no rate_limits.</summary>
    private const string Blank = "{\"session_id\": \"session-b\", \"model\": {\"display_name\": \"Opus\"}, \"cwd\": \"C:\\\\work\"}";

    private sealed class Box : IDisposable
    {
        public readonly Sandbox Sandbox = new("limits_file = \"state/usage.json\"\n") { Now = new DateTime(2026, 12, 14, 10, 0, 0) };
        public string Record => Path.Combine(Sandbox.Root, "state", "usage.json");
        public string Stdin = Input();
        public Action<TimeSpan> Sleep = _ => { };
        public readonly List<TimeSpan> Slept = [];

        public string Run()
        {
            Sandbox.Out.GetStringBuilder().Clear();
            var host = Sandbox.Host();
            var code = Cli.Run(["--config", Sandbox.ConfigPath, "statusline"], new CliHost
            {
                Out = host.Out, Err = host.Err, Env = host.Env, Now = host.Now, Zone = host.Zone, Lock = false,
                Stdin = () => Stdin,
                Sleep = d => { Slept.Add(d); Sleep(d); },
            });
            Assert.Equal(0, code);
            return Sandbox.Out.ToString().TrimEnd();
        }

        public JsonObject Read() => (JsonObject)JsonNode.Parse(File.ReadAllText(Record))!;
        public string[] Temps() => Directory.GetFiles(Path.GetDirectoryName(Record)!, "*.tmp");
        public void Age(TimeSpan by) => Sandbox.Now += by;
        public void Dispose() => Sandbox.Dispose();
    }

    [Fact]
    public void It_writes_the_record_and_prints_the_line()
    {
        using var box = new Box();
        var line = box.Run();
        Assert.Equal("Opus | 5h 12% (resets 1406) | 7d All 22% Opus 30% (resets 18/12 0900) \U0001F4C1 C:\\work\\example", line);
        var record = box.Read();
        Assert.Equal(22, record["rate_limits"]!["seven_day"]!["used_percentage"]!.GetValue<double>());
        Assert.Equal("session-a", (string?)record["session_id"]);
        Assert.True(record["present"]!.GetValue<bool>());
        Assert.Equal(["five_hour", "seven_day", "seven_day_opus"], record["rate_limit_keys"]!.AsArray().Select(k => (string)k!));
        Assert.Equal(WeekLimit.Instant(box.Sandbox.Now, Sandbox.London).ToUnixTimeSeconds(), (long)record["read_at"]!.GetValue<double>());
        Assert.Empty(box.Temps());
        Assert.Empty(box.Sandbox.Calls);
        Assert.False(File.Exists(Path.Combine(box.Sandbox.Root, "log.txt")));
    }

    [Fact]
    public void A_fractional_read_at_round_trips_through_the_reader()
    {
        using var box = new Box();
        box.Sandbox.Now = new DateTime(2026, 12, 14, 10, 0, 0, 240);
        box.Run();
        Assert.Contains("\"read_at\":1797242400.24", File.ReadAllText(box.Record));
        var reading = WeekLimit.ReadRecord(box.Record)!;
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 10, 0, 0, 240, TimeSpan.Zero), reading.ReadAt);
        Assert.Equal(22, reading.UsedPercent);
        Assert.Equal("statusline", reading.Source);
    }

    [Fact]
    public void A_replace_blocked_for_a_moment_succeeds_on_a_retry_and_leaves_no_temp_file()
    {
        using var box = new Box();
        box.Run();
        box.Age(TimeSpan.FromMinutes(2));
        box.Stdin = Input(week: 23);
        // Another program has the record open without share-delete, and lets go during the second wait.
        var held = new FileStream(box.Record, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        box.Sleep = _ =>
        {
            if (box.Slept.Count == 2)
                held.Dispose();
        };
        box.Run();
        held.Dispose();
        Assert.Equal([TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40)], box.Slept);
        Assert.Equal(23, box.Read()["rate_limits"]!["seven_day"]!["used_percentage"]!.GetValue<double>());
        Assert.Empty(box.Temps());
    }

    [Fact]
    public void A_replace_blocked_throughout_keeps_the_old_record_leaves_no_temp_file_and_still_prints()
    {
        using var box = new Box();
        box.Run();
        var before = File.ReadAllText(box.Record);
        box.Age(TimeSpan.FromMinutes(2));
        box.Stdin = Input(week: 23);
        string line;
        using (new FileStream(box.Record, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            line = box.Run();
        Assert.Equal(4, box.Slept.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(200), box.Slept.Aggregate(TimeSpan.Zero, (a, b) => a + b));
        Assert.Equal(before, File.ReadAllText(box.Record));
        Assert.Empty(box.Temps());
        Assert.StartsWith("Opus | 5h 12%", line);
        Assert.Contains("7d All 23%", line);
    }

    [Fact]
    public void A_blank_input_keeps_a_fresh_record_but_writes_when_there_is_none_or_it_is_old()
    {
        using var box = new Box();
        box.Stdin = Blank;
        Assert.Equal("Opus | usage: not reported \U0001F4C1 C:\\work", box.Run());
        Assert.False(box.Read()["present"]!.GetValue<bool>());

        box.Stdin = Input();
        box.Run();
        box.Age(TimeSpan.FromMinutes(59));
        box.Stdin = Blank;
        box.Run();
        Assert.Equal(22, box.Read()["rate_limits"]!["seven_day"]!["used_percentage"]!.GetValue<double>());

        box.Age(TimeSpan.FromMinutes(2));
        box.Run();
        Assert.False(box.Read()["present"]!.GetValue<bool>());
        Assert.Empty(box.Temps());
    }

    [Fact]
    public void The_same_numbers_under_a_minute_old_are_not_written_again()
    {
        using var box = new Box();
        box.Run();
        var first = File.ReadAllText(box.Record);
        box.Age(TimeSpan.FromSeconds(50));
        box.Stdin = Input(session: "session-c");
        box.Run();
        Assert.Equal(first, File.ReadAllText(box.Record));

        // New numbers are written at once; the same ones again once a minute has passed.
        box.Stdin = Input(week: 24);
        box.Run();
        Assert.Equal(24, box.Read()["rate_limits"]!["seven_day"]!["used_percentage"]!.GetValue<double>());
        var second = File.ReadAllText(box.Record);
        box.Age(TimeSpan.FromSeconds(61));
        box.Run();
        Assert.NotEqual(second, File.ReadAllText(box.Record));
    }

    [Fact]
    public void Input_that_is_not_json_prints_usage_unknown_and_writes_nothing()
    {
        using var box = new Box();
        box.Stdin = "not json";
        Assert.Equal("usage: ?", box.Run());
        box.Stdin = "[1, 2]";
        Assert.Equal("usage: ?", box.Run());
        Assert.False(File.Exists(box.Record));
        Assert.Equal("", box.Sandbox.Err.ToString());
    }

    [Fact]
    public void Without_limits_file_or_readable_settings_it_still_prints_the_line()
    {
        using var box = new Box();
        box.Sandbox.Settings();
        Assert.StartsWith("Opus | 5h 12%", box.Run());
        Assert.False(File.Exists(box.Record));

        File.WriteAllText(box.Sandbox.ConfigPath, "not = [toml");
        Assert.StartsWith("Opus | 5h 12%", box.Run());
        File.Delete(box.Sandbox.ConfigPath);
        Assert.StartsWith("Opus | 5h 12%", box.Run());
        Assert.False(File.Exists(box.Record));
    }

    [Fact]
    public void Per_model_windows_come_from_either_shape()
    {
        var data = Statusline.Parse("{\"model\": {\"id\": \"m\"}, \"rate_limits\": {\"seven_day\": {\"used_percentage\": 40.5, \"resets_at\": " + WeekReset + "}, "
                                    + "\"seven_day_by_model\": {\"sonnet_4\": {\"used_percentage\": 10}, \"opus\": {\"used_percentage\": 30.5}}}}")!;
        Assert.Equal("m | 7d All 40% Sonnet 4 10% Opus 30% (resets 18/12 0900)", Statusline.Line(data, Sandbox.London));
    }
}
