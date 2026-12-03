using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinBackground;

namespace ClaudeUsage;

/// <summary>What a process said: its exit code, standard output and standard error.</summary>
public sealed record ProcessResult(int Code, string Out, string Err);

/// <summary>One model's share of a session in a period.</summary>
public sealed record ModelCost(string Model, double Cost, long Tokens);

/// <summary>One session's usage inside a period, as ccusage reports it. <paramref name="Project"/> is the session's
/// folder under Claude Code's projects folder.</summary>
public sealed record SessionCost(string SessionId, string Project, double Cost, long Tokens, IReadOnlyList<ModelCost> Models);

/// <summary>How a session was started ("cli", "sdk-cli", ...; "unknown" when its log doesn't say) and its working folder.</summary>
public sealed record SessionInfo(string Entrypoint, string Folder);

/// <summary>Runs the ccusage binary and reads its JSON.</summary>
public static class Ccusage
{
    public const string ExeName = "ccusage.exe";
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>How long a call with ccusage's built-in prices may take.</summary>
    public static readonly TimeSpan OfflineTimeout = TimeSpan.FromMinutes(3);

    /// <summary>How long a call that fetches prices may take before it's tried with the built-in ones: a fetch that
    /// hangs (a network still coming up at logon) mustn't use up the task's five minutes.</summary>
    public static readonly TimeSpan FetchedTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Starts a program and waits for it (<paramref name="timeout"/> at most), with extra environment variables.</summary>
    public static ProcessResult Start(string exe, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Couldn't start {exe}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            try
            {
                process.Kill(true);
            }
            catch (InvalidOperationException)
            {
                // it ended by itself
            }
            throw new TimeoutException($"{Path.GetFileName(exe)} {string.Join(" ", args)} didn't finish in {timeout.TotalSeconds:0} s.");
        }
        return new ProcessResult(process.ExitCode, output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult());
    }

    /// <summary>The environment every ccusage run gets: no colour, telemetry off unless the settings turn it on, and
    /// Claude Code's folder when the settings name one.</summary>
    public static Dictionary<string, string> Environment(Config config)
    {
        var environment = new Dictionary<string, string> { ["NO_COLOR"] = "1" };
        if (!config.Telemetry)
            environment["DO_NOT_TRACK"] = "1";
        if (config.ClaudeDirGiven)
            environment["CLAUDE_CONFIG_DIR"] = config.ClaudeDir;
        return environment;
    }

    /// <summary>The arguments for one period's sessions (both days included). With <paramref name="zone"/>, ccusage
    /// decides each message's day in that zone, not the system's.</summary>
    public static string[] SessionArgs(DateOnly from, DateOnly to, bool offline, string? zone = null)
    {
        var args = new List<string> { "claude", "session", "--json", "--since", from.ToString("yyyyMMdd", En), "--until", to.ToString("yyyyMMdd", En) };
        if (zone is not null)
        {
            args.Add("--timezone");
            args.Add(zone);
        }
        if (offline)
            args.Add("--offline");
        return [.. args];
    }

    /// <summary>"ccusage 20.1.2" as "20.1.2".</summary>
    public static string ParseVersion(string said)
    {
        var words = said.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var version = words.LastOrDefault(w => w.Length > 0 && char.IsDigit(w[0]));
        return version ?? throw new InvalidDataException($"ccusage --version said '{said.Trim()}', which has no version in it.");
    }

    /// <summary>The sessions in `ccusage claude session --json`. A shape this doesn't know is an InvalidDataException
    /// that says so (a new ccusage may have changed it), never a report of zeros.</summary>
    public static List<SessionCost> ParseSessions(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"ccusage's output isn't JSON: {error.Message}");
        }
        if (root is not JsonObject top || top["sessions"] is not JsonArray rows)
            throw new InvalidDataException("ccusage's JSON has no \"sessions\" list: this ccusage's output isn't the shape claude-usage reads.");
        var sessions = new List<SessionCost>();
        foreach (var row in rows)
        {
            if (row is not JsonObject session || Text(session["sessionId"]) is not { Length: > 0 } id || Number(session["totalCost"]) is not { } cost)
                throw new InvalidDataException("a session in ccusage's JSON has no sessionId or totalCost: this ccusage's output isn't the shape claude-usage reads.");
            var models = new List<ModelCost>();
            if (session["modelBreakdowns"] is JsonArray breakdowns)
                foreach (var b in breakdowns.OfType<JsonObject>())
                    models.Add(new ModelCost(Text(b["modelName"]) ?? "unknown", Number(b["cost"]) ?? 0,
                        Whole(b["inputTokens"]) + Whole(b["outputTokens"]) + Whole(b["cacheCreationTokens"]) + Whole(b["cacheReadTokens"])));
            sessions.Add(new SessionCost(id, Text(session["projectPath"]) ?? "", cost, Whole(session["totalTokens"]), models));
        }
        return sessions;
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static long Whole(JsonNode? node) =>
        node is JsonValue v ? v.TryGetValue<long>(out var n) ? n : v.TryGetValue<double>(out var d) ? (long)d : 0 : 0;
}

