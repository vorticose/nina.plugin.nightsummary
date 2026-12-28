# Night Summary — Changelog


## v3.4.0

### New Features

- **Date range for session totals**: the Sessions page's From/To filter now also sets the totals strip (sessions, targets, images, integration) and the Session Activity chart, so you can look at one month or one year on its own. A new Range menu has quick picks (last 30 days, this month, last month, this year, last year), and Show all clears it (#33).
- **Switch Sensors**: sensor gauges on a NINA Switch device (powerbox temperature, humidity and so on) are now recorded with every frame and shown in the dashboard's frame detail panel. A gauge can stand in for ambient temperature or humidity when no weather source reports them, so those charts work with powerbox probes. Dew point is worked out from the two (#35).

### Improvements

- Faster dashboard over Tailscale and on phones: pages and data are compressed (the dashboard page drops from about 800 KB to 200 KB), and an unchanged dashboard or report is no longer downloaded again. Re-opening the dashboard or a report you have already viewed is now near-instant.
- Sessions page loads quickly even with a long history. The list no longer reads every report HTML file just to fill the moon cell and image stats.
- Editing projects on the Targets tab (assigning targets, creating a mosaic, changing a TS status or link) updates the page in place instead of reloading it, so you keep your scroll position. A newly created mosaic is scrolled into view.
- Sessions page shows up in under a second on a phone or tablet: cards on screen load first and the rest load as you scroll. Target thumbnails are cached by the browser instead of being downloaded again on every visit.
- Companion: a background sync that brought nothing new no longer reloads the Sessions or Stats page, and a sync that did bring new data updates the page without blanking it or losing your scroll position.
- Smoother scrolling on iPad and phones: the header no longer re-blurs the page scrolling underneath it on touch screens.
- Faster dashboard over long distances: the browser now reuses its connections instead of opening a new one for every request. Far from the rig, most pages load in about half the time.
- Companion: a sync no longer downloads databases that have not changed, which cuts a routine sync from tens of MB to under 1 MB.

### Bug Fixes

