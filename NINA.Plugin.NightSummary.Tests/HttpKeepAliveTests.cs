using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Dashboard.Abstractions;
using NINA.Plugin.NightSummary.Server;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {
    /// <summary>
    /// Connection reuse on the dashboard's own HTTP server, driven over raw sockets so
    /// the tests see exactly what is on the wire. The danger with reuse is framing: if
    /// the two ends disagree about where a message ends, the next one is garbage. So
    /// these check that ordinary requests share a connection, and that everything
    /// ambiguous still closes it.
    /// </summary>
    public class HttpKeepAliveTests : IAsyncLifetime {

        private string _root = null!;
        private DashboardServer _server = null!;
        private int _port;

        public async Task InitializeAsync() {
            _root = Path.Combine(Path.GetTempPath(), $"ns_keepalive_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "reports"));
            _server = MakeServer();
            _port = GetFreePort();
            await _server.StartAsync(_port, "localhost");
        }

        public async Task DisposeAsync() {
            try { await _server.StopAsync(); } catch { }
            try { Directory.Delete(_root, true); } catch { }
        }

        // ── Policy ───────────────────────────────────────────────────────────

        [Theory]
        [InlineData("GET",  "HTTP/1.1", null,                 true,  false, true)]
        [InlineData("POST", "HTTP/1.1", "keep-alive",         true,  false, true)]
        [InlineData("GET",  "HTTP/1.0", "keep-alive",         true,  false, false)]
        [InlineData("GET",  null,       null,                 true,  false, false)]
        [InlineData("GET",  "HTTP/1.1", "close",              true,  false, false)]
        [InlineData("GET",  "HTTP/1.1", "TE, Close",          true,  false, false)]
        [InlineData("HEAD", "HTTP/1.1", null,                 true,  false, false)]
        [InlineData("GET",  "HTTP/1.1", null,                 false, false, false)]
        [InlineData("GET",  "HTTP/1.1", null,                 true,  true,  false)]
        public void Allowed_Policy(string method, string version, string connection, bool plain, bool companion, bool expected) {
            Assert.Equal(expected, HttpKeepAlive.Allowed(method, version, connection, plain, companion));
        }

        // ── Reuse ────────────────────────────────────────────────────────────

        [Fact]
        public async Task ManyRequests_ShareOneConnection() {
            using var c = await Connect();
            for (int i = 0; i < 25; i++) {
                var r = await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n");
                Assert.Equal(200, r.Status);
                Assert.Equal("keep-alive", r.Headers["Connection"]);
                Assert.Contains("\"ok\":true", r.Body);
            }
        }

        [Fact]
        public async Task PageThenRevalidation_NotModifiedHasNoBodyAndConnectionSurvives() {
            using var c = await Connect();
            var page = await c.Send("GET / HTTP/1.1\r\nHost: x\r\n\r\n");
            Assert.Equal(200, page.Status);
            var again = await c.Send($"GET / HTTP/1.1\r\nHost: x\r\nIf-None-Match: {page.Headers["ETag"]}\r\n\r\n");
            Assert.Equal(304, again.Status);
            Assert.False(again.Headers.ContainsKey("Content-Length"));
            Assert.Equal("", again.Body);
            Assert.Equal(200, (await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n")).Status);
        }

        [Fact]
        public async Task PostBody_IsConsumedSoTheNextRequestIsRead() {
            using var c = await Connect();
            var body = "{\"level\":\"info\",\"message\":\"GET /nope HTTP/1.1\\r\\n\\r\\n\"}";
            var post = await c.Send($"POST /api/clientlog HTTP/1.1\r\nHost: x\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");
            Assert.NotEqual(0, post.Status);
            Assert.Contains("\"ok\":true", (await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n")).Body);
        }

        [Fact]
        public async Task ErrorResponses_KeepTheConnectionInStep() {
            using var c = await Connect();
            Assert.Equal(404, (await c.Send("GET /api/no-such-route HTTP/1.1\r\nHost: x\r\n\r\n")).Status);
            Assert.Equal(405, (await c.Send("PATCH /api/health HTTP/1.1\r\nHost: x\r\n\r\n")).Status);
            Assert.Equal(200, (await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n")).Status);
        }

        [Fact]
        public async Task PipelinedRequests_AreAnsweredInOrder() {
            using var c = await Connect();
            await c.Write("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\nGET /api/no-such-route HTTP/1.1\r\nHost: x\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n");
            Assert.Contains("\"ok\":true", (await c.Read()).Body);
            Assert.Equal(404, (await c.Read()).Status);
            Assert.Contains("defaultRig", (await c.Read()).Body);
        }

        [Fact]
        public async Task GzippedResponse_LengthMatchesTheCompressedBody() {
            using var c = await Connect();
            var page = await c.Send("GET / HTTP/1.1\r\nHost: x\r\nAccept-Encoding: gzip\r\n\r\n");
            Assert.Equal("gzip", page.Headers["Content-Encoding"]);
            Assert.Equal(200, (await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n")).Status);
        }

        [Fact]
        public async Task ReusedConnection_HasNoDelayedAckStall() {
            using var c = await Connect();
            await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n");
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n");
            // A Nagle/delayed-ACK stall costs 40 to 200 ms per response, so 0.8 s or more.
            Assert.True(sw.ElapsedMilliseconds < 700, $"20 small responses took {sw.ElapsedMilliseconds} ms");
        }

        // ── Everything ambiguous closes ──────────────────────────────────────

        [Theory]
        [InlineData("GET /api/health HTTP/1.0\r\nHost: x\r\n\r\n")]
        [InlineData("GET /api/health HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n")]
        [InlineData("HEAD /api/health HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("GET /api/health HTTP/1.1\r\nHost: x\r\nX-Companion-Dashboard-Port: 8182\r\n\r\n")]
        [InlineData("GET /api/health HTTP/1.1\r\nHost: x\r\nAuthorization: Bearer nope\r\n\r\n")]
        [InlineData("POST /api/health HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("POST /api/health HTTP/1.1\r\nHost: x\r\nContent-Length: 0\r\nContent-Length: 40\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("POST /api/health HTTP/1.1\r\nHost: x\r\nContent-Length : 5\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("GET /api/health HTTP/1.1\r\nHost: x\r\n Folded: y\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("GET /api/health HTTP/1.1\r\nHost: x\r\nno colon here\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("POST /api/health HTTP/1.1\r\nHost: x\r\nContent-Length: -1\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("POST /api/health HTTP/1.1\r\nHost: x\r\nContent-Length: +5\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        [InlineData("POST /api/health HTTP/1.1\r\nHost: x\r\nContent-Length: 99999999999\r\n\r\nGET /api/mode HTTP/1.1\r\nHost: x\r\n\r\n")]
        public async Task AmbiguousOrOptedOut_ClosesAfterOneResponse(string raw) {
            using var c = await Connect();
            // Read while writing: closing with unread bytes resets the connection, which
            // can throw away a response the client has not picked up yet.
            var reading = c.ReadToEnd();
            await c.Write(raw);
            var all = await reading;
            // Exactly one status line: a second would mean leftover bytes were taken
            // for another request.
            Assert.Equal(1, all.Split("HTTP/1.1 ").Length - 1);
            Assert.Contains("Connection: close", all);
        }

        // ── Many clients, shutdown, vanished clients ─────────────────────────

        [Fact]
        public async Task ConcurrentClients_EachGetTheirOwnAnswers() {
            await Task.WhenAll(Enumerable.Range(0, 24).Select(async n => {
                using var c = await Connect();
                for (int i = 0; i < 40; i++) {
                    bool mode = (n + i) % 2 == 0;
                    var r = await c.Send($"GET {(mode ? "/api/mode" : "/api/health")} HTTP/1.1\r\nHost: x\r\n\r\n");
                    Assert.Equal(200, r.Status);
                    Assert.Equal(mode, r.Body.Contains("defaultRig"));
                }
            }));
        }

        [Fact]
        public async Task Stop_ClosesIdleConnectionsAndThePortCanBeReused() {
            using var c = await Connect();
            await c.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n");
            await _server.StopAsync();
            Assert.Equal("", await c.ReadToEnd(TimeSpan.FromSeconds(5)));

            _server = MakeServer();
            var sw = Stopwatch.StartNew();
            await _server.StartAsync(_port, "localhost");
            Assert.True(sw.ElapsedMilliseconds < 3000, $"rebind took {sw.ElapsedMilliseconds} ms");
            using var again = await Connect();
            Assert.Equal(200, (await again.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n")).Status);
        }

        [Fact]
        public async Task ClientsThatVanish_DoNotHurtTheServer() {
            for (int i = 0; i < 30; i++) {
                var c = await Connect();
                if (i % 3 == 0) await c.Write("GET /api/hea");                    // mid-request
                if (i % 3 == 1) await c.Write("GET / HTTP/1.1\r\nHost: x\r\n\r\n"); // never reads
                c.Abort();
            }
            using var ok = await Connect();
            Assert.Equal(200, (await ok.Send("GET /api/health HTTP/1.1\r\nHost: x\r\n\r\n")).Status);
        }

        [Fact]
        public async Task HttpClient_WorksAcrossReuse() {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
            for (int i = 0; i < 10; i++) {
                Assert.Contains("ok", await http.GetStringAsync("/api/health"));
                Assert.Contains("<html", await http.GetStringAsync("/"));
                using var post = await http.PostAsync("/api/clientlog", new StringContent("{\"level\":\"info\",\"message\":\"hi\"}"));
                Assert.True((int)post.StatusCode < 500);
            }
        }

        // ── Raw client ───────────────────────────────────────────────────────

        private sealed record Reply(int Status, Dictionary<string, string> Headers, string Body);

        private sealed class RawClient : IDisposable {
            private readonly TcpClient _tcp; private readonly NetworkStream _s;
            public RawClient(TcpClient tcp) { _tcp = tcp; _tcp.NoDelay = true; _s = tcp.GetStream(); }
            public Task Write(string raw) => _s.WriteAsync(Encoding.UTF8.GetBytes(raw)).AsTask();
            public async Task<Reply> Send(string raw) { await Write(raw); return await Read(); }
            public async Task<Reply> Read() {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n")) {
                    if (await _s.ReadAsync(one, limit.Token) == 0) throw new IOException("closed after: " + head);
                    head.Append((char)one[0]);
                }
                var lines = head.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var headers = lines.Skip(1).Select(l => l.Split(": ", 2)).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
                var body = new byte[headers.TryGetValue("Content-Length", out var n) ? int.Parse(n) : 0];
                await _s.ReadExactlyAsync(body, limit.Token);
                return new Reply(int.Parse(lines[0].Split(' ')[1]), headers, Encoding.UTF8.GetString(body));
            }
            public async Task<string> ReadToEnd(TimeSpan? within = null) {
                using var limit = new CancellationTokenSource(within ?? TimeSpan.FromSeconds(10));
                using var ms = new MemoryStream();
                try { await _s.CopyToAsync(ms, limit.Token); }
                catch (IOException) { /* reset: the server closed with our extra bytes unread */ }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
            public void Abort() { _tcp.LingerState = new LingerOption(true, 0); _tcp.Dispose(); }
            public void Dispose() => _tcp.Dispose();
        }

        private async Task<RawClient> Connect() {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, _port);
            return new RawClient(tcp);
        }

        private DashboardServer MakeServer() => new DashboardServer(
            data: new EmptyDataSource(), settings: new Settings(), webAssets: new Assets(),
            externalLog: new SilentLogger(), paths: new Paths(_root), regen: null, companion: null, tokenStore: null);

        private static int GetFreePort() {
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
            try { return ((IPEndPoint)l.LocalEndpoint).Port; } finally { l.Stop(); }
        }

        private sealed class EmptyDataSource : IDashboardDataSource {
            public readonly List<SessionRecord> Sessions = new List<SessionRecord>();
            public readonly Dictionary<string, List<ImageRecord>> Images = new Dictionary<string, List<ImageRecord>>();

            public Task<IReadOnlyList<SessionRecord>> GetAllSessionsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<SessionRecord>>(Sessions);
            public Task<SessionRecord?> GetSessionAsync(string sessionId, CancellationToken ct = default)
                => Task.FromResult<SessionRecord?>(null);
            public Task<IReadOnlyList<ImageRecord>> GetImagesAsync(string sessionId, CancellationToken ct = default) {
                return Task.FromResult<IReadOnlyList<ImageRecord>>(
                    Images.TryGetValue(sessionId, out var list) ? list : new List<ImageRecord>());
            }
            public Task<IReadOnlyList<SessionEvent>> GetEventsAsync(string sessionId, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<SessionEvent>>(Array.Empty<SessionEvent>());
            public Task<IReadOnlyList<TimingEvent>> GetTimingEventsAsync(string sessionId, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<TimingEvent>>(Array.Empty<TimingEvent>());
            public Task<IReadOnlyList<TargetDetail>> GetTargetDetailsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<TargetDetail>>(Array.Empty<TargetDetail>());
            public Task<IReadOnlyList<TargetSessionDetail>> GetSessionsForTargetAsync(string targetName, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<TargetSessionDetail>>(Array.Empty<TargetSessionDetail>());
            public Task<IReadOnlyDictionary<string, double>> GetLatestPositionAnglesAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>());
            public Task<bool> IsTargetSchedulerAvailableAsync(CancellationToken ct = default) => Task.FromResult(false);
            public Task<IReadOnlyList<TsProjectInfo>> GetTSProjectsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<TsProjectInfo>>(Array.Empty<TsProjectInfo>());
            public Task<TsApiSettings?> GetTSApiSettingsAsync(CancellationToken ct = default)
                => Task.FromResult<TsApiSettings?>(null);
            public Task<TsImageAugment?> GetTsImageAugmentAsync(string targetName, string filterName, DateTime timestamp, int windowSeconds, double exposureDurationSeconds, CancellationToken ct = default)
                => Task.FromResult<TsImageAugment?>(null);
            public Task<string?> LoadReportHtmlAsync(string sessionId, CancellationToken ct = default)
                => Task.FromResult<string?>(null);
            public Task<byte[]?> LoadLivestackImageAsync(string sessionId, string filename, CancellationToken ct = default)
                => Task.FromResult<byte[]?>(null);
            public Task<string?> LoadLivestackManifestAsync(string sessionId, CancellationToken ct = default)
                => Task.FromResult<string?>(null);
            public Task<int> ResyncTsGradingAsync(string sessionId, CancellationToken ct = default)
                => Task.FromResult(0);
        }

        private sealed class Settings : IPluginSettings {
            private readonly NightSummarySettings _s = new NightSummarySettings();
            public NightSummarySettings Current => _s;
            public void Save() { }
            public string PluginVersion => "test";
            public string Mode => "primary";
        }

        // dashboard.js is padded past HttpCompression.MinBytes so the page is
        // big enough to be gzipped.
        private sealed class Assets : IWebAssets {
            public Task<byte[]?> ReadAsync(string name, CancellationToken ct = default) {
                byte[]? bytes = name switch {
                    "dashboard.html" => Encoding.UTF8.GetBytes(
                        "<!DOCTYPE html><html lang=\"en\"{{READONLY_ATTR}}><head><style>{{STYLES}}</style></head>" +
                        "<body><img src=\"{{ICON}}\"><span>v{{VERSION}}</span><script>{{SCRIPTS}}</script></body></html>"),
                    "dashboard.css"     => Encoding.UTF8.GetBytes("body { }"),
                    "dashboard.js"      => Encoding.UTF8.GetBytes("// stub\n" + string.Concat(Enumerable.Repeat("function f() { return 1; }\n", 200))),
                    "flatpickr.min.css" => Encoding.UTF8.GetBytes(""),
                    "flatpickr.min.js"  => Encoding.UTF8.GetBytes(""),
                    "report-icon.png"   => Array.Empty<byte>(),
                    _                   => null
                };
                return Task.FromResult(bytes);
            }
        }

        private sealed class SilentLogger : IDashboardLogger {
            public void Info(string m) { }
            public void Warn(string m) { }
            public void Error(string m, Exception? ex = null) { }
            public void Debug(string m) { }
        }

        private sealed class Paths : IDashboardPaths {
            private readonly string _tmp;
            public Paths(string root) => _tmp = root;
            public string DataDir       => _tmp;
            public string ReportsDir    => Path.Combine(_tmp, "reports");
            public string LogsDir       => Path.Combine(_tmp, "logs");
            public string HipsCacheDir  => Path.Combine(_tmp, "hips");
            public string DatabasePath  => Path.Combine(_tmp, "test.sqlite");
            public string ThumbsRoot    => Path.Combine(_tmp, "thumbs");
            public string ReportHtmlPath(string s)     => Path.Combine(ReportsDir, s + ".html");
            public string ReportSettingsPath(string s) => Path.Combine(ReportsDir, s + ".settings.json");
            public string LivestackDir(string s)       => Path.Combine(ReportsDir, "livestack", s);
            public string LivestackManifestPath(string s) => Path.Combine(LivestackDir(s), "manifest.json");
            public string LivestackImagePath(string s, string f) => Path.Combine(LivestackDir(s), f);
        }
    }
}