/// <summary>Claude Code's session logs: how each session was started, and where.</summary>
public static class SessionLogs
{
    public const string Unknown = "unknown";

    /// <summary>How many lines of a log are read looking for the entrypoint (it's on the first message line).</summary>
    private const int MaxLines = 200;

    /// <summary>Reads the start of <c>{claudeDir}\projects\{project}\{sessionId}.jsonl</c>. No log, or one that doesn't
    /// say, is "unknown" in the project folder: never an error, as logs are cleared and sub-agents have their own.</summary>
    public static SessionInfo Read(string claudeDir, string project, string sessionId)
    {
        var fallback = new SessionInfo(Unknown, project);
        if (project.Length == 0 || project.IndexOfAny(['/', '\\', ':']) >= 0 || project.Contains("..", StringComparison.Ordinal)
            || sessionId.IndexOfAny(['/', '\\', ':']) >= 0 || sessionId.Contains("..", StringComparison.Ordinal))
            return fallback;
        var path = Path.Combine(claudeDir, "projects", project, sessionId + ".jsonl");
        try
        {
            if (!File.Exists(path))
                return fallback;
            // Shared for writing: a session in progress is appending to it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? folder = null;
            for (var i = 0; i < MaxLines && reader.ReadLine() is { } line; i++)
            {
                if (!line.Contains("\"entrypoint\"", StringComparison.Ordinal) && !(folder is null && line.Contains("\"cwd\"", StringComparison.Ordinal)))
                    continue;
                JsonObject? entry;
                try
                {
                    entry = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }
                if (entry is null)
                    continue;
                if (entry["cwd"] is JsonValue cwd && cwd.TryGetValue<string>(out var where) && where.Length > 0)
                    folder ??= where;
                if (entry["entrypoint"] is JsonValue ep && ep.TryGetValue<string>(out var entrypoint) && entrypoint.Length > 0)
                    return new SessionInfo(entrypoint, folder ?? project);
            }
            return new SessionInfo(Unknown, folder ?? project);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }
}

/// <summary>Builds the report: each period's cost and tokens, split by who started the session and by group.</summary>
public static class Report
{
    public const string Interactive = "interactive";
    public const string Unattended = "unattended";

    public static string Kind(Config config, string entrypoint) =>
        entrypoint == SessionLogs.Unknown ? SessionLogs.Unknown
        : config.UnattendedEntrypoints.Contains(entrypoint, StringComparer.OrdinalIgnoreCase) ? Unattended : Interactive;

    public static string GroupOf(Config config, string folder)
    {
        foreach (var group in config.Groups)
            foreach (var pattern in group.Folders)
            {
                try
                {
                    if (pattern.IsMatch(folder))
                        return group.Name;
                }
                catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                {
                    // a pattern that takes over a second on a folder name doesn't match it
                }
            }
        return Config.OtherGroup;
    }

    private sealed class Sum
    {
        public double Cost;
        public long Tokens;
        public int Sessions;
        public double Interactive;
        public double Unattended;

        public void Add(double cost, long tokens, string? kind = null, bool session = true)
        {
            Cost += cost;
            Tokens += tokens;
            if (session)
                Sessions++;
            if (kind == Report.Interactive)
                Interactive += cost;
            else if (kind == Report.Unattended)
                Unattended += cost;
        }
    }

