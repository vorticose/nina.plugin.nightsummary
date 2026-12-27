using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Tests.Fixtures;
using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {
    /// <summary>
    /// Tests for SessionDatabase query methods not covered in SessionDatabaseTests:
    /// GetRecentSessions, GetAllSessions, GetSessionsByDateRange, GetLatestSession,
    /// GetSessionHistoryForTarget, and UpdateImageGradingFromTs.
    /// </summary>
    public class SessionDatabaseQueryTests : IDisposable {

        private readonly string _dbPath;
        private readonly SessionDatabase _db;

        public SessionDatabaseQueryTests() {
            _dbPath = Path.Combine(Path.GetTempPath(), $"ns_query_{Guid.NewGuid():N}.sqlite");
            _db     = new SessionDatabase(_dbPath);
        }

        public void Dispose() {
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private SessionRecord CreateSession(DateTime start, string? id = null) {
            var session = TestDataFactory.MakeSession(id, start);
            _db.CreateSession(session);
            return session;
        }

        // ── GetLatestSession ──────────────────────────────────────────────────

        [Fact]
        public void GetLatestSession_EmptyDatabase_ReturnsNull() {
            var result = _db.GetLatestSession();
            Assert.Null(result);
        }

        [Fact]
        public void GetLatestSession_SingleSession_ReturnsThatSession() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var result  = _db.GetLatestSession();
            Assert.NotNull(result);
            Assert.Equal(session.SessionId, result.SessionId);
        }

        [Fact]
        public void GetLatestSession_MultipleSessions_ReturnsMostRecent() {
            CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 3, 1, 21, 0, 0)); // newest
            CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var result = _db.GetLatestSession();
            Assert.NotNull(result);
            Assert.Equal(new DateTime(2025, 3, 1, 21, 0, 0), result.SessionStart);
        }

        // ── GetAllSessions ────────────────────────────────────────────────────

        [Fact]
        public void GetAllSessions_EmptyDatabase_ReturnsEmptyList() {
            var result = _db.GetAllSessions();
            Assert.Empty(result);
        }

        [Fact]
        public void GetAllSessions_ThreeSessions_ReturnsAllThree() {
            CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var result = _db.GetAllSessions();
            Assert.Equal(3, result.Count);
        }

        [Fact]
        public void GetAllSessions_ReturnsNewestFirst() {
            CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var result = _db.GetAllSessions();
            Assert.True(result[0].SessionStart > result[1].SessionStart);
            Assert.True(result[1].SessionStart > result[2].SessionStart);
        }

        // ── GetRecentSessions ─────────────────────────────────────────────────

        [Fact]
        public void GetRecentSessions_EmptyDatabase_ReturnsEmptyList() {
            var result = _db.GetRecentSessions(5);
            Assert.Empty(result);
        }

        [Fact]
        public void GetRecentSessions_LimitRespected() {
            for (int i = 1; i <= 6; i++)
                CreateSession(new DateTime(2025, i, 1, 21, 0, 0));
            var result = _db.GetRecentSessions(3);
            Assert.Equal(3, result.Count);
        }

        [Fact]
        public void GetRecentSessions_ReturnsNewestFirst() {
            CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var result = _db.GetRecentSessions(3);
            Assert.Equal(new DateTime(2025, 3, 1, 21, 0, 0), result[0].SessionStart);
        }

        [Fact]
        public void GetRecentSessions_LimitGreaterThanCount_ReturnsAll() {
            CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var result = _db.GetRecentSessions(10);
            Assert.Equal(2, result.Count);
        }

        // ── GetSessionsByDateRange ────────────────────────────────────────────

        [Fact]
        public void GetSessionsByDateRange_NoSessionsInRange_ReturnsEmpty() {
            CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var result = _db.GetSessionsByDateRange(
                new DateTime(2025, 6, 1), new DateTime(2025, 6, 30));
            Assert.Empty(result);
        }

        [Fact]
        public void GetSessionsByDateRange_SessionsInRange_ReturnsMatches() {
            CreateSession(new DateTime(2025, 1, 15, 21, 0, 0)); // in range
            CreateSession(new DateTime(2025, 2, 15, 21, 0, 0)); // in range
            CreateSession(new DateTime(2025, 6, 15, 21, 0, 0)); // out of range
            var result = _db.GetSessionsByDateRange(
                new DateTime(2025, 1, 1), new DateTime(2025, 3, 1));
            Assert.Equal(2, result.Count);
        }

        [Fact]
        public void GetSessionsByDateRange_ExactBoundary_IncludesBoundaryDate() {
            var start = new DateTime(2025, 3, 15, 21, 0, 0);
            CreateSession(start);
            var result = _db.GetSessionsByDateRange(
                new DateTime(2025, 3, 15), new DateTime(2025, 3, 15));
            Assert.Single(result);
        }

        // ── GetSessionHistoryForTarget ────────────────────────────────────────

        [Fact]
        public void GetSessionHistoryForTarget_NoHistoricSessions_ReturnsEmpty() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M31"));
            // Exclude current session — no history
            var result = _db.GetSessionHistoryForTarget("M31", session.SessionId);
            Assert.Empty(result);
        }

        [Fact]
        public void GetSessionHistoryForTarget_TwoPriorSessions_ReturnsBothNewestFirst() {
            var old1    = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var old2    = CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));

            _db.SaveImageRecord(TestDataFactory.MakeImage(old1.SessionId,    target: "M31"));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old2.SessionId,    target: "M31"));
            _db.SaveImageRecord(TestDataFactory.MakeImage(current.SessionId, target: "M31"));

            var result = _db.GetSessionHistoryForTarget("M31", current.SessionId);
            Assert.Equal(2, result.Count);
            // newest-first: old2 before old1
            Assert.True(result[0].SessionStart > result[1].SessionStart);
        }

        [Fact]
        public void GetSessionHistoryForTarget_ReturnsAllPriorSessions() {
            var sessions = Enumerable.Range(1, 6)
                .Select(i => CreateSession(new DateTime(2025, i, 1, 21, 0, 0)))
                .ToList();
            foreach (var s in sessions)
                _db.SaveImageRecord(TestDataFactory.MakeImage(s.SessionId, target: "M42"));
            var current = sessions.Last();
            var result  = _db.GetSessionHistoryForTarget("M42", current.SessionId);
            Assert.Equal(5, result.Count);
        }

        [Fact]
        public void GetSessionHistoryForTarget_DifferentTarget_NotIncluded() {
            var old     = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old.SessionId,     target: "M31"));
            _db.SaveImageRecord(TestDataFactory.MakeImage(current.SessionId, target: "M31"));
            var result = _db.GetSessionHistoryForTarget("M42", current.SessionId);
            Assert.Empty(result);
        }

        [Fact]
        public void GetSessionHistoryForTarget_PopulatesAvgHFR() {
            var old     = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old.SessionId, target: "M31", hfr: 2.5));
            _db.SaveImageRecord(TestDataFactory.MakeImage(current.SessionId, target: "M31"));
            var result = _db.GetSessionHistoryForTarget("M31", current.SessionId);
            Assert.Single(result);
            Assert.Equal(2.5, result[0].AvgHFR, precision: 2);
        }

        // A report built again later must not call nights that came after it "previous sessions".
        [Fact]
        public void GetSessionHistoryForTarget_LeavesOutLaterSessions() {
            var old     = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var later   = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            foreach (var s in new[] { old, current, later })
                _db.SaveImageRecord(TestDataFactory.MakeImage(s.SessionId, target: "M31"));

            var result = _db.GetSessionHistoryForTarget("M31", current.SessionId);

            Assert.Equal(old.SessionStart, Assert.Single(result).SessionStart);
        }

        [Fact]
        public void GetSessionHistoryAggregate_LeavesOutLaterSessions_UnlessLifetime() {
            var old     = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var later   = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            foreach (var s in new[] { old, current, later })
                _db.SaveImageRecord(TestDataFactory.MakeImage(s.SessionId, target: "M31"));

            Assert.Equal(300, _db.GetSessionHistoryAggregateForTarget("M31", current.SessionId).TotalIntegrationSeconds, precision: 1);
            // The totals band asks for the lifetime total with an empty id: every session counts.
            Assert.Equal(900, _db.GetSessionHistoryAggregateForTarget("M31", "").TotalIntegrationSeconds, precision: 1);
        }

        // ── GetSessionHistoryAggregateForTarget ───────────────────────────────

        [Fact]
        public void GetSessionHistoryAggregate_NoPriorSessions_ReturnsNull() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M31"));
            Assert.Null(_db.GetSessionHistoryAggregateForTarget("M31", session.SessionId));
        }

        [Fact]
        public void GetSessionHistoryAggregate_DifferentTarget_ReturnsNull() {
            var old     = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old.SessionId,     target: "M31"));
            _db.SaveImageRecord(TestDataFactory.MakeImage(current.SessionId, target: "M31"));
            Assert.Null(_db.GetSessionHistoryAggregateForTarget("M42", current.SessionId));
        }

        [Fact]
        public void GetSessionHistoryAggregate_SumsIntegrationAndBreaksDownByFilter() {
            var old     = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            // Prior session: 2x Ha + 1x OIII (each 300s, accepted). Current excluded.
            _db.SaveImageRecord(TestDataFactory.MakeImage(old.SessionId,     target: "M31", filter: "Ha"));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old.SessionId,     target: "M31", filter: "Ha"));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old.SessionId,     target: "M31", filter: "OIII"));
            _db.SaveImageRecord(TestDataFactory.MakeImage(current.SessionId, target: "M31", filter: "Ha"));

            var agg = _db.GetSessionHistoryAggregateForTarget("M31", current.SessionId);
            Assert.NotNull(agg);
            Assert.Equal(900, agg.TotalIntegrationSeconds, precision: 1);          // 3 x 300
            Assert.Equal(2, agg.Filters.Count);
            Assert.Equal("Ha",   agg.Filters[0].Filter);                            // sorted desc by integration
            Assert.Equal(600,    agg.Filters[0].IntegrationSeconds, precision: 1);
            Assert.Equal("OIII", agg.Filters[1].Filter);
            Assert.Equal(300,    agg.Filters[1].IntegrationSeconds, precision: 1);
            // The chips must sum to the headline total — they're the breakdown of it.
            Assert.Equal(agg.TotalIntegrationSeconds, agg.Filters.Sum(f => f.IntegrationSeconds), precision: 1);
        }

        [Fact]
        public void GetSessionHistoryAggregate_AvgHFR_IsFrameMeanAcrossPriorSessions() {
            var old1    = CreateSession(new DateTime(2025, 1, 1, 21, 0, 0));
            var old2    = CreateSession(new DateTime(2025, 2, 1, 21, 0, 0));
            var current = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old1.SessionId,    target: "M31", hfr: 2.0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(old2.SessionId,    target: "M31", hfr: 3.0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(current.SessionId, target: "M31", hfr: 9.0)); // excluded
            var agg = _db.GetSessionHistoryAggregateForTarget("M31", current.SessionId);
            Assert.NotNull(agg);
            Assert.Equal(2.5, agg.AvgHFR, precision: 2);   // mean of 2.0 + 3.0, NOT polluted by current 9.0
        }

        // ── UpdateImageGradingFromTs ──────────────────────────────────────────

        [Fact]
        public void UpdateImageGradingFromTs_EmptyList_NoException() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            // Should not throw
            _db.UpdateImageGradingFromTs(session.SessionId, new List<(int, int, string)>());
        }

        [Fact]
        public void UpdateImageGradingFromTs_NullList_NoException() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.UpdateImageGradingFromTs(session.SessionId, null);
        }

        [Fact]
        public void UpdateImageGradingFromTs_ValidUpdate_UpdatesAcceptedFlag() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var image   = TestDataFactory.MakeImage(session.SessionId, accepted: true);
            _db.SaveImageRecord(image);
            var saved   = _db.GetImagesForSession(session.SessionId).First();

            // GradingStatus 2 = rejected in TS convention
            _db.UpdateImageGradingFromTs(session.SessionId,
                new List<(int, int, string)> { (saved.Id, 2, "star_trail") });

            var updated = _db.GetImagesForSession(session.SessionId).First();
            Assert.False(updated.Accepted);
            Assert.Equal("star_trail", updated.RejectReason);
        }

        [Fact]
        public void UpdateImageGradingFromTs_Pending_KeepsAcceptedTrue() {
            // GradingStatus 0 = TS Pending — image hasn't been graded yet, must NOT
            // flip Accepted to false. Regression test for the bug where Pending images
            // rendered as "Manual Rejected" in the dashboard and were excluded from
            // integration totals.
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, accepted: true));
            var saved = _db.GetImagesForSession(session.SessionId).First();

            _db.UpdateImageGradingFromTs(session.SessionId,
                new List<(int, int, string)> { (saved.Id, 0, null) });

            var updated = _db.GetImagesForSession(session.SessionId).First();
            Assert.True(updated.Accepted);
            Assert.Equal(0, updated.GradingStatus);
            Assert.True(updated.CountsAsAccepted);
        }

        [Fact]
        public void UpdateImageGradingFromTs_Accepted_FlipsAcceptedTrue() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, accepted: true));
            var saved = _db.GetImagesForSession(session.SessionId).First();

            _db.UpdateImageGradingFromTs(session.SessionId,
                new List<(int, int, string)> { (saved.Id, 1, null) });

            var updated = _db.GetImagesForSession(session.SessionId).First();
            Assert.True(updated.Accepted);
            Assert.Equal(1, updated.GradingStatus);
        }

        [Fact]
        public void GetRecentSessions_PendingImagesCountTowardIntegration() {
            // Regression test for the bug where TS-Pending images (GradingStatus=0,
            // Accepted=false written by legacy UpdateImageGradingFromTs) were excluded
            // from session-card integration totals, showing a blank "Integration" stat.
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            // Three 300s images: one accepted, one TS-pending (legacy: Accepted=false),
            // one TS-rejected. Total accepted-or-pending integration = 600s.
            var accImg = TestDataFactory.MakeImage(session.SessionId, accepted: true);
            accImg.GradingStatus = 1;
            _db.SaveImageRecord(accImg);

            var pendImg = TestDataFactory.MakeImage(session.SessionId, accepted: false);
            pendImg.GradingStatus = 0;
            _db.SaveImageRecord(pendImg);

            var rejImg = TestDataFactory.MakeImage(session.SessionId, accepted: false);
            rejImg.GradingStatus = 2;
            _db.SaveImageRecord(rejImg);

            var s = _db.GetRecentSessions(1).Single();
            Assert.Equal(600.0, s.IntegrationSeconds, precision: 1);
            Assert.Equal(2, s.ImageCount);
        }

        [Fact]
        public void GetSessionsForTarget_PendingFramesIncludedInAcceptedCount() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var acc = TestDataFactory.MakeImage(session.SessionId, target: "NGC1", accepted: true);
            acc.GradingStatus = 1;
            _db.SaveImageRecord(acc);
            var pend = TestDataFactory.MakeImage(session.SessionId, target: "NGC1", accepted: false);
            pend.GradingStatus = 0;
            _db.SaveImageRecord(pend);
            var rej = TestDataFactory.MakeImage(session.SessionId, target: "NGC1", accepted: false);
            rej.GradingStatus = 2;
            _db.SaveImageRecord(rej);

            var rows = _db.GetSessionsForTarget("NGC1");
            var row = rows.Single();
            // Accepted + Pending = 2 frames, 600s integration. Rejected (2) excluded.
            Assert.Equal(2, row.AcceptedFrames);
            Assert.Equal(600.0, row.IntegrationSeconds, precision: 1);
            Assert.Equal(3, row.FrameCount);
        }

        // ── ImageRecord.CountsAsAccepted ─────────────────────────────────────

        [Theory]
        // CountsAsAccepted = Accepted || GradingStatus == 0
        // Mirrors ReportGenerator.IsRejected (which inverts this).
        [InlineData(true,  -1, true)]   // NINA-accepted, never TS-graded
        [InlineData(true,   0, true)]   // accepted + pending (transient)
        [InlineData(true,   1, true)]   // accepted by TS
        [InlineData(false,  0, true)]   // TS pending, legacy Accepted=false → still counts (the bug)
        [InlineData(false,  1, false)]  // unreachable in practice (TS-accepted sets Accepted=1) but formula stays strict
        [InlineData(false,  2, false)]  // TS rejected
        [InlineData(false, -1, false)]  // NINA-manually rejected (no TS)
        public void ImageRecord_CountsAsAccepted_MatchesGradingMatrix(bool accepted, int gradingStatus, bool expected) {
            var img = new NINA.Plugin.NightSummary.Data.ImageRecord {
                Accepted = accepted,
                GradingStatus = gradingStatus
            };
            Assert.Equal(expected, img.CountsAsAccepted);
        }

        // ── UpdateSessionCameraInfo ───────────────────────────────────────────

        [Fact]
        public void UpdateSessionCameraInfo_Persists_AllFields() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.UpdateSessionCameraInfo(session.SessionId, 4656, 3520, 3.76, 540.0);

            var updated = _db.GetSession(session.SessionId);
            Assert.Equal(4656,  updated.CamXSize);
            Assert.Equal(3520,  updated.CamYSize);
            Assert.Equal(3.76,  updated.PixelSizeMicrons, precision: 2);
            Assert.Equal(540.0, updated.FocalLengthMm,    precision: 1);
        }

        [Fact]
        public void UpdateSessionCameraInfo_OnlyUpdatesWhenCamXSizeIsZero() {
            // First update should apply (CamXSize starts at 0)
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.UpdateSessionCameraInfo(session.SessionId, 4656, 3520, 3.76, 540.0);

            // Second update should be ignored (CamXSize is now 4656, not 0)
            _db.UpdateSessionCameraInfo(session.SessionId, 1234, 1000, 1.0, 100.0);

            var result = _db.GetSession(session.SessionId);
            Assert.Equal(4656, result.CamXSize);
        }

        [Fact]
        public void UpdateSessionCameraInfo_UnknownSessionId_NoException() {
            var ex = Record.Exception(() =>
                _db.UpdateSessionCameraInfo("nonexistent-id", 4656, 3520, 3.76, 540.0));
            Assert.Null(ex);
        }

        // ── GetAllSessionsWithListAggregates ──────────────────────────────────
        // LIGHT-scoped list predicates. Do not copy GetSessionsForTarget AVG
        // gates (those use Accepted=1 OR GradingStatus=0). GetAllSessions() stays
        // SELECT * and must not grow aggregates.

        [Fact]
        public void GetAllSessionsWithListAggregates_EmptyDatabase_ReturnsEmptyList() {
            Assert.Empty(_db.GetAllSessionsWithListAggregates());
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_ZeroImageSession_ReturnedWithZeros() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(session.SessionId, s.SessionId);
            Assert.Equal(0, s.ImageCount);
            Assert.Empty(s.TargetNames);
            Assert.Equal(0, s.TargetCount);
            Assert.Equal(0.0, s.AvgHfr);
            Assert.Equal(0.0, s.AvgFwhm);
            Assert.Equal(0.0, s.AvgGuiding);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_TwoTargets_FirstSeenOrderAndIntegration() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var t0 = new DateTime(2025, 3, 1, 22, 0, 0);
            for (int i = 0; i < 5; i++)
                _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M31", timestamp: t0.AddMinutes(i)));
            for (int i = 0; i < 3; i++)
                _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M42", timestamp: t0.AddHours(1).AddMinutes(i)));
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(8, s.ImageCount);
            Assert.Equal(new[] { "M31", "M42" }, s.TargetNames);
            Assert.Equal(2400.0, s.IntegrationSeconds, precision: 1);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_RejectedLights_InCountNotIntegration() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            for (int i = 0; i < 5; i++)
                _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, accepted: true));
            for (int i = 0; i < 2; i++) {
                var rej = TestDataFactory.MakeImage(session.SessionId, accepted: false);
                rej.GradingStatus = -1;
                _db.SaveImageRecord(rej);
            }
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(7, s.ImageCount);
            Assert.Equal(1500.0, s.IntegrationSeconds, precision: 1);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_PendingCountsTowardImageCountAndIntegration() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var acc = TestDataFactory.MakeImage(session.SessionId, accepted: true);
            acc.GradingStatus = 1;
            _db.SaveImageRecord(acc);
            var pend = TestDataFactory.MakeImage(session.SessionId, accepted: false);
            pend.GradingStatus = 0;
            _db.SaveImageRecord(pend);
            var rej = TestDataFactory.MakeImage(session.SessionId, accepted: false);
            rej.GradingStatus = 2;
            _db.SaveImageRecord(rej);

            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(3, s.ImageCount);
            Assert.Equal(600.0, s.IntegrationSeconds, precision: 1);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_DarkFlatExcluded() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M31"));
            var dark = TestDataFactory.MakeImage(session.SessionId, target: "M31");
            dark.ImageType = "DARK";
            _db.SaveImageRecord(dark);
            var flat = TestDataFactory.MakeImage(session.SessionId, target: "calibration");
            flat.ImageType = "FLAT";
            _db.SaveImageRecord(flat);

            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(1, s.ImageCount);
            Assert.Equal(new[] { "M31" }, s.TargetNames);
            Assert.Equal(300.0, s.IntegrationSeconds, precision: 1);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_RejectedLightHfrIncludedInAvg() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, hfr: 2.0, accepted: true));
            var rej = TestDataFactory.MakeImage(session.SessionId, hfr: 4.0, accepted: false);
            rej.GradingStatus = -1;
            _db.SaveImageRecord(rej);
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(3.0, s.AvgHfr, precision: 2);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_AllZeroHfr_AvgIsZero() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, hfr: 0));
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(0.0, s.AvgHfr);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_CommaInTargetName_IsOneEntry() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M31, Andromeda"));
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(new[] { "M31, Andromeda" }, s.TargetNames);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_TargetNamesOrderedByMinTimestampNotInsertOrder() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var later = new DateTime(2025, 3, 1, 23, 0, 0);
            var earlier = new DateTime(2025, 3, 1, 22, 0, 0);
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M42", timestamp: later));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId, target: "M31", timestamp: earlier));
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(new[] { "M31", "M42" }, s.TargetNames);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_InProgressStillReturnedByReader() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(session.SessionId, s.SessionId);
            Assert.True(s.SessionEnd <= s.SessionStart);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_AutoFinalizedRoundTrips() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.FinalizeSession(session.SessionId, session.SessionStart.AddHours(6), reportSent: false, autoFinalized: true);
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.True(s.AutoFinalized);
        }

        [Fact]
        public void GetAllSessions_DoesNotGrowAggregates() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            _db.SaveImageRecord(TestDataFactory.MakeImage(session.SessionId));
            var plain = _db.GetAllSessions().Single();
            Assert.Equal(0, plain.ImageCount);
            Assert.Equal(0.0, plain.IntegrationSeconds);
            Assert.Empty(plain.TargetNames);
        }

        [Fact]
        public void GetAllSessionsWithListAggregates_NullColumnsCountAsLightExcludedFromIntegrationAndAvgs() {
            var session = CreateSession(new DateTime(2025, 3, 1, 21, 0, 0));
            using (var conn = new SQLiteConnection($"Data Source={_dbPath};Version=3;")) {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO Images (SessionId, Timestamp, TargetName, Filter,
                                        ExposureDuration, HFR, Accepted, GradingStatus, ImageType)
                    VALUES (@sid, @ts, 'NULLROW', 'Ha', NULL, NULL, NULL, NULL, NULL)";
                cmd.Parameters.AddWithValue("@sid", session.SessionId);
                cmd.Parameters.AddWithValue("@ts", new DateTime(2025, 3, 1, 22, 0, 0).ToString("o"));
                cmd.ExecuteNonQuery();
            }
            var s = _db.GetAllSessionsWithListAggregates().Single();
            Assert.Equal(1, s.ImageCount);
            Assert.Equal(0.0, s.IntegrationSeconds);
            Assert.Equal(0.0, s.AvgHfr);
            Assert.Equal(new[] { "NULLROW" }, s.TargetNames);
        }
    }
}
