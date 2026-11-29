# CLAUDE.md -- Project Memory for Night Summary NINA Plugin

This file is continuously updated as new lessons, decisions, and context are learned.
It should be merged with any CLAUDE.md from other development machines.

**Read `docs/HANDOFF.md` first.** It is the maintainer handoff (2026-11-29): product
vision, architecture, the reasons behind design decisions, every unmerged branch with a
verdict, promises owed to users, the release process with its lessons, known bugs and
risky code, and what is only on the owner's machines. This file holds the standing rules;
HANDOFF.md holds the state. When a branch merges, a promise is kept, or a decision is
made, update HANDOFF.md in the same change.

---

## Project Overview

Night Summary is a plugin for NINA (Nighttime Imaging 'N' Astronomy), a Windows
astrophotography sequencing application. The plugin records imaging sessions and
generates HTML reports summarizing each night's work.

- **Language**: C# / .NET 8, targeting net8.0-windows
- **UI**: WPF with WebView2 for HTML report rendering
- **Database**: SQLite via System.Data.SQLite
- **Minimum NINA version**: 3.2.0.9001
- **Plugin location on target machine**: `%LOCALAPPDATA%\NINA\Plugins\3.0.0\Night Summary\` (folder is named `3.0.0` regardless of NINA version)
- **Database location**: `%LOCALAPPDATA%\NINA\NightSummary\nightsummary.sqlite`

## Multi-Agent Rule

**Always assume other agents are working on this repo in parallel.** Before doing
any work, create a git worktree and work exclusively inside it. Never use the main
checkout directly — another agent may be using it.

**`-b <branch-name>` alone bases the new branch on whatever HEAD the invoking
checkout happens to be on — not necessarily `dev`.** If the main checkout was left
on `main` (e.g. right after a release), a worktree created this way silently forks
from `main` instead, and its branch looks fine in isolation but drags release-only
commits along when later merged into `dev` (bit us 2026-08-03: a bug-fix branch was
cut from `main`'s post-release tip, and merging it into `dev` would have pulled in
unrelated docs/manifest state — caught only because the merge diffstat looked wrong
before pushing). Always name the base branch explicitly instead of relying on
ambient HEAD:

```bash
# At the start of every session — name the base branch explicitly, don't rely on
# whatever the main checkout happens to be on:
git fetch origin
git worktree add .claude/worktrees/<name> -b <branch-name> origin/dev   # or origin/v3-dev for v3 work
cd .claude/worktrees/<name>
```

- The **primary checkout stays on `dev`**. Never `git checkout nina-3.3` (or `main`) in this folder; a leftover checkout is how the workspace spent months sitting on a stale NINA 3.3 port that we only ever merge into. `nina-3.3` lives at `.claude/worktrees/nina-3.3`.
- Each agent gets its own worktree with its own branch
- Two worktrees cannot share the same branch — create a feature branch if needed
- Commit frequently so work is never lost to branch switches
- Before merging a branch back, verify its actual base with
  `git merge-base <branch> dev` and confirm that commit is genuinely on `dev`'s
  history (`git merge-base --is-ancestor <that-commit> dev`) — don't assume the
  branch was cut from where it was supposed to be.
- When done, merge your branch back and clean up: `git worktree remove <path>`

## Security: keep infrastructure and secrets out of this repo

This repository is **public**. Never commit machine-specific or sensitive values:

- **Infrastructure**: Tailscale/LAN IP addresses, the observatory's Windows username,
  tailnet MagicDNS names, SMB/UNC paths that embed a host, SSH connection strings.
- **Secrets**: API keys, tokens, passwords, private keys, real Discord/Slack webhook URLs.

Where these belong instead:
- The real observatory host / username / connection details live **only** in the
  developer's user-level `~/.claude/CLAUDE.md` (never committed).
- Deploy scripts read the host (and user) from `$env:NS_OBSERVATORY_HOST` /
  `$env:NS_OBSERVATORY_USER`. Use placeholders (`<observatory-host>`, `<user>`,
  `<your-tailscale-ip>`) in any committed file.

This applies to merges from other machines too: if another dev box's CLAUDE.md
carries real values, strip them before committing here.

Two guardrails enforce this (so a future edit can't silently re-leak):
- `.github/workflows/secret-scan.yml` fails CI if a forbidden pattern reappears.
- `scripts/git-hooks/pre-commit` blocks the commit locally. Enable once per clone:
  `git config core.hooksPath scripts/git-hooks`.

## Development Setup

- Primary: built and tested on Windows with `dotnet build NINA.Plugin.NightSummary.sln -c Release`
- Secondary: code edited on Mac via VS Code, deployed to remote Windows machine
- Deploy scripts in `scripts/` — `dev-v3-deploy.ps1` (local Windows), `deploy.ps1` / `deploy-remote.ps1` (remote)
- Git is used for source control; GitHub CLI (`gh`) is authenticated for push

## Dev Dashboard Server

**Always start via the script — never run the exe directly:**

```powershell
.\scripts\start-dev.ps1           # normal launch (hot-reload JS/CSS, no rebuild)
.\scripts\start-dev.ps1 -Rebuild  # rebuild C# server first (only needed when tools/dev-dashboard-cs changes)
```

Key facts every agent must know:
- **Port: 8183** (urlacl reservation exists only for 8183 — default 8182 will fail with Access Denied)
- **Host: `+`** (all interfaces — required for Tailscale/iPad access; default `localhost` is loopback only)
- **DB: `~/Documents/ns-snapshot/nightsummary.sqlite`** (dev snapshot, not the production NINA DB)
- **URL: `http://<your-tailscale-ip>:8183/`** (Tailscale IP, used to test from iPad)
- **Hot reload**: JS/CSS in `NINA.Plugin.NightSummary.Dashboard/Web/` is served live from source — edit and refresh, no rebuild
- **Worktree-aware**: the script derives `--web` from `$PSScriptRoot`, so running it from any worktree's `scripts/` always serves that worktree's files
- **Stale instance**: the script kills any existing instance automatically

