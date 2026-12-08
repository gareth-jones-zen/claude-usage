using System.Text.Json.Nodes;
using ClaudeHeadless;
using WinBackground;

namespace ClaudeUsage.Tests;

/// <summary>A claude that's never run: it records each call and answers with canned stream-json.</summary>
public sealed class FakeClaude : IProcessStarter
{
    private Func<Completed> answer = () => new Completed(1, "", "");
    public List<(string Exe, IReadOnlyList<string> Args, string Input, string Cwd, IReadOnlyDictionary<string, string> Env, TimeSpan Timeout)> Calls { get; } = [];

    public FakeClaude With(Func<Completed> answer)
    {
        this.answer = answer;
        return this;
    }

    public Completed Run(string exe, IReadOnlyList<string> args, string input, string cwd, IReadOnlyDictionary<string, string> extraEnv, TimeSpan timeout)
    {
        Calls.Add((exe, args, input, cwd, extraEnv, timeout));
        return answer();
    }
}

/// <summary>A temporary folder with a settings file, a fake Claude Code folder and a fake ccusage.</summary>
public sealed class Sandbox : IDisposable
{
    public string Root { get; } = TestTemp.NewFolder("sandbox");
    public string ConfigPath => Path.Combine(Root, "config.toml");
    public string ClaudeDir => Path.Combine(Root, "claude");
    public string Output => Path.Combine(Root, "usage.json");
    public string Queue => Path.Combine(Root, "pending.json");
    public StringWriter Out { get; } = new();
    public StringWriter Err { get; } = new();
    public List<string> Calls { get; } = [];
    public List<IReadOnlyDictionary<string, string>> Environments { get; } = [];
    public List<string> Notified { get; } = [];
    public DateTime Now { get; set; } = new(2026, 11, 27, 16, 0, 0);
    /// <summary>What the fake ccusage answers: (arguments joined by a space) to a result.</summary>
    public Func<string, ProcessResult> Answer { get; set; } = _ => new ProcessResult(0, "{\"sessions\":[],\"totals\":{}}", "");
    public string Registry { get; set; } = Latest("20.1.2");

