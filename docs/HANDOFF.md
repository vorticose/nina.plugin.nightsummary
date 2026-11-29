# Night Summary: maintainer handoff

(Excluded from the docs site build in `docs/_config.yml`; this is for
maintainers, not users.)

Written 2026-11-29 for the engineer taking over day-to-day ownership of
Night Summary (`vorticose/nina.plugin.nightsummary`, plus the private
`vorticose/nightsummary-server`). It records what lived only in the previous
maintainer's notes and AI-agent memory, not in the code. Everything here was
checked against the repo, GitHub, or those notes on the date above. Where a
fact could not be checked it says **unknown**. Where a line is a
recommendation rather than a decision the owner made, it says
**Recommendation**.

The owner (GitHub `vorticose`) still makes product and release decisions.
Read `CLAUDE.md` too: it is the standing rulebook. This file is the snapshot
of state and history.

Contents:

1. Product vision and target users
2. Architecture
3. Design decisions and why
4. Unmerged branches: status and verdict
5. Work that exists only on the owner's machines
6. Promises to users, and roadmap ideas not in issues
7. Build, test and debugging
8. Release process
9. Known bugs, tech debt, risky code
10. Conventions, and CLAUDE.md explained
11. Open decisions for the owner

---

## 0. What you can and cannot reach

You work from GitHub only. These exist but are **not** in the repo, so you
cannot see them unless the owner shares them:

- **The owner's rig.** A Windows PC that runs NINA every clear night. Every
  real-NINA test and every deploy goes through the owner. Its host name, user
  name and addresses are private and must never be committed (see section 10).
- **The dev snapshot database** the dashboard is developed against (a copy of
  the rig's `nightsummary.sqlite`, reports, thumbs and the Target Scheduler
  DB, last refreshed 2026-08-22). Ask the owner for a copy, or use the
  synthetic sources in section 7.
