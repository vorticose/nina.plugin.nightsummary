using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Server;
using NINA.Plugin.NightSummary.Session;
using NINA.Plugin.NightSummary.Tests.Fixtures;
using NINA.Plugin.NightSummary.Tests.Mocks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// Live stacks shown for an earlier session must be the ones captured during it. They used
    /// to be found by date, which picked the following night's folder, and regenerating then
    /// stored those images over the right ones.
    /// </summary>
    public class LiveStackSessionMatchTests : IDisposable {

        private readonly string _root = Path.Combine(Path.GetTempPath(), "ns_stackmatch_" + Guid.NewGuid().ToString("N"));
        private readonly string _dbPath;
        private readonly string _reports;
        private readonly string _saved;
        private readonly SettingsManager _settings;
        private readonly IDisposable _settingsOverride;
        private readonly SessionDatabase _db;
        private readonly SessionService _service;

        public LiveStackSessionMatchTests() {
            _dbPath  = Path.Combine(_root, "ns.sqlite");
            _reports = Path.Combine(_root, "reports");
            _saved   = Path.Combine(_root, "Saved Reports");
            Directory.CreateDirectory(_reports);
            Directory.CreateDirectory(_saved);

            _settings = new SettingsManager(Path.Combine(_root, "settings.json"), attemptMigration: false);
            _settings.Load();
            var s = _settings.Current;
            s.SaveReportLocally = s.EmailEnabled = s.DiscordEnabled = s.PushoverEnabled = false;
            s.ShowSkyThumbnails = s.ShowNextNightPreview = false;
            s.ShowLiveStackImages = true;
            s.SaveReportPath = _saved;
            _settings.Save();
            _settingsOverride = SettingsManager.UseInstanceForTesting(_settings);

            _service = new SessionService(new MockImageSaveMediator(), new MockProfileService(), new MockSafetyMonitorMediator(),
                new MockFocuserMediator(), new MockTelescopeMediator(), new MockCameraMediator(), new MockSequenceMediator(),
                null, null, null, null, null, null, null, null, databasePath: _dbPath, reportsDirectory: _reports);
            _db = new SessionDatabase(_dbPath);
        }

        public void Dispose() {
            _settingsOverride.Dispose();
            try { Directory.Delete(_root, true); } catch { }
        }

        [Fact]
        public async Task EarlierNight_GetsItsOwnStacks_NotTheNextNights() {
            var (first, _) = TwoNights(keepById: true);

            var data = await _service.BuildReportDataAsync(_dbPath, first.SessionId);

            Assert.Equal("First", Assert.Single(data.LiveStackImages).Target);
        }

        [Fact]
        public async Task Regenerate_NeverReplacesStacksThatWereSaved() {
            var (first, _) = TwoNights(keepById: true);
            var dir    = Path.Combine(_reports, "livestack", first.SessionId);
            var before = Directory.GetFiles(dir).ToDictionary(f => f, File.GetLastWriteTimeUtc);

            var error = await new NinaReportRegenerator(_service, _dbPath, _reports).RegenerateAsync(first.SessionId);

            Assert.Null(error);
            Assert.Equal(before, Directory.GetFiles(dir).ToDictionary(f => f, File.GetLastWriteTimeUtc));
        }

        // Before v3.4.0 regenerating could store the next night's stacks under this session. The
        // folder saved as the session ended still has the right ones.
        [Fact]
        public async Task StacksReplacedByAnotherNights_AreRepairedFromTheSavedReport() {
            var (first, _) = TwoNights(keepById: true);
            var dir = Path.Combine(_reports, "livestack", first.SessionId);
            WriteStacks(dir, "Second", first.SessionEnd.AddDays(1));

            Assert.Equal("First", Assert.Single((await _service.BuildReportDataAsync(_dbPath, first.SessionId)).LiveStackImages).Target);
            Assert.Null(await new NinaReportRegenerator(_service, _dbPath, _reports).RegenerateAsync(first.SessionId));
            Assert.Contains("First", File.ReadAllText(Path.Combine(dir, "livestack.json")));

            // Without that folder there is nothing better than the stored set.
            Directory.Delete(FolderFor(first), true);
            Assert.Single((await _service.BuildReportDataAsync(_dbPath, first.SessionId)).LiveStackImages);
            var before = Directory.GetFiles(dir).ToDictionary(f => f, File.GetLastWriteTimeUtc);
            Assert.Null(await new NinaReportRegenerator(_service, _dbPath, _reports).RegenerateAsync(first.SessionId));
            Assert.Equal(before, Directory.GetFiles(dir).ToDictionary(f => f, File.GetLastWriteTimeUtc));
        }

        // Sessions from before stacks were kept by session id only have the saved report folder.
        [Fact]
        public async Task OlderSession_FindsTheFolderSavedWhenItEnded() {
            var (first, second) = TwoNights(keepById: false);

            Assert.Equal("First",  Assert.Single((await _service.BuildReportDataAsync(_dbPath, first.SessionId)).LiveStackImages).Target);
            Assert.Equal("Second", Assert.Single((await _service.BuildReportDataAsync(_dbPath, second.SessionId)).LiveStackImages).Target);
        }

        [Fact]
        public async Task NightWithoutStacks_ShowsNone_RatherThanAnotherNights() {
            var (first, _) = TwoNights(keepById: false);
            Directory.Delete(FolderFor(first), true);

            Assert.Empty((await _service.BuildReportDataAsync(_dbPath, first.SessionId)).LiveStackImages);
        }

        [Fact]
        public void SessionStillRunning_FindsNothing() {
            TwoNights(keepById: false);
            Assert.Null(SessionService.FindReportDirSavedAt(_saved, new SessionRecord { SessionStart = DateTime.Now }));
        }

        // Sending an old session again before noon used to save it into last night's folder.
        [Fact]
        public void Resend_SavesUnderTheSessionsOwnNight() {
            var ended = new DateTime(2026, 3, 10, 5, 30, 0, DateTimeKind.Local);
            Assert.Equal("NightSummary_2026-03-09",
                SessionService.ResolveFilePattern("NightSummary_$$DATEMINUS12$$", null, ended));
            Assert.Equal("2026-03-10 05-30-00",
                SessionService.ResolveFilePattern("$$DATE$$ $$TIME$$", null, ended));
        }

        [Fact]
        public void Resend_NeverSavesOverWhatIsThere() {
            var (first, _) = TwoNights(keepById: true);
            var data = new Reporting.ReportData { Session = first };

            var (beside, name) = _service.ResolveReportSavePath(data, resend: true);
            Assert.StartsWith(FolderFor(first) + " (resent ", beside);
            Assert.Equal(Path.GetFileName(beside) + ".html", name);

            Directory.Delete(FolderFor(first), true);
            Assert.Equal(FolderFor(first), _service.ResolveReportSavePath(data, resend: true).dir);
        }

        // Two nights in a row, each with one stack named after it and saved as it ended.
        private (SessionRecord first, SessionRecord second) TwoNights(bool keepById) =>
            (Night("First", daysAgo: 3, keepById), Night("Second", daysAgo: 2, keepById));

        private SessionRecord Night(string target, int daysAgo, bool keepById) {
            var end = DateTime.Today.AddDays(-daysAgo).AddHours(5);
            var session = new SessionRecord { SessionId = Guid.NewGuid().ToString(), SessionStart = end.AddHours(-9), SessionEnd = end, ProfileName = "Test" };
            _db.CreateSession(session);
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: target, timestamp: end.AddHours(-1)));
            _db.FinalizeSession(session.SessionId, end, false);
            WriteStacks(Path.Combine(FolderFor(session), "assets"), target, end.AddSeconds(20));
            if (keepById) WriteStacks(Path.Combine(_reports, "livestack", session.SessionId), target, end.AddSeconds(20));
            return session;
        }

        private string FolderFor(SessionRecord s) => Path.Combine(_saved, $"NightSummary_{s.SessionEnd.AddHours(-12):yyyy-MM-dd}");

        private static void WriteStacks(string dir, string target, DateTime at) {
            Directory.CreateDirectory(dir);
            var jpg = Path.Combine(dir, "stack_L.jpg");
            File.WriteAllBytes(jpg, LiveStackTests.CreateMinimalJpeg());
            var json = Path.Combine(dir, "livestack.json");
            File.WriteAllText(json, JsonSerializer.Serialize(new[] { new Dictionary<string, object> {
                ["file"] = "stack_L.jpg", ["target"] = target, ["filter"] = "L", ["isMonochrome"] = true, ["stackCount"] = 5
            } }));
            File.SetLastWriteTime(jpg, at);
            File.SetLastWriteTime(json, at);
        }
    }
}
