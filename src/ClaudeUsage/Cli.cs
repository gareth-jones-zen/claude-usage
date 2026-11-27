using System.Globalization;
using System.Reflection;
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
    public Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>, ProcessResult> Start { get; init; } = Ccusage.Start;
    public Func<string, string> HttpGet { get; init; } = Upstream.Get;
    public Action<string, IEnumerable<string>> Notify { get; init; } = Toast.Notify;
    public Func<ITask> Task { get; init; } = () => new ScheduledTask(Cli.TaskName,
        "Works out what Claude Code has used, for the assistant's screen (claude-usage run).");
    public string ProgramDir { get; init; } = AppContext.BaseDirectory;
    public bool Lock { get; init; } = true;
}

/// <summary>claude-usage: what Claude Code has used, by month, split by who started each session (you, or an
/// unattended job) and by folder group, from the ccusage binary shipped beside it. Exit codes: 0 done; 1 failed;
/// 2 settings or arguments.</summary>
public static class Cli
{
    public const string Prog = "claude-usage";
    public const string TaskName = "claude-usage run";
    public const string BackgroundExe = "claude-usage-background.exe";

    private const string Usage = "usage: claude-usage [-h] [--version] [--config CONFIG] {run,show,upstream,autostart,config} ...";

    // Explicit "\n" throughout (a raw literal would take the .cs file's line endings).
    public const string Help =
        Usage + "\n\n" +
        "claude-usage: what Claude Code has used, by month: tokens and what they'd cost at API prices, split by who\n" +
        "started each session (you, or an unattended job) and by groups of folders you name. The figures are ccusage's\n" +
        "(https://github.com/ccusage/ccusage), whose binary ships beside this one: no Node needed.\n\n" +
        "    claude-usage run                work it out and write the report file (the scheduled task runs this)\n" +
        "    claude-usage show               the last report as a table (--folders: what's in \"Other\"; --json)\n" +
        "    claude-usage upstream           is there a newer ccusage than the one shipped? (asks npm's registry)\n" +
        "    claude-usage autostart on       run daily and at logon (off, restart, status)\n" +
        "    claude-usage config             create the settings file (if missing) and say where it is\n\n" +
        "options:\n" +
        "  -h, --help       show this help message and exit\n" +
        "  --version        show program's version number and exit\n" +
        "  --config CONFIG  settings file (default %APPDATA%\\claude-usage\\config.toml)\n";

