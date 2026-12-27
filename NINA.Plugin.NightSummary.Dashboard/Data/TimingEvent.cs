using System;
using System.Text.Json.Serialization;

namespace NINA.Plugin.NightSummary.Data {
    public class TimingEvent {
        public string EventType { get; set; }
        private DateTime _startTime;
        public DateTime StartTime { get => _startTime; set { _startTime = value; StartTimeRecorded = null; } }
        // As stored, with the telescope's UTC offset (see SiteClock); null when the row has none.
        // Setting the DateTime clears it, so assign it after the DateTime.
        [JsonIgnore] public DateTimeOffset? StartTimeRecorded { get; set; }
        [JsonIgnore] public string StartTimeText => SiteClock.Text(StartTimeRecorded, StartTime);
        private DateTime _endTime;
        public DateTime EndTime { get => _endTime; set { _endTime = value; EndTimeRecorded = null; } }
        [JsonIgnore] public DateTimeOffset? EndTimeRecorded { get; set; }
        [JsonIgnore] public string EndTimeText => SiteClock.Text(EndTimeRecorded, EndTime);

        // Copy with times on the report clock (see SessionRecord.OnClock).
        internal TimingEvent OnClock(SiteClock clock) {
            var copy = (TimingEvent)MemberwiseClone();
            copy.StartTime = clock.ToReport(StartTimeRecorded, StartTime);
            copy.EndTime = clock.ToReport(EndTimeRecorded, EndTime);
            return copy;
        }

        public double DurationSeconds { get; set; }
        public string Details { get; set; }
    }
}
