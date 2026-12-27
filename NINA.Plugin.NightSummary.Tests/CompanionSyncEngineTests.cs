using NINA.Plugin.NightSummary.Companion;
using NINA.Plugin.NightSummary.Companion.Adapters;
using NINA.Plugin.NightSummary.Companion.Sync;
using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Dashboard.Abstractions;
using NINA.Plugin.NightSummary.Server;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// End-to-end SyncEngine tests. Each test spins up a real DashboardServer
    /// (acting as the primary), drives the SyncEngine (acting as the companion)
    /// against it, and inspects the resulting data dir on disk.
    ///
    /// What we are guarding:
    ///   - DB pulled via VACUUM INTO + atomic replace
    ///   - Reports zip extracted faithfully (paths, mtimes preserved)
    ///   - Subsequent syncs detect orphans deleted on primary and remove them locally
    ///   - last_synced.json round-trips
    ///   - Auth wired correctly (without bearer key, sync fails)
    ///   - TS DB absent on primary → 404 → sync still succeeds
    /// </summary>
    public class CompanionSyncEngineTests : IAsyncLifetime {

        private string _primaryRoot   = null!;
        private string _companionRoot = null!;
        private string _primaryDb     = null!;
        private string _tokenStorePath = null!;
        private CompanionTokenStore _tokenStore = null!;
        private DashboardServer _primary = null!;
        private int _primaryPort;
        private const string Token = "SYNCTEST16CHARS!";

        public async Task InitializeAsync() {
            var stamp = Guid.NewGuid().ToString("N");
            _primaryRoot   = Path.Combine(Path.GetTempPath(), $"ns_sync_primary_{stamp}");
            _companionRoot = Path.Combine(Path.GetTempPath(), $"ns_sync_companion_{stamp}");
            Directory.CreateDirectory(Path.Combine(_primaryRoot, "reports"));
            Directory.CreateDirectory(_companionRoot);
            _primaryDb = Path.Combine(_primaryRoot, "nightsummary.sqlite");

            using (var conn = new SQLiteConnection($"Data Source={_primaryDb};Version=3;")) {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE thing (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO thing (name) VALUES ('alpha'),('beta');"
                                + "CREATE TABLE Sessions (SessionId TEXT); CREATE TABLE Images (SessionId TEXT);";
                cmd.ExecuteNonQuery();
            }

            // Seed three report files including one in a livestack subdir
            var reports = Path.Combine(_primaryRoot, "reports");
            File.WriteAllText(Path.Combine(reports, "session-1.html"), "<html>1</html>");
            File.WriteAllText(Path.Combine(reports, "session-1.settings.json"), "{}");
            var ls = Path.Combine(reports, "session-1", "livestack");
            Directory.CreateDirectory(ls);
            File.WriteAllText(Path.Combine(ls, "livestack.json"), "{ \"v\": 1 }");

            _tokenStorePath = Path.Combine(_primaryRoot, "companion_tokens.json");
            _tokenStore = new CompanionTokenStore(_tokenStorePath);
            var paired = _tokenStore.Add(Token);
            _tokenStore.MarkPaired(paired.Id, "sync-test-companion");

            _primary = new DashboardServer(
                data:        new EmptyDataSource(),
                settings:    new PrimarySettings(),
                webAssets:   new EmptyWebAssets(),
                externalLog: new SilentLogger(),
                paths:       new RootPaths(_primaryRoot),
                regen:       null,
                companion:   null,
                tokenStore:  _tokenStore);
            _primaryPort = GetFreePort();
            await _primary.StartAsync(_primaryPort);
            await Task.Delay(50);
        }

        public async Task DisposeAsync() {
            try { await _primary.StopAsync(); } catch { }
            try { if (Directory.Exists(_primaryRoot))   Directory.Delete(_primaryRoot, true);   } catch { }
            try { if (Directory.Exists(_companionRoot)) Directory.Delete(_companionRoot, true); } catch { }
        }

        // ── Tests ────────────────────────────────────────────────────────────

        [Fact]
        public async Task Sync_FromScratch_PullsDbAndAllReports() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);

            var result = await engine.SyncAsync();

            Assert.True(result.Success, result.Error);
            Assert.True(result.Reachable);
            Assert.True(File.Exists(paths.DatabasePath), "synced DB missing");
            Assert.True(File.Exists(Path.Combine(paths.ReportsDir, "session-1.html")));
            Assert.True(File.Exists(Path.Combine(paths.ReportsDir, "session-1.settings.json")));
            Assert.True(File.Exists(Path.Combine(paths.ReportsDir, "session-1", "livestack", "livestack.json")));
            Assert.Equal(3, result.FilesAdded);

            // last_synced.json should record success + a high-water mtime
            var state = SyncState.Load(Path.Combine(paths.DataDir, "last_synced.json"));
            Assert.NotNull(state.LastSuccessUtc);
            Assert.NotNull(state.LastReportMtimeUtc);
        }

        [Fact]
        public async Task Sync_DbContentMatchesPrimary() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);

            await engine.SyncAsync();

            using var conn = new SQLiteConnection($"Data Source={paths.DatabasePath};Version=3;Read Only=True;");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM thing ORDER BY id";
            using var reader = cmd.ExecuteReader();
            var names = new List<string>();
            while (reader.Read()) names.Add(reader.GetString(0));
            Assert.Equal(new[] { "alpha", "beta" }, names);
        }

        [Fact]
        public async Task Sync_OrphansLocallyAfterPrimaryDeletion() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();
            Assert.True(File.Exists(Path.Combine(paths.ReportsDir, "session-1.html")));

            // Delete a file on the primary — companion's next sync should mirror that
            File.Delete(Path.Combine(_primaryRoot, "reports", "session-1.html"));

            var second = await engine.SyncAsync();
            Assert.True(second.Success, second.Error);
            Assert.False(File.Exists(Path.Combine(paths.ReportsDir, "session-1.html")),
                "deleted-on-primary file should be removed locally");
            Assert.True(second.FilesDeleted >= 1);
        }

        [Fact]
        public async Task Sync_WrongToken_Fails() {
            var (config, paths, log) = MakeCompanion("WRONGTOKEN16CHRS");
            using var http = MakeHttp("WRONGTOKEN16CHRS");
            var engine = new SyncEngine(config, paths, log, http);

            var result = await engine.SyncAsync();
            Assert.False(result.Success);
            Assert.NotNull(result.Error);
        }

        [Fact]
        public async Task Sync_ReachabilityCheck_FailsCleanly_WhenPrimaryDown() {
            var (config, paths, log) = MakeCompanion(Token, hostOverride: "127.0.0.1", portOverride: GetFreePort());
            using var http = new HttpClient { BaseAddress = new Uri(config.ResolvedNinaUrl()), Timeout = TimeSpan.FromSeconds(2) };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            var engine = new SyncEngine(config, paths, log, http);

            var result = await engine.SyncAsync();
            Assert.False(result.Reachable);
            Assert.False(result.Success);
        }

        [Fact]
        public async Task Sync_PreservesEntryMtimesFromZip() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);

            // Stamp a known mtime on the primary. DOS zip format only carries the
            // local wall-clock with 2-second precision, so compare as local + tolerate
            // the rounding window.
            var stamped = DateTime.Now.AddDays(-3);
            var primaryHtml = Path.Combine(_primaryRoot, "reports", "session-1.html");
            File.SetLastWriteTime(primaryHtml, stamped);

            await engine.SyncAsync();

            var localHtml = Path.Combine(paths.ReportsDir, "session-1.html");
            var localMtime = File.GetLastWriteTime(localHtml);
            Assert.InRange((localMtime - stamped).Duration().TotalSeconds, 0, 3);
        }

        // ── Unchanged databases are not downloaded again ─────────────────────

        [Fact]
        public async Task Sync_UnchangedDb_IsAnsweredWith304AndTheLocalCopyStays() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeRecordingHttp(out var seen);
            var engine = new SyncEngine(config, paths, log, http);
            var first = await engine.SyncAsync();
            var bytes = File.ReadAllBytes(paths.DatabasePath);
            var stamp = File.GetLastWriteTimeUtc(paths.DatabasePath);
            seen.Clear();

            for (int i = 0; i < 3; i++) {
                var again = await engine.SyncAsync();
                Assert.True(again.Success, again.Error);
                Assert.Equal(first.DbBytes, again.DbBytes);
            }

            Assert.Equal(new[] { 304, 304, 304 }, seen);
            Assert.Equal(bytes, File.ReadAllBytes(paths.DatabasePath));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(paths.DatabasePath));
            Assert.False(File.Exists(paths.DatabasePath + ".incoming"));
        }

        [Fact]
        public async Task Sync_NewRowWhileThePrimaryKeepsItsDbOpen_IsPulled() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeRecordingHttp(out var seen);
            var engine = new SyncEngine(config, paths, log, http);

            // NINA holds the DB open in WAL mode all night, so new rows sit in the -wal
            // file and the main file's size and time may not move at all.
            using var live = new SQLiteConnection($"Data Source={_primaryDb};Version=3;Pooling=False;");
            live.Open();
            Exec(live, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
            await engine.SyncAsync();

            for (int i = 1; i <= 3; i++) {
                seen.Clear();
                Exec(live, $"INSERT INTO thing (name) VALUES ('frame {i}');");
                Assert.True((await engine.SyncAsync()).Success);
                Assert.Equal(new[] { 200 }, seen);
                Assert.Equal(2 + i, CountRows(paths.DatabasePath));
            }
            // An edit that keeps every length the same must be seen too.
            seen.Clear();
            Exec(live, "UPDATE thing SET name = 'frame 9' WHERE name = 'frame 1';");
            await engine.SyncAsync();
            Assert.Equal(new[] { 200 }, seen);
            seen.Clear();
            await engine.SyncAsync();
            Assert.Equal(new[] { 304 }, seen);
        }

        [Fact]
        public async Task Sync_DamagedOrMissingLocalCopy_IsDownloadedAgain() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeRecordingHttp(out var seen);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();

            using (var f = new FileStream(paths.DatabasePath, FileMode.Open, FileAccess.Write)) { f.Position = 5000; f.WriteByte(0x7F); }
            seen.Clear();
            await engine.SyncAsync();
            Assert.Equal(new[] { 200 }, seen);
            Assert.Equal(2, CountRows(paths.DatabasePath));

            File.Delete(paths.DatabasePath);
            seen.Clear();
            await engine.SyncAsync();
            Assert.Equal(new[] { 200 }, seen);
            Assert.Equal(2, CountRows(paths.DatabasePath));
        }

        [Fact]
        public async Task Sync_LocalCopyThatCannotBeRead_FallsBackToADownload() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeRecordingHttp(out var seen);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();
            seen.Clear();
            // Holding the file open without sharing makes hashing fail. The replace
            // fails too, so the sync reports an error, but only after asking the rig.
            using (new FileStream(paths.DatabasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                Assert.False((await engine.SyncAsync()).Success);
                Assert.Equal(new[] { 200 }, seen);
            }
            Assert.True((await engine.SyncAsync()).Success);
            Assert.Equal(2, CountRows(paths.DatabasePath));
        }

        [Fact]
        public async Task Sync_OlderPrimaryThatIgnoresTheHash_StillWorks() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeRecordingHttp(out var seen, dropHash: true);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();
            Assert.True((await engine.SyncAsync()).Success);
            Assert.Equal(new[] { 200, 200 }, seen);
            Assert.Equal(2, CountRows(paths.DatabasePath));
        }

        [Fact]
        public async Task ProductionClient_SyncsAndNeverReusesAConnection() {
            // The engine's own HttpClient, not an injected one.
            var (config, paths, log) = MakeCompanion(Token);
            var engine = new SyncEngine(config, paths, log);
            Assert.True((await engine.SyncAsync()).Success);
            Assert.True((await engine.SyncAsync()).Success);
            Assert.Equal(2, CountRows(paths.DatabasePath));

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try {
                var (c2, p2, l2) = MakeCompanion(Token, portOverride: ((IPEndPoint)listener.LocalEndpoint).Port);
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var check = new SyncEngine(c2, p2, l2).CheckHealthAsync(limit.Token);
                using var peer = await listener.AcceptTcpClientAsync(limit.Token);
                var buf = new byte[8192];
                int n = await peer.GetStream().ReadAsync(buf, limit.Token);
                var head = System.Text.Encoding.ASCII.GetString(buf, 0, n);
                Assert.Contains("Connection: close", head);
                Assert.Contains("Accept-Encoding: gzip", head);
                peer.Close();
                Assert.False((await check).reachable);
            } finally { listener.Stop(); }
        }

        // ── History the rig no longer has ────────────────────────────────────

        // The telescope PC died, Night Summary was installed fresh, and the companion was
        // paired again: its copy of the old history may be the only one left.
        [Fact]
        public async Task Sync_RigWasRebuilt_OldHistoryIsKept() {
            var old = SeedRig(3, frames: 2);
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);
            Assert.True((await engine.SyncAsync()).Success);

            // First without any report yet, so the reports are only cleaned up a sync later.
            var fresh = SeedRig(1, frames: 1, reports: false);
            Assert.True((await engine.SyncAsync()).Success);
            WriteFilesFor(fresh[0]);
            var third = await engine.SyncAsync();
            Assert.True(third.Success, third.Error);

            Assert.Equal(fresh, SessionIds(paths.DatabasePath));
            Assert.False(File.Exists(paths.ReportHtmlPath(old[0])));
            var kept = Assert.Single(Directory.GetDirectories(Path.Combine(_companionRoot, "kept")));
            Assert.Equal(old, SessionIds(Path.Combine(kept, "nightsummary.sqlite")));
            Assert.All(old, id => {
                Assert.Equal("report " + id, File.ReadAllText(Path.Combine(kept, "reports", id + ".html")));
                Assert.True(File.Exists(Path.Combine(kept, "reports", id + ".settings.json")));
                Assert.True(File.Exists(Path.Combine(kept, "reports", "livestack", id, "M31_L.jpg")));
                Assert.True(File.Exists(Path.Combine(kept, "thumbs", id, "1_sm.jpg")));
            });
        }

        // The copy made for one deleted session also holds the others in its database, but
        // not their files. Losing those later must still keep them.
        [Fact]
        public async Task Sync_LaterLossAfterASingleDelete_IsKeptToo() {
            var ids = SeedRig(3, frames: 1);
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();

            new SessionDatabase(_primaryDb).DeleteSession(ids[0]);
            Assert.True((await engine.SyncAsync()).Success);
            await Task.Delay(1100); // folders are named to the second
            SeedRig(1, frames: 1);
            Assert.True((await engine.SyncAsync()).Success);

            var lists = Directory.GetDirectories(Path.Combine(_companionRoot, "kept")).OrderBy(d => d)
                .Select(d => File.ReadAllLines(Path.Combine(d, "sessions.txt"))).ToArray();
            Assert.Equal(2, lists.Length);
            Assert.Equal(new[] { ids[0] }, lists[0]);
            Assert.Equal(new[] { ids[1], ids[2] }, lists[1]);
        }

        // Reinstalled with only the database put back: every session is there, but the rig's
        // reports and live stacks are gone, and the companion has the last ones.
        [Fact]
        public async Task Sync_RigLostItsFilesButNotItsSessions_FilesStayHere() {
            var ids = SeedRig(2, frames: 1);
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();

            Directory.Delete(Path.Combine(_primaryRoot, "reports"), true);
            File.Delete(Path.Combine(paths.ReportsDir, ids[1] + ".html"));
            WriteFilesFor(ids[1]);
            File.WriteAllText(Path.Combine(paths.ReportsDir, "not-a-session.html"), "left over");
            var result = await engine.SyncAsync();

            Assert.True(result.Success, result.Error);
            Assert.True(File.Exists(paths.ReportHtmlPath(ids[0])));
            Assert.True(File.Exists(paths.LivestackImagePath(ids[0], "M31_L.jpg")));
            Assert.False(File.Exists(Path.Combine(paths.ReportsDir, "not-a-session.html")));
        }

        // Not knowing which sessions there are is not the same as there being none.
        [Fact]
        public async Task Sync_SyncedDatabaseCannotBeRead_NoReportIsDeleted() {
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();
            using (var conn = new SQLiteConnection($"Data Source={_primaryDb};Version=3;")) { conn.Open(); Exec(conn, "DROP TABLE Sessions"); }
            File.Delete(Path.Combine(_primaryRoot, "reports", "session-1.html"));

            var result = await engine.SyncAsync();

            Assert.True(result.Success, result.Error);
            Assert.True(File.Exists(Path.Combine(paths.ReportsDir, "session-1.html")));
        }

        // A demo report from Send Test Report is on the rig's disk but not in its database.
        [Fact]
        public async Task Sync_FirstTime_KeepsNothing_WhateverReportsTheRigHas() {
            SeedRig(1, frames: 1);
            WriteFilesFor(Guid.NewGuid().ToString());
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);

            Assert.True((await new SyncEngine(config, paths, log, http).SyncAsync()).Success);
            Assert.False(Directory.Exists(Path.Combine(_companionRoot, "kept")));
        }

        [Fact]
        public async Task Sync_RigWasRebuilt_AndTheLocalDatabaseIsDamaged_FilesAreStillKept() {
            var ids = SeedRig(2, frames: 1);
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();

            File.WriteAllText(paths.DatabasePath, "damaged");
            var fresh = SeedRig(1, frames: 1);
            Assert.True((await engine.SyncAsync()).Success);

            Assert.Equal(fresh, SessionIds(paths.DatabasePath));
            var kept = Assert.Single(Directory.GetDirectories(Path.Combine(_companionRoot, "kept")));
            Assert.All(ids, id => Assert.True(File.Exists(Path.Combine(kept, "reports", "livestack", id, "M31_L.jpg"))));
        }

        [Fact]
        public async Task Sync_NothingLostOrOnlyEmptySessions_KeepsNoCopy() {
            var ids = SeedRig(2, frames: 0);
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            var engine = new SyncEngine(config, paths, log, http);
            await engine.SyncAsync();
            new SessionDatabase(_primaryDb).DeleteSession(ids[0]);

            Assert.True((await engine.SyncAsync()).Success);

            Assert.Equal(new[] { ids[1] }, SessionIds(paths.DatabasePath));
            Assert.False(Directory.Exists(Path.Combine(_companionRoot, "kept")));
        }

        [Fact]
        public async Task KeepSessions_UnreadableDatabaseFromTheRig_StopsBeforeAnythingIsReplaced() {
            SeedRig(2, frames: 1);
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            await new SyncEngine(config, paths, log, http).SyncAsync();
            var bad = Path.Combine(_companionRoot, "bad.incoming");
            File.WriteAllText(bad, "<html>login page of some router</html>");

            Assert.Throws<InvalidDataException>(() => HistoryKeeper.KeepSessionsMissingFrom(bad, paths, log, default));
            Assert.False(Directory.Exists(Path.Combine(_companionRoot, "kept")));
        }

        // A copy that was made is not made again when the sync fails afterwards and is retried.
        [Fact]
        public async Task KeepSessions_RetriedSync_MakesOneCopy() {
            SeedRig(2, frames: 1);
            var (config, paths, log) = MakeCompanion(Token);
            using var http = MakeHttp(Token);
            await new SyncEngine(config, paths, log, http).SyncAsync();
            SeedRig(1, frames: 1);

            Assert.Equal(2, HistoryKeeper.KeepSessionsMissingFrom(_primaryDb, paths, log, default));
            Assert.Equal(0, HistoryKeeper.KeepSessionsMissingFrom(_primaryDb, paths, log, default));
            Assert.Single(Directory.GetDirectories(Path.Combine(_companionRoot, "kept")));
        }

        // Replaces the rig's database, reports and thumbnails with those of new sessions, as a
        // fresh install would. Returns their ids in order.
        private string[] SeedRig(int sessions, int frames, bool reports = true) {
            foreach (var dir in new[] { "reports", "thumbs" }) {
                var full = Path.Combine(_primaryRoot, dir);
                if (Directory.Exists(full)) Directory.Delete(full, true);
                Directory.CreateDirectory(full);
            }
            File.Delete(_primaryDb);
            var db = new SessionDatabase(_primaryDb);
            var ids = new string[sessions];
            for (int i = 0; i < sessions; i++) ids[i] = Guid.NewGuid().ToString();
            Array.Sort(ids, StringComparer.Ordinal);
            var start = DateTime.Now.AddDays(-10);
            foreach (var id in ids) {
                db.CreateSession(new SessionRecord { SessionId = id, SessionStart = start, ProfileName = "Test" });
                for (int f = 0; f < frames; f++) db.SaveImageRecord(Fixtures.TestDataFactory.MakeImage(id, timestamp: start.AddMinutes(f)));
                db.FinalizeSession(id, start.AddHours(8), false);
                if (reports) WriteFilesFor(id);
            }
            return ids;
        }

        private void WriteFilesFor(string id) {
            var files = new Dictionary<string, string> {
                [Path.Combine("reports", id + ".html")]                       = "report " + id,
                [Path.Combine("reports", id + ".settings.json")]              = "{}",
                [Path.Combine("reports", "livestack", id, "livestack.json")]  = "[]",
                [Path.Combine("reports", "livestack", id, "M31_L.jpg")]       = "stack " + id,
                [Path.Combine("thumbs", id, "1_sm.jpg")]                      = "thumb " + id,
            };
            foreach (var (path, text) in files) {
                var full = Path.Combine(_primaryRoot, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
        }

        private static string[] SessionIds(string db) {
            using var conn = new SQLiteConnection($"Data Source={db};Version=3;Read Only=True;Pooling=False;");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT SessionId FROM Sessions ORDER BY SessionId";
            using var reader = cmd.ExecuteReader();
            var ids = new List<string>();
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids.ToArray();
        }

        private static void Exec(SQLiteConnection conn, string sql) {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static long CountRows(string db) {
            using var conn = new SQLiteConnection($"Data Source={db};Version=3;Read Only=True;Pooling=False;");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM thing";
            return (long)cmd.ExecuteScalar();
        }

        // Records the status of every /api/export/database answer. dropHash imitates a
        // plugin from before the hash existed.
        private HttpClient MakeRecordingHttp(out List<int> databaseStatuses, bool dropHash = false) {
            var seen = databaseStatuses = new List<int>();
            var http = new HttpClient(new Recorder(seen, dropHash)) { BaseAddress = new Uri($"http://127.0.0.1:{_primaryPort}") };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            return http;
        }

        private sealed class Recorder : DelegatingHandler {
            private readonly List<int> _seen; private readonly bool _dropHash;
            public Recorder(List<int> seen, bool dropHash) : base(new SocketsHttpHandler()) { _seen = seen; _dropHash = dropHash; }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) {
                if (_dropHash) r.Headers.Remove("If-None-Match");
                var resp = await base.SendAsync(r, ct);
                if (r.RequestUri!.AbsolutePath == "/api/export/database") _seen.Add((int)resp.StatusCode);
                return resp;
            }
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private (CompanionConfig, CompanionPaths, IDashboardLogger) MakeCompanion(
            string token, string? hostOverride = null, int? portOverride = null) {
            var config = new CompanionConfig {
                Port    = GetFreePort(),
                DataDir = _companionRoot,
                Nina = new CompanionConfig.NinaConfig {
                    Host   = hostOverride ?? "127.0.0.1",
                    Port   = portOverride ?? _primaryPort,
                    PairingToken = token,
                },
            };
            var paths = new CompanionPaths(_companionRoot);
            paths.EnsureExists();
            var log = new SilentLogger();
            return (config, paths, log);
        }

        private HttpClient MakeHttp(string key) {
            var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_primaryPort}"), Timeout = TimeSpan.FromMinutes(1) };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            return http;
        }

        private static int GetFreePort() {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        // ── Inline stubs for the primary-side server ─────────────────────────

        private sealed class RootPaths : IDashboardPaths {
            private readonly string _r;
            public RootPaths(string r) { _r = r; }
            public string DataDir      => _r;
            public string ReportsDir   => Path.Combine(_r, "reports");
            public string LogsDir      => Path.Combine(_r, "logs");
            public string HipsCacheDir => Path.Combine(_r, "hips-cache");
            public string DatabasePath => Path.Combine(_r, "nightsummary.sqlite");
            public string ThumbsRoot   => Path.Combine(_r, "thumbs");
            public string ReportHtmlPath(string id)        => Path.Combine(ReportsDir, $"{id}.html");
            public string ReportSettingsPath(string id)    => Path.Combine(ReportsDir, $"{id}.settings.json");
            public string LivestackDir(string id)          => Path.Combine(ReportsDir, "livestack", id);
            public string LivestackManifestPath(string id) => Path.Combine(LivestackDir(id), "livestack.json");
            public string LivestackImagePath(string id, string f) => Path.Combine(LivestackDir(id), f);
        }

        private sealed class PrimarySettings : IPluginSettings {
            public NightSummarySettings Current { get; } = new NightSummarySettings();
            public void Save() { }
            public string PluginVersion => "test";
            public string Mode => "primary";
        }

        private sealed class SilentLogger : IDashboardLogger {
            public void Info(string m) { }
            public void Warn(string m) { }
            public void Error(string m, Exception? ex = null) { }
            public void Debug(string m) { }
        }

        private sealed class EmptyWebAssets : IWebAssets {
            public Task<byte[]?> ReadAsync(string n, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        }

        private sealed class EmptyDataSource : IDashboardDataSource {
            public Task<IReadOnlyList<SessionRecord>> GetAllSessionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SessionRecord>>(Array.Empty<SessionRecord>());
            public Task<SessionRecord?> GetSessionAsync(string id, CancellationToken ct = default) => Task.FromResult<SessionRecord?>(null);
            public Task<IReadOnlyList<ImageRecord>> GetImagesAsync(string id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ImageRecord>>(Array.Empty<ImageRecord>());
            public Task<IReadOnlyList<SessionEvent>> GetEventsAsync(string id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SessionEvent>>(Array.Empty<SessionEvent>());
            public Task<IReadOnlyList<TimingEvent>> GetTimingEventsAsync(string id, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TimingEvent>>(Array.Empty<TimingEvent>());
            public Task<IReadOnlyList<TargetDetail>> GetTargetDetailsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TargetDetail>>(Array.Empty<TargetDetail>());
            public Task<IReadOnlyList<TargetSessionDetail>> GetSessionsForTargetAsync(string n, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TargetSessionDetail>>(Array.Empty<TargetSessionDetail>());
            public Task<IReadOnlyDictionary<string, double>> GetLatestPositionAnglesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>());
            public Task<bool> IsTargetSchedulerAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);
            public Task<IReadOnlyList<TsProjectInfo>> GetTSProjectsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TsProjectInfo>>(Array.Empty<TsProjectInfo>());
            public Task<TsApiSettings?> GetTSApiSettingsAsync(CancellationToken ct = default) => Task.FromResult<TsApiSettings?>(null);
            public Task<TsImageAugment?> GetTsImageAugmentAsync(string targetName, string filterName, DateTime ts, int windowSeconds, double exposureDurationSeconds, CancellationToken ct = default) => Task.FromResult<TsImageAugment?>(null);
            public Task<int> ResyncTsGradingAsync(string sessionId, CancellationToken ct = default) => Task.FromResult(0);
            public Task<string?> LoadReportHtmlAsync(string id, CancellationToken ct = default) => Task.FromResult<string?>(null);
            public Task<byte[]?> LoadLivestackImageAsync(string id, string f, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
            public Task<string?> LoadLivestackManifestAsync(string id, CancellationToken ct = default) => Task.FromResult<string?>(null);
        }
    }
}
