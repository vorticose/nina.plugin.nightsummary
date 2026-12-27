using NINA.Plugin.NightSummary.Dashboard.Abstractions;
using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Server;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>
    /// Regenerating a report changes the plugin's live settings while it runs and puts them
    /// back afterwards. Two at once used to put back each other's temporary values, which
    /// then stayed and were saved. These drive the real server over HTTP.
    /// </summary>
    public class RegenerateGateTests : IAsyncLifetime {

        private const string NightA = "aaaaaaaa-1111-4b2c-8d3e-111111111111";
        private const string NightB = "bbbbbbbb-2222-4b2c-8d3e-222222222222";

        private readonly TnsEndpointsTests.StubSettings _settings = new();
        private readonly TnsEndpointsTests.StubDataSource _data = new();
        private readonly SlowRegenerator _regen;
        private DashboardServer _server = null!;
        private HttpClient _http = null!;

        public RegenerateGateTests() { _regen = new SlowRegenerator(_settings); }

        public async Task InitializeAsync() {
            _data.Sessions.Add(new SessionRecord { SessionId = NightA, SessionStart = DateTime.Now.AddDays(-2), SessionEnd = DateTime.Now.AddDays(-1.7) });
            _server = new DashboardServer(_data, _settings, new TnsEndpointsTests.StubWebAssets(),
                new TnsEndpointsTests.StubLogger(), new TnsEndpointsTests.StubPaths(), regen: _regen);
            var port = TnsEndpointsTests.GetFreePort();
            await _server.StartAsync(port, "localhost");
            _http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/"), Timeout = TimeSpan.FromSeconds(30) };
        }

        public async Task DisposeAsync() {
            _regen.Hold.TrySetResult();
            _http.Dispose();
            await _server.StopAsync();
        }

        [Fact]
        public async Task TwoAtOnce_RunOneAfterTheOther_AndLeaveTheSettingsAlone() {
            var s = _settings.Current;
            s.ReportLightMode = false; s.ShowSkyThumbnails = true; s.ShowNextNightPreview = true; s.ReportDetailLevel = 2;
            _regen.Hold.SetResult();

            var both = await Task.WhenAll(
                Post($"api/sessions/{NightA}/regenerate", "{\"reportLightMode\":true,\"reportDetailLevel\":0}"),
                Post($"api/sessions/{NightB}/regenerate", "{\"reportLightMode\":false,\"showSkyThumbnails\":false,\"reportDetailLevel\":1}"));

            Assert.All(both, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Equal(1, _regen.MostAtOnce);
            Assert.Equal((true, true, 0),   _regen.Seen[NightA]);
            Assert.Equal((false, false, 1), _regen.Seen[NightB]);
            Assert.Equal((false, true, true, 2), (s.ReportLightMode, s.ShowSkyThumbnails, s.ShowNextNightPreview, s.ReportDetailLevel));
        }

        [Fact]
        public async Task OneDuringRegenerateAll_IsRefusedWithAReason_AndWorksAfterwards() {
            _settings.Current.ReportLightMode = false;
            Assert.Equal(HttpStatusCode.Accepted, (await Post("api/regenerate-all", "{\"reportLightMode\":true}")).StatusCode);
            await WaitUntil(() => _regen.Seen.ContainsKey(NightA));
            Assert.True(DashboardServer.IsRegenerating); // closing NINA now must not save the settings

            var refused = await Post($"api/sessions/{NightB}/regenerate", "{}");
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("Regenerate All is running", await refused.Content.ReadAsStringAsync());

            _regen.Hold.SetResult();
            await WaitUntil(() => _http.GetStringAsync("api/regenerate-all/status").Result.Contains("\"done\""));
            await WaitUntil(() => !_settings.Current.ReportLightMode && !DashboardServer.IsRegenerating);
            Assert.Equal(HttpStatusCode.OK, (await Post($"api/sessions/{NightB}/regenerate", "{}")).StatusCode);
        }

        private Task<HttpResponseMessage> Post(string path, string json) =>
            _http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));

        private static async Task WaitUntil(Func<bool> ready) {
            for (int i = 0; i < 200 && !ready(); i++) await Task.Delay(25);
            Assert.True(ready(), "timed out");
        }

        // Notes which settings it was run with, and takes long enough for two to overlap.
        private sealed class SlowRegenerator : IReportRegenerator {
            private readonly IPluginSettings _settings;
            private int _running;
            public SlowRegenerator(IPluginSettings settings) { _settings = settings; }
            public TaskCompletionSource Hold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public System.Collections.Concurrent.ConcurrentDictionary<string, (bool light, bool sky, int detail)> Seen { get; } = new();
            public int MostAtOnce;
            public bool IsAvailable => true;
            public async Task<string?> RegenerateAsync(string sessionId, CancellationToken ct = default) {
                MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
                var s = _settings.Current;
                Seen[sessionId] = (s.ReportLightMode, s.ShowSkyThumbnails, s.ReportDetailLevel);
                await Hold.Task;
                await Task.Delay(300, ct);
                Interlocked.Decrement(ref _running);
                return null;
            }
        }
    }
}
