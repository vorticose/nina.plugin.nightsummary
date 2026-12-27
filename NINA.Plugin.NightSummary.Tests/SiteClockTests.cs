using Microsoft.Data.Sqlite;
using NINA.Plugin.NightSummary.Dashboard.Adapters;
using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Reporting;
using NINA.Plugin.NightSummary.Tests.Fixtures;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    // Every date and time shown must be the telescope's own clock, wherever the report or the
    // API runs. The offsets below are far apart (Texas, South Australia), so at least one of
    // them is foreign to any machine that runs these tests; no test needs a time zone change.
    public class SiteClockTests : IDisposable {

        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ns_site_{Guid.NewGuid():N}.sqlite");

        public void Dispose() {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }

        private static DateTimeOffset T(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

        // Minimal database as the telescope PC writes it: offsets on sessions, frames and events,
        // none on timing rows (the form used before v3.4.0).
        private SqliteSessionReader Reader(string start, string end, IEnumerable<string> frames, IEnumerable<(string start, string end)>? timing = null) {
            using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
            conn.Open();
            void Run(string sql, params object[] values) {
                using var cmd = new SqliteCommand(sql, conn);
                for (int i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$" + i, values[i]);
                cmd.ExecuteNonQuery();
            }
            Run("CREATE TABLE Sessions (Id INTEGER PRIMARY KEY, SessionId TEXT, SessionStart TEXT, SessionEnd TEXT, ProfileName TEXT)");
            Run("CREATE TABLE Images (Id INTEGER PRIMARY KEY, SessionId TEXT, Timestamp TEXT, TargetName TEXT, Filter TEXT, ExposureDuration REAL, HFR REAL, FWHM REAL, GuidingRMSTotal REAL, " +
                "Accepted INTEGER, GradingStatus INTEGER, ImageType TEXT, RaHours REAL, DecDegrees REAL)");
            Run("CREATE TABLE SessionEvents (Id INTEGER PRIMARY KEY, SessionId TEXT, Timestamp TEXT, EventType TEXT, Description TEXT)");
            Run("CREATE TABLE SessionTimingEvents (Id INTEGER PRIMARY KEY, SessionId TEXT, EventType TEXT, StartTime TEXT, EndTime TEXT, DurationSeconds REAL, Details TEXT)");
            Run("INSERT INTO Sessions (SessionId, SessionStart, SessionEnd, ProfileName) VALUES ('s', $0, $1, 'P')", start, end);
            foreach (var f in frames)
                Run("INSERT INTO Images (SessionId, Timestamp, TargetName, Filter, ExposureDuration, HFR, Accepted) VALUES ('s', $0, 'M 1', 'L', 600, 2.0, 1)", f);
            foreach (var t in timing ?? Array.Empty<(string, string)>())
                Run("INSERT INTO SessionTimingEvents (SessionId, EventType, StartTime, EndTime, DurationSeconds) VALUES ('s', 'Dither', $0, $1, 60)", t.start, t.end);
            return new SqliteSessionReader($"Data Source={_dbPath};Mode=ReadOnly");
        }

        private static Task<string> Report(SqliteSessionReader reader) => TestDeps.NewReportGenerator().GenerateHtmlReport(new ReportData {
            Session        = reader.GetSession("s")!,
            Images         = reader.GetImagesForSession("s"),
            Events         = reader.GetEventsForSession("s"),
            TimingEvents   = reader.GetTimingEventsForSession("s"),
            TsData         = new List<TsTargetData>(),
            SessionHistory = new Dictionary<string, List<TargetSessionHistory>>(),
            CumulativeIntegrationSeconds = new Dictionary<string, double>()
        });

        [Theory]
        [InlineData("-06:00")]
        [InlineData("+10:30")]
        public async Task Report_ShowsTheTelescopesClock(string offset) {
            var reader = Reader("2026-12-26T18:38:30.1107192" + offset, "2026-12-27T04:19:28.0725301" + offset,
                new[] { "2026-12-26T19:08:00.0000000" + offset, "2026-12-26T19:20:00.0000000" + offset });

            var html = await Report(reader);

            Assert.Contains("<strong>Session Date:</strong> 2026-12-26<", html);
            Assert.Contains("<strong>Session Start:</strong> 18:38:30 ", html);
            Assert.Contains("<strong>Session End:</strong> 04:19:28<", html);
            Assert.Contains("<strong>Duration:</strong> 9.7 hours<", html);
            Assert.Contains("Start: 19:08 ", html);
            Assert.Contains("End: 19:30<", html);
        }

        [Theory]
        [InlineData("2026-12-26T18:38:30.1107192-06:00")]
        [InlineData("2026-12-26T18:38:30.1107192+10:30")]
        [InlineData("2026-12-26T18:38:30.1107192")]     // no offset stored: passed on unchanged
        [InlineData("2026-12-26T18:38:30.1107192Z")]
        public void Reader_KeepsTheRecordedText(string stored) {
            var reader = Reader(stored, stored, new[] { stored });

            Assert.Equal(stored, reader.GetSession("s")!.SessionStartText);
            Assert.Equal(stored, reader.GetAllSessionsWithListAggregates().Single().SessionEndText);
            Assert.Equal(stored, reader.GetImagesForSession("s").Single().TimestampText);
            Assert.Equal(stored, reader.GetTargetDetails().Single().LastSessionStartText);
            Assert.Equal(stored, reader.GetSessionsForTarget("M 1").Single().SessionStartText);
        }

        [Fact]
        public void Reader_StillReturnsTheTrueInstant() {
            var frame = Reader("2026-12-26T18:38:30.0000000+10:30", "2026-12-27T04:00:00.0000000+10:30",
                new[] { "2026-12-26T19:08:00.0000000+10:30" }).GetImagesForSession("s").Single();
            Assert.Equal(new DateTime(2026, 12, 26, 8, 38, 0, DateTimeKind.Utc), frame.Timestamp.ToUniversalTime());
        }

        [Theory]
        [InlineData("-06:00")]
        [InlineData("+10:30")]
        public void TimingRowsWithoutOffset_LineUpWithFrames(string offset) {
            var reader = Reader("2026-12-26T18:00:00.0000000" + offset, "2026-12-27T04:00:00.0000000" + offset,
                new[] { "2026-12-26T19:08:00.0000000" + offset },
                new[] { ("2026-12-26T19:08:00.0000000", "2026-12-26T19:09:00.0000000") });

            var timing = reader.GetTimingEventsForSession("s").Single();

            Assert.Equal(reader.GetImagesForSession("s").Single().Timestamp, timing.StartTime);
            Assert.Equal("2026-12-26T19:08:00.0000000" + offset, timing.StartTimeText);
            Assert.Equal("2026-12-26T19:09:00.0000000" + offset, timing.EndTimeText);
        }

        [Fact]
        public async Task ClockChangeNight_KeepsTrueDurationAndRecordedClock() {
            // Clocks go back at 02:00: 19:00 to 06:00 is twelve hours, not eleven.
            var frames = Enumerable.Range(0, 58).Select(i => T("2026-10-31T19:06:00-05:00").AddMinutes(i * 12))
                .Select(t => t < T("2026-11-01T02:00:00-05:00") ? t : t.ToOffset(TimeSpan.FromHours(-6)))
                .Select(t => t.ToString("o", CultureInfo.InvariantCulture)).ToList();
            var reader = Reader("2026-10-31T19:00:00.0000000-05:00", "2026-11-01T06:00:00.0000000-06:00", frames,
                new[] { ("2026-10-31T20:00:00.0000000", "2026-10-31T20:01:00.0000000"),
                        ("2026-11-01T04:00:00.0000000", "2026-11-01T04:01:00.0000000") });

            var html = await Report(reader);

            Assert.Contains("<strong>Session End:</strong> 06:00:00<", html);
            Assert.Contains("<strong>Duration:</strong> 12.0 hours<", html);
            Assert.Contains("End: 05:40<", html);                       // last frame 05:30 on the new clock
            Assert.Equal(TimeSpan.FromHours(12), reader.GetSession("s")!.Duration);
            var timing = reader.GetTimingEventsForSession("s");
            Assert.EndsWith("-05:00", timing[0].StartTimeText);         // before the change
            Assert.EndsWith("-06:00", timing[1].StartTimeText);         // after it
        }

        [Fact]
        public void PreviousSessions_AreComparedAsInstants() {
            // As text "2026-11-01T01:50-05:00" sorts after "2026-11-01T01:10-06:00", but it came first.
            var reader = Reader("2026-11-01T01:10:00.0000000-06:00", "2026-11-01T05:00:00.0000000-06:00", new[] { "2026-11-01T01:20:00.0000000-06:00" });
            using (var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False")) {
                conn.Open();
                foreach (var (id, start) in new[] { ("before", "2026-11-01T01:50:00.0000000-05:00"), ("after", "2026-11-01T19:00:00.0000000-06:00") }) {
                    using var cmd = new SqliteCommand("INSERT INTO Sessions (SessionId, SessionStart) VALUES ($id, $start); " +
                        "INSERT INTO Images (SessionId, Timestamp, TargetName, Filter, ExposureDuration, Accepted) VALUES ($id, $start, 'M 1', 'L', 300, 1)", conn);
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$start", start);
                    cmd.ExecuteNonQuery();
                }
            }

            Assert.Equal(T("2026-11-01T01:50:00-05:00"), Assert.Single(reader.GetSessionHistoryForTarget("M 1", "s")).SessionStartRecorded);
            Assert.Equal(300, reader.GetSessionHistoryAggregateForTarget("M 1", "s").TotalIntegrationSeconds);
            Assert.Equal(1200, reader.GetSessionHistoryAggregateForTarget("M 1", "").TotalIntegrationSeconds);
        }

        [Fact]
        public void ReplacingATime_DropsTheRecordedValue() {
            // FinalizeOrphanedSession sets SessionEnd on a session it has just read.
            var session = Reader("2026-12-26T18:00:00.0000000+10:30", "2026-12-26T18:00:00.0000000+10:30", Array.Empty<string>()).GetSession("s")!;
            var end = new DateTime(2026, 12, 27, 3, 0, 0, DateTimeKind.Local);
            session.SessionEnd = end;
            Assert.Null(session.SessionEndRecorded);
            Assert.Equal(end.ToString("o"), session.SessionEndText);
        }

        [Fact]
        public void RecordedValues_StayOutOfTheInProcessApi() {
            // NightSummaryApi serializes these classes as they are; its shape must not grow.
            var reader = Reader("2026-12-26T18:00:00.0000000-06:00", "2026-12-27T03:00:00.0000000-06:00", new[] { "2026-12-26T19:00:00.0000000-06:00" });
            var json = JsonSerializer.Serialize(new object[] { reader.GetSession("s")!, reader.GetImagesForSession("s").Single() });
            Assert.DoesNotContain("Recorded", json);
            Assert.DoesNotContain("SessionStartText", json);
            Assert.DoesNotContain("TimestampText", json);
            Assert.DoesNotContain("Duration\":\"", json);
        }

        [Fact]
        public void NoOffsetRecorded_LeavesReportDataAlone() {
            var data = TestDataFactory.MakeReportData();
            Assert.Same(data, data.OnSiteClock());
        }
    }
}
