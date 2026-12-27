using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NINA.Plugin.NightSummary.Data {
    /// <summary>
    /// Represents a single imaging session (one night).
    /// Groups all ImageRecords taken during that session.
    /// </summary>
    public class SessionRecord {
        // Primary key for SQLite
        public int Id { get; set; }

        // Unique identifier shared with ImageRecord.SessionId
        // so we can query all images belonging to this session
        public string SessionId { get; set; }

        // When the sequence started and ended
        private DateTime _sessionStart;
        public DateTime SessionStart { get => _sessionStart; set { _sessionStart = value; SessionStartRecorded = null; } }
        // As stored, with the telescope's UTC offset (see SiteClock); null when the row has none.
        // Setting the DateTime clears it, so assign it after the DateTime.
        [JsonIgnore] public DateTimeOffset? SessionStartRecorded { get; set; }
        [JsonIgnore] public string SessionStartText => SiteClock.Text(SessionStartRecorded, SessionStart);
        private DateTime _sessionEnd;
        public DateTime SessionEnd { get => _sessionEnd; set { _sessionEnd = value; SessionEndRecorded = null; } }
        [JsonIgnore] public DateTimeOffset? SessionEndRecorded { get; set; }
        [JsonIgnore] public string SessionEndText => SiteClock.Text(SessionEndRecorded, SessionEnd);
        // True length, also on the night the clocks change.
        [JsonIgnore] public TimeSpan Duration => SessionStartRecorded.HasValue && SessionEndRecorded.HasValue
            ? SessionEndRecorded.Value - SessionStartRecorded.Value : SessionEnd - SessionStart;

        // Copy with both times on the report clock. Recorded values are dropped: from here on
        // the DateTimes are the telescope's clock, not instants in this machine's zone.
        internal SessionRecord OnClock(SiteClock clock) {
            var copy = (SessionRecord)MemberwiseClone();
            copy.SessionStart = clock.ToReport(SessionStartRecorded, SessionStart);
            copy.SessionEnd   = clock.ToReport(SessionEndRecorded, SessionEnd);
            return copy;
        }

        // NINA profile active during this session
        public string ProfileName { get; set; }

        // Overall session notes - we can populate this
        // with a summary string once the session ends
        public string Notes { get; set; }

        // Whether the end of session report was successfully sent
        public bool ReportSent { get; set; }

        // True when SessionEnd was recovered from last recorded activity because
        // NINA closed/crashed before the End Session instruction ran, rather than
        // set by a real End instruction run. Drives the "estimated end time" report
        // notice and the dashboard's recovered-session badge.
        public bool AutoFinalized { get; set; }

        // Camera hardware info captured from the first image of the session.
        // Used to compute FOV for the sky survey thumbnail.
        public int    CamXSize         { get; set; }
        public int    CamYSize         { get; set; }
        public double PixelSizeMicrons { get; set; }
        public double FocalLengthMm    { get; set; }

        // Number of exposures skipped/aborted during the session
        public int SkippedExposures { get; set; }

        // Equipment names captured at session start/end
        public string CameraName        { get; set; }
        public string TelescopeName     { get; set; }
        public string MountName         { get; set; }
        public string FilterWheelName   { get; set; }
        public string FocuserName       { get; set; }
        public string RotatorName       { get; set; }
        public string GuiderName        { get; set; }
        public string DomeName          { get; set; }
        public string FlatDeviceName    { get; set; }
        public string SafetyMonitorName { get; set; }
        public string WeatherName       { get; set; }
        public string SwitchName        { get; set; }

        // In-memory aggregates. NOT persisted. Two methods fill them with DIFFERENT
        // predicates; do not reuse one for the other:
        //   GetRecentSessions / GetSessionsByDateRange (plugin dropdown):
        //     not-rejected (Accepted=1 OR GradingStatus=0), ALL image types.
        //   GetAllSessionsWithListAggregates (dashboard GET /api/sessions):
        //     LIGHT (or empty ImageType) for ImageCount / TargetNames / avgs;
        //     CountsAsAccepted lights for IntegrationSeconds; avgs are metric > 0
        //     including rejected lights. GetAllSessions() leaves these at 0.
        public int    ImageCount         { get; set; }
        public int    TargetCount        { get; set; }
        public double IntegrationSeconds { get; set; }

        // First-seen LIGHT target names. Filled only by GetAllSessionsWithListAggregates.
        public List<string> TargetNames { get; set; } = new List<string>();

        // LIGHT rows with metric > 0 (rejected included). List method only.
        public double AvgHfr     { get; set; }
        public double AvgFwhm    { get; set; }
        public double AvgGuiding { get; set; }

        // Display string for session picker dropdown.
        // Always includes counts so zero-image sessions render as "0 targets, 0 images, 0m"
        // rather than a truncated label that breaks dropdown alignment.
        public string DisplayLabel {
            get {
                var baseLabel = $"{SiteClock.WallClock(SessionStartRecorded, SessionStart):yyyy-MM-dd  HH:mm}  —  {ProfileName}";
                var hours   = (int)(IntegrationSeconds / 3600);
                var minutes = (int)((IntegrationSeconds % 3600) / 60);
                var duration = hours > 0 ? $"{hours}h{minutes:D2}m" : $"{minutes}m";
                var targetWord = TargetCount == 1 ? "target" : "targets";
                var imageWord  = ImageCount  == 1 ? "image"  : "images";
                return $"{baseLabel}  —  {TargetCount} {targetWord}, {ImageCount} {imageWord}, {duration}";
            }
        }
    }
}