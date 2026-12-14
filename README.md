# claude-usage

**What Claude Code has used, by month, the last 7 days and your plan's limit week: tokens and what they'd cost at API
prices, split by model, by who started each session (you, or an unattended job) and by groups of folders you name.** A
scheduled task writes one JSON report; `show` prints it as a table; a screen such as right-hand-web reads the file.

The figures are [ccusage](https://github.com/ccusage/ccusage)'s (MIT), **whose Windows binary ships in this tool's
release zip, so no Node is needed.** claude-usage adds the two splits ccusage doesn't have, from Claude Code's own
session logs. Windows only.

```
claude-usage run                work it out and write the report file (the scheduled task runs this;
                                --refresh-months: read the kept months again too)
claude-usage show               the last report as a table (--folders: what's in "Other"; --json)
claude-usage limits             read when the plan's weekly limit resets, and how much is used (a one-word Haiku call)
claude-usage statusline         Claude Code's status line: the model, the limits and the folder, and the limits kept
                                in limits_file for the limit week (0.4.0)
claude-usage upstream           is there a newer ccusage than the one shipped? (asks npm's registry)
claude-usage autostart on       run daily and at logon (off, restart, status)
claude-usage config             create the settings file (if missing) and say where it is
```

Exit codes: 0 done; 1 failed; 2 settings or arguments. A change to the task that Task Scheduler refuses (busy, or the
task belongs to another copy) is one line, not a stack trace: why, then "Run `autostart on` again in a minute." where
trying again may help, and exit 1 (0.2.2).

## What the report says

```
Period                   Total       Yours  Unattended  Sessions           Tokens
2026-11-27              $12.40       $9.10       $3.30         9       14,205,310
7 days to 27 Nov       $121.60      $98.20      $23.40        58      141,733,020
2026-11                $412.75     $318.20      $94.55       183      498,112,604
2026-10                $356.02     $301.47      $54.55       141      402,960,118

Last 7 days (21 Nov to 27 Nov) by model           Cost   Share       Yours  Unattended
  claude-opus-4-5                               $76.20   62.7%      $61.10      $15.10
  claude-sonnet-4-5                             $45.10   37.1%      $36.90       $8.20
  others (1)                                     $0.30    0.2%       $0.20       $0.10
Limit week (since Thu 26 Nov 18:00; resets Thu 3 Dec 18:00; 41% used at Fri 27 Nov 15:58): $19.80, by model
                                                  Cost   Share       Yours  Unattended  Of limit
  claude-opus-4-5                               $12.90   65.2%      $10.10       $2.80     26.7%
  ...
Shares are of cost at API prices, this PC's Claude Code only.

2026-11 by group:
  Assistant                                    $268.30     $191.10      $77.20       121
  ...
```

- **Cost is US dollars at API prices**: what the tokens would cost on the API, not what a subscription charges. On a
  subscription, read it as a share of your usage, which is what unattended jobs compete with you for.
- **Yours or unattended** comes from the `entrypoint` Claude Code writes on each session's log
  (`<claude folder>\projects\<project>\<session>.jsonl`): `sdk-cli` is a headless run (`claude -p`, the SDK), and
  anything else is counted as yours (`unattended_entrypoints` in the settings). **A session whose log has gone is
  counted as "unknown"**, so the totals still match ccusage's.
- **Groups** are yours: a `[[group]]` names patterns for a session's working folder, first match wins, and the rest is
  "Other". `show --folders` lists the biggest folders in "Other", which is what to write groups from. A folder is the
  one the session started in, as its log recorded it then (a folder renamed since keeps its old name).
- **A session is counted in each month it was used in**, with that month's tokens (ccusage filters by the day of each
  message, so a month's total is ccusage's `monthly` figure).
- **By model, `share` is of the period's cost at API prices** (not tokens: cache reads are cheap, so a token count
  overstates the models that read a lot of cache). It's the best local stand-in for how a plan's limit weighs models,
  and it's labelled as that, not as "limit used". Models under 0.05% are one "others" line in `show`, never in the file.
