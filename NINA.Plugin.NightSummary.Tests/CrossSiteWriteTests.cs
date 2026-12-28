using NINA.Plugin.NightSummary.Server;
using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {

    /// <summary>The server has no login, so a page from another site must not be able to change anything.</summary>
    public class CrossSiteWriteTests {

        [Theory]
        [InlineData("POST",   "http://evil.example",      "192.168.1.5:8181", "text/plain",                        true)]
        [InlineData("POST",   "http://evil.example",      "192.168.1.5:8181", null,                                true)]
        [InlineData("POST",   "null",                     "192.168.1.5:8181", "application/x-www-form-urlencoded", true)]
        [InlineData("DELETE", "http://evil.example",      "192.168.1.5:8181", null,                                true)]
        [InlineData("POST",   "http://evil.example",      null,               "text/plain",                        true)]
        [InlineData("GET",    "http://evil.example",      "192.168.1.5:8181", null,                                false)]
        [InlineData("POST",   null,                       "192.168.1.5:8181", "text/plain",                        false)] // a program
        [InlineData("POST",   "http://192.168.1.5:8181",  "192.168.1.5:8181", "text/plain",                        false)] // our own page
        [InlineData("POST",   "http://RIG:5000",          "rig:8181",         null,                                false)] // another port of this machine
        [InlineData("POST",   "http://[fd7a::1]:8181",    "[fd7a::1]:8181",   null,                                false)]
        [InlineData("POST",   "https://ns.example.com",   "127.0.0.1:8181",   "application/json; charset=utf-8",   false)] // behind a proxy
        public void WritesFromAnotherSite_AreRecognized(string method, string? origin, string? host, string? type, bool refused) {
            var req = new TcpHttpRequest { HttpMethod = method };
            if (origin != null) req.Headers["Origin"] = origin;
            if (host != null)   req.Headers["Host"] = host;
            if (type != null)   req.Headers["Content-Type"] = type;
            Assert.Equal(refused, DashboardServer.IsWriteFromAnotherSite(req));
        }

        [Fact]
        public async Task Server_RefusesThem_AndNeverAllowsTheBrowserToSendJson() {
            var server = new DashboardServer(new TnsEndpointsTests.StubDataSource(), new TnsEndpointsTests.StubSettings(),
                new TnsEndpointsTests.StubWebAssets(), new TnsEndpointsTests.StubLogger(), new TnsEndpointsTests.StubPaths(), regen: null);
            var port = TnsEndpointsTests.GetFreePort();
            await server.StartAsync(port, "localhost");
            try {
                using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/") };
                async Task<HttpResponseMessage> Send(HttpMethod method, string? origin) {
                    var m = new HttpRequestMessage(method, "api/clientlog") { Content = new StringContent("{}", Encoding.UTF8, "text/plain") };
                    if (origin != null) m.Headers.Add("Origin", origin);
                    return await http.SendAsync(m);
                }
                Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "http://evil.example")).StatusCode);
                Assert.NotEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, $"http://localhost:{port}")).StatusCode);
                Assert.NotEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, null)).StatusCode);
                Assert.False((await Send(HttpMethod.Options, "http://evil.example")).Headers.Contains("Access-Control-Allow-Headers"));
            } finally { await server.StopAsync(); }
        }
    }
}