    public Sandbox(string extra = "", int months = 2)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "ccusage.exe"), "");
        Settings(extra, months);
    }

    /// <summary>Writes the settings file again (a changed [[group]] or months between runs, say).</summary>
    public void Settings(string extra = "", int months = 2) =>
        File.WriteAllText(ConfigPath,
            $"months = {months}\nnotify = true\noutput_file = \"usage.json\"\nlog_file = \"log.txt\"\nstate_file = \"state.json\"\n"
            + "claude_dir = \"claude\"\nccusage_exe = \"ccusage.exe\"\n" + extra);

    public static string Latest(string version) =>
        "{\"name\":\"@ccusage/ccusage-win32-x64\",\"version\":\"" + version + "\",\"dist\":{\"tarball\":\"https://registry.npmjs.org/t-"
        + version + ".tgz\",\"integrity\":\"sha512-abc\"}}";

    /// <summary>What the fake claude writes for the limits probe, and how often it was run.</summary>
    public Completed ProbeAnswer { get; set; } = new(1, "", "Not logged in\n");
    public FakeClaude Claude { get; } = new();
    public List<TimeSpan> Timeouts { get; } = [];
    /// <summary>The run's time awake, made up: each ccusage session call adds <see cref="CallTakes"/>, or its timeout
    /// if that's shorter (and then the call times out).</summary>
    public TimeSpan Elapsed { get; set; }
    public TimeSpan CallTakes { get; set; }
    public string KeptFile => Path.Combine(Root, KeptMonths.FileName);
    public string LogText => File.Exists(Path.Combine(Root, "log.txt")) ? File.ReadAllText(Path.Combine(Root, "log.txt")) : "";

    public static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time");

    /// <summary>How a run retries just after a wake; off unless a test is about it.</summary>
    public WinBackground.SettleOptions Settle { get; set; } = SettleTests.Off;

    public CliHost Host() => new()
    {
        Settle = Settle,
        Out = Out,
        Err = Err,
        Env = name => name == "LOCALAPPDATA" ? Root : name == "APPDATA" ? Root : name == "USERPROFILE" ? Root : null,
        Now = () => Now,
        Zone = London,
        Elapsed = () => Elapsed,
        Start = (exe, args, environment, timeout) =>
        {
            var line = string.Join(" ", args);
            Calls.Add(line);
            Environments.Add(environment);
            Timeouts.Add(timeout);
            if (line == "--version")
                return new ProcessResult(0, "ccusage 20.1.2\n", "");
            if (CallTakes > timeout)
            {
                Elapsed += timeout;
                throw new TimeoutException($"ccusage.exe {line} didn't finish in {timeout.TotalSeconds:0} s.");
            }
            Elapsed += CallTakes;
            return Answer(line);
        },
        FindClaude = () => @"C:\fake\claude.cmd",
        Claude = Claude.With(() => ProbeAnswer),
        HttpGet = _ => Registry,
        Notify = (title, lines) => Notified.Add(title + ": " + string.Join(" | ", lines)),
        ProgramDir = Root,
        Lock = false,
        Task = () => Task,
    };

    /// <summary>The scheduled task, faked: never registered for real in a test.</summary>
    public FakeTask Task { get; } = new();

    public int Run(params string[] args) => Cli.Run(["--config", ConfigPath, .. args], Host());

    /// <summary>A session log whose first message line says how it was started and where.</summary>
    public void Log(string project, string session, string entrypoint, string cwd)
    {
        var folder = Path.Combine(ClaudeDir, "projects", project);
        Directory.CreateDirectory(folder);
        var line = new JsonObject { ["type"] = "user", ["entrypoint"] = entrypoint, ["cwd"] = cwd, ["sessionId"] = session };
        File.WriteAllText(Path.Combine(folder, session + ".jsonl"), "{\"type\":\"summary\"}\nnot json \"entrypoint\"\n" + line.ToJsonString() + "\n");
    }

    public static string Sessions(params (string Id, string Project, double Cost, long Tokens, string Model)[] rows)
    {
        var sessions = new JsonArray();
        foreach (var r in rows)
            sessions.Add((JsonNode)new JsonObject
            {
                ["sessionId"] = r.Id, ["projectPath"] = r.Project, ["totalCost"] = r.Cost, ["totalTokens"] = r.Tokens,
                ["modelBreakdowns"] = new JsonArray((JsonNode)new JsonObject
                    { ["modelName"] = r.Model, ["cost"] = r.Cost, ["inputTokens"] = r.Tokens, ["outputTokens"] = 0, ["cacheCreationTokens"] = 0, ["cacheReadTokens"] = 0 }),
            });
        return new JsonObject { ["sessions"] = sessions, ["totals"] = new JsonObject() }.ToJsonString();
    }

    public JsonObject Report() => (JsonObject)JsonNode.Parse(File.ReadAllText(Output))!;

    public void Dispose() => TestTemp.Delete(Root);
}

/// <summary>A scheduled task that's never registered: it records what autostart asked for, or refuses as Task Scheduler
/// can.</summary>
public sealed class FakeTask : ITask
{
    public string Name => Cli.TaskName;
    public List<(string Exe, IReadOnlyList<string> Args, TaskSchedule Schedule)> Enabled { get; } = [];
    public TaskChangeException? Refuse { get; set; }

    public string Enable(string exe, IReadOnlyList<string> args, string? workingDir) => Enable(exe, args, workingDir, TaskSchedule.Watcher);

    public string Enable(string exe, IReadOnlyList<string> args, string? workingDir, TaskSchedule schedule)
    {
        if (Refuse is not null)
            throw Refuse;
        Enabled.Add((exe, args, schedule));
        return exe + " " + string.Join(' ', args);
    }

    public bool Disable() => Refuse is not null ? throw Refuse : Enabled.Count > 0;
    public bool Stop() => Refuse is not null ? throw Refuse : Enabled.Count > 0;
    public bool Start() => Refuse is not null ? throw Refuse : Enabled.Count > 0;
    public IReadOnlyDictionary<string, string>? Status() => Enabled.Count > 0 ? new Dictionary<string, string> { ["state"] = "Ready" } : null;
}