- **Only this PC's Claude Code is counted.** A plan's limit is per account, across claude.ai, the desktop app and Claude
  Code on any machine, so dividing `/usage`'s percentage by these shares assumes nearly all of it happens here.

### The last 7 days and the limit week

- **`week` is the last 7 days**: today and the six days before, local days, always.
- **`limit_week` runs from the plan's weekly limit's last reset to now**, when the reset is known (below), aligned to
  the hour: claude-usage passes ccusage a fixed-offset `--timezone` (`Etc/GMT+9` for a 09:00 UTC reset) in which the
  reset hour is midnight, so ccusage's own day filter starts each day at the reset. No log parsing of its own.
- **When the percentage used is known** (and was read this limit week), `limit_week` carries `used` and `used_read`,
  and each model row a `used_share`: its share of cost times the percentage. "57%: about 38% Opus, 19% Sonnet" comes
  straight from the file.

**Where the reset comes from, in order:**

1. **The status line's record** (`limits_file`), when it was written in the last hour: a JSON file holding Claude
   Code's status line `rate_limits`, as `{"read_at": <epoch s>, "rate_limits": {"seven_day": {"resets_at": <epoch s>,
   "used_percentage": 57}}}` (without `read_at`, the file's modified time). **`claude-usage statusline` writes it**
   (below), or a status line of your own can. Free, and the freshest percentage; it's kept as the stored reading too.
2. **The probe's reading.** `claude-usage limits` runs `claude -p --model haiku --output-format stream-json --verbose
   --tools ""` with a one-word prompt (a negligible part of a plan's limit) and reads the `rate_limit_event` line's
   `rate_limit_info.unifiedWindows.seven_day` (`resetsAt` in epoch seconds, `utilization` from 0 to 1). It stores what
   it finds in the state file. **Run it once at setup;** after that, a `run` repeats it once each week, after the stored
   reset has passed (at most once a day), so a reset that moves is picked up within a week. Between probes, a reset in
   the past is rolled forward in 7-day steps. The probe runs with `CLAUDE_HEADLESS=1` and the auto-updater off, from
   the state file's folder, and is counted as an unattended session like any other.
3. **`week_resets`** in the settings, for an account the probe can't read: the day and hour `/usage` shows ("Resets
   Thu 3 Dec, 6pm" is `"Thu 18:00"`), local time, on the hour. If Anthropic's reset is a fixed UTC instant, `/usage`
   shows it an hour different after the clocks change: set it as `/usage` shows it, and check after a change.

**The stream and the record aren't documented contracts.** A shape that's missing or changed is "unknown": nothing is
stored, the limit week comes from the next source or is left out, and nothing fails. With no Claude sign-in, no plan
(an API key) or no `claude` on the PATH, the same (`limits` says which; only "no `claude`" exits 1). Since 0.2.1
npm's `claude.cmd` is run through to the `claude.exe` it names (background-tools-lib's `ClaudeRunner.Which`); while
Claude Code's auto-updater has that exe out, the probe counts it as no `claude` for that run, with no wait, so a run
still finishes inside the task's limit.

### The status line (0.4.0)

**`claude-usage statusline` is a status line for Claude Code** that keeps the record above. In
`~/.claude/settings.json`:

```json
"statusLine": { "type": "command", "command": "\"C:/Users/you/AppData/Local/Programs/claude-usage/claude-usage.exe\" --config \"C:/path/to/claude-usage.toml\" statusline", "refreshInterval": 60 }
```

It prints one line, `Opus | 5h 12% (resets 1406) | 7d All 22% Opus 30% (resets 18/12 0900) 📁 C:\work\example`:
the model, the 5-hour window, the weekly window with any per-model weekly windows Claude Code reports
(`seven_day_<model>`, or a nested map), their resets in local time, and the folder. Before a session's first reply
Claude Code sends no limits, and it says `usage: not reported`.

- **The record goes to `limits_file`**; with none set, or settings that don't load, it still prints the line and keeps
  no record.
- **It never fails:** exit 0 always, `usage: ?` when stdin isn't JSON, nothing logged, no lock taken (Claude Code runs
  it on every refresh in every open session; a status line that errors shows nothing). Native AOT, so it starts in
  tens of milliseconds.

**The record, and the rules any writer keeps** (this one does; a status line of your own should too):

```json
{"read_at": 1797242400.24, "session_id": "...", "present": true,
 "rate_limits": {"five_hour": {"used_percentage": 12, "resets_at": 1797250000}, "seven_day": {"used_percentage": 22, "resets_at": 1797584400}},
 "rate_limit_keys": ["five_hour", "seven_day"]}
