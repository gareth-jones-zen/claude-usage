using System.Text.RegularExpressions;
using PyCompat;
using ReviewQueue;
using Tomlyn;
using Tomlyn.Model;
using WinBackground;

namespace ClaudeUsage;

/// <summary>Settings that can't be used, or a request that can't be met: the command line reports the message and
/// exits 2.</summary>
public class UsageException(string message) : Exception(message);

/// <summary>One [[group]]: a name for the report, and the patterns that put a session's working folder in it.</summary>
public sealed record Group(string Name, IReadOnlyList<Regex> Folders);

/// <summary>[upstream]: whether a run asks npm for a newer ccusage than the one shipped (for the tool's maintainer).</summary>
public sealed record UpstreamSettings(bool Check, string Package, string Registry)
{
    public const string DefaultPackage = "@ccusage/ccusage-win32-x64";
    public const string DefaultRegistry = "https://registry.npmjs.org";
    public static UpstreamSettings Default { get; } = new(false, DefaultPackage, DefaultRegistry);
}

/// <summary>The settings file. See the README and <see cref="Template"/>. Read strictly: an unknown key, or a value of
/// the wrong type, is an error that names it.</summary>
public sealed class Config
{
    public const string EnvConfig = "CLAUDE_USAGE_CONFIG";
    public const string OtherGroup = "Other";

    // Explicit "\n" (a raw literal would take the .cs file's line endings), written with CRLF.
    public const string Template =
        "# claude-usage settings. See the README.\n" +
        "# base = \"base-config.toml\"        # settings shared with other tools\n" +
        "\n" +
        "enabled = true\n" +
        "months = 6                          # how many months the report covers, this one included\n" +
        "# output_file = \"%LOCALAPPDATA%/claude-usage/usage.json\"\n" +
        "# claude_dir = \"~/.claude\"          # default: CLAUDE_CONFIG_DIR, else ~/.claude\n" +
        "offline = true                      # ccusage's built-in prices (as of the ccusage shipped); false: fetched each run\n" +
        "telemetry = false                   # false: ccusage runs with DO_NOT_TRACK=1\n" +
        "unattended_entrypoints = [\"sdk-cli\"] # how a session was started; anything else counts as yours\n" +
        "\n" +
        "# The limit week (since your plan's weekly limit last reset) is read by `claude-usage limits`, a one-word\n" +
        "# headless Haiku call; run it once, and a run repeats it each week. Only if that can't read it:\n" +
        "# week_resets = \"Thu 18:00\"         # when the weekly limit resets, as /usage shows it (local time, on the hour)\n" +
        "# limits_file = \"...\"               # a statusline's record of Claude Code's rate_limits, read when under an hour old\n" +
        "\n" +
        "[schedule]                          # when the task runs (background-tools-lib's shared keys)\n" +
        "daily_at = \"07:30\"\n" +
        "at_logon = true\n" +
        "after_unlock_minutes = 0           # 0: no run after unlocking\n" +
        "\n" +
        "# Groups for the report, first match wins, by a session's working folder (a pattern, case ignored).\n" +
        "# Anything unmatched is \"Other\"; `claude-usage show --folders` lists what's in it.\n" +
        "# [[group]]\n" +
        "# name = \"Test runs\"\n" +
        "# folders = ['\\\\Temp\\\\claude\\\\']\n" +
        "\n" +
        "# [upstream]                        # for the tool's maintainer: say when npm has a newer ccusage\n" +
        "# check = true\n";

    public static readonly string[] KnownKeys =
    [
        "log_file", "state_file", "output_file", "enabled", "months", "claude_dir", "ccusage_exe", "offline", "telemetry",
        "unattended_entrypoints", "notify", "week_resets", "limits_file", "schedule", "group", "upstream", "review", Settling.SettingName,
    ];

    /// <summary>The task's schedule when the settings don't give one: daily at 07:30 and at logon, no unlock run.</summary>
    public static readonly ScheduleSettings ScheduleDefaults = new() { DailyAt = "07:30", AtLogon = true, AfterUnlockMinutes = 0 };

