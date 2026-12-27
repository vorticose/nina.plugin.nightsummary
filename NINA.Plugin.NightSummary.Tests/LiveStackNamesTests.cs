using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Session;
using NINA.Plugin.NightSummary.Tests.Fixtures;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    // Live Stack names a target by its file-name form, so "IC 59/63" arrives as "IC 59-63".
    // Its stacks used to be left out of the report without a word.
    public class LiveStackNamesTests {

        [Theory]
        [InlineData("IC 59-63 Ghosts of Cas", "IC 59/63 Ghosts of Cas")]
        [InlineData("IC 59_63 Ghosts of Cas", "IC 59/63 Ghosts of Cas")]
        [InlineData("ic 59-63 ghosts of cas", "IC 59/63 Ghosts of Cas")]
        [InlineData("M 42", "M 42")]
        [InlineData("m 42", "M 42")]
        public void Resolve_FindsTheSessionTarget(string stack, string expected) {
            Assert.Equal(expected, LiveStackNames.Resolve(stack, new[] { "M 42", "IC 59/63 Ghosts of Cas" }));
        }

        [Fact]
        public void Resolve_SameNameWinsOverSameFileForm() {
            var targets = new[] { "Panel 1/2", "Panel 1-2" };
            Assert.Equal("Panel 1-2", LiveStackNames.Resolve("Panel 1-2", targets));
            Assert.Equal("Panel 1/2", LiveStackNames.Resolve("Panel 1/2", targets));
        }

        [Theory]
        [InlineData("M 31")]
        [InlineData(null)]
        public void Resolve_UnknownName_ReturnsNull(string? stack) {
            Assert.Null(LiveStackNames.Resolve(stack, new[] { "M 42", "" }));
        }

        [Fact]
        public async Task Report_ShowsStacksOfATargetWithASlash() {
            var s = SettingsManager.Instance.Current;
            var saved = (s.ShowLiveStackImages, s.ShowSkyThumbnails, s.ShowNextNightPreview, s.ReportDetailLevel);
            try {
                s.ShowLiveStackImages = true;
                s.ShowSkyThumbnails = s.ShowNextNightPreview = false;
                s.ReportDetailLevel = 2;
                var data = TestDataFactory.MakeReportData(targets: new[] { "IC 59/63" });
                data.LiveStackImages = new List<LiveStackImage> {
                    new LiveStackImage { Target = "IC 59-63", Filter = "Ha", IsMonochrome = true, StackCount = 21, JpegData = new byte[] { 1, 2, 3 } }
                };

                var html = await TestDeps.NewReportGenerator().GenerateHtmlReport(data);

                Assert.Contains("Live Stack (1 image)", html);
                Assert.Contains("Ha &middot; 21 frames", html);
            } finally {
                (s.ShowLiveStackImages, s.ShowSkyThumbnails, s.ShowNextNightPreview, s.ReportDetailLevel) = saved;
            }
        }
    }
}