## Architecture Notes

- `SessionDatabase.cs` handles all SQLite access and the legacy migration logic
- `SessionService` and `NightSummaryPlugin` each create their own `SessionDatabase`
  instance -- this is intentional (two log lines on startup is expected behavior)
- WebView2 is used for the preview window -- `NavigateToString` has a ~2MB limit;
  use a temp file + `Navigate()` for large reports
- SVG `fill` attributes do not resolve CSS variables like `var(--text)` -- use
  explicit color variables instead
- `v3-dev` adds a local HTTP dashboard server (`Server/DashboardServer.cs`) with
  embedded web assets (`Server/Web/`) -- this is a long-term feature not yet on `dev`

## Migration System (v2.8.1)

Migration runs once when the new DB path does not exist. It:
1. Scans all version folders under `%LOCALAPPDATA%\NINA\Plugins\` for legacy DBs
2. Selects the most recently modified valid (non-corrupt) DB as primary
3. Copies it atomically via a temp file
4. Merges sessions from other legacy DBs (deduplication by SessionId)
5. Uses a `.merge_state` file to enable resume if interrupted
6. Keeps a `.pre_merge_backup` as a safety net for one version cycle

See `scripts/TEST-MIGRATION-NOTES.md` for hard-won lessons from testing this.

## Known Issues / Decisions

- The `var(--text)` SVG fill bug: light mode SVG labels may render incorrectly.
  Fixed in v2.8.1 by using explicit color variables in SVG fill attributes.
- Two `SessionDatabase` constructor log lines on startup is normal -- not a bug.
- **CDS HiPS2FITS API returns FITS by default, not JPEG**: the URL must include
  `&format=jpg` to get a browser-renderable image. Without it, the API returns
  a binary FITS file which passes the `> 500 bytes` check but browsers cannot
  render it as an image -- thumbnails silently disappear. Fixed after v2.8.1.

## Open Investigations

- **Live Stack frame count mismatch (reported 2026-03-30)**: User observed a live stack
  subtitle showing "H - 10 frames - 50m" but the session table showed 5 frames (which
  matches 5×600s = 50m). Investigated the 2026-03-30 log — Live Stack broadcasts showed
  correct per-filter counts (H: 1→2→3→4→5 for Seagull Nebula). No `livestack.json` was
  saved for that session (predates master-saving feature). Could not reproduce from logs.
  **Action**: validate live stack frame counts against the table in future sessions now
  that `livestack.json` is persisted. Compare `stackCount` in the JSON against the actual
  image count per filter in the DB.

## Branching Strategy

```
main       ← always matches the latest published release, tagged (v2.9.0, v2.10.0 etc.)
dev        ← integration branch for 2.x fixes and small features
v3-dev     ← long-lived branch for v3.0.0 features (dashboard server, etc.)
feature/*  ← short-lived branches cut from dev or v3-dev
nina-3.3   ← long-running NINA 3.3 port, periodically synced from dev
```

**Day-to-day workflow:**
- Small fixes and 2.x features → cut from `dev`, merge back to `dev`
- Big v3 features → work directly on `v3-dev` or cut a feature branch from `v3-dev`
- For trivial one-line fixes, committing directly to `dev` is fine

1. Cut a feature branch: `git checkout dev && git checkout -b feature/my-feature`
   (or `git checkout v3-dev && git checkout -b feature/my-v3-feature` for v3 work)
2. Do the work, commit freely on the feature branch
3. Merge back: `git checkout dev && git merge feature/my-feature` (or `v3-dev`)
4. Delete the feature branch: `git branch -d feature/my-feature`

**Releasing 2.x:**
1. Run `dotnet test NINA.Plugin.NightSummary.Tests` on Windows — must be 0 failures
2. Merge `dev` → `main`: `git checkout main && git merge dev`
3. Tag the release: `git tag v2.X.Y`
4. Follow the full release process below

**Releasing v3.0.0:**
1. Merge `dev` into `v3-dev` first to pick up any 2.x fixes: `git checkout v3-dev && git merge dev`
2. Run tests, strip dev markers, build, then merge `v3-dev` → `main`
3. Tag: `git tag v3.0.0`

**Keeping v3-dev current with 2.x fixes:**
- Periodically: `git checkout v3-dev && git merge dev`
- Do this before starting any v3 feature work to avoid drift

**Keeping nina-3.3 in sync:**
- Work in the dedicated worktree, never the primary checkout:
  `cd .claude/worktrees/nina-3.3 && git merge origin/main && git push origin nina-3.3`
- Periodically (every few sessions or before a release). No conflicts expected; only difference is 3 lines in the .csproj.

**Note:** `main` should always reflect exactly what's published. Never commit unreleased
work directly to `main`.

## Workflow Notes

- Always push from Mac using `gh auth` credentials (token needs `repo` scope)
- The remote URL must temporarily embed the token for push:
  `git remote set-url origin "https://$(gh auth token)@github.com/..."` then restore
- **CAUTION**: after restoring the clean URL, verify `.git/config` has a non-empty URL.
  If the restore command fails (e.g., gh can't detect the remote), the URL will be blank.
  Repo URL: `https://github.com/vorticose/nina.plugin.nightsummary.git`
- **Quick deploy from Mac**: mount the observatory's `Night Summary` SMB share over
  Tailscale, copy the DLL, unmount. Host/user live in your private (uncommitted) notes:
  ```
  mkdir -p /tmp/nina-deploy && mount_smbfs "//<user>:@<observatory-host>/Night%20Summary" /tmp/nina-deploy
  cp NINA.Plugin.NightSummary/bin/Release/net8.0-windows/NINA.Plugin.NightSummary.dll /tmp/nina-deploy/
  diskutil unmount /tmp/nina-deploy
  ```
- **SSH/SMB access to the observatory PC** (set up 2026-04-24): the Windows rig is reachable
  over a private Tailscale tailnet — key-only OpenSSH scoped to the Tailscale interface, plus
  an SMB share. Used for DB snapshots, log tailing, and ad-hoc remote PowerShell. The host,
  username, and exact connection strings live in the developer's private (uncommitted) notes;
  deploy scripts read the host from the `NS_OBSERVATORY_HOST` env var. SCP needs `-O` legacy
  mode and forward slashes in remote paths. Guardrail: never kill/start NINA, deploy DLLs, or
  mutate remote state without explicit per-action OK — NINA may be imaging.
- GitHub raw CDN caches aggressively -- use the Contents API for reliable downloads:
  `Invoke-RestMethod "https://api.github.com/repos/.../contents/..."`
- PowerShell scripts must be pure ASCII -- no em dashes, box-drawing chars, or
  smart quotes, even in comments

## Release Process

### Changelog rule: stable-to-stable deltas only

When writing the changelog section for a new stable release, only include changes visible
to users upgrading from the previous stable version. Specifically:

- **Do not list bug fixes that only existed in beta builds.** Users upgrading from the
  previous stable never experienced them. Entries like "Fixed new settings defaulting to off
  for upgraders" are confusing noise to stable users.
- **Do not list iterative improvements to features that are brand-new in this release.**
  If a feature ships for the first time in this release, fold its capabilities into the
  feature bullet instead of listing them separately as improvements. Example: don't list
  "Overhead analysis now excludes roof-closed periods" as an improvement when the overhead
  analysis feature itself is new in this release.
- **Do expand feature bullets to describe their full day-one capabilities,** even if parts
  were added during the beta cycle.
- **Beta-only release notes** can live in the GitHub release description for the beta tags
  if you want to preserve them.

The audience for CHANGELOG.md is users upgrading from the previous stable version. Write
it as if you went directly from the previous stable release to this one without a beta cycle.

### Companion / plugin desync check (required before tag)

Companion in-app update goes live when the GitHub release exists (`releases/latest`).
NINA Plugin Manager updates when the isbeorn catalog PR merges, often days later.
Mixed versions are the normal gap, not an accident. Classify every user-facing change
in this release before merge/tag:

1. **Plugin-only** (session recovery, report HTML, Options): catalog lag is fine.
2. **Companion-only on data the previous plugin already sends** (All-rigs on existing
   `?rig=` APIs): GitHub release can precede the catalog PR.
3. **Companion UI that needs a new plugin field, file, or API**: **Degrade**
   (default). Hide or disable until `primaryVersion` is new enough; confirm an
   old plugin does not 500. Mixed versions look incomplete, not broken.

Also check the reverse: the new plugin must still serve the previous companion (no
removed or renamed endpoints; new sqlite columns nullable or defaulted).

v3.3.1 example: Auto-recovered needed plugin-written `AutoFinalized`. A 3.3.1 companion
on a 3.3.0 rig listed the session but showed no badge. That is acceptable degrade. A
required field with no default would not have been.

#### If degrade is not enough (coupled release)

Do not "hold the GitHub release until the catalog PR merges." The catalog
Installer URL is that GitHub zip, so some GitHub object has to exist first.
Companion update checks `releases/latest`, which **ignores prereleases and
drafts**. Plugin Manager uses the explicit zip URL. Split those channels:

1. **Ship GitHub as a prerelease** (preferred). Create `vX.Y.Z` as a prerelease
   with the plugin zip and companion binaries. Catalog PR points at that zip
   URL. Companion users keep seeing the previous `/releases/latest`. After the
   catalog PR merges, convert the release to latest (uncheck prerelease). Discord:
   update the plugin first, then companion.
2. **Do not** publish a normal latest with only the plugin zip. `UpdateChecker`
   sets `updateAvailable` from the tag, not from whether a companion asset
   exists. The banner still nags ("Re-run your installer to update") even when
   `canSelfUpdate` is false.
3. **Already shipped and mixed-broken:** hotfix companion that degrades (item 3
   above) and ship it as a patch. Discord: update Plugin Manager before (or
   immediately after) the companion prompt. Do not yank `/releases/latest`; old
   companions would then have no update path.

A companion-only follow-up tag after catalog is live is a fallback if the new
companion (not the plugin) is what is unsafe. Do not rely on Discord timing
alone.

### Release steps

To publish a new version:

1. **Run tests** (on Windows machine): `dotnet test NINA.Plugin.NightSummary.Tests` — must be 0 failures before release
2. **Clean up dev markers** in `AssemblyInfo.cs`:
   - Remove `*** DEV BUILD ***` from `AssemblyDescription`
   - Remove `[assembly: AssemblyInformationalVersion("X.Y.Z-dev")]` line
3. **Finalize CHANGELOG_DRAFT.md** following the stable-to-stable rule above, then copy the
   new version's section over the previous version's section in `CHANGELOG.md` on main.
4. **Merge and tag** (desync check above must be done first): `git checkout main && git merge dev --no-ff && git tag vX.Y.Z && git push origin main vX.Y.Z`
5. **Build**: `dotnet build NINA.Plugin.NightSummary.sln -c Release`
6. **Package**: `cd NINA.Plugin.NightSummary/bin/Release/net8.0-windows && zip -r /tmp/NINA.Plugin.NightSummary.zip . --exclude "*.pdb" --exclude "*.xml"`
   - On Windows when `zip`/`7z` aren't on PATH: use PowerShell `robocopy <src> <stage> /E /XF *.pdb *.xml` + `Compress-Archive -Path "<stage>\*" -DestinationPath <dest>` (staging dir preserves folder structure).
7. **Checksum**: `shasum -a 256 /tmp/NINA.Plugin.NightSummary.zip | awk '{print toupper($1)}'` (or `Get-FileHash -Algorithm SHA256` on Windows)
8. **GitHub Release**: `gh release create vX.Y.Z <zip> --title "vX.Y.Z" --notes "<changelog body>"`
9. **Update our repo**: update `manifest.json` and `repository.json` (Version block, Installer URL, Checksum, and LongDescription if features changed), commit, push main
10. **Update manifest fork**: in `~/nina.plugin.manifests`, `git checkout main && git fetch upstream && git merge upstream/main --no-ff && git push origin main`, then `git checkout -b night-summary-vX.Y.Z`, update `manifests/n/Night Summary/3.0.0/manifest.json`
11. **Validate**: `cd ~/nina.plugin.manifests && npm install && node gather.js` — must show 0 failed
12. **Submit PR**: to `isbeorn/nina.plugin.manifests` from `vorticose:night-summary-vX.Y.Z`
13. **Discord announcement**: post to NINA community server once PR merges (catalog is live). See format template below.
14. **Post-release**: merge `main` into `nina-3.3` from the worktree (`cd .claude/worktrees/nina-3.3 && git merge origin/main --no-ff && git push origin nina-3.3`). Do not `git checkout nina-3.3` in the primary folder. Then update memory: mark release LIVE in `project_v2_XX_progress.md` and the `MEMORY.md` index line.

### Discord announcement format

Plain-text code block (not rendered) so mobile copy-paste preserves markdown syntax. Must fit under 2000 chars. Structure:

```
## Night Summary vX.Y.Z — <tagline: comma-separated top features>

**New Features**
- **<Feature name>** — <one-line description>
...

**Improvements**
- <plain bullet>
...

**Bug Fixes**
- <plain bullet>
...

https://github.com/vorticose/nina.plugin.nightsummary/releases/tag/vX.Y.Z
```

- Features: bold-prefix + em-dash + description. Pick 2-4 most user-visible.
- Improvements/Bug Fixes: plain bullets, no bold-prefix.
- Trailing URL auto-embeds GitHub release card.
- Discord supports markdown (`##`, `**bold**`, `-`) since 2023.
- When drafting via Claude Code, wrap the final message in a triple-backtick code block so mobile remote-control copy-paste captures the raw markdown characters.

### Manifest fields to keep correct
- `Author`: must be `"Evan Pegors @sleepypuppy15"` (easy to lose the @sleepypuppy15)
- `MinimumApplicationVersion`: `3.2.0.9001` (not 3.0.0.2017)
- Fork path: `~/nina.plugin.manifests` → `manifests/n/Night Summary/3.0.0/manifest.json`
- Always sync fork with upstream before editing — the fork can fall behind and cause merge conflicts

### PR template for isbeorn/nina.plugin.manifests
```
## Summary
* Update Night Summary to vX.Y.Z
* [one line describing what's new]

## Changes
* Version: X.Y.Z-1 → X.Y.Z
* Updated download URL and SHA256 checksum
* No changes to MinimumApplicationVersion or other manifest fields

## Validation
* validate-latest-manifest.js passes (schema valid, checksum verified)
```

## NINA 3.3 Branch (`nina-3.3`)

A separate branch exists for NINA 3.3 compatibility. NINA 3.3 is still in nightly builds
and a stable release is expected several months away (as of March 2026).

### What's different on `nina-3.3`
- `TargetFramework`: `net10.0-windows` (was `net8.0`)
- `NINA.Plugin`: `3.3.0.1017-nightly` (was `3.2.0.9001`)
- `Microsoft.Web.WebView2`: `1.0.3650.58` (was `1.0.3296.44`, required by NINA 3.3)
- No API changes were needed — the port compiled clean with 0 errors

### Keeping branches in sync
The primary checkout stays on `dev`. `nina-3.3` is a dedicated worktree at
`.claude/worktrees/nina-3.3` so a sync cannot leave this folder on the port branch.

Periodically merge `main` into `nina-3.3` (every few sessions or before a release):
```bash
cd .claude/worktrees/nina-3.3
git fetch origin
git merge origin/main
git push origin nina-3.3
```
Merges will always be clean since the only difference is 3 lines in the `.csproj`.
**Important**: always merge `main` → `nina-3.3`, NEVER `nina-3.3` → `main`. Merging
the wrong direction will pull the net10.0 csproj changes into main and break the 3.2 build.

### When NINA 3.3 goes stable
1. Test the `nina-3.3` DLL against a stable NINA 3.3 install
2. Bump version in `manifest.json` + `repository.json`
3. Set `MinimumApplicationVersion` to the stable 3.3 build number
4. Create GitHub Release from the `nina-3.3` branch
5. Add `manifests/n/Night Summary/3.3.0/manifest.json` to the manifests fork
6. Submit PR to `isbeorn/nina.plugin.manifests` — both 3.2 and 3.3 manifests coexist,
   NINA's plugin manager shows each version only to users on the matching NINA version

### Pressure units note
NINA 3.3 changed atmospheric pressure from MSL (sea level) to QFE (local,
elevation-adjusted). No code change needed but worth mentioning in the 3.3 release notes.

## Documentation Site

The documentation site lives in the `docs/` folder on the `feature/docs-site` branch
(cut from `dev`). It uses Jekyll with the just-the-docs theme and a custom Night Summary
color scheme.

**Standing rule: keep docs current with every change.** Whenever a feature is added,
a setting is changed, a UI element is renamed, or behavior is modified, update the
corresponding docs page in the same commit (or the next one). If the docs branch has
diverged and a direct update isn't practical, add a `<!-- TODO: Update — [description] -->`
comment in the relevant docs file, or note it in CHANGELOG_DRAFT.md so it's caught
before release.

**What triggers a docs update:**
- New feature or setting → add to settings-reference.md and the relevant feature page
- Renamed UI element or section → update all references across docs
- Changed default value → update settings-reference.md
- New delivery channel or integration → add a new page or update existing
- New overhead category or metric → update overhead-breakdown.md or metric-charts.md

**Don't deploy until v2.10.0 wide release.** The docs cover beta features not yet in
the stable release. When v2.10.0 ships:
1. Merge `feature/docs-site` → `dev` → `main`
2. Enable GitHub Pages on the repo (source: `docs/` folder on `main`)
3. Site will be live at `https://vorticose.github.io/nina.plugin.nightsummary/`

**To preview locally:**
```bash
cd docs && bundle install && bundle exec jekyll serve
# → http://localhost:4000/nina.plugin.nightsummary/
```

**Worktree:** There's a worktree at `.claude/worktrees/docs-preview` checked out to
`feature/docs-site`. Use that worktree for docs work to avoid branch conflicts.

## Settings: keep three places in sync

Adding or renaming a user-facing plugin setting touches **three** files. Skip any one and the dashboard silently disagrees with what the report was actually generated with (see the marker-checkboxes-out-of-sync bug, 2026-04-26).

1. **Property** — `NINA.Plugin.NightSummary/NightSummaryPlugin.cs` (settings property + initialization) and the backing `NightSummarySettings`.
2. **Sidecar write** — `NINA.Plugin.NightSummary/Session/SessionService.cs` ~L568 anonymous object that gets serialized to `{sessionId}.settings.json`. **Every setting the dashboard reads or writes must be in this object.** Missing fields → checkbox shows defaulted state, not what the report actually used.
3. **Dashboard** — `NINA.Plugin.NightSummary.Dashboard/Web/dashboard.js`:
   - `buildSettingsPanel()` (~L5359) reads it
   - the form-collect block (~L5535) writes it back

Also update `Options.xaml` for the WPF label, and `DashboardServer.cs` if there's a typed read/augment path.

When in doubt, grep the existing setting name across the repo — every hit is a place the new setting probably needs to land too.

## UI Standards (Options.xaml)

- **Inline utility buttons** (Browse, + Add Chart, ✕ Remove, etc.): use `MinWidth` to ensure horizontal breathing room — NINA's ControlTemplate ignores `Padding`. No fixed Width.
- **Primary action buttons** (Preview Report, Send Report, Send Test *): use `Width="180"` — no explicit padding
- Apply these standards to any new buttons added in future

## Testing

### Standing rule: tests ship with every feature
For every feature or bug fix implemented, **immediately evaluate whether unit tests
are practical and write them in the same commit or the next one**. Don't defer tests
to a separate "coverage push" session — keep coverage growing continuously.

**What's testable (always write tests):**
- Pure logic: FilterHelper, YieldCalculator, ChartGenerator, AltitudeCalculator
- Report HTML output: any new section, setting branch, or conditional in ReportGenerator
- Database CRUD: new columns, new query methods in SessionDatabase
- Discord/Email payload construction (DiscordSender.BuildReportPayload is internal)

**What's not testable without live NINA (skip gracefully):**
- Session/SessionService, SessionCollector, SessionEventCollector (NINA mediators)
- EmailSender.SendAsync, PushoverSender.SendAsync (network I/O)
- WPF code-behind (Options.xaml.cs, PreviewWindow.xaml.cs)

**Per-feature guidance:**
- New chart metric → add InlineData entry to ChartGeneratorTests Theory
- New DB column → add round-trip assertion to SessionDatabaseTests
- New report section or toggle → add presence/absence test to the relevant ReportGenerator*Tests file
- New filter/classification logic → add to FilterHelperTests
- New ReportGenerator HTML string → grep production code first to confirm exact string before asserting

### Coverage baseline
- Current: ~370 tests across 21 test files (CI threshold 60% line coverage)
- Includes replay integration tests using recorded real-world session data
- Session/* integration classes excluded from scope (require live NINA)
- Raise the CI threshold in `.github/workflows/ci.yml` as coverage grows

### Running tests
- `dotnet test NINA.Plugin.NightSummary.Tests` — must run on Windows (net8.0-windows)
- Tests compile on Mac but require Windows to execute
- **Before writing any HTML content assertion, grep production code first** to confirm
  the exact string/class/attribute exists. Never assert on a string you haven't verified.

### Migration tests
- `scripts/test-migration.ps1` (Windows machine)
- See `scripts/TEST-MIGRATION-NOTES.md` for prerequisites
- All 19 migration scenarios pass as of v2.8.1
- After running, `NightSummary` is left as a directory junction — normal, NINA works through it