    public required string Path { get; init; }
    public required string LogFile { get; init; }
    public required string StateFile { get; init; }
    public required string OutputFile { get; init; }
    public bool Enabled { get; init; } = true;
    public int Months { get; init; } = 6;
    /// <summary>Claude Code's folder (its session logs are under projects\), and whether the settings named it.</summary>
    public required string ClaudeDir { get; init; }
    public bool ClaudeDirGiven { get; init; }
    /// <summary>The ccusage binary; null is the one beside this exe.</summary>
    public string? CcusageExe { get; init; }
    /// <summary>ccusage's built-in prices, never fetched: the default since 0.3.0 (a model they don't know shows as
    /// $0, and a run says so).</summary>
    public bool Offline { get; init; } = true;
    public bool Telemetry { get; init; }
    public IReadOnlyList<string> UnattendedEntrypoints { get; init; } = ["sdk-cli"];
    public bool Notify { get; init; } = true;
    /// <summary>When the plan's weekly limit resets, by hand: the last resort for the limit week.</summary>
    public WeekResets? WeekResets { get; init; }
    /// <summary>A statusline's record of Claude Code's rate_limits; null: none read.</summary>
    public string? LimitsFile { get; init; }
    public ScheduleSettings Schedule { get; init; } = ScheduleDefaults;
    public IReadOnlyList<Group> Groups { get; init; } = [];
    public UpstreamSettings Upstream { get; init; } = UpstreamSettings.Default;
    public ReviewSettings? Review { get; init; }

    public static string? Environment(string name) =>
        string.IsNullOrEmpty(name) || name.Contains('\0') ? null : System.Environment.GetEnvironmentVariable(name);