```

- `read_at` is epoch seconds, a fraction allowed; `rate_limits` is Claude Code's `rate_limits` as given (its windows);
  only `rate_limits.seven_day` (`resets_at`, `used_percentage`) and `read_at` are read here. `present` and
  `rate_limit_keys` are for whoever looks at the file.
- **Replace it whole through a temp file beside it** (`<limits_file>.<pid>.tmp`, then a move over the record), so a
  reader never sees half a file.
- **Retry the replace, then always delete the temp file.** Every open session runs the status line, and a replace
  (`File.Move` with overwrite, Python's `os.replace`: Windows' `MoveFileEx`) fails with access denied while another
  session's replace onto the same file is in flight, or while any reader has the file open, even one that shares
  delete. Up to five tries, 20, 40, 60 and 80 ms apart, took four writers in a tight loop from 18% failed
  replaces to under 0.1%. When every try fails, the last good record stands (another session or the next refresh
  writes within a minute; readers allow an hour), and the temp file is deleted, not left behind.
- **Don't blank a good record:** no limits on stdin (a session before its first reply), and a `seven_day` reading under
  an hour old already there: no write. With no record, or an old one, it writes (`present: false`), so an account
  that never gets limits still shows.
- **Don't rewrite the same numbers:** the same `rate_limits` as the record, under a minute old: no write. Several
  sessions then write about once a minute between them, which shrinks the race at its source.
- **Readers open it with share-delete** (`FileShare.ReadWrite | FileShare.Delete` in .NET), as this tool's reader does,
  and hold it only for the read: a reader that doesn't share delete turns a writer's rename or delete into a sharing
  violation; one that does only makes a replace landing mid-read wait for its retry.

**The file** (`output_file`, by default `%LOCALAPPDATA%\claude-usage\usage.json`), replaced whole on each run:

```json
{
  "written": "2026-11-27T07:30:04", "tool": "0.3.0", "ccusage": "20.1.2", "prices": "ccusage's built-in",
  "cost_is": "US dollars at API prices: ...",
  "today":  { "period": "2026-11-27", "cost": 12.40, "tokens": 14205310, "sessions": 9, "interactive": 9.10, "unattended": 3.30, "by_kind": [], "by_group": [], "by_entrypoint": [], "by_model": [], "other_folders": [] },
  "week": { "period": "last 7 days", "from": "2026-11-21", "to": "2026-11-27", "...": "the same fields" },
  "limit_week": {
    "period": "limit week", "resets": "Thu 18:00", "resets_from": "probe", "from": "2026-11-26T18:00", "next": "2026-12-03T18:00",
    "zone": "Etc/GMT-6", "used": 41, "used_read": "2026-11-27T15:58:12", "...": "the same fields",
    "by_model": [ { "model": "claude-opus-4-5", "cost": 12.90, "tokens": 15022871, "share": 0.652, "interactive": 10.10, "unattended": 2.80, "used_share": 26.7 } ]
  },
  "unpriced": [ "claude-x-9" ],
  "months": [ { "period": "2026-11", "...": "the same fields, this month first" },
              { "period": "2026-10", "kept": "2026-11-02T12:30:04", "...": "a kept month (below)" } ]
}
```

- `by_group` rows carry `interactive` and `unattended`; `by_model` rows `share` (a fraction, three places; 0 when the
  period cost nothing), `interactive` and `unattended` too, in every period. Every 0.1.0 key is unchanged.
- **No reset known, no `limit_week` key** (not a null), so a reader tests for it. `resets_from` is `statusline`,
  `probe` or `week_resets`; `used` and `used_read` are there only when the percentage was read this limit week.
- `other_folders` holds folder paths, so the file is as private as your folder names are: it stays on this PC.
- **A kept month carries `kept`**, when it was kept (below); a month still asked of ccusage doesn't.
- **`unpriced` (0.3.0)** lists the models with tokens but no cost in any period: a model the prices don't know costs $0
  (below). No such model, no `unpriced` key.
- **The log's line for each run** gives the month, the last 7 days' top two models, today, how many ccusage calls the
  run made and how long it took ("4 calls (5 kept months not asked) in 3 s"), so a slow run shows before it fails.

## How a run spends its time (0.3.0)

**Every ccusage call reads every log**, whatever its dates: a call for July costs about what one for all six months
does (on one PC, 1.9 GB of logs, about a second a call when idle, and up to 50-75 times that when the laptop is busy).
So the run's time is the number of calls times how busy the machine is, and 0.3.0 makes fewer calls and bounds the
total:

- **Kept months:** a run asks ccusage for this month, today, the last 7 days and the limit week: **4 calls**, where
  0.2 made 9 with `months = 6` (each month, then the three short periods). On one PC's real logs: 4 s to 1.5 s idle,
  7 s to 3 s beside a build.
- **Built-in prices by default** (`offline = true`): no price fetch, and no 60-second wait for one.
- **A deadline:** the task stops a run at 5 minutes; every call ends inside that (below).

### Kept months

- **Each closed month's sessions are kept** in `claude-usage-months.json`, in the state file's folder (beside
  `state_file`): per session its cost, tokens, models, how it was started (`entrypoint`) and its folder; per month when
  it was kept, the ccusage that read it and whether the prices were built-in or fetched. Written whole through a
  temporary file, like the state.
- **A month is kept from the 2nd of the next month** (a session running past midnight on the last day can't still be
  writing to it). Until then it's asked each run, as before. On the 1st, last month is still asked; on the 2nd it's
  asked once more and kept.
- **A kept month isn't asked again**, even after a ccusage upgrade: Claude Code deletes old session logs (after 30 days
  by default), so a month read again later would be smaller than it was. **A kept month is frozen at its close**, at
  the prices it was read with.
- **The sessions are kept, not the totals, so `[[group]]`s and `unattended_entrypoints` still apply:** change a group
  and the next run regroups the kept months' sessions by their kept folders, with no ccusage call and no need for
  their logs.
- **`run --refresh-months`** asks ccusage for every month again (after a price correction in a newer ccusage, say).
  A session ccusage still has logs for takes its new figures; **a kept session whose logs have gone is kept as it
  was**, so reading a month again never shrinks it; and a kept start (entrypoint, folder) stands where the log no
  longer says.
- **Only months inside `months` are kept;** a month that falls outside it is dropped from the file (logged).
- **No file** (the first run after upgrading to 0.3.0, or the file deleted): every month is asked, from the logs Claude
  Code still has, and each closed month is kept from that run (one log line says so, and one per month kept). Months
  whose logs have already gone are kept as they now are: the file can't bring them back.
- **A file that can't be read** (not JSON, or not this shape) is moved aside to `claude-usage-months.json.unreadable`
  (never written over) and every month asked, as with no file, with one log line saying why. A file another program
  has open is a file lock, retried like any other (below).
- **The file is never the reason a run fails:** if it can't be written, that's logged, the report still stands, and
  those months are asked again next run.

### The deadline

**Each ccusage call's timeout is the smaller of its own (3 minutes) and what's left of the task's 5 minutes, less 30
seconds** (for the report, the log and a notification), measured in time awake from the start of the run, as Task
Scheduler's limit is. A call cut short by it, or a run with under 30 seconds left before its next call, **stops
cleanly**: the run fails with `run failed: RunOutOfTimeException: ran out of time: 2 of 4 periods done after 4 min 30 s
awake (the task stops a run at 5 min); the last good report stays`, exit 1. **Nothing is written** (not the report, not
the kept months), it's **counted like any failure** (the third in a row is notified), and the next run tries again.
Before 0.3.0, the timeouts were per call (60 s, then 3 minutes for each of 9 calls), so a slow run was stopped by Task
Scheduler with nothing in the log to say why.

### Prices, and a model priced at $0

- **`offline = true` is the default since 0.3.0:** ccusage's built-in prices, as of the ccusage this release ships.
  On one PC's November and December they gave the same figures, to the cent, as fetched ones.
- **A model newer than the shipped ccusage costs $0** with built-in prices (and with fetched ones, until LiteLLM's list
  has it). **A run logs it** (`priced at $0: claude-x-9 (1,234 tokens): unknown to ccusage 20.1.2's prices;
  \`claude-usage upstream\` says whether a newer one is out`) and lists it in the report's `unpriced`. When the model is
  only in kept months, the line says so instead: they keep the prices they were read with until `run
  --refresh-months` after a ccusage that knows it ships.
