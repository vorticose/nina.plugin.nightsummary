using NINA.Plugin.NightSummary.Data;
using System;
using System.IO;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// Disk-bounded retention pass tests. Builds a fake thumbs root with a few
    /// session dirs of known size + age, runs Apply, asserts which dirs survive.
    ///
    /// See RAW_THUMBNAILS_DESIGN.md §"Retention".
    /// </summary>
    public class ThumbnailRetentionTests : IDisposable {

        private readonly string _root;

        public ThumbnailRetentionTests() {
            _root = Path.Combine(Path.GetTempPath(), "ns_retention_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose() {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }

        // A readable name for a session, as the GUID its folder is really named by.
        private static string Sid(string name) =>
            new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(name))).ToString();

        // Creates {root}/{session id}/1_sm.jpg of {bytes} length.
        private void Seed(string name, int bytes) {
            var dir = Path.Combine(_root, Sid(name));
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "1_sm.jpg"), new byte[bytes]);
        }

        // ── KeepAll ───────────────────────────────────────────────────────────

        [Fact]
        public void KeepAll_RemovesNothing() {
            Seed("a", 1024); Seed("b", 1024);
            var s = new NightSummarySettings { CaptureRawThumbnails = true, ThumbnailRetentionMode = "KeepAll" };
            var r = ThumbnailRetention.Apply(_root, s, sid => DateTime.UtcNow);

            Assert.Equal(0, r.SessionsRemoved);
            Assert.Equal(2, r.SessionsScanned);
            Assert.True(Directory.Exists(Path.Combine(_root, Sid("a"))));
            Assert.True(Directory.Exists(Path.Combine(_root, Sid("b"))));
        }

        // ── Disabled (master toggle off) ──────────────────────────────────────

        [Fact]
        public void Disabled_RemovesNothing_EvenInRolloverMode() {
            Seed("a", 1024);
            var s = new NightSummarySettings {
                CaptureRawThumbnails = false,   // master off
                ThumbnailRetentionMode = "RolloverByDays",
                ThumbnailRetentionDays = 1
            };
            var r = ThumbnailRetention.Apply(_root, s, sid => DateTime.UtcNow.AddDays(-365));

            Assert.Equal(0, r.SessionsRemoved);
            Assert.Equal(0, r.SessionsScanned);   // early return
            Assert.True(Directory.Exists(Path.Combine(_root, Sid("a"))));
        }

        // ── RolloverByDays ────────────────────────────────────────────────────

        [Fact]
        public void RolloverByDays_RemovesOnlyOlderThanCutoff() {
            Seed("recent", 1024);
            Seed("old",    1024);
            var s = new NightSummarySettings {
                CaptureRawThumbnails = true,
                ThumbnailRetentionMode = "RolloverByDays",
                ThumbnailRetentionDays = 30
            };

            var r = ThumbnailRetention.Apply(_root, s, sid =>
                sid == Sid("old") ? DateTime.UtcNow.AddDays(-90) : DateTime.UtcNow.AddDays(-3));

            Assert.Equal(1, r.SessionsRemoved);
            Assert.True(Directory.Exists(Path.Combine(_root, Sid("recent"))));
            Assert.False(Directory.Exists(Path.Combine(_root, Sid("old"))));
        }

        // Not in our database: another PC may keep its thumbnails in the same folder.
        [Theory]
        [InlineData("RolloverByDays")]
        [InlineData("RolloverByGB")]
        public void UnknownSession_IsLeftAlone_HoweverOld(string mode) {
            Seed("orphan", 4096);
            Directory.SetLastWriteTimeUtc(Path.Combine(_root, Sid("orphan")), DateTime.UtcNow.AddYears(-1));
            var s = new NightSummarySettings {
                CaptureRawThumbnails = true, ThumbnailRetentionMode = mode,
                ThumbnailRetentionDays = 1, ThumbnailRetentionMaxGB = 1.0 / (1024.0 * 1024.0)
            };
            var r = ThumbnailRetention.Apply(_root, s, sid => null);

            Assert.Equal(0, r.SessionsRemoved);
            Assert.True(File.Exists(Path.Combine(_root, Sid("orphan"), "1_sm.jpg")));
        }

        // ── RolloverByGB ──────────────────────────────────────────────────────

        [Fact]
        public void RolloverByGB_KeepsNewestUntilCapReached() {
            // Three 1 KB sessions; cap at 0.000002 GB ≈ 2 KB → should drop the
            // oldest one. Newest two run to 2 KB exactly which is still > cap
            // (running total only crosses cap on third), so only the third
            // (oldest) gets removed.
            Seed("new", 1024);
            Seed("mid", 1024);
            Seed("old", 1024);
            var s = new NightSummarySettings {
                CaptureRawThumbnails = true,
                ThumbnailRetentionMode = "RolloverByGB",
                ThumbnailRetentionMaxGB = 2.0 / (1024.0 * 1024.0)   // ~2 KB cap
            };
            var r = ThumbnailRetention.Apply(_root, s, sid =>
                sid == Sid("old") ? DateTime.UtcNow.AddDays(-2)
              : sid == Sid("mid") ? DateTime.UtcNow.AddDays(-1)
              : DateTime.UtcNow);

            Assert.True(Directory.Exists(Path.Combine(_root, Sid("new"))));
            Assert.True(Directory.Exists(Path.Combine(_root, Sid("mid"))));
            Assert.False(Directory.Exists(Path.Combine(_root, Sid("old"))));
            Assert.Equal(1, r.SessionsRemoved);
        }

        [Fact]
        public void RolloverByGB_CapZero_NoOp() {
            Seed("a", 1024);
            var s = new NightSummarySettings {
                CaptureRawThumbnails = true,
                ThumbnailRetentionMode = "RolloverByGB",
                ThumbnailRetentionMaxGB = 0.0
            };
            var r = ThumbnailRetention.Apply(_root, s, sid => DateTime.UtcNow);

            Assert.Equal(0, r.SessionsRemoved);
            Assert.True(Directory.Exists(Path.Combine(_root, Sid("a"))));
        }

        // ── Files that are not ours ───────────────────────────────────────────

        // The storage folder can be any folder the user picks, such as the drive their
        // images are on. Before v3.4.0 every old folder in it was deleted at NINA start.
        [Theory]
        [InlineData("RolloverByDays")]
        [InlineData("RolloverByGB")]
        public void OtherFoldersInTheStorageFolder_AreNeverTouched(string mode) {
            Seed("old", 4096);
            var files = new[] {
                Path.Combine(_root, "M31", "Light_001.fits"),
                Path.Combine(_root, "M31", "1_sm.jpg"),
                Path.Combine(_root, "NGC7000", "2026-01-01", "Light_002.fits"),
                Path.Combine(_root, "Processed", "final.jpg"),
                Path.Combine(_root, "loose.fits"),
            };
            foreach (var f in files) {
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                File.WriteAllBytes(f, new byte[4096]);
            }
            foreach (var d in Directory.GetDirectories(_root)) Directory.SetLastWriteTimeUtc(d, DateTime.UtcNow.AddYears(-1));
            var s = new NightSummarySettings {
                CaptureRawThumbnails = true, ThumbnailRetentionMode = mode,
                ThumbnailRetentionDays = 30, ThumbnailRetentionMaxGB = 1.0 / (1024.0 * 1024.0)
            };

            var r = ThumbnailRetention.Apply(_root, s, sid => sid == Sid("old") ? DateTime.UtcNow.AddDays(-90) : null);

            Assert.All(files, f => Assert.True(File.Exists(f), f));
            Assert.False(Directory.Exists(Path.Combine(_root, Sid("old"))));
            Assert.Equal(1, r.SessionsScanned);
            Assert.Equal(1, r.SessionsRemoved);
        }

        [Fact]
        public void SessionFolder_KeepsFilesThatAreNotThumbnails() {
            Seed("old", 1024);
            var dir = Path.Combine(_root, Sid("old"));
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "mine");
            File.WriteAllText(Path.Combine(dir, "M31.jpg"), "mine");
            var s = new NightSummarySettings {
                CaptureRawThumbnails = true, ThumbnailRetentionMode = "RolloverByDays", ThumbnailRetentionDays = 30
            };

            var r = ThumbnailRetention.Apply(_root, s, sid => DateTime.UtcNow.AddDays(-90));
            var again = ThumbnailRetention.Apply(_root, s, sid => DateTime.UtcNow.AddDays(-90));

            Assert.False(File.Exists(Path.Combine(dir, "1_sm.jpg")));
            Assert.True(File.Exists(Path.Combine(dir, "notes.txt")));
            Assert.True(File.Exists(Path.Combine(dir, "M31.jpg")));
            Assert.Equal(1, r.SessionsRemoved);
            Assert.Equal(0, again.SessionsRemoved);
        }

        // ── Missing root ──────────────────────────────────────────────────────

        [Fact]
        public void MissingRoot_ReturnsEmptyResult() {
            var nonexistent = Path.Combine(Path.GetTempPath(), "ns_missing_" + Guid.NewGuid().ToString("N"));
            var s = new NightSummarySettings {
                CaptureRawThumbnails = true,
                ThumbnailRetentionMode = "RolloverByDays",
                ThumbnailRetentionDays = 1
            };
            var r = ThumbnailRetention.Apply(nonexistent, s, sid => DateTime.UtcNow.AddDays(-100));
            Assert.Equal(0, r.SessionsScanned);
            Assert.Equal(0, r.SessionsRemoved);
        }
    }
}
