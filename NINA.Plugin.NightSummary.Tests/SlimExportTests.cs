using Microsoft.Data.Sqlite;
using NINA.Plugin.NightSummary.Server;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// A companion sync sends the Target Scheduler database without its thumbnails. Copying all of
    /// it first, only to delete them, stalled NINA for seconds while it was imaging.
    /// </summary>
    public class SlimExportTests : IDisposable {

        private readonly string _root = Path.Combine(Path.GetTempPath(), "ns_slim_" + Guid.NewGuid().ToString("N"));
        private string Src => Path.Combine(_root, "schedulerdb.sqlite");
        private string Out(string n) => Path.Combine(_root, n + ".sqlite");

        public SlimExportTests() {
            Directory.CreateDirectory(_root);
            Exec(Src, @"PRAGMA foreign_keys=OFF; PRAGMA user_version=23;
                CREATE TABLE `acquiredimage` (`Id` INTEGER NOT NULL, `targetId` INTEGER NOT NULL, metadata TEXT, FOREIGN KEY(targetId) REFERENCES target(Id), PRIMARY KEY(`Id`));
                CREATE TABLE `target` (`Id` INTEGER NOT NULL, name TEXT NOT NULL, ra REAL, PRIMARY KEY(`Id`));
                CREATE TABLE `imagedata` (`Id` INTEGER NOT NULL, imagedata BLOB, acquiredimageid INTEGER, FOREIGN KEY(acquiredimageid) REFERENCES acquiredimage(Id), PRIMARY KEY(`Id`));
                CREATE TABLE ""odd """" name"" (a INTEGER PRIMARY KEY AUTOINCREMENT, b);
                CREATE TABLE log (what TEXT);
                CREATE INDEX ix_target ON acquiredimage(targetId);
                CREATE VIEW named AS SELECT a.Id, t.name FROM acquiredimage a JOIN target t ON t.Id = a.targetId;
                CREATE TRIGGER noted AFTER INSERT ON target BEGIN INSERT INTO log VALUES ('added ' || new.name); END;
                INSERT INTO target VALUES (1,'M31',0.71),(2,'O''Neill Ø 星',NULL);
                INSERT INTO acquiredimage SELECT value, 1 + value % 2, 'meta ' || value FROM (WITH RECURSIVE n(value) AS (SELECT 1 UNION ALL SELECT value+1 FROM n WHERE value < 200) SELECT value FROM n);
                INSERT INTO imagedata SELECT Id, randomblob(40000), Id FROM acquiredimage;
                INSERT INTO ""odd """" name"" (b) VALUES (x'00ff'),(NULL),(1.5); DELETE FROM ""odd """" name"" WHERE a = 3;");
        }

        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

        [Fact]
        public void EverythingButTheThumbnailsIsCopied() {
            DashboardServer.CopyWithoutRowsOf(Src, Out("a"), "imagedata");

            Assert.Equal(Schema(Src), Schema(Out("a")));
            foreach (var t in new[] { "acquiredimage", "target", "odd \"\" name", "log", "sqlite_sequence" })
                Assert.Equal(Rows(Src, $"SELECT * FROM \"{t}\""), Rows(Out("a"), $"SELECT * FROM \"{t}\""));
            Assert.Equal(new[] { "0" }, Rows(Out("a"), "SELECT count(*) FROM imagedata"));
            Assert.Equal(new[] { "23" }, Rows(Out("a"), "PRAGMA user_version"));
            Assert.Equal(new[] { "ok" }, Rows(Out("a"), "PRAGMA integrity_check"));
            Assert.Equal(new[] { "200" }, Rows(Out("a"), "SELECT count(*) FROM named"));
        }

        [Fact]
        public void TheCopyIsSmall_AndTheSourceUntouched() {
            var before = File.ReadAllBytes(Src);
            DashboardServer.CopyWithoutRowsOf(Src, Out("a"), "imagedata");
            Assert.True(new FileInfo(Out("a")).Length < before.Length / 20);
            Assert.Equal(before, File.ReadAllBytes(Src));
        }

        // The companion skips the download when the bytes are the same.
        [Fact]
        public void SameContentGivesTheSameBytes_AndAChangeDoesNot() {
            DashboardServer.CopyWithoutRowsOf(Src, Out("a"), "imagedata");
            Exec(Src, "INSERT INTO imagedata VALUES (900, randomblob(5000), 1)");
            DashboardServer.CopyWithoutRowsOf(Src, Out("b"), "imagedata");
            Exec(Src, "UPDATE acquiredimage SET metadata = 'graded' WHERE Id = 7");
            DashboardServer.CopyWithoutRowsOf(Src, Out("c"), "imagedata");

            Assert.Equal(File.ReadAllBytes(Out("a")), File.ReadAllBytes(Out("b")));
            Assert.NotEqual(File.ReadAllBytes(Out("a")), File.ReadAllBytes(Out("c")));
        }

        [Fact]
        public void WhileTargetSchedulerIsWriting_TheCopyIsFromBeforeThatWrite() {
            using var writer = new SqliteConnection($"Data Source={Src};Pooling=False");
            writer.Open();
            using var tx = writer.BeginTransaction();
            using (var cmd = writer.CreateCommand()) { cmd.Transaction = tx; cmd.CommandText = "UPDATE target SET name = 'half done'"; cmd.ExecuteNonQuery(); }

            DashboardServer.CopyWithoutRowsOf(Src, Out("a"), "imagedata");
            tx.Commit();

            Assert.Contains("1|M31|0.71", Rows(Out("a"), "SELECT * FROM target"));
        }

        [Fact]
        public void ComputedColumnsAreCopied() {
            Exec(Src, "CREATE TABLE computed (a INTEGER, b INTEGER GENERATED ALWAYS AS (a * 2) STORED, c TEXT); INSERT INTO computed (a, c) VALUES (4, 'x')");
            DashboardServer.CopyWithoutRowsOf(Src, Out("a"), "imagedata");
            Assert.Equal(new[] { "4|8|x" }, Rows(Out("a"), "SELECT a, b, c FROM computed"));
        }

        // A full-text table brings its own helper tables, which cannot be created one by one.
        [Fact]
        public void SchemaTheDirectCopyCannotRecreate_FallsBackToTheWholeDatabase() {
            Exec(Src, "CREATE VIRTUAL TABLE notes USING fts5(body); INSERT INTO notes VALUES ('thin clouds after midnight')");
            Assert.ThrowsAny<SqliteException>(() => DashboardServer.CopyWithoutRowsOf(Src, Out("a"), "imagedata"));

            DashboardServer.SnapshotWithoutRowsOf(Src, Out("b"), "imagedata", null);

            Assert.Equal(new[] { "thin clouds after midnight" }, Rows(Out("b"), "SELECT body FROM notes WHERE notes MATCH 'clouds'"));
            Assert.Equal(new[] { "200" }, Rows(Out("b"), "SELECT count(*) FROM acquiredimage"));
            Assert.Equal(new[] { "0" }, Rows(Out("b"), "SELECT count(*) FROM imagedata"));
        }

        private static List<string> Schema(string db) => Rows(db, "SELECT type, name, tbl_name, sql FROM sqlite_master ORDER BY type, name");

        private static List<string> Rows(string db, string sql) {
            using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            var rows = new List<string>();
            while (r.Read())
                rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null"
                    : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            return rows;
        }

        private static void Exec(string db, string sql) {
            using var conn = new SqliteConnection($"Data Source={db};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }
}
