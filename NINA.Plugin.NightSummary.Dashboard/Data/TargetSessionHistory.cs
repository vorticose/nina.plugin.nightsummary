using System;
using System.Text.Json.Serialization;

namespace NINA.Plugin.NightSummary.Data {
    public class TargetSessionHistory {
        private DateTime _sessionStart;
        public DateTime SessionStart { get => _sessionStart; set { _sessionStart = value; SessionStartRecorded = null; } }
        // As stored, with the telescope's UTC offset (see SiteClock); null when the row has none.
        // Setting the DateTime clears it, so assign it after the DateTime.
        [JsonIgnore] public DateTimeOffset? SessionStartRecorded { get; set; }
        public double   IntegrationSeconds { get; set; }
        public double   AvgHFR            { get; set; }
        public double   AvgFWHM           { get; set; }
        public double   AvgGuidingRMS     { get; set; }
    }
}