    public static string Local(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var local = env("LOCALAPPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(local) ? PyPath.Home(env) : local, "claude-usage"));
    }

    public static string DefaultPath(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var appData = env("APPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(appData) ? PyPath.Home(env) : appData, "claude-usage", "config.toml"));
    }

    public static Config Load(string? path = null, Func<string, string?>? env = null)
    {
        env ??= Environment;
        var given = !string.IsNullOrEmpty(path) ? path : env(EnvConfig) is { Length: > 0 } fromEnv ? fromEnv : DefaultPath(env);
        var full = PyPath.Resolve(given);
        if (!File.Exists(full))
            throw new UsageException($"No settings file at {full}. Run `claude-usage config` to create one.");
        TomlTable raw;
        try
        {
            var text = PyStr.ReadText(full);
            if (text.StartsWith('﻿'))
                text = text[1..];
            var read = BaseSettings.Read(text, full, env, KnownKeys);
            raw = read.Raw;
            env = read.Env;
        }
        catch (TomlException error)
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message.TrimEnd());
        }
        catch (Exception error) when (error is not (IOException or UnauthorizedAccessException or UsageException))
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        foreach (var key in raw.Keys)
            if (!KnownKeys.Contains(key))
                throw new UsageException($"{full}: unknown setting '{key}' (known: {string.Join(", ", KnownKeys)}).");
        try
        {
            // settle_minutes (top level, usually from the base): how long after a wake or logon a failure is retried
            // quietly rather than counted (background-tools-lib's Settle); 5 by default, 0 off.
            Settling.Configure(raw, full);
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }

        var folder = System.IO.Path.GetDirectoryName(full)!;
        var expandWith = env;
        string PathSetting(string value)
        {
            var expanded = PyPath.ExpandVars(PyPath.ExpandUser(value, expandWith), expandWith);
            return PyPath.IsAbsolute(expanded) ? PyPath.Pure(expanded) : PyPath.ResolveAgainst(folder, expanded);
        }
        UsageException Bad(string message) => new($"{full}: {message}");
        string? Text(TomlTable table, string key, string where) =>
            table.TryGetValue(key, out var v) ? v as string is { Length: > 0 } s ? s : throw Bad($"{where} should be text, and not empty.") : null;
        bool Flag(TomlTable table, string key, string where, bool fallback) =>
            table.TryGetValue(key, out var v) ? v as bool? ?? throw Bad($"{where} should be true or false.") : fallback;
        IReadOnlyList<string>? Texts(TomlTable table, string key, string where) =>
            table.TryGetValue(key, out var v)
                ? v is TomlArray a && a.All(x => x is string { Length: > 0 }) ? a.Select(x => (string)x!).ToList() : throw Bad($"{where} should be a list of text.")
                : null;

        var months = raw.TryGetValue("months", out var mv)
            ? mv is long n && n is >= 1 and <= 36 ? (int)n : throw Bad("months should be a whole number from 1 to 36.")
            : 6;

        ScheduleSettings schedule;
        try
        {
            schedule = raw.TryGetValue("schedule", out var scheduleTable)
                ? ScheduleSettings.Parse(scheduleTable as TomlTable ?? throw Bad("schedule should be a [schedule] section."),
                    ScheduleDefaults, TaskKind.Job, $"{full}: [schedule]")
                : ScheduleSettings.Parse(null, ScheduleDefaults, TaskKind.Job, $"{full}: [schedule]");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }

        var groups = new List<Group>();
        if (raw.TryGetValue("group", out var gv))
        {
            if (gv is not TomlTableArray tables)
                throw Bad("group should be [[group]] sections, each with a name and folders.");
            foreach (var table in tables)
            {
                foreach (var key in table.Keys)
                    if (key is not ("name" or "folders"))
                        throw Bad($"[[group]] has an unknown setting '{key}' (known: name, folders).");
                var name = Text(table, "name", "a [[group]]'s name") ?? throw Bad("each [[group]] needs a name.");
                if (groups.Any(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Bad($"two [[group]]s are named '{name}'.");
                var patterns = Texts(table, "folders", $"[[group]] {name}'s folders") ?? throw Bad($"[[group]] {name} needs folders, a list of patterns.");
                var compiled = new List<Regex>();
                foreach (var pattern in patterns)
                {
                    try
                    {
                        compiled.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
                    }
                    catch (ArgumentException error)
                    {
                        throw Bad($"[[group]] {name}: '{pattern}' isn't a valid pattern: {error.Message}");
                    }
                }
                groups.Add(new Group(name, compiled));
            }
        }

        var upstream = UpstreamSettings.Default;
        if (raw.TryGetValue("upstream", out var uv))
        {
            var table = uv as TomlTable ?? throw Bad("upstream should be an [upstream] section.");
            foreach (var key in table.Keys)
                if (key is not ("check" or "package" or "registry"))
                    throw Bad($"[upstream] has an unknown setting '{key}' (known: check, package, registry).");
            var registry = (Text(table, "registry", "upstream.registry") ?? UpstreamSettings.DefaultRegistry).TrimEnd('/');
            if (!registry.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                throw Bad("upstream.registry should be an https:// address.");
            upstream = new UpstreamSettings(Flag(table, "check", "upstream.check", false),
                Text(table, "package", "upstream.package") ?? UpstreamSettings.DefaultPackage, registry);
        }

        ReviewSettings? review = null;
        if (raw.TryGetValue("review", out var reviewSection))
        {
            try
            {
                review = ReviewSettings.Read(reviewSection, full, PathSetting);
            }
            catch (FormatException error)
            {
                throw new UsageException(error.Message);
            }
        }

        WeekResets? weekResets = null;
        if (Text(raw, "week_resets", "week_resets") is { } resets)
        {
            try
            {
                weekResets = WeekLimit.ParseWeekResets(resets);
            }
            catch (FormatException error)
            {
                throw Bad(error.Message);
            }
        }

        var claudeDirSetting = Text(raw, "claude_dir", "claude_dir");
        var claudeDir = claudeDirSetting is not null
            ? PathSetting(claudeDirSetting)
            : env("CLAUDE_CONFIG_DIR") is { Length: > 0 } fromClaude ? PyPath.Pure(fromClaude) : PyPath.Pure(System.IO.Path.Combine(PyPath.Home(env), ".claude"));

        return new Config
        {
            Path = full,
            LogFile = Text(raw, "log_file", "log_file") is { } log ? PathSetting(log) : PyPath.Pure(System.IO.Path.Combine(Local(env), "claude-usage.log")),
            StateFile = Text(raw, "state_file", "state_file") is { } state ? PathSetting(state) : PyPath.Pure(System.IO.Path.Combine(Local(env), "state.json")),
            OutputFile = Text(raw, "output_file", "output_file") is { } output ? PathSetting(output) : PyPath.Pure(System.IO.Path.Combine(Local(env), "usage.json")),
            Enabled = Flag(raw, "enabled", "enabled", true),
            Months = months,
            ClaudeDir = claudeDir,
            ClaudeDirGiven = claudeDirSetting is not null,
            CcusageExe = Text(raw, "ccusage_exe", "ccusage_exe") is { } exe ? PathSetting(exe) : null,
            Offline = Flag(raw, "offline", "offline", true),
            Telemetry = Flag(raw, "telemetry", "telemetry", false),
            UnattendedEntrypoints = Texts(raw, "unattended_entrypoints", "unattended_entrypoints") ?? ["sdk-cli"],
            Notify = Flag(raw, "notify", "notify", true),
            WeekResets = weekResets,
            LimitsFile = Text(raw, "limits_file", "limits_file") is { } limits ? PathSetting(limits) : null,
            Schedule = schedule,
            Groups = groups,
            Upstream = upstream,
            Review = review,
        };
    }

    public static string CreateDefault(string? path, Func<string, string?>? env = null)
    {
        var full = PyPath.Resolve(!string.IsNullOrEmpty(path) ? path : DefaultPath(env));
        if (!File.Exists(full))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, Template.Replace("\n", "\r\n"), new System.Text.UTF8Encoding(false));
        }
        return full;
    }
}
