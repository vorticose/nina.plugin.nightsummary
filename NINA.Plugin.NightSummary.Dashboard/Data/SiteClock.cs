using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NINA.Plugin.NightSummary.Data {
    /// <summary>
    /// The telescope's own clock for one session.
    ///
    /// Every timestamp is stored with the UTC offset the telescope PC had at that moment
    /// ("2026-12-26T18:38:30.1107192-06:00"). A plain DateTime cannot carry that offset:
    /// parsing the text moves it to the time zone of whichever machine is reading, so a
    /// Companion in another zone used to print its own clock. The record classes keep the
    /// parsed DateTime (the true instant, used for matching and sorting) and, next to it,
    /// the recorded value with its offset (used for everything that is shown).
    ///
    /// A report works on "report time": the clock the telescope showed at session start,
    /// running on without jumps. Differences between two report times are therefore true
    /// durations even on the night the clocks change; Show() turns a report time into what
    /// the telescope's clock really said.
    /// </summary>
    public sealed class SiteClock {
        private readonly TimeSpan _offset;
        private readonly TimeSpan _laterOffset;
        private readonly DateTimeOffset? _change;   // first instant on _laterOffset; null on a normal night

        private SiteClock(TimeSpan offset, DateTimeOffset? change, TimeSpan laterOffset) {
            _offset      = offset;
            _change      = change;
            _laterOffset = laterOffset;
        }

        /// <summary>
        /// Builds the clock from the recorded session start and the other timestamps recorded
        /// that night. Returns null when the start has no offset (rows from hand-made or very
        /// old databases): callers then keep treating times as this machine's local time.
        /// </summary>
        public static SiteClock? From(DateTimeOffset? start, IEnumerable<DateTimeOffset?> others) {
            if (start == null) return null;
            var offset = start.Value.Offset;
            var last   = start.Value;
            foreach (var t in others.Where(t => t.HasValue && t.Value > start.Value).Select(t => t!.Value).OrderBy(t => t)) {
                if (t.Offset != offset)
                    return new SiteClock(offset, ChangeBetween(last, t, offset), t.Offset);
                last = t;
            }
            return new SiteClock(offset, null, offset);
        }

        // Clocks change on a full hour, nearly always at 02:00, so take the full hour nearest
        // to 02:00 between the last timestamp on the old offset and the first on the new one.
        private static DateTimeOffset ChangeBetween(DateTimeOffset last, DateTimeOffset first, TimeSpan offset) {
            DateTimeOffset? best = null;
            double bestDistance = double.MaxValue;
            for (var hour = new DateTimeOffset(last.Year, last.Month, last.Day, last.Hour, 0, 0, offset).AddHours(1);
                 hour <= first; hour = hour.AddHours(1)) {
                var distance = Math.Abs(hour.TimeOfDay.TotalHours - 2);
                if (distance < bestDistance) { best = hour; bestDistance = distance; }
            }
            return best ?? first;
        }

        /// <summary>Report time now.</summary>
        public DateTime Now => DateTimeOffset.UtcNow.ToOffset(_offset).DateTime;

        /// <summary>Report time of an instant.</summary>
        public DateTime ToReport(DateTimeOffset instant) => instant.ToOffset(_offset).DateTime;

        /// <summary>
        /// Report time of a record's timestamp. Uses the recorded value when there is one, else
        /// the DateTime (times set in memory on the telescope PC). An unset time stays unset.
        /// </summary>
        public DateTime ToReport(DateTimeOffset? recorded, DateTime time) =>
            recorded.HasValue ? ToReport(recorded.Value)
            : time == DateTime.MinValue ? time
            : ToReport(new DateTimeOffset(time));

        /// <summary>
        /// Gives an offset to a wall-clock time that was stored without one. In the hour that
        /// occurs twice when clocks go back, the first pass is assumed.
        /// </summary>
        public DateTimeOffset Stamp(DateTime wallClock) {
            var early = new DateTimeOffset(DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified), _offset);
            return _change == null || early < _change.Value
                ? early
                : new DateTimeOffset(early.DateTime, _laterOffset);
        }

        internal DateTime ShowCore(DateTime reportTime) =>
            _change.HasValue && reportTime >= ToReport(_change.Value) ? reportTime + (_laterOffset - _offset) : reportTime;

        internal DateTime UtcCore(DateTime reportTime) => DateTime.SpecifyKind(reportTime - _offset, DateTimeKind.Utc);

        // ── Reading and writing the stored text ───────────────────────────────

        /// <summary>
        /// The recorded value with its offset, or null when the text is missing or has no offset.
        /// </summary>
        public static DateTimeOffset? ParseRecorded(object? dbValue) {
            if (dbValue == null || dbValue == DBNull.Value) return null;
            var text = dbValue.ToString();
            if (string.IsNullOrEmpty(text)) return null;
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
                || time.Kind == DateTimeKind.Unspecified) return null;
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var recorded)
                ? recorded : null;
        }

        /// <summary>ISO text for JSON: as recorded, else the DateTime's own round-trip form.</summary>
        internal static string Text(DateTimeOffset? recorded, DateTime time) =>
            recorded.HasValue && time.Kind != DateTimeKind.Utc
                ? recorded.Value.ToString("o", CultureInfo.InvariantCulture)
                : time.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>The telescope's wall-clock date and time, for labels.</summary>
        internal static DateTime WallClock(DateTimeOffset? recorded, DateTime time) => recorded?.DateTime ?? time;
    }

    /// <summary>
    /// Lets report code use a clock that may be null; null means "this machine's local time".
    /// </summary>
    internal static class SiteClockExtensions {
        /// <summary>What the telescope's clock said at this report time.</summary>
        public static DateTime Show(this SiteClock? clock, DateTime reportTime) => clock?.ShowCore(reportTime) ?? reportTime;

        /// <summary>The true instant of this report time.</summary>
        public static DateTime Utc(this SiteClock? clock, DateTime reportTime) => clock?.UtcCore(reportTime) ?? reportTime.ToUniversalTime();
    }
}