public class ClaudeUsageTests
{
    [Fact]
    public void Autostart_on_registers_the_run_and_a_refusal_is_one_line_and_exit_1()
    {
        using var box = new Sandbox();
        Assert.Equal(0, box.Run("autostart", "on"));
        var (_, args, _) = Assert.Single(box.Task.Enabled);
        Assert.Equal(["--config", box.ConfigPath, "run"], args);

        using var refused = new Sandbox();
        refused.Task.Refuse = new TaskChangeException("Task Scheduler refused the change: access is denied", retry: true);
        Assert.Equal(1, refused.Run("autostart", "on"));
        Assert.Equal("", refused.Out.ToString());
        Assert.Equal("Task Scheduler refused the change: access is denied. Run `autostart on` again in a minute." + Environment.NewLine,
            refused.Err.ToString());
        refused.Err.GetStringBuilder().Clear();
        Assert.Equal(1, refused.Run("autostart", "restart"));
        Assert.Equal("Task Scheduler refused the change: access is denied. Run `autostart restart` again in a minute." + Environment.NewLine,
            refused.Err.ToString());
    }

    private const string Groups =
        "\n[[group]]\nname = \"Assistant\"\nfolders = ['assistant$']\n\n[[group]]\nname = \"Test runs\"\nfolders = ['[\\\\/]Temp[\\\\/]']\n";

    [Fact]
    public void A_run_splits_each_month_by_who_started_the_session_and_by_group()
    {
        using var box = new Sandbox(Groups);
        box.Log("p-assistant", "s1", "cli", @"C:\work\assistant");
        box.Log("p-assistant", "s2", "sdk-cli", @"C:\work\assistant");
        box.Log("p-temp", "s3", "sdk-cli", @"C:\Users\x\AppData\Local\Temp\run1");
        box.Log("p-other", "s4", "cli", @"C:\elsewhere");
        box.Answer = line => line.Contains("--since 20261101 --until 20261130")
            ? new ProcessResult(0, Sandbox.Sessions(("s1", "p-assistant", 10.004, 100, "opus"), ("s2", "p-assistant", 2.5, 20, "sonnet"),
                ("s3", "p-temp", 1.25, 10, "sonnet"), ("s4", "p-other", 4, 40, "opus"), ("gone", "p-cleared", 0.5, 5, "haiku")), "")
            : line.Contains("--since 20261127 --until 20261127")
                ? new ProcessResult(0, Sandbox.Sessions(("s1", "p-assistant", 3, 30, "opus")), "")
                : new ProcessResult(0, Sandbox.Sessions(), "");

        Assert.Equal(0, box.Run("run"));

        var report = box.Report();
        Assert.Equal("20.1.2", (string?)report["ccusage"]);
        var months = (JsonArray)report["months"]!;
        Assert.Equal(["2026-11", "2026-10"], months.Select(m => (string?)m!["period"]));
        var november = (JsonObject)months[0]!;
        Assert.Equal(18.25, november["cost"]!.GetValue<double>(), 2);
        Assert.Equal(14.0, november["interactive"]!.GetValue<double>(), 2);
        Assert.Equal(3.75, november["unattended"]!.GetValue<double>(), 2);
        Assert.Equal(5, november["sessions"]!.GetValue<int>());
        var groups = ((JsonArray)november["by_group"]!).ToDictionary(g => (string)g!["group"]!, g => (JsonObject)g!);
        Assert.Equal(12.5, groups["Assistant"]["cost"]!.GetValue<double>(), 2);
        Assert.Equal(2.5, groups["Assistant"]["unattended"]!.GetValue<double>(), 2);
        Assert.Equal(1.25, groups["Test runs"]["cost"]!.GetValue<double>(), 2);
        Assert.Equal(4.5, groups["Other"]["cost"]!.GetValue<double>(), 2);
        // A session whose log has gone is counted, as "unknown": the total still matches ccusage's.
        var kinds = ((JsonArray)november["by_kind"]!).ToDictionary(k => (string)k!["kind"]!, k => k!["cost"]!.GetValue<double>());
        Assert.Equal(0.5, kinds["unknown"], 2);
        Assert.Equal(["opus", "sonnet", "haiku"], ((JsonArray)november["by_model"]!).Select(m => (string?)m!["model"]));
        Assert.Equal(3.0, report["today"]!["cost"]!.GetValue<double>(), 2);
        Assert.Contains("2026-11: $18.25 ($14.00 yours, $3.75 unattended) in 5 sessions; last 7 days $0.00; today $3.00. ccusage 20.1.2, 4 calls in ", box.Out.ToString());
    }

