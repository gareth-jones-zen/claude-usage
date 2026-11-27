# claude-usage

**What Claude Code has used, by month: tokens and what they'd cost at API prices, split by who started each session
(you, or an unattended job) and by groups of folders you name.** A scheduled task writes one JSON report; `show` prints
it as a table; a screen such as right-hand-web reads the file.

The figures are [ccusage](https://github.com/ccusage/ccusage)'s (MIT), **whose Windows binary ships in this tool's
release zip, so no Node is needed.** claude-usage adds the two splits ccusage doesn't have, from Claude Code's own
session logs. Windows only.

```
claude-usage run                work it out and write the report file (the scheduled task runs this)
claude-usage show               the last report as a table (--folders: what's in "Other"; --json)
claude-usage upstream           is there a newer ccusage than the one shipped? (asks npm's registry)
claude-usage autostart on       run daily and at logon (off, restart, status)
claude-usage config             create the settings file (if missing) and say where it is
```

Exit codes: 0 done; 1 failed; 2 settings or arguments.

## What the report says

```
Period            Total       Yours  Unattended  Sessions           Tokens
2026-11-27       $12.40       $9.10       $3.30         9       14,205,310
2026-11         $412.75     $318.20      $94.55       183      498,112,604
2026-10         $356.02     $301.47      $54.55       141      402,960,118

2026-11 by group:
  Assistant                        $268.30     $191.10      $77.20       121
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

**The file** (`output_file`, by default `%LOCALAPPDATA%\claude-usage\usage.json`), replaced whole on each run:

```json
{
  "written": "2026-11-27T07:30:04", "tool": "0.1.0", "ccusage": "20.1.2", "prices": "fetched by ccusage",
  "cost_is": "US dollars at API prices: ...",
  "today":  { "period": "2026-11-27", "cost": 12.40, "tokens": 14205310, "sessions": 9, "interactive": 9.10, "unattended": 3.30, "by_kind": [], "by_group": [], "by_entrypoint": [], "by_model": [], "other_folders": [] },
  "months": [ { "period": "2026-11", "...": "the same fields, this month first" } ]
}
```

`by_group` rows carry `interactive` and `unattended` too. `other_folders` holds folder paths, so the file is as
private as your folder names are: it stays on this PC.

## Settings

`claude-usage config` writes a commented file (`--config FILE`, else `%CLAUDE_USAGE_CONFIG%`, else
`%APPDATA%\claude-usage\config.toml`). Read strictly: an unknown key is an error that names it. `base = "..."` shares
settings with other tools, as theirs do.

| Setting | Default | |
|---|---|---|
| `enabled` | `true` | `false`: a run does nothing |
| `months` | `6` | Months in the report, this one included (1 to 36) |
| `output_file`, `log_file`, `state_file` | under `%LOCALAPPDATA%\claude-usage\` | |
| `claude_dir` | `%CLAUDE_CONFIG_DIR%`, else `~/.claude` | Claude Code's folder; given here, ccusage is pointed at it too |
| `ccusage_exe` | `ccusage.exe` beside this exe | Another ccusage binary |
| `offline` | `false` | `true`: ccusage's built-in prices, never fetched |
| `telemetry` | `false` | `false`: every ccusage run gets `DO_NOT_TRACK=1`, so **ccusage's own usage telemetry is off** |
| `unattended_entrypoints` | `["sdk-cli"]` | Which entrypoints count as unattended |
| `notify` | `true` | A Windows notification when a run can't work (below) |
| `[schedule]` | `daily_at = "07:30"`, `at_logon = true` | background-tools-lib's shared keys |
| `[[group]]` | none | `name`, and `folders`: patterns (regular expressions, case ignored). In TOML, single quotes keep backslashes: `folders = ['[\\/]source[\\/]repos[\\/]']` |
| `[upstream]` | `check = false` | For the maintainer (below) |
| `[review]` | none | `file`, `source`, `lock`: the review queue a newer ccusage is raised on |

## The network

- **ccusage fetches model prices** (unless `offline = true`). If that fails, the run is tried once with its built-in
  prices, and the report's `prices` says which were used.
- **ccusage's telemetry is off** unless `telemetry = true`.
- **`[upstream] check = true`** asks `registry.npmjs.org` for the latest version, once a day. Nothing else, and
  nothing about your usage, leaves the PC.

## When it can't run

A run that fails is logged, and **notified on the third failure in a row**, or at once for something that won't clear by
itself: the settings, a missing binary, or **a ccusage whose JSON isn't the shape this reads** (it stops rather than
write a report of zeros, and the last good report stays). Once only, until a run succeeds.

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
  major versions: if `run` says the shape isn't the one it reads, `Ccusage.ParseSessions` needs the change. Then bump
  `<Version>`, tag, release.

## Building

```
pwsh scripts/get-ccusage.ps1                      # the pinned binary, for a local run
dotnet test -c Release
dotnet publish src/ClaudeUsage.Console -c Release -r win-x64 -o publish      # Native AOT
dotnet publish src/ClaudeUsage.Background -c Release -r win-x64 -o publish   # the windowless exe the task runs
```

The shared libraries are a sibling checkout of `background-tools-lib` (`Directory.Build.props`).
