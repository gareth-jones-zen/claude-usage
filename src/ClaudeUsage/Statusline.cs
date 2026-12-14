using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUsage;

/// <summary>What a write of the record did.</summary>
public enum RecordWrite
{
    Written,
    /// <summary>No limits on stdin, and a seven_day reading under an hour old already stands.</summary>
    SkippedBlank,
    /// <summary>The same numbers as the record, which is under a minute old.</summary>
    SkippedUnchanged,
    /// <summary>Every replace failed: the last good record stands, and the temp file is gone.</summary>
    Failed,
}

/// <summary><c>claude-usage statusline</c> (0.4.0): Claude Code's status line. It reads the JSON Claude Code gives a
/// status line on stdin, keeps its <c>rate_limits</c> as the record in <c>limits_file</c> (which the limit week, and
/// other tools, read), and prints one line: the model, the 5-hour and weekly windows (per-model weekly windows too)
/// with their resets, and the folder.
///
/// The record is <c>{"read_at": epoch s (fractional), "session_id", "present", "rate_limits": {...},
/// "rate_limit_keys": [...]}</c>, replaced through a temp file beside it. The contract any writer keeps (the README):
/// retry the replace (another session's replace, or any reader with the file open, makes it fail for a moment); always
/// delete the temp file; skip a blank write while a seven_day reading under an hour old stands; skip an unchanged one
/// under a minute old.</summary>
public static class Statusline
{
    /// <summary>A record whose seven_day reading is younger than this isn't blanked by a session with no limits yet.</summary>
    public static readonly TimeSpan KeepAgainstBlank = WeekLimit.FreshRecord;
    /// <summary>The same numbers aren't written again until the record is this old.</summary>
    public static readonly TimeSpan Unchanged = TimeSpan.FromMinutes(1);
    /// <summary>Tries at the replace: waits of 20, 40, 60 and 80 ms between them (at most 200 ms in all).</summary>
    public const int Tries = 5;