    [Fact]
    public void Ccusage_runs_with_telemetry_off_unless_the_settings_turn_it_on()
    {
        using var box = new Sandbox();
        Assert.Equal(0, box.Run("run"));
        Assert.All(box.Environments, e => Assert.Equal("1", e["DO_NOT_TRACK"]));
        Assert.All(box.Environments, e => Assert.Equal(box.ClaudeDir, e["CLAUDE_CONFIG_DIR"], ignoreCase: true));

        using var on = new Sandbox("telemetry = true\n");
        Assert.Equal(0, on.Run("run"));
        Assert.All(on.Environments, e => Assert.False(e.ContainsKey("DO_NOT_TRACK")));
    }

    [Fact]
    public void A_failure_with_fetched_prices_is_tried_again_with_the_built_in_ones()
    {
        using var box = new Sandbox("offline = false\n");
        box.Answer = line => line.Contains("--offline") ? new ProcessResult(0, Sandbox.Sessions(), "") : new ProcessResult(1, "", "couldn't fetch prices\n");
        Assert.Equal(0, box.Run("run"));
        Assert.Equal("ccusage's built-in", (string?)box.Report()["prices"]);
        // Only the first period is tried both ways: the rest of the run stays offline.
        Assert.Equal(1, box.Calls.Count(c => c.StartsWith("claude session") && !c.Contains("--offline")));
    }

    [Fact]
    public void An_output_shape_it_doesnt_know_fails_the_run_and_says_so_at_once()
    {
        using var box = new Sandbox();
        box.Answer = _ => new ProcessResult(0, "{\"session\":[]}", "");
        Assert.Equal(1, box.Run("run"));
        Assert.False(File.Exists(box.Output));
        Assert.Contains("isn't the shape claude-usage reads", box.Err.ToString());
        Assert.Single(box.Notified);
        // Not notified again while it's still failing.
        Assert.Equal(1, box.Run("run"));
        Assert.Single(box.Notified);
    }

    [Fact]
    public void A_newer_ccusage_is_raised_once_per_version_and_only_when_asked_for()
    {
        const string review = "\n[upstream]\ncheck = true\n\n[review]\nfile = \"pending.json\"\nsource = \"claude-usage\"\n";
        using var box = new Sandbox(review) { Registry = Sandbox.Latest("20.2.0") };
        Assert.Equal(0, box.Run("run"));
        var items = (JsonArray)JsonNode.Parse(File.ReadAllText(box.Queue))!["items"]!;
        var item = Assert.Single(items)!;
        Assert.Equal("ccusage-update", (string?)item["type"]);
        Assert.Equal("20.2.0", (string?)item["latest"]);
        Assert.Equal("20.1.2", (string?)item["bundled"]);
        Assert.Equal("sha512-abc", (string?)item["integrity"]);

        // The same day: not asked again. The next day: asked, and the same version isn't raised twice.
        Assert.Equal(0, box.Run("run"));
        box.Now = box.Now.AddDays(1);
        Assert.Equal(0, box.Run("run"));
        Assert.Single((JsonArray)JsonNode.Parse(File.ReadAllText(box.Queue))!["items"]!);

        using var off = new Sandbox { Registry = Sandbox.Latest("20.2.0") };
        Assert.Equal(0, off.Run("run"));
        Assert.False(File.Exists(off.Queue));
        Assert.Equal(0, off.Run("upstream"));
        Assert.Contains("ccusage 20.2.0 is out; this ships 20.1.2.", off.Out.ToString());
    }

