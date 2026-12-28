using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Session;
using NINA.Plugin.NightSummary.Tests.Mocks;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// Tests for SequenceFinished behavior: the event must NOT end an active session.
    /// Only the End Session instruction (EndSession()) terminates a session.
    /// This design survives WhenUnsafe cancel-and-restart patterns without losing data.
    /// </summary>
    public class SessionServiceRestartTests : IDisposable {

        private readonly MockSequenceMediator _sequenceMediator = new();
        private readonly MockImageSaveMediator _imageSaveMediator = new();
        private readonly MockProfileService _profileService = new();
        private readonly MockSafetyMonitorMediator _safetyMonitorMediator = new();
        private readonly MockFocuserMediator _focuserMediator = new();
        private readonly MockTelescopeMediator _telescopeMediator = new();
        private readonly MockCameraMediator _cameraMediator = new();
        private readonly string _dbPath;
        private readonly string _settingsPath;
        // Keeps dashboard report HTML out of the developer's real
        // %LOCALAPPDATA%\NINA\NightSummary\reports. SaveReportForDashboardAsync runs
        // unconditionally and consults no setting, so without this seam every test run
        // litters the live folder.
        private readonly string _reportsDir;
        // See SessionReplayRunner — SessionService reads from SettingsManager.Instance,
        // not from this test's isolated SettingsManager. Redirect the singleton so the
        // disabled delivery flags below are actually observed.
        private readonly IDisposable _settingsOverride;
        private readonly SessionService _service;

        public SessionServiceRestartTests() {
            _dbPath       = Path.Combine(Path.GetTempPath(), $"ns_restart_{Guid.NewGuid():N}.sqlite");
            _settingsPath = Path.Combine(Path.GetTempPath(), $"ns_restart_settings_{Guid.NewGuid():N}.json");
            _reportsDir   = Path.Combine(Path.GetTempPath(), $"ns_restart_reports_{Guid.NewGuid():N}");

            var settingsMgr = new SettingsManager(_settingsPath, attemptMigration: false);
            settingsMgr.Load();
            settingsMgr.Current.SaveReportLocally = false;
            settingsMgr.Current.EmailEnabled      = false;
            settingsMgr.Current.DiscordEnabled    = false;
            settingsMgr.Current.PushoverEnabled   = false;
            settingsMgr.Save();
            _settingsOverride = SettingsManager.UseInstanceForTesting(settingsMgr);

            _service = new SessionService(
                _imageSaveMediator,
                _profileService,
                _safetyMonitorMediator,
                _focuserMediator,
                _telescopeMediator,
                _cameraMediator,
                _sequenceMediator,
                null, null, null, null, null, null, null, null,
                databasePath: _dbPath,
                reportsDirectory: _reportsDir);
        }

        public void Dispose() {
            // Drain pending report tasks before releasing the settings override — see
            // SessionReplayRunner.Dispose for the race this prevents. These tests don't
            // end sessions with content so this is normally a no-op, but it's a cheap
            // guarantee against future tests in this class growing into the same hazard.
            try {
                _service?.WaitForPendingReportsAsync(TimeSpan.FromSeconds(10))
                         .GetAwaiter().GetResult();
            } catch { }
            _settingsOverride?.Dispose();
            if (File.Exists(_dbPath))       File.Delete(_dbPath);
            if (File.Exists(_settingsPath)) File.Delete(_settingsPath);
            try { if (Directory.Exists(_reportsDir)) Directory.Delete(_reportsDir, true); } catch { }
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private void FireSequenceFinished() => _sequenceMediator.FireSequenceFinished();
        private void FireSequenceStarting() => _sequenceMediator.FireSequenceStarting();

        // ── Tests ─────────────────────────────────────────────────────────────

        [Fact]
        public void SequenceFinished_WhenNoActiveSession_DoesNothing() {
            // No StartSession called — should be a no-op
            FireSequenceFinished();
            Assert.Null(_service.GetCurrentSessionId());
        }

        [Fact]
        public void SequenceFinished_WithActiveSession_DoesNotEndSession() {
            _service.StartSession("Test");
            var sessionId = _service.GetCurrentSessionId();
            Assert.NotNull(sessionId);

            FireSequenceFinished();

            // SequenceFinished must not end the session — only End Session instruction does
            Assert.Equal(sessionId, _service.GetCurrentSessionId());
        }

        [Fact]
        public void MultipleSequenceFinished_WithActiveSession_SessionSurvivesAll() {
            _service.StartSession("Test");
            var sessionId = _service.GetCurrentSessionId();

            // Simulates multiple WhenUnsafe cancel-restart cycles
            FireSequenceFinished();
            FireSequenceStarting();
            FireSequenceFinished();
            FireSequenceStarting();
            FireSequenceFinished();

            Assert.Equal(sessionId, _service.GetCurrentSessionId());
        }

        [Fact]
        public void SequenceFinished_ThenStarting_SessionIdUnchanged() {
            _service.StartSession("Test");
            var sessionId = _service.GetCurrentSessionId();

            FireSequenceFinished();
            FireSequenceStarting();

            Assert.Equal(sessionId, _service.GetCurrentSessionId());
        }

        [Fact]
        public void EndSession_WithActiveSession_EndsSession() {
            _service.StartSession("Test");
            Assert.NotNull(_service.GetCurrentSessionId());

            _service.EndSession();

            Assert.Null(_service.GetCurrentSessionId());
        }

        // ── Start while a session is active ──────────────────────────────────

        [Fact]
        public async Task StartAgain_ClosesTheFirstSessionProperly_WithItsOwnReport() {
            _service.StartSession("Test");
            var first = _service.GetCurrentSessionId();
            _service.Database.SaveImageRecord(Fixtures.TestDataFactory.MakeImage(first!, timestamp: DateTime.Now));

            _service.StartSession("Test");
            var second = _service.GetCurrentSessionId();
            await _service.WaitForPendingReportsAsync(TimeSpan.FromSeconds(30));

            Assert.NotEqual(first, second);
            Assert.True(_service.Database.GetSession(first!)!.SessionEnd > DateTime.Now.AddMinutes(-5));
            Assert.True(File.Exists(Path.Combine(_reportsDir, first + ".html")), "the first part of the night has no report");
            Assert.False(File.Exists(Path.Combine(_reportsDir, second + ".html")));
        }

        [Fact]
        public async Task StartAgain_WithoutFrames_MakesNoReport() {
            _service.StartSession("Test");
            var first = _service.GetCurrentSessionId();
            _service.StartSession("Test");
            await _service.WaitForPendingReportsAsync(TimeSpan.FromSeconds(30));

            Assert.False(File.Exists(Path.Combine(_reportsDir, first + ".html")));
        }

        // The old listeners used to stay, so from then on everything was recorded twice.
        [Fact]
        public async Task StartAgain_EventsAreStillRecordedOnce() {
            _service.StartSession("Test");
            _service.StartSession("Test");
            _service.StartSession("Test");
            var id = _service.GetCurrentSessionId();

            await _telescopeMediator.FireMeridianFlip(success: true);

            Assert.Single(_service.Database.GetEventsForSession(id!));
        }

        // ── Delivery ─────────────────────────────────────────────────────────

        [Fact]
        public async Task ChannelThatFails_IsReported_NotCalledDelivered() {
            _service.StartSession("Test");
            var id = _service.GetCurrentSessionId();
            _service.Database.SaveImageRecord(Fixtures.TestDataFactory.MakeImage(id!, timestamp: DateTime.Now));
            _service.EndSession();
            await _service.WaitForPendingReportsAsync(TimeSpan.FromSeconds(30));
            Assert.Null(await _service.SendFromDatabaseAsync(_dbPath, id));

            // Switched on but not set up, so nothing leaves this machine.
            var s = SettingsManager.Instance.Current;
            s.DiscordEnabled = true; s.DiscordWebhookUrl = "";
            s.EmailEnabled   = true; s.SmtpPassword = "";
            var problem = await _service.SendFromDatabaseAsync(_dbPath, id);

            Assert.Contains("Email, Discord", problem);
        }

        [Fact]
        public void MarkReportSent_ChangesNothingElse() {
            _service.StartSession("Test");
            var id = _service.GetCurrentSessionId()!;
            var end = DateTime.Now;
            _service.Database.FinalizeSession(id, end, false, skippedExposures: 7, autoFinalized: true);

            _service.Database.MarkReportSent(id);

            var s = _service.Database.GetSession(id)!;
            Assert.True(s.ReportSent);
            Assert.True(s.AutoFinalized);
            Assert.Equal(7, s.SkippedExposures);
            Assert.Equal(end, s.SessionEnd);
        }

        [Fact]
        public void EndSession_AfterSequenceFinished_EndsSession() {
            _service.StartSession("Test");

            // SequenceFinished fires but session stays alive
            FireSequenceFinished();
            Assert.NotNull(_service.GetCurrentSessionId());

            // End Session instruction is the sole authority
            _service.EndSession();
            Assert.Null(_service.GetCurrentSessionId());
        }
    }
}
