using NINA.Core.Utility;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace NINA.Plugin.NightSummary.Data {

    /// <summary>
    /// Parses NINA log files to extract per-event timing data for overhead analysis.
    /// Log format: Timestamp|Level|Source|Member|Line|Message (pipe-delimited).
    /// Matches on Source + Member + message prefix — never on line numbers.
    /// </summary>
    internal static class NinaLogParser {

        private static readonly string[] KnownNinaVersionPrefixes = { "3.2.", "3.1.", "3.0.", "3.3." };

        /// <summary>
        /// Maps NINA SequenceItem names to overhead event categories.
        /// Unknown items not in this map use their raw name as the category.
        /// </summary>
        private static readonly Dictionary<string, string> ItemCategoryMap = new(StringComparer.OrdinalIgnoreCase) {
            // Imaging (special-cased for download derivation, not in generic path)
            // ["TakeExposure"] handled separately

            // Filter
            ["SwitchFilter"]              = "FilterChange",

            // Focusing
            ["RunAutofocus"]              = "Autofocus",
            ["MoveFocuserByTemperature"]  = "TempCompFocus",
            ["MoveFocuserAbsolute"]       = "FocuserMove",
            ["MoveFocuserRelative"]       = "FocuserMove",

            // Guiding
            ["Dither"]                    = "Dither",
            ["StartGuiding"]             = "Guiding",
            ["StopGuiding"]              = "Guiding",

            // Waits — only sequencer-caused waits count as overhead.
            // Condition-gated waits (WaitForAltitude, WaitUntilSafe, TS plan gaps) are skipped.
            ["WaitForTimeSpan"]          = "Wait",

            // Mount / Slew
            ["SlewScopeToRaDec"]         = "Slew",
            ["SlewScopeToAltAz"]         = "Slew",
            ["ParkScope"]                = "MountOps",
            ["UnparkScope"]              = "MountOps",
            ["FindHome"]                 = "MountOps",
            ["SetTracking"]              = "MountOps",

            // Centering / Plate solving
            ["Center"]                   = "Centering",
            ["CenterAndRotate"]          = "Centering",
            ["SolveAndSync"]             = "PlateSolve",
            ["SolveAndRotate"]           = "PlateSolve",

            // Dome
            ["SynchronizeDome"]          = "DomeSync",
            ["OpenDomeShutter"]          = "DomeOps",
            ["CloseDomeShutter"]         = "DomeOps",
            ["ParkDome"]                 = "DomeOps",
            ["FindHomeDome"]             = "DomeOps",
            ["SlewDomeAzimuth"]          = "DomeOps",
            ["EnableDomeSynchronization"]  = "DomeOps",
            ["DisableDomeSynchronization"] = "DomeOps",

            // Flat panel
            ["SetBrightness"]            = "FlatPanel",
            ["ToggleLight"]              = "FlatPanel",
            ["OpenCover"]                = "FlatPanel",
            ["CloseCover"]               = "FlatPanel",

            // Camera temp
            ["CoolCamera"]              = "CameraTemp",
            ["WarmCamera"]              = "CameraTemp",

            // Rotator
            ["MoveRotatorMechanical"]   = "Rotator",

            // Switch
            ["SetSwitchValue"]          = "Switch",

            // Meridian flip
            ["MeridianFlip"]            = "MeridianFlip",
        };

        // Only items in ItemCategoryMap (plus TakeExposure/TakeSubframeExposure) are tracked.
        // Everything else — containers, triggers, conditions, utility items — is silently skipped.
        // This allow-list approach is more robust than a deny-list since NINA and plugins
        // can introduce arbitrary new sequence items.

        /// <summary>
        /// Parses the NINA log file for the given session window and returns timing events.
        /// </summary>
        /// <param name="sessionStart">Session start time (used to locate the correct log file).</param>
        /// <param name="sessionEnd">Session end time (only lines within this window are parsed).</param>
        /// <param name="expectedImageCount">Expected number of images from Night Summary's own count, for cross-check. Pass -1 to skip.</param>
        /// <returns>Parsed timing events, or empty list if log not found or unparseable.</returns>
        public static List<TimingEvent> Parse(DateTime sessionStart, DateTime sessionEnd, int expectedImageCount = -1) {
            return Parse(null, sessionStart, sessionEnd, expectedImageCount, out _);
        }

        /// <summary>
        /// Same as Parse, but also reports why the result was empty (if it was), so
        /// callers can distinguish "no log file could be found" from "a log file was
        /// found but had nothing matching" instead of showing the same generic message
        /// for both. sessionId (optional) lets FindLogFile pick the log that actually
        /// recorded this session when several NINA instances share the Logs folder.
        /// </summary>
        public static List<TimingEvent> Parse(string sessionId, DateTime sessionStart, DateTime sessionEnd, int expectedImageCount, out LogParseOutcome outcome) {
            var logPath = FindLogFile(sessionStart, sessionId);
            if (logPath == null) {
                Logger.Warning("NightSummary: LogParser — no matching NINA log file found for session");
                outcome = LogParseOutcome.NoLogFileFound;
                return new List<TimingEvent>();
            }

            var events = ParseFiles(WithLaterParts(logPath), sessionStart, sessionEnd, expectedImageCount, out var infoLinesInWindow);
            if (events.Count > 0)
                outcome = LogParseOutcome.Success;
            else if (infoLinesInWindow == 0)
                outcome = LogParseOutcome.NoInfoLinesInWindow;
            else
                outcome = LogParseOutcome.NoEventsInWindow;
            return events;
        }

        /// <summary>
        /// Parses a specific log file. Exposed for testing.
        /// </summary>
        internal static List<TimingEvent> ParseFile(string logPath, DateTime sessionStart, DateTime sessionEnd, int expectedImageCount = -1) {
            return ParseFile(logPath, sessionStart, sessionEnd, expectedImageCount, out _);
        }

        /// <summary>
        /// Parses a specific log file, also reporting how many INFO lines fell inside the
        /// session window. Zero INFO lines means NINA's log level was below Info (issue #27);
        /// INFO lines with no events means something else went wrong.
        /// </summary>
        internal static List<TimingEvent> ParseFile(string logPath, DateTime sessionStart, DateTime sessionEnd, int expectedImageCount, out int infoLinesInWindow)
            => ParseFiles(new[] { logPath }, sessionStart, sessionEnd, expectedImageCount, out infoLinesInWindow);

        /// <summary>
        /// The log file plus the ones the same NINA process continued in. NINA starts a new file
        /// at the first of each month (and when one gets too large) under the same leading name:
        /// "20261130-182925-3.2.0.9001.10300-202611.log" goes on in "...-202612.log". Reading only
        /// the first lost everything after midnight on month-end nights. Exposed for testing.
        /// </summary>
        internal static string[] WithLaterParts(string logPath) {
            var first = SplitLogName(logPath);
            if (first == null) return new[] { logPath };
            try {
                return new[] { logPath }.Concat(Directory.GetFiles(Path.GetDirectoryName(logPath)!, "*.log")
                    .Select(f => (File: f, Name: SplitLogName(f)))
                    .Where(x => x.Name != null && x.Name.Value.Process == first.Value.Process
                             && x.Name.Value.Part.CompareTo(first.Value.Part) > 0)
                    .OrderBy(x => x.Name.Value.Part)
                    .Select(x => x.File)).ToArray();
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                Logger.Warning($"NightSummary: LogParser — could not look for later parts of {logPath}: {ex.Message}");
                return new[] { logPath };
            }
        }

        // "{date}-{time}-{version}.{pid}" and which part of that process's log this is.
        private static (string Process, (int Month, int Number) Part)? SplitLogName(string file) {
            var m = Regex.Match(Path.GetFileNameWithoutExtension(file), @"^(\d{8}-\d{6}-.+)-(\d{6})(?:_(\d+))?$");
            if (!m.Success) return null;
            int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number);
            return (m.Groups[1].Value, (int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), number));
        }

        internal static List<TimingEvent> ParseFiles(IReadOnlyList<string> logPaths, DateTime sessionStart, DateTime sessionEnd, int expectedImageCount, out int infoLinesInWindow) {
            infoLinesInWindow = 0;
            var events = new List<TimingEvent>();
            // Open with FileShare.ReadWrite since NINA holds a write lock on the active log file
            var lines = logPaths.SelectMany(path => {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            }).ToArray();

            if (lines.Length < 5) {
                Logger.Warning("NightSummary: LogParser — log file too short to be valid");
                return events;
            }

            // Read NINA version from header (line 3, 0-indexed)
            var ninaVersion = ExtractNinaVersion(lines);
            if (ninaVersion != null) {
                bool knownVersion = KnownNinaVersionPrefixes.Any(p => ninaVersion.StartsWith(p));
                if (!knownVersion)
                    Logger.Warning($"NightSummary: LogParser — unrecognized NINA version '{ninaVersion}', parser may produce incorrect results");
            }

            // State tracking for Starting/Finishing pairs
            DateTime? lastFilterMoveTimestamp = null;
            DateTime? lastGuideStartRequestTimestamp = null;
            DateTime? exposureStart = null;
            string exposureDetails = null;
            double exposureRequestedSeconds = 0;
            int centeringDepth = 0;  // >0 while inside Center/CenterAndRotate — suppresses inner plate solves

            // Generic tracker for all non-exposure SequenceItem Starting/Finishing pairs
            var pendingStarts = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            // Parallel tracker for WaitForTimeSpan requested duration. NINA logs the wait
            // as `Item: WaitForTimeSpan, Time: 60s` on Start. Capturing the requested time
            // lets us cap the emitted duration when the parent container (WhenPlugin
            // IfContainer, OnceSafe recovery, etc.) exits before the wait finishes — those
            // exits don't log a Finishing line for the child wait, so without a cap the
            // orphan can be flushed by a later "Canceling sequence" with a duration
            // spanning hours. Same shape as the AbortedExposure cap below.
            var pendingWaitSeconds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            const double WaitDurationGraceSeconds = 5;
            DateTime? plateSolveStart = null;
            DateTime? meridianFlipTriggerStart = null;
            DateTime? schedulerWaitStart = null;

            int parsedExposureCount = 0;
            // Night Summary's own image count only includes lights, so cross-check
            // against lights only (flats taken with TakeExposure used to trip this warning).
            int parsedLightCount = 0;
            bool exposureIsLight = false;

            // Astro PM (TargetInstructionSet) drives the camera, mount, guider and filter
            // wheel directly instead of through standard SequenceItems, so its lights,
            // dithers, slews/centering, guider starts and filter switches never appear as
            // "Starting Category" lines. It logs its own "AstroPM | ..." markers, tracked here.
            bool astroPmLightArmed = false;
            DateTime? astroPmExposureStart = null;
            double astroPmExposureSeconds = 0;
            string astroPmExposureDetails = null;
            DateTime? astroPmSlewStart = null;
            DateTime? astroPmDitherStart = null;
            DateTime? astroPmGuideStart = null;
            DateTime? astroPmFilterStart = null;

            void EmitAstroPm(string type, DateTime start, DateTime end, string details) {
                if (end < start) return;
                events.Add(new TimingEvent {
                    EventType = type,
                    StartTime = start,
                    EndTime = end,
                    DurationSeconds = (end - start).TotalSeconds,
                    Details = details
                });
            }

            void EmitAstroPmAbortedExposure(DateTime at) {
                if (!astroPmExposureStart.HasValue) return;
                var raw = (at - astroPmExposureStart.Value).TotalSeconds;
                var cap = astroPmExposureSeconds > 0 ? astroPmExposureSeconds + 30 : 600;
                var duration = Math.Max(0, Math.Min(raw, cap));
                events.Add(new TimingEvent {
                    EventType = "AbortedExposure",
                    StartTime = astroPmExposureStart.Value,
                    EndTime = astroPmExposureStart.Value.AddSeconds(duration),
                    DurationSeconds = duration,
                    Details = astroPmExposureDetails
                });
                if (raw > cap)
                    Logger.Warning($"NightSummary: LogParser — Astro PM exposure started at {astroPmExposureStart.Value:o} was aborted (duration capped at {duration:F0}s of raw {raw:F0}s)");
                astroPmExposureStart = null;
                astroPmExposureDetails = null;
                astroPmExposureSeconds = 0;
            }

            void CloseAstroPmFilterIfOpen(DateTime at) {
                if (!astroPmFilterStart.HasValue) return;
                if (lastFilterMoveTimestamp.HasValue && lastFilterMoveTimestamp.Value >= astroPmFilterStart.Value)
                    EmitAstroPm("FilterChange", astroPmFilterStart.Value, at, "Astro PM");
                astroPmFilterStart = null;
            }

            // Sequence interrupted (unsafe, cancel): close whatever Astro PM was doing.
            void FlushAstroPm(DateTime at) {
                EmitAstroPmAbortedExposure(at);
                CloseAstroPmFilterIfOpen(at);
                if (astroPmSlewStart.HasValue)   EmitAstroPm("Centering", astroPmSlewStart.Value, at, "Cancelled");
                if (astroPmDitherStart.HasValue) EmitAstroPm("Dither", astroPmDitherStart.Value, at, "Cancelled");
                if (astroPmGuideStart.HasValue)  EmitAstroPm("Guiding", astroPmGuideStart.Value, at, "Cancelled");
                astroPmSlewStart = astroPmDitherStart = astroPmGuideStart = astroPmFilterStart = null;
                astroPmLightArmed = false;
            }

            int parsedImageSaveCount = 0;
            int parsedPlateSolveCount = 0;

            // Track skipped items for beta diagnostics
            var skippedItems = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int totalSequenceItemLines = 0;

            for (int i = 0; i < lines.Length; i++) {
                var parts = lines[i].Split('|');
                if (parts.Length < 6) continue;

                if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
                    continue;

                // Only process lines within the exact session window (defined by NS sequence instructions)
                if (timestamp < sessionStart || timestamp > sessionEnd)
                    continue;

                var level = parts[1];
                var source = parts[2];
                var member = parts[3];
                // parts[4] is line number — intentionally ignored
                var message = string.Join("|", parts.Skip(5)); // rejoin in case message contains pipes

                if (level == "INFO") infoLinesInWindow++;

                // === Astro PM markers (any level: slew failures are logged as WARNING/ERROR) ===
                if (message.StartsWith("AstroPM | ")) {
                    var body = message.Substring("AstroPM | ".Length).Trim();
                    // A filter switch (wheel move + focus offset + guider pause/resume) ends when
                    // Astro PM moves on to its next step: dither, pre-exposure triggers or the light.
                    if (astroPmFilterStart.HasValue &&
                        (body.StartsWith("Dithering ") || body.StartsWith("Running pre-triggers") || body.StartsWith("Readout mode "))) {
                        CloseAstroPmFilterIfOpen(timestamp);
                    }
                    if (body.StartsWith("Readout mode ")) {
                        // Last step before Astro PM starts a light frame.
                        astroPmLightArmed = true;
                    } else if (body.StartsWith("Filter switch: ")) {
                        astroPmFilterStart = timestamp;
                    } else if (body.StartsWith("Captured: ")) {
                        if (astroPmExposureStart.HasValue) {
                            var total = (timestamp - astroPmExposureStart.Value).TotalSeconds;
                            EmitAstroPm("Exposure", astroPmExposureStart.Value, timestamp, astroPmExposureDetails);
                            if (astroPmExposureSeconds > 0 && total > astroPmExposureSeconds) {
                                EmitAstroPm("CameraDownload",
                                    astroPmExposureStart.Value.AddSeconds(astroPmExposureSeconds),
                                    timestamp,
                                    $"Derived from {astroPmExposureSeconds}s exposure");
                            }
                            parsedExposureCount++;
                            parsedLightCount++;
                            astroPmExposureStart = null;
                            astroPmExposureDetails = null;
                            astroPmExposureSeconds = 0;
                        }
                    } else if (body.StartsWith("Dithering ")) {
                        astroPmDitherStart = timestamp;
                    } else if (body.StartsWith("Dither complete")) {
                        if (astroPmDitherStart.HasValue) EmitAstroPm("Dither", astroPmDitherStart.Value, timestamp, "Astro PM");
                        astroPmDitherStart = null;
                    } else if (body.StartsWith("Slew starting: ")) {
                        if (astroPmSlewStart.HasValue) EmitAstroPm("Centering", astroPmSlewStart.Value, timestamp, "Cancelled");
                        astroPmSlewStart = timestamp;
                    } else if (body.StartsWith("Slew complete: ")) {
                        if (astroPmSlewStart.HasValue) EmitAstroPm("Centering", astroPmSlewStart.Value, timestamp, "Astro PM");
                        astroPmSlewStart = null;
                    } else if (body.StartsWith("Slew failed")) {
                        if (astroPmSlewStart.HasValue) EmitAstroPm("Centering", astroPmSlewStart.Value, timestamp, "Failed");
                        astroPmSlewStart = null;
                    } else if (body.StartsWith("Starting guiding for ")) {
                        astroPmGuideStart = timestamp;
                    } else if (body.StartsWith("Guiding started successfully")) {
                        if (astroPmGuideStart.HasValue) EmitAstroPm("Guiding", astroPmGuideStart.Value, timestamp, "Astro PM");
                        astroPmGuideStart = null;
                    } else if (astroPmGuideStart.HasValue &&
                               body.IndexOf("guiding", StringComparison.OrdinalIgnoreCase) >= 0 &&
                               body.IndexOf("fail", StringComparison.OrdinalIgnoreCase) >= 0) {
                        EmitAstroPm("Guiding", astroPmGuideStart.Value, timestamp, "Failed");
                        astroPmGuideStart = null;
                    }
                    continue;
                }

                // Light frame start. Only counted when Astro PM armed it, so autofocus and
                // plate-solve frames (same log line) and TakeExposure items are left alone.
                if (source == "CameraVM.cs" && member == "Capture" && message.StartsWith("Starting Exposure - Exposure Time:")) {
                    if (astroPmLightArmed && !exposureStart.HasValue) {
                        EmitAstroPmAbortedExposure(timestamp);
                        astroPmExposureStart = timestamp;
                        var em = Regex.Match(message, @"Exposure Time:\s*(\d+(?:\.\d+)?)s");
                        astroPmExposureSeconds = em.Success && double.TryParse(em.Groups[1].Value, CultureInfo.InvariantCulture, out var expSec)
                            ? expSec : 0;
                        var fm = Regex.Match(message, @"Filter:\s*([^;]+);");
                        var gm = Regex.Match(message, @"Gain:\s*(\d+)");
                        astroPmExposureDetails = $"Exposure {(em.Success ? em.Groups[1].Value : "?")}s" +
                            (fm.Success ? $", Filter {fm.Groups[1].Value.Trim()}" : "") +
                            (gm.Success ? $", Gain {gm.Groups[1].Value}" : "");
                    }
                    astroPmLightArmed = false;
                    continue;
                }

                // Additional interrupt lines that may appear alongside WhenCommon's
                // "Canceling sequence". Flush Astro PM state only — do not continue, so
                // the existing WhenCommon handler still runs on its own line.
                if ((source == "SafetyMonitorCondition.cs" && message.StartsWith("Unsafe conditions detected")) ||
                    (source == "Sequencer.cs" && message.StartsWith("Sequence run was cancelled"))) {
                    FlushAstroPm(timestamp);
                }

                // ERROR lines are only relevant for SequenceItem.Run — failed items must emit
                // their Finishing equivalent so pendingStarts don't leak. Everything else is INFO-only.
                if (level != "INFO" && !(level == "ERROR" && source == "SequenceItem.cs" && member == "Run"))
                    continue;

                // === SequenceItem.cs|Run — Starting/Finishing pairs ===
                if (source == "SequenceItem.cs" && member == "Run") {
                    var itemName = ExtractItemName(message);
                    if (itemName == null) {
                        // Unparseable message (containers, custom items without "Item:" prefix)
                    } else if (message.StartsWith("Starting ")) {
                        totalSequenceItemLines++;
                        if (itemName == "Center" || itemName == "CenterAndRotate")
                            centeringDepth++;
                        if (itemName == "TakeExposure" || itemName == "TakeSubframeExposure") {
                            // If a previous exposure start was never finished, emit it as aborted.
                            // Same cap as the end-of-log orphan (see below) — if there's a long gap
                            // between exposures (pause, unsafe, etc.) the abort duration is capped at
                            // requested exposure + 30s download grace to avoid inflating overhead.
                            if (exposureStart.HasValue) {
                                var rawDuration = (timestamp - exposureStart.Value).TotalSeconds;
                                var cap         = exposureRequestedSeconds > 0 ? exposureRequestedSeconds + 30 : 600;
                                var duration    = Math.Min(rawDuration, cap);
                                events.Add(new TimingEvent {
                                    EventType = "AbortedExposure",
                                    StartTime = exposureStart.Value,
                                    EndTime = exposureStart.Value.AddSeconds(duration),
                                    DurationSeconds = duration,
                                    Details = exposureDetails
                                });
                                Logger.Warning($"NightSummary: LogParser — exposure started at {exposureStart.Value:o} was aborted (new exposure started, duration capped at {duration:F0}s of raw {rawDuration:F0}s)");
                            }
                            exposureStart = timestamp;
                            exposureIsLight = !message.Contains("ImageType ") || message.Contains("ImageType LIGHT");
                            exposureDetails = ExtractExposureDetails(message);
                            exposureRequestedSeconds = ExtractExposureTime(message);
                        } else if (ItemCategoryMap.ContainsKey(itemName)) {
                            pendingStarts[itemName] = timestamp;
                            if (itemName.Equals("WaitForTimeSpan", StringComparison.OrdinalIgnoreCase)) {
                                var requested = ExtractWaitForTimeSpanSeconds(message);
                                if (requested > 0) pendingWaitSeconds[itemName] = requested;
                                else               pendingWaitSeconds.Remove(itemName);
                            }
                        } else {
                            skippedItems[itemName] = skippedItems.GetValueOrDefault(itemName) + 1;
                        }
                    } else if (message.StartsWith("Finishing ") || level == "ERROR") {
                        // ERROR lines (e.g. "Failed validation: Category: X, Item: Y") are treated
                        // as terminal — same as Finishing — so pendingStarts don't leak.
                        if (itemName == "Center" || itemName == "CenterAndRotate")
                            centeringDepth = Math.Max(0, centeringDepth - 1);
                        if ((itemName == "TakeExposure" || itemName == "TakeSubframeExposure") && exposureStart.HasValue) {
                            var totalDuration = (timestamp - exposureStart.Value).TotalSeconds;
                            events.Add(new TimingEvent {
                                EventType = "Exposure",
                                StartTime = exposureStart.Value,
                                EndTime = timestamp,
                                DurationSeconds = totalDuration,
                                Details = exposureDetails
                            });

                            // Derive camera download time
                            if (exposureRequestedSeconds > 0 && totalDuration > exposureRequestedSeconds) {
                                var downloadTime = totalDuration - exposureRequestedSeconds;
                                events.Add(new TimingEvent {
                                    EventType = "CameraDownload",
                                    StartTime = exposureStart.Value.AddSeconds(exposureRequestedSeconds),
                                    EndTime = timestamp,
                                    DurationSeconds = downloadTime,
                                    Details = $"Derived from {exposureRequestedSeconds}s exposure"
                                });
                            }

                            parsedExposureCount++;
                            if (exposureIsLight) parsedLightCount++;
                            exposureStart = null;
                            exposureDetails = null;
                            exposureRequestedSeconds = 0;
                            exposureIsLight = false;
                        } else if (pendingStarts.TryGetValue(itemName, out var startTime)) {
                            pendingStarts.Remove(itemName);
                            var eventType = ItemCategoryMap.TryGetValue(itemName, out var mapped) ? mapped : itemName;

                            // Suppress SwitchFilter events where the filter wheel didn't actually move.
                            // NINA calls SwitchFilter before every exposure; if the filter is already
                            // in position, FilterWheelVM skips the movement and no "Moving to Filter"
                            // log line appears between this item's start and finish.
                            if (itemName == "SwitchFilter" &&
                                (lastFilterMoveTimestamp == null || lastFilterMoveTimestamp.Value < startTime)) {
                                // Autofocus restores filter mid-execution; that move predates the next
                                // SwitchFilter's start and would incorrectly count as a real move for
                                // the subsequent SwitchFilter. Reset happens on RunAutofocus finish below.
                                continue;
                            }

                            // Suppress StartGuiding no-ops (PHD2 already guiding). Real starts log
                            // "Phd2 - Requesting to start guiding" via TryStartGuideCommand between
                            // the item's Starting and Finishing; no-ops do not. ERROR terminations
                            // (failed guide retries) must still emit so their wall time is credited.
                            if (itemName == "StartGuiding" && level != "ERROR" &&
                                (lastGuideStartRequestTimestamp == null || lastGuideStartRequestTimestamp.Value < startTime))
                                continue;

                            // Finding 5: RunAutofocus restores the working filter on exit. Clear the
                            // last-filter-move marker so the next SwitchFilter's no-op check is honest.
                            if (itemName == "RunAutofocus")
                                lastFilterMoveTimestamp = null;

                            var rawDuration = (timestamp - startTime).TotalSeconds;
                            var emitDuration = rawDuration;
                            var emitEnd      = timestamp;
                            if (itemName.Equals("WaitForTimeSpan", StringComparison.OrdinalIgnoreCase) &&
                                pendingWaitSeconds.TryGetValue(itemName, out var requestedSecs) &&
                                requestedSecs > 0) {
                                var cap = requestedSecs + WaitDurationGraceSeconds;
                                if (rawDuration > cap) {
                                    emitDuration = cap;
                                    emitEnd      = startTime.AddSeconds(cap);
                                    Logger.Warning($"NightSummary: LogParser — WaitForTimeSpan started at {startTime:o} capped at {cap:F0}s (raw {rawDuration:F0}s) — likely orphaned by parent container exit");
                                }
                            }
                            pendingWaitSeconds.Remove(itemName);

                            events.Add(new TimingEvent {
                                EventType = eventType,
                                StartTime = startTime,
                                EndTime = emitEnd,
                                DurationSeconds = emitDuration,
                                Details = level == "ERROR" ? "Failed" : ExtractItemDetails(itemName, message)
                            });
                        }
                    }
                }

                // === ImageSolver.cs|Solve — Plate solve start/end ===
                // Post-exposure plate solves run between SequenceItems (not inside CenterAndRotate).
                // They typically overlap with ImageSave so won't affect coverage %, but provide
                // useful per-category info in the table.
                //
                // Finding 2: Center/CenterAndRotate run inner plate solves as part of their
                // execution — those must not be emitted separately or the Centering event and
                // its inner solves double-count. centeringDepth>0 means we're inside such an item.
                else if (source == "ImageSolver.cs" && member == "Solve") {
                    if (message.StartsWith("Platesolving with parameters")) {
                        plateSolveStart = timestamp;
                    } else if (message.StartsWith("Platesolve successful") || message.StartsWith("Platesolve failed")) {
                        if (plateSolveStart.HasValue) {
                            if (centeringDepth == 0 && !astroPmSlewStart.HasValue) {
                                events.Add(new TimingEvent {
                                    EventType = "PlateSolve",
                                    StartTime = plateSolveStart.Value,
                                    EndTime = timestamp,
                                    DurationSeconds = (timestamp - plateSolveStart.Value).TotalSeconds,
                                    Details = message.StartsWith("Platesolve successful") ? "Success" : "Failed"
                                });
                                parsedPlateSolveCount++;
                            }
                            plateSolveStart = null;
                        }
                    }
                }

                // === ImageSaveController.cs|DoWork — self-contained timing ===
                else if (source == "ImageSaveController.cs" && member == "DoWork") {
                    var saveDuration = ExtractImageSaveDuration(message);
                    if (saveDuration > 0) {
                        events.Add(new TimingEvent {
                            EventType = "ImageSave",
                            StartTime = timestamp.AddSeconds(-saveDuration),
                            EndTime = timestamp,
                            DurationSeconds = saveDuration,
                            Details = ExtractImageSaveSubTimings(message)
                        });
                        parsedImageSaveCount++;
                    }
                }

                // === FilterWheelVM.cs|ChangeFilter — actual physical filter movement ===
                // Only fires when the wheel position actually changes (no-op switches are excluded).
                // Used to suppress SwitchFilter overhead events where no movement occurred.
                else if (source == "FilterWheelVM.cs" && member == "ChangeFilter") {
                    if (message.StartsWith("Moving to Filter "))
                        lastFilterMoveTimestamp = timestamp;
                }

                // === PHD2Guider.cs|TryStartGuideCommand — actual guide start request ===
                // StartGuiding SequenceItem may no-op if PHD2 is already guiding. Real starts
                // log "Phd2 - Requesting to start guiding"; no-ops log via StartGuidingPrivate
                // with "already guiding. Skipping start guiding".
                else if (source == "PHD2Guider.cs" && member == "TryStartGuideCommand") {
                    if (message.StartsWith("Phd2 - Requesting to start guiding"))
                        lastGuideStartRequestTimestamp = timestamp;
                }

                // === SequenceTrigger.cs|Run — MeridianFlipTrigger full window start ===
                // Finding D: the SequenceItem MeridianFlip (above map) only covers direct-invoked flips.
                // Trigger-based flips run between SequenceItems and are logged as a SequenceTrigger.
                // Capture the full window (slew + center + re-guide + settle), not slew-only.
                else if (source == "SequenceTrigger.cs" && member == "Run") {
                    if (message.StartsWith("Starting Trigger: MeridianFlipTrigger"))
                        meridianFlipTriggerStart = timestamp;
                }

                // === Symbol.cs|OnMessageReceived — Target Scheduler wait intervals ===
                // When TS has no target available (all below horizon, filters unavailable, etc.)
                // it broadcasts "TargetScheduler-WaitStart" and resumes with "TargetScheduler-NewTargetStart".
                // This is external-dependent idle time, not overhead — subtracted from window in ReportGenerator.
                else if (source == "Symbol.cs" && member == "OnMessageReceived") {
                    if (message.Contains("TargetScheduler-WaitStart")) {
                        schedulerWaitStart = timestamp;
                    } else if (message.Contains("TargetScheduler-NewTargetStart") && schedulerWaitStart.HasValue) {
                        events.Add(new TimingEvent {
                            EventType = "SchedulerWait",
                            StartTime = schedulerWaitStart.Value,
                            EndTime = timestamp,
                            DurationSeconds = (timestamp - schedulerWaitStart.Value).TotalSeconds,
                            Details = "Target Scheduler waiting for available target"
                        });
                        schedulerWaitStart = null;
                    }
                }

                // === MeridianFlipVM.cs|DoMeridianFlip — trigger-based flip exit ===
                else if (source == "MeridianFlipVM.cs" && member == "DoMeridianFlip") {
                    if (message.StartsWith("Meridian Flip - Exiting meridian flip") && meridianFlipTriggerStart.HasValue) {
                        events.Add(new TimingEvent {
                            EventType = "MeridianFlip",
                            StartTime = meridianFlipTriggerStart.Value,
                            EndTime = timestamp,
                            DurationSeconds = (timestamp - meridianFlipTriggerStart.Value).TotalSeconds,
                            Details = "Trigger-based flip (full window: slew + recenter + reguide + settle)"
                        });
                        meridianFlipTriggerStart = null;
                    }
                }

                // === WhenCommon.cs|InterruptWhen — sequence cancelled (e.g. roof close) ===
                // When WhenUnsafe/similar triggers an interrupt, any in-flight SequenceItems
                // (StartGuiding retrying, etc.) never get a Finishing or ERROR line. Flush all
                // pendingStarts at the cancel timestamp so their wall time is credited.
                else if (source == "WhenCommon.cs" && member == "InterruptWhen"
                         && message.StartsWith("Canceling sequence")) {
                    foreach (var kvp in pendingStarts) {
                        var cancelType = ItemCategoryMap.TryGetValue(kvp.Key, out var cm) ? cm : kvp.Key;
                        var rawDuration = (timestamp - kvp.Value).TotalSeconds;
                        var emitDuration = rawDuration;
                        var emitEnd      = timestamp;
                        // Cap WaitForTimeSpan at its requested duration + grace. Without
                        // this, a wait orphaned by an earlier parent-container exit (no
                        // Finishing line emitted for the child wait) sits in pendingStarts
                        // until the next cancel and gets flushed with a wall-clock span
                        // potentially measured in hours.
                        if (kvp.Key.Equals("WaitForTimeSpan", StringComparison.OrdinalIgnoreCase) &&
                            pendingWaitSeconds.TryGetValue(kvp.Key, out var requestedCancel) &&
                            requestedCancel > 0) {
                            var cap = requestedCancel + WaitDurationGraceSeconds;
                            if (rawDuration > cap) {
                                emitDuration = cap;
                                emitEnd      = kvp.Value.AddSeconds(cap);
                                Logger.Warning($"NightSummary: LogParser — orphaned WaitForTimeSpan started at {kvp.Value:o} flushed by Canceling sequence — capped at {cap:F0}s (raw {rawDuration:F0}s)");
                            }
                        }
                        events.Add(new TimingEvent {
                            EventType = cancelType,
                            StartTime = kvp.Value,
                            EndTime = emitEnd,
                            DurationSeconds = emitDuration,
                            Details = "Cancelled"
                        });
                    }
                    pendingStarts.Clear();
                    pendingWaitSeconds.Clear();

                    // Center/CenterAndRotate aren't tracked in pendingStarts (they aren't in
                    // ItemCategoryMap), so cancellation mid-Centering would leave centeringDepth
                    // stuck > 0 and silently suppress every plate solve for the rest of the
                    // session. Reset here so the post-cancel stream is reported correctly.
                    centeringDepth = 0;
                    FlushAstroPm(timestamp);
                }
            }

            EmitAstroPmAbortedExposure(sessionEnd);

            // Emit unmatched exposure as aborted (e.g. cancelled by unsafe trigger).
            // Cap duration: an aborted exposure can't have run longer than the requested
            // exposure time + a download grace. Without capping, the orphan stretches to
            // end-of-log and creates a ghost overhead event (e.g. 2h15m of "AbortedExposure"
            // after NINA kept running post-sequence-stop). Fallback cap = 10 min when
            // requested duration isn't known.
            if (exposureStart.HasValue) {
                var rawDuration = (sessionEnd - exposureStart.Value).TotalSeconds;
                var cap         = exposureRequestedSeconds > 0 ? exposureRequestedSeconds + 30 : 600;
                var duration    = Math.Min(rawDuration, cap);
                events.Add(new TimingEvent {
                    EventType = "AbortedExposure",
                    StartTime = exposureStart.Value,
                    EndTime = exposureStart.Value.AddSeconds(duration),
                    DurationSeconds = duration,
                    Details = exposureDetails
                });
                Logger.Warning($"NightSummary: LogParser — exposure started at {exposureStart.Value:o} was aborted (no matching finish, duration capped at {duration:F0}s of raw {rawDuration:F0}s)");
            }
            foreach (var pending in pendingStarts)
                Logger.Warning($"NightSummary: LogParser — unmatched {pending.Key} start at {pending.Value:o}");
            if (meridianFlipTriggerStart.HasValue)
                Logger.Warning($"NightSummary: LogParser — unmatched MeridianFlipTrigger start at {meridianFlipTriggerStart.Value:o} (no Exiting meridian flip line found)");

            // Cross-check exposure count
            if (expectedImageCount >= 0 && parsedLightCount != expectedImageCount) {
                Logger.Warning($"NightSummary: LogParser — parsed {parsedLightCount} light exposures but Night Summary recorded {expectedImageCount} images");
            }

            // Summary logging for beta diagnostics
            Logger.Info($"NightSummary: LogParser — parsed {events.Count} timing events from {string.Join(" + ", logPaths)}");
            var failedCount    = events.Count(e => e.Details == "Failed");
            var cancelledCount = events.Count(e => e.Details == "Cancelled");
            var extraCounts    = (failedCount + cancelledCount) > 0
                ? $", failed items:{failedCount}, cancelled items:{cancelledCount}" : "";
            Logger.Info($"NightSummary: LogParser — {totalSequenceItemLines} SequenceItem starts, " +
                $"{parsedExposureCount} exposures, {parsedImageSaveCount} saves, {parsedPlateSolveCount} plate solves{extraCounts}");

            // Per-category breakdown
            var categoryCounts = events
                .Where(e => e.EventType != "Exposure")
                .GroupBy(e => e.EventType)
                .OrderByDescending(g => g.Sum(e => e.DurationSeconds))
                .Select(g => $"{g.Key}:{g.Count()}({g.Sum(e => e.DurationSeconds):F0}s)")
                .ToList();
            if (categoryCounts.Any())
                Logger.Info($"NightSummary: LogParser — overhead categories: {string.Join(", ", categoryCounts)}");

            // Log skipped items so users can report items we should add
            if (skippedItems.Any()) {
                var skippedSummary = string.Join(", ", skippedItems
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => $"{kv.Key}:{kv.Value}"));
                Logger.Info($"NightSummary: LogParser — skipped (not in allow-list): {skippedSummary}");
            }

            // Flag any suspicious events for debugging
            var negativeEvents = events.Where(e => e.DurationSeconds < 0).ToList();
            if (negativeEvents.Any())
                Logger.Warning($"NightSummary: LogParser — {negativeEvents.Count} events with negative duration (possible timestamp issue)");

            var longEvents = events.Where(e => e.DurationSeconds > 3600 && e.EventType != "Exposure").ToList();
            if (longEvents.Any()) {
                foreach (var e in longEvents)
                    Logger.Warning($"NightSummary: LogParser — unusually long event: {e.EventType} = {e.DurationSeconds:F0}s ({e.StartTime:HH:mm:ss}→{e.EndTime:HH:mm:ss})");
            }

            return events;
        }

        /// <summary>
        /// Finds the NINA log file that was active at the session start.
        /// </summary>
        /// <remarks>
        /// NINA's filename embeds the process-start timestamp once and keeps it fixed
        /// across Serilog's monthly/size-based rollovers — a rollover only appends a new
        /// period suffix (e.g. "-202607.log" -&gt; "-202608.log") to that same leading
        /// timestamp. A long-running process (e.g. an infinite-loop Advanced Sequence that
        /// never restarts NINA) can therefore have multiple log files whose filename
        /// timestamp is identical, even though they cover different, non-overlapping time
        /// ranges. Selecting by filename timestamp alone can't distinguish them and may
        /// pick a stale pre-rollover file, silently returning zero timing events for a
        /// session that's actually in the newer file.
        ///
        /// Filesystem creation time doesn't have this ambiguity — each physical file was
        /// actually created when Serilog rolled over to it — so it's used as the primary
        /// signal, with the old filename-timestamp matching kept as a fallback for the
        /// rare case creation-time metadata is missing or invalid (e.g. logs copied
        /// between machines by a hand-off tool that doesn't preserve it).
        /// </remarks>
        internal static string FindLogFile(DateTime sessionStart, string sessionId = null) {
            var logsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NINA", "Logs");

            if (!Directory.Exists(logsDir)) return null;

            // Pattern: {yyyyMMdd}-{HHmmss}-{version}.{pid}-{yyyyMM}.log
            var logFiles = FilterNinaLogFiles(Directory.GetFiles(logsDir, "*.log"));
            if (logFiles.Length == 0) return null;

            // Every NINA instance on the machine writes to this same folder, so "newest
            // file created before the session" can belong to a different instance (e.g. a
            // second NINA opened briefly to look at a sequence, 2026-10-13 report). Prefer
            // the file that actually logged this session's start, then this process's own
            // file, and only then fall back to creation-time/filename matching.
            var bySessionId = FindLogFileBySessionId(logFiles, sessionStart, sessionId);
            if (bySessionId != null) return bySessionId;

            DateTime processStart;
            using (var self = System.Diagnostics.Process.GetCurrentProcess())
                processStart = self.StartTime;
            var byPid = FindLogFileByProcessId(logFiles, sessionStart, Environment.ProcessId, processStart);
            if (byPid != null) return byPid;

            var byCreation = FindLogFileByCreationTime(logFiles, sessionStart);
            if (byCreation != null) return byCreation;

            string bestMatch = null;
            TimeSpan bestDelta = TimeSpan.MaxValue;

            foreach (var file in logFiles) {
                var fileName = Path.GetFileNameWithoutExtension(file);
                var fileTimestamp = ExtractLogFileTimestamp(fileName);
                if (fileTimestamp == null) continue;

                var delta = sessionStart - fileTimestamp.Value;
                if (delta >= TimeSpan.Zero && delta < bestDelta) {
                    bestDelta = delta;
                    bestMatch = file;
                }
            }

            return bestMatch;
        }

        /// <summary>
        /// Keeps only files named like NINA's own logs ({yyyyMMdd}-{HHmmss}-...). Other
        /// plugins write into the same Logs folder (issue #27, 2026-10-13 comment: a remote
        /// copy plugin's robocopy-{yyyyMMdd}-{HHmmss}.log), and a newer foreign file won the
        /// creation-time match, so the parser read it and found 0 events. Exposed for testing.
        /// </summary>
        internal static string[] FilterNinaLogFiles(string[] files) {
            return files
                .Where(f => Regex.IsMatch(Path.GetFileName(f), @"^\d{8}-\d{6}-.+\.log$", RegexOptions.IgnoreCase))
                .ToArray();
        }

        // Max files scanned for the session-start marker. The right file is almost always
        // the newest one, so this only bounds the cost when the marker is missing (e.g.
        // log level below Info, or a session recorded before the marker existed).
        private const int MaxSessionIdScanFiles = 10;

        /// <summary>
        /// Returns the log file containing this session's "Session started" line, searching
        /// files that existed at sessionStart, newest first. Exposed for testing. Returns
        /// null if sessionId is empty or no scanned file contains the marker.
        /// </summary>
        internal static string FindLogFileBySessionId(string[] logFiles, DateTime sessionStart, string sessionId) {
            if (string.IsNullOrWhiteSpace(sessionId)) return null;
            var marker = $"NightSummary: Session started. SessionId={sessionId}";

            var candidates = logFiles
                .Select(f => (File: f, Time: GetLogFileStartLocal(f)))
                .Where(c => c.Time.HasValue && c.Time.Value <= sessionStart)
                .OrderByDescending(c => c.Time.Value)
                .Take(MaxSessionIdScanFiles);

            foreach (var c in candidates) {
                try {
                    using var fs = new FileStream(c.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs);
                    string line;
                    while ((line = reader.ReadLine()) != null) {
                        if (line.Contains(marker, StringComparison.Ordinal)) {
                            Logger.Info($"NightSummary: LogParser — selected {c.File} (contains this session's start)");
                            return c.File;
                        }
                    }
                } catch (IOException) {
                } catch (UnauthorizedAccessException) {
                }
            }
            return null;
        }

        /// <summary>
        /// Picks the newest log file at or before sessionStart whose filename carries the
        /// given process id. Covers sessions whose start marker isn't in the log (log level
        /// below Info) when the report is built by the same NINA process that recorded it.
        /// Files created before processStart are ignored: Windows reuses process ids, so an
        /// older log with the same id belongs to a different, long-gone process.
        /// Exposed for testing. Returns null if no file matches.
        /// </summary>
        internal static string FindLogFileByProcessId(string[] logFiles, DateTime sessionStart, int processId, DateTime processStart) {
            var notBefore = processStart.AddMinutes(-1);
            var match = logFiles
                .Where(f => ExtractLogFileProcessId(Path.GetFileNameWithoutExtension(f)) == processId)
                .Select(f => (File: f, Time: GetLogFileStartLocal(f)))
                .Where(c => c.Time.HasValue && c.Time.Value >= notBefore && c.Time.Value <= sessionStart)
                .OrderByDescending(c => c.Time.Value)
                .FirstOrDefault();
            if (match.File != null)
                Logger.Info($"NightSummary: LogParser — selected {match.File} (current NINA process {processId})");
            return match.File;
        }

        /// <summary>
        /// Extracts the NINA process id from a log filename.
        /// Format: {yyyyMMdd}-{HHmmss}-{version}.{pid}-{yyyyMM} → e.g. "20261012-173627-3.2.0.9001.6988-202610" → 6988
        /// </summary>
        internal static int? ExtractLogFileProcessId(string fileNameWithoutExtension) {
            var match = Regex.Match(fileNameWithoutExtension, @"^\d{8}-\d{6}-[\d.]+?\.(\d+)(?:-\d{6})?$");
            return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                ? pid : null;
        }

        /// <summary>
        /// When a log file started being written, in local time: filesystem creation time
        /// if valid, else the timestamp embedded in the filename. Null if neither is usable.
        /// </summary>
        private static DateTime? GetLogFileStartLocal(string file) {
            try {
                var creationUtc = File.GetCreationTimeUtc(file);
                if (creationUtc > new DateTime(1980, 1, 1)) return creationUtc.ToLocalTime();
            } catch (IOException) {
            } catch (UnauthorizedAccessException) {
            }
            return ExtractLogFileTimestamp(Path.GetFileNameWithoutExtension(file));
        }

        /// <summary>
        /// Picks the log file with the latest creation time at or before sessionStart —
        /// i.e. the file that was actively being written to when the session began.
        /// Exposed for testing. Returns null if no file has usable creation-time metadata.
        /// </summary>
        internal static string FindLogFileByCreationTime(string[] logFiles, DateTime sessionStart) {
            string bestMatch = null;
            DateTime bestCreationLocal = DateTime.MinValue;

            foreach (var file in logFiles) {
                DateTime creationUtc;
                try {
                    creationUtc = File.GetCreationTimeUtc(file);
                } catch (IOException) {
                    continue;
                } catch (UnauthorizedAccessException) {
                    continue;
                }

                // Guard against missing/invalid creation-time metadata (some filesystems
                // or copy tools report an epoch/zero value when creation time isn't tracked).
                if (creationUtc <= new DateTime(1980, 1, 1)) continue;

                var creationLocal = creationUtc.ToLocalTime();
                if (creationLocal <= sessionStart && creationLocal > bestCreationLocal) {
                    bestCreationLocal = creationLocal;
                    bestMatch = file;
                }
            }

            return bestMatch;
        }

        /// <summary>
        /// Extracts the timestamp from a NINA log filename.
        /// Format: {yyyyMMdd}-{HHmmss}-{rest}.log → e.g., "20260330-212110-3.2.0.9001.13884-202603"
        /// </summary>
        internal static DateTime? ExtractLogFileTimestamp(string fileNameWithoutExtension) {
            // First 15 chars should be: yyyyMMdd-HHmmss
            if (fileNameWithoutExtension.Length < 15) return null;

            var dateTimePart = fileNameWithoutExtension.Substring(0, 15); // "20260330-212110"
            if (DateTime.TryParseExact(dateTimePart, "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var result)) {
                return result;
            }
            return null;
        }

        /// <summary>
        /// Reads the NINA version from the log header (line 3, 0-indexed).
        /// Expected format: "--------------------------Version X.Y.Z.NNNN--------------------------"
        /// </summary>
        internal static string ExtractNinaVersion(string[] lines) {
            if (lines.Length < 4) return null;
            var match = Regex.Match(lines[2], @"Version\s+([\d.]+)");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// Extracts the item name from a SequenceItem log message.
        /// Format: "Starting Category: X, Item: SwitchFilter, ..."
        /// </summary>
        private static string ExtractItemName(string message) {
            var match = Regex.Match(message, @"Item:\s*(\w+)");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// Extracts relevant details from a SequenceItem log message based on the item type.
        /// </summary>
        private static string ExtractItemDetails(string itemName, string message) {
            return itemName switch {
                "SwitchFilter" => ExtractFilterName(message),
                "MoveFocuserByTemperature" => ExtractTempCompDetails(message),
                _ => null
            };
        }

        private static string ExtractExposureDetails(string message) {
            // "Starting Category: Scheduler, Item: TakeExposure, ExposureTime 600, Gain 100, Offset 19, ImageType LIGHT, Binning 1x1"
            var match = Regex.Match(message, @"ExposureTime (\d+(?:\.\d+)?),.*?Gain (\d+)");
            if (match.Success)
                return $"Exposure {match.Groups[1].Value}s, Gain {match.Groups[2].Value}";
            return null;
        }

        private static double ExtractExposureTime(string message) {
            var match = Regex.Match(message, @"ExposureTime (\d+(?:\.\d+)?)");
            if (match.Success && double.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var seconds))
                return seconds;
            return 0;
        }

        private static double ExtractWaitForTimeSpanSeconds(string message) {
            // "Starting Category: Utility, Item: WaitForTimeSpan, Time: 60s"
            // (Also seen in older logs as `Wait: 120s` — accept either label.)
            var match = Regex.Match(message, @"(?:Time|Wait):\s*(\d+(?:\.\d+)?)s\b");
            if (match.Success && double.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var seconds))
                return seconds;
            return 0;
        }

        private static string ExtractFilterName(string message) {
            // "Starting Category: Scheduler, Item: SwitchFilter, Filter: S"
            var match = Regex.Match(message, @"Filter:\s*(\S+)");
            return match.Success ? match.Groups[1].Value : null;
        }

        private static string ExtractTempCompDetails(string message) {
            // "Starting Category: Focuser, Item: MoveFocuserByTemperature, Slope: -8.5545, Intercept 31749.69"
            var match = Regex.Match(message, @"Slope:\s*([-\d.]+),\s*Intercept\s*([-\d.]+)");
            if (match.Success)
                return $"Slope {match.Groups[1].Value}, Intercept {match.Groups[2].Value}";
            return null;
        }

        private static double ExtractImageSaveDuration(string message) {
            // "Duration Total: 00:00:10.7636414"
            var match = Regex.Match(message, @"Duration Total:\s*(\d+:\d+:[\d.]+)");
            if (match.Success && TimeSpan.TryParse(match.Groups[1].Value, out var ts))
                return ts.TotalSeconds;
            return 0;
        }

        private static string ExtractImageSaveSubTimings(string message) {
            // Extract BeforeSave, BeforeFinalizeImageSaved, FinalizeSaveTime
            var parts = new List<string>();
            var beforeSave = Regex.Match(message, @"BeforeSave:\s*(\d+:\d+:[\d.]+)");
            var beforeFinalize = Regex.Match(message, @"BeforeFinalizeImageSaved:\s*(\d+:\d+:[\d.]+)");
            var finalize = Regex.Match(message, @"FinalizeSaveTime:\s*(\d+:\d+:[\d.]+)");

            if (beforeSave.Success) parts.Add($"BeforeSave: {beforeSave.Groups[1].Value}");
            if (beforeFinalize.Success) parts.Add($"BeforeFinalize: {beforeFinalize.Groups[1].Value}");
            if (finalize.Success) parts.Add($"Finalize: {finalize.Groups[1].Value}");

            return parts.Any() ? string.Join(", ", parts) : null;
        }
    }
}