    private static double Money(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>One period (a month, a day, a week) from its sessions. <paramref name="info"/> says how a session was
    /// started; <paramref name="header"/>'s fields go after "period" (a week's from and to, say).</summary>
    public static JsonObject Period(Config config, string label, IReadOnlyList<SessionCost> sessions, Func<SessionCost, SessionInfo> info,
        IEnumerable<KeyValuePair<string, JsonNode?>>? header = null)
    {
        var total = new Sum();
        var kinds = new SortedDictionary<string, Sum>(StringComparer.Ordinal);
        var groups = new Dictionary<string, Sum>(StringComparer.OrdinalIgnoreCase);
        var entrypoints = new SortedDictionary<string, Sum>(StringComparer.Ordinal);
        var models = new Dictionary<string, Sum>(StringComparer.Ordinal);
        var other = new Dictionary<string, Sum>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in sessions)
        {
            var about = info(session);
            var kind = Kind(config, about.Entrypoint);
            var group = GroupOf(config, about.Folder);
            total.Add(session.Cost, session.Tokens, kind);
            Bucket(kinds, kind).Add(session.Cost, session.Tokens, kind);
            Bucket(groups, group).Add(session.Cost, session.Tokens, kind);
            Bucket(entrypoints, about.Entrypoint).Add(session.Cost, session.Tokens, kind);
            if (group == Config.OtherGroup)
                Bucket(other, about.Folder).Add(session.Cost, session.Tokens, kind);
            // A session is one kind, so a model's cost splits as its sessions do.
            foreach (var model in session.Models)
                Bucket(models, model.Model).Add(model.Cost, model.Tokens, kind, session: false);
        }
        // Shares are of the models' costs summed, so they add up to 1 (to rounding).
        var modelsCost = models.Values.Sum(m => m.Cost);

        JsonObject Row(string key, string name, Sum sum, bool split)
        {
            var row = new JsonObject { [key] = name, ["cost"] = Money(sum.Cost), ["tokens"] = sum.Tokens };
            if (key != "model")
                row["sessions"] = sum.Sessions;
            else
                row["share"] = Share(sum.Cost, modelsCost);
            if (split)
            {
                row[Interactive] = Money(sum.Interactive);
                row[Unattended] = Money(sum.Unattended);
            }
            return row;
        }
        JsonArray Rows(string key, IEnumerable<KeyValuePair<string, Sum>> from, bool split, int take = int.MaxValue) =>
            new([.. from.OrderByDescending(p => p.Value.Cost).ThenBy(p => p.Key, StringComparer.Ordinal).Take(take).Select(p => (JsonNode)Row(key, p.Key, p.Value, split))]);

        var period = new JsonObject { ["period"] = label };
        foreach (var (key, value) in header ?? [])
            period[key] = value;
        period["cost"] = Money(total.Cost);
        period["tokens"] = total.Tokens;
        period["sessions"] = total.Sessions;
        period[Interactive] = Money(total.Interactive);
        period[Unattended] = Money(total.Unattended);
        period["by_kind"] = Rows("kind", kinds, false);
        period["by_group"] = Rows("group", groups, true);
        period["by_entrypoint"] = Rows("entrypoint", entrypoints, false);
        period["by_model"] = Rows("model", models, true);
        // The folders nothing groups, biggest first: what to write a [[group]] for.
        period["other_folders"] = Rows("folder", other, false, 15);
        return period;
    }

    /// <summary>A fraction of the whole, three places; 0 when the whole is nothing.</summary>
    public static double Share(double part, double whole) =>
        whole > 0 ? Math.Round(part / whole, 3, MidpointRounding.AwayFromZero) : 0;

    /// <summary>Each model's part of a used percentage (its share of cost times the percentage), one place.</summary>
    public static void AddUsedShares(JsonObject period, double usedPercent)
    {
        foreach (var row in (period["by_model"] as JsonArray ?? []).OfType<JsonObject>())
            row["used_share"] = Math.Round((row["share"]?.GetValue<double>() ?? 0) * usedPercent, 1, MidpointRounding.AwayFromZero);
    }

    /// <summary>The last 7 days: today and the six before.</summary>
    public static (DateOnly From, DateOnly To) WeekRange(DateOnly today) => (today.AddDays(-6), today);

    private static Sum Bucket<TDictionary>(TDictionary sums, string key) where TDictionary : IDictionary<string, Sum>
    {
        if (!sums.TryGetValue(key, out var sum))
            sums[key] = sum = new Sum();
        return sum;
    }

    /// <summary>The first and last day of each of the last <paramref name="months"/> months, this one first.</summary>
    public static List<(string Label, DateOnly From, DateOnly To)> MonthRanges(DateOnly today, int months)
    {
        var ranges = new List<(string, DateOnly, DateOnly)>();
        var first = new DateOnly(today.Year, today.Month, 1);
        for (var i = 0; i < months; i++)
        {
            var from = first.AddMonths(-i);
            ranges.Add((from.ToString("yyyy-MM", CultureInfo.InvariantCulture), from, from.AddMonths(1).AddDays(-1)));
        }
        return ranges;
    }

    /// <summary>Indented JSON, written through a temporary file so a reader never sees half of it.</summary>
    public static void Save(string path, JsonObject report)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = File.Create(path + ".tmp"))
        // Relaxed escaping: "Etc/GMT+9" and folder names stay as written (the file is read as JSON, never as HTML).
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            report.WriteTo(writer);
        AtomicFile.Replace(path + ".tmp", path, "claude-usage's report");
    }
}
