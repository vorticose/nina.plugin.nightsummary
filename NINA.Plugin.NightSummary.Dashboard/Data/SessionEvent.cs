using System;
using System.Text.Json.Serialization;

namespace NINA.Plugin.NightSummary.Data {
    public class SessionEvent {
        public int Id { get; set; }
        public string SessionId { get; set; }
        private DateTime _timestamp;
        public DateTime Timestamp { get => _timestamp; set { _timestamp = value; TimestampRecorded = null; } }
        // As stored, with the telescope's UTC offset (see SiteClock); null when the row has none.
        // Setting the DateTime clears it, so assign it after the DateTime.
        [JsonIgnore] public DateTimeOffset? TimestampRecorded { get; set; }
        [JsonIgnore] public string TimestampText => SiteClock.Text(TimestampRecorded, Timestamp);

        // Copy with times on the report clock (see SessionRecord.OnClock).
        internal SessionEvent OnClock(SiteClock clock) {
            var copy = (SessionEvent)MemberwiseClone();
            copy.Timestamp = clock.ToReport(TimestampRecorded, Timestamp);
            return copy;
        }

        // EventType values: "RoofOpen", "RoofClosed", "AutoFocus", "MeridianFlip"
        public string EventType   { get; set; }
        public string Description { get; set; }

        // AutoFocus enrichment; null for non-AF events or if data unavailable
        public bool?   AfSucceeded { get; set; }
        public double? AfHfr       { get; set; }
    }
}
