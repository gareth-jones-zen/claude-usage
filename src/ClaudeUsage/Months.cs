using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinBackground;

namespace ClaudeUsage;

/// <summary>One kept session: what ccusage said of it in its month, and how and where it was started.</summary>
public sealed record KeptSession(SessionCost Cost, SessionInfo Info);

/// <summary>A closed month's sessions, kept so they aren't asked of ccusage again: when it was kept, by which
/// ccusage, with which prices ("built-in" or "fetched").</summary>
public sealed record KeptMonth(string Month, string Kept, string Ccusage, string Prices, IReadOnlyList<KeptSession> Sessions);

/// <summary>The kept months (0.3.0): each closed month's sessions in <see cref="FileName"/> beside the state file, kept
/// from the 2nd of the next month, so a run asks ccusage for this month, today, the last 7 days and the limit week
/// only. Every ccusage call reads every log, whatever its dates, so each month not asked is a whole re-read saved; and
/// a kept month stops shrinking as Claude Code deletes its old logs. The sessions are kept, not the totals, so
/// [[group]]s and unattended_entrypoints still apply to them.</summary>
public static class KeptMonths
{
    public const string FileName = "claude-usage-months.json";
    private const int Format = 1;
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public static string PathFor(Config config) => Path.Combine(Path.GetDirectoryName(config.StateFile)!, FileName);

    /// <summary>A month is kept from the 2nd of the next month: a session running past midnight on the last day can't
    /// still be writing to it.</summary>
    public static bool Closed(DateOnly monthStart, DateOnly today) => today >= monthStart.AddMonths(1).AddDays(1);