- **`offline = false`** fetches prices from LiteLLM's list on GitHub each run (ccusage caches it for 5 minutes). Then
  the first call of a run has a 60-second timer: a failure, or no answer in time, is tried again with built-in
  prices, which hold for the rest of the run (`prices` in the report says which were used). Later calls don't have
  it: by then ccusage has fetched the prices, or given up by itself (about 10 seconds with no network).

## Settings

`claude-usage config` writes a commented file (`--config FILE`, else `%CLAUDE_USAGE_CONFIG%`, else
`%APPDATA%\claude-usage\config.toml`). Read strictly: an unknown key is an error that names it. `base = "..."` shares
settings with other tools, as theirs do.

| Setting | Default | |
|---|---|---|
| `enabled` | `true` | `false`: a run does nothing |
| `months` | `6` | Months in the report, this one included (1 to 36) |
| `output_file`, `log_file`, `state_file` | under `%LOCALAPPDATA%\claude-usage\` | The kept months go beside `state_file` |
| `claude_dir` | `%CLAUDE_CONFIG_DIR%`, else `~/.claude` | Claude Code's folder; given here, ccusage is pointed at it too |
| `ccusage_exe` | `ccusage.exe` beside this exe | Another ccusage binary |
| `offline` | `true` (since 0.3.0) | ccusage's built-in prices, never fetched; `false`: fetched each run (above) |
| `telemetry` | `false` | `false`: every ccusage run gets `DO_NOT_TRACK=1`, so **ccusage's own usage telemetry is off** |
| `unattended_entrypoints` | `["sdk-cli"]` | Which entrypoints count as unattended |
| `notify` | `true` | A Windows notification when a run can't work (below) |
| `settle_minutes` | `5` | Top level, usually from the base file: how long after a wake or logon a failure is retried quietly (below); 0 to 60, 0 off |
| `week_resets` | none | When the plan's weekly limit resets, as `/usage` shows it: `"Thu 18:00"` (a day, or the day in full, and a local time on the hour; minutes other than `:00` are an error, as the limit week is aligned to whole hours). The last resort for the limit week (above) |
| `limits_file` | none | The status line's record of Claude Code's `rate_limits`: read when under an hour old, and written by `statusline` (above) |
| `[schedule]` | `daily_at = "07:30"`, `at_logon = true` | background-tools-lib's shared keys |
| `[[group]]` | none | `name`, and `folders`: patterns (regular expressions, case ignored). In TOML, single quotes keep backslashes: `folders = ['[\\/]source[\\/]repos[\\/]']` |
| `[upstream]` | `check = false` | For the maintainer (below) |
| `[review]` | none | `file`, `source`, `lock`: the review queue a newer ccusage is raised on |

## The network

- **Nothing is fetched for prices by default** (`offline = true`). With `offline = false`, ccusage fetches them from
  `raw.githubusercontent.com` (above); however long that takes, the run's deadline keeps it inside the task's five
  minutes.
- **The limits probe** (`claude-usage limits`, and a run once a week) is a Claude Code call like any other, through
  your own sign-in.
- **ccusage's telemetry is off** unless `telemetry = true`.
- **`[upstream] check = true`** asks `registry.npmjs.org` for the latest version, once a day. Nothing else, and
  nothing about your usage, leaves the PC.

## When it can't run

A run that fails is logged, and **notified on the third failure in a row**, or at once for something that won't clear by
itself: the settings, a missing binary, or **a ccusage whose JSON isn't the shape this reads** (it stops rather than
write a report of zeros, and the last good report stays). **A run that runs out of time** (the deadline, above) is a
failure like the first kind: counted, notified on the third. Once only, until a run succeeds. **The limits probe is never
the reason a run fails:** a probe that can't run is logged, and the last reset read is used, rolled forward.

**Just after a wake or logon (0.2.0), a file another program has open, or the network, is tried again quietly**
(background-tools-lib's Settle): after 15 seconds, then every 30, until it works or `settle_minutes` (default 5) have
passed, and never later than a minute into the run, so a try after a held failure has most of the run's time (and
since 0.3.0 the run's deadline ends any try inside the task's five minutes). Each held try is one log line (`settle: held, not notified: ...`); only a failure still there
afterwards counts, and its log line and notification add when it started ("also failing since 08:44, just after
waking"). At any other time a failure counts at once, as before. **A run that sleeps partway through its retries isn't
failed for it (0.2.3):** that minute is time awake, as Task Scheduler's limit is (background-tools-lib's
`SettleOptions.ForRun` and `AwakeClock`), and a failure after a wake during the retries is settled from that wake
(`settle: the machine slept during the retries and woke at 19:30:41; settling run again from then`); before, a run
that slept in a 15-second wait was taken for one about to be stopped, and a passing failure on waking counted. The
state file and the report are replaced with a
retry if another program has them open for a moment, and a replace that still fails names the file.

## The ccusage binary, and keeping it current (for the maintainer)

- **`ccusage.pin.toml` names the one binary this tool ships**: the npm package, its version, the tarball and npm's
  SHA-512 for it. `scripts/get-ccusage.ps1` downloads exactly that, **checks the SHA-512 before unpacking**, and puts
  `ccusage.exe` and `ccusage-LICENSE.txt` in `./ccusage` (not in git). The release workflow runs it and packs both into
  the zip, so the binary is never committed, and a release's own SHA256 (pinned by whatever installs it) covers it.
- **Is there a newer one?** With `[upstream] check = true` (and a `[review]` queue), the daily run asks npm and raises
  a `ccusage-update` item, once per version, carrying `latest`, `tarball` and `integrity`: everything the pin needs.
  `claude-usage upstream` asks on demand. **Nothing is downloaded or changed by the check.**
- **Taking it:** put the item's version, tarball and integrity in `ccusage.pin.toml`; `scripts/get-ccusage.ps1`;
  `dotnet test`; then a real run against the new binary (`ccusage_exe = "<repo>/ccusage/ccusage.exe"` in a scratch
  settings file, `run`, `show`) and compare a month's total with `ccusage monthly`. ccusage has changed its JSON between
  major versions: if `run` says the shape isn't the one it reads, `Ccusage.ParseSessions` needs the change. **Check the
  timezone shift too:** `ccusage claude session --json --since <today> --until <today> --offline` with and without
  `--timezone Etc/GMT-6` should give different totals (the days move), and `--timezone Not/AZone` should fail rather
  than quietly use UTC. Then bump `<Version>`, tag, release.

## Building

```
pwsh scripts/get-ccusage.ps1                      # the pinned binary, for a local run
dotnet test -c Release
dotnet publish src/ClaudeUsage.Console -c Release -r win-x64 -o publish      # Native AOT
dotnet publish src/ClaudeUsage.Background -c Release -r win-x64 -o publish   # the windowless exe the task runs
```

The shared libraries are a sibling checkout of `background-tools-lib` (`Directory.Build.props`).
