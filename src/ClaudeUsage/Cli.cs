using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using ClaudeHeadless;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinBackground;

namespace ClaudeUsage;

/// <summary>Everything the command line touches outside itself, so tests can give it fakes.</summary>
public sealed class CliHost
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public Func<string, string?> Env { get; init; } = Config.Environment;
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
    /// <summary>The zone <see cref="Now"/> is in, and <c>week_resets</c> is read in.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, TimeSpan, ProcessResult> Start { get; init; } = Ccusage.Start;
    /// <summary>The claude executable for the limits probe (null: not found).</summary>
    public Func<string?> FindClaude { get; init; } = () => ClaudeRunner.Which("claude", Config.Environment);
    /// <summary>Runs the probe's claude, its prompt on stdin.</summary>
    public IProcessStarter Claude { get; init; } = new ProcessStarter();
    public Func<string, string> HttpGet { get; init; } = Upstream.Get;
    public Action<string, IEnumerable<string>> Notify { get; init; } = Toast.Notify;
    public Func<ITask> Task { get; init; } = () => new ScheduledTask(Cli.TaskName,
        "Works out what Claude Code has used, for the assistant's screen (claude-usage run).");
    public string ProgramDir { get; init; } = AppContext.BaseDirectory;
    public bool Lock { get; init; } = true;
    /// <summary>How a run retries just after a wake or logon (background-tools-lib's Settle): the machine's own wakes,
    /// within the task's time limit.</summary>
    public SettleOptions Settle { get; init; } = Cli.RunSettle(Cli.TaskTimeLimit);
}

/// <summary>claude-usage: what Claude Code has used, by month, split by who started each session (you, or an
/// unattended job) and by folder group, from the ccusage binary shipped beside it. Exit codes: 0 done; 1 failed;
/// 2 settings or arguments.</summary>
public static class Cli
{
    public const string Prog = "claude-usage";
    public const string TaskName = "claude-usage run";
    public const string BackgroundExe = "claude-usage-background.exe";

    private const string Usage = "usage: claude-usage [-h] [--version] [--config CONFIG] {run,show,limits,upstream,autostart,config} ...";

    // Explicit "\n" throughout (a raw literal would take the .cs file's line endings).
    public const string Help =
        Usage + "\n\n" +
        "claude-usage: what Claude Code has used, by month, the last 7 days and the plan's limit week: tokens and what\n" +
        "they'd cost at API prices, split by model, by who started each session (you, or an unattended job) and by groups\n" +
        "of folders you name. The figures are ccusage's (https://github.com/ccusage/ccusage), whose binary ships beside\n" +
        "this one: no Node needed.\n\n" +
        "    claude-usage run                work it out and write the report file (the scheduled task runs this)\n" +
        "    claude-usage show               the last report as a table (--folders: what's in \"Other\"; --json)\n" +
        "    claude-usage limits             read when the plan's weekly limit resets, and how much is used (a one-word\n" +
        "                                    headless Haiku call); a run repeats it each week\n" +
        "    claude-usage upstream           is there a newer ccusage than the one shipped? (asks npm's registry)\n" +
        "    claude-usage autostart on       run daily and at logon (off, restart, status)\n" +
        "    claude-usage config             create the settings file (if missing) and say where it is\n\n" +
        "options:\n" +
        "  -h, --help       show this help message and exit\n" +
        "  --version        show program's version number and exit\n" +
        "  --config CONFIG  settings file (default %APPDATA%\\claude-usage\\config.toml)\n";

    private static readonly string[] Commands = ["run", "show", "limits", "upstream", "autostart", "config"];
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    internal sealed class Options
    {
        public string? Config;
        public string Command = "";
        public List<string> Args = [];
        public bool Folders;
        public bool Json;
    }

    private sealed class ArgumentsException(string message) : Exception(message);

    /// <summary>How long the scheduled task lets a run take before Task Scheduler stops it.</summary>
    public static readonly TimeSpan TaskTimeLimit = TimeSpan.FromMinutes(5);

