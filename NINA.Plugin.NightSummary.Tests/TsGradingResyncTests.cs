using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Tests.Fixtures;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// Target Scheduler can reject a frame long after the session, and frames can be seconds
    /// apart. A verdict must reach the frame it was given to, and no other.
    /// </summary>
    public class TsGradingResyncTests : IDisposable {

        private const int Accepted = 1, Rejected = 2;
        private static readonly DateTime Start = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Local);

        private readonly string _root = Path.Combine(Path.GetTempPath(), "ns_grading_" + Guid.NewGuid().ToString("N"));
        private readonly string _sid = Guid.NewGuid().ToString();
        private readonly SessionDatabase _db;
        private readonly string _tsPath;

        public TsGradingResyncTests() {
            Directory.CreateDirectory(_root);
            _db = new SessionDatabase(Path.Combine(_root, "ns.sqlite"));
            _db.CreateSession(new SessionRecord { SessionId = _sid, SessionStart = Start, ProfileName = "Test" });
            _tsPath = Path.Combine(_root, "schedulerdb.sqlite");
            Ts("CREATE TABLE target (Id INTEGER PRIMARY KEY, name TEXT); INSERT INTO target VALUES (1,'M31'),(2,'M42');" +
               "CREATE TABLE acquiredimage (Id INTEGER PRIMARY KEY, targetId INTEGER, acquireddate INTEGER, filtername TEXT, gradingStatus INTEGER, metadata TEXT, rejectreason TEXT)");
        }

        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

        [Fact]
        public void ShortExposures_GetTheVerdictOfTheirOwnFile() {
            for (int i = 0; i < 6; i++) {
                Frame($"f{i}.fits", Start.AddSeconds(i * 8));
                Verdict($"f{i}.fits", Start.AddSeconds(i * 8), i == 3 ? Rejected : Accepted, i == 3 ? "HFR" : null);
            }

            Assert.Equal(6, Sync());

            Assert.Equal(new[] { true, true, true, false, true, true }, Images().Select(i => i.Accepted));
            Assert.Equal("HFR", Images()[3].RejectReason);
            Assert.Equal(0, Sync()); // nothing left to change
        }

        [Fact]
        public void RejectedLongAfterwards_IsPickedUp() {
            Frame("a.fits", Start);
            Verdict("a.fits", Start, Accepted, null);
            Sync();
            Ts($"UPDATE acquiredimage SET gradingStatus = {Rejected}, rejectreason = 'Manual review'");

            Assert.Equal(1, Sync());
            Assert.False(Images()[0].Accepted);
        }

        [Fact]
        public void RejectedByHandInNina_StaysRejected() {
            Frame("a.fits", Start);
            Verdict("a.fits", Start, Accepted, null);
            _db.UpdateImageAccepted(_sid, Start, accepted: false, rejectReason: TsGradingResync.ManualReject);

            Assert.Equal(0, Sync());
            Assert.False(Images()[0].Accepted);
        }

        [Fact]
        public void WithoutAFileName_TheNearestOfTheSameTargetIsUsed() {
            Frame("a.fits", Start.AddSeconds(40));
            Verdict(null, Start, Rejected, "wrong time");
            Verdict(null, Start.AddSeconds(41), Rejected, "wrong target", targetId: 2);
            Verdict(null, Start.AddSeconds(42), Accepted, null);

            Assert.Equal(1, Sync());
            Assert.True(Images()[0].Accepted);
            Assert.Equal(Accepted, Images()[0].GradingStatus);
        }

        // Their Timestamp is the save time, which is where the next frame starts.
        [Fact]
        public void FramesFromBeforeTheFileWasRecorded_AreLeftAlone() {
            Frame(null, Start.AddSeconds(300));
            Verdict("b.fits", Start.AddSeconds(302), Rejected, "HFR");

            Assert.Equal(0, Sync());
            Assert.True(Images()[0].Accepted);
        }

        private int Sync() => TsGradingResync.Sync(_db, new TargetSchedulerDatabase(_tsPath), _sid, Start.AddMinutes(-1), Start.AddHours(8), Images());
        private List<ImageRecord> Images() => _db.GetImagesForSession(_sid).OrderBy(i => i.Timestamp).ToList();

        private void Frame(string? file, DateTime at) {
            var img = TestDataFactory.MakeImage(_sid, target: "M31", filter: "L", timestamp: at);
            img.FilePath = file == null ? null : @"C:\images\" + file;
            img.GradingStatus = -1;
            _db.SaveImageRecord(img);
        }

        private void Verdict(string? file, DateTime at, int status, string? reason, int targetId = 1) {
            using var conn = new SQLiteConnection($"Data Source={_tsPath};Version=3;");
            conn.Open();
            using var cmd = new SQLiteCommand("INSERT INTO acquiredimage (targetId, acquireddate, filtername, gradingStatus, metadata, rejectreason) VALUES (@t,@d,'L',@s,@m,@r)", conn);
            cmd.Parameters.AddWithValue("@t", targetId);
            cmd.Parameters.AddWithValue("@d", new DateTimeOffset(at).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("@s", status);
            cmd.Parameters.AddWithValue("@m", file == null ? "{}" : JsonSerializer.Serialize(new { FileName = @"C:\images\" + file }));
            cmd.Parameters.AddWithValue("@r", (object?)reason ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        private void Ts(string sql) {
            using var conn = new SQLiteConnection($"Data Source={_tsPath};Version=3;");
            conn.Open();
            using var cmd = new SQLiteCommand(sql, conn);
            cmd.ExecuteNonQuery();
        }
    }
}