    [Fact]
    public void A_registry_that_cant_be_reached_doesnt_fail_the_run()
    {
        using var box = new Sandbox("\n[upstream]\ncheck = true\n");
        var host = box.Host();
        var failing = new CliHost
        {
            Out = host.Out, Err = host.Err, Env = host.Env, Now = host.Now, Start = host.Start, Notify = host.Notify, ProgramDir = host.ProgramDir, Lock = false,
            HttpGet = _ => throw new HttpRequestException("no network"), Settle = SettleTests.Off,
        };
        Assert.Equal(0, Cli.Run(["--config", box.ConfigPath, "run"], failing));
        Assert.True(File.Exists(box.Output));
        Assert.Contains("upstream check failed", File.ReadAllText(Path.Combine(box.Root, "log.txt")));
    }

    [Theory]
    [InlineData("20.2.0", "20.1.2", true)]
    [InlineData("20.1.10", "20.1.9", true)]
    [InlineData("20.1.2", "20.1.2", false)]
    [InlineData("19.9.9", "20.1.2", false)]
    [InlineData("21.0.0-beta.1", "20.1.2", false)]
    public void Newer_means_a_higher_plain_version(string latest, string bundled, bool newer) =>
        Assert.Equal(newer, Upstream.IsNewer(latest, bundled));

    [Fact]
    public void The_registry_address_is_the_packages_latest() =>
        Assert.Equal("https://registry.npmjs.org/@ccusage/ccusage-win32-x64/latest", Upstream.Url(UpstreamSettings.Default));

    [Fact]
    public void A_session_log_is_read_for_how_it_started_and_never_outside_the_projects_folder()
    {
        using var box = new Sandbox();
        box.Log("p", "s1", "sdk-cli", @"C:\work");
        Assert.Equal(new SessionInfo("sdk-cli", @"C:\work"), SessionLogs.Read(box.ClaudeDir, "p", "s1"));
        Assert.Equal(new SessionInfo("unknown", "p"), SessionLogs.Read(box.ClaudeDir, "p", "missing"));
        Assert.Equal(new SessionInfo("unknown", @"..\p"), SessionLogs.Read(Path.Combine(box.ClaudeDir, "projects"), @"..\p", "s1"));
    }

    [Fact]
    public void Show_prints_the_last_report_and_says_when_there_is_none()
    {
        using var box = new Sandbox(Groups);
        Assert.Equal(1, box.Run("show"));
        Assert.Contains("No report yet", box.Err.ToString());
        box.Log("p-other", "s4", "cli", @"C:\elsewhere");
        box.Answer = _ => new ProcessResult(0, Sandbox.Sessions(("s4", "p-other", 1234.5, 40, "opus")), "");
        Assert.Equal(0, box.Run("run"));
        Assert.Equal(0, box.Run("show", "--folders"));
        var shown = box.Out.ToString();
        Assert.Contains("2026-11", shown);
        Assert.Contains("$1,234.50", shown);
        Assert.Contains(@"C:\elsewhere", shown);
    }

    [Fact]
    public void Settings_are_read_strictly()
    {
        using var box = new Sandbox("colour = true\n");
        Assert.Equal(2, box.Run("run"));
        Assert.Contains("unknown setting 'colour'", box.Err.ToString());

        using var pattern = new Sandbox("\n[[group]]\nname = \"Bad\"\nfolders = ['(']\n");
        Assert.Equal(2, pattern.Run("show"));
        Assert.Contains("isn't a valid pattern", pattern.Err.ToString());
    }

    [Fact]
    public void Month_ranges_run_back_from_this_month_with_both_days_included()
    {
        var ranges = Report.MonthRanges(new DateOnly(2027, 1, 15), 3);
        Assert.Equal([("2027-01", new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31)), ("2026-12", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)),
            ("2026-11", new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30))], ranges);
        Assert.Equal(["claude", "session", "--json", "--since", "20261101", "--until", "20261130", "--offline"],
            Ccusage.SessionArgs(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), true));
    }
}