- **Private tooling repos:** `vorticose/nina-dev-tools` (OptionsHarness, a
  previewer that renders `Options.xaml` NINA-themed without NINA),
  `vorticose/astro-portfolio` (the owner's cross-project lessons hub).
- **The owner's agent memory** (~110 notes). The useful parts are folded into
  this file.
- **Discord.** Some bug reports and promises happen on the NINA Discord
  server, not GitHub. You will only see those if the owner forwards them.

---

## 1. Product vision and target users

**What it is.** A NINA plugin that records an imaging night passively and
turns it into an HTML report (per-target integration, per-filter frame
counts, HFR/FWHM/guiding charts, altitude charts, overhead analysis, Target
Scheduler progress, Live Stack images, sky thumbnails). The report goes out
by email, Discord or Pushover when the sequence ends, and is saved locally.
Since v3.0.0 a local web dashboard browses the whole history. Since v3.2.0 a
standalone Companion app (Mac/Windows/Linux) mirrors the dashboard off the
rig.

**Who uses it.** NINA users, mostly people with remote or backyard
observatories that run unattended. Many check results from a phone or iPad
over Tailscale, so mobile matters. Most install through NINA's Plugin
Manager and never visit GitHub (this is why donation links point at Ko-fi,
not GitHub Sponsors). Many run Target Scheduler (TS), Live Stack and Touch 'N'
Stars (TNS) alongside it. Some run NINA 3.3 nightlies.

**What it should become** (from the owner's stated direction):

- A local-first tool that stays fast and pleasant on phones and the
  Companion. The v3.4 cycle is a user-experience performance pass, not a
  feature cycle.
- **Phase 2 (long horizon, not started):** a web community platform with
  shared per-target stats, group/observatory projects, multi-contributor
  reports, leaderboards. Phase 1 code follows seven principles so Phase 2 is
  a port, not a rewrite:
  1. Capture all available NINA data with each session, even unused fields.
  2. The dashboard frontend talks to the backend only through JSON APIs.
  3. IDs are globally unique (SessionId is a GUID). No single-user ID schemes.
  4. Capture equipment and site metadata with every session.
  5. Report generation works from plain data objects, not NINA types (this
     is why `ReportGenerator` lives in the cross-platform Dashboard project).
  6. Dashboard stays vanilla JS/CSS, no framework, no build step.
  7. **Do not build Phase 2 yet:** no accounts, cloud upload, multi-user
     schema or auth.

**What it should not become:**

- Not a controller. Night Summary observes; it does not drive equipment.
  New data sources read cached values (the Switch gauges read NINA's cached
  `SwitchInfo`, no driver calls).
- Not in the auth/TLS business. Public exposure is done by the user's own
  reverse proxy in front of the read-only mirror port.
- The static report does not get JavaScript features. Interactivity belongs
  in the dashboard (one legacy exception, see section 3).
- No code signing or notarization for the Companion, ever (owner decision
  2026-05-22: cost and renewal risk, and astro users already click through
  SmartScreen/Gatekeeper for ASCOM drivers).
- The Companion never writes back to the rig. Sync is one-way.
- No npm, bundler or framework in the dashboard during Phase 1.
- Free and open source. Donations via Ko-fi and GitHub Sponsors only.

---

## 2. Architecture

### Projects

| Project | TFM | Role |
|---|---|---|
| `NINA.Plugin.NightSummary` | net8.0-windows, WPF, x64 | The NINA plugin: capture, SQLite writes, delivery, Options UI, hosts the dashboard server inside NINA |
| `NINA.Plugin.NightSummary.Dashboard` | net8.0 classlib | **Shared core**: `DashboardServer`, `ReportGenerator`, `ChartGenerator`, `SqliteSessionReader`, web assets, abstractions. Used by plugin, Companion and dev harness |
| `NINA.Plugin.NightSummary.Companion` | net8.0 exe (`NightSummaryCompanion`) | Headless app that syncs from a rig and serves the same dashboard. No desktop UI framework; the UI is the browser |
| `NINA.Plugin.SessionCapture` | net8.0-windows | Developer-only NINA plugin that records a real session to JSON for replay tests |
| `NINA.Plugin.NightSummary.Tests` | net8.0-windows, xUnit | ~900 test methods; references Plugin, Companion, SessionCapture |
| `tools/dev-dashboard-cs` | net8.0 exe | Dev harness hosting the real `DashboardServer` with hot-reloaded web assets |
| `tools/ParseLogTool` | net8.0 exe, not in the sln | Runs the NINA log parser on a log file, for before/after diffs |

Reference graph: Plugin, Companion and DevDashboardHost all reference
Dashboard. Tests reference Plugin, Companion, SessionCapture.
`VersionPrefix` in `NINA.Plugin.NightSummary.csproj` is the single version
source; the Companion csproj reads it by regex so the two ship in lockstep.

### Data flow

1. **Start.** Sequencer instruction "Night Summary - Start Session"
   (`MyPluginSequenceItems/NightSummaryInstruction.cs`) calls
   `SessionService.StartSession`. `SessionCollector` creates the `Sessions`
   row and subscribes to `ImageSaved` / `BeforeFinalizeImageSaved`.
   `SessionEventCollector` subscribes as focuser and safety-monitor consumer.
   `LiveStackCapture` subscribes to Live Stack's message-broker broadcast
   (dynamic typing, no compile-time dependency on Live Stack).
2. **During.** `SessionCollector.OnImageSaved` writes one `Images` row per
   frame (about 55 columns), optional raw thumbnails, and Switch readings.
   `SessionEventCollector` writes `SessionEvents` (autofocus, safety, meridian
   flip). `SequenceFinished` does **not** end the session (see section 3).
3. **End.** "Night Summary - End Session" waits 15 s for saves, then
   `SessionService.EndSession`: stops collectors, thumbnail retention, TS
   grading resync, `NinaLogParser` overhead parse into
   `SessionTimingEvents`, builds `ReportData`, then `GenerateAndSendAsync`
   in the background.
4. **Delivery.** `ReportGenerator.GenerateHtmlReport` runs once; then in
   parallel: save locally, email (`EmailSender`), Pushover, Discord, the
   external server upload (`DashboardSender`, dormant), and
   `SaveReportForDashboardAsync`, which always runs and writes
   `reports/{id}.html`, `reports/{id}.settings.json` and Live Stack JPEGs.
   Then every paired Companion is poked at `{PushUrl}/api/companion/sync`
   (fire and forget, 5 s timeout).
5. **Dashboard.** `NightSummaryPlugin.StartLocalServerAsync` builds a
   `DashboardServer` (raw `TcpListener` HTTP, `TcpHttpPrimitives.cs`) on port
   8181 (off by default). Optional read-only mirror on 8281 returns 403 for
   every non-GET.
6. **Companion.** `Sync/SyncEngine.cs`, one per paired rig, pulls with a
   bearer pairing token: `/api/health`, `/api/export/manifest`,
   `/api/export/reports?since=`, `/api/export/database` (VACUUM INTO
   snapshot), `/api/export/ts-database`, thumbs, tonight-cache. It runs its
   own `DashboardServer` on port 8182 over the synced copy and can
   regenerate reports locally (`CompanionReportRegenerator`,
   `CompanionReportDataBuilder`). Poll every 4 h, 30 min after a failure,
   plus push from the rig.

### Storage

Plugin data root: `%LOCALAPPDATA%\NINA\NightSummary\`

- `nightsummary.sqlite`: tables `Sessions`, `Images`, `SessionEvents`,
  `SessionTimingEvents`. Schema in `SessionDatabase.InitializeDatabase`;
  new columns via `MigrateAddColumn`. Legacy per-version DBs under
  `Plugins\<ver>\` are merged once (see `CLAUDE.md`, Migration System).
- `settings.json` + `.bak`: settings, secrets DPAPI-encrypted.
- `companion_tokens.json`: pairing tokens (SHA-256 hashes only). Kept out of
  the DB on purpose so it never syncs to a Companion.
- `reports/`, `reports/livestack/{id}/`, `thumbs/{id}/`, `logs/`,
  `hips-cache/`, `nightsummary-dashboard-cache.sqlite`,
  `tonight-preview-cache.json`, `test/nightsummary.sqlite` (demo DB for
  "Send Test Report").
- Reads Target Scheduler at `%LOCALAPPDATA%\NINA\SchedulerPlugin\schedulerdb.sqlite`.
- Plugin DLLs load from `%LOCALAPPDATA%\NINA\Plugins\3.0.0\Night Summary\`
  (folder is `3.0.0` regardless of NINA version).

Companion: `companion.json` (+ `.bak`) in the per-user app-data folder
(`~/Library/Application Support/NightSummaryCompanion/` on macOS,
`%LOCALAPPDATA%\NightSummaryCompanion\` on Windows,
`~/.local/share/NightSummaryCompanion/` on Linux), data under
`rigs/{rigId}/`.

### Key files

- `NightSummaryPlugin.cs` (~1700 lines): plugin entry and the Options
  view-model. Every setting shown in `Options.xaml` needs a wrapper property
  here (XAML binds to these, not to `NightSummarySettings`).
- `Session/SessionService.cs` (~1500): orchestration and delivery.
- `Data/SessionDatabase.cs` (~1150): all writes.
- `Data/NinaLogParser.cs` (~740): overhead timing from NINA's log.
- `Dashboard/Reporting/ReportGenerator.cs` (~2800): the report.
- `Dashboard/Server/DashboardServer.cs` (~4500) plus partials
  `.Companion.cs`, `.Export.cs`, `.Setup.cs`, `.Tns.cs`.
- `Dashboard/Web/dashboard.js` (~11,400 lines), `dashboard.css` (~7,100),
  served as embedded resources; inlined into `/` at request time.
- `Dashboard/Web/DASHBOARD_DESIGN.md`: the design language. Read it before
  adding any UI element; pills must use its exact fill pattern (section 16).
- `Integration/NightSummaryApi.cs`: stable static facade for TNS.
- Design docs at repo root: `COMPANION_PLAN.md`,
  `COMPANION_PAIRING_DESIGN.md`, `TNS_INTEGRATION.md`,
  `PLAYBACK_TEST_HARNESS.md`, `RAW_THUMBNAILS_DESIGN.md` (header says "not
  implemented"; it is implemented), `ALLRIGS_VIEW_HANDOFF.md` (says "not
  pushed"; it is merged), `DASHBOARD_*.md` (historical).

### nightsummary-server (private repo)

`vorticose/nightsummary-server`: a FastAPI + aiosqlite + Jinja2 Python app,
about 380 lines, two commits, both on 2026-03-22, last touched then. It
accepts `POST /api/sessions` (multipart: `metadata` JSON including a shared
`api_key`, plus the report HTML), lists and serves sessions, and has three
HTML templates. Config in `config.yaml` (`port`, `api_key`, `data_dir`,
`reports_dir`); `config.yaml`, `data/`, `reports/` are gitignored. Run with
`python run.py` (binds 0.0.0.0, port 5000 by default).

The plugin side is `Reporting/DashboardSender.cs`, settings
`DashboardEnabled` / `DashboardUrl` / `DashboardApiKey`. It is wired into the
delivery pipeline but **off by default and has no Options UI**; it predates
the built-in dashboard (v3.0.0) and the Companion, which replaced its
purpose. It can still be switched on by a legacy settings migration, a
hand-edited `settings.json`, or `NightSummaryApi.UpdateSettings`.

Status: **dormant**. Whether the owner wants to delete it, keep it as Phase 2
groundwork, or revive it: **unknown** (see section 11). Note that a hosted
upload is exactly what Phase 2 principle 7 says not to build yet.

---

## 3. Design decisions and why

Each line: the decision, the reason, and what was rejected.

**Plugin and platform**

- **Report/dashboard code lives in a net8.0 classlib**, not the WPF plugin.
  It lets the Companion regenerate reports with no NINA (Phase 2 principle
  5). Rejected: keeping `ReportGenerator` in the plugin and proxying regen to
  the rig.
- **SQLite split.** The plugin writes with `System.Data.SQLite`
  (Windows-only, what NINA ships). Everything cross-platform reads with
  `Microsoft.Data.Sqlite`, because `System.Data.SQLite` has no macOS native.
  Never add `using System.Data.SQLite` to Dashboard, Companion or tools.
  Inside NINA, the e_sqlite3 native is not found by the plugin
  AssemblyLoadContext, so `NightSummaryPlugin`'s static constructor
  registers a `NativeLibrary` resolver on the SQLitePCLRaw provider
  assembly, and the csproj target `CopyMicrosoftDataSqlite` copies only that
  stack. Rejected: `CopyLocalLockFileAssemblies=true` (copies 100+ host DLLs
  and collides with NINA). CI cannot catch regressions here; only a real
  NINA load can.
- **`[ImportingConstructor]` must sit directly above the instance
  constructor.** Inserting code between them silently rebinds it and the
  plugin fails to load.
- **Sessions end only via the End instruction.** Since v2.11.1,
  `SequenceFinished` no longer ends a session, because "When Becomes Unsafe"
  cancels and restarts the sequence mid-night and nights were being lost.
  Sessions that never got an End are auto-recovered at next start with an
  estimated end ("Auto-recovered", no auto-send).
- **Overhead comes from parsing NINA's log**, not NINA events. NINA has no
  Before-slew/filter/dither events; a NINA fork with those three events
  exists (`vorticose/nina`, branch `feature/before-events`) but the upstream
  PR was parked. Consequence: overhead needs NINA's log level at INFO or
  lower, and the right log file (issues #27, #30).
- **Capture everything passive.** Serialize whole NINA objects rather than
  picking fields, so old recordings support new features. Learned when
  `PositionAngle` was in the event args all along but never recorded.
- **Switch gauges (#35):** stored as JSON per frame (`Images.SwitchValues`),
  read from NINA's cached values. A configured gauge fills Ambient Temp /
  Humidity only when the weather source gave nothing; it never overwrites.
  Units pass through as the driver reports them (ASCOM switches have no unit).

**Report**

- **Fixed ~800 px layout, scaled to fit on phones.** Rejected after many
  attempts: viewport meta tag (breaks standalone reports), reflow CSS,
  iframes on mobile. The dashboard renders the report in shadow DOM with
  `transform: scale()` below 700 px. Issue #23 tracks a real responsive
  report as a future project. Do not add a viewport meta tag to report HTML.
- **No JS in the static report.** It must work in email, offline and on
  phones. Exception: `EventTimelineGenerator.cs` embeds a small tooltip
  `<script>` (since v2.1.0). An antivirus (McAfee) flagged an emailed report
  as a trojan because of it; the owner decided 2026-08-10 **not** to change
  it. Treat repeat AV reports as this known false positive.
- **Report icon is a 144 px asset**, not the 600 KB brand master. Reports go
  out as base64 MIME bodies and one arrived truncated mid-icon. `ReportIconTests`
  enforces that `plugin-icon.png` is not embedded.
- **Machine-readable output is culture-invariant.** `GenerateHtmlReport`
  pins `InvariantCulture` (comma-decimal locales corrupted SVG and HiPS
  URLs); timestamps parse with `RoundtripKind`; lowercasing uses
  `ToLowerInvariant` (Turkish I).

**Dashboard**

- **Local server model.** Assume single user, LAN or tailnet latency; prefer
  disk caches. But keep REST contracts and no hardcoded paths in JS so a
  cloud port stays possible.
- **HTTP/1.1 status line, gzip, ETags.** Chromium never revalidates HTTP/1.0
  responses, so ETags were inert until the v3.4 perf work fixed the status
  line.
- **Thumbnails are image URLs, not base64 inside JSON** (uncacheable).
- **Modal actions are in-place DOM edits.** Never close/reopen a modal or
  call `renderStats()` from a modal action; persist in the background.
- **Animations use transforms/opacity**, not width/height (reflow jitter).
- **Date pickers:** native `type=date` with a hidden input and styled label.
  Rejected: the text-to-date type-switching hack.
- **No ES module split yet.** Planned at ~10K JS lines (now passed), native
  `import`, no bundler.
- **Read-only mirror:** a second server on its own port, not a toggle; it
  hides destructive UI rather than greying it; no auth/TLS (reverse proxy's
  job). Rejected: an in-dashboard Tailscale Funnel helper (needs admin/sudo).

**Companion**

- **Same repo, lockstep versions**, because sync protocol, DB schema and
  `IDashboardDataSource` change together.
- **Pairing tokens** (16-char base32, only the SHA-256 stored, per-companion,
  revocable) replaced a raw shared API key.
- **One process, many rigs** (`IRigRegistry`, `?rig=` per request, rig
  switcher, "All rigs" view). Rejected: one process per rig.
- **In-app update is one click, never silent**, checksum-verified against
  `checksums.txt` on the release. Linux swaps by rename (overwriting a
  running binary fails with ETXTBSY); macOS swaps with same-volume `mv`.
- **macOS LaunchAgent uses `KeepAlive=false`.** `KeepAlive=true` made the
  Quit button look broken (launchd resurrected the app).
- **Serve first, then sync**, so the dashboard opens instantly.

**Integrations**

- **TNS gets a stable facade** (`NightSummaryApi`, JSON-string returns) and
  a `/api/nightsummary/*` HTTP namespace instead of reflecting into
  internals. Settings GET masks secrets; delete is cleanup-aware. Built with
  the TNS developer, who confirmed it works (2026-08-05).
- **Secrets encrypted at rest with DPAPI**, settings saved atomically with a
  `.bak` (an earlier non-atomic save silently reset users' settings).

**Tests**

- **A test floor, not a convention.** `TestAssemblySetup.cs` pushes an
  all-channels-off settings override before any test, because the
  per-class convention was forgotten twice and real emails/Discord posts went
  out. Rejected: a post-run "delete what the tests wrote" hook, because it
  could race a live NINA finishing a real session.

**Process**

- **Changelog is stable-to-stable** (section 8).
- **No em dashes** in anything written for the owner (docs, commits, PRs,
  Discord drafts).

---

## 4. Unmerged branches: status and verdict

State as of 2026-11-29. `dev` = `96be449`, `main` = `7d6da84` (v3.3.3 is
tag `v3.3.3`). `main` is 26 commits ahead of `dev` (release-only commits).

### In the v3.4.0 release (PR #36, `smoke/next-release` into `main`)

`smoke/next-release` (`41d1482`) is `dev` plus merges of everything below.
PR #36 is open, CI green, all real-NINA checks unticked, and says not to merge
until they are done.

| Branch | Tip | What | Verdict |
|---|---|---|---|
| `claude/night-summary-perf-audit-d8a1e6` | `eb56442` | `PERF_AUDIT_3_4.md`, findings and targets | Ship (in stack) |
| `feature/perf-transport-caching` | `4cc292c` | gzip, ETag, HTTP/1.1 | Ship |
| `feature/perf-sessions-list` | `35b9193` | session-list stats in SQL; moon without reading report HTML | Ship |
| `feature/perf-targets-inplace` | `5fe194a` | Stats update in place after Targets edits | Ship |
| `feature/perf-lazy-thumbs` | `5bf9e32` | cacheable thumbnail URLs, lazy card extras | Ship |
| `feature/perf-polish` | `2ce1ef2` | memoized filters/summary, Companion refresh only when sync changed something, smaller legacy reports | Ship |
| `feature/perf-compositor` | `25294ab` | cheaper touch scrolling (no header blur on touch) | Ship |
| `fix/log-file-multi-instance` | `b378b9c` | #30 and #27 class: pick the NINA log that recorded the session; ignore non-NINA files like `robocopy-*.log`; Live Stack message fix | Ship |
| `fix/custom-project-status-override` | `3c4de73` | #31 | Ship |
| `fix/activity-strip-mobile-overflow` | `9511a50` | phone swipe on expanded activity chart dragged the page | Ship |
| `feature/sessions-date-summary` | `77b562b` | #33 date filter drives totals strip and chart | Ship after a real-phone check (only tested in headless Chrome at 375 px) |
| `feature/switch-gauges` | `6a4356e` | #35 | Ship after a rig test (see PR #36 checklist) |

Windows `dotnet test` passed 1150/1150 on the perf-stack tip (2026-09-29);
CI on PR #36 is green for the combined branch. Not done before merge:

- **Version bump.** `VersionPrefix` on the release branch is still `3.3.3`.
- **Changelog.** `CHANGELOG_DRAFT.md` has an "Unreleased" section that needs
  finalizing into `CHANGELOG.md` (section 8).
- **Merge path.** PR #36 targets `main` directly. `CLAUDE.md`'s flow is
  `dev` then `main`. Either merge `smoke/next-release` into `dev` first or
  merge `main` back into `dev` after release, or `dev` will lack v3.4.0.

### Other open work

| Branch | Tip | What | Verdict |
|---|---|---|---|
| `fix/companion-sync-stall` | `ffb846e` | Companion sync hung for 3 days when the rig vanished mid-download (`HttpClient.Timeout` does not cover body reads with `ResponseHeadersRead`). Adds a 2 min per-read stall guard and a 2 h whole-sync deadline. Companion tests 138/138 on Windows. Not deployed, deliberately left out of PR #36 | **Recommendation:** finish review and ship it in v3.4.0 or a quick v3.4.1. Real field bug, Companion-only |
| `fix/astro-pm-overhead` (PR #37, into `smoke/next-release`) | `7a11234` | #32: attribute Astro PM's log markers in the overhead parser, adapted from the reporter's patch | Owner decision needed. PR #36 says #32 is not in v3.4.0, but PR #37 targets that branch. No CI ran (CI does not run on PRs to non-`main` bases). Never tested against a real Astro PM night: ask the reporter for a log |
| `feature/test-logs-seam` | `ed9ea3d` | Stops the test suite writing NINA-format logs into the real `%LOCALAPPDATA%\NINA\Logs` | **Finish**: run the Windows suite, merge to `dev`. Important; see section 7 |
| `fix/report-send-size-logging` | `7621cf9` | Logs report attachment size on email and Discord paths (truncated-report diagnosis) | **Local only, not on GitHub** (section 5). Recommendation: push, then ship |
| `feature/ts-integration-context` | `c3b6ea6` | Dashboard shows TS integration total when it exceeds Night Summary's own | **Local only** (section 5). Status unknown; push, then review |
| `feature/custom-mosaic-projects` (local copy) | `b9be73b` | 3 local commits beyond the merged origin copy: assign/discovery polish, lock mosaic FOV overlay to the HiPS image FOV, revert TS mosaic FOV east/west convention | **Local only.** v3.3.2 shipped custom mosaics and fixed the "mirrored FOV" bug differently, so these may be superseded. Unknown; diff against `dev` before deciding |
| `feature/excluded-filter-warning` | `565e96d` | Don't flag deliberately excluded filters as unrecognized | 47 behind `dev`. Recommendation: rebase and ship, small and user-visible |
| `feature/sessions-list-scale` | `1ca5cfc` | Older version of the session-list SQL perf (now in `perf-sessions-list`) plus two mobile activity-stripe fixes (`8dc063f`, `1ca5cfc`) and an older copy of the test-logs fix | Recommendation: check whether the stripe fixes are covered by `fix/activity-strip-mobile-overflow`; cherry-pick if not, then drop |
| `experiment/sky-background` | `e616324` | Prototype sky-background calculator, chart and report section | Parked prototype. Keep; no decision |
| `nina-3.3` | `de41987` | NINA 3.3 build: `net10.0-windows`, `NINA.Plugin 3.3.0.1017-nightly`, WebView2 `1.0.3650.58` | **Keep forever** until NINA 3.3 is stable (#7). After every release, merge `main` into it (never the reverse) |
| `feature/multi-night-report` (remote) | `4173870` | Multi-night report for #8: date picker, aggregate overview, per-target sections | April 2026, far behind. Recommendation: treat as reference for #8, likely reimplement on current code |
| `feature/multi-target-min-alt` (remote) | `73cd35c` | Min-altitude lines on multi-target charts, toggles default off | Never given a go-ahead (April). Owner decision: finish or drop |
| `feature/preview-altitude-chart` (remote) | `5b76490` | Overhead-accuracy fixes from April | Probably shipped in another form in v2.11.0. Unknown; verify, then drop |
| `feature/multi-curve-chart` (remote) | `788a327` | Dual-axis multi chip chart | April prototype. Unknown |
| `feature/timelapse-embed` (remote) | `38e44ff` | Embed a PierView timelapse (PierView is a separate private plugin) | Parked. Unknown |
| `feature/docs-site` (remote) | `7858b2c` | Companion docs pages | Companion docs were later published to the live site from `main`. Recommendation: verify, then drop |
| `feature/companion-rd-merge` | `e6d84be` | Old test-isolation commit `206de7e` | Superseded by the test floor. Recommendation: drop |
| `claude/user-question-525469` | `f1f6a8f` | TS whitespace-tolerant name match | Shipped in v3.2.1 in another form per notes. Recommendation: verify, then drop |
| `integration/v3.2.0-companion-test` (remote) | `f835b57` | One merge commit | Drop |

About 40 more branches (`claude/*`, `worktree-*`, many `feature/*`) are
fully merged into `dev` or `main` and can be deleted. Deleting branches is
the owner's call; nothing has been deleted.

Branches mentioned in old notes that **no longer exist anywhere**:
`feature/wait-orphan-cap` (its overhead Wait-cap and `SubtractIntervals`
fixes are in the code), `feature/per-target-chart`,
`feature/code-review-cleanup-2026-04` (never created, as far as can be told).

---

## 5. Work that exists only on the owner's machines

The owner should push or hand over these. You cannot see them.

**Unpushed git work (owner's Mac):**

- Branches `fix/report-send-size-logging` (`7621cf9`),
  `feature/ts-integration-context` (`c3b6ea6`) and the local
  `feature/custom-mosaic-projects` (`b9be73b`). Push all three.
- One stash in the main checkout: "nina-3.3 leftover CLAUDE.md hub/privacy
  pointer". Probably obsolete; owner to check.
- Other worktrees could not be checked for uncommitted edits (the agent
  writing this was sandboxed to its own worktree). **Unknown.** The owner
  should run `git status --short` in each worktree.

**Untracked files in the main checkout (not in git anywhere):**

- `CODE_REVIEW_FINDINGS.md` (645 lines): the 2026-04-25 whole-project code
  review and its triage. Worth committing after a privacy check.
- `SESSION_LIST_SCALE_PLAN.md` (654 lines): plan behind the session-list perf
  work. Could be committed.
- `MULTI_RIG_COMPANION_PLAN.md` (207 lines): the multi-rig design. Contains
  private infrastructure details; would need scrubbing before commit.
- `ASTROQA_PLAN.md`: belongs to a different private project. Do not commit
  here.
- `metric-order.md.bak`: stray backup.

**Data and environment only on the owner's machines:**

- The dev snapshot DB and the multi-rig E2E fixtures (two fake primaries and a
  Companion config).
- A folder of real NINA audit logs (meridian flip + autofocus, unsafe
  interruption, overhead cases) used for parser diffs. `LogParserReplayTests`
  skips when that drive is not mounted. Ask for a sanitized copy.
- The Windows dev PC (where tests and plugin builds run, with a urlacl
  reservation for port 8183), a Hyper-V Ubuntu VM with Firefox 100 (canary
  for `dvh` and other modern-CSS regressions), and an always-on Linux box and
  a Mac mini that run production Companions.
- The NINA watchdog on the rig: a scheduled task relaunches NINA whenever it
  closes, so a deploy must first write a disarm flag file and remove it
  after (procedure in the owner's private notes).
- The manifest fork checkout used for catalog PRs (`vorticose/nina.plugin.manifests`).
  Its branches are pushed; nothing is local-only.
- Local clones of NINA, Target Scheduler and Live Stack source used as API
  reference. All public upstream; clone your own.

---

## 6. Promises to users, and roadmap ideas not in issues

### Open promises

| Where | Promise | Status |
|---|---|---|
| #30 (2026-11-16) | Fix ships in the next release; maintainer will update the issue when it is out; past nights can be regenerated if their NINA log still exists | Owed when v3.4.0 ships |
| #31 (2026-11-16) | Fixed with a test, ships with #30; will update when out | Owed when v3.4.0 ships |
| #33, #35 | No reply yet; PR #36 auto-closes them | Post a short "shipped in v3.4.0" note |
| #27 follow-up (2026-10-13, on the closed issue) | A user still gets the log-level notice with Info set, fixed only until the next night; also lost Live Stack integration. **No reply.** Likely the wrong-log bug fixed in `fix/log-file-multi-instance` | Reply when v3.4.0 ships; ask for a log if it persists |
| #32 | No maintainer comment; a fix exists in PR #37 | Acknowledge, decide on PR #37 |
| #34 (Docker Companion) | No response | Acknowledge; owner to decide scope |
| Discord (2026-10-13) | A user hit the second-NINA-instance log bug | Same fix as #30; tell them when shipped if the owner relays it |

Fulfilled: #27 notice (v3.2.1), #29 leak (v3.3.3), TNS integration (v3.3.0).

Housekeeping: #28 is answered and quiet (close). #9 "Local server" is
shipped (v3.0.0) but still open with "In Progress" (close).

### Roadmap ideas not tracked as issues

From the owner's notes. None are commitments.

- **v3.3.4 leak-audit backlog** (2026-10-25; test on a rig before tagging):
  1. `SessionService.StartSession` has no already-active guard. A second
     Start orphans `LiveStackCapture` (stays subscribed, keeps encoding JPEGs,
     its stacks miss the report). Confirmed.
  2. Same cause: `SessionEventCollector.StartSession` re-subscribes
     `AfterMeridianFlip`, so events log N+1 times. Confirmed. One fix for
     both: end the active session before starting a new one.
  3. `PendingFrameCache` (cap 3) can strand ~780 MB after failed saves.
     Simplest fix: capacity 1 (an evicted entry only means the thumbnail
     falls back to the annotated image).
  4. `DashboardServer` thumbnail/livestack/altitude caches are unbounded for
     the server's lifetime (Companions run for months). Add an LRU.
  5. Lower: `NinaLogParser` reads the whole log 3 times at EndSession; no
     effective timeout on dashboard request reads or `SendMailAsync`;
     `PreviewWindow` WebView2 not disposed; EndSession thumbnail sweep ignores
     custom `ThumbnailStorageDir`; altitude/livestack caches store empty
     results during report generation.
- **Perf pass 2** (needs Windows): Companion re-downloads the whole DB every
  sync; report generation time; Live Stack embeds (a 4-target night was 3 MB,
  2.2 MB of it Live Stack JPEGs). Also HTTP keep-alive (two perf targets were
  missed because they are round-trip bound).
- **Companion read-only mirror.** The owner's notes list the Companion side
  as deferred, but the code has `CompanionConfig.ReadOnlyMirrorPort` (default
  8282), a `--readonly-port` flag and `CompanionConfigReadOnlyMirrorTests`.
  It looks built; whether it is exposed in the Companion Settings UI and
  documented is unknown.
- **Session merge**: merge an Auto-recovered night with the following stub
  and regenerate one report. Parked since v3.3.1 (all observed orphans had a
  next session within 5 to 27 min).
- **Stats page**: promote Tonight from a Stats sub-tab to a top-level page
  (order Sessions, Tonight, Stats), slim the All-Time Summary block. Decided
  in principle 2026-04-17, not built.
- **Targets tab Phase 4**: active/archived visual treatment, equipment
  breakdown in the target detail panel.
- **#33 leftovers**: Stats > Targets totals by date (needs server
  aggregation); same month across years (overlaps #8).
- **Live Stack**: ask its author to add channel-to-filter mapping to the
  colour broadcast, so the report can show "R:5 (S) G:3 (H) B:5 (O)".
- **Upstream NINA PR**: Before events for slew, filter change and dither.
- **Tech-debt list** in section 9.

---

## 7. Build, test and debugging

### Build

```bash
# Windows (canonical)
dotnet build NINA.Plugin.NightSummary.sln -c Release

# macOS / Linux: compiles everything, cannot run the tests
dotnet build NINA.Plugin.NightSummary.sln -c Release -p:EnableWindowsTargeting=true
```

When web assets (HTML/CSS/JS) change, run `dotnet clean` first: incremental
builds do not reliably re-embed resources.

### Tests

```bash
dotnet test NINA.Plugin.NightSummary.Tests
```

- Windows only (net8.0-windows, WPF imaging, DPAPI). **CI on
  `windows-latest` is the practical gate**; it enforces 60% line coverage
  (`coverage.runsettings` excludes NINA-bound classes).
- CI runs on pushes to `dev`, `v3-dev`, `feature/**` and PRs to `main` only.
  Branches named `fix/**` or `smoke/**`, and PRs into other bases, get no CI.
  Open a PR to `main` or push a `feature/` branch to get a run.
- On a Mac, Dashboard-only tests can be run by a scratch net8.0 xUnit project
  that `<Compile Include>`s the test files and references the Dashboard
  csproj.
- **Never run the suite on a machine with a live NINA install or real
  credentials.** Guards exist for sends (`TestAssemblySetup.cs`,
  `TestSendGuardTests`) and reports (`SessionService` `reportsDirectory`
  seam). Do not remove either. Logs are **not** guarded until
  `feature/test-logs-seam` merges: a run still drops NINA-format logs into
  `%LOCALAPPDATA%\NINA\Logs` (fixture strings `does-not-exist`,
  `Test Profile`, `MockProfileService`). `LOCALAPPDATA` cannot be redirected
  by env var.
- New tests that construct `SessionService` must use
  `SettingsManager.UseInstanceForTesting`.
- Before asserting on report HTML, grep production code for the exact string.
- Fixtures: `Tests/TestData/basic-session.json`,
  `capture_2026-03-31.json` (real session recorded with SessionCapture);
  replay harness in `Tests/Replay/`. Demo DB
  `NINA.Plugin.NightSummary/Assets/demo-nightsummary.sqlite`
  (`scripts/seed-test-db.ps1`). Migration suite `scripts/test-migration.ps1`
  (read `scripts/TEST-MIGRATION-NOTES.md` first).

Known flaky or environment-bound:

- `SecretProtector` / `SettingsManager` tests fail when run over SSH on
  Windows (DPAPI in a non-interactive session); fine in CI.
- Replay tests drain background report tasks with a 10 s cap.
- macOS runners: `hdiutil` "No space left on device" during the Companion
  DMG build (mitigated in `96be449`: explicit `-size` and 3 retries; watch
  the next tag).
- Incremental single-file publish can drop native libraries; the build
  scripts clean the RID output first.

### Dashboard dev harness

```bash
dotnet build tools/dev-dashboard-cs/DevDashboardHost.csproj -c Release
dotnet tools/dev-dashboard-cs/bin/Release/net8.0/nightsummary-dev-dashboard.dll \
  --port 8183 --host + --db <db> --data <dir> --reports <dir> --ts-db <tsdb>
```

- Serves `Dashboard/Web/` from disk: edit JS/CSS and refresh.
- `scripts/start-dev.ps1` (needs PowerShell 7) wraps it and kills stale
  instances. The owner tests from a phone over Tailscale, so bind `--host +`
  on port 8183, not localhost.
- No real data? `--fake-rigs N` (duplicates one DB as N rigs),
  `--fake-rigs-stagger`, `--companion-mode`, `--no-ts`, `--empty-projects`,
  or the demo DB.
- Wrong data dir symptom: pages load, `/api/stats/targets` returns zero
  targets. Use absolute paths.
- Timing in a hidden browser tab is wrong (timers, rAF and
  IntersectionObserver are throttled). Lazy loading never fires in a hidden
  pane.
- Phone-width checks: headless Chrome over the DevTools protocol works.
- When a user's screenshot disagrees with a DOM check, check scroll
  position, sticky headers and z-index before doubting the screenshot.

### Testing in real NINA (owner only)

How the owner tests:

1. Build Release on Windows.
2. On the rig: disarm the NINA watchdog, confirm NINA is fully closed
   (process `NINA.exe`; DLLs are locked while it runs), copy
   `NINA.Plugin.NightSummary.dll`, `NINA.Plugin.NightSummary.Dashboard.dll`
   and `NINA.Plugin.NightSummary.deps.json` together (plus the SQLite stack
   and `runtimes/win-x64/native/` if those changed) into
   `Plugins\3.0.0\Night Summary\`, verify by hash, re-arm the watchdog.
   Copying only the main DLL leaves every dashboard change stale.
3. Run a night, or regenerate an existing session from the dashboard.
4. NINA logs: `%LOCALAPPDATA%\NINA\Logs\`; Night Summary lines start
   `NightSummary:`. Dashboard log: `logs/dashboard-<port>.log`.

Always ask the owner before any deploy. NINA may be imaging.

### Other tools

- **Parser diffs** (`tools/ParseLogTool`): build it in a baseline worktree and
  the change worktree, run both over a folder of NINA logs, diff. It does not
  subtract roof-closed time, so coverage is a lower bound for weather nights.
- **Companion updater E2E**: `tools/UPDATE-E2E-TESTING.md`,
  `tools/fake-release-server.py`, env `NS_UPDATE_BASE_URL`. Build an "old"
  and a `-p:VersionPrefix=9.9.9` "new" build.
- **Options.xaml traps** (both compile and load clean, only visible on
  screen): a keyed `TextBlock` style loses NINA's theme foreground and goes
  invisible (set `Foreground` to `PrimaryBrush` explicitly); every ComboBox
  needs an `ItemContainerStyle` with `HorizontalContentAlignment=Left`;
  changes to the primary metric chart combos must be mirrored in the
  additional-charts DataTemplate. Ask the owner for a screenshot of any new
  panel.
- **Debugging remote issues**: after one or two failed guesses, ask for the
  NINA log rather than iterating on theory.

---

## 8. Release process

`CLAUDE.md` > Release Process has the canonical steps; this is the same
sequence with the lessons that are not written there. Every step that is
visible (merge to `main`, tag, push, release, catalog PR, Discord) needs the
owner's explicit OK for that step.

1. **Scope and version.** Bump `VersionPrefix` in
   `NINA.Plugin.NightSummary/NINA.Plugin.NightSummary.csproj` (the Companion
   follows it). SemVer-ish: patch for fixes, minor for features.
2. **Desync check** (`CLAUDE.md`): classify each change as plugin-only,
   Companion-only, or Companion-needs-new-plugin-data. The Companion updates
   the moment the GitHub release is Latest; Plugin Manager updates when the
   catalog PR merges, often days later. New Companion UI must degrade on an
   old plugin; a new plugin must still serve the old Companion.
3. **Tests.** CI green on Windows (a PR to `main` triggers it).
4. **Dev markers.** `Properties/AssemblyInfo.cs`: no `*** DEV BUILD ***`, no
   `AssemblyInformationalVersion("X.Y.Z-dev")`.
5. **Changelog.** Move the draft into `CHANGELOG.md`. Stable-to-stable only:
   omit fixes to bugs that existed only in betas or in this release's own new
   features; describe a new feature's full day-one capability in one bullet.
   Update `CHANGELOG_DRAFT.md` as you go, every fix, so nothing is lost.
6. **Merge and tag.** `git checkout main && git merge dev --no-ff`, tag
   `vX.Y.Z`. Push `main` and the tag. Branch protection prints "Bypassed rule
   violations" for the owner; expected.
7. **Plugin zip.** Build Release on Windows. Zip the contents of
   `bin/Release/net8.0-windows/` excluding `*.pdb` and `*.xml`. **Do not ship
   a PowerShell `Compress-Archive` zip** (it writes backslash paths); the
   owner re-zips with `zip -r` on a Mac. SHA-256, uppercase hex.
8. **GitHub release as a draft.**
   `gh release create vX.Y.Z <zip> --draft --title vX.Y.Z --notes <changelog>`.
   The tag push triggers **Build Companion** (`.github/workflows/build-companion.yml`):
   a matrix build (macOS arm64 and x64 DMGs, ad-hoc codesigned; Windows x64
   zip; Linux tar.gz, AppImage, .deb), then a release job that writes
   `checksums.txt` and runs `gh release upload ... --clobber` onto the
   existing release, plus `install-companion.sh` and
   `install-companion-mac.sh`. Publish the draft only after those assets are
   attached. v3.3.3 was published as a normal release, the mac-x64 job failed,
   and Latest had no Companion assets for a few minutes, which breaks the
   in-app updater and the curl installers. Recovery then: flip to prerelease,
   attach artifacts from a `workflow_dispatch` run by hand. If a release must
   be coupled (Companion needs the new plugin), ship GitHub as a prerelease
   until the catalog PR merges (`CLAUDE.md`, "If degrade is not enough").
9. **Repo manifests.** Update `manifest.json` and `repository.json` on `main`
   (Version, Installer URL, Checksum, LongDescription if features changed).
   `Author` must stay `"Evan Pegors @sleepypuppy15"`;
   `MinimumApplicationVersion` `3.2.0.9001`. (The copies on `dev` are stale;
   `main` is authoritative.)
10. **Catalog PR.** In `vorticose/nina.plugin.manifests`: sync `main` with
    `upstream/main` (merge, not reset), branch `night-summary-vX.Y.Z`, edit
    `manifests/n/Night Summary/3.0.0/manifest.json`, run `npm install && node
    gather.js` (0 failed), open a PR to `isbeorn/nina.plugin.manifests` using
    the template in `CLAUDE.md` (show the owner the text first). The PR sits
    blocked until the catalog maintainer approves the fork's "Manifest
    Pipeline" workflow run; that is normal.
11. **After the catalog PR merges.** Discord announcement (template in
    `CLAUDE.md`; the owner posts it). Reply on issues that were promised an
    update.
12. **Post-release.** Merge `main` into `nina-3.3` and push. Merge `main`
    back into `dev` if the release did not come from `dev`. Docs site
    (`docs/`, GitHub Pages from `main`) updates do not gate a release; follow
    up within about a week.

The `scripts/deploy.ps1` script also builds a zip and updates the manifests,
but the owner's recent releases used the manual sequence above.

---

## 9. Known bugs, tech debt, risky code

**Known bugs / open behaviour questions**

- The v3.3.4 leak-audit items (section 6), especially the missing
  already-active guard in `StartSession`.
- Companion sync stall (fix unmerged, section 4).
- "Overhead Accounted %" pinned at 100%: a fix (`SubtractIntervals`) is in
  the code, but the owner still saw 100% on one session after deploying it in
  May 2026. Unverified whether the deploy took. Recheck on a fresh night.
- Multi-window targets (imaged in two separate stretches): the Sessions card
  and imaging windows were fixed in v3.3.2 and `ReportGeneratorMultiWindowTests`
  exists; whether the report's filter table splits per window is unknown.
- `ReportGenerator.FetchThumbnailAsync` silently falls back to a CDS URL
  when both sky services fail, leaving offline reports with broken images.
  Needs a warning design.
- "Reset to TS value" in the project status dropdown is meaningless for
  custom (non-TS) projects (it resets to Active).
- Companion report regeneration does not re-parse NINA logs (it has none).
  Only matters if it regenerates a session the rig never re-parsed.
- Upstream (not ours): Target Scheduler picks target visibility from the most
  permissive twilight across exposure plans, then may shoot a filter that is
  not yet eligible. Documented, not filed.

**Risky areas**

- **Anything touching the SQLite stack or plugin load** (section 3). CI
  passes while NINA fails to load the plugin. Smoke test in real NINA.
- **`SessionService` / `SessionCollector`**: run inside NINA on its threads,
  excluded from coverage, and every session's data passes through them.
  Data loss is the worst failure this project can produce. Never delete,
  move or overwrite the only copy of user data on a proxy signal; cleanup
  (prune, rmdir, purge) is destruction and must not race a writer.
- **`NightSummaryApi.UpdateSettings`** applies a generic JSON patch to any
  `NightSummarySettings` property, from any in-process caller (TNS). It can,
  for example, turn on `DashboardEnabled` and point `DashboardUrl` anywhere.
  Consider an allowlist.
- **The dashboard is unauthenticated** and listens on all interfaces when
  enabled. By design for LAN/tailnet use; public exposure must go through the
  read-only mirror. Only `/api/export/*` requires the Companion token.
- **The Companion updater** replaces its own binary on three OSes. Any change
  needs the E2E runbook on all three.
- **`NinaLogParser`**: field logs vary by NINA version, plugins and locale.
  Validate changes with ParseLogTool diffs on real logs.
- **Locale**: any number or date written into HTML, SVG, URLs or SQL must be
  culture-invariant.

**Tech debt**

- `DashboardServer.cs` ~4500 lines; `dashboard.js` ~11,400 lines. The planned
  ES-module split (no bundler) is past its trigger.
- `SessionDatabase` runs 60+ `MigrateAddColumn` checks every startup; a
  schema-version approach would skip them.
- `dashboard.css` has `!important` overrides and hardcoded badge colours.
- `EmailSender` uses `SmtpClient` with no timeout; MailKit deferred until it
  breaks.
- Stale files: `Dashboard/Server/DashboardServer.cs.original` (not compiled),
  `ProjectTemplate.csproj`, `packages.config`, `app.config`.
- `DashboardSender` / nightsummary-server: dormant code path with no UI.
- `RAW_THUMBNAILS_DESIGN.md` and `ALLRIGS_VIEW_HANDOFF.md` headers are out of
  date.
- `v3-dev` is obsolete (main has been v3 since v3.0.0) but `CLAUDE.md` still
  describes it.
- The two GitHub issue templates live on `main`; edit them there.
- Phase 2 capture gaps: binning assumed square; guide rate, slew rate and
  some profile fields not captured; site location not stored per session.

---

## 10. Conventions, and CLAUDE.md explained

**Branching**

- `main` = exactly what is published, tagged. Never commit unreleased work to
  it.
- `dev` = integration. Cut `feature/*` or `fix/*` from `origin/dev`
  explicitly (`git worktree add <path> -b <name> origin/dev`), never from
  whatever HEAD happens to be: a branch once forked from `main` by accident
  and nearly dragged release commits into `dev`.
- One branch per batch of wide-reaching changes, so each can be reviewed and
  merged alone.
- `nina-3.3`: receives `main` after each release, never merges back.
- `v3-dev`: obsolete.
- Before merging, check the real base: `git merge-base <branch> dev`.

**Commits and PRs**

- Conventional-commit style: `feat(dashboard): ...`, `fix(companion): ...`,
  `perf(...)`, `docs: ...`, `chore: ...`, `fix(tests): ...`. Subject says
  the user-visible effect.
- Reference issues as `(#N)` in the subject; use `Closes #N` in PR bodies.
- Update `CHANGELOG_DRAFT.md` in the same change as the fix or feature, and
  the `docs/` page when a setting or UI element changes.
- Tests ship with the change where practical (`CLAUDE.md` > Testing lists
  what is and is not testable).
- No em dashes anywhere.

**Code style**

- `.editorconfig` at the root. C# K&R-ish braces as in existing files.
- PowerShell scripts must be pure ASCII (no smart quotes or em dashes, even
  in comments).
- Options.xaml buttons: inline utility buttons use `MinWidth`, primary
  action buttons `Width="180"` (NINA's template ignores `Padding`).
- A new user-facing setting touches several places: the `NightSummarySettings`
  property, the wrapper in `NightSummaryPlugin.cs`, the settings sidecar
  object in `SessionService.cs`, `dashboard.js` (`buildSettingsPanel` and the
  form-collect block), `Options.xaml`, and `docs/settings-reference.md`.
  Grep an existing setting name to find them all.

**Security (public repo)**

- Never commit IP addresses, host names, tailnet names, the rig's Windows
  user name, SSH/SMB connection strings, API keys, tokens, passwords or real
  webhook URLs. Scripts read the host from `$env:NS_OBSERVATORY_HOST` /
  `$env:NS_OBSERVATORY_USER`; docs use placeholders.
- Enforced by `.github/workflows/secret-scan.yml` (CI) and
  `scripts/git-hooks/pre-commit` (enable with
  `git config core.hooksPath scripts/git-hooks`). The scan looks for
  infrastructure patterns, not arbitrary passwords.
- Test fixtures use obviously fake values. In July 2026 a real SMTP app
  password read from a live settings file was committed as a test string.
  If a secret leaks: scrub, rewrite history with the owner's approval, and
  have the credential rotated (a force-push is not erasure).

**CLAUDE.md, section by section**

`CLAUDE.md` was written for AI coding agents working in parallel on one Mac
and one Windows PC. What each part means for you:

- *Multi-Agent Rule / worktrees*: several agents shared one checkout, so each
  worked in its own `git worktree`. You do not need worktrees, but keep the
  rule behind it: name the base branch explicitly.
- *Security*: binding, as above.
- *Development Setup / Dev Dashboard Server*: the Windows paths, port 8183
  and `start-dev.ps1` are the owner's environment. The urlacl note may be
  stale (the server now uses raw `TcpListener`).
- *Architecture Notes*: two `SessionDatabase` log lines at startup are
  normal. WebView2 `NavigateToString` has a ~2 MB limit (use a temp file).
  SVG `fill` cannot use CSS variables.
- *Known Issues*: the HiPS2FITS URL needs `&format=jpg` or it returns FITS.
- *Open Investigations*: the Live Stack frame-count mismatch from 2026-03-30
  was later marked resolved in the owner's notes.
- *Branching Strategy*: still mentions `v3-dev` and 2.x; read it as "dev for
  everything".
- *Workflow Notes*: the token-in-remote-URL push trick is the owner's
  workaround; if you push with your own credentials, ignore it. GitHub raw
  CDN caches aggressively; use the Contents API.
- *Release Process*: section 8 here.
- *Documentation Site*: the "don't deploy until v2.10.0" text is historical;
  the site is live from `main`'s `docs/`.
- *Testing*: the ~370 test count is stale (~900 now).

---

## 11. Open decisions for the owner

1. PR #37 (#32 Astro PM): in v3.4.0 or after?
2. `fix/companion-sync-stall`: v3.4.0, v3.4.1, or hold?
3. nightsummary-server and `DashboardSender`: delete, keep dormant, or plan
   for Phase 2?
4. #34 Docker Companion: in scope?
5. Old April branches (multi-night report, min-alt, multi-curve chart,
   timelapse): finish or drop?
6. Which merged branches to delete, and whether to remove superseded
   worktrees on the owner's machines.
7. Push the three local-only branches and decide on the untracked plan docs
   (section 5).
