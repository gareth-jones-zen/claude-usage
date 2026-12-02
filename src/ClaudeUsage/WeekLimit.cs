using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClaudeUsage;

/// <summary>The plan's weekly limit as last read: when it next resets, how much of it was used (a percentage, when
/// known), when that was read, and where from ("statusline" or "probe").</summary>
public sealed record LimitReading(DateTimeOffset ResetsAt, double? UsedPercent, DateTimeOffset ReadAt, string Source);

/// <summary>`week_resets`: a day and a whole hour, local time, as /usage shows the reset.</summary>
public sealed record WeekResets(DayOfWeek Day, int Hour);

/// <summary>One limit week: from the last reset to the next, the fixed-offset zone that puts the reset hour at
/// midnight (so ccusage's days run reset to reset), and the days to ask ccusage for in that zone.</summary>
public sealed record LimitWindow(DateTimeOffset From, DateTimeOffset Next, string Zone, DateOnly Since, DateOnly Until, string Source);

/// <summary>The plan's weekly limit: where its reset comes from, and the window it gives.
///
/// Sources, in order: a statusline's record of Claude Code's <c>rate_limits</c> (<c>limits_file</c>) when it's under
/// an hour old; the reading stored by the probe (<c>claude-usage limits</c>: a one-word headless Haiku call whose
/// verbose stream carries a <c>rate_limit_event</c>); <c>week_resets</c> in the settings. Neither the record nor the
/// stream is a documented contract, so a missing or changed shape is "unknown", never an error.</summary>
public static class WeekLimit
{
    public const string Statusline = "statusline";
    public const string Probe = "probe";
    public const string Setting = "week_resets";

    public static readonly TimeSpan Week = TimeSpan.FromDays(7);
    /// <summary>A statusline record older than this isn't read: the probe's stored reading is used instead.</summary>
    public static readonly TimeSpan FreshRecord = TimeSpan.FromHours(1);
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The probe's prompt, on stdin: one word, so the call costs next to nothing.</summary>
    public const string ProbeWord = "hi";

    /// <summary>The probe: Claude Code headless, Haiku, no tools, the verbose stream (which carries the rate-limit event).</summary>
    public static readonly string[] ProbeArgs = ["-p", "--model", "haiku", "--output-format", "stream-json", "--verbose", "--tools", ""];

    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>"Thu 18:00" or "thursday 18:00": a day and a time on the hour. Anything else is a FormatException
    /// that says why.</summary>
    public static WeekResets ParseWeekResets(string text)
    {
        var match = Regex.Match(text.Trim(), @"^(?<day>[A-Za-z]+)\s+(?<hour>\d{1,2}):(?<minute>\d{2})$", RegexOptions.CultureInvariant);
        if (!match.Success)
            throw new FormatException($"week_resets should be a day and a time, as /usage shows the reset (\"Thu 18:00\"), not '{text}'.");
        var word = match.Groups["day"].Value;
        DayOfWeek? day = null;
        foreach (var d in Enum.GetValues<DayOfWeek>())
        {
            var name = d.ToString();
            if (word.Equals(name, StringComparison.OrdinalIgnoreCase) || word.Equals(name[..3], StringComparison.OrdinalIgnoreCase))
                day = d;
        }
        if (day is null)
            throw new FormatException($"week_resets: '{word}' isn't a day (Mon to Sun, or the day in full).");
        var hour = int.Parse(match.Groups["hour"].Value, En);
        var minute = int.Parse(match.Groups["minute"].Value, En);
        if (hour > 23 || minute > 59)
            throw new FormatException($"week_resets: '{match.Groups["hour"].Value}:{match.Groups["minute"].Value}' isn't a time.");
        if (minute != 0)
            throw new FormatException("week_resets should be on the hour (\"18:00\"): the limit week is aligned to whole hours.");
        return new WeekResets(day.Value, hour);
    }

