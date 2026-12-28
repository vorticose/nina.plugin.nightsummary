using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NINA.Plugin.NightSummary.Data {

    /// <summary>
    /// Per-session aggregate for a target's session history (Phase 2 stats detail panel).
    /// Richer than TargetSessionHistory — includes frame counts and per-filter breakdown.
    /// </summary>
    public class TargetSessionDetail {
        public string   SessionId           { get; set; }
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
        public double   IntegrationSeconds  { get; set; }
        public int      FrameCount          { get; set; }  // all light frames (accepted + rejected)
        public int      AcceptedFrames      { get; set; }
        public double   AvgHFR              { get; set; }
        public double   AvgGuidingRMS       { get; set; }
        public List<TargetSessionFilterDetail> Filters { get; set; } = new List<TargetSessionFilterDetail>();
    }

    /// <summary>
    /// Per-filter breakdown within a single session for a target.
    /// </summary>
    public class TargetSessionFilterDetail {
        public string Filter             { get; set; }
        public double IntegrationSeconds { get; set; }
        public int    FrameCount         { get; set; }
        public int    AcceptedFrames     { get; set; }
        public double AvgHFR             { get; set; }
        public double AvgGuidingRMS      { get; set; }
    }
}