    private static readonly string[] Commands = ["run", "show", "upstream", "autostart", "config"];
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
            using var held = host.Lock ? Locks.Exclusive("claude-usage-" + Locks.Key(config.Path), 300) : null;
            var code = Collect(config, host);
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
        var said = host.Start(exe, ["--version"], Ccusage.Environment(config));
        if (said.Code != 0)
            throw new InvalidDataException($"ccusage --version failed ({said.Code}): {said.Err.Trim()}");
        return Ccusage.ParseVersion(said.Out);
    }

    /// <summary>One period's sessions. A failure with fetched prices is tried once more with ccusage's built-in ones
    /// (no network on waking, say), and the report says which it used.</summary>
    private static List<SessionCost> Sessions(string exe, Config config, CliHost host, DateOnly from, DateOnly to, ref bool offline, Action<string> log)
    {
        var environment = Ccusage.Environment(config);
        var result = host.Start(exe, Ccusage.SessionArgs(from, to, offline), environment);
        if (result.Code != 0 && !offline)
        {
            log($"ccusage failed with fetched prices ({result.Code}: {FirstLine(result.Err)}); using its built-in prices for this run");
            offline = true;
            result = host.Start(exe, Ccusage.SessionArgs(from, to, true), environment);
        }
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
        var exe = CcusagePath(config, host);
        var version = CcusageVersion(exe, config, host);
        var now = host.Now();
        var today = DateOnly.FromDateTime(now);
        var offline = config.Offline;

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
            months.Add((JsonNode)Report.Period(config, label, Sessions(exe, config, host, from, to, ref offline, log), Info));
        var day = Report.Period(config, today.ToString("yyyy-MM-dd", En), Sessions(exe, config, host, today, today, ref offline, log), Info);

        var report = new JsonObject
        {
            ["written"] = now.ToString("yyyy-MM-ddTHH:mm:ss", En),
            ["tool"] = Version,
            ["ccusage"] = version,
            ["prices"] = offline ? "ccusage's built-in" : "fetched by ccusage",
            ["cost_is"] = "US dollars at API prices: what the tokens would cost on the API, not what a subscription charges",
            ["today"] = day,
            ["months"] = months,
        };
        Report.Save(config.OutputFile, report);
        var thisMonth = (JsonObject)months[0]!;
        var done = $"{thisMonth["period"]}: {Money(thisMonth["cost"])} ({Money(thisMonth[Report.Interactive])} yours, "
                   + $"{Money(thisMonth[Report.Unattended])} unattended) in {thisMonth["sessions"]} sessions; today {Money(day["cost"])}. "
                   + $"ccusage {version}. Written to {config.OutputFile}";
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
        host.Out.WriteLine($"{"Period",-11}{"Total",12}{"Yours",12}{"Unattended",12}{"Sessions",10}{"Tokens",17}");
        void Line(JsonObject p) =>
            host.Out.WriteLine($"{(string?)p["period"],-11}{Money(p["cost"]),12}{Money(p[Report.Interactive]),12}{Money(p[Report.Unattended]),12}"
                               + $"{(p["sessions"]?.GetValue<int>() ?? 0).ToString("#,##0", En),10}{(p["tokens"]?.GetValue<long>() ?? 0).ToString("#,##0", En),17}");
        if (report["today"] is JsonObject today)
            Line(today);
        var months = (report["months"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        foreach (var month in months)
            Line(month);
        if (months.Count > 0)
        {
            var month = months[0];
            host.Out.WriteLine();
            host.Out.WriteLine($"{month["period"]} by group:");
            foreach (var g in (month["by_group"] as JsonArray ?? []).OfType<JsonObject>())
                host.Out.WriteLine($"  {(string?)g["group"],-28}{Money(g["cost"]),12}{Money(g[Report.Interactive]),12}{Money(g[Report.Unattended]),12}"
                                   + $"{(g["sessions"]?.GetValue<int>() ?? 0).ToString("#,##0", En),10}");
            host.Out.WriteLine($"{month["period"]} by model:");
            foreach (var m in (month["by_model"] as JsonArray ?? []).OfType<JsonObject>())
                host.Out.WriteLine($"  {(string?)m["model"],-28}{Money(m["cost"]),12}");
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
            Logger.Create(config.LogFile, null, clock: host.Now)($"run failed: {error.GetType().Name}: {error.Message}");
            // Notified on the third failure in a row, as the other tools do; at once for something that won't clear by
            // itself (the settings, a missing binary, a ccusage whose output isn't the shape this reads). Once only,
            // until a run succeeds.
            var state = LoadState(config.StateFile);
            var failures = (state["failures"]?.GetValue<int>() ?? 0) + 1;
            state["failures"] = failures;
            if (state["notified"] is null && (failures >= 3 || now))
            {
                if (config.Notify)
                    host.Notify("claude-usage couldn't run", [error.Message, $"Log: {config.LogFile}"]);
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
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", state.ToJsonString());
        File.Move(path + ".tmp", path, true);
    }

    private static int Autostart(Config config, string action, CliHost host)
    {
        var task = host.Task();
        switch (action)
        {
            case "on":
                var background = Path.Combine(host.ProgramDir, BackgroundExe);
                var exe = File.Exists(background) ? background : Path.Combine(host.ProgramDir, "claude-usage.exe");
                var schedule = config.Schedule.ToTaskSchedule(TaskKind.Job, TimeSpan.FromMinutes(5));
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
                catch (InvalidOperationException error)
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