    /// <summary>The kept months by "yyyy-MM"; empty when there's no file. A file that can't be read (not JSON, or not
    /// this shape) is an InvalidDataException saying why.</summary>
    public static Dictionary<string, KeptMonth> Read(string path)
    {
        var months = new Dictionary<string, KeptMonth>(StringComparer.Ordinal);
        if (!File.Exists(path))
            return months;
        JsonObject root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidDataException("not a JSON object");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"not JSON ({error.Message})");
        }
        if (root["format"] is not JsonValue f || !f.TryGetValue<int>(out var format) || format != Format)
            throw new InvalidDataException($"not format {Format}");
        if (root["months"] is not JsonArray list)
            throw new InvalidDataException("no \"months\" list");
        foreach (var node in list)
        {
            if (node is not JsonObject m || Text(m["month"]) is not { } label || !DateOnly.TryParseExact(label + "-01", "yyyy-MM-dd", En, DateTimeStyles.None, out _)
                || m["sessions"] is not JsonArray rows)
                throw new InvalidDataException("a month without a \"month\" (yyyy-MM) or \"sessions\"");
            var sessions = new List<KeptSession>();
            foreach (var row in rows)
            {
                if (row is not JsonObject s || Text(s["id"]) is not { Length: > 0 } id || s["cost"] is not JsonValue cost || !cost.TryGetValue<double>(out var c))
                    throw new InvalidDataException($"{label}: a session without an id or cost");
                var models = new List<ModelCost>();
                foreach (var model in s["models"] as JsonArray ?? [])
                    if (model is JsonObject o)
                        models.Add(new ModelCost(Text(o["model"]) ?? "unknown", Number(o["cost"]), Whole(o["tokens"])));
                sessions.Add(new KeptSession(new SessionCost(id, Text(s["project"]) ?? "", c, Whole(s["tokens"]), models),
                    new SessionInfo(Text(s["entrypoint"]) ?? SessionLogs.Unknown, Text(s["folder"]) ?? Text(s["project"]) ?? "")));
            }
            months[label] = new KeptMonth(label, Text(m["kept"]) ?? "", Text(m["ccusage"]) ?? "", Text(m["prices"]) ?? "", sessions);
        }
        return months;
    }

    /// <summary>Writes the months, newest first, through AtomicFile (a reader never sees half of it).</summary>
    public static void Write(string path, IEnumerable<KeptMonth> months)
    {
        var list = new JsonArray();
        foreach (var month in months.OrderByDescending(m => m.Month, StringComparer.Ordinal))
        {
            var sessions = new JsonArray();
            foreach (var (cost, info) in month.Sessions)
            {
                var models = new JsonArray();
                foreach (var m in cost.Models)
                    models.Add((JsonNode)new JsonObject { ["model"] = m.Model, ["cost"] = m.Cost, ["tokens"] = m.Tokens });
                sessions.Add((JsonNode)new JsonObject
                {
                    ["id"] = cost.SessionId, ["project"] = cost.Project, ["cost"] = cost.Cost, ["tokens"] = cost.Tokens,
                    ["entrypoint"] = info.Entrypoint, ["folder"] = info.Folder, ["models"] = models,
                });
            }
            list.Add((JsonNode)new JsonObject
            {
                ["month"] = month.Month, ["kept"] = month.Kept, ["ccusage"] = month.Ccusage, ["prices"] = month.Prices,
                ["sessions"] = sessions,
            });
        }
        var root = new JsonObject
        {
            ["format"] = Format,
            ["about"] = "claude-usage's kept months: each closed month's sessions, so a run doesn't ask ccusage for them again. "
                        + "`claude-usage run --refresh-months` reads them again; deleting this file means they're read from the logs still there.",
            ["months"] = list,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            root.WriteTo(writer);
        AtomicFile.Write(path, buffer.ToArray(), "claude-usage's kept months");
    }

    /// <summary>A month read again (<c>run --refresh-months</c>): ccusage's answer for each session it still has logs
    /// for, and the kept session for each it hasn't (its logs gone since), so reading a month again never shrinks it.
    /// A session's kept start (entrypoint, folder) stands when its log can no longer say.</summary>
    public static List<KeptSession> Merge(IReadOnlyList<KeptSession> kept, IReadOnlyList<KeptSession> fresh)
    {
        static string Key(SessionCost s) => s.Project + "/" + s.SessionId;
        var before = kept.ToDictionary(k => Key(k.Cost), StringComparer.Ordinal);
        var merged = new List<KeptSession>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in fresh)
        {
            var key = Key(session.Cost);
            seen.Add(key);
            merged.Add(session.Info.Entrypoint == SessionLogs.Unknown && before.TryGetValue(key, out var old) && old.Info.Entrypoint != SessionLogs.Unknown
                ? session with { Info = old.Info }
                : session);
        }
        merged.AddRange(kept.Where(k => !seen.Contains(Key(k.Cost))));
        return merged;
    }

    /// <summary>Moves an unreadable file aside (".unreadable"), so the next write doesn't lose what's in it; the path it
    /// went to, or null if it couldn't be moved.</summary>
    public static string? MoveAside(string path)
    {
        var aside = path + ".unreadable";
        try
        {
            File.Move(path, aside, overwrite: true);
            return aside;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0;

    private static long Whole(JsonNode? node) =>
        node is JsonValue v ? v.TryGetValue<long>(out var n) ? n : v.TryGetValue<double>(out var d) ? (long)d : 0 : 0;
}

/// <summary>The run's time ran out before every period was asked (0.3.0): a clean failure, counted like any other,
/// and the last good report stays.</summary>
public sealed class RunOutOfTimeException(int done, int total, TimeSpan awake, TimeSpan limit)
    : Exception((total == 0 ? "ran out of time before any period was asked" : $"ran out of time: {done} of {total} periods done")
                + $" after {Words(awake)} awake (the task stops a run at {Words(limit)}); the last good report stays")
{
    public int Done { get; } = done;
    public int Total { get; } = total;

    internal static string Words(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" + (t.Seconds > 0 ? $" {t.Seconds} s" : "") : $"{Math.Max(0, (int)t.TotalSeconds)} s";
}

/// <summary>The run's deadline (0.3.0): each ccusage call may take the smaller of its own timeout and what's left of
/// the task's limit, less <see cref="Margin"/> (for the report, the log line and a notification); with less than that
/// left, the run stops cleanly. The time is the run's time awake, as Task Scheduler's limit is.</summary>
public sealed class RunDeadline(Func<TimeSpan> elapsed, TimeSpan limit)
{
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);

    /// <summary>Periods asked of ccusage so far, and how many the run will ask.</summary>
    public int Done { get; set; }
    public int Total { get; set; }

    /// <summary>The timeout for the next call, and whether the deadline shortened it; throws
    /// <see cref="RunOutOfTimeException"/> with under <see cref="Margin"/> left.</summary>
    public TimeSpan Timeout(TimeSpan perCall, out bool capped)
    {
        var left = limit - elapsed() - Margin;
        if (left <= TimeSpan.Zero)
            throw OutOfTime();
        capped = left < perCall;
        return capped ? left : perCall;
    }

    public RunOutOfTimeException OutOfTime() => new(Done, Total, elapsed(), limit);
}