    /// <summary>The probe's stream (one JSON object a line): the last <c>rate_limit_event</c>'s
    /// <c>rate_limit_info.unifiedWindows.seven_day</c> {utilization (0 to 1), resetsAt (epoch seconds)}. Null when
    /// there's none, or its shape isn't that.</summary>
    public static LimitReading? ParseProbe(string stream, DateTimeOffset now)
    {
        LimitReading? found = null;
        foreach (var raw in stream.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.Contains("rate_limit_event", StringComparison.Ordinal))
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
            if (Text(entry?["type"]) != "rate_limit_event"
                || entry?["rate_limit_info"]?["unifiedWindows"]?["seven_day"] is not JsonObject week
                || Epoch(week["resetsAt"]) is not { } resets)
                continue;
            var used = Number(week["utilization"]) is double u && u is >= 0 and <= 2 ? Math.Round(u * 100, 1) : (double?)null;
            found = new LimitReading(resets, used, now, Probe);
        }
        return found;
    }

    /// <summary>A statusline's record: <c>{"read_at": epoch, "rate_limits": {"seven_day": {"resets_at": epoch,
    /// "used_percentage": 56}}}</c>, as Claude Code gives a statusline its <c>rate_limits</c>. Without
    /// <c>read_at</c>, the file's modified time. Null when it's missing, unreadable or another shape.</summary>
    public static LimitReading? ReadRecord(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (JsonNode.Parse(stream) is not JsonObject record
                || record["rate_limits"]?["seven_day"] is not JsonObject week
                || Epoch(week["resets_at"]) is not { } resets)
                return null;
            var used = Number(week["used_percentage"]) is double p && p is >= 0 and <= 200 ? Math.Round(p, 1) : (double?)null;
            var read = Epoch(record["read_at"]) ?? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            return new LimitReading(resets, used, read, Statusline);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A record is read when it was written in the last hour (and not from the future).</summary>
    public static bool IsFresh(LimitReading reading, DateTimeOffset now) =>
        reading.ReadAt <= now + TimeSpan.FromMinutes(5) && now - reading.ReadAt < FreshRecord;

    /// <summary>The reading kept in the state file, as <c>"limits": {...}</c>.</summary>
    public static JsonObject ToState(LimitReading reading)
    {
        var state = new JsonObject { ["resets_at"] = reading.ResetsAt.ToUnixTimeSeconds() };
        if (reading.UsedPercent is { } used)
            state["used"] = used;
        state["read_at"] = reading.ReadAt.ToUnixTimeSeconds();
        state["source"] = reading.Source;
        return state;
    }

    public static LimitReading? FromState(JsonNode? node) =>
        node is JsonObject state && Epoch(state["resets_at"]) is { } resets && Epoch(state["read_at"]) is { } read
            ? new LimitReading(resets, Number(state["used"]), read, Text(state["source"]) ?? Probe)
            : null;

    /// <summary>The fixed-offset zone in which <paramref name="reset"/>'s hour is midnight: 18:00 UTC is
    /// <c>Etc/GMT-6</c> (UTC+6; the Etc signs are inverted), 06:00 UTC <c>Etc/GMT+6</c>, 00:00 UTC <c>UTC</c>.</summary>
    public static (string Name, int Hours) Zone(DateTimeOffset reset)
    {
        var hours = (24 - OnTheHour(reset).UtcDateTime.Hour) % 24;
        if (hours > 12)
            hours -= 24;
        var name = hours == 0 ? "UTC" : hours > 0 ? $"Etc/GMT-{hours}" : $"Etc/GMT+{-hours}";
        return (name, hours);
    }

    /// <summary>The limit week a reading gives: its reset rolled forward in 7-day steps until it's after now (no
    /// session since leaves it in the past), and the week before it.</summary>
    public static LimitWindow Window(LimitReading reading, DateTimeOffset now)
    {
        var next = OnTheHour(reading.ResetsAt);
        while (next <= now)
            next += Week;
        while (next - Week > now)
            next -= Week;
        return Make(next - Week, next, now, reading.Source);
    }

    /// <summary>The limit week <c>week_resets</c> gives: the latest such day and hour (local) at or before now.</summary>
    public static LimitWindow Window(WeekResets setting, DateTimeOffset now, TimeZoneInfo local)
    {
        var localNow = TimeZoneInfo.ConvertTime(now, local).DateTime;
        var last = localNow.Date.AddHours(setting.Hour);
        while (last.DayOfWeek != setting.Day || last > localNow)
            last = last.AddDays(-1);
        return Make(Instant(last, local), Instant(last.AddDays(7), local), now, Setting);
    }

    private static LimitWindow Make(DateTimeOffset from, DateTimeOffset next, DateTimeOffset now, string source)
    {
        var (zone, hours) = Zone(from);
        DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime.AddHours(hours));
        return new LimitWindow(from, next, zone, Day(OnTheHour(from)), Day(now), source);
    }

    /// <summary>A local time as an instant. A time the clocks skip (01:00 on the spring change, in the UK) is the
    /// hour after; a time they repeat is the first of the two.</summary>
    public static DateTimeOffset Instant(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            local = local.AddHours(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    /// <summary>To the nearest hour: ccusage's days can only be shifted by whole hours.</summary>
    public static DateTimeOffset OnTheHour(DateTimeOffset at)
    {
        var ticks = TimeSpan.TicksPerHour;
        var utc = at.UtcTicks;
        return new DateTimeOffset((utc + ticks / 2) / ticks * ticks, TimeSpan.Zero);
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d) ? d : null;

    /// <summary>Epoch seconds between 2001 and 2286, else null (milliseconds, or a changed meaning, are "unknown").</summary>
    private static DateTimeOffset? Epoch(JsonNode? node) =>
        Number(node) is double s && s is > 1e9 and < 1e10 ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(s * 1000)) : null;
}
