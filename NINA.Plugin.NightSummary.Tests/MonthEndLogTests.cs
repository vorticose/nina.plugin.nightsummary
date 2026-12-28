using NINA.Plugin.NightSummary.Data;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// NINA goes on in a new log file at the first of each month. A session that runs past that
    /// midnight is in two files, and only the first used to be read.
    /// </summary>
    public class MonthEndLogTests : IDisposable {

        private const string Night = "20261130-182925-3.2.0.9001.10300";
        private static readonly DateTime Start = new DateTime(2026, 11, 30, 18, 43, 0);
        private static readonly DateTime End   = new DateTime(2026, 12, 1, 5, 58, 0);

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ns_monthend_" + Guid.NewGuid().ToString("N"));

        public MonthEndLogTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private string Write(string name, params string[] lines) {
            var path = Path.Combine(_dir, name + ".log");
            File.WriteAllLines(path, new[] { "---", "---N.I.N.A.---", "---Version 3.2.0.9001---", "---", "---" }.Concat(lines));
            return path;
        }

        private static string[] Item(string from, string to, string item) => new[] {
            $"{from}|INFO|SequenceItem.cs|Run|208|Starting Category: X, Item: {item}",
            $"{to}|INFO|SequenceItem.cs|Run|254|Finishing Category: X, Item: {item}" };

        private const string Light = "TakeExposure, ExposureTime 600, Gain 100, Offset 19, ImageType LIGHT, Binning 1x1";

        [Fact]
        public void BothFilesAreRead_AlsoAnExposureAcrossMidnight() {
            var straddling = Item("2026-11-30T23:55:00.0000", "2026-12-01T00:05:04.0000", Light);
            var first  = Write(Night + "-202611", Item("2026-11-30T23:00:00.0000", "2026-11-30T23:10:04.0000", Light).Append(straddling[0]).ToArray());
            Write(Night + "-202612", new[] { straddling[1] }
                .Concat(Item("2026-12-01T03:00:00.0000", "2026-12-01T03:02:00.0000", "RunAutofocus"))
                .Concat(Item("2026-12-01T05:30:00.0000", "2026-12-01T05:40:04.0000", Light)).ToArray());

            var events = NinaLogParser.ParseFiles(NinaLogParser.WithLaterParts(first), Start, End, 3, out _);

            var lights = events.Where(e => e.EventType == "Exposure").ToList();
            Assert.Equal(3, lights.Count);
            Assert.Equal(604, lights[1].DurationSeconds, 1);
            Assert.Contains(events, e => e.EventType == "Autofocus" && e.StartTime.Day == 1);
            Assert.DoesNotContain(events, e => e.EventType == "AbortedExposure");
        }

        [Fact]
        public void OnlyLaterPartsOfTheSameProcess_InOrder() {
            var part = Write(Night + "-202611");
            var big  = Write(Night + "-202611_001");
            var next = Write(Night + "-202612");
            var far  = Write(Night + "-202701");
            Write("20261130-182925-3.2.0.9001.1030-202612");  // another process id
            Write("20261201-200000-3.2.0.9001.10300-202612"); // the same id, started later
            Write("robocopy-20261201-000000");

            Assert.Equal(new[] { part, big, next, far }, NinaLogParser.WithLaterParts(part));
            Assert.Equal(new[] { next, far }, NinaLogParser.WithLaterParts(next));
        }

        [Fact]
        public void NameThatIsNotNinas_IsReadAlone() {
            var path = Write("nina_test_1");
            Assert.Equal(new[] { path }, NinaLogParser.WithLaterParts(path));
        }
    }
}