    public const string Unknown = "usage: ?";

    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>Claude Code's status line input as an object: empty input is an empty object; anything that isn't a JSON
    /// object is null.</summary>
    public static JsonObject? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return [];
        try
        {
            return JsonNode.Parse(input) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The line: "&lt;model&gt; | 5h 12% (resets 1406) | 7d All 22% Opus 30% (resets 18/12 0900) 📁 &lt;folder&gt;";
    /// "usage: not reported" in place of the windows when there are none (before a session's first reply).</summary>
    public static string Line(JsonObject data, TimeZoneInfo zone)
    {
        var limits = data["rate_limits"] as JsonObject ?? [];
        var model = data["model"] as JsonObject;
        var parts = new List<string> { Text(model?["display_name"]) ?? Text(model?["id"]) ?? "?" };

        if (limits["five_hour"] is JsonObject five)
            parts.Add($"5h {Percent(five)} (resets {Clock(five["resets_at"], zone, "HHmm")})");
        if (limits["seven_day"] is JsonObject week)
        {
            var text = new StringBuilder($"7d All {Percent(week)}");
            foreach (var (label, window) in ModelWindows(limits))
                text.Append($" {label} {Percent(window)}");
            parts.Add(text + $" (resets {Clock(week["resets_at"], zone, "dd/MM HHmm")})");
        }
        if (parts.Count == 1)
            parts.Add("usage: not reported");
        var folder = Text((data["workspace"] as JsonObject)?["current_dir"]) ?? Text(data["cwd"]) ?? "";
        return string.Join(" | ", parts) + (folder.Length > 0 ? $" \U0001F4C1 {folder}" : "");
    }

    /// <summary>Per-model weekly windows, whatever Claude Code names them (<c>seven_day_&lt;model&gt;</c>, or a nested map),
    /// as (label, window). The overall seven_day window isn't one of them.</summary>
    public static List<(string Label, JsonObject Window)> ModelWindows(JsonObject limits)
    {
        var found = new List<(string, JsonObject)>();
        foreach (var (key, value) in limits)
        {
            if (key.StartsWith("seven_day_", StringComparison.Ordinal) && value is JsonObject w && w.ContainsKey("used_percentage"))
                found.Add((Title(key["seven_day_".Length..]), w));
            else if (key is "seven_day_by_model" or "models" or "per_model" && value is JsonObject map)
                foreach (var (name, window) in map)
                    if (window is JsonObject mw && mw.ContainsKey("used_percentage"))
                        found.Add((Title(name), mw));
        }
        return found;
    }

    /// <summary>Keeps the input's rate limits as the record at <paramref name="path"/> (see the class): skips a blank
    /// or unchanged write, else writes a temp file beside it and replaces the record, with up to <see cref="Tries"/>
    /// tries; the temp file is deleted whatever happens. Never throws for the file system.</summary>
    public static RecordWrite Save(string path, JsonObject data, DateTimeOffset now, Action<TimeSpan>? sleep = null)
    {
        sleep ??= Thread.Sleep;
        var limits = data["rate_limits"] as JsonObject ?? [];
        var windows = new JsonObject();
        foreach (var (key, value) in limits)
            if (value is JsonObject)
                windows[key] = value.DeepClone();

        if (Current(path) is { } old && Number(old["read_at"]) is double readAt)
        {
            var age = now - DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(readAt * 1000));
            var oldLimits = old["rate_limits"] as JsonObject;
            if (age >= TimeSpan.Zero && age < KeepAgainstBlank && windows.Count == 0 && oldLimits?["seven_day"] is JsonObject)
                return RecordWrite.SkippedBlank;
            if (age >= TimeSpan.Zero && age < Unchanged && JsonNode.DeepEquals(windows, oldLimits ?? []))
                return RecordWrite.SkippedUnchanged;
        }

        var record = new JsonObject
        {
            ["read_at"] = now.ToUnixTimeMilliseconds() / 1000.0,
            ["session_id"] = data["session_id"]?.DeepClone(),
            ["present"] = windows.Count > 0,
            ["rate_limits"] = windows,
            ["rate_limit_keys"] = new JsonArray([.. limits.Select(l => l.Key).Order(StringComparer.Ordinal).Select(k => (JsonNode?)k)]),
        };
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(temp, record.ToJsonString());
            for (var attempt = 0; attempt < Tries; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return RecordWrite.Written;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (attempt < Tries - 1)
                        sleep(TimeSpan.FromMilliseconds(20 * (attempt + 1)));
                }
            }
            return RecordWrite.Failed;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return RecordWrite.Failed;
        }
        finally
        {
            try
            {
                File.Delete(temp);   // gone already after a replace; still there only when every try failed
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // nothing more to do: the watchdog's age check would show a temp file left behind
            }
        }
    }

    /// <summary>The record as it stands, read with share-delete and only for the read (a replace landing mid-read is
    /// retried); null when there's none or it can't be read, which just means write.</summary>
    internal static JsonObject? Current(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonNode.Parse(stream) as JsonObject;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A whole percentage, half to even (as Python's "{:.0f}%" gives it, so a script's line and this one agree).</summary>
    private static string Percent(JsonObject window) =>
        Number(window["used_percentage"]) is double p ? Math.Round(p, MidpointRounding.ToEven).ToString("0", En) + "%" : "?";

    private static string Clock(JsonNode? epoch, TimeZoneInfo zone, string format)
    {
        if (Number(epoch) is not double s || s is < 0 or > 1e11)
            return "?";
        return TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(s * 1000)), zone).ToString(format, En);
    }

    /// <summary>"opus_4" as "Opus 4": underscores to spaces, each word capitalised.</summary>
    private static string Title(string key)
    {
        var words = key.Replace('_', ' ').Split(' ');
        return string.Join(" ", words.Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d) ? d : null;
}