- **Important if you store thumbnails in your own folder:** with Capture Thumbnails on, a custom storage folder and automatic clean-up (by days or by size), starting NINA could delete other folders inside that storage folder, including image files. Night Summary now deletes only the thumbnail files of its own sessions.
- Fixed Regenerate, Preview and Resend showing another night's Live Stack images, and Regenerate then saving those over the right ones. Live Stack images are now matched to their session, and the originals are never overwritten. A night that already shows the wrong images is repaired when you regenerate it, if its saved report folder still exists. Resend also no longer saves over a report that is already there.
- Fixed two reports regenerating at the same time permanently changing your report settings. They now run one after the other.
- Companion: if the imaging PC no longer has sessions that the Companion has, for example after a reinstall, the Companion now keeps a copy of them in its data folder before syncing. Before, the next syncs erased them. Reports and Live Stack images that only the imaging PC lost also stay on the Companion.
- Fixed the Overhead Analysis missing everything after midnight on the last night of a month. NINA goes on in a new log file on the 1st, and only the first file was read. Regenerate such a night to repair it, as long as its NINA logs still exist (NINA keeps them for about 90 days).
- Sessions that never reached End Session (NINA closed or crashed) now get their overhead data too, at the next NINA start. Their end time is now the end of the last frame, not a roof event hours or a day later.
- Fixed a second Start Session during the night (a sequence stopped and started again) closing the first part without a report and recording every later autofocus and meridian flip twice. The first part now gets its own report when it has frames.
- "Report delivered successfully" is now shown only when every channel worked. If email, Discord or Pushover fails, the message says which one, and so do Resend and Send Test Report. An email server that stops answering no longer holds everything up.
- Frames that Target Scheduler rejects after the session ended are now marked rejected in Night Summary as well, so totals can go down. A verdict is matched by file name: with short exposures it could land on a neighboring frame. Frames you rejected by hand in NINA stay rejected.
- Dates and times now always show the telescope's own clock, in the dashboard and in reports, wherever the computer or phone you look with is. A Companion in another time zone used to show its own clock, could put a night on the wrong date, and lost most of the overhead when it regenerated a report.
- Yield no longer reads too high. The last exposure was counted, but not the time it took. The typical change is about 2 points.
- Session History in a regenerated report lists only nights before that session.
- Fixed Live Stack images missing for targets whose name contains characters that are not allowed in file names, such as IC 59/63.
- If recording cannot start, NINA now shows an error instead of only writing a log line.
- Security: web pages from other sites can no longer change anything on the dashboard through your browser.
- Fixed the Overhead Analysis section going missing when a second NINA instance was open on the same PC when the session started. Night Summary read the other instance's log instead of its own. Regenerate an affected night to restore it, as long as that night's NINA log still exists (#30).
- Fixed the same missing section when another plugin keeps its own log files in NINA's Logs folder (for example a remote-copy plugin's robocopy logs). Night Summary now reads only NINA's own log files (#30).
- The "Overhead analysis unavailable" notice now points at NINA's log level only when the log really has no Info entries for the session.
- Fixed Yield and Imaging Overhead Analysis missing most of a night run by the Astro PM plugin (TargetInstructionSet sessions). The parser now attributes Astro PM lights, dithers, centering, guiding and filter changes. Adapted from a patch by flamidey (#32).
- Fixed the dashboard ignoring status changes on projects created in the dashboard (custom projects). The project kept showing Active on its target cards and project header whatever status you picked (#31).
- Fixed the Sessions page date filter finding nothing for dates older than the first 25 sessions in the list.
- Dashboard: pages no longer overwrite each other when you switch quickly or the connection is slow. Clicking a night in All rigs opens its report properly, and regenerating one night no longer changes the page of another.
- Dashboard: equipment names with an inch mark, such as 11" EdgeHD, are no longer cut short when you regenerate a report.
- Dashboard: nights in the activity calendar are on the right weekday again after a clock change.
- Dashboard: closing the frame viewer with the browser's Back button no longer leaves the page unable to scroll, Unhide all no longer empties the top of the Sessions page, and several smaller fixes.
- Companion: pairing again or adding a rig keeps your saved sync settings, and Sync Now in All rigs syncs every rig.
- Fixed the Session Activity chart on phones: after expanding it, swiping dragged the whole page sideways instead of scrolling the chart.
- When Live Stack was installed but sent no stacks during the session, the warning no longer says the plugin may not be installed.
- Fixed the Options page ignoring NINA's color scheme in places: dropdown lists highlighted in Windows blue, and help text, links, button labels and status messages were hard or impossible to read in some schemes.
- Fixed Companion syncs briefly freezing NINA's equipment on PCs with a large Target Scheduler database. Every sync copied that whole database to disk, thumbnails included, before sending a small part of it; in the worst case the camera timed out during a session. The thumbnails are now left out from the start, and two syncs no longer copy at the same time.
- Fixed the Companion hanging a sync forever if the rig dropped off the network mid-download. A transfer that delivers no data for two minutes is now abandoned and retried on the next scheduled sync.

## v3.3.3

### Bug Fixes

- Fixed NINA's memory growing by hundreds of MB for every flat, dark or bias frame taken during a session with Capture Thumbnails on. The memory was only released at End Session (#29).

## v3.3.2

### New Features

- **Custom mosaic projects**: group panel targets into a mosaic without Target Scheduler. Select two or more cards on the Stats Targets tab and choose Create mosaic, or tick Mosaic in Manage Projects. The card matches a TS mosaic (sky thumbnail with FOV overlays, combined totals) minus progress bars.

### Improvements

- Optimized report, dashboard, and plugin download size.
- Companion update banner rechecks every few hours and when you return to the tab, and failed checks retry within minutes. Settings has a Check for updates button.
- Mosaic FOV overlays fall back to the rotator angle, then sibling panels, instead of drawing unrotated when a panel has no recorded position angle.

### Bug Fixes

- Fixed imaging windows in timelines and charts being drawn one exposure early, which could overlap the previous target. Applies to new reports; regenerate to update older nights.
- Fixed the Sessions list chart showing only the first imaging window for a target imaged in more than one stretch during a night.
- Fixed mosaic thumbnails showing an out-of-date sky survey for up to a day after the mosaic's panels changed, misplacing the FOV boxes.
- Fixed the project detail panel on a multi-rig companion showing the default rig's mosaic survey.


## v3.3.1

### New Features

- **All rigs view (companion)** — when more than one rig is paired, the picker can show one rig, a subset, or all of them. The Sessions tab merges the selection: solo nights look as they always have, overlapping nights stack full cards under that date, and each rig's latest night is pinned at the top even if those dates differ. Combined totals and the activity chart follow the selection.

### Bug Fixes

- Fixed Projects-view thumbnails getting stuck on a placeholder if opened right after a session ends, before its report finished generating. Resend now also refreshes cached thumbnail, altitude, and live-stack data, same as Regenerate.
- Fixed sessions that crashed before the End instruction staying hidden from the dashboard. Next NINA start recovers them with an estimated end time (marked Auto-recovered, no report auto-sent).
- Fixed report footer always showing Night Summary v1.0.0 instead of the real plugin version.


## v3.3.0

### New Features

- **Multi-rig companion** — one companion can now sync and serve multiple NINA rigs from a single dashboard, with a rig switcher once a second rig is paired. Existing single-rig setups migrate automatically.
- **Companion in-app updates** — the companion checks for new releases and updates itself in place with one click, checksum-verified. Never touches your pairing or synced data.
- **Touch 'N' Stars integration** — added backend support (a stable API and local endpoints) for the Touch 'N' Stars app to show real Night Summary reports as a delivery channel. Integration will go live with a future Touch 'N' Stars release.

### Security

- Secrets in `settings.json` (SMTP password, Discord webhook, Pushover tokens) are now encrypted at rest via Windows DPAPI. Upgrades automatically on first launch.

### Improvements

- Overhead notice (#27) now also covers a missing NINA log file, not just a log level set below Info.
- Deleting a session now also removes its report, livestack masters, and thumbnails instead of leaving them orphaned.

### Bug Fixes

- Fixed Overhead Analysis going blank on infinite-loop sequences after NINA's log file rotates.
- Fixed missing thumbnails in the Projects view for sessions whose report used a fallback image source.
- Fixed a rare crash-timing bug that could reset all settings, including your Discord webhook, back to defaults.
- Companion config problems are now logged instead of failing silently.


## v3.2.1

### Improvements

- **Session History totals** — each target's Session History now opens with a totals band: lifetime integration (with this session's share), weighted average HFR / FWHM / guiding RMS, and per-filter chips that sum to the total.
- **Overhead notice** — when no timing events can be parsed from the NINA log (log level below Info), the Overhead Analysis section now shows a notice explaining how to fix it instead of silently disappearing. (#27)

### Bug Fixes

- Target Scheduler name matching is now whitespace-tolerant: targets with a stray space in their TS name showed a false "target not found" warning and were missing their progress bars.


## v3.2.0

### New Features

- **Night Summary Companion** — a standalone dashboard app for Mac, Windows, and Linux that syncs a copy of your sessions from the NINA machine and serves the full dashboard on its own. One-way sync; it never writes back to the rig. Enables access to the dashboard features without needing your NINA machine to be running.
  - **Per-companion pairing** — generate a token in NINA (Options → Local Dashboard → Companion Pairing) and paste it into the companion's setup wizard. Each companion gets its own revocable token.
  - **One-click install per OS** — Windows `.exe`, macOS `.app`, Linux `curl | sh` / `.deb` / AppImage / tarball; optional Start at login.
  - **Instant, self-updating dashboard** — opens immediately on synced data and refreshes itself as new sessions arrive.
- **Read-Only Mirror** — Enable to create a second dashboard on a separate port that blocks all writes, for safe public exposure behind a reverse proxy or Tailscale Funnel. Options → Local Dashboard → Read-Only Mirror.

### Bug Fixes

- Fixed an issue where raw thumbnails could include NINA's star/HFR annotation overlay.
- Target Scheduler: Pending frames no longer show as "Manual Rejected" or drop from integration totals.
- Target Scheduler: verdicts reached after a session ends now appear next time you open the session.
- Targets imaged in multiple windows per session render each window separately.
- Report view iframe renders properly on browsers without `dvh` (Firefox < 101, older Safari/WebViews).
- Frames-gallery Back button fixed; long lightbox values truncate on mobile instead of overflowing.
- Overhead Analysis: fixed a phantom multi-hour "Wait" and the "Overhead Accounted %" pegging at 100%.
- Locale/time zones: comma-decimal regions render correctly; timestamps keep their time zone (fixes charts/date grouping east of GMT).


## v3.1.0

**New features**
- Raw image thumbnails (opt-in) — Night Summary can now save a small JPEG of every LIGHT frame as it's captured and browse them in a new dashboard gallery, accessed via the Frames pill in the session report toolbar. Click any thumb for a lightbox with capture/ADU/guiding/environment metrics; project name, Exposure Profile, and per-axis guiding RMS are pulled from Target Scheduler when available. Arrow-key (desktop) or swipe (mobile) navigation. Optional medium 800px thumbnails for sharper lightbox viewing. Three retention modes (keep all, roll over by days, roll over by disk GB). Existing TS users can backfill TS captured thumbnails from past sessions via one-click "Import from Target Scheduler" in Options. Off by default — enable in Options → Raw Image Thumbnails.

- Donation link — new "Donate" pill in the dashboard header and a Support line in the plugin description point at https://ko-fi.com/sleepypuppy15. GitHub Sponsors also enabled. Plugin stays free and open source; donations always optional.

**Improvements**
- Dashboard header title is clickable and returns to the session list.
- Smoother dashboard navigation with additional polish and multiple fixes

**Bug fixes**
- Sessions page activity waveform fixes: re-renders on browser resize, click-to-open works at any desktop window width (not just ≥720 px), hover tooltip dismisses on click and hash change.
- Activity waveform and calendar heatmap on the Sessions page opened the static report in a new tab when clicked; now open in the in-app session view, matching the session-card click behavior.
- Reports opened on mobile (Discord/email) were reflowing to phone width instead of scaling the desktop layout. Fixed viewport meta restores scale-to-fit.
- Per-image timestamps now record exposure-start time rather than save time to match FITS `DATE-OBS` headers, filenames, and Target Scheduler's convention.


## v3.0.0

**New features**
- Live Dashboard — built-in local web server accessible from any browser on your network, including phones and tablets. Browse your full session history with thumbnails, stat boxes, and altitude charts, and open any past report without regenerating it. View lifetime statistics per target or project. Use a VPN for remote access when viewing away from your home network or if your imaging machine is at an observatory. Enable in Options → Night Summary Settings → Local Dashboard.
- Per-target chip selector on metric charts — a target chip row is now stacked above the per-filter chip row, letting you isolate a single target's data points or combine target and filter to focus on one target/filter combination. Both rows can be independently disabled in settings.

**Bug fixes**
- Fixed overhead analysis incorrectly showing 100% accounted in sessions that ended with an aborted exposure.
- Fixed Target Scheduler progress bars showing duplicate or phantom exposure plans when the same target exists in multiple TS projects. Each project now renders as a separate labeled section.


## v2.11.1

**Bug fixes**
- Reverted graceful session cleanup logic added in v2.11.0 which resulted in some sessions being ended prematurely by sequence interrupt triggers such as "When Becomes Unsafe". Sessions are now only ended by running the Night Summary End sequence instruction. If the End instruction never ran, the session data is preserved — use "Resend Previous Session" to generate a report. Reports from those sessions include a notice that session duration is approximate and overhead analysis is unavailable.


## v2.11.0

**New features**
- Per-filter selector on metric charts — click a filter chip to show one filter at a time, with axes auto-rescaling so trends are visible at full resolution.
- Session Timeline and Tonight's Preview can now show a multi-target altitude chart instead of a flat bar timeline — each target's altitude curve is plotted over its imaging window with color-coded shading per block. Toggle between Altitude and Simple views from the chip bar above the chart.
- Rejected frame tracking — frames rejected by Target Scheduler grading or manually thumbed-down in NINA are counted in the session overview and shown in a new Rejected column in the per-target filter table, with a hover tooltip breaking down reject reasons.

**Improvements**
- Expanded metric chart options from 20 to 35 — including Sky Temperature, Sky Brightness, Wind Direction, Wind Gust, Mean ADU, Std Deviation, MAD, Exposure, Gain, Offset, Cooler Setpoint, Rotator Position, and more.
- Reorganized the plugin options page — high-frequency actions (Preview Report, Resend Previous Session) at the top, delivery channels and equipment profile behind collapsible sections, and metric dropdowns sorted by usefulness.
- Multiple improvements and fixes to the Overhead Analysis log parser resulting in more accurate numbers across a wider range of real-world sessions (meridian flips, guide-star retries, weather interruptions).

**Bug fixes**
- Graceful session cleanup when the sequence is stopped manually — if NINA ends the sequence before the Night Summary End instruction runs, the session is now finalized automatically. Use "Resend Previous Session" to get a report from the saved data.
- Fixed event marker hover tooltips on metric charts not responding.
- Fixed equipment section showing only a subset of connected equipment — equipment is now captured when the first image is saved, not at session start, so all devices are connected before the snapshot is taken.


## v2.10.0

**New features**
- Live Stack integration — captures live-stacked thumbnails from the Live Stack plugin and displays them in the report per target/filter, with broadband/narrowband grouping and composite support
- Yield and Imaging Overhead Analysis — parses NINA logs to show a per-category timing breakdown with stacked bar chart and detailed table. Tracks all major NINA sequence items (camera download, filter changes, dithering, autofocus, plate solves, image saves, centering, slew, guiding, dome operations, flat panel, camera temp, mount operations, and more) plus trigger-based meridian flips detected from NINA internal logs. Uses interval merging to accurately handle overlapping concurrent events. Automatically excludes roof-closed (unsafe) periods so safety events don't inflate overhead numbers. Exposures aborted by quality triggers (e.g. guiding RMS threshold) appear as a "Skipped Exposure" category so you can see time lost to poor conditions.
- Equipment profile section in report header — shows all 12 NINA equipment types (Camera, Telescope, Mount, Filter Wheel, Focuser, Rotator, Guider, Dome, Flat Panel, Safety Monitor, Weather, Switch) with per-field visibility toggles and user-overridable display names
- NINA filename pattern variables in report save path — use the same path variables as NINA's file save patterns, with clickable insertion buttons
- Customizable x-axis on metric charts — choose Time, Frame Index, or any metric (Altitude, Temperature, etc.) as the x-axis, independently configurable per chart
- Configurable event markers on metric charts — vertical dashed lines at AutoFocus, Meridian Flip, and Safe/Unsafe events with per-type toggle settings and hover tooltips (shown when x-axis is Time)
- Median ADU metric — image median ADU value is now recorded per image and available as a primary, secondary, or x-axis metric in the metric chart. Useful for tracking sky background brightness changes throughout a session.
- Sky position angle displayed in target headers and FOV overlay on sky thumbnails

**Improvements**
- Filter name now shown in metric chart data point hover tooltips
- Tonight's Preview now shown even when session has zero images (weather-interrupted sessions)
- Session history now returns all previous sessions instead of a capped limit
- Plugin version and NINA version shown in report footer
- Settings now persist to a stable JSON file that survives NINA updates
- Per-filter exposure breakdown in overview now uses FormatDuration for consistent time formatting
- Active sessions show "In Progress" with duration so far within the preview window instead of negative numbers
- Updated Gmail app password setup instructions with direct link to Google app passwords page


## v2.9.0

**New features**
- Seeing FWHM metric — ASCOM seeing monitor star FWHM (arcseconds) is now recorded per image and available as a primary or secondary metric in the metric chart. Requires an ASCOM-compatible seeing monitor connected as a NINA weather data source.
- Expandable filter breakdown in the session overview stat boxes — click Total Images or Total Exposure to see a per-filter breakdown
- Support for up to 4 additional metric charts per report — configure extra charts from the Options page, each with independent primary and secondary metric selection

**Improvements**
- Improved metric chart axis scaling — axis labels now use sensible round-number steps (e.g. 5° for altitude, 0.5px for HFR) instead of arbitrary intervals
- Aborted exposure count now includes image download and save failures in addition to skipped exposures
- Target Scheduler settings grouped into a dedicated subsection in Options for clarity
- Tonight's Preview toggle is now greyed out when the Target Scheduler API is not enabled, preventing misconfiguration
- Target Scheduler progress bars are suppressed in the report when Target Scheduler is not installed, eliminating spurious warnings for users without TS
- Discord webhook URL validation no longer rejects legacy discordapp.com webhook URLs — the actual API response is used to determine success or failure instead


## v2.8.1

**New features**
- Light mode — reports can now be generated in a light theme, toggled in Options.
- All metrics collected by NS that can be graphed in the metric chart are now available as options. Added sky quality, cloud cover, camera temperature, dew point, wind speed, atmospheric pressure, star count, and azimuth.

**Improvements**
- Added a backup thumbnail image service (NASA SkyView DSS2).
- Reports with multiple targets generate noticeably faster (thumbnails fetched in parallel).

**Bug fixes**
- Fixed preview window failing to load on large sessions.
- Fixed a database issue that would result in historical session data not being carried forward with NINA updates. The fix migrates all legacy NS databases to a folder unaffected by NINA updates.


## v2.8.0

**New features**
- Report Preview window — preview your report with real session data or test data directly from the Options page using a built-in viewer
- Minimum altitude line on altitude chart — when Target Scheduler is installed, the per-target altitude chart shows a dotted red line at the project's minimum altitude setting, with a new toggle in Options
- Added 4 new metric chart options: Altitude, Airmass, Humidity, and Focuser Position
- Added option to expand all report sections by default instead of collapsed

**Improvements**
- Hover tooltips on metric chart data points show timestamp and value
- Target Scheduler features now silently skip when TS is not installed instead of showing toast warnings



## v2.7.0

**New features**
- Aborted exposure tracking — detects exposures that were skipped or aborted during the session (e.g. by RMS triggers, safety monitor events, or manual skip) and displays the count in the session overview, email, Discord, and Pushover summaries
- Save report path override — browse for a custom folder to save local HTML reports instead of the default Documents location

**Improvements**
- Updated Target Scheduler API enable instructions with more precise navigation steps

**Bug fixes**
- Fixed HFR units displayed as arcseconds (") instead of pixels (px) in email, Discord, and Pushover text summaries


## v2.6.3

**Improvements**
- Filter classification UI — users can manually classify broadband/narrowband/exclude per filter in plugin options for Star Count CV calculation
- Added diagnostic logging for Tonight's Preview TS API checks — logs profile ID, API enabled status, port, and connection URL for easier troubleshooting
- Report warnings banner — any issues encountered during report generation are now shown in an amber box at the top of the report

**Bug fixes**
- Fixed Tonight's Preview failing with 400 Bad Request for users in positive UTC timezones (e.g. UTC+2) 
- Fixed issue where calibration frames where being recorded and reported on. Only LIGHT frames are now recorded — darks, flats, bias, and snapshot frames are excluded from session data
- Filter classification for Star Count CV now uses first-letter matching, supporting common filter naming variants (Luminance, Red, Halpha, Sulfur, etc.) when in auto mode.  Users can also manually classify filters in plugin options.
- Target Scheduler queries now filter by the active NINA profile, fixing incorrect results for users with multiple profiles


## v2.6.0

**Tonight's Preview**
- New report section showing Target Scheduler's planned schedule for the next night, powered by the TS REST API
- Visual SVG timeline from first target to end of night, with colored blocks per target and hatched wait periods
- Per-target summary table with imaging window, image count, and total time
- Expandable per-target filter breakdown matching the main report's grouping (same filter + same exposure = one row, different exposures = separate rows)
- Sunset-anchored start time computed from observer coordinates
- Graceful degradation with specific in-report messages when TS is not installed, API is disabled, or the API is unreachable

**Notifications**
- NINA toast notifications for report generation and delivery — success, warning, and error states
- Warnings shown when report sections are omitted (e.g. Tonight's Preview unavailable)

**Options UI**
- Target Scheduler options (progress bars and Tonight's Preview) are now greyed out with a "Target Scheduler not installed" message when TS is not detected
- "Show TS Progress Bars" renamed to "Show Target Scheduler Progress"
- Homepage and changelog links added to the plugin page in NINA

**Improvements**
- Report generated once and shared across all delivery channels, eliminating redundant generation
- Separate HTTP client for TS API calls with 60-second timeout


## v2.5.2

**Bug fixes**
- Fixed mixed-exposure filter grouping — same filter with different exposure lengths now correctly appear as separate rows
- Default detail level changed to Full with all sections enabled


## v2.5.1

**Bug fixes**
- Fixed long description formatting in NINA plugin window — em-dashes replaced with regular dashes to prevent jumbled text


## v2.5.0

**Report improvements**
- Eccentricity added as a standalone image quality metric throughout the report
- Per-target image quality section with HFR, FWHM, Eccentricity, and guiding RMS — each with expandable per-filter breakdowns
- HFR chart replaced with a configurable Metric Chart — choose any two metrics to plot over time (HFR, FWHM, Eccentricity, Guiding RMS, Focuser Temperature, Ambient Temperature)
- Report detail levels: Snapshot (header and filter table), Standard (adds timeline, charts, image quality), Full (adds metric chart and session history) — each section also individually toggleable

**Data collection**
- Additional image metadata now recorded per capture: gain, offset, binning, camera temperature, cooler setpoint, focuser position, rotator position, humidity, dew point, wind speed, and atmospheric pressure
- Target Scheduler grading sync — accepted/rejected status from the Target Scheduler database is matched to recorded images at session end

**Email**
- Generic SMTP support — any SMTP provider now works (Outlook, Yahoo, iCloud, and others); Gmail remains the default with simplified setup
- Resource leak fix — MailMessage objects now correctly disposed after each send

**Options UI**
- Email section redesigned with Gmail / Other provider radio button selection; Other provider shows full SMTP fields and per-provider setup guidance
- Input validation added to all three test commands — catches malformed addresses, wrong URL format, and short/invalid tokens before attempting a send
- Resend Previous Session section moved to the top of the options page

**Bug fixes**
- DSS sky survey thumbnail and altitude chart now render correctly when Target Scheduler is not installed; previously both required TS data even when RA/Dec was available from image metadata

**First-run experience**
- Demo session data (M31 + Rosette Nebula) bundled with the plugin — Send Test Report works out of the box on a fresh install with no setup required


## v2.4.0

**FOV overlay and altitude charts**
- FOV overlay on the DSS sky survey thumbnail using sensor dimensions and focal length from the NINA equipment profile, with rotation from Target Scheduler where available
- Per-target altitude curve — full 24-hour rise/set arc with the session imaging window highlighted, computed from target RA/Dec and observer location using spherical trigonometry
- Moon separation at session midpoint shown below each altitude chart


## v2.3.0

**Historical context**
- Per-target session history table — date, integration time, average HFR, average FWHM, and average guiding RMS for up to five previous sessions; collapsible
- Per-target cumulative integration time from the Night Summary session database
- DSS sky survey thumbnail per target, sourced from SkyView using RA/Dec from image metadata


## v2.2.0

**Target Scheduler integration**
- Per-filter progress bars showing desired, acquired, and accepted frame counts from the Target Scheduler database
- Per-target cumulative integration time from the Target Scheduler database
- Custom filter sort order: L, R, G, B, Ha, Sii, Oiii, then others alphabetically

**Report improvements**
- Discord and email brand icons in the report header
- Sequencer instruction names and descriptions cleaned up


## v2.1.0

**Session event timeline**
- Inline SVG timeline near the top of the report showing target imaging periods as color-coded bands, with markers for AutoFocus runs, meridian flips, and safety monitor events
- Ruler-style time axis with adaptive tick intervals
- Interactive hover tooltips on event markers

**Event logging**
- Safety monitor events logged with timestamps (roof open / roof closed)
- AutoFocus runs logged with filter, temperature, and focuser position
- Meridian flips logged

**Saved reports**
- HTML report can now be saved locally to `Documents\N.I.N.A.\Night Summary\Saved Reports\` with a generation timestamp in the filename


## v2.0.0

**New notification channels**
- Pushover — instant push notification on session end with a per-target image summary
- Discord — full session summary embed posted to a Discord server via webhook, with the HTML report attached as a file

**Report improvements**
- FWHM and Eccentricity metrics included when the Hocus Focus plugin is installed
- HFR over time chart added as an inline SVG
- Per-target sections now have clear visual separators
- HTML report sent as an attachment across all channels

**Settings improvements**
- Test buttons for each notification channel
- Full test report from a separate test database, isolated from real session data


## v1.0.0

- Records all images captured during a NINA sequence — target name, filter, exposure duration, HFR, and star count logged automatically
- Sends a dark-themed HTML email report on sequence completion
- Per-target and per-filter breakdowns with total exposure times and image counts
- Gmail SMTP configuration in the NINA options panel
- Two sequencer instructions: **Night Summary Start** and **Night Summary End**