    /// <summary>Settle's options for a run: no try is held once the run has gone on for four minutes less than the task's
    /// time limit (less the next wait), because one try can itself take up to about four minutes (ccusage's 60-second
    /// fetch, then its built-in prices); so the last try, and its notification, finish before Task Scheduler stops the run.
    /// The library's guard (SettleOptions.ForRun) keeps two minutes, so it's given the limit less the other two. The
    /// run's time is its time awake, as Task Scheduler's limit is (0.2.3, background-tools-lib's AwakeClock): on 3 Dec
    /// 2026 two calendar tools' runs slept 85 minutes in the middle of their retries, a Stopwatch counted them, and a
    /// passing "no such host" on waking was notified.</summary>
    /// <param name="elapsed">The run's time awake so far; an AwakeClock started now when null (tests give their own).</param>
    public static SettleOptions RunSettle(TimeSpan taskLimit, Func<TimeSpan>? elapsed = null, Settling? settling = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        SettleOptions.ForRun(taskLimit - (TimeSpan.FromMinutes(4) - SettleOptions.LastTryReserve), "run", elapsed, settling, delay);

    public static int Run(IReadOnlyList<string> argv, CliHost? host = null)
    {
        host ??= new CliHost();
        Options options;
        try
        {
            var parsed = Parse(argv, host);
            if (parsed is null)
                return 0;
            options = parsed;
        }
        catch (ArgumentsException error)
        {
            host.Err.WriteLine(Usage);
            host.Err.WriteLine($"{Prog}: error: {error.Message}");
            return 2;
        }

        Config? config = null;
        try
        {
            if (options.Command == "config")
            {
                host.Out.WriteLine(ClaudeUsage.Config.CreateDefault(options.Config ?? host.Env(ClaudeUsage.Config.EnvConfig), host.Env));
                return 0;
            }
            config = ClaudeUsage.Config.Load(options.Config, host.Env);
            switch (options.Command)
            {
                case "show":
                    return Show(config, host, options);
                case "autostart":
                    return Autostart(config, options.Args[0], host);
                case "upstream":
                    host.Out.WriteLine(CheckUpstream(config, host, Logger.Create(config.LogFile, null, clock: host.Now), raise: config.Upstream.Check));
                    return 0;
            }
            var loaded = config;
            int Work()
            {
                // The lock is taken inside, so it's free while Settle waits between tries.
                using var held = host.Lock ? Locks.Exclusive("claude-usage-" + Locks.Key(loaded.Path), 300) : null;
                return options.Command == "limits" ? Limits(loaded, host) : Collect(loaded, host);
            }
            if (options.Command == "limits")
                return Work();
            // A run just after a wake or logon that fails on a file lock or the network is tried again quietly (after
            // 15 s, then every 30 s) until settle_minutes have passed, and only then counted as a failure.
            var code = Settle.Run(Work, Logger.Create(config.LogFile, null, clock: host.Now), host.Settle);
            ForgetFailure(config);
            return code;
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            if (options.Command == "run" && config is not null)
                Failed(config, host, error, now: true);
            return 2;
        }
        catch (Exception error)
        {
            host.Err.WriteLine(error is InvalidDataException ? error.Message : $"{error.GetType().Name}: {error.Message}");
            if (options.Command == "run" && config is not null)
                Failed(config, host, error, now: error is InvalidDataException);
            return 1;
        }
    }

    /// <summary>The ccusage binary: the settings', else the one beside this exe.</summary>
    internal static string CcusagePath(Config config, CliHost host)
    {
        var exe = config.CcusageExe ?? Path.Combine(host.ProgramDir, Ccusage.ExeName);
        if (!File.Exists(exe))
            throw new UsageException($"No ccusage binary at {exe}. It ships in claude-usage's release zip; ccusage_exe in the settings names another.");
        return exe;
    }

    private static string CcusageVersion(string exe, Config config, CliHost host)
    {
        var said = host.Start(exe, ["--version"], Ccusage.Environment(config), Ccusage.OfflineTimeout);
        if (said.Code != 0)
            throw new InvalidDataException($"ccusage --version failed ({said.Code}): {said.Err.Trim()}");
        return Ccusage.ParseVersion(said.Out);
    }

    /// <summary>One period's sessions. A failure or a timeout (60 s) with fetched prices is tried once more with
    /// ccusage's built-in ones (no network on waking, say), which then hold for the rest of the run; the report says
    /// which it used.</summary>
    private static List<SessionCost> Sessions(string exe, Config config, CliHost host, DateOnly from, DateOnly to, string? zone, ref bool offline, Action<string> log)
    {
        var environment = Ccusage.Environment(config);
        if (!offline)
        {
            string why;
            try
            {
                var fetched = host.Start(exe, Ccusage.SessionArgs(from, to, false, zone), environment, Ccusage.FetchedTimeout);
                if (fetched.Code == 0)
                    return Ccusage.ParseSessions(fetched.Out);
                why = $"ccusage failed with fetched prices ({fetched.Code}: {FirstLine(fetched.Err)})";
            }
            catch (TimeoutException)
            {
                why = $"ccusage didn't answer in {Ccusage.FetchedTimeout.TotalSeconds:0} s with fetched prices";
            }
            log(why + "; using its built-in prices for this run");
            offline = true;
        }
        var result = host.Start(exe, Ccusage.SessionArgs(from, to, true, zone), environment, Ccusage.OfflineTimeout);
        if (result.Code != 0)
            throw new InvalidDataException($"ccusage failed ({result.Code}): {FirstLine(result.Err)}");
        return Ccusage.ParseSessions(result.Out);
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "(it said nothing)";

    private static int Collect(Config config, CliHost host)
    {
        var log = Logger.Create(config.LogFile, null, clock: host.Now);
        if (!config.Enabled)
        {
            host.Out.WriteLine("Switched off (enabled = false in the settings): nothing done.");
            return 0;
        }
        var clock = Stopwatch.StartNew();
        var exe = CcusagePath(config, host);
        var version = CcusageVersion(exe, config, host);
        var now = host.Now();
        var today = DateOnly.FromDateTime(now);
        var offline = config.Offline;
        var limit = LimitWeek(config, host, log);

        // A session's log is read once, however many months it appears in.
        var known = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        SessionInfo Info(SessionCost session)
        {
            var key = session.Project + "/" + session.SessionId;
            if (!known.TryGetValue(key, out var info))
                known[key] = info = SessionLogs.Read(config.ClaudeDir, session.Project, session.SessionId);
            return info;
        }

        var months = new JsonArray();
        foreach (var (label, from, to) in Report.MonthRanges(today, config.Months))
            months.Add((JsonNode)Report.Period(config, label, Sessions(exe, config, host, from, to, null, ref offline, log), Info));
        var day = Report.Period(config, today.ToString("yyyy-MM-dd", En), Sessions(exe, config, host, today, today, null, ref offline, log), Info);
        var (weekFrom, weekTo) = Report.WeekRange(today);
        var week = Report.Period(config, "last 7 days", Sessions(exe, config, host, weekFrom, weekTo, null, ref offline, log), Info,
            [new("from", weekFrom.ToString("yyyy-MM-dd", En)), new("to", weekTo.ToString("yyyy-MM-dd", En))]);
        JsonObject? limitWeek = null;
        if (limit is { Window: var w })
        {
            var header = new List<KeyValuePair<string, JsonNode?>>
            {
                new("resets", Local(w.Next, host).ToString("ddd HH:mm", En)),
                new("resets_from", w.Source),
                new("from", Local(w.From, host).ToString("yyyy-MM-ddTHH:mm", En)),
                new("next", Local(w.Next, host).ToString("yyyy-MM-ddTHH:mm", En)),
                new("zone", w.Zone),
            };
            if (limit.Value.Used is { } used)
            {
                header.Add(new("used", used.Percent));
                header.Add(new("used_read", Local(used.Read, host).ToString("yyyy-MM-ddTHH:mm:ss", En)));
            }
            limitWeek = Report.Period(config, "limit week", Sessions(exe, config, host, w.Since, w.Until, w.Zone, ref offline, log), Info, header);
            if (limit.Value.Used is { } usedNow)
                Report.AddUsedShares(limitWeek, usedNow.Percent);
        }

        var report = new JsonObject
        {
            ["written"] = now.ToString("yyyy-MM-ddTHH:mm:ss", En),
            ["tool"] = Version,
            ["ccusage"] = version,
            ["prices"] = offline ? "ccusage's built-in" : "fetched by ccusage",
            ["cost_is"] = "US dollars at API prices: what the tokens would cost on the API, not what a subscription charges",
            ["today"] = day,
            ["week"] = week,
        };
        if (limitWeek is not null)
            report["limit_week"] = limitWeek;
        report["months"] = months;
        Report.Save(config.OutputFile, report);
        var thisMonth = (JsonObject)months[0]!;
        var top = (week["by_model"] as JsonArray ?? []).OfType<JsonObject>().Take(2)
            .Select(m => $"{ShortModel((string?)m["model"] ?? "")} {Percent(m["share"])}").ToList();
        var done = $"{thisMonth["period"]}: {Money(thisMonth["cost"])} ({Money(thisMonth[Report.Interactive])} yours, "
                   + $"{Money(thisMonth[Report.Unattended])} unattended) in {thisMonth["sessions"]} sessions; last 7 days {Money(week["cost"])}"
                   + (top.Count > 0 ? $" ({string.Join(", ", top)})" : "") + $"; today {Money(day["cost"])}. "
                   + $"ccusage {version}, in {clock.Elapsed.TotalSeconds:0} s. Written to {config.OutputFile}";
        host.Out.WriteLine(done);
        log(done);

        if (config.Upstream.Check)
        {
            // Once a day, and never the reason a run fails: the report is already written.
            var state = LoadState(config.StateFile);
            var stamp = today.ToString("yyyy-MM-dd", En);
            if ((string?)state["upstream_checked"] != stamp)
            {
                try
                {
                    var said = CheckUpstream(config, host, log, raise: true, bundled: version);
                    host.Out.WriteLine(said);
                    state = LoadState(config.StateFile);
                    state["upstream_checked"] = stamp;
                    SaveState(config.StateFile, state);
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException or IOException or TimeoutException)
                {
                    log($"upstream check failed: {error.GetType().Name}: {error.Message}");
                }
            }
        }
        return 0;
    }

    private readonly record struct Used(double Percent, DateTimeOffset Read);

    private readonly record struct Limit(LimitWindow Window, Used? Used);

    private static DateTimeOffset NowAt(CliHost host) => WeekLimit.Instant(host.Now(), host.Zone);

    private static DateTime Local(DateTimeOffset at, CliHost host) => TimeZoneInfo.ConvertTime(at, host.Zone).DateTime;

    /// <summary>The limit week, from the first source that has it: a statusline's record under an hour old; the
    /// stored reading (probed again once its reset has passed, at most once a day); <c>week_resets</c>. Null: none
    /// has it, and the report leaves the limit week out. Never the reason a run fails.</summary>
    private static Limit? LimitWeek(Config config, CliHost host, Action<string> log)
    {
        var now = NowAt(host);
        LimitReading? reading = null;
        if (config.LimitsFile is { } file && WeekLimit.ReadRecord(file) is { } record && WeekLimit.IsFresh(record, now))
        {
            reading = record;
            // Kept as the stored reading, so the probe isn't needed while a statusline keeps it fresh.
            Store(config, record, null);
        }
        else if (WeekLimit.FromState(LoadState(config.StateFile)["limits"]) is { } stored)
        {
            reading = stored;
            var today = DateOnly.FromDateTime(host.Now()).ToString("yyyy-MM-dd", En);
            if (stored.ResetsAt <= now && (string?)LoadState(config.StateFile)["limits_probed"] != today)
            {
                // Once each week, after the stored reset has passed: a reset that has moved is picked up within a week.
                try
                {
                    var (probed, said) = ProbeLimits(config, host);
                    log($"limits: {said}");
                    reading = probed ?? stored;
                }
                catch (Exception error) when (IsProbeFailure(error))
                {
                    log($"limits: couldn't read the weekly limit ({error.GetType().Name}: {error.Message}); using the last reset read, rolled forward");
                }
            }
        }
        if (reading is not null)
        {
            var window = WeekLimit.Window(reading, now);
            // A percentage read before this limit week began is last week's: left out.
            Used? used = reading.UsedPercent is { } percent && reading.ReadAt >= window.From ? new Used(percent, reading.ReadAt) : null;
            return new Limit(window, used);
        }
        return config.WeekResets is { } setting ? new Limit(WeekLimit.Window(setting, now, host.Zone), null) : null;
    }

    private static bool IsProbeFailure(Exception error) =>
        error is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException;

    /// <summary>Keeps a reading as <c>"limits"</c> in the state file (and, for a probe, the day it ran), only when
    /// something changed.</summary>
    private static void Store(Config config, LimitReading? reading, string? probedOn)
    {
        var state = LoadState(config.StateFile);
        var before = state.ToJsonString();
        if (reading is not null)
            state["limits"] = WeekLimit.ToState(reading);
        if (probedOn is not null)
            state["limits_probed"] = probedOn;
        if (state.ToJsonString() != before)
            SaveState(config.StateFile, state);
    }

    /// <summary>The probe: a one-word headless Haiku call, whose verbose stream carries the plan's weekly window.
    /// What it finds is stored; a missing or changed shape is "unknown" (null, and why), never an error. Throws only
    /// when claude can't be found, started or doesn't answer in 60 s.</summary>
    internal static (LimitReading? Reading, string Said) ProbeLimits(Config config, CliHost host)
    {
        var exe = host.FindClaude() ?? throw new InvalidOperationException("the claude CLI isn't on the PATH (is Claude Code installed?)");
        var folder = Path.GetDirectoryName(config.StateFile)!;
        Directory.CreateDirectory(folder);
        var environment = new Dictionary<string, string>(ClaudeRunner.HeadlessEnvironment);
        if (config.ClaudeDirGiven)
            environment["CLAUDE_CONFIG_DIR"] = config.ClaudeDir;
        var done = host.Claude.Run(exe, WeekLimit.ProbeArgs, WeekLimit.ProbeWord, folder, environment, WeekLimit.ProbeTimeout);
        var reading = WeekLimit.ParseProbe(done.StandardOutput, NowAt(host));
        Store(config, reading, DateOnly.FromDateTime(host.Now()).ToString("yyyy-MM-dd", En));
        if (reading is null)
            return (null, done.ExitCode != 0
                ? $"claude exited {done.ExitCode} without saying the weekly limit ({FirstLine(done.StandardError.Length > 0 ? done.StandardError : done.StandardOutput)})"
                : "Claude Code didn't report a weekly limit (an account without one, or a Claude Code that reports it differently)");
        var used = reading.UsedPercent is { } p ? $"; {p.ToString("0.#", En)}% used" : "";
        return (reading, $"the weekly limit resets {Local(reading.ResetsAt, host).ToString("ddd d MMM HH:mm", En)}{used}");
    }

    private static int Limits(Config config, CliHost host)
    {
        var log = Logger.Create(config.LogFile, null, clock: host.Now);
        try
        {
            var (reading, said) = ProbeLimits(config, host);
            log($"limits: {said}");
            host.Out.WriteLine(reading is not null
                ? $"Read just now (a one-word Haiku call): {said}. Stored for the report's limit week; a run reads it again once that reset has passed."
                : $"{char.ToUpperInvariant(said[0])}{said[1..]}. Nothing stored: the report leaves the limit week out"
                  + (config.WeekResets is not null ? ", or takes it from week_resets." : " unless week_resets is set."));
            return 0;
        }
        catch (Exception error) when (IsProbeFailure(error))
        {
            log($"limits: couldn't read the weekly limit ({error.GetType().Name}: {error.Message})");
            host.Err.WriteLine($"Couldn't read the weekly limit: {error.Message}");
            return 1;
        }
    }

    /// <summary>"claude-opus-5-5" as "Opus", for the log line: "claude-" and the version dropped.</summary>
    internal static string ShortModel(string model)
    {
        var name = model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ? model["claude-".Length..] : model;
        var words = name.Split('-').TakeWhile(w => w.Length > 0 && !char.IsDigit(w[0])).ToList();
        if (words.Count == 0)
            return model;
        var joined = string.Join(" ", words);
        return char.ToUpperInvariant(joined[0]) + joined[1..];
    }

    private static string Percent(JsonNode? share) =>
        ((share is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0) * 100).ToString("0.0", En) + "%";

    /// <summary>Asks the registry; a newer ccusage is said, and (with <paramref name="raise"/> and a [review] queue)
    /// raised as an item, once per version.</summary>
    internal static string CheckUpstream(Config config, CliHost host, Action<string> log, bool raise, string? bundled = null)
    {
        bundled ??= CcusageVersion(CcusagePath(config, host), config, host);
        var latest = Upstream.Parse(host.HttpGet(Upstream.Url(config.Upstream)));
        if (!Upstream.IsNewer(latest.Version, bundled))
            return $"ccusage {bundled} is the latest ({config.Upstream.Package} on {config.Upstream.Registry}).";
        var said = $"ccusage {latest.Version} is out; this ships {bundled}.";
        if (!raise || config.Review is null)
            return said + (raise ? " No [review] queue in the settings, so nothing was raised." : "");
        var state = LoadState(config.StateFile);
        if ((string?)state["upstream_raised"] == latest.Version)
            return said + " Already raised.";
        var id = config.Review.Open(host.Now).Add(config.Review.Source, Upstream.ItemType, Upstream.Item(bundled, latest, config.Upstream.Package));
        state["upstream_raised"] = latest.Version;
        SaveState(config.StateFile, state);
        log($"raised {Upstream.ItemType} {id}: ccusage {latest.Version} (ships {bundled})");
        return said + $" Raised for review ({id}).";
    }

    private static string Money(JsonNode? node) =>
        "$" + (node is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0).ToString("#,##0.00", En);

    private static double Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0;

    /// <summary>"2026-11-26" as "26 Nov" (as written, if it isn't a date).</summary>
    private static string Day(string? date) =>
        DateOnly.TryParseExact(date, "yyyy-MM-dd", En, DateTimeStyles.None, out var d) ? d.ToString("d MMM", En) : date ?? "";

    /// <summary>"2026-11-27T09:00" as "Fri 27 Nov 09:00" (as written, if it isn't a time).</summary>
    private static string Stamp(string? time) =>
        DateTime.TryParseExact(time, ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss"], En, DateTimeStyles.None, out var t) ? t.ToString("ddd d MMM HH:mm", En) : time ?? "";

    private static int Show(Config config, CliHost host, Options options)
    {
        if (!File.Exists(config.OutputFile))
        {
            host.Err.WriteLine($"No report yet at {config.OutputFile}. `claude-usage run` writes one.");
            return 1;
        }
        var text = File.ReadAllText(config.OutputFile);
        if (options.Json)
        {
            host.Out.WriteLine(text);
            return 0;
        }
        JsonObject report;
        try
        {
            report = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException error)
        {
            host.Err.WriteLine($"{config.OutputFile} can't be read ({error.Message}). `claude-usage run` writes it again.");
            return 1;
        }
        host.Out.WriteLine($"Claude Code usage, written {report["written"]} (ccusage {report["ccusage"]}; prices {report["prices"]}).");
        host.Out.WriteLine("Cost is US dollars at API prices: what the tokens would cost on the API, not what a subscription charges.");
        host.Out.WriteLine();
        host.Out.WriteLine($"{"Period",-18}{"Total",12}{"Yours",12}{"Unattended",12}{"Sessions",10}{"Tokens",17}");
        void Line(JsonObject p, string? label = null) =>
            host.Out.WriteLine($"{label ?? (string?)p["period"],-18}{Money(p["cost"]),12}{Money(p[Report.Interactive]),12}{Money(p[Report.Unattended]),12}"
                               + $"{(p["sessions"]?.GetValue<int>() ?? 0).ToString("#,##0", En),10}{(p["tokens"]?.GetValue<long>() ?? 0).ToString("#,##0", En),17}");
        if (report["today"] is JsonObject today)
            Line(today);
        var week = report["week"] as JsonObject;
        if (week is not null)
            Line(week, $"7 days to {Day((string?)week["to"])}");
        var months = (report["months"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        foreach (var month in months)
            Line(month);

        // Model rows: cost, share of the period's cost, yours and unattended (and a limit week's part of /usage's
        // percentage, when it was read). Models under 0.05% are one "others" line here, never in the file.
        void Models(JsonObject period, string heading)
        {
            var rows = (period["by_model"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var used = rows.Any(r => r["used_share"] is not null);
            if (heading.Length > 42)
            {
                host.Out.WriteLine(heading);
                heading = "";
            }
            host.Out.WriteLine($"{heading,-42}{"Cost",12}{"Share",8}{"Yours",12}{"Unattended",12}{(used ? "Of limit" : ""),10}".TrimEnd());
            var shown = rows.Where(r => r["share"] is null || Number(r["share"]) >= 0.0005).ToList();
            void Row(string name, double cost, double? share, double yours, double unattended, double? ofLimit) =>
                host.Out.WriteLine($"  {name,-40}{Money(cost),12}{(share is { } s ? (s * 100).ToString("0.0", En) + "%" : ""),8}{Money(yours),12}{Money(unattended),12}"
                                   + (used ? $"{(ofLimit is { } u ? u.ToString("0.0", En) + "%" : ""),10}" : ""));
            foreach (var m in shown)
                Row((string?)m["model"] ?? "", Number(m["cost"]), m["share"] is null ? null : Number(m["share"]),
                    Number(m[Report.Interactive]), Number(m[Report.Unattended]), m["used_share"] is null ? null : Number(m["used_share"]));
            var others = rows.Except(shown).ToList();
            if (others.Count > 0)
                Row($"others ({others.Count})", others.Sum(m => Number(m["cost"])), others.Sum(m => Number(m["share"])),
                    others.Sum(m => Number(m[Report.Interactive])), others.Sum(m => Number(m[Report.Unattended])),
                    used ? others.Sum(m => Number(m["used_share"])) : null);
        }

        if (week is not null || report["limit_week"] is JsonObject)
            host.Out.WriteLine();
        if (week is not null)
            Models(week, $"Last 7 days ({Day((string?)week["from"])} to {Day((string?)week["to"])}) by model");
        if (report["limit_week"] is JsonObject limit)
        {
            var used = limit["used"] is null ? "" : $"; {Number(limit["used"]).ToString("0.#", En)}% used at {Stamp((string?)limit["used_read"])}";
            Models(limit, $"Limit week (since {Stamp((string?)limit["from"])}; resets {Stamp((string?)limit["next"])}{used}): {Money(limit["cost"])}, by model");
        }
        if (week is not null)
            host.Out.WriteLine("Shares are of cost at API prices, this PC's Claude Code only.");
        if (months.Count > 0)
        {
            var month = months[0];
            host.Out.WriteLine();
            host.Out.WriteLine($"{month["period"]} by group:");
            foreach (var g in (month["by_group"] as JsonArray ?? []).OfType<JsonObject>())
                host.Out.WriteLine($"  {(string?)g["group"],-40}{Money(g["cost"]),12}{Money(g[Report.Interactive]),12}{Money(g[Report.Unattended]),12}"
                                   + $"{(g["sessions"]?.GetValue<int>() ?? 0).ToString("#,##0", En),10}");
            Models(month, $"{month["period"]} by model:");
            if (options.Folders)
            {
                host.Out.WriteLine($"{month["period"]}, the folders in \"{ClaudeUsage.Config.OtherGroup}\" (a [[group]] in the settings names them):");
                foreach (var f in (month["other_folders"] as JsonArray ?? []).OfType<JsonObject>())
                    host.Out.WriteLine($"  {Money(f["cost"]),12}  {(string?)f["folder"]}");
            }
        }
        return 0;
    }

    private static void Failed(Config config, CliHost host, Exception error, bool now)
    {
        try
        {
            Logger.Create(config.LogFile, null, clock: host.Now)($"run failed: {FailureText.Line(error)}{Settle.Note(error)}");
            // Notified on the third failure in a row, as the other tools do; at once for something that won't clear by
            // itself (the settings, a missing binary, a ccusage whose output isn't the shape this reads). Once only,
            // until a run succeeds.
            var state = LoadState(config.StateFile);
            var failures = (state["failures"]?.GetValue<int>() ?? 0) + 1;
            state["failures"] = failures;
            if (state["notified"] is null && (failures >= 3 || now))
            {
                if (config.Notify)
                    host.Notify("claude-usage couldn't run", [error.Message + Settle.Note(error), $"Log: {config.LogFile}"]);
                state["notified"] = host.Now().ToString("yyyy-MM-ddTHH:mm:ss", En);
            }
            SaveState(config.StateFile, state);
        }
        catch (Exception)
        {
            // nothing more can be done: the exit code says it failed
        }
    }

    private static void ForgetFailure(Config config)
    {
        var state = LoadState(config.StateFile);
        if (state.Remove("failures") | state.Remove("notified"))
            SaveState(config.StateFile, state);
    }

    internal static JsonObject LoadState(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? [] : [];
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return [];
        }
    }

    internal static void SaveState(string path, JsonObject state)
    {
        AtomicFile.Write(path, System.Text.Encoding.UTF8.GetBytes(state.ToJsonString()), "claude-usage's state");
    }

    /// <summary>autostart on|off|restart|status. A change Task Scheduler refuses (busy, another copy's task) is one line
    /// and exit 1, not a stack trace.</summary>
    private static int Autostart(Config config, string action, CliHost host)
    {
        try
        {
            return ChangeAutostart(config, action, host);
        }
        catch (TaskChangeException error)
        {
            return TaskChangeException.Report(error, host.Err, $"autostart {action}");
        }
    }

    private static int ChangeAutostart(Config config, string action, CliHost host)
    {
        var task = host.Task();
        switch (action)
        {
            case "on":
                var background = Path.Combine(host.ProgramDir, BackgroundExe);
                var exe = File.Exists(background) ? background : Path.Combine(host.ProgramDir, "claude-usage.exe");
                var schedule = config.Schedule.ToTaskSchedule(TaskKind.Job, TaskTimeLimit);
                var line = task.Enable(exe, ["--config", config.Path, "run"], Path.GetDirectoryName(config.Path), schedule);
                host.Out.WriteLine($"Autostart is on: '{TaskName}' runs {Describe(config.Schedule)}, and has run now.\n  {line}");
                return 0;
            case "off":
                host.Out.WriteLine(task.Disable() ? "Autostart is off." : "Autostart was already off.");
                return 0;
            case "restart":
                try
                {
                    host.Out.WriteLine(task.Restart() ? $"Started '{TaskName}' now." : "Autostart is off, so there's nothing to restart.");
                }
                catch (InvalidOperationException error) when (error is not TaskChangeException)
                {
                    host.Err.WriteLine(error.Message);
                    return 1;
                }
                return 0;
            default:
                var info = task.Status();
                if (info is null)
                    host.Out.WriteLine("Autostart is off. `claude-usage autostart on` turns it on.");
                else
                {
                    host.Out.WriteLine($"Autostart is on ('{TaskName}').");
                    foreach (var name in new[] { "state", "last_run", "last_result", "next_run", "command" })
                        host.Out.WriteLine($"  {name.Replace('_', ' '),-12} {info.GetValueOrDefault(name, "")}");
                    if (ScheduleDrift.Advice(ScheduleDrift.Check(info, config.Schedule.Fingerprint(TaskKind.Job)), "claude-usage") is { } advice)
                        host.Out.WriteLine($"  {advice}");
                }
                return 0;
        }
    }

    /// <summary>The task's triggers in words: "daily at 07:30, at logon" (and the unlock run, when there is one).</summary>
    internal static string Describe(ScheduleSettings s)
    {
        var parts = new List<string>();
        if (s.EveryMinutes is > 0 and var m)
            parts.Add($"every {m} minutes");
        else if (s.DailyAt is { } at)
            parts.Add($"daily at {at}");
        if (s.AtLogon)
            parts.Add("at logon");
        if (s.AfterUnlockMinutes > 0)
            parts.Add($"{s.AfterUnlockMinutes} minute(s) after each unlock");
        return string.Join(", ", parts);
    }

    private static Options? Parse(IReadOnlyList<string> argv, CliHost host)
    {
        var options = new Options();
        var i = 0;
        for (; i < argv.Count && argv[i].StartsWith('-'); i++)
        {
            var arg = argv[i];
            if (arg is "-h" or "--help")
            {
                host.Out.Write(Help);
                return null;
            }
            if (arg == "--version")
            {
                host.Out.WriteLine(Version);
                return null;
            }
            if (arg == "--config")
            {
                if (++i >= argv.Count)
                    throw new ArgumentsException("argument --config: expected one argument");
                options.Config = argv[i];
            }
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
                options.Config = arg["--config=".Length..];
            else
                throw new ArgumentsException($"unrecognized arguments: {arg}");
        }
        if (i >= argv.Count)
            throw new ArgumentsException("the following arguments are required: command");
        options.Command = argv[i++];
        if (!Commands.Contains(options.Command))
            throw new ArgumentsException($"argument command: invalid choice: '{options.Command}' (choose from {string.Join(", ", Commands.Select(c => $"'{c}'"))})");
        for (; i < argv.Count; i++)
        {
            var arg = argv[i];
            switch (options.Command, arg)
            {
                case (_, "-h" or "--help"):
                    host.Out.Write(Help);
                    return null;
                case ("show", "--folders"):
                    options.Folders = true;
                    break;
                case ("show", "--json"):
                    options.Json = true;
                    break;
                default:
                    if (arg.StartsWith('-') && arg != "-")
                        throw new ArgumentsException($"unrecognized arguments: {arg}");
                    options.Args.Add(arg);
                    break;
            }
        }
        var max = options.Command == "autostart" ? 1 : 0;
        if (options.Command == "autostart" && options.Args.Count == 0)
            throw new ArgumentsException("the following arguments are required: action");
        if (options.Args.Count > max)
            throw new ArgumentsException($"unrecognized arguments: {string.Join(" ", options.Args.Skip(max))}");
        if (options.Command == "autostart" && options.Args[0] is not ("on" or "off" or "restart" or "status"))
            throw new ArgumentsException($"argument action: invalid choice: '{options.Args[0]}' (choose from 'on', 'off', 'restart', 'status')");
        return options;
    }
}
