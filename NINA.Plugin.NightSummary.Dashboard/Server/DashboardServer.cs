using NINA.Plugin.NightSummary.Data;
using NINA.Plugin.NightSummary.Dashboard.Abstractions;
using NINA.Plugin.NightSummary.Dashboard.WebAssets;
using NINA.Plugin.NightSummary.Reporting;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Plugin.NightSummary.Server {

    public partial class DashboardServer {

        private TcpListener _tcpListener;
        private CancellationTokenSource cts;
        // Root-level, rig-agnostic: shared logs dir + dashboard cache DB + hips
        // cache all live under the companion's top-level data dir, never under a
        // single rig (so the cache is shared and GUID-keyed across rigs).
        private readonly string cachePath;
        private readonly string dataDir;
        // Multi-rig: the server resolves ?rig=<id> to a backend per request instead
        // of holding one fixed data source / paths / controller. _currentRig is set
        // at the top of HandleRequest and flows through the async call chain via
        // AsyncLocal; outside a request (startup, prewarm, background loops) the
        // properties below fall back to the registry default.
        private readonly IRigRegistry _rigs;
        private readonly System.Threading.AsyncLocal<RigBackend> _currentRig = new();
        private readonly IPluginSettings _settings;
        private readonly IWebAssets _webAssets;
        private readonly IDashboardLogger _external;
        private readonly ICompanionTokenStore _tokenStore; // null in companion mode (only primary serves /api/companion/info|pair|revoke)
        private readonly HashSet<string> _loggedUnknownRigs = new(StringComparer.Ordinal);

        // The rig serving the current request (or the default outside one). All
        // the per-rig accessors below resolve through this so existing handler
        // code — which references _data / _paths / dbPath / reportsDir / _regen /
        // _companion — keeps working unchanged, now scoped to the active rig.
        private RigBackend CurrentRig => _currentRig.Value ?? _rigs.Default;
        private IDashboardDataSource _data => CurrentRig.Data;
        private IDashboardPaths _paths => CurrentRig.Paths;       // kept so ThumbsRoot stays settings-aware
        private IReportRegenerator _regen => CurrentRig.Regen;     // null when regeneration disabled
        private ICompanionController _companion => CurrentRig.Companion;  // null in primary mode
        private ISessionMaintenance _maintenance => CurrentRig.Maintenance; // null in companion mode
        private string dbPath => _paths.DatabasePath;
        private string reportsDir => _paths.ReportsDir;
        // Read-only mode: when true, this DashboardServer instance refuses every non-GET
        // request with HTTP 403, suppresses destructive UI in the dashboard HTML via a
        // data-readonly attribute on the <html> element, and tags every response with an
        // X-Read-Only header. Designed for parallel-port deployment behind a reverse
        // proxy or Tailscale Funnel so the public-facing instance can't mutate state.
        private readonly bool _readOnly;
        public bool ReadOnly => _readOnly;
        private string cachedDashboardHtml;
        // ETag of the last dashboard HTML served; recomputed only when the
        // assembled string changes (every request under hot reload).
        private string _dashboardEtag;
        private string _dashboardEtagSource;
        private DashboardLog log;
        private readonly HashSet<string> _loggedUserAgents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ── Sync helpers wrap the async data source so server code can call DbX() inline
        //    inside Linq/Select expressions without rewriting every block to async/Task.WhenAll.
        //    Server traffic is low (single-user LAN), so the brief block here is acceptable. ──
        private IReadOnlyList<SessionRecord>     DbSessions()                        => _data.GetAllSessionsAsync().GetAwaiter().GetResult();
        private SessionRecord                    DbSession(string sessionId)         => _data.GetSessionAsync(sessionId).GetAwaiter().GetResult();
        private IReadOnlyList<ImageRecord>       DbImages(string sessionId)          => _data.GetImagesAsync(sessionId).GetAwaiter().GetResult();
        private IReadOnlyList<SessionEvent>      DbEvents(string sessionId)          => _data.GetEventsAsync(sessionId).GetAwaiter().GetResult();
        private IReadOnlyList<TimingEvent>       DbTimingEvents(string sessionId)    => _data.GetTimingEventsAsync(sessionId).GetAwaiter().GetResult();
        private IReadOnlyList<TargetDetail>      DbTargetDetails()                   => _data.GetTargetDetailsAsync().GetAwaiter().GetResult();
        private List<TargetSessionDetail>        DbSessionsForTarget(string name)    => _data.GetSessionsForTargetAsync(name).GetAwaiter().GetResult().ToList();
        private bool                             TsAvailable()                       => _data.IsTargetSchedulerAvailableAsync().GetAwaiter().GetResult();
        private List<TsProjectInfo>              TsProjects()                        => _data.GetTSProjectsAsync().GetAwaiter().GetResult().ToList();
        private (bool enabled, int port, string host) TsApi() {
            var s = _data.GetTSApiSettingsAsync().GetAwaiter().GetResult();
            return s != null ? (s.Enabled, s.Port, s.Host) : (false, 0, "localhost");
        }

        // Regenerate-all progress tracking. regenAllRunning is an int so we can use
        // Interlocked.CompareExchange for an atomic check-and-set gate — concurrent
        // POSTs would otherwise both pass the bool check before either flipped it.
        private int regenAllRunning;
        // Regenerating changes the live settings and puts them back afterwards, so only one may
        // run at a time. Two that overlap each restore the other's temporary values for good.
        // Static, because the settings outlive a server that is stopped and started again.
        private static readonly SemaphoreSlim _regenGate = new SemaphoreSlim(1, 1);

        // True while the live settings hold a regeneration's temporary values.
        public static bool IsRegenerating => _regenGate.CurrentCount == 0;
        private volatile int regenAllCurrent;
        private volatile int regenAllTotal;
        private volatile int regenAllGenerated;
        private volatile int regenAllFailed;
        private volatile string regenAllStatus; // "running", "done", "error"
        private volatile string regenAllError;

        // Thumbnail cache: sessionId -> list of (target, dataUri)
        // ConcurrentDictionary because multiple HTTP threads can hit Remove/TryGetValue
        // simultaneously; the previous Dictionary made check-then-remove non-atomic and
        // produced sporadic cache corruption under load.
        private readonly ConcurrentDictionary<string, List<ThumbnailEntry>> thumbnailCache = new();

        private class ThumbnailEntry {
            public string target { get; set; }
            // Image src for the card. Embedded report thumbnails are served as a
            // versioned URL (/api/sessions/{id}/target-thumb/{i}?v=...) so the browser
            // caches the JPEG instead of re-downloading base64 inside JSON on every
            // render; a plain https:// survey URL passes through unchanged. The name
            // predates that and is kept for compatibility.
            public string dataUri { get; set; }
            public string fovSvg { get; set; }  // SVG overlay with FOV rectangle (from report)
            // The report's original data: URI, served by HandleGetTargetThumb.
            [JsonIgnore] public string inlineDataUri { get; set; }
        }

        // Altitude chart cache: sessionId -> { svg, legend }
        private readonly ConcurrentDictionary<string, object> altitudeChartCache = new();

        // Live stack cache: sessionId -> { target -> list of entries }
        private readonly ConcurrentDictionary<string, Dictionary<string, List<LiveStackEntry>>> livestackCache = new();

        // Whole-database aggregates that walk every session's images (filters, stats
        // summary) but only change when the database does. Keyed by name + DB path so
        // each rig has its own entry; the stamp is the DB and WAL file state, which
        // moves on every write (NINA writes land in the WAL first) and when a
        // companion sync swaps the file.
        private readonly ConcurrentDictionary<string, (string stamp, object value)> _dbMemo = new();

        private string DbStamp() {
            var db  = new FileInfo(dbPath);
            var wal = new FileInfo(dbPath + "-wal");
            return db.LastWriteTimeUtc.Ticks + ":" + db.Length + ":" +
                   (wal.Exists ? wal.LastWriteTimeUtc.Ticks + ":" + wal.Length : "-");
        }

        // Stamp is read before computing, so a write that lands mid-compute just
        // makes the next call recompute.
        private T DbMemo<T>(string name, Func<T> compute) {
            var key = name + "|" + dbPath;
            var stamp = DbStamp();
            if (_dbMemo.TryGetValue(key, out var hit) && hit.stamp == stamp) return (T)hit.value;
            var value = compute();
            _dbMemo[key] = (stamp, value);
            return value;
        }

        private class LiveStackEntry {
            public string target { get; set; }
            public string filter { get; set; }
            public string url { get; set; }
            public string label { get; set; }
            public bool isComposite { get; set; }
        }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };

        public bool IsRunning { get; private set; }
        public string Url { get; private set; }
        public string TailscaleUrl { get; private set; }
        public string ZeroTierUrl { get; private set; }

        // Single-rig ctor — primary mode, read-only mirror, dev harness, tests.
        // Wraps the one (data, paths, regen, companion) tuple into a trivial
        // single-entry registry so the multi-rig request path below is exercised
        // uniformly (Resolve always returns this one backend).
        public DashboardServer(
            IDashboardDataSource data,
            IPluginSettings settings,
            IWebAssets webAssets,
            IDashboardLogger externalLog,
            IDashboardPaths paths,
            IReportRegenerator regen,
            ICompanionController companion = null,
            ICompanionTokenStore tokenStore = null,
            bool readOnly = false,
            ISessionMaintenance maintenance = null)
            : this(new SingleRigRegistry(new RigBackend("primary", "Primary", true,
                       data  ?? throw new ArgumentNullException(nameof(data)),
                       paths ?? throw new ArgumentNullException(nameof(paths)),
                       regen, companion, maintenance)),
                   settings, webAssets, externalLog, tokenStore, readOnly) { }

        // Multi-rig ctor — companion mode passes a registry with one backend per
        // paired rig. The server resolves ?rig= to a backend per request.
        public DashboardServer(
            IRigRegistry rigs,
            IPluginSettings settings,
            IWebAssets webAssets,
            IDashboardLogger externalLog,
            ICompanionTokenStore tokenStore = null,
            bool readOnly = false) {
            _rigs       = rigs       ?? throw new ArgumentNullException(nameof(rigs));
            _settings   = settings   ?? throw new ArgumentNullException(nameof(settings));
            _webAssets  = webAssets  ?? throw new ArgumentNullException(nameof(webAssets));
            _external   = externalLog ?? throw new ArgumentNullException(nameof(externalLog));
            _tokenStore = tokenStore;  // optional — non-null only in primary mode
            _readOnly   = readOnly;

            // Shared root-level paths (logs, cache) hang off the registry root,
            // not any single rig. Per-rig dbPath/reportsDir resolve lazily via the
            // properties above.
            this.dataDir    = rigs.RootDataDir;
            this.cachePath  = Path.Combine(dataDir, "nightsummary-dashboard-cache.sqlite");
            Directory.CreateDirectory(_rigs.Default.Paths.ReportsDir);
        }

        /// <summary>
        /// Starts the HTTP server bound to all interfaces (0.0.0.0).
        /// TcpListener is used instead of HttpListener so no urlacl registration or
        /// admin rights are required — HttpListener routes through HTTP.sys which
        /// enforces namespace reservations for any binding other than localhost.
        /// </summary>
        public Task StartAsync(int port) => StartAsync(port, IPAddress.Any);

        // Used by the dev harness; maps a host string to an IPAddress.
        public Task StartAsync(int port, string host) {
            var addr = host switch {
                "+" or "*" or "0.0.0.0" => IPAddress.Any,
                "localhost"              => IPAddress.Loopback,
                _                       => IPAddress.TryParse(host, out var ip) ? ip : IPAddress.Any,
            };
            return StartAsync(port, addr);
        }

        // Bind the listener, retrying briefly if the port is still held. The
        // common path binds on the first attempt with zero delay. The retry
        // only matters on a dashboard-initiated restart, where the outgoing
        // process may still be releasing the port for a few hundred ms when the
        // fresh one starts (notably the Windows companion, which self-respawns
        // with no external watchdog). Without this the new process would die on
        // SocketException 10048 and the Restart button would appear broken.
        private void StartListenerWithRetry(TcpListener listener, int port) {
            const int maxAttempts = 12;   // ~6s worst case at 500ms spacing
            const int delayMs     = 500;
            for (int attempt = 1; ; attempt++) {
                try {
                    listener.Start();
                    if (attempt > 1) log?.Info($"Port {port} acquired on attempt {attempt}.");
                    return;
                } catch (SocketException ex)
                      when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < maxAttempts) {
                    log?.Warn($"Port {port} still in use (attempt {attempt}/{maxAttempts}) — retrying in {delayMs}ms…");
                    Thread.Sleep(delayMs);
                }
            }
        }

        private Task StartAsync(int port, IPAddress bindAddress) {
            if (IsRunning) return Task.CompletedTask;

            try {
                var logsDir = Path.Combine(dataDir, "logs");
                Directory.CreateDirectory(logsDir);
                DashboardLog.PurgeOldLogs(logsDir);
                // Per-instance DashboardLog (NOT the static Init/Shutdown singleton).
                // When two servers run in the same process (main 8186 + read-only
                // mirror 8282), the static path had the mirror's Init clobber the
                // main's writer + replace the singleton — main's per-request log
                // calls then went to a closed writer and silently no-op'd. We then
                // had zero visibility into restart attempts on the main port.
                // Filename includes the port so the two instances don't share a
                // file when they happen to init in the same second.
                var logPath = Path.Combine(logsDir, $"dashboard-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}-{port}.log");
                log = new DashboardLog(logPath);
                log.Open();

                cts = new CancellationTokenSource();
                _tcpListener = new TcpListener(bindAddress, port);
                StartListenerWithRetry(_tcpListener, port);

                var hostname = Dns.GetHostName();
                Url = $"http://{hostname}:{port}";
                TailscaleUrl = GetTailscaleUrl(port);
                ZeroTierUrl  = GetZeroTierUrl(port);
                IsRunning = true;

                // Fire-and-forget the request loop
                _ = AcceptLoop(cts.Token);

                // Initialize the persistent dashboard cache DB
                InitCacheDb();

                // Pre-warm altitude chart cache in background so first page load is instant
                _ = Task.Run(() => WarmAltitudeChartCache(cts.Token));

                log.Info($"NightSummary {_settings.PluginVersion ?? "unknown"} starting");
                log.Info($"Server started on port {port} — local: {Url}" +
                    (TailscaleUrl != null ? $", tailnet: {TailscaleUrl}" : "") +
                    (ZeroTierUrl  != null ? $", zerotier: {ZeroTierUrl}" : ""));
                var dbExists = File.Exists(dbPath);
                var dbSize   = dbExists ? $"{new FileInfo(dbPath).Length / 1024.0 / 1024.0:F1} MB" : "not found";
                log.Info($"DB: {dbPath} ({dbSize})");
                log.Info($"Reports: {reportsDir}");
                _ = Task.Run(async () => {
                    try {
                        var sessions = await _data.GetAllSessionsAsync();
                        log?.Info($"DB: {sessions.Count} session(s) on record");
                    } catch (Exception ex) {
                        log?.Warn($"Could not read session count at startup: {ex.Message}");
                    }
                });

                _external.Info($"NightSummary: Local dashboard started at {Url}");
                if (TailscaleUrl != null)
                    _external.Info($"NightSummary: Tailnet URL: {TailscaleUrl}");
                if (ZeroTierUrl != null)
                    _external.Info($"NightSummary: ZeroTier URL: {ZeroTierUrl}");
            } catch (Exception ex) {
                _external.Error($"NightSummary: Failed to start local dashboard. {ex.Message}");
                log?.Error("Server failed to start", ex);
                IsRunning = false;
                throw;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync() {
            if (!IsRunning) return Task.CompletedTask;

            try {
                cts?.Cancel();
                _tcpListener?.Stop();
                _tcpListener = null;
                IsRunning = false;
                Url = null;
                TailscaleUrl = null;
                ZeroTierUrl  = null;
                log?.Info("Server stopped");
                _external.Info("NightSummary: Local dashboard stopped");
                // Close THIS server's log only — don't touch DashboardLog.Instance
                // (the static singleton) because the other server in this process
                // (mirror or main) may still own it.
                log?.Close();
                log = null;
            } catch (Exception ex) {
                _external.Error($"NightSummary: Error stopping local dashboard. {ex.Message}");
            }

            return Task.CompletedTask;
        }

        public string GetReportsDirectory() => reportsDir;

        private async Task AcceptLoop(CancellationToken ct) {
            while (!ct.IsCancellationRequested) {
                try {
                    var client = await _tcpListener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleTcpClient(client, ct), ct);
                } catch (OperationCanceledException) {
                    break;
                } catch (ObjectDisposedException) {
                    break;
                } catch (SocketException) {
                    break;
                } catch (Exception ex) {
                    log?.Error("Accept loop error", ex);
                    _external.Error($"NightSummary: Dashboard accept error. {ex.Message}");
                }
            }
        }

        private async Task HandleTcpClient(TcpClient client, CancellationToken ct) {
            try {
                using (client) {
                    client.ReceiveTimeout = 10_000;
                    client.SendTimeout    = 30_000;
                    // Headers and body are separate writes. On a connection that stays
                    // open, Nagle would hold the second one until the client's delayed
                    // ACK (up to 200 ms).
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    // Capture the peer IP up front so it survives the request parse.
                    // Used by the auth middleware to auto-detect each companion's
                    // reachable push URL — no manual configuration needed.
                    IPAddress remoteIp = null;
                    try {
                        if (client.Client?.RemoteEndPoint is IPEndPoint ep) remoteIp = ep.Address;
                    } catch { /* socket may have closed already; non-fatal */ }
                    for (int served = 1; !ct.IsCancellationRequested; served++) {
                        if (!await ServeOneRequestAsync(stream, remoteIp, served < HttpKeepAlive.MaxRequestsPerConnection, ct)) return;
                    }
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                // Server stopping: idle connections end here.
            } catch (IOException) {
                // Client went away between or during requests (tab closed, phone asleep).
            } catch (Exception ex) {
                log?.Error($"Client handler error: {ex.Message}");
            }
        }

        // One request and its response. True when the connection can take another. A
        // method of its own so that nothing of a finished request, such as a report of
        // several MB, stays in memory while the connection sits idle.
        private async Task<bool> ServeOneRequestAsync(Stream stream, IPAddress remoteIp, bool mayKeepAlive, CancellationToken ct) {
            var req = await ReadNextRequestAsync(stream, ct);
            if (req == null) return false;
            req.RemoteIp = remoteIp;
            var res = new TcpHttpResponse(stream);
            res.AcceptsGzip = req.Headers.TryGetValue("Accept-Encoding", out var acceptEncoding)
                              && HttpCompression.AcceptsGzip(acceptEncoding);
            res.KeepAlive   = req.KeepAlive && mayKeepAlive;
            try {
                await HandleRequest(req, res);
            } finally {
                res.Close();
            }
            return res.ConnectionReusable;
        }

        // Waits for the next request on a connection. Null when the client closed it,
        // stayed idle past the limit, or sent something unreadable; the caller then
        // closes. NetworkStream's ReceiveTimeout does not apply to async reads, so the
        // limits are enforced with a timer.
        private static async Task<TcpHttpRequest> ReadNextRequestAsync(Stream stream, CancellationToken ct) {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try {
                timer.CancelAfter(HttpKeepAlive.IdleTimeout + HttpKeepAlive.IdleGrace);
                var first = new byte[1];
                if (await stream.ReadAsync(first, 0, 1, timer.Token) == 0) return null;
                timer.CancelAfter(HttpKeepAlive.RequestReadTimeout);
                return await ParseHttpRequestAsync(stream, first[0], timer.Token);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                return null;
            }
        }

        private static async Task<TcpHttpRequest> ParseHttpRequestAsync(Stream stream, byte firstByte, CancellationToken ct) {
            // Read one byte at a time until \r\n\r\n (end of HTTP headers)
            var headerBytes = new List<byte>(1024) { firstByte };
            var one = new byte[1];
            while (true) {
                int n = await stream.ReadAsync(one, 0, 1, ct);
                if (n == 0) return null;
                headerBytes.Add(one[0]);
                int c = headerBytes.Count;
                if (c >= 4
                    && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n'
                    && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
                    break;
                if (c > 16_384) return null; // header too large
            }

            var headerText  = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines       = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;
            var requestParts = lines[0].Split(' ');
            if (requestParts.Length < 2) return null;

            var method  = requestParts[0].ToUpperInvariant();
            var rawPath = requestParts[1];

            long contentLength = 0;
            string userAgent = null;
            string authorization = null;
            int? companionDashPort = null;
            // Plain framing: at most one well-formed Content-Length and no
            // Transfer-Encoding (which this parser does not decode).
            bool plainFraming = true, sawLength = false;
            var headers = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++) {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0) {
                    if (lines[i].Length > 0) plainFraming = false;
                    continue;
                }
                // "Content-Length : 5" and folded lines are invalid, and a proxy in
                // front may read them differently than this parser does.
                if (char.IsWhiteSpace(lines[i][0]) || char.IsWhiteSpace(lines[i][colon - 1])) plainFraming = false;
                var name = lines[i].Substring(0, colon).Trim();
                var val  = lines[i].Substring(colon + 1).Trim();
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)) {
                    bool valid = long.TryParse(val, System.Globalization.NumberStyles.None,
                                               System.Globalization.CultureInfo.InvariantCulture, out contentLength);
                    if (!valid || sawLength) plainFraming = false;
                    sawLength = true;
                }
                else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                    plainFraming = false;
                else if (string.Equals(name, "User-Agent", StringComparison.OrdinalIgnoreCase))
                    userAgent = val;
                else if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))
                    authorization = val;
                else if (string.Equals(name, "X-Companion-Dashboard-Port", StringComparison.OrdinalIgnoreCase)
                         && int.TryParse(val, out var p) && p > 0 && p <= 65535)
                    companionDashPort = p;
                // Anything else (X-Sync-Trigger, future low-traffic custom
                // headers) lives in the generic Headers bag for handlers to
                // pluck by name without growing the typed property surface.
                headers[name] = val;
            }

            if (!rawPath.StartsWith("/")) rawPath = "/" + rawPath;
            Uri uri;
            try   { uri = new Uri("http://localhost" + rawPath); }
            catch { return null; }

            var queryString = ParseTcpQueryString(uri.Query);

            Stream bodyStream = Stream.Null;
            if (contentLength > 64 * 1024 * 1024) plainFraming = false;
            // Without plain framing the body's end is unknown, so it is left unread:
            // waiting for bytes that may never come would hold the connection.
            if (contentLength > 0 && plainFraming) {
                var bodyBytes = new byte[contentLength];
                int offset = 0;
                while (offset < (int)contentLength) {
                    int read = await stream.ReadAsync(bodyBytes, offset, (int)contentLength - offset, ct);
                    if (read == 0) { plainFraming = false; break; }
                    offset += read;
                }
                bodyStream = new MemoryStream(bodyBytes);
            }

            return new TcpHttpRequest {
                HttpMethod              = method,
                Url                     = uri,
                QueryString             = queryString,
                ContentLength64         = contentLength,
                InputStream             = bodyStream,
                UserAgent               = userAgent,
                Authorization           = authorization,
                CompanionDashboardPort  = companionDashPort,
                Headers                 = headers,
                KeepAlive               = HttpKeepAlive.Allowed(
                    method,
                    requestParts.Length > 2 ? requestParts[2].Trim() : null,
                    headers.TryGetValue("Connection", out var connection) ? connection : null,
                    plainFraming,
                    isCompanionClient: headers.ContainsKey("X-Companion-Dashboard-Port") || authorization != null),
                // RemoteIp set by HandleTcpClient after this returns.
            };
        }

        private static System.Collections.Specialized.NameValueCollection ParseTcpQueryString(string query) {
            var result = new System.Collections.Specialized.NameValueCollection();
            if (string.IsNullOrEmpty(query)) return result;
            foreach (var pair in query.TrimStart('?').Split('&')) {
                if (string.IsNullOrEmpty(pair)) continue;
                var eq = pair.IndexOf('=');
                if (eq < 0)
                    result[TcpUnescape(pair)] = "";
                else
                    result[TcpUnescape(pair.Substring(0, eq))] = TcpUnescape(pair.Substring(eq + 1));
            }
            return result;
        }

        private static string TcpUnescape(string s) {
            try { return Uri.UnescapeDataString(s.Replace("+", " ")); }
            catch { return s; }
        }

        private async Task HandleRequest(TcpHttpRequest req, TcpHttpResponse res) {
            var path = req.Url.AbsolutePath.TrimEnd('/');
            if (string.IsNullOrEmpty(path)) path = "/";

            // Scope this request to the rig named by ?rig=<id>. Missing/unknown id
            // resolves to the default rig (back-compat for bookmarks, the read-only
            // mirror, and primary-mode JS that never sends the param). Set before
            // any handler runs so every _data / _paths / _companion access below
            // reads the right rig; AsyncLocal carries it through the await chain.
            var rigId = req.QueryString["rig"];
            var backend = _rigs.Resolve(rigId);
            _currentRig.Value = backend;
            if (!string.IsNullOrEmpty(rigId) && !string.Equals(backend.Id, rigId, StringComparison.Ordinal)) {
                lock (_loggedUnknownRigs) {
                    if (_loggedUnknownRigs.Add(rigId))
                        log?.Warn($"Unknown rig '{rigId}' — serving default rig '{backend.Id}' instead.");
                }
            }

            var done = log?.BeginRequest(req.HttpMethod, path);
            var ua = req.UserAgent;
            if (!string.IsNullOrEmpty(ua)) {
                lock (_loggedUserAgents) {
                    if (_loggedUserAgents.Add(ua))
                        log?.Info($"Client: {ua}");
                }
            }

            // Stamp every response from a read-only instance with X-Read-Only: true so
            // proxies, monitoring, and integration tests can detect the mode without
            // having to inspect the HTML. Header is set before any 403 short-circuit
            // so even rejection responses carry the signal.
            if (_readOnly) {
                res.Headers["X-Read-Only"] = "true";
            }

            // Read-only servers refuse every non-GET/HEAD method up front. This is a
            // single chokepoint that doesn't depend on per-route discipline, so new
            // POST/PUT/DELETE routes added later are auto-blocked without needing to
            // be added to an allowlist or remembered in code review.
            if (_readOnly && req.HttpMethod != "GET" && req.HttpMethod != "HEAD") {
                await WriteJson(res, 403, new { error = "Read-only mode — write actions disabled" });
                done?.Invoke(403, "readonly");
                return;
            }

            if (IsWriteFromAnotherSite(req)) {
                await WriteJson(res, 403, new { error = "Refused: this request came from another website" });
                done?.Invoke(403, $"cross-site from {req.Headers["Origin"]}");
                return;
            }

            // Falling back to the default rig is fine for reading. A change meant for a rig that
            // is gone must not land on another one: a stale setup tab once re-paired it.
            if (req.HttpMethod != "GET" && req.HttpMethod != "HEAD" && !string.IsNullOrEmpty(rigId)
                && _rigs.SupportsManagement && !string.Equals(backend.Id, rigId, StringComparison.Ordinal)) {
                await WriteJson(res, 404, new { error = "That rig no longer exists on this Companion" });
                done?.Invoke(404, $"write to unknown rig '{rigId}'");
                return;
            }

            // Single chokepoint for session-scoped routes: the segment after
            // /api/sessions/ is the session id, which several handlers interpolate
            // straight into a filesystem path ($"{sessionId}.html", livestack/{id},
            // {id}.settings.json — including a write). A GUID is the only legitimate
            // shape, so reject anything carrying separators or "..". This blocks path
            // traversal for every current and future /api/sessions/<id>/... route
            // without relying on each handler to re-validate. ("/api/sessions" with no
            // id is the list endpoint and is intentionally exempt.)
            var sessionScopedPrefix =
                path.StartsWith("/api/sessions/", StringComparison.Ordinal) ? "/api/sessions/"
                : path.StartsWith("/api/nightsummary/sessions/", StringComparison.Ordinal) ? "/api/nightsummary/sessions/"
                : path.StartsWith("/api/nightsummary/report/", StringComparison.Ordinal) ? "/api/nightsummary/report/"
                : null;
            if (sessionScopedPrefix != null) {
                var seg = path.Substring(sessionScopedPrefix.Length);
                var slash = seg.IndexOf('/');
                var idSeg = Uri.UnescapeDataString(slash >= 0 ? seg.Substring(0, slash) : seg);
                if (!IsSafeSessionId(idSeg)) {
                    await WriteJson(res, 400, new { error = "Invalid session id" });
                    done?.Invoke(400, "invalid session id");
                    return;
                }
            }

            try {
                if (req.HttpMethod == "GET") {
                    if (path == "/api/health") {
                        // Unauthenticated — used by the dashboard's reconnect
                        // poller and external uptime checks. But if the caller
                        // happens to carry a valid bearer + the companion port
                        // header (the companion's own ping loop does), use the
                        // opportunity to refresh that entry's PushUrl. Cheap
                        // self-healing for IP / port drift.
                        TrySideUpdatePushUrlIfAuthorized(req);
                        await WriteJson(res, 200, new {
                            status         = "ok",
                            ok             = true,
                            // IsNullOrEmpty, not ?? — a settings impl can return "" (not
                            // null), e.g. a release build with the informational-version
                            // attribute stripped; that must still fall back to the
                            // assembly version so the companion never shows "primary v?".
                            version        = string.IsNullOrEmpty(_settings.PluginVersion)
                                                 ? GetServerAssemblyVersion()
                                                 : _settings.PluginVersion,
                            schemaVersion  = CompanionSchemaVersion,
                            mode           = _settings.Mode ?? "primary",
                        });
                        done?.Invoke(200, null);
                    } else if (path == "/api/mode") {
                        await HandleGetMode(res, done);
                    } else if (path == "/api/export/manifest") {
                        await HandleExportManifest(req, res, done);
                    } else if (path == "/api/export/database") {
                        await HandleExportDatabase(req, res, done);
                    } else if (path == "/api/export/ts-database") {
                        await HandleExportTsDatabase(req, res, done);
                    } else if (path == "/api/export/reports") {
                        await HandleExportReports(req, res, done);
                    } else if (path == "/api/export/thumbs-manifest") {
                        await HandleExportThumbsManifest(req, res, done);
                    } else if (path == "/api/export/thumbs") {
                        await HandleExportThumbs(req, res, done);
                    } else if (path == "/api/export/tonight-cache") {
                        await HandleExportTonightCache(req, res, done);
                    } else if (path == "/api/companion/status") {
                        await HandleCompanionStatus(res, done);
                    } else if (path == "/api/companion/status/all") {
                        await HandleCompanionStatusAll(res, done);
                    } else if (path == "/api/companion/rigs") {
                        await HandleCompanionRigsList(res, done);
                    } else if (path == "/api/companion/config") {
                        await HandleCompanionConfigGet(res, done);
                    } else if (path == "/api/companion/autostart") {
                        await HandleGetAutostart(res, done);
                    } else if (path == "/api/companion/info") {
                        await HandleCompanionInfo(res, done);
                    } else if (path == "/api/companion/update-check") {
                        await HandleCompanionUpdateCheck(req, res, done);
                    } else if (path == "/api/sessions") {
                        await HandleGetSessions(res, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/images")) {
                        var sessionId = ExtractSessionId(path, "/images");
                        await HandleGetSessionImages(res, sessionId, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/events")) {
                        var sessionId = ExtractSessionId(path, "/events");
                        await HandleGetSessionEvents(res, sessionId, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/timing")) {
                        var sessionId = ExtractSessionId(path, "/timing");
                        await HandleGetSessionTiming(res, sessionId, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/report")) {
                        var sessionId = ExtractSessionId(path, "/report");
                        await HandleGetSessionReport(req, res, sessionId, req.QueryString["theme"], done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/thumbnails")) {
                        var sessionId = ExtractSessionId(path, "/thumbnails");
                        await HandleGetSessionThumbnails(res, sessionId, req.QueryString["rig"], done);
                    } else if (path.StartsWith("/api/sessions/") && path.Contains("/target-thumb/")) {
                        // /api/sessions/{id}/target-thumb/{index}
                        var tail = path.Substring("/api/sessions/".Length);
                        var slash = tail.IndexOf("/target-thumb/", StringComparison.Ordinal);
                        await HandleGetTargetThumb(res, Uri.UnescapeDataString(tail.Substring(0, slash)),
                                                   tail.Substring(slash + "/target-thumb/".Length), done);
                    } else if (path.StartsWith("/api/sessions/") && path.Contains("/livestack/")) {
                        // Serve individual live stack image file: /api/sessions/{id}/livestack/{file}.jpg
                        // Target names can contain spaces (e.g. "M 101_R.jpg") — decode them.
                        var afterSessions = path.Substring("/api/sessions/".Length);
                        var slashIdx = afterSessions.IndexOf('/');
                        var sessionId = Uri.UnescapeDataString(afterSessions.Substring(0, slashIdx));
                        var filename = Uri.UnescapeDataString(afterSessions.Substring(slashIdx + "/livestack/".Length));
                        await HandleGetLiveStackImage(res, sessionId, filename, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/livestack")) {
                        var sessionId = ExtractSessionId(path, "/livestack");
                        await HandleGetSessionLiveStack(res, sessionId, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/altitude-chart")) {
                        var sessionId = ExtractSessionId(path, "/altitude-chart");
                        await HandleGetAltitudeChart(res, sessionId, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/settings")) {
                        var sessionId = ExtractSessionId(path, "/settings");
                        await HandleGetSessionSettings(res, sessionId, done);
                    } else if (path.StartsWith("/api/sessions/") && !path.Substring("/api/sessions/".Length).Contains("/")) {
                        var sessionId = path.Substring("/api/sessions/".Length);
                        await HandleGetSession(res, sessionId, done);
                    } else if (path == "/api/stats/targets") {
                        await HandleGetTargetStats(res, done);
                    } else if (path.StartsWith("/api/stats/targets/") && path.EndsWith("/sessions")) {
                        var prefix = "/api/stats/targets/";
                        var suffix = "/sessions";
                        var encoded = path.Substring(prefix.Length, path.Length - prefix.Length - suffix.Length);
                        var targetName = Uri.UnescapeDataString(encoded);
                        await HandleGetTargetSessions(res, targetName, done);
                    } else if (path.StartsWith("/api/stats/projects/") && path.EndsWith("/sessions")) {
                        var pPrefix = "/api/stats/projects/";
                        var pSuffix = "/sessions";
                        var pEncoded = path.Substring(pPrefix.Length, path.Length - pPrefix.Length - pSuffix.Length);
                        var pGuid = Uri.UnescapeDataString(pEncoded);
                        await HandleGetProjectSessions(res, pGuid, done);
                    } else if (path.StartsWith("/api/stats/projects/") && path.EndsWith("/mosaic-thumb")) {
                        var mPrefix = "/api/stats/projects/";
                        var mSuffix = "/mosaic-thumb";
                        var mEncoded = path.Substring(mPrefix.Length, path.Length - mPrefix.Length - mSuffix.Length);
                        var mGuid = Uri.UnescapeDataString(mEncoded);
                        await HandleGetProjectMosaicThumb(req, res, mGuid, done);
                    } else if (path.StartsWith("/api/stats/projects/") && !path.Substring("/api/stats/projects/".Length).Contains("/")) {
                        var projectGuid = Uri.UnescapeDataString(path.Substring("/api/stats/projects/".Length));
                        await HandleGetProjectStats(res, projectGuid, done);
                    } else if (path == "/api/stats/summary") {
                        await HandleGetStatsSummary(res, done);
                    } else if (path == "/api/tonight/preview") {
                        await HandleGetTonightPreview(res, done);
                    } else if (path == "/api/ts/projects") {
                        await HandleGetTsProjects(res, done);
                    } else if (path == "/api/filters") {
                        await HandleGetFilters(res, done);
                    } else if (path.StartsWith("/api/frames/") && path.EndsWith("/thumb")) {
                        // /api/frames/{imageId}/thumb?size=sm|md
                        var fPrefix = "/api/frames/";
                        var fSuffix = "/thumb";
                        var fIdStr  = path.Substring(fPrefix.Length, path.Length - fPrefix.Length - fSuffix.Length);
                        if (!long.TryParse(fIdStr, out var fId)) {
                            await WriteJson(res, 400, new { error = "Invalid frame id" });
                            done?.Invoke(400, "bad id");
                        } else {
                            var size = req.QueryString["size"];
                            await HandleGetFrameThumb(res, fId, size, done);
                        }
                    } else if (path.StartsWith("/api/frames/") && path.EndsWith("/metrics")) {
                        // /api/frames/{imageId}/metrics — NS row + TS augmentation for the lightbox panel
                        var mPrefix = "/api/frames/";
                        var mSuffix = "/metrics";
                        var mIdStr  = path.Substring(mPrefix.Length, path.Length - mPrefix.Length - mSuffix.Length);
                        if (!long.TryParse(mIdStr, out var mId)) {
                            await WriteJson(res, 400, new { error = "Invalid frame id" });
                            done?.Invoke(400, "bad id");
                        } else {
                            await HandleGetFrameMetrics(res, mId, done);
                        }
                    } else if (path.StartsWith("/api/targets/") && path.EndsWith("/frames")) {
                        var tPrefix  = "/api/targets/";
                        var tSuffix  = "/frames";
                        var tEncoded = path.Substring(tPrefix.Length, path.Length - tPrefix.Length - tSuffix.Length);
                        var tName    = Uri.UnescapeDataString(tEncoded);
                        await HandleGetTargetFrames(res, tName, done);
                    } else if (path.StartsWith("/api/projects/") && path.EndsWith("/frames")) {
                        var pjPrefix  = "/api/projects/";
                        var pjSuffix  = "/frames";
                        var pjEncoded = path.Substring(pjPrefix.Length, path.Length - pjPrefix.Length - pjSuffix.Length);
                        var pjGuid    = Uri.UnescapeDataString(pjEncoded);
                        await HandleGetProjectFrames(res, pjGuid, done);
                    } else if (path == "/api/regenerate-all/status") {
                        await HandleRegenAllStatus(res);
                        done?.Invoke(200, null);
                    } else if (path == "/api/settings") {
                        await HandleGetSettings(res);
                        done?.Invoke(200, null);
                    } else if (path == "/setup") {
                        // Companion-only wizard page. When already paired, bounce
                        // back to the main dashboard so users don't reach setup
                        // accidentally after onboarding. ?force=1 bypasses the
                        // bounce so the user can re-enter the wizard from the
                        // Settings tab (re-pair, switch primary, etc.).
                        var force = req.QueryString["force"];
                        if (_companion != null
                            && _companion.GetConfig().IsComplete
                            && string.IsNullOrEmpty(force)) {
                            await Redirect(res, "/", done, "setup → /");
                        } else {
                            await HandleSetupHtml(res, done);
                        }
                    } else if (path == "/setup.js") {
                        await HandleSetupAsset(res, "setup.js", "application/javascript; charset=utf-8", done);
                    } else if (path == "/setup.css") {
                        await HandleSetupAsset(res, "setup.css", "text/css; charset=utf-8", done);
                    } else if (path == "/dashboard.css") {
                        // Standalone-served so the wizard can <link> it for
                        // design-token inheritance. The dashboard itself still
                        // inlines via {{STYLES}} for fewer requests on /.
                        await HandleStaticAsset(res, "dashboard.css", "text/css; charset=utf-8", done);
                    } else if (path == "/api/setup/probe") {
                        await HandleSetupProbe(req, res, done);
                    } else if (path == "/") {
                        // Companion mode + setup not done → redirect to the wizard.
                        // Primary mode (no _companion) always falls through to
                        // the dashboard so the regular UI loads.
                        if (_companion != null && !_companion.GetConfig().IsComplete) {
                            await Redirect(res, "/setup", done, "/ → setup");
                        } else {
                            var dashHtml = GetDashboardHtml();
                            if (!ReferenceEquals(dashHtml, _dashboardEtagSource)) {
                                _dashboardEtag = ContentEtag(dashHtml);
                                _dashboardEtagSource = dashHtml;
                            }
                            if (TryNotModified(req, res, _dashboardEtag)) {
                                done?.Invoke(304, "dashboard html not modified");
                            } else {
                                await WriteRevalidatedHtml(res, dashHtml);
                                done?.Invoke(200, "dashboard html");
                            }
                        }
                    } else if (path.StartsWith("/api/nightsummary/", StringComparison.Ordinal)) {
                        await HandleTnsGet(req, res, path, done);
                    } else {
                        await WriteJson(res, 404, new { error = "Not found" });
                        done?.Invoke(404, null);
                    }
                } else if (req.HttpMethod == "POST") {
                    if (path == "/api/regenerate-all") {
                        await HandleRegenerateAll(req, res, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/regenerate")) {
                        var sessionId = ExtractSessionId(path, "/regenerate");
                        await HandleRegenerateReport(req, res, sessionId, done);
                    } else if (path.StartsWith("/api/sessions/") && path.EndsWith("/resync-ts-grading")) {
                        var sessionId = ExtractSessionId(path, "/resync-ts-grading");
                        await HandleResyncTsGrading(res, sessionId, done);
                    } else if (path == "/api/stats/ts/override") {
                        await HandleTsStatusOverride(req, res, done);
                    } else if (path == "/api/stats/ts/link") {
                        await HandleTsTargetLink(req, res, done);
                    } else if (path == "/api/stats/ts/assign") {
                        await HandleTsAssign(req, res, done);
                    } else if (path == "/api/stats/ts/exclude") {
                        await HandleTsExclude(req, res, done);
                    } else if (path == "/api/stats/projects/custom") {
                        await HandleCustomProjects(req, res, done);
                    } else if (path == "/api/clientlog") {
                        await HandleClientLog(req, res, done);
                    } else if (path == "/api/companion/sync") {
                        await HandleCompanionSync(req, res, done);
                    } else if (path == "/api/companion/quit") {
                        await HandleCompanionQuit(res, done);
                    } else if (path == "/api/companion/restart") {
                        await HandleCompanionRestart(res, done);
                    } else if (path == "/api/companion/update") {
                        await HandleCompanionUpdate(res, done);
                    } else if (path == "/api/companion/autostart") {
                        await HandleSetAutostart(req, res, done);
                    } else if (path == "/api/companion/config") {
                        await HandleCompanionConfigSave(req, res, done);
                    } else if (path == "/api/companion/rigs") {
                        await HandleCompanionRigAdd(req, res, done);
                    } else if (path.StartsWith("/api/companion/rigs/") && path.EndsWith("/remove")) {
                        var remRigId = path.Substring("/api/companion/rigs/".Length,
                            path.Length - "/api/companion/rigs/".Length - "/remove".Length);
                        await HandleCompanionRigRemove(req, res, Uri.UnescapeDataString(remRigId), done);
                    } else if (path.StartsWith("/api/companion/rigs/") && path.EndsWith("/enable")) {
                        var enRigId = path.Substring("/api/companion/rigs/".Length,
                            path.Length - "/api/companion/rigs/".Length - "/enable".Length);
                        await HandleCompanionRigEnable(req, res, Uri.UnescapeDataString(enRigId), done);
                    } else if (path.StartsWith("/api/companion/rigs/") && path.EndsWith("/rename")) {
                        var rnRigId = path.Substring("/api/companion/rigs/".Length,
                            path.Length - "/api/companion/rigs/".Length - "/rename".Length);
                        await HandleCompanionRigRename(req, res, Uri.UnescapeDataString(rnRigId), done);
                    } else if (path == "/api/companion/test-connection") {
                        await HandleCompanionTestConnection(req, res, done);
                    } else if (path == "/api/companion/pair") {
                        await HandleCompanionPair(req, res, done);
                    } else if (path == "/api/companion/revoke") {
                        await HandleCompanionRevoke(req, res, done);
                    } else if (path == "/api/setup/claim") {
                        await HandleSetupClaim(req, res, done);
                    } else if (path == "/api/stats/projects/reset") {
                        await HandleProjectsReset(req, res, done);
                    } else if (path.StartsWith("/api/stats/projects/") && path.EndsWith("/reset")) {
                        var pguid = Uri.UnescapeDataString(path.Substring("/api/stats/projects/".Length,
                            path.Length - "/api/stats/projects/".Length - "/reset".Length));
                        await HandleProjectReset(req, res, pguid, done);
                    } else if (path.StartsWith("/api/nightsummary/", StringComparison.Ordinal)) {
                        await HandleTnsPost(req, res, path, done);
                    } else {
                        await WriteJson(res, 404, new { error = "Not found" });
                        done?.Invoke(404, null);
                    }
                } else if (req.HttpMethod == "DELETE"
                           && path.StartsWith("/api/nightsummary/", StringComparison.Ordinal)) {
                    // DELETE exists only for the TNS namespace; every other verb/path
                    // combination keeps the historical 405. (Read-only mirrors never
                    // get here — the non-GET chokepoint above already returned 403.)
                    await HandleTnsDelete(res, path, done);
                } else {
                    res.StatusCode = 405;
                    res.Close();
                    done?.Invoke(405, null);
                }
            } catch (Exception ex) {
                log?.Error($"Request error: {req.HttpMethod} {path}", ex);
                _external.Error($"NightSummary: Dashboard request error for {req.Url}. {ex.Message}");
                done?.Invoke(500, ex.Message);
                try { await WriteJson(res, 500, new { error = "Internal server error" }); } catch { res.Close(); }
            }
        }

        // This server has no login, so any page open in the user's browser could post to it. A
        // browser names the page's own address in Origin. It also asks before it sends JSON to
        // another site, which this server never allows, so a JSON request that arrives is not
        // from one. That keeps reverse proxies working that put their own name in Host. Programs
        // (the companion, Touch 'N' Stars) send no Origin.
        internal static bool IsWriteFromAnotherSite(TcpHttpRequest req) {
            if (req.HttpMethod == "GET" || req.HttpMethod == "HEAD") return false;
            if (!req.Headers.TryGetValue("Origin", out var origin) || string.IsNullOrEmpty(origin)) return false;
            if (req.Headers.TryGetValue("Content-Type", out var type)
                && type.TrimStart().StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) return false;
            // By name only: Touch 'N' Stars may serve its page from another port of this machine.
            req.Headers.TryGetValue("Host", out var host);
            return !Uri.TryCreate(origin, UriKind.Absolute, out var from)
                || !Uri.TryCreate("http://" + host, UriKind.Absolute, out var to)
                || !string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase);
        }

        private string ExtractSessionId(string path, string suffix) {
            var start = "/api/sessions/".Length;
            var end = path.Length - suffix.Length;
            return path.Substring(start, end - start);
        }

        // Session ids are GUIDs (SessionCollector: Guid.NewGuid().ToString()). Accept
        // only that alphabet — letters, digits, hyphen — which has no path separators,
        // "..", drive letters, or dots. Validated once at the dispatcher so no
        // session-scoped file path can escape the reports directory.
        internal static bool IsSafeSessionId(string id) {
            if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
            foreach (var c in id) {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                          || (c >= '0' && c <= '9') || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        // ── API Handlers ──────────────────────────────────────────────────────

        private async Task HandleGetSessions(TcpHttpResponse res, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, Array.Empty<object>());
                done?.Invoke(200, "0 sessions (no db)");
                return;
            }

            var sessions = await _data.GetAllSessionsAsync();
            // Hide in-progress sessions (SessionEnd unset or before SessionStart) — they have
            // no finalized data, no report, and no thumbnails. Live status is shown in the
            // Tonight tab via /api/tonight/preview.
            var completed = sessions.Where(s => s.SessionEnd > s.SessionStart).ToList();
            var result = completed.Select(s => {
                var reportPath = Path.Combine(reportsDir, $"{s.SessionId}.html");
                return new {
                    sessionId               = s.SessionId,
                    sessionStart            = s.SessionStart.ToString("o"),
                    sessionEnd              = s.SessionEnd.ToString("o"),
                    profileName             = s.ProfileName,
                    imageCount              = s.ImageCount,
                    targets                 = s.TargetNames ?? (IReadOnlyList<string>)Array.Empty<string>(),
                    totalIntegrationSeconds = s.IntegrationSeconds,
                    avgHfr                  = s.AvgHfr,
                    avgFwhm                 = s.AvgFwhm,
                    avgGuiding              = s.AvgGuiding,
                    hasReport               = File.Exists(reportPath),
                    moonPhase               = MoonPhase.Format(s.SessionStart),
                    autoFinalized           = s.AutoFinalized
                };
            }).ToList();

            if (result.Count == 0) log?.Warn("Sessions query returned 0 completed sessions — DB exists but may have no finalized data");
            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{result.Count} sessions");
        }

        private async Task HandleGetSession(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 404, new { error = "Database not found" });
                done?.Invoke(404, "no db");
                return;
            }

            var session = DbSession(sessionId);
            if (session == null) {
                await WriteJson(res, 404, new { error = "Session not found" });
                done?.Invoke(404, sessionId);
                return;
            }

            var images = DbImages(sessionId);
            var lightImages = images.Where(i => string.IsNullOrEmpty(i.ImageType) || i.ImageType == "LIGHT").ToList();
            var events = DbEvents(sessionId);

            var targetBreakdown = lightImages
                .Where(i => !string.IsNullOrEmpty(i.TargetName))
                .GroupBy(i => i.TargetName)
                .Select(g => new {
                    target = g.Key,
                    imageCount = g.Count(),
                    accepted = g.Count(i => i.CountsAsAccepted),
                    rejected = g.Count(i => !i.CountsAsAccepted),
                    integrationSeconds = g.Where(i => i.CountsAsAccepted).Sum(i => i.ExposureDuration),
                    avgHfr = g.Where(i => i.HFR > 0).Select(i => i.HFR).DefaultIfEmpty(0).Average(),
                    avgFwhm = g.Where(i => i.FWHM > 0).Select(i => i.FWHM).DefaultIfEmpty(0).Average(),
                    avgGuiding = g.Where(i => i.GuidingRMSTotal > 0).Select(i => i.GuidingRMSTotal).DefaultIfEmpty(0).Average(),
                    avgStarCount = g.Where(i => i.StarCount > 0).Select(i => (double)i.StarCount).DefaultIfEmpty(0).Average(),
                    filters = g.GroupBy(i => i.Filter ?? "Unknown").Select(fg => new {
                        filter = fg.Key,
                        count = fg.Count(),
                        accepted = fg.Count(i => i.CountsAsAccepted),
                        integrationSeconds = fg.Where(i => i.CountsAsAccepted).Sum(i => i.ExposureDuration)
                    }).ToList()
                }).ToList();

            var reportFile = new FileInfo(Path.Combine(reportsDir, $"{sessionId}.html"));
            var result = new {
                sessionId = session.SessionId,
                sessionStart = session.SessionStart.ToString("o"),
                sessionEnd = session.SessionEnd.ToString("o"),
                profileName = session.ProfileName,
                notes = session.Notes,
                skippedExposures = session.SkippedExposures,
                autoFinalized = session.AutoFinalized,
                equipment = new {
                    camera = session.CameraName,
                    telescope = session.TelescopeName,
                    mount = session.MountName,
                    filterWheel = session.FilterWheelName,
                    focuser = session.FocuserName,
                    rotator = session.RotatorName,
                    guider = session.GuiderName,
                    dome = session.DomeName,
                    flatDevice = session.FlatDeviceName,
                    safetyMonitor = session.SafetyMonitorName,
                    weather = session.WeatherName,
                    switchHub = session.SwitchName
                },
                cameraInfo = new {
                    xSize = session.CamXSize,
                    ySize = session.CamYSize,
                    pixelSizeMicrons = session.PixelSizeMicrons,
                    focalLengthMm = session.FocalLengthMm
                },
                summary = new {
                    totalImages = lightImages.Count,
                    accepted = lightImages.Count(i => i.CountsAsAccepted),
                    rejected = lightImages.Count(i => !i.CountsAsAccepted),
                    totalIntegrationSeconds = lightImages.Where(i => i.CountsAsAccepted).Sum(i => i.ExposureDuration),
                    avgHfr = lightImages.Where(i => i.HFR > 0).Select(i => i.HFR).DefaultIfEmpty(0).Average(),
                    avgFwhm = lightImages.Where(i => i.FWHM > 0).Select(i => i.FWHM).DefaultIfEmpty(0).Average(),
                    avgGuiding = lightImages.Where(i => i.GuidingRMSTotal > 0).Select(i => i.GuidingRMSTotal).DefaultIfEmpty(0).Average(),
                    avgStarCount = lightImages.Where(i => i.StarCount > 0).Select(i => (double)i.StarCount).DefaultIfEmpty(0).Average(),
                    autoFocusRuns = events.Count(e => e.EventType == "AutoFocus"),
                    meridianFlips = events.Count(e => e.EventType == "MeridianFlip")
                },
                targets = targetBreakdown,
                hasReport = reportFile.Exists,
                // Lets the dashboard request /report?v=<this>, served immutable, so
                // re-opening an unchanged report needs no request at all.
                reportVersion = reportFile.Exists ? ReportVersion(reportFile) : null
            };

            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{sessionId} — {targetBreakdown.Count} targets, {lightImages.Count} images");
        }

        // Fire-and-forget from the dashboard on session-detail load. Queries TS for any
        // late grading verdicts on Pending images and updates the NS DB. Cheap pre-check
        // in the data source skips the TS query entirely when nothing is Pending.
        private async Task HandleResyncTsGrading(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            if (string.IsNullOrEmpty(sessionId)) {
                await WriteJson(res, 400, new { error = "Missing session id" });
                done?.Invoke(400, null);
                return;
            }
            try {
                int updated = await _data.ResyncTsGradingAsync(sessionId);
                await WriteJson(res, 200, new { updated });
                done?.Invoke(200, $"{sessionId} — {updated} grading row(s) refreshed");
            } catch (Exception ex) {
                log?.Warn($"Resync TS grading failed for {sessionId}: {ex.Message}");
                await WriteJson(res, 500, new { error = ex.Message });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleGetSessionImages(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, Array.Empty<object>());
                done?.Invoke(200, "0 images (no db)");
                return;
            }

            var images = DbImages(sessionId);
            // gradingStatus / rejectReason are TS-import residue; suppress them
            // when TS is unavailable so frame tiles don't render as rejected for
            // a non-TS user (see HandleGetFrameMetrics for the same gating).
            // Also reset accepted=true when TS sync had previously written accepted=false
            // for a Pending row (legacy DBs from before the UpdateImageGradingFromTs
            // fix), or when TS isn't installed at all (stale TS-import residue).
            bool tsAvailable = await _data.IsTargetSchedulerAvailableAsync();
            var result = images.Select(i => new {
                id = i.Id,
                timestamp = i.Timestamp.ToString("o"),
                targetName = i.TargetName,
                filter = i.Filter,
                exposureDuration = i.ExposureDuration,
                imageType = i.ImageType,
                // Pending (gradingStatus=0) is "TS hasn't graded yet" — render as accepted.
                accepted = (!tsAvailable && i.GradingStatus >= 0) ? true : i.CountsAsAccepted,
                hfr = i.HFR,
                fwhm = i.FWHM,
                eccentricity = i.Eccentricity,
                starCount = i.StarCount,
                guidingRmsTotal = i.GuidingRMSTotal,
                focuserTemp = i.FocuserTemp,
                ambientTemp = i.AmbientTemp,
                cameraTemp = i.CameraTemp,
                humidity = i.Humidity,
                dewPoint = i.DewPoint,
                windSpeed = i.WindSpeed,
                pressure = i.Pressure,
                altitude = i.Altitude,
                azimuth = i.Azimuth,
                airmass = i.Airmass,
                gain = i.Gain,
                offset = i.Offset,
                binning = i.Binning,
                focuserPosition = i.FocuserPosition,
                skyQuality = i.SkyQuality,
                cloudCover = i.CloudCover,
                seeingFwhm = i.SeeingFWHM,
                gradingStatus = tsAvailable ? i.GradingStatus : -1,
                rejectReason = tsAvailable ? i.RejectReason : null,
                // Raw image thumbs — null/0 = none, 1 = sm, 2 = md, 3 = both.
                thumbnailVersion = i.ThumbnailVersion,
                filePath = i.FilePath
            }).ToList();

            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{result.Count} images for {sessionId}");
        }

        private async Task HandleGetSessionEvents(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, Array.Empty<object>());
                done?.Invoke(200, "0 events (no db)");
                return;
            }

            var events = DbEvents(sessionId);
            var result = events.Select(e => new {
                id = e.Id,
                timestamp = e.Timestamp.ToString("o"),
                eventType = e.EventType,
                description = e.Description,
                afSucceeded = e.AfSucceeded,
                afHfr = e.AfHfr
            }).ToList();

            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{result.Count} events for {sessionId}");
        }

        private async Task HandleGetSessionTiming(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, Array.Empty<object>());
                done?.Invoke(200, "0 timing events (no db)");
                return;
            }

            var events = DbTimingEvents(sessionId);
            var result = events.Select(t => new {
                eventType = t.EventType,
                startTime = t.StartTime.ToString("o"),
                endTime = t.EndTime.ToString("o"),
                durationSeconds = t.DurationSeconds,
                details = t.Details
            }).ToList();

            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{result.Count} timing events for {sessionId}");
        }

        private async Task HandleGetSessionReport(TcpHttpRequest req, TcpHttpResponse res, string sessionId, string theme, Action<int, string> done) {
            var reportPath = Path.Combine(reportsDir, $"{sessionId}.html");
            var reportInfo = new FileInfo(reportPath);
            if (!reportInfo.Exists) {
                await WriteJson(res, 404, new { error = "Report not found" });
                done?.Invoke(404, sessionId);
                return;
            }
            // Reports only change when regenerated, so ReportVersion (file mtime +
            // size + plugin/serve version) identifies the content; the theme picks the
            // injected overrides below. The dashboard asks with ?v=<version> (from the
            // session detail), which can be cached forever. Unversioned requests (open
            // in new tab, TNS) revalidate with an ETag: one round trip, no body.
            var version = ReportVersion(reportInfo);
            var reportEtag = "\"r" + version + "-" + (theme ?? "") + "\"";
            if (req?.QueryString["v"] == version) {
                res.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
                res.Headers["ETag"] = reportEtag;
            } else if (TryNotModified(req, res, reportEtag)) {
                done?.Invoke(304, $"{sessionId} not modified");
                return;
            }
            var html = LegacyReportIcon.Shrink(File.ReadAllText(reportPath), SmallIconDataUri());
            if (theme == "light" || theme == "dark") {
                // Inject data-theme attribute and CSS variable override so initial render matches dashboard theme
                html = System.Text.RegularExpressions.Regex.Replace(html,
                    @"<html(\s[^>]*)?>",
                    m => {
                        var attrs = System.Text.RegularExpressions.Regex.Replace(m.Value, @"\s*data-theme=['""][^'""]*['""]", "");
                        return attrs.Replace("<html", $"<html data-theme='{theme}'");
                    });
                const string lightSvgOverrides =
                    "svg rect[fill='#0d1117'] { fill: #e8eef5; }" +
                    "svg [stroke='#2d2d5e'] { stroke: #c0c8d4; }" +
                    "svg [fill='#2d2d5e'] { fill: #c0c8d4; }" +
                    "svg text[fill='#888'] { fill: #666; }" +
                    "svg [stroke='#c0c0c0'] { stroke: #7a8a9e; }" +
                    "svg [stroke='#7eb8f7'] { stroke: #2563b8; }" +
                    "svg rect[fill='#1a1a2e'] { fill: #f5f5f5; }" +
                    "svg [stroke='#2a2a4a'] { stroke: #c8cdd4; }" +
                    "svg [stroke='#555577'] { stroke: #666688; }" +
                    "svg text[fill='#aaaacc'] { fill: #555577; }" +
                    "svg circle[fill='#a8d4ff'] { fill: #1a4f9e; }" +
                    "svg circle[fill='#ffd4a8'] { fill: #b85c10; }" +
                    "svg rect[fill='#3a1e00'] { fill: #fff3cd; }" +
                    "svg text[fill='#e0e0e0'] { fill: #1a1a2e; }";
                const string darkSvgOverrides =
                    "svg rect[fill='#e8eef5'] { fill: #0d1117; }" +
                    "svg rect[fill='#f5f5f5'] { fill: #1a1a2e; }" +
                    "svg text[fill='#1a1a2e'] { fill: #e0e0e0; }";
                var (bg, lightCss, darkCss) = theme == "light"
                    ? ("#f5f5f5",
                       ":root { --bg: #f5f5f5; --text: #1a1a2e; --accent: #2563b8; --accent-light: #3b7dd8; --accent-lighter: #5a9ae6; --surface: #e8ecf1; --border: #c0c8d4; --muted: #666; --dim: #888; --chart-bg: #e0e4ea; --chart-dark: #d0d4da; --bar-acquired: #8bb0d4; --warn-bg: #fff3cd; --warn-border: #d4a850; --warn-text: #856404; --warn-item: #6d5200; --skip-color: #cc3333; }" + lightSvgOverrides,
                       "")
                    : ("#1a1a2e",
                       "",
                       ":root { --bg: #1a1a2e; --text: #e0e0e0; --accent: #7eb8f7; --accent-light: #a0c4ff; --accent-lighter: #c0d8ff; --surface: #16213e; --border: #2d2d5e; --muted: #888; --dim: #555; --chart-bg: #0d1117; --chart-dark: #0f0f23; --bar-acquired: #3a5a7a; --warn-bg: #3a2a00; --warn-border: #b8860b; --warn-text: #f0c040; --warn-item: #d4a850; --skip-color: #cc6666; }" + darkSvgOverrides);
                // Prevent iOS bounce on iframe content (not baked into report HTML — only injected when served via dashboard)
                const string iframeOnlyCss = "html { overscroll-behavior: none; }";
                var overrideStyle = $"<style id='ns-theme-override'>{lightCss}{darkCss}{iframeOnlyCss}</style>";
                html = html.Replace("</head>", overrideStyle + "</head>");
                // Also patch any hardcoded inline html background
                html = System.Text.RegularExpressions.Regex.Replace(html,
                    @"(<html[^>]*style=['""][^'""]*background-color:)[^;'""]+",
                    "$1" + bg);
            }
            await WriteRevalidatedHtml(res, html);
            done?.Invoke(200, $"{sessionId} ({html.Length / 1024}KB)");
        }

        private async Task HandleGetSessionThumbnails(TcpHttpResponse res, string sessionId, string rigId, Action<int, string> done) {
            if (thumbnailCache.TryGetValue(sessionId, out var cached)) {
                await WriteJson(res, 200, ThumbEntriesForRig(cached, rigId));
                done?.Invoke(200, $"{sessionId} — {cached.Count} thumbs (cached)");
                return;
            }

            var entries = BuildThumbnailEntries(sessionId);
            if (entries == null) {
                // Report generation can still be in flight (a session just ended and
                // the Projects view got queried in that window) — don't cache this as
                // a permanent answer, or the report finishing moments later would
                // never be reflected and the placeholder would stick forever.
                var empty = new List<ThumbnailEntry>();
                await WriteJson(res, 200, empty);
                done?.Invoke(200, $"{sessionId} — no report yet");
                return;
            }

            thumbnailCache[sessionId] = entries;
            await WriteJson(res, 200, ThumbEntriesForRig(entries, rigId));
            done?.Invoke(200, $"{sessionId} — {entries.Count} thumbs");
        }

        // Parse the report's per-target thumbnails. Null when the report doesn't
        // exist yet (callers must not cache that).
        private List<ThumbnailEntry> BuildThumbnailEntries(string sessionId) {
            var reportPath = Path.Combine(reportsDir, $"{sessionId}.html");
            var reportInfo = new FileInfo(reportPath);
            if (!reportInfo.Exists) return null;

            var html = File.ReadAllText(reportPath);
            // Version the image URLs by report mtime so a regenerated report gets new
            // URLs and the immutable browser cache can never serve a stale thumbnail.
            var version = reportInfo.LastWriteTimeUtc.Ticks.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
            var entries = new List<ThumbnailEntry>();

            // Split HTML on target-section boundaries and extract h3 + thumbnail + FOV overlay from each
            var sections = html.Split(new[] { "<div class='target-section'>" }, StringSplitOptions.None);
            var h3Pattern = new Regex(@"<h3>([^<]+)");
            // Normally a base64 data URI, but FetchThumbnailAsync falls back to a plain
            // https:// URL when both sky-survey APIs are unreachable at report-generation
            // time (ReportGenerator still renders it fine via a live browser fetch) — match
            // both so the Projects view doesn't show a placeholder for what the report
            // already displays.
            var imgPattern = new Regex(@"<div\s+class='ts-thumb-wrap'>\s*<img\s+src='(data:image/[^']+|https?://[^']+)'");
            var svgPattern = new Regex(@"<div\s+class='ts-thumb-wrap'>[^<]*<img[^>]*/>\s*(<svg[^>]*>.*?</svg>)", RegexOptions.Singleline);

            for (int i = 1; i < sections.Length; i++) { // skip first (before any target-section)
                var block = sections[i];
                var h3Match = h3Pattern.Match(block);
                var imgMatch = imgPattern.Match(block);
                if (h3Match.Success && imgMatch.Success) {
                    var svgMatch = svgPattern.Match(block);
                    var src = imgMatch.Groups[1].Value;
                    bool inline = src.StartsWith("data:", StringComparison.Ordinal);
                    entries.Add(new ThumbnailEntry {
                        target = h3Match.Groups[1].Value.Trim(),
                        dataUri = inline
                            ? $"/api/sessions/{Uri.EscapeDataString(sessionId)}/target-thumb/{entries.Count}?v={version}"
                            : src,
                        inlineDataUri = inline ? src : null,
                        fovSvg = svgMatch.Success ? svgMatch.Groups[1].Value : null
                    });
                }
            }
            return entries;
        }

        // img src URLs bypass the dashboard's fetch() rig rewrite, so scope our own
        // image URLs to the requesting rig here. The cache stays rig-neutral.
        private static List<ThumbnailEntry> ThumbEntriesForRig(List<ThumbnailEntry> entries, string rigId) {
            if (string.IsNullOrEmpty(rigId)) return entries;
            var rigParam = "&rig=" + Uri.EscapeDataString(rigId);
            return entries.Select(e => new ThumbnailEntry {
                target = e.target,
                dataUri = e.inlineDataUri != null ? e.dataUri + rigParam : e.dataUri,
                fovSvg = e.fovSvg,
            }).ToList();
        }

        // GET /api/sessions/{id}/target-thumb/{index}: one embedded report thumbnail as
        // a JPEG. The URL carries ?v=<report mtime>, so the bytes behind it never
        // change and the browser may cache it forever.
        private async Task HandleGetTargetThumb(TcpHttpResponse res, string sessionId, string indexText, Action<int, string> done) {
            if (!thumbnailCache.TryGetValue(sessionId, out var entries)) {
                entries = BuildThumbnailEntries(sessionId);
                if (entries != null) thumbnailCache[sessionId] = entries;
            }
            var entry = entries != null && int.TryParse(indexText, out var idx) && idx >= 0 && idx < entries.Count
                ? entries[idx] : null;
            var uri = entry?.inlineDataUri;
            int comma = uri?.IndexOf(',') ?? -1;
            if (uri == null || comma < 0 || !uri.Substring(0, comma).EndsWith(";base64", StringComparison.Ordinal)) {
                await WriteJson(res, 404, new { error = "Thumbnail not found" });
                done?.Invoke(404, $"{sessionId} target-thumb {indexText}");
                return;
            }
            byte[] bytes;
            try { bytes = Convert.FromBase64String(uri.Substring(comma + 1)); }
            catch (FormatException) {
                await WriteJson(res, 404, new { error = "Thumbnail not found" });
                done?.Invoke(404, $"{sessionId} target-thumb {indexText} bad base64");
                return;
            }
            res.StatusCode = 200;
            res.ContentType = uri.Substring(5, comma - 5 - ";base64".Length); // e.g. image/jpeg
            res.ContentLength64 = bytes.Length;
            res.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            done?.Invoke(200, $"{sessionId} target-thumb {indexText} ({bytes.Length / 1024}KB)");
        }

        private async Task HandleGetSessionLiveStack(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            if (livestackCache.TryGetValue(sessionId, out var cached)) {
                await WriteJson(res, 200, cached);
                var total = cached.Values.Sum(l => l.Count);
                done?.Invoke(200, $"{sessionId} — {total} livestack images (cached)");
                return;
            }

            // Try master files first, fall back to extracting from report HTML
            var result = ExtractLiveStackFromMasters(sessionId);
            if (result.Count == 0) {
                result = ExtractLiveStackFromReport(sessionId);
            }

            livestackCache[sessionId] = result;
            var totalImages = result.Values.Sum(l => l.Count);
            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{sessionId} — {totalImages} livestack images across {result.Count} targets");
        }

        // ── Raw image thumbnails (RAW_THUMBNAILS_DESIGN.md) ──────────────────
        // Per-call so the user's ThumbnailStorageDir override is picked up immediately
        // without restarting the server. Defaults to %LOCALAPPDATA%\NINA\NightSummary\thumbs
        // when no override is set.
        private string ThumbsRoot => _paths.ThumbsRoot;

        // Walks the NS Image rows for {sessionId} to find the row with matching
        // Id, returns its sessionId. Used so the binary endpoint doesn't have to
        // know about sessionId — clients pass just the frame id.
        private (string sessionId, int? versionMask) ResolveFrame(long imageId) {
            // We don't have an indexed-by-id query exposed via IDashboardDataSource,
            // so do a small scan via DbSessions(). Sessions list is small (<1000)
            // and we early-exit on first match. Could be optimized later with a
            // direct GetImageByIdAsync if needed.
            foreach (var s in DbSessions()) {
                foreach (var img in DbImages(s.SessionId)) {
                    if (img.Id == imageId) return (s.SessionId, img.ThumbnailVersion);
                }
            }
            return (null, null);
        }

        // Per-frame metrics for the lightbox panel. Returns the NS Image row plus
        // optional TS augmentation (Project, ExposureTemplate, per-axis guiding RMS).
        // Fields default to null when TS is unavailable or no row matches — the JS
        // hides any chip whose value is null/empty.
        private async Task HandleGetFrameMetrics(TcpHttpResponse res, long imageId, Action<int, string> done) {
            // Locate the NS row + session via the same scan ResolveFrame uses.
            ImageRecord img = null;
            SessionRecord sess = null;
            foreach (var s in DbSessions()) {
                foreach (var i in DbImages(s.SessionId)) {
                    if (i.Id == imageId) { img = i; sess = s; break; }
                }
                if (img != null) break;
            }
            if (img == null) {
                await WriteJson(res, 404, new { error = "Frame not found" });
                done?.Invoke(404, $"frame {imageId} unknown");
                return;
            }

            // TS augment via the data-source abstraction — null when TS is not
            // installed or no row matches; never throws to caller.
            string projectName = null, templateName = null;
            double? guidingRA = null, guidingRAArcsec = null;
            double? guidingDec = null, guidingDecArcsec = null;
            double? hfrStDev = null;
            int? augGrading = null;
            string augReject = null;
            try {
                // ±30s window centered on either NS Timestamp (new convention) or
                // NS Timestamp - ExposureDuration (legacy ImageSaved convention) — see
                // TargetSchedulerDatabase.GetImageAugment for the two-pass strategy.
                // Matches the importer's ±30s so identical frames augment consistently.
                var aug = await _data.GetTsImageAugmentAsync(img.TargetName, img.Filter, img.Timestamp, 30, img.ExposureDuration);
                if (aug != null) {
                    projectName      = aug.ProjectName;
                    templateName     = aug.ExposureTemplateName;
                    hfrStDev         = aug.HFRStDev;
                    guidingRA        = aug.GuidingRMSRA;
                    guidingRAArcsec  = aug.GuidingRMSRAArcSec;
                    guidingDec       = aug.GuidingRMSDEC;
                    guidingDecArcsec = aug.GuidingRMSDECArcSec;
                    augGrading       = aug.GradingStatus;
                    augReject        = aug.RejectReason;
                }
            } catch (Exception ex) {
                _external.Warn($"NightSummary: HandleGetFrameMetrics TS augment failed: {ex.Message}");
            }

            // Prefer NS's grading when set (>= 0); fall back to whatever TS recorded for
            // legacy rows that pre-date NS capturing the field. -1 stays as the
            // "genuinely unknown" sentinel and the JS renders a "Not graded" chip.
            //
            // When TS is unavailable (uninstalled, --no-ts dev sim, etc.), the NS
            // gradingStatus / rejectReason columns are stale TS-import residue —
            // a true non-TS user would never have them populated. Suppress so the
            // lightbox doesn't claim "TS Rejected" on a non-TS session. Also reset
            // accepted=true when the false came from TS sync (gradingStatus >= 0
            // means UpdateImageGradingFromTs set accepted = gradingStatus==1, so
            // accepted=false there is TS rejection, not NINA-side manual).
            bool tsAvailable = await _data.IsTargetSchedulerAvailableAsync();
            int finalGrading;
            string finalReject;
            // Pending (GradingStatus=0) counts as accepted — see ImageRecord.CountsAsAccepted.
            // Heals legacy DB rows where UpdateImageGradingFromTs wrote Accepted=false for
            // Pending images before the fix.
            bool effectivelyAccepted = img.CountsAsAccepted;
            if (tsAvailable) {
                finalGrading = img.GradingStatus >= 0
                    ? img.GradingStatus
                    : (augGrading.HasValue ? augGrading.Value : -1);
                finalReject = !string.IsNullOrEmpty(img.RejectReason) ? img.RejectReason : augReject;
            } else {
                finalGrading = -1;
                finalReject = null;
                if (img.GradingStatus >= 0) effectivelyAccepted = true;
            }

            // img.GuidingRMSTotal is stored in arcseconds (px × scale at capture
            // time — see SessionDatabase.SaveImageRecord comment). Use it directly
            // for the arcsec representation; derive px by dividing by scale.
            // (Earlier this multiplied by scale again, producing arcsec², making
            // the "RMS arcsec" row in the lightbox 1.5–2.5× too high vs the
            // per-axis values from TS.)
            double? guidingArcsec = img.GuidingRMSTotal > 0
                ? (double?)img.GuidingRMSTotal : null;
            double? guidingRmsPx = (img.GuidingRMSTotal > 0 && img.GuidingScale > 0)
                ? (double?)(img.GuidingRMSTotal / img.GuidingScale) : null;

            await WriteJson(res, 200, new {
                // Identity
                id = img.Id,
                sessionId = sess.SessionId,
                profileName = sess.ProfileName,
                timestamp = img.Timestamp.ToString("o"),
                // Lets the lightbox suppress the "Not graded" pill for non-TS users —
                // an ungraded label only makes sense when grading is even a concept.
                tsAvailable = tsAvailable,

                // Capture
                targetName = img.TargetName,
                filter = img.Filter,
                exposureDuration = img.ExposureDuration,
                gain = img.Gain,
                offset = img.Offset,
                binning = img.Binning,
                readoutMode = img.ReadoutMode,
                filePath = img.FilePath,

                // Quality
                hfr = img.HFR,
                hfrStDev = hfrStDev,
                fwhm = img.FWHM,
                eccentricity = img.Eccentricity,
                starCount = img.StarCount,

                // ADU (from NS v2.10+ StatX columns)
                aduMin = img.StatMin,
                aduMax = img.StatMax,
                aduMean = img.StatMean,
                aduMedian = img.StatMedian,
                aduStDev = img.StatStDev,

                // Guiding — total from NS, RA/Dec from TS when present
                guidingRmsTotal = guidingRmsPx,
                guidingArcsec = guidingArcsec,
                guidingRmsRa = guidingRA,
                guidingRmsRaArcsec = guidingRAArcsec,
                guidingRmsDec = guidingDec,
                guidingRmsDecArcsec = guidingDecArcsec,

                // Environment
                airmass = img.Airmass,
                altitude = img.Altitude,
                azimuth = img.Azimuth,
                cameraTemp = img.CameraTemp,
                focuserTemp = img.FocuserTemp,
                focuserPosition = img.FocuserPosition,
                ambientTemp = img.AmbientTemp,
                humidity = img.Humidity,
                pressure = img.Pressure,

                // Switch hub readings (#35); names exactly as the driver reports them
                switchGauges = SwitchReadings.ParseGauges(img.SwitchValues),
                switchOutputs = SwitchReadings.ParseSwitches(img.SwitchValues),

                // Status
                accepted = effectivelyAccepted,
                gradingStatus = finalGrading,
                rejectReason = finalReject,

                // TS-only context
                project = projectName,
                exposureTemplate = templateName
            });
            done?.Invoke(200, $"frame {imageId} metrics");
        }

        private async Task HandleGetFrameThumb(TcpHttpResponse res, long imageId, string size, Action<int, string> done) {
            var sizeFlag = string.Equals(size, "md", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            var (sessionId, _) = ResolveFrame(imageId);
            if (string.IsNullOrEmpty(sessionId)) {
                await WriteJson(res, 404, new { error = "Frame not found" });
                done?.Invoke(404, $"frame {imageId} unknown");
                return;
            }

            var path = Path.Combine(ThumbsRoot, sessionId, imageId + (sizeFlag == 2 ? "_md.jpg" : "_sm.jpg"));
            if (!File.Exists(path)) {
                // Fallback: requested medium but only small exists → serve small.
                if (sizeFlag == 2) {
                    var fallback = Path.Combine(ThumbsRoot, sessionId, imageId + "_sm.jpg");
                    if (File.Exists(fallback)) path = fallback;
                }
                if (!File.Exists(path)) {
                    await WriteJson(res, 404, new { error = "Thumbnail not found" });
                    done?.Invoke(404, $"thumb {imageId} missing");
                    return;
                }
            }

            try {
                var bytes = File.ReadAllBytes(path);
                res.ContentType = "image/jpeg";
                res.ContentLength64 = bytes.Length;
                // Content-addressed by frame id + size — never mutates after capture.
                res.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
                res.StatusCode = 200;
                await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                done?.Invoke(200, $"frame {imageId} {size ?? "sm"} ({bytes.Length / 1024}KB)");
            } catch (Exception ex) {
                _external.Warn($"NightSummary: Failed to serve thumbnail {path}: {ex.Message}");
                await WriteJson(res, 500, new { error = "Failed to read thumbnail" });
                done?.Invoke(500, ex.Message);
            }
        }

        // Cross-session: every LIGHT frame for this target name (case-insensitive),
        // newest first. Each entry carries enough context for the gallery (sessionId,
        // timestamp, filter, thumb version).
        private async Task HandleGetTargetFrames(TcpHttpResponse res, string targetName, Action<int, string> done) {
            if (string.IsNullOrEmpty(targetName)) {
                await WriteJson(res, 400, new { error = "Missing target name" });
                done?.Invoke(400, null);
                return;
            }

            // Suppress TS-derived gradingStatus when TS is unavailable — same
            // reason as HandleGetSessionImages. Also reset accepted=true when
            // TS sync had set it to false.
            bool tsAvailable = await _data.IsTargetSchedulerAvailableAsync();
            var rows = new List<object>();
            foreach (var s in DbSessions()) {
                foreach (var img in DbImages(s.SessionId)) {
                    if (!string.Equals(img.TargetName, targetName, StringComparison.OrdinalIgnoreCase)) continue;
                    if ((img.ThumbnailVersion ?? 0) == 0) continue;
                    rows.Add(new {
                        id = img.Id,
                        sessionId = s.SessionId,
                        timestamp = img.Timestamp.ToString("o"),
                        filter = img.Filter,
                        exposureDuration = img.ExposureDuration,
                        // Pending (gradingStatus=0) is "TS hasn't graded yet" — render as accepted.
                        accepted = (!tsAvailable && img.GradingStatus >= 0) ? true : img.CountsAsAccepted,
                        gradingStatus = tsAvailable ? img.GradingStatus : -1,
                        thumbnailVersion = img.ThumbnailVersion
                    });
                }
            }
            // Newest first
            rows.Reverse();
            await WriteJson(res, 200, rows);
            done?.Invoke(200, $"{rows.Count} frames for target {targetName}");
        }

        // TS-mediated: project guid → list of TS target names → aggregate frames.
        // Returns 404 when TS is not installed; the dashboard hides the project tab in that case.
        private async Task HandleGetProjectFrames(TcpHttpResponse res, string projectGuid, Action<int, string> done) {
            if (string.IsNullOrEmpty(projectGuid)) {
                await WriteJson(res, 400, new { error = "Missing project guid" });
                done?.Invoke(400, null);
                return;
            }
            var projForFrames = LoadAllProjects().FirstOrDefault(p =>
                string.Equals(p.Guid, projectGuid, StringComparison.OrdinalIgnoreCase));
            if (projForFrames == null) {
                await WriteJson(res, 404, new { error = "Project not found" });
                done?.Invoke(404, "no project");
                return;
            }

            var targetNames = (projForFrames.Targets ?? new List<TsProjectTarget>())
                .Select(t => t.Name)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in GetProjectAssignments()) {
                if ((kv.Value ?? new List<string>()).Any(g => string.Equals(g, projectGuid, StringComparison.OrdinalIgnoreCase))
                    && !string.IsNullOrEmpty(kv.Key))
                    targetNames.Add(kv.Key);
            }
            if (targetNames.Count == 0) {
                await WriteJson(res, 200, Array.Empty<object>());
                done?.Invoke(200, $"project {projectGuid} has no targets");
                return;
            }

            var rows = new List<object>();
            foreach (var s in DbSessions()) {
                foreach (var img in DbImages(s.SessionId)) {
                    if (!targetNames.Contains(img.TargetName ?? "")) continue;
                    if ((img.ThumbnailVersion ?? 0) == 0) continue;
                    rows.Add(new {
                        id = img.Id,
                        sessionId = s.SessionId,
                        timestamp = img.Timestamp.ToString("o"),
                        targetName = img.TargetName,
                        filter = img.Filter,
                        exposureDuration = img.ExposureDuration,
                        // Pending (gradingStatus=0) is "TS hasn't graded yet" — render as accepted.
                        accepted = img.CountsAsAccepted,
                        gradingStatus = img.GradingStatus,
                        thumbnailVersion = img.ThumbnailVersion
                    });
                }
            }
            rows.Reverse();
            await WriteJson(res, 200, rows);
            done?.Invoke(200, $"{rows.Count} frames for project {projectGuid}");
        }

        private async Task HandleGetLiveStackImage(TcpHttpResponse res, string sessionId, string filename, Action<int, string> done) {
            // Belt-and-suspenders against path traversal: strip any directory components,
            // then verify the resolved path is still under the livestack root. The earlier
            // Contains("..") check missed URL-encoded variants and unusual separators.
            var safeName = Path.GetFileName(filename ?? "");
            if (string.IsNullOrEmpty(safeName) || safeName != filename) {
                await WriteJson(res, 400, new { error = "Invalid filename" });
                done?.Invoke(400, "invalid filename");
                return;
            }

            // sessionId is attacker-controlled too: it can carry "..\.." segments that
            // make liveRoot escape reportsDir entirely (filePath would still pass a
            // "under liveRoot" check). Pin the per-session root under the livestack base
            // and verify *liveRoot itself* hasn't climbed out before resolving the file.
            var liveBase = Path.GetFullPath(Path.Combine(reportsDir, "livestack"));
            var liveRoot = Path.GetFullPath(Path.Combine(liveBase, sessionId));
            if (!liveRoot.StartsWith(liveBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !liveRoot.Equals(liveBase, StringComparison.OrdinalIgnoreCase)) {
                await WriteJson(res, 400, new { error = "Invalid session" });
                done?.Invoke(400, "session path escape");
                return;
            }
            var filePath = Path.GetFullPath(Path.Combine(liveRoot, safeName));
            if (!filePath.StartsWith(liveRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !filePath.Equals(liveRoot, StringComparison.OrdinalIgnoreCase)) {
                await WriteJson(res, 400, new { error = "Invalid filename" });
                done?.Invoke(400, "path escape");
                return;
            }
            if (!File.Exists(filePath)) {
                await WriteJson(res, 404, new { error = "Image not found" });
                done?.Invoke(404, filename);
                return;
            }

            try {
                var bytes = File.ReadAllBytes(filePath);
                res.ContentType = "image/jpeg";
                res.ContentLength64 = bytes.Length;
                // Cache for 1 hour — images don't change unless report is regenerated
                res.Headers["Cache-Control"] = "public, max-age=3600";
                res.StatusCode = 200;
                await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                done?.Invoke(200, $"{sessionId}/{filename} ({bytes.Length / 1024}KB)");
            } catch (Exception ex) {
                _external.Warn($"NightSummary: Failed to serve livestack image {filePath}: {ex.Message}");
                await WriteJson(res, 500, new { error = "Failed to read image" });
                done?.Invoke(500, ex.Message);
            }
        }

        private Dictionary<string, List<LiveStackEntry>> ExtractLiveStackFromMasters(string sessionId) {
            var result = new Dictionary<string, List<LiveStackEntry>>();
            var assetsDir = Path.Combine(reportsDir, "livestack", sessionId);
            var manifestPath = Path.Combine(assetsDir, "livestack.json");
            if (!File.Exists(manifestPath)) return result;

            try {
                var json = File.ReadAllText(manifestPath);
                var manifest = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(json);
                foreach (var entry in manifest) {
                    var target = entry["target"].GetString();
                    var filter = entry["filter"].GetString();
                    var file = entry["file"].GetString();
                    var isMono = entry["isMonochrome"].GetBoolean();
                    var stackCount = entry["stackCount"].GetInt32();
                    var isComposite = !isMono || filter.Equals("RGB", StringComparison.OrdinalIgnoreCase);

                    string label;
                    if (isComposite && entry.ContainsKey("redStackCount") && entry["redStackCount"].ValueKind == JsonValueKind.Number) {
                        label = $"Composite \u00b7 R:{entry["redStackCount"].GetInt32()} G:{entry["greenStackCount"].GetInt32()} B:{entry["blueStackCount"].GetInt32()}";
                    } else {
                        label = $"{filter} \u00b7 {stackCount} frames";
                    }

                    if (!File.Exists(Path.Combine(assetsDir, file))) continue;

                    if (!result.ContainsKey(target))
                        result[target] = new List<LiveStackEntry>();

                    result[target].Add(new LiveStackEntry {
                        target = target, filter = filter,
                        url = $"/api/sessions/{sessionId}/livestack/{file}",
                        label = label, isComposite = isComposite
                    });
                }
            } catch (Exception ex) {
                _external.Warn($"NightSummary: Failed to read livestack manifest for {sessionId}: {ex.Message}");
            }
            return result;
        }

        /// <summary>
        /// Fallback: extract live stack images from the report HTML as base64 data URIs.
        /// Used when master JPEG files haven't been saved to the dashboard directory yet.
        /// </summary>
        private Dictionary<string, List<LiveStackEntry>> ExtractLiveStackFromReport(string sessionId) {
            var result = new Dictionary<string, List<LiveStackEntry>>();
            var reportPath = Path.Combine(reportsDir, $"{sessionId}.html");
            if (!File.Exists(reportPath)) return result;

            try {
                var html = File.ReadAllText(reportPath);
                var sections = html.Split(new[] { "<div class='target-section'>" }, StringSplitOptions.None);
                var h3Pattern = new Regex(@"<h3>([^<]+)");
                // Mono images: <img class='ts-livestack-img' src='data:...' alt='Ha stack' />
                var monoImgPattern = new Regex(@"<img\s+class='ts-livestack-img'\s+src='(data:image/[^']+)'\s+alt='([^']*)'", RegexOptions.Singleline);
                var monoLabelPattern = new Regex(@"<div class='ts-livestack-label'>([^<]+)</div>");
                // Composite images: <div class='ts-livestack-composite'><img src='data:...' ...
                var compImgPattern = new Regex(@"<div class='ts-livestack-composite'>\s*<img\s+src='(data:image/[^']+)'", RegexOptions.Singleline);
                var compLabelPattern = new Regex(@"<div class='ts-livestack-composite'>.*?<div class='ts-livestack-label'>([^<]+)</div>", RegexOptions.Singleline);

                for (int i = 1; i < sections.Length; i++) {
                    var block = sections[i];
                    var h3Match = h3Pattern.Match(block);
                    if (!h3Match.Success || !block.Contains("livestack-section")) continue;

                    var targetName = h3Match.Groups[1].Value.Trim();
                    var entries = new List<LiveStackEntry>();

                    // Mono images
                    var monoMatches = monoImgPattern.Matches(block);
                    var monoLabels = monoLabelPattern.Matches(block);
                    for (int j = 0; j < monoMatches.Count; j++) {
                        var filter = monoMatches[j].Groups[2].Value.Replace(" stack", "");
                        var rawLabel = j < monoLabels.Count ? System.Net.WebUtility.HtmlDecode(monoLabels[j].Groups[1].Value.Trim()) : filter;
                        // Strip "Live Stack · " prefix for shelf context
                        rawLabel = Regex.Replace(rawLabel, @"^Live Stack\s*\S\s*", "");
                        entries.Add(new LiveStackEntry {
                            target = targetName, filter = filter,
                            url = monoMatches[j].Groups[1].Value, // data URI as url
                            label = rawLabel,
                            isComposite = false
                        });
                    }

                    // Composites
                    var compMatches = compImgPattern.Matches(block);
                    var compLabels = compLabelPattern.Matches(block);
                    for (int j = 0; j < compMatches.Count; j++) {
                        var rawLabel = j < compLabels.Count ? System.Net.WebUtility.HtmlDecode(compLabels[j].Groups[1].Value.Trim()) : "Composite";
                        // Shorten "Live Stack Composite · R:5 G:3 B:5 · 1h 40m" → "RGB · R:5 G:3 B:5 · 1h 40m"
                        rawLabel = Regex.Replace(rawLabel, @"^Live Stack Composite\s*\S\s*", "RGB \u00b7 ");
                        rawLabel = Regex.Replace(rawLabel, @"^Live Stack\s*\S\s*", "");
                        entries.Add(new LiveStackEntry {
                            target = targetName, filter = "RGB",
                            url = compMatches[j].Groups[1].Value, // data URI as url
                            label = rawLabel,
                            isComposite = true
                        });
                    }

                    if (entries.Count > 0) result[targetName] = entries;
                }
                if (result.Count > 0)
                    log?.Debug($"Extracted {result.Values.Sum(l => l.Count)} livestack images from report HTML for {sessionId}");
            } catch (Exception ex) {
                _external.Warn($"NightSummary: Failed to extract livestack from report for {sessionId}: {ex.Message}");
            }
            return result;
        }

        private async Task WarmAltitudeChartCache(CancellationToken ct) {
            try {
                // Bulk-load all cached charts from DB into memory — fast path, no HTML parsing
                int dbLoaded = 0;
                try {
                    using (var conn = new SqliteConnection($"Data Source={cachePath};")) {
                        conn.Open();
                        using (var cmd = new SqliteCommand("SELECT SessionId, ChartJson FROM AltitudeCharts", conn))
                        using (var reader = cmd.ExecuteReader()) {
                            while (reader.Read()) {
                                if (ct.IsCancellationRequested) break;
                                var sid = reader.GetString(0);
                                var json = reader.GetString(1);
                                try {
                                    if (!AltitudeChartComposer.IsCurrentCache(json)) continue;
                                    altitudeChartCache[sid] = JsonSerializer.Deserialize<JsonElement>(json);
                                    dbLoaded++;
                                } catch { }
                            }
                        }
                    }
                } catch (Exception ex) {
                    log?.Warn($"Could not load altitude charts from DB cache: {ex.Message}");
                }
                log?.Info($"Loaded {dbLoaded} altitude charts from persistent DB cache.");

                // Parse HTML for any sessions not yet in cache (new or invalidated)
                if (!File.Exists(dbPath)) return;
                    var sessions = DbSessions();
                var toGenerate = sessions.Where(s =>
                    !altitudeChartCache.ContainsKey(s.SessionId) &&
                    File.Exists(Path.Combine(reportsDir, $"{s.SessionId}.html"))
                ).ToList();
                if (toGenerate.Count > 0) {
                    log?.Info($"Generating altitude charts for {toGenerate.Count} uncached sessions...");
                    foreach (var s in toGenerate) {
                        if (ct.IsCancellationRequested) break;
                        BuildAltitudeChartResult(s.SessionId);
                    }
                }
                log?.Info("Altitude chart cache warm-up complete.");
            } catch (Exception ex) {
                log?.Error("Altitude chart cache warm-up failed", ex);
            }
        }

        // ── Persistent altitude chart cache (nightsummary-dashboard-cache.sqlite) ──

        private void InitCacheDb() {
            try {
                using (var conn = new SqliteConnection($"Data Source={cachePath};")) {
                    conn.Open();
                    using (var cmd = new SqliteCommand(
                        "CREATE TABLE IF NOT EXISTS AltitudeCharts (SessionId TEXT PRIMARY KEY, ChartJson TEXT NOT NULL, GeneratedAt TEXT NOT NULL)",
                        conn))
                        cmd.ExecuteNonQuery();
                    // Generic key/value store for dashboard-side metadata (TS status overrides,
                    // manual target→TS links, etc.) Avoids touching SettingsManager for features
                    // that don't need XAML bindings.
                    using (var cmd = new SqliteCommand(
                        "CREATE TABLE IF NOT EXISTS DashboardMetadata (Key TEXT PRIMARY KEY, Value TEXT NOT NULL, UpdatedAt TEXT NOT NULL)",
                        conn))
                        cmd.ExecuteNonQuery();
                }
            } catch (Exception ex) {
                log?.Warn($"Could not initialize dashboard cache DB: {ex.Message}");
            }
        }

        private string GetDashboardMeta(string key) {
            try {
                using (var conn = new SqliteConnection($"Data Source={cachePath};")) {
                    conn.Open();
                    using (var cmd = new SqliteCommand("SELECT Value FROM DashboardMetadata WHERE Key = @k", conn)) {
                        cmd.Parameters.AddWithValue("@k", key);
                        return cmd.ExecuteScalar() as string;
                    }
                }
            } catch { return null; }
        }

        private void SetDashboardMeta(string key, string value) {
            try {
                using (var conn = new SqliteConnection($"Data Source={cachePath};")) {
                    conn.Open();
                    using (var cmd = new SqliteCommand(
                        "INSERT OR REPLACE INTO DashboardMetadata (Key, Value, UpdatedAt) VALUES (@k, @v, @ts)",
                        conn)) {
                        cmd.Parameters.AddWithValue("@k", key);
                        cmd.Parameters.AddWithValue("@v", value ?? "");
                        cmd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
                        cmd.ExecuteNonQuery();
                    }
                }
            } catch (Exception ex) {
                log?.Warn($"Could not write DashboardMetadata key '{key}': {ex.Message}");
            }
        }

        // Typed wrappers for the TS overrides + manual links JSON blobs.
        private const string TsStatusOverridesKey    = "ts.statusOverrides";
        private const string TsTargetLinksKey        = "ts.targetLinks";
        private const string TsProjectAssignmentsKey = "ts.projectAssignments";
        private const string TsTargetExclusionsKey   = "ts.targetExclusions";
        private const string TsCustomProjectsKey     = "ts.customProjects";

        private sealed class CustomProjectRecord {
            public string Guid { get; set; }
            public string Name { get; set; }
            public bool IsMosaic { get; set; }
        }

        private static readonly JsonSerializerOptions CustomProjectJson = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true
        };

        private List<CustomProjectRecord> GetCustomProjects() {
            var raw = GetDashboardMeta(TsCustomProjectsKey);
            if (string.IsNullOrEmpty(raw)) return new List<CustomProjectRecord>();
            try { return JsonSerializer.Deserialize<List<CustomProjectRecord>>(raw, CustomProjectJson) ?? new List<CustomProjectRecord>(); }
            catch { return new List<CustomProjectRecord>(); }
        }

        private void SaveCustomProjects(List<CustomProjectRecord> projects) {
            SetDashboardMeta(TsCustomProjectsKey, JsonSerializer.Serialize(projects));
        }

        private void MergeCustomProjects(List<TsProjectInfo> list) {
            if (list == null) return;
            foreach (var cp in GetCustomProjects()) {
                if (string.IsNullOrEmpty(cp.Guid)) continue;
                if (list.Any(p => string.Equals(p.Guid, cp.Guid, StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(new TsProjectInfo {
                    Guid     = cp.Guid,
                    Name     = cp.Name,
                    State    = "Active",
                    IsMosaic = cp.IsMosaic
                });
            }
        }

        // TS projects when available, plus dashboard-created custom projects.
        // Custom mosaics must work even when Target Scheduler is not installed.
        private List<TsProjectInfo> LoadAllProjects() {
            var list = new List<TsProjectInfo>();
            if (TsAvailable()) {
                try {
                    var ts = TsProjects();
                    if (ts != null) list.AddRange(ts);
                } catch (Exception ex) {
                    log?.Warn($"TS GetAllProjects failed (continuing with custom projects): {ex.Message}");
                }
            }
            MergeCustomProjects(list);
            return list;
        }

        private void LoadLatestOrientations(
            Dictionary<string, double> platePa,
            Dictionary<string, double> rotator) {
            if (platePa == null || rotator == null || !File.Exists(dbPath)) return;
            try {
                using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};");
                conn.Open();
                const string sql = @"
                    SELECT TargetName, PositionAngle, RotatorPosition
                    FROM Images
                    WHERE TargetName IS NOT NULL AND TargetName != ''
                    ORDER BY TargetName, Timestamp DESC";
                using var cmd = new Microsoft.Data.Sqlite.SqliteCommand(sql, conn);
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) {
                    var tname = reader["TargetName"]?.ToString();
                    if (string.IsNullOrEmpty(tname)) continue;
                    if (!platePa.ContainsKey(tname) && reader["PositionAngle"] != DBNull.Value)
                        platePa[tname] = Convert.ToDouble(reader["PositionAngle"]);
                    if (!rotator.ContainsKey(tname) && reader["RotatorPosition"] != DBNull.Value)
                        rotator[tname] = Convert.ToDouble(reader["RotatorPosition"]);
                }
            } catch (Exception ex) {
                log?.Warn($"LoadLatestOrientations failed: {ex.Message}");
            }
        }

        private Dictionary<string, double?> ResolveFovAngles(
            TsProjectInfo proj,
            Dictionary<string, double> platePa,
            Dictionary<string, double> rotator,
            Dictionary<string, TargetDetail> nsByName) {
            var result = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
            void Consider(string name, double tsRotation) {
                if (string.IsNullOrEmpty(name) || result.ContainsKey(name)) return;
                double? pa  = platePa != null && platePa.TryGetValue(name, out var p) ? p : (double?)null;
                double? rot = rotator != null && rotator.TryGetValue(name, out var r) ? r : (double?)null;
                result[name] = MosaicProjectHelper.EffectiveFovAngle(pa, tsRotation, rot);
            }

            foreach (var tgt in proj.Targets ?? new List<TsProjectTarget>())
                Consider(tgt.Name, tgt.Rotation);

            var guid = proj.Guid ?? "";
            foreach (var kv in GetProjectAssignments()) {
                if (!(kv.Value ?? new List<string>()).Any(g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var display = nsByName != null && nsByName.TryGetValue(kv.Key ?? "", out var td)
                    ? td.TargetName : kv.Key;
                Consider(display, 0);
            }

            var keys = result.Keys.ToList();
            var vals = keys.Select(k => result[k]).ToList();
            MosaicProjectHelper.CoalesceSiblingAngles(vals);
            for (int i = 0; i < keys.Count; i++) result[keys[i]] = vals[i];
            return result;
        }

        private Dictionary<string, TargetDetail> NsTargetLookup() {
            var map = new Dictionary<string, TargetDetail>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(dbPath)) return map;
            try {
                foreach (var td in DbTargetDetails()) {
                    if (!string.IsNullOrEmpty(td.TargetName))
                        map[td.TargetName] = td;
                }
            } catch { }
            return map;
        }

        private List<(string Name, double RaHours, double Dec)> GetProjectPanelCoords(TsProjectInfo proj) {
            var result = new List<(string, double, double)>();
            if (proj == null) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ns = NsTargetLookup();

            void TryAdd(string name, double ra, double dec) {
                if (string.IsNullOrEmpty(name) || !seen.Add(name)) return;
                if (ra == 0 && dec == 0 && ns.TryGetValue(name, out var td)) {
                    ra  = td.RaHours;
                    dec = td.DecDegrees;
                }
                if (ra == 0 && dec == 0) return;
                result.Add((name, ra, dec));
            }

            foreach (var t in proj.Targets)
                TryAdd(t.Name, t.RA, t.Dec);

            var guid = proj.Guid ?? "";
            foreach (var kv in GetProjectAssignments()) {
                if (!(kv.Value ?? new List<string>()).Any(g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var display = ns.TryGetValue(kv.Key ?? "", out var td) ? td.TargetName : kv.Key;
                TryAdd(display, 0, 0);
            }
            return result;
        }

        private Dictionary<string, string> GetTsStatusOverrides() {
            var raw = GetDashboardMeta(TsStatusOverridesKey);
            if (string.IsNullOrEmpty(raw)) return new Dictionary<string, string>();
            try {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(raw) ?? new Dictionary<string, string>();
            } catch { return new Dictionary<string, string>(); }
        }

        private void SetTsStatusOverride(string projectGuid, string statusOrNull) {
            if (string.IsNullOrEmpty(projectGuid)) return;
            var map = GetTsStatusOverrides();
            if (string.IsNullOrEmpty(statusOrNull)) map.Remove(projectGuid);
            else map[projectGuid] = statusOrNull;
            SetDashboardMeta(TsStatusOverridesKey, JsonSerializer.Serialize(map));
        }

        private Dictionary<string, string> GetTsTargetLinks() {
            var raw = GetDashboardMeta(TsTargetLinksKey);
            if (string.IsNullOrEmpty(raw)) return new Dictionary<string, string>();
            try {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(raw) ?? new Dictionary<string, string>();
            } catch { return new Dictionary<string, string>(); }
        }

        private void SetTsTargetLink(string sessionTargetNameLower, string tsTargetGuidOrNull) {
            if (string.IsNullOrEmpty(sessionTargetNameLower)) return;
            var map = GetTsTargetLinks();
            if (string.IsNullOrEmpty(tsTargetGuidOrNull)) map.Remove(sessionTargetNameLower);
            else map[sessionTargetNameLower] = tsTargetGuidOrNull;
            SetDashboardMeta(TsTargetLinksKey, JsonSerializer.Serialize(map));
        }

        private Dictionary<string, List<string>> GetProjectAssignments() {
            var raw = GetDashboardMeta(TsProjectAssignmentsKey);
            if (string.IsNullOrEmpty(raw)) return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try {
                // Try new array format first
                var result = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(raw);
                if (result != null) return new Dictionary<string, List<string>>(result, StringComparer.OrdinalIgnoreCase);
            } catch {
                // Fall back to old string format and normalize
                try {
                    var old = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
                    if (old != null) {
                        var normalized = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in old) {
                            if (!string.IsNullOrEmpty(kv.Value))
                                normalized[kv.Key] = new List<string> { kv.Value };
                        }
                        return normalized;
                    }
                } catch { }
            }
            return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        private void SetProjectAssignment(string targetNameLower, string projectGuidOrEmpty) {
            if (string.IsNullOrEmpty(targetNameLower)) return;
            var map = GetProjectAssignments();
            if (string.IsNullOrEmpty(projectGuidOrEmpty)) {
                // Clear all assignments
                map.Remove(targetNameLower);
            } else if (map.TryGetValue(targetNameLower, out var existing) && existing.Contains(projectGuidOrEmpty)) {
                // Toggle off: remove this GUID
                existing.Remove(projectGuidOrEmpty);
                if (existing.Count == 0) map.Remove(targetNameLower);
            } else {
                // Toggle on: add this GUID
                if (!map.ContainsKey(targetNameLower)) map[targetNameLower] = new List<string>();
                map[targetNameLower].Add(projectGuidOrEmpty);
            }
            SetDashboardMeta(TsProjectAssignmentsKey, JsonSerializer.Serialize(map));
        }

        private Dictionary<string, List<string>> GetTargetExclusions() {
            var raw = GetDashboardMeta(TsTargetExclusionsKey);
            if (string.IsNullOrEmpty(raw)) return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try {
                return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(raw)
                    ?? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            } catch { return new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase); }
        }

        private void SetTargetExclusion(string projectGuid, string targetNameLower, bool exclude) {
            if (string.IsNullOrEmpty(projectGuid) || string.IsNullOrEmpty(targetNameLower)) return;
            var map = GetTargetExclusions();
            if (!map.ContainsKey(projectGuid)) map[projectGuid] = new List<string>();
            if (exclude) {
                if (!map[projectGuid].Contains(targetNameLower, StringComparer.OrdinalIgnoreCase))
                    map[projectGuid].Add(targetNameLower);
            } else {
                map[projectGuid].RemoveAll(x => string.Equals(x, targetNameLower, StringComparison.OrdinalIgnoreCase));
                if (map[projectGuid].Count == 0) map.Remove(projectGuid);
            }
            SetDashboardMeta(TsTargetExclusionsKey, JsonSerializer.Serialize(map));
        }

        private string GetCachedChartJson(string sessionId) {
            try {
                using (var conn = new SqliteConnection($"Data Source={cachePath};")) {
                    conn.Open();
                    using (var cmd = new SqliteCommand("SELECT ChartJson FROM AltitudeCharts WHERE SessionId = @id", conn)) {
                        cmd.Parameters.AddWithValue("@id", sessionId);
                        var json = cmd.ExecuteScalar() as string;
                        return AltitudeChartComposer.IsCurrentCache(json) ? json : null;
                    }
                }
            } catch { return null; }
        }

        private void SetCachedChartJson(string sessionId, string json) {
            try {
                using (var conn = new SqliteConnection($"Data Source={cachePath};")) {
                    conn.Open();
                    using (var cmd = new SqliteCommand(
                        "INSERT OR REPLACE INTO AltitudeCharts (SessionId, ChartJson, GeneratedAt) VALUES (@id, @json, @ts)",
                        conn)) {
                        cmd.Parameters.AddWithValue("@id", sessionId);
                        cmd.Parameters.AddWithValue("@json", json);
                        cmd.Parameters.AddWithValue("@ts", DateTime.UtcNow.ToString("o"));
                        cmd.ExecuteNonQuery();
                    }
                }
            } catch { }
        }

        private void DeleteCachedChartJson(string sessionId) {
            try {
                using (var conn = new SqliteConnection($"Data Source={cachePath};")) {
                    conn.Open();
                    using (var cmd = new SqliteCommand("DELETE FROM AltitudeCharts WHERE SessionId = @id", conn)) {
                        cmd.Parameters.AddWithValue("@id", sessionId);
                        cmd.ExecuteNonQuery();
                    }
                }
            } catch { }
        }

        private async Task HandleGetAltitudeChart(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            if (altitudeChartCache.TryGetValue(sessionId, out var cached)) {
                await WriteJson(res, 200, cached);
                done?.Invoke(200, $"{sessionId} — altitude chart (cached)");
                return;
            }

            var result = BuildAltitudeChartResult(sessionId);
            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{sessionId} — altitude chart built");
        }

        private object BuildAltitudeChartResult(string sessionId) {
            // Check persistent DB cache before doing any HTML parsing
            var cachedJson = GetCachedChartJson(sessionId);
            if (cachedJson != null) {
                try {
                    var cached = JsonSerializer.Deserialize<JsonElement>(cachedJson);
                    altitudeChartCache[sessionId] = cached;
                    return cached;
                } catch { }
            }

            var reportPath = Path.Combine(reportsDir, $"{sessionId}.html");
            if (!File.Exists(reportPath)) {
                var empty = new { svg = "", legend = Array.Empty<object>() };
                altitudeChartCache[sessionId] = empty;
                // Don't persist empty results — regenerate when report appears
                return empty;
            }

            var html = File.ReadAllText(reportPath);
            var composed = AltitudeChartComposer.FromReportHtml(html, sessionId);
            var result = new {
                svg = composed.Svg,
                legend = composed.Legend.Select(l => new { name = l.Name, color = l.Color }).ToList(),
                v = AltitudeChartComposer.CacheVersion
            };
            altitudeChartCache[sessionId] = result;
            try { SetCachedChartJson(sessionId, JsonSerializer.Serialize(result, JsonOpts)); } catch { }
            return result;
        }

        private async Task HandleGetTargetStats(TcpHttpResponse res, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, new { targets = Array.Empty<object>(), tsStatus = "not_installed" });
                done?.Invoke(200, "0 targets (no db)");
                return;
            }

            var details = DbTargetDetails();

            // ── Phase 3a: Target Scheduler enrichment ──
            // Load TS projects via direct SQLite. If TS isn't installed or the read fails,
            // we return the target data unchanged with tsStatus = "not_installed" | "error".
            string tsStatus = "available";
            string tsError  = null;
            List<TsProjectInfo> tsProjects = null;
            if (!TsAvailable()) {
                tsStatus = "not_installed";
                log?.Info("TS not available — target stats returned without TS enrichment");
            } else {
                try {
                    tsProjects = TsProjects();
                    log?.Debug($"TS loaded {tsProjects?.Count ?? 0} project(s)");
                } catch (Exception ex) {
                    tsStatus = "error";
                    tsError  = ex.Message;
                    _external.Error($"NightSummary: TS GetAllProjects threw. {ex.Message}");
                    log?.Error($"TS GetAllProjects failed: {ex.Message}");
                }
            }

            // Merge in NS custom projects (not from TS DB). These work without TS.
            var customProjectsList = GetCustomProjects();
            var customGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cp in customProjectsList) {
                if (string.IsNullOrEmpty(cp.Guid)) continue;
                if (tsProjects == null) tsProjects = new List<TsProjectInfo>();
                tsProjects.Add(new TsProjectInfo {
                    Guid     = cp.Guid,
                    Name     = cp.Name,
                    State    = "Active",
                    IsMosaic = cp.IsMosaic
                });
                customGuids.Add(cp.Guid);
            }

            // Build a case-insensitive lookup from target name → (project, target)
            // Also index targets by Guid for manual-link resolution.
            var tsTargetByNameLower = new Dictionary<string, (TsProjectInfo project, TsProjectTarget target)>(StringComparer.OrdinalIgnoreCase);
            var tsTargetByGuid      = new Dictionary<string, (TsProjectInfo project, TsProjectTarget target)>(StringComparer.OrdinalIgnoreCase);
            if (tsProjects != null) {
                foreach (var proj in tsProjects) {
                    foreach (var tgt in proj.Targets) {
                        // On name collisions (same target in multiple TS projects), prefer the
                        // entry with more exposure plans so we don't silently pick a project
                        // that has the target defined but no plans yet (which would produce
                        // goals=[] in the TDP). Manual link can always override.
                        if (!string.IsNullOrEmpty(tgt.Name)) {
                            if (!tsTargetByNameLower.ContainsKey(tgt.Name) ||
                                tgt.ExposurePlans.Count > tsTargetByNameLower[tgt.Name].target.ExposurePlans.Count) {
                                tsTargetByNameLower[tgt.Name] = (proj, tgt);
                            }
                        }
                        if (!string.IsNullOrEmpty(tgt.Guid)) {
                            tsTargetByGuid[tgt.Guid] = (proj, tgt);
                        }
                    }
                }
            }

            // Load overrides + manual links from the dashboard cache DB
            var statusOverrides = GetTsStatusOverrides();
            var manualLinks     = GetTsTargetLinks();

            // Cross-project assignments (target name → list of assigned project guids)
            var projectAssignmentsMap = GetProjectAssignments();

            // Index TS projects by guid for assignment lookups
            var tsProjectByGuid = new Dictionary<string, TsProjectInfo>(StringComparer.OrdinalIgnoreCase);
            if (tsProjects != null) {
                foreach (var p in tsProjects) {
                    if (!string.IsNullOrEmpty(p.Guid)) tsProjectByGuid[p.Guid] = p;
                }
            }

            // Build a summary project object for an assigned project GUID
            // (mirrors _build_assigned_project_obj in the Python dev server).
            object BuildAssignedProjectObj(string pguid) {
                if (string.IsNullOrEmpty(pguid)) return null;
                if (!tsProjectByGuid.TryGetValue(pguid, out var aproj)) return null;
                var rawState = aproj.State ?? "Active";
                string effState;
                string effSrc;
                if (statusOverrides.TryGetValue(aproj.Guid ?? "", out var ov) && !string.IsNullOrEmpty(ov)) {
                    effState = ov;
                    effSrc   = "override";
                } else {
                    effState = rawState;
                    effSrc   = "raw";
                }
                int assignedCount = 0;
                foreach (var kv in projectAssignmentsMap) {
                    if (kv.Value != null && kv.Value.Any(g => string.Equals(g, pguid, StringComparison.OrdinalIgnoreCase))) {
                        assignedCount++;
                    }
                }
                return new {
                    id              = aproj.Id,
                    guid            = aproj.Guid,
                    profileId       = aproj.ProfileId,
                    name            = aproj.Name,
                    description     = aproj.Description,
                    rawState        = rawState,
                    state           = effState,
                    stateSource     = effSrc,
                    priority        = aproj.Priority,
                    isMosaic        = aproj.IsMosaic,
                    createDate      = aproj.CreateDate?.ToString("o"),
                    activeDate      = aproj.ActiveDate?.ToString("o"),
                    inactiveDate    = aproj.InactiveDate?.ToString("o"),
                    minimumAltitude = aproj.MinimumAltitude,
                    maximumAltitude = aproj.MaximumAltitude,
                    targetCount     = aproj.Targets.Count + assignedCount,
                    percentComplete = (double?)null,
                    isCustom        = customGuids.Contains(aproj.Guid ?? ""),
                };
            }

            // Pre-compute NS target count per custom project from assignments
            var customProjectTargetCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in projectAssignmentsMap) {
                if (kv.Value == null) continue;
                foreach (var g in kv.Value)
                    if (customGuids.Contains(g))
                        customProjectTargetCounts[g] = (customProjectTargetCounts.ContainsKey(g) ? customProjectTargetCounts[g] : 0) + 1;
            }

            var result = details.Select(t => {
                (TsProjectInfo project, TsProjectTarget target)? ts = null;
                string matchedBy = null;

                // 1. Manual link (session target name → ts target guid) wins over auto-match
                if (tsProjects != null && manualLinks.TryGetValue((t.TargetName ?? "").ToLowerInvariant(), out var linkedGuid)
                    && tsTargetByGuid.TryGetValue(linkedGuid, out var linked)) {
                    ts = linked;
                    matchedBy = "manual";
                }
                // 2. Auto-match on case-insensitive target name
                else if (tsProjects != null && !string.IsNullOrEmpty(t.TargetName)
                    && tsTargetByNameLower.TryGetValue(t.TargetName, out var auto)) {
                    ts = auto;
                    matchedBy = "name";
                }

                string customPrimaryGuid = null;
                object tsObj = null;
                if (ts.HasValue) {
                    var proj = ts.Value.project;
                    var tgt  = ts.Value.target;

                    // Per-filter goals + progress
                    // effective = accepted when grading is active; falls back to acquired
                    // when grading is pending or disabled (accepted=0 but acquired>0).
                    int totalDesired   = 0;
                    int totalEffective = 0;
                    var goals = tgt.ExposurePlans.Select(ep => {
                        int effective = ep.Accepted > 0 ? ep.Accepted : ep.Acquired;
                        totalDesired   += ep.Desired;
                        totalEffective += effective;
                        return new {
                            filter       = ep.Filter,
                            templateName = ep.TemplateName,
                            exposureSec  = ep.ExposureSec,
                            desired      = ep.Desired,
                            acquired     = ep.Acquired,
                            accepted     = ep.Accepted,
                            effective    = effective,
                            percentComplete = ep.Desired > 0
                                ? Math.Round(Math.Min(100.0, (effective * 100.0) / ep.Desired), 1)
                                : (double?)null,
                        };
                    }).ToList();
                    double? projectPercent = totalDesired > 0
                        ? Math.Round(Math.Min(100.0, (totalEffective * 100.0) / totalDesired), 1)
                        : (double?)null;

                    // Effective state = override > inferred Completed > raw state
                    // "Completed" inferred when state == Closed and all filters with Desired>0 are fully accepted.
                    string effectiveState;
                    string effectiveStateSource;
                    if (statusOverrides.TryGetValue(proj.Guid ?? "", out var overrideState) && !string.IsNullOrEmpty(overrideState)) {
                        effectiveState = overrideState;
                        effectiveStateSource = "override";
                    } else if (proj.State == "Closed" && projectPercent.HasValue && projectPercent.Value >= 100.0) {
                        effectiveState = "Completed";
                        effectiveStateSource = "inferred";
                    } else {
                        effectiveState = proj.State;
                        effectiveStateSource = "raw";
                    }

                    tsObj = new {
                        project = new {
                            id              = proj.Id,
                            guid            = proj.Guid,
                            profileId       = proj.ProfileId,
                            name            = proj.Name,
                            description     = proj.Description,
                            rawState        = proj.State,
                            state           = effectiveState,
                            stateSource     = effectiveStateSource,
                            priority        = proj.Priority,
                            isMosaic        = proj.IsMosaic,
                            createDate      = proj.CreateDate?.ToString("o"),
                            activeDate      = proj.ActiveDate?.ToString("o"),
                            inactiveDate    = proj.InactiveDate?.ToString("o"),
                            minimumAltitude = proj.MinimumAltitude,
                            maximumAltitude = proj.MaximumAltitude,
                            targetCount     = proj.Targets.Count,
                            percentComplete = projectPercent,
                        },
                        target = new {
                            id       = tgt.Id,
                            guid     = tgt.Guid,
                            name     = tgt.Name,
                            active   = tgt.Active,
                            ra       = tgt.RA,
                            dec      = tgt.Dec,
                            rotation = tgt.Rotation,
                        },
                        goals,
                        matchedBy,
                    };
                } else if (projectAssignmentsMap.TryGetValue((t.TargetName ?? "").ToLowerInvariant(), out var customAssignGuids) && customAssignGuids != null) {
                    var cg = customAssignGuids.FirstOrDefault(g => customGuids.Contains(g));
                    if (cg != null && tsProjectByGuid.TryGetValue(cg, out var cp)) {
                        customPrimaryGuid = cp.Guid;
                        // Custom projects have no TS state, so they start Active, but a
                        // status the user picked in the dashboard must still win (issue #31:
                        // the badge stayed Active after every change).
                        var customHasOverride = statusOverrides.TryGetValue(cp.Guid ?? "", out var customOverride)
                            && !string.IsNullOrEmpty(customOverride);
                        tsObj = new {
                            project = new {
                                id              = 0,
                                guid            = cp.Guid,
                                profileId       = (string)null,
                                name            = cp.Name,
                                description     = (string)null,
                                rawState        = "Active",
                                state           = customHasOverride ? customOverride : "Active",
                                stateSource     = customHasOverride ? "override" : "raw",
                                priority        = (string)null,
                                isMosaic        = cp.IsMosaic,
                                createDate      = (string)null,
                                activeDate      = (string)null,
                                inactiveDate    = (string)null,
                                minimumAltitude = 0.0,
                                maximumAltitude = 0.0,
                                targetCount     = customProjectTargetCounts.ContainsKey(cp.Guid) ? customProjectTargetCounts[cp.Guid] : 0,
                                percentComplete = (double?)null,
                                isCustom        = true,
                            },
                            target    = (object)null,
                            goals     = (object)null,
                            matchedBy = "assigned",
                        };
                    }
                }

                // Build additionalProjects from cross-assignments (guids beyond primary)
                List<object> additionalProjects = null;
                if (projectAssignmentsMap.TryGetValue((t.TargetName ?? "").ToLowerInvariant(), out var assignedGuids)
                    && assignedGuids != null && assignedGuids.Count > 0) {
                    string primaryGuid = ts.HasValue ? ts.Value.project.Guid : customPrimaryGuid;
                    foreach (var aguid in assignedGuids) {
                        if (!string.IsNullOrEmpty(primaryGuid) && string.Equals(aguid, primaryGuid, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var apObj = BuildAssignedProjectObj(aguid);
                        if (apObj != null) {
                            if (additionalProjects == null) additionalProjects = new List<object>();
                            additionalProjects.Add(apObj);
                        }
                    }
                }

                return new {
                    target = t.TargetName,
                    totalIntegrationSeconds = t.TotalIntegrationSeconds,
                    totalIntegrationHours = Math.Round(t.TotalIntegrationSeconds / 3600.0, 2),
                    sessionCount = t.SessionCount,
                    lastImaged = t.LastSessionStart > DateTime.MinValue ? t.LastSessionStart.ToString("o") : null,
                    latestSessionId = t.LatestSessionId,
                    totalFrames = t.TotalFrames,
                    acceptedFrames = t.AcceptedFrames,
                    avgHFR = t.AvgHFR > 0 ? (double?)t.AvgHFR : null,
                    avgFWHM = t.AvgFWHM > 0 ? (double?)t.AvgFWHM : null,
                    avgGuidingRMS = t.AvgGuidingRMS > 0 ? (double?)t.AvgGuidingRMS : null,
                    raHours = t.RaHours != 0 ? (double?)t.RaHours : null,
                    decDegrees = t.DecDegrees != 0 ? (double?)t.DecDegrees : null,
                    filters = t.Filters.Select(f => new {
                        filter = f.Filter,
                        totalSeconds = f.TotalSeconds,
                        totalHours = Math.Round(f.TotalSeconds / 3600.0, 2),
                        frameCount = f.FrameCount,
                        acceptedCount = f.AcceptedCount
                    }),
                    ts = tsObj,
                    additionalProjects = additionalProjects,
                };
            }).ToList();

            // Summary of TS projects for the manual-link picker and any global UI
            object tsProjectsSummary = null;
            if (tsProjects != null) {
                tsProjectsSummary = tsProjects.Select(p => new {
                    guid        = p.Guid,
                    name        = p.Name,
                    state       = statusOverrides.TryGetValue(p.Guid ?? "", out var ovState) && !string.IsNullOrEmpty(ovState) ? ovState : p.State,
                    isMosaic    = p.IsMosaic,
                    isCustom    = customGuids.Contains(p.Guid ?? ""),
                    targetCount = customGuids.Contains(p.Guid ?? "")
                        ? (customProjectTargetCounts.ContainsKey(p.Guid ?? "") ? customProjectTargetCounts[p.Guid] : 0)
                        : p.Targets.Count,
                    targets = p.Targets.Select(tt => new {
                        guid = tt.Guid,
                        name = tt.Name,
                    }),
                }).ToList();
            }

            await WriteJson(res, 200, new {
                targets = result,
                tsStatus,
                tsError,
                tsProjects = tsProjectsSummary,
                projectAssignments = projectAssignmentsMap,
                targetExclusions   = GetTargetExclusions(),
            });
            if (result.Count == 0) log?.Warn($"Target stats returned 0 targets (tsStatus: {tsStatus})");
            done?.Invoke(200, $"{result.Count} targets (ts: {tsStatus})");
        }

        private async Task HandleGetTargetSessions(TcpHttpResponse res, string targetName, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, new { target = targetName, sessions = Array.Empty<object>() });
                done?.Invoke(200, "0 sessions (no db)");
                return;
            }

            var sessions = DbSessionsForTarget(targetName);

            // Aggregate totals across all sessions
            var totalSeconds = sessions.Sum(s => s.IntegrationSeconds);
            var totalFrames  = sessions.Sum(s => s.AcceptedFrames);
            var firstSession = sessions.Count > 0 ? sessions.Min(s => s.SessionStart) : DateTime.MinValue;
            var lastSession  = sessions.Count > 0 ? sessions.Max(s => s.SessionStart) : DateTime.MinValue;
            var avgHFR       = sessions.Where(s => s.AvgHFR > 0).Select(s => s.AvgHFR).DefaultIfEmpty(0).Average();
            var avgGuide     = sessions.Where(s => s.AvgGuidingRMS > 0).Select(s => s.AvgGuidingRMS).DefaultIfEmpty(0).Average();

            var result = new {
                target           = targetName,
                totalIntegrationHours = Math.Round(totalSeconds / 3600.0, 2),
                totalFrames,
                sessionCount     = sessions.Count,
                firstSession     = firstSession > DateTime.MinValue ? firstSession.ToString("o") : null,
                lastSession      = lastSession  > DateTime.MinValue ? lastSession.ToString("o")  : null,
                avgHFR           = avgHFR   > 0 ? (double?)Math.Round(avgHFR,   2) : null,
                avgGuidingRMS    = avgGuide > 0 ? (double?)Math.Round(avgGuide, 2) : null,
                sessions = sessions.Select(s => new {
                    sessionId             = s.SessionId,
                    sessionStart          = s.SessionStart.ToString("o"),
                    sessionEnd            = s.SessionEnd.ToString("o"),
                    durationMinutes       = (int)Math.Round((s.SessionEnd - s.SessionStart).TotalMinutes),
                    integrationHours      = Math.Round(s.IntegrationSeconds / 3600.0, 2),
                    integrationSeconds    = s.IntegrationSeconds,
                    frames                = s.AcceptedFrames,
                    totalFrames           = s.FrameCount,
                    avgHFR                = s.AvgHFR        > 0 ? (double?)s.AvgHFR        : null,
                    avgGuidingRMS         = s.AvgGuidingRMS > 0 ? (double?)s.AvgGuidingRMS : null,
                    moonPhase             = MoonPhase.Format(s.SessionStart),
                    filters = s.Filters.Select(f => new {
                        filter             = f.Filter,
                        integrationSeconds = f.IntegrationSeconds,
                        integrationHours   = Math.Round(f.IntegrationSeconds / 3600.0, 2),
                        frames             = f.AcceptedFrames,
                        totalFrames        = f.FrameCount,
                        avgHFR             = f.AvgHFR        > 0 ? (double?)f.AvgHFR        : null,
                        avgGuidingRMS      = f.AvgGuidingRMS > 0 ? (double?)f.AvgGuidingRMS : null,
                    })
                })
            };

            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{sessions.Count} sessions for '{targetName}'");
        }

        // ── Project detail (Phase 3c) ─────────────────────────────────────────

        private async Task HandleGetProjectStats(TcpHttpResponse res, string projectGuid, Action<int, string> done) {
            if (string.IsNullOrEmpty(projectGuid)) {
                await WriteJson(res, 400, new { error = "Missing project guid" });
                done?.Invoke(400, null);
                return;
            }

            var allProjects = LoadAllProjects();

            var proj = allProjects.FirstOrDefault(p =>
                string.Equals(p.Guid, projectGuid, StringComparison.OrdinalIgnoreCase));
            if (proj == null) {
                await WriteJson(res, 404, new { error = $"Project '{projectGuid}' not found" });
                done?.Invoke(404, null);
                return;
            }

            // Load NS sessions for camera + FOV data
            SessionRecord[] allSessions = Array.Empty<SessionRecord>();
            Dictionary<string, double> latestPaByTarget  = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, double> latestRotByTarget = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(dbPath)) {
                    allSessions = DbSessions().ToArray();
                LoadLatestOrientations(latestPaByTarget, latestRotByTarget);
            }

            // Session map by SessionId for quick camera-field lookup
            var sessionById = allSessions.ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase);
            var nsByName = NsTargetLookup();
            var fovAngleByName = ResolveFovAngles(proj, latestPaByTarget, latestRotByTarget, nsByName);

            // Status override for this project
            var statusOverrides = GetTsStatusOverrides();
            string effectiveState;
            if (statusOverrides.TryGetValue(proj.Guid ?? "", out var ov) && !string.IsNullOrEmpty(ov)) {
                effectiveState = ov;
            } else {
                // Check completion to infer "Completed" from "Closed"
                int totalDesired = proj.Targets.SelectMany(t => t.ExposurePlans).Sum(ep => ep.Desired);
                int totalAccepted = proj.Targets.SelectMany(t => t.ExposurePlans).Sum(ep => ep.Accepted);
                if (proj.State == "Closed" && totalDesired > 0 &&
                    totalAccepted >= totalDesired) {
                    effectiveState = "Completed";
                } else {
                    effectiveState = proj.State;
                }
            }

            // Load exclusions for this project
            var projectExclusions = GetTargetExclusions();
            var exclusionsForProj = projectExclusions.TryGetValue(proj.Guid ?? "", out var excList)
                ? excList : new List<string>();

            // Build per-panel data
            bool haveDb = File.Exists(dbPath);
            var panels = new List<object>();
            int aggFrames = 0;
            double aggSeconds = 0;
            int aggSessions = 0;
            DateTime? aggLastImaged = null;
            DateTime? aggFirstImaged = null;
            var panelNamesLower = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var tgt in proj.Targets) {
                if (exclusionsForProj.Any(x => string.Equals(x, tgt.Name, StringComparison.OrdinalIgnoreCase))) continue;
                // Aggregate stats from NS DB (if available)
                List<TargetSessionDetail> tgtSessions = haveDb
                    ? DbSessionsForTarget(tgt.Name)
                    : new List<TargetSessionDetail>();

                double totalSec    = tgtSessions.Sum(s => s.IntegrationSeconds);
                int    totFrames   = tgtSessions.Sum(s => s.AcceptedFrames);
                int    sessCount   = tgtSessions.Count;
                DateTime? lastImg  = tgtSessions.Count > 0
                    ? tgtSessions.Max(s => s.SessionStart) as DateTime?
                    : null;
                DateTime? firstImg = tgtSessions.Count > 0
                    ? tgtSessions.Min(s => s.SessionStart) as DateTime?
                    : null;

                aggFrames   += totFrames;
                aggSeconds  += totalSec;
                aggSessions += sessCount;
                if (lastImg.HasValue  && (aggLastImaged  == null || lastImg.Value  > aggLastImaged.Value))
                    aggLastImaged  = lastImg;
                if (firstImg.HasValue && (aggFirstImaged == null || firstImg.Value < aggFirstImaged.Value))
                    aggFirstImaged = firstImg;

                // Camera data: use the most recent session for this target that has valid camera fields
                SessionRecord bestSession = null;
                foreach (var tsd in tgtSessions) {
                    if (sessionById.TryGetValue(tsd.SessionId, out var sr) &&
                        sr.CamXSize > 0 && sr.PixelSizeMicrons > 0 && sr.FocalLengthMm > 0) {
                        if (bestSession == null || sr.SessionStart > bestSession.SessionStart)
                            bestSession = sr;
                    }
                }

                // Compute FOV if camera data is available
                // PixelScale (arcsec/px) = (PixelSizeMicrons / FocalLengthMm) * 206.265
                double? pixelScale      = null;
                double? fovWidthDeg     = null;
                double? fovHeightDeg    = null;
                int?    camXSize        = null;
                int?    camYSize        = null;
                double? pixelSizeMicrons = null;
                double? focalLengthMm   = null;

                if (bestSession != null) {
                    camXSize         = bestSession.CamXSize;
                    camYSize         = bestSession.CamYSize;
                    pixelSizeMicrons = bestSession.PixelSizeMicrons;
                    focalLengthMm    = bestSession.FocalLengthMm;
                    pixelScale       = Math.Round((bestSession.PixelSizeMicrons / bestSession.FocalLengthMm) * 206.265, 4);
                    fovWidthDeg      = Math.Round(bestSession.CamXSize  * pixelScale.Value / 3600.0, 4);
                    fovHeightDeg     = Math.Round(bestSession.CamYSize * pixelScale.Value / 3600.0, 4);
                }

                fovAngleByName.TryGetValue(tgt.Name ?? "", out var plateAngle);
                double? rotatorPos = latestRotByTarget.TryGetValue(tgt.Name ?? "", out var rp) ? rp : (double?)null;
                double panelRa  = tgt.RA;
                double panelDec = tgt.Dec;
                if (panelRa == 0 && panelDec == 0 && nsByName.TryGetValue(tgt.Name ?? "", out var nsTgt)) {
                    panelRa  = nsTgt.RaHours;
                    panelDec = nsTgt.DecDegrees;
                }

                panels.Add(new {
                    guid             = tgt.Guid,
                    name             = tgt.Name,
                    active           = tgt.Active,
                    ra               = panelRa,
                    dec              = panelDec,
                    rotation         = tgt.Rotation,
                    rotatorPosition  = rotatorPos,
                    positionAngle    = plateAngle,
                    totalIntegrationHours = Math.Round(totalSec / 3600.0, 2),
                    acceptedFrames   = totFrames,
                    sessionCount     = sessCount,
                    lastImaged         = lastImg.HasValue ? lastImg.Value.ToString("o") : (string)null,
                    latestSessionId    = tgtSessions.Count > 0
                        ? tgtSessions.OrderByDescending(s => s.SessionStart).First().SessionId
                        : (string)null,
                    camXSize,
                    camYSize,
                    pixelSizeMicrons,
                    focalLengthMm,
                    pixelScaleArcSec = pixelScale,
                    fovWidthDeg,
                    fovHeightDeg,
                    filters          = tgtSessions.SelectMany(s => s.Filters)
                        .GroupBy(f => f.Filter)
                        .Select(g => new {
                            filter             = g.Key,
                            totalSeconds       = g.Sum(f => f.IntegrationSeconds),
                            totalHours         = Math.Round(g.Sum(f => f.IntegrationSeconds) / 3600.0, 2),
                            acceptedFrames     = g.Sum(f => f.AcceptedFrames),
                        })
                        .OrderByDescending(f => f.totalHours)
                        .ToList(),
                    tsGoals          = tgt.ExposurePlans.Select(ep => new {
                        filter       = ep.Filter,
                        templateName = ep.TemplateName,
                        exposureSec  = ep.ExposureSec,
                        desired      = ep.Desired,
                        accepted     = ep.Accepted,
                        acquired     = ep.Acquired,
                    }).ToList(),
                });
                panelNamesLower.Add(tgt.Name ?? "");
            }

            // Cross-assigned targets: targets assigned to this project via projectAssignments
            // that aren't native TS targets of this project. Look up exposure plans from the
            // target's native TS project so the cumulative TS progress bars in the UI include them.
            var projectAssignments = GetProjectAssignments();
            var projGuidLower = proj.Guid ?? "";

            // Proper-case name lookup: projectAssignments keys are lowercase, so fall back
            // to the NS Images table to recover the original casing for custom projects.
            var properNameByLower = nsByName.ToDictionary(
                kv => kv.Key, kv => kv.Value.TargetName, StringComparer.OrdinalIgnoreCase);

            foreach (var kv in projectAssignments) {
                var tgtKey = kv.Key ?? "";
                var guids = kv.Value ?? new List<string>();
                if (panelNamesLower.Contains(tgtKey)) continue;
                if (!guids.Any(g => string.Equals(g, projGuidLower, StringComparison.OrdinalIgnoreCase))) continue;

                // Find the target's native TS target for RA/Dec + exposure plans
                TsProjectTarget nativeTarget = allProjects
                    .SelectMany(p => p.Targets)
                    .FirstOrDefault(x => string.Equals(x.Name, tgtKey, StringComparison.OrdinalIgnoreCase));

                var displayName = nativeTarget?.Name
                    ?? (properNameByLower.TryGetValue(tgtKey, out var pn) ? pn : tgtKey);
                List<TargetSessionDetail> caSessions = haveDb
                    ? DbSessionsForTarget(displayName)
                    : new List<TargetSessionDetail>();
                if (caSessions.Count == 0) continue;

                double caTotalSec    = caSessions.Sum(s => s.IntegrationSeconds);
                int    caTotFrames   = caSessions.Sum(s => s.AcceptedFrames);
                int    caSessCount   = caSessions.Count;
                DateTime? caLastImg  = caSessions.Max(s => s.SessionStart) as DateTime?;
                DateTime? caFirstImg = caSessions.Min(s => s.SessionStart) as DateTime?;

                aggFrames   += caTotFrames;
                aggSeconds  += caTotalSec;
                aggSessions += caSessCount;
                if (caLastImg.HasValue  && (aggLastImaged  == null || caLastImg.Value  > aggLastImaged.Value))
                    aggLastImaged  = caLastImg;
                if (caFirstImg.HasValue && (aggFirstImaged == null || caFirstImg.Value < aggFirstImaged.Value))
                    aggFirstImaged = caFirstImg;

                // Camera/FOV from most recent session with valid cam info
                SessionRecord caBest = null;
                foreach (var tsd in caSessions) {
                    if (sessionById.TryGetValue(tsd.SessionId, out var sr) &&
                        sr.CamXSize > 0 && sr.PixelSizeMicrons > 0 && sr.FocalLengthMm > 0) {
                        if (caBest == null || sr.SessionStart > caBest.SessionStart)
                            caBest = sr;
                    }
                }
                int?    caCamX = null, caCamY = null;
                double? caPx = null, caFl = null, caScale = null, caFovW = null, caFovH = null;
                if (caBest != null) {
                    caCamX  = caBest.CamXSize;
                    caCamY  = caBest.CamYSize;
                    caPx    = caBest.PixelSizeMicrons;
                    caFl    = caBest.FocalLengthMm;
                    caScale = Math.Round((caBest.PixelSizeMicrons / caBest.FocalLengthMm) * 206.265, 4);
                    caFovW  = Math.Round(caBest.CamXSize * caScale.Value / 3600.0, 4);
                    caFovH  = Math.Round(caBest.CamYSize * caScale.Value / 3600.0, 4);
                }

                fovAngleByName.TryGetValue(displayName, out var caPlateAngle);
                double? caRotator = latestRotByTarget.TryGetValue(displayName, out var caRp) ? caRp : (double?)null;

                panels.Add(new {
                    guid             = nativeTarget?.Guid,
                    name             = displayName,
                    active           = true,
                    ra               = (nativeTarget != null && !(nativeTarget.RA == 0 && nativeTarget.Dec == 0))
                                         ? nativeTarget.RA
                                         : (nsByName.TryGetValue(displayName, out var caNs) ? caNs.RaHours : 0),
                    dec              = (nativeTarget != null && !(nativeTarget.RA == 0 && nativeTarget.Dec == 0))
                                         ? nativeTarget.Dec
                                         : (nsByName.TryGetValue(displayName, out var caNsDec) ? caNsDec.DecDegrees : 0),
                    rotation         = nativeTarget?.Rotation ?? 0,
                    rotatorPosition  = caRotator,
                    positionAngle    = caPlateAngle,
                    totalIntegrationHours = Math.Round(caTotalSec / 3600.0, 2),
                    acceptedFrames   = caTotFrames,
                    sessionCount     = caSessCount,
                    lastImaged       = caLastImg.HasValue  ? caLastImg.Value.ToString("o")  : (string)null,
                    firstImaged      = caFirstImg.HasValue ? caFirstImg.Value.ToString("o") : (string)null,
                    latestSessionId  = caSessions.OrderByDescending(s => s.SessionStart).First().SessionId,
                    camXSize         = caCamX,
                    camYSize         = caCamY,
                    pixelSizeMicrons = caPx,
                    focalLengthMm    = caFl,
                    pixelScaleArcSec = caScale,
                    fovWidthDeg      = caFovW,
                    fovHeightDeg     = caFovH,
                    filters          = caSessions.SelectMany(s => s.Filters)
                        .GroupBy(f => f.Filter)
                        .Select(g => new {
                            filter         = g.Key,
                            totalSeconds   = g.Sum(f => f.IntegrationSeconds),
                            totalHours     = Math.Round(g.Sum(f => f.IntegrationSeconds) / 3600.0, 2),
                            acceptedFrames = g.Sum(f => f.AcceptedFrames),
                        })
                        .OrderByDescending(f => f.totalHours)
                        .ToList(),
                    tsGoals          = (nativeTarget?.ExposurePlans ?? new List<TsProjectExposurePlan>()).Select(ep => new {
                        filter       = ep.Filter,
                        templateName = ep.TemplateName,
                        exposureSec  = ep.ExposureSec,
                        desired      = ep.Desired,
                        accepted     = ep.Accepted,
                        acquired     = ep.Acquired,
                    }).ToList(),
                    crossAssigned    = true,
                });
            }

            int totalDesiredProj = proj.Targets.SelectMany(t => t.ExposurePlans).Sum(ep => ep.Desired);
            int totalAcceptedProj = proj.Targets.SelectMany(t => t.ExposurePlans).Sum(ep => ep.Accepted);
            double? projectPercent = totalDesiredProj > 0
                ? Math.Round(Math.Min(100.0, (totalAcceptedProj * 100.0) / totalDesiredProj), 1)
                : (double?)null;
            bool customGuidsForProj = GetCustomProjects().Any(cp =>
                string.Equals(cp.Guid, proj.Guid, StringComparison.OrdinalIgnoreCase));

            var result = new {
                project = new {
                    guid            = proj.Guid,
                    name            = proj.Name,
                    description     = proj.Description,
                    state           = effectiveState,
                    rawState        = proj.State,
                    isMosaic        = proj.IsMosaic,
                    isCustom        = customGuidsForProj,
                    priority        = proj.Priority,
                    createDate      = proj.CreateDate?.ToString("o"),
                    activeDate      = proj.ActiveDate?.ToString("o"),
                    inactiveDate    = proj.InactiveDate?.ToString("o"),
                    minimumAltitude = proj.MinimumAltitude,
                    maximumAltitude = proj.MaximumAltitude,
                    percentComplete = projectPercent,
                },
                panels,
                aggregate = new {
                    totalIntegrationHours = Math.Round(aggSeconds / 3600.0, 2),
                    acceptedFrames        = aggFrames,
                    sessionCount          = aggSessions,
                    lastImaged            = aggLastImaged.HasValue  ? aggLastImaged.Value.ToString("o")  : (string)null,
                    firstImaged           = aggFirstImaged.HasValue ? aggFirstImaged.Value.ToString("o") : (string)null,
                    panelCount            = panels.Count,
                },
            };

            await WriteJson(res, 200, result);
            done?.Invoke(200, $"project '{proj.Name}' ({proj.Targets.Count} panels)");
        }

        // ── Project sessions (PDP session history + chart) ───────────────────
        private async Task HandleGetProjectSessions(TcpHttpResponse res, string projectGuid, Action<int, string> done) {
            if (string.IsNullOrEmpty(projectGuid)) {
                await WriteJson(res, 400, new { error = "Missing project guid" });
                done?.Invoke(400, null);
                return;
            }

            var allProjects = LoadAllProjects();
            var proj = allProjects.FirstOrDefault(p =>
                string.Equals(p.Guid, projectGuid, StringComparison.OrdinalIgnoreCase));
            if (proj == null) {
                await WriteJson(res, 404, new { error = $"Project '{projectGuid}' not found" });
                done?.Invoke(404, null);
                return;
            }

            // Panel target names (exclude targetExclusions + zero-coord stubs)
            var exclusions = GetTargetExclusions();
            var excList = exclusions.TryGetValue(proj.Guid ?? "", out var ex1) ? ex1 : new List<string>();
            var panelNames = new List<string>();
            foreach (var tgt in proj.Targets) {
                var tname = tgt.Name ?? "";
                if (excList.Any(e => string.Equals(e, tname, StringComparison.OrdinalIgnoreCase))) continue;
                if (tgt.RA == 0 && tgt.Dec == 0) continue;
                panelNames.Add(tname);
            }
            // Also include cross-assigned targets (projectAssignments pointing here)
            var assignments = GetProjectAssignments();
            var nsNames = NsTargetLookup();
            foreach (var kv in assignments) {
                if (panelNames.Any(n => string.Equals(n, kv.Key, StringComparison.OrdinalIgnoreCase))) continue;
                if ((kv.Value ?? new List<string>()).Any(g => string.Equals(g, proj.Guid, StringComparison.OrdinalIgnoreCase))) {
                    var display = nsNames.TryGetValue(kv.Key ?? "", out var td) ? td.TargetName : kv.Key;
                    panelNames.Add(display);
                }
            }
            var panelSetLower = new HashSet<string>(panelNames.Select(n => n.ToLowerInvariant()));

            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, new {
                    projectGuid, panelNames, totalIntegrationHours = 0.0, totalFrames = 0,
                    sessionCount = 0, sessions = Array.Empty<object>()
                });
                done?.Invoke(200, "0 sessions (no db)");
                return;
            }

            var allSessions = DbSessions().OrderByDescending(x => x.SessionStart).ToList();
            var resultSessions = new List<object>();
            double totalSec = 0;
            int totalFrames = 0;

            foreach (var s in allSessions) {
                if (string.IsNullOrEmpty(s.SessionId)) continue;

                var images = DbImages(s.SessionId);
                if (images == null || images.Count == 0) continue;

                var matching = images.Where(i => {
                    var tn = (i.TargetName ?? "").ToLowerInvariant();
                    if (!panelSetLower.Contains(tn)) return false;
                    var it = i.ImageType ?? "";
                    return it == "" || it == "LIGHT";
                }).ToList();
                if (matching.Count == 0) continue;

                var accepted = matching.Where(i => i.CountsAsAccepted).ToList();
                double integSec = accepted.Sum(i => i.ExposureDuration);
                var hfrs = accepted.Where(i => i.HFR > 0).Select(i => i.HFR).ToList();
                var guides = accepted.Where(i => i.GuidingRMSTotal > 0).Select(i => i.GuidingRMSTotal).ToList();
                double? avgHfr   = hfrs.Count   > 0 ? (double?)Math.Round(hfrs.Average(), 2)   : null;
                double? avgGuide = guides.Count > 0 ? (double?)Math.Round(guides.Average(), 2) : null;

                var byFilter = matching
                    .GroupBy(i => i.Filter ?? "Unknown")
                    .Select(g => {
                        var acc = g.Where(i => i.CountsAsAccepted).ToList();
                        var fHfrs   = acc.Where(i => i.HFR > 0).Select(i => i.HFR).ToList();
                        var fGuides = acc.Where(i => i.GuidingRMSTotal > 0).Select(i => i.GuidingRMSTotal).ToList();
                        double fSec = acc.Sum(i => i.ExposureDuration);
                        return new {
                            filter             = g.Key,
                            integrationSeconds = fSec,
                            integrationHours   = Math.Round(fSec / 3600.0, 2),
                            frames             = acc.Count,
                            totalFrames        = g.Count(),
                            avgHFR             = fHfrs.Count   > 0 ? (double?)Math.Round(fHfrs.Average(), 2)   : null,
                            avgGuidingRMS      = fGuides.Count > 0 ? (double?)Math.Round(fGuides.Average(), 2) : null,
                        };
                    })
                    .OrderByDescending(f => f.integrationSeconds)
                    .ToList();

                var targetsInSession = matching
                    .Select(i => i.TargetName ?? "")
                    .Where(n => panelSetLower.Contains(n.ToLowerInvariant()))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int durMin = (int)Math.Round((s.SessionEnd - s.SessionStart).TotalMinutes);

                resultSessions.Add(new {
                    sessionId          = s.SessionId,
                    sessionStart       = s.SessionStart.ToString("o"),
                    sessionEnd         = s.SessionEnd.ToString("o"),
                    durationMinutes    = durMin,
                    integrationHours   = Math.Round(integSec / 3600.0, 2),
                    integrationSeconds = integSec,
                    frames             = accepted.Count,
                    totalFrames        = matching.Count,
                    avgHFR             = avgHfr,
                    avgGuidingRMS      = avgGuide,
                    moonPhase          = MoonPhase.Format(s.SessionStart),
                    targets            = targetsInSession,
                    filters            = byFilter,
                });
                totalSec    += integSec;
                totalFrames += accepted.Count;
            }

            await WriteJson(res, 200, new {
                projectGuid           = proj.Guid,
                panelNames,
                totalIntegrationHours = Math.Round(totalSec / 3600.0, 2),
                totalFrames,
                sessionCount          = resultSessions.Count,
                sessions              = resultSessions,
            });
            done?.Invoke(200, $"project sessions '{proj.Name}' ({resultSessions.Count} sessions)");
        }

        // ── Mosaic HiPS survey thumbnail ─────────────────────────────────────
        private async Task HandleGetProjectMosaicThumb(TcpHttpRequest req, TcpHttpResponse res, string projectGuid, Action<int, string> done) {
            if (string.IsNullOrEmpty(projectGuid)) {
                await WriteJson(res, 400, new { error = "Missing project guid" });
                done?.Invoke(400, null);
                return;
            }

            var proj = LoadAllProjects().FirstOrDefault(p =>
                string.Equals(p.Guid, projectGuid, StringComparison.OrdinalIgnoreCase));
            if (proj == null) {
                await WriteJson(res, 404, new { error = "Project not found" });
                done?.Invoke(404, null);
                return;
            }

            var coordTargets = GetProjectPanelCoords(proj);
            if (coordTargets.Count == 0) {
                await WriteJson(res, 404, new { error = "No targets with coordinates" });
                done?.Invoke(404, null);
                return;
            }

            // Helper: look up camera FOV (width_deg, height_deg) for a target by its most recent session with valid cam data
            bool haveCamDb = File.Exists(dbPath);
            Dictionary<string, SessionRecord> sessionById = haveCamDb
                ? DbSessions().ToDictionary(s => s.SessionId, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SessionRecord>(StringComparer.OrdinalIgnoreCase);
            (double w, double h) GetCam(string tgtName) {
                if (string.IsNullOrEmpty(tgtName) || !haveCamDb) return (0, 0);
                List<TargetSessionDetail> tSessions;
                try { tSessions = DbSessionsForTarget(tgtName); }
                catch { return (0, 0); }
                foreach (var ts in tSessions.OrderByDescending(x => x.SessionStart)) {
                    if (!sessionById.TryGetValue(ts.SessionId, out var sr)) continue;
                    if (sr.CamXSize > 0 && sr.CamYSize > 0 && sr.PixelSizeMicrons > 0 && sr.FocalLengthMm > 0) {
                        double scale = (sr.PixelSizeMicrons / sr.FocalLengthMm) * 206.265;
                        return (sr.CamXSize * scale / 3600.0, sr.CamYSize * scale / 3600.0);
                    }
                }
                return (0, 0);
            }

            // Center on imaged panels only; fall back to all if nothing imaged yet
            var imaged = coordTargets.Where(t => {
                var c = GetCam(t.Name);
                return c.w > 0 && c.h > 0;
            }).ToList();
            var centerSource = imaged.Count > 0 ? imaged : coordTargets;

            double centerRa  = centerSource.Average(t => t.RaHours * 15.0);
            double centerDec = centerSource.Average(t => t.Dec);
            double cosCenter = Math.Cos(centerDec * Math.PI / 180.0);

            const int imgSize = 1024;
            double maxReach = 0.0;
            foreach (var t in coordTargets) {
                double dRa  = (t.RaHours * 15.0 - centerRa) * cosCenter;
                double dDec = t.Dec - centerDec;
                var cam = GetCam(t.Name);
                double halfDiag = (cam.w > 0 && cam.h > 0)
                    ? Math.Sqrt(cam.w * cam.w + cam.h * cam.h) / 2.0
                    : 0.0;
                double reach = Math.Sqrt(dRa * dRa + dDec * dDec) + halfDiag;
                if (reach > maxReach) maxReach = reach;
            }
            if (maxReach < 0.5) {
                var cam = GetCam(centerSource[0].Name);
                maxReach = (cam.w > 0 && cam.h > 0)
                    ? Math.Sqrt(cam.w * cam.w + cam.h * cam.h) / 2.0
                    : 1.0;
            }
            double hipsFov = maxReach * 2.0 * 1.15;

            // Cache key = MD5 of parameter string (auto-invalidates when layout changes)
            var cacheDir = Path.Combine(dataDir, "hips-cache");
            Directory.CreateDirectory(cacheDir);
            var paramStr = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:F6}_{1:F6}_{2:F4}_{3}", centerRa, centerDec, hipsFov, imgSize);
            string cacheKey;
            using (var md5 = System.Security.Cryptography.MD5.Create()) {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(paramStr));
                cacheKey = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
            var cachePath = Path.Combine(cacheDir, $"{cacheKey}.jpg");

            // The URL is the same for every layout of a project, but the image
            // changes whenever panels are added or removed (custom mosaics are
            // built up one target at a time). A long max-age let the browser
            // keep showing a survey from an earlier panel set while the overlay
            // was drawn for the current one. Revalidate on every load instead,
            // keyed on the layout, so an unchanged mosaic costs only a 304.
            var etag = "\"" + cacheKey + "\"";
            res.Headers["Cache-Control"] = "no-cache";
            res.Headers["ETag"] = etag;
            if (req != null && req.Headers.TryGetValue("If-None-Match", out var inm)
                && HttpCaching.IfNoneMatchMatches(inm, etag)) {
                res.StatusCode = 304;
                res.OutputStream.Close();
                done?.Invoke(304, "mosaic-thumb not modified");
                return;
            }

            byte[] imgBytes;
            if (File.Exists(cachePath)) {
                imgBytes = File.ReadAllBytes(cachePath);
            } else {
                var url = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "https://alasky.u-strasbg.fr/hips-image-services/hips2fits" +
                    "?hips=CDS%2FP%2FDSS2%2Fcolor&ra={0:F6}&dec={1:F6}&fov={2:F4}" +
                    "&width={3}&height={3}&format=jpg&projection=TAN",
                    centerRa, centerDec, hipsFov, imgSize);
                try {
                    using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) }) {
                        http.DefaultRequestHeaders.UserAgent.ParseAdd("NightSummary/1.0");
                        imgBytes = await http.GetByteArrayAsync(url);
                    }
                } catch (Exception ex) {
                    log?.Warn($"HiPS fetch failed: {ex.Message}");
                    await WriteJson(res, 500, new { error = "HiPS thumbnail fetch failed" });
                    done?.Invoke(500, ex.Message);
                    return;
                }
                try { File.WriteAllBytes(cachePath, imgBytes); } catch { }
            }

            res.StatusCode = 200;
            res.ContentType = "image/jpeg";
            res.ContentLength64 = imgBytes.Length;
            await res.OutputStream.WriteAsync(imgBytes, 0, imgBytes.Length);
            res.OutputStream.Close();
            done?.Invoke(200, $"mosaic-thumb cache={(File.Exists(cachePath) ? "hit" : "miss")} bytes={imgBytes.Length}");
        }

        // ── Settings & Regeneration ──────────────────────────────────────────

        private async Task HandleGetFilters(TcpHttpResponse res, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, new { filters = Array.Empty<string>() });
                done?.Invoke(200, "0 filters (no db)");
                return;
            }
            var sorted = DbMemo("filters", () => {
                var filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var s in DbSessions()) {
                    foreach (var img in DbImages(s.SessionId)) {
                        if (!string.IsNullOrEmpty(img.Filter)) filters.Add(img.Filter);
                    }
                }
                return filters.OrderBy(f => f).ToList();
            });
            await WriteJson(res, 200, new { filters = sorted });
            done?.Invoke(200, $"{sorted.Count} filters");
        }

        private async Task HandleGetSettings(TcpHttpResponse res) {
            var s = _settings.Current;
            await WriteJson(res, 200, new {
                tsAvailable            = TsAvailable(),
                reportDetailLevel      = s.ReportDetailLevel,
                reportLightMode        = s.ReportLightMode,
                expandSectionsDefault  = s.ExpandSectionsDefault,
                showMoonCurve          = s.ShowMoonCurve,
                showOverheadBreakdown  = s.ShowOverheadBreakdown,
                showSkyThumbnails      = s.ShowSkyThumbnails,
                showLiveStackImages    = s.ShowLiveStackImages,
                showSessionHistory     = s.ShowSessionHistory,
                showAltitudeChart      = s.ShowAltitudeChart,
                showMinAltitude        = s.ShowMinAltitude,
                showTSProgressBars     = s.ShowTSProgressBars,
                showStarCountCV        = s.ShowStarCountCV,
                showHFRGraph           = s.ShowHFRGraph,
                showChartAfMarkers     = s.ShowChartAfMarkers,
                showChartFlipMarkers   = s.ShowChartFlipMarkers,
                showChartRoofMarkers   = s.ShowChartRoofMarkers,
                showPerTargetIQ        = s.ShowPerTargetIQ,
                showEquipmentProfile   = s.ShowEquipmentProfile,
                timelineAltitudeDefault = s.TimelineAltitudeDefault,
                chartXAxisMetric       = s.ChartXAxisMetric,
                chartPrimaryMetric     = s.ChartPrimaryMetric,
                chartSecondaryMetric   = s.ChartSecondaryMetric,
                additionalChartConfigs = s.AdditionalChartConfigs,
                equipmentVisibleFields = s.EquipmentVisibleFields,
                filterClassifications  = s.FilterClassifications,
                filterTypeOverrides    = s.FilterTypeOverrides,
                equipmentOverrides     = s.EquipmentOverrides
            });
        }

        /// <summary>
        /// Returns the full Target Scheduler project tree in the exact shape expected by
        /// the dev server's <c>tools/dev-dashboard/data/ts-projects.json</c> file. Used by
        /// <c>snapshot.py</c> to capture a real TS snapshot for offline dev work.
        /// </summary>
        private async Task HandleGetTsProjects(TcpHttpResponse res, Action<int, string> done) {
            string tsStatus = "available";
            List<TsProjectInfo> projects = null;

            if (!TsAvailable()) {
                tsStatus = "not_installed";
                projects = new List<TsProjectInfo>();
                log?.Info("TS not available — returning empty project list");
            } else {
                try {
                    projects = TsProjects();
                    log?.Debug($"TS snapshot: {projects.Count} project(s)");
                } catch (Exception ex) {
                    tsStatus = "error";
                    _external.Error($"NightSummary: TS GetAllProjects threw during snapshot. {ex.Message}");
                    log?.Error($"TS GetAllProjects failed during snapshot: {ex.Message}");
                    projects = new List<TsProjectInfo>();
                }
            }

            var result = new {
                tsStatus,
                projects = projects.Select(p => new {
                    id              = p.Id,
                    guid            = p.Guid,
                    profileId       = p.ProfileId,
                    name            = p.Name,
                    description     = p.Description,
                    state           = p.State,
                    stateValue      = p.StateValue,
                    priority        = p.Priority,
                    isMosaic        = p.IsMosaic,
                    createDate      = p.CreateDate?.ToString("o"),
                    activeDate      = p.ActiveDate?.ToString("o"),
                    inactiveDate    = p.InactiveDate?.ToString("o"),
                    minimumAltitude = p.MinimumAltitude,
                    maximumAltitude = p.MaximumAltitude,
                    targets = p.Targets.Select(t => new {
                        id       = t.Id,
                        guid     = t.Guid,
                        projectId = t.ProjectId,
                        name     = t.Name,
                        active   = t.Active,
                        ra       = t.RA,
                        dec      = t.Dec,
                        rotation = t.Rotation,
                        exposurePlans = t.ExposurePlans.Select(ep => new {
                            filter       = ep.Filter,
                            templateName = ep.TemplateName,
                            exposureSec  = ep.ExposureSec,
                            desired      = ep.Desired,
                            acquired     = ep.Acquired,
                            accepted     = ep.Accepted,
                        }),
                    }),
                }),
            };

            await WriteJson(res, 200, result);
            done?.Invoke(200, $"{projects.Count} ts projects (status: {tsStatus})");
        }

        private static readonly System.Net.Http.HttpClient TonightApiClient = new System.Net.Http.HttpClient {
            Timeout = TimeSpan.FromSeconds(120)
        };

        // In-memory hot cache (5-minute TTL) for the happy path — keeps the
        // ~25s TS preview call from running on every dashboard refresh.
        private string _tonightPreviewJson = null;
        private DateTime _tonightPreviewCachedAt = DateTime.MinValue;

        // On-disk cache, noon-boundary expiry. Backstops every error path so
        // companion mode (and primary when NINA-side TS API is briefly down)
        // can still render Tonight's Preview from last-good data.
        private string TonightPreviewDiskCachePath()
            => Path.Combine(_paths.DataDir, "tonight-preview-cache.json");

        // Splices `cached:true` + `cachedAtUtc` into a stored payload so the
        // client can show a subtle "Cached from {time}" badge on stale-but-valid
        // fallback. Re-parse over string surgery so we don't depend on payload shape.
        private static string WrapCachedPayloadWith(string payload, DateTime cachedAtUtc) {
            try {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return payload;
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms)) {
                    w.WriteStartObject();
                    foreach (var p in doc.RootElement.EnumerateObject()) p.WriteTo(w);
                    w.WriteBoolean("cached", true);
                    w.WriteString("cachedAtUtc", cachedAtUtc.ToString("o"));
                    w.WriteEndObject();
                }
                return System.Text.Encoding.UTF8.GetString(ms.ToArray());
            } catch {
                return payload;
            }
        }

        // Centralized fallback for every error path below — if we have a valid
        // disk cache, serve it with cached:true; otherwise pass through the
        // {error} response the caller built.
        private async Task<bool> ServeTonightFromDiskCacheOrFail(TcpHttpResponse res, Action<int, string> done, string failTag) {
            var cache = TsApiCache.Load(TonightPreviewDiskCachePath());
            if (cache == null || !cache.IsValidAt(DateTime.Now)) return false;
            var wrapped = WrapCachedPayloadWith(cache.Payload, cache.CachedAtUtc);
            await WriteJsonRaw(res, 200, wrapped);
            done?.Invoke(200, $"{failTag} → served disk cache from {cache.CachedAtUtc:o}");
            return true;
        }

        // In-process refresh trigger (called from HandleExportTonightCache when
        // the cache is stale, so the next companion sync pulls fresh data).
        // Best-effort — caller doesn't await, errors logged + swallowed.
        // Skip refresh when running in companion mode (it'd be a no-op since
        // _companion != null short-circuits the handler at entry).
        private async Task RefreshTonightPreviewInBackground() {
            if (_companion != null) return;
            // Reuse the handler's full path but throw the HTTP write into
            // Stream.Null — we only care about the side effect (TsApiCache.Save
            // when the TS API call succeeds). The handler also self-coalesces
            // via the 5-min hot cache so concurrent refreshes don't pile up.
            var sink = new TcpHttpResponse(Stream.Null);
            await HandleGetTonightPreview(sink, (_, _) => { });
        }

        private async Task HandleGetTonightPreview(TcpHttpResponse res, Action<int, string> done) {
            try {
                // Companion mode: live TS API call is pointless — the TS API
                // listens on the primary's loopback inside NINA, not reachable
                // from the companion's network. Serve straight from the synced
                // disk cache (populated by SyncEngine pulling /api/export/tonight-cache
                // from primary each sync). If the cache is missing/stale, show
                // a clear message instead of trying to call the unreachable API.
                if (_companion != null) {
                    if (await ServeTonightFromDiskCacheOrFail(res, done, "tonight: companion mode")) return;
                    await WriteJson(res, 200, new { error = "Tonight's Preview not yet synced from primary. Wait for the next sync (or click Sync Now) and reload." });
                    done?.Invoke(200, "tonight: companion mode, no cache yet");
                    return;
                }

                // Return hot-cached data if still fresh (5 min TTL — preview call takes ~25s)
                if (_tonightPreviewJson != null &&
                    (DateTime.UtcNow - _tonightPreviewCachedAt).TotalSeconds < 300) {
                    await WriteJsonRaw(res, 200, _tonightPreviewJson);
                    done?.Invoke(200, "tonight preview (hot cached)");
                    return;
                }

                if (!TsAvailable()) {
                    // Companion w/o TS DB synced OR primary w/o TS installed → still
                    // serve a stale-but-valid preview if we have one.
                    if (await ServeTonightFromDiskCacheOrFail(res, done, "tonight: ts not available")) return;
                    await WriteJson(res, 200, new { error = "Target Scheduler is not installed or not available." });
                    done?.Invoke(200, "tonight: ts not available");
                    return;
                }

                var (apiEnabled, apiPort, apiHost) = TsApi();
                if (!apiEnabled) {
                    if (await ServeTonightFromDiskCacheOrFail(res, done, "tonight: ts api disabled")) return;
                    await WriteJson(res, 200, new { error = "Target Scheduler API is disabled. Enable it in Target Scheduler settings." });
                    done?.Invoke(200, "tonight: ts api disabled");
                    return;
                }

                var baseUrl = $"http://{apiHost}:{apiPort}/ts/v0";
                log?.Info($"Tonight preview: calling TS API at {baseUrl}");

                // Get active profile
                string profilesJson;
                try {
                    profilesJson = await TonightApiClient.GetStringAsync($"{baseUrl}/profiles");
                } catch (Exception ex) {
                    log?.Info($"Tonight preview: TS API unreachable: {ex.Message}");
                    // Companion-side NINA-off case lives here too. Serve last-good if we have it.
                    if (await ServeTonightFromDiskCacheOrFail(res, done, "tonight: ts api unreachable")) return;
                    await WriteJson(res, 200, new { error = "Could not reach Target Scheduler API. Make sure NINA is running with Target Scheduler installed and the API is enabled." });
                    done?.Invoke(200, "tonight: ts api unreachable");
                    return;
                }

                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var profiles = JsonSerializer.Deserialize<List<TsProfileInfo>>(profilesJson, options);
                var active = profiles?.FirstOrDefault(p => p.Active);
                if (active == null) {
                    if (await ServeTonightFromDiskCacheOrFail(res, done, "tonight: no active profile")) return;
                    await WriteJson(res, 200, new { error = "No active NINA profile found in Target Scheduler." });
                    done?.Invoke(200, "tonight: no active profile");
                    return;
                }

                // Anchor at today 13:00 server-local — matches TS native preview default,
                // gives a full-night view, and is stable across refreshes.
                var now       = DateTime.Now;
                var startTime = now.Date.AddHours(13);

                var encodedStart = Uri.EscapeDataString(startTime.ToString("o"));
                var previewUrl = $"{baseUrl}/profiles/{active.Id}/preview?startTime={encodedStart}";
                log?.Info($"Tonight preview: start={startTime:HH:mm}, url={previewUrl}");

                // Call preview endpoint (~25s)
                string previewJson;
                try {
                    previewJson = await TonightApiClient.GetStringAsync(previewUrl);
                } catch (Exception ex) {
                    log?.Info($"Tonight preview: TS preview call failed: {ex.Message}");
                    if (await ServeTonightFromDiskCacheOrFail(res, done, $"tonight: preview error: {ex.Message}")) return;
                    await WriteJson(res, 200, new { error = "Target Scheduler preview failed. Check the NINA log for details." });
                    done?.Invoke(200, $"tonight: preview error: {ex.Message}");
                    return;
                }

                var entries = JsonSerializer.Deserialize<List<TsPreviewEntry>>(previewJson, options);
                if (entries == null) entries = new List<Data.TsPreviewEntry>();

                // Re-parse the raw TS JSON to recover original DateTimeOffset values for each
                // entry. Going through TsPreviewEntry's DateTime members coerces times to the
                // dashboard server's local TZ, which discards the rig's offset when those
                // differ (e.g. dev harness on a different TZ than the rig).
                var rawOffsets = new List<(DateTimeOffset start, DateTimeOffset end)>();
                using (var doc = JsonDocument.Parse(previewJson)) {
                    foreach (var el in doc.RootElement.EnumerateArray()) {
                        DateTimeOffset s = default, en = default;
                        if (el.TryGetProperty("StartTime", out var sEl) && sEl.ValueKind == JsonValueKind.String)
                            DateTimeOffset.TryParse(sEl.GetString(), out s);
                        if (el.TryGetProperty("EndTime", out var eEl) && eEl.ValueKind == JsonValueKind.String)
                            DateTimeOffset.TryParse(eEl.GetString(), out en);
                        rawOffsets.Add((s, en));
                    }
                }

                int tzOffsetMinutes = rawOffsets.Count > 0
                    ? (int)rawOffsets[0].start.Offset.TotalMinutes
                    : (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalMinutes;

                // Per-target RA/Dec lookup from the TS DB. Preview entries
                // don't carry coords themselves — the dashboard's altitude
                // chart needs them to plot per-target curves. Match by Guid
                // first (stable across TS DB rebuilds), then by exact-case
                // Id, then case-insensitive Name as a last resort.
                var tsTargets = TsProjects()
                    .SelectMany(p => p.Targets ?? new List<TsProjectTarget>())
                    .ToList();
                var byGuid = tsTargets
                    .Where(t => !string.IsNullOrEmpty(t.Guid))
                    .GroupBy(t => t.Guid, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var byId = tsTargets
                    .Where(t => t.Id != 0)
                    .GroupBy(t => t.Id.ToString())
                    .ToDictionary(g => g.Key, g => g.First());
                var byName = tsTargets
                    .Where(t => !string.IsNullOrEmpty(t.Name))
                    .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                (double ra, double dec) Lookup(TsPreviewEntry e) {
                    if (e.WaitPeriod) return (0, 0);
                    if (e.Id != null && byGuid.TryGetValue(e.Id, out var t1)) return (t1.RA, t1.Dec);
                    if (e.Id != null && byId.TryGetValue(e.Id, out var t2))   return (t2.RA, t2.Dec);
                    if (e.Name != null && byName.TryGetValue(e.Name, out var t3)) return (t3.RA, t3.Dec);
                    return (0, 0);
                }

                var responseObj = new {
                    entries = entries.Select((e, i) => {
                        var (ra, dec) = Lookup(e);
                        return new {
                            id         = e.Id,
                            name       = e.Name,
                            waitPeriod = e.WaitPeriod,
                            startTime  = (i < rawOffsets.Count ? rawOffsets[i].start : new DateTimeOffset(e.StartTime)).ToString("o"),
                            endTime    = (i < rawOffsets.Count ? rawOffsets[i].end   : new DateTimeOffset(e.EndTime  )).ToString("o"),
                            ra         = ra,   // decimal hours; 0 when wait period or unknown target
                            dec        = dec,  // decimal degrees
                            exposurePlan = e.ExposurePlan.Select(ep => new {
                                filterName = ep.FilterName,
                                exposure   = ep.Exposure,
                                count      = ep.Count
                            }).ToList()
                        };
                    }).ToList(),
                    startTime       = startTime.ToString("o"),
                    tzOffsetMinutes = tzOffsetMinutes,
                    // Observer coords from primary's active profile so the
                    // dashboard's altitude chart can render. Companion mirror
                    // gets these via the synced tonight-preview-cache.json —
                    // the value is "where the telescope is" regardless of
                    // where the viewer's browser is.
                    observerLat = _settings.ObserverLatitude,
                    observerLon = _settings.ObserverLongitude
                };

                _tonightPreviewJson = JsonSerializer.Serialize(responseObj, JsonOpts);
                _tonightPreviewCachedAt = DateTime.UtcNow;

                // Persist to disk for noon-boundary fallback on subsequent failure
                // (companion-side NINA-off scenario, or transient TS API hiccup).
                TsApiCache.Save(TonightPreviewDiskCachePath(), _tonightPreviewJson);

                await WriteJsonRaw(res, 200, _tonightPreviewJson);
                done?.Invoke(200, $"tonight preview: {entries.Count} entries");
            } catch (Exception ex) {
                log?.Error("HandleGetTonightPreview", ex);
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleTsStatusOverride(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            try {
                var body = await ReadBodyCappedAsync(req, res, done);
                if (body == null) return;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                var root = doc.RootElement;
                var projectGuid = root.TryGetProperty("projectGuid", out var pg) && pg.ValueKind == JsonValueKind.String ? pg.GetString() : null;
                var status      = root.TryGetProperty("status",      out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                if (string.IsNullOrEmpty(projectGuid)) {
                    await WriteJson(res, 400, new { error = "projectGuid required" });
                    done?.Invoke(400, "missing projectGuid");
                    return;
                }
                // Valid statuses: Draft, Active, Inactive, Closed, Completed. Empty string clears override.
                if (!string.IsNullOrEmpty(status)) {
                    var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                        "Draft", "Active", "Inactive", "Closed", "Completed"
                    };
                    if (!allowed.Contains(status)) {
                        await WriteJson(res, 400, new { error = "invalid status" });
                        done?.Invoke(400, "invalid status");
                        return;
                    }
                }
                SetTsStatusOverride(projectGuid, status);
                await WriteJson(res, 200, new { ok = true, projectGuid, status });
                done?.Invoke(200, $"ts override {projectGuid}={status ?? "(cleared)"}");
            } catch (Exception ex) {
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleTsTargetLink(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            try {
                var body = await ReadBodyCappedAsync(req, res, done);
                if (body == null) return;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                var root = doc.RootElement;
                var sessionTargetName = root.TryGetProperty("sessionTargetName", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null;
                var tsTargetGuid      = root.TryGetProperty("tsTargetGuid",      out var tg) && tg.ValueKind == JsonValueKind.String ? tg.GetString() : null;
                if (string.IsNullOrEmpty(sessionTargetName)) {
                    await WriteJson(res, 400, new { error = "sessionTargetName required" });
                    done?.Invoke(400, "missing sessionTargetName");
                    return;
                }
                // Empty tsTargetGuid removes the manual link (reverts to auto-match)
                SetTsTargetLink(sessionTargetName.ToLowerInvariant(), tsTargetGuid);
                await WriteJson(res, 200, new { ok = true, sessionTargetName, tsTargetGuid });
                done?.Invoke(200, $"ts link '{sessionTargetName}' -> {tsTargetGuid ?? "(cleared)"}");
            } catch (Exception ex) {
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleTsAssign(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            try {
                var body = await ReadBodyCappedAsync(req, res, done);
                if (body == null) return;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                var root = doc.RootElement;
                var targetName  = root.TryGetProperty("targetName",  out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() : null;
                var projectGuid = root.TryGetProperty("projectGuid", out var pg) && pg.ValueKind == JsonValueKind.String ? pg.GetString() : null;
                if (string.IsNullOrEmpty(targetName)) {
                    await WriteJson(res, 400, new { error = "targetName required" });
                    done?.Invoke(400, "missing targetName");
                    return;
                }
                SetProjectAssignment(targetName.ToLowerInvariant(), projectGuid);
                await WriteJson(res, 200, new { ok = true, targetName, projectGuid });
                done?.Invoke(200, $"ts assign '{targetName}' -> {projectGuid ?? "(cleared)"}");
            } catch (Exception ex) {
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleTsExclude(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            try {
                var body = await ReadBodyCappedAsync(req, res, done);
                if (body == null) return;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                var root = doc.RootElement;
                var targetName  = root.TryGetProperty("targetName",  out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() : null;
                var projectGuid = root.TryGetProperty("projectGuid", out var pg) && pg.ValueKind == JsonValueKind.String ? pg.GetString() : null;
                var exclude     = !root.TryGetProperty("exclude", out var ex2) || ex2.ValueKind != JsonValueKind.False;
                if (string.IsNullOrEmpty(targetName) || string.IsNullOrEmpty(projectGuid)) {
                    await WriteJson(res, 400, new { error = "targetName and projectGuid required" });
                    done?.Invoke(400, "missing fields");
                    return;
                }
                SetTargetExclusion(projectGuid, targetName.ToLowerInvariant(), exclude);
                await WriteJson(res, 200, new { ok = true, targetName, projectGuid, excluded = exclude });
                done?.Invoke(200, $"ts exclude '{targetName}' from {projectGuid}: {exclude}");
            } catch (Exception ex) {
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleCustomProjects(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            var body = await ReadBodyCappedAsync(req, res, done);
            if (body == null) return;
            try {
                using var doc = JsonDocument.Parse(body);
                var root   = doc.RootElement;
                var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
                if (action == "create") {
                    var name = root.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
                    var isMosaic = root.TryGetProperty("isMosaic", out var m) && m.ValueKind == JsonValueKind.True;
                    var targetNames = new List<string>();
                    if (root.TryGetProperty("targets", out var tEl) && tEl.ValueKind == JsonValueKind.Array) {
                        foreach (var item in tEl.EnumerateArray()) {
                            if (item.ValueKind != JsonValueKind.String) continue;
                            var tn = item.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(tn)) targetNames.Add(tn);
                        }
                    }
                    if (string.IsNullOrEmpty(name))
                        name = MosaicProjectHelper.SuggestName(targetNames);
                    if (string.IsNullOrEmpty(name)) { await WriteJson(res, 400, new { error = "name required" }); return; }
                    var guid     = "custom-" + System.Guid.NewGuid().ToString("N").Substring(0, 8);
                    var projects = GetCustomProjects();
                    projects.Add(new CustomProjectRecord { Guid = guid, Name = name, IsMosaic = isMosaic });
                    SaveCustomProjects(projects);
                    if (targetNames.Count > 0) {
                        var map = GetProjectAssignments();
                        foreach (var tn in targetNames) {
                            var key = tn.ToLowerInvariant();
                            if (!map.ContainsKey(key)) map[key] = new List<string>();
                            if (!map[key].Any(g => string.Equals(g, guid, StringComparison.OrdinalIgnoreCase)))
                                map[key].Add(guid);
                        }
                        SetDashboardMeta(TsProjectAssignmentsKey, JsonSerializer.Serialize(map));
                    }
                    await WriteJson(res, 200, new { guid, name, isMosaic, targets = targetNames });
                    done?.Invoke(200, $"created custom project '{name}' mosaic={isMosaic} targets={targetNames.Count}");
                } else if (action == "delete") {
                    var guid = root.TryGetProperty("guid", out var g) ? g.GetString() : null;
                    if (string.IsNullOrEmpty(guid)) { await WriteJson(res, 400, new { error = "guid required" }); return; }
                    var projects = GetCustomProjects();
                    projects.RemoveAll(p => string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase));
                    SaveCustomProjects(projects);
                    var assignMap = GetProjectAssignments();
                    foreach (var key in assignMap.Keys.ToList()) {
                        assignMap[key].RemoveAll(x => string.Equals(x, guid, StringComparison.OrdinalIgnoreCase));
                        if (assignMap[key].Count == 0) assignMap.Remove(key);
                    }
                    SetDashboardMeta(TsProjectAssignmentsKey, JsonSerializer.Serialize(assignMap));
                    await WriteJson(res, 200, new { ok = true });
                    done?.Invoke(200, $"deleted custom project {guid}");
                } else {
                    await WriteJson(res, 400, new { error = "unknown action" });
                }
            } catch (Exception ex) {
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleClientLog(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            try {
                var body = await ReadBodyCappedAsync(req, res, done);
                if (body == null) return;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                var root    = doc.RootElement;
                var level   = root.TryGetProperty("level",   out var lv) && lv.ValueKind == JsonValueKind.String ? lv.GetString() : "error";
                var message = root.TryGetProperty("message", out var mg) && mg.ValueKind == JsonValueKind.String ? mg.GetString() : "";
                var url     = root.TryGetProperty("url",     out var ul) && ul.ValueKind == JsonValueKind.String ? ul.GetString() : "";
                var entry   = string.IsNullOrEmpty(url) ? $"[JS] {message}" : $"[JS] {message} (page: {url})";
                switch (level?.ToLowerInvariant()) {
                    case "warn":  log?.Warn(entry);  break;
                    case "error": log?.Error(entry); break;
                    default:      log?.Info(entry);  break;
                }
                await WriteJson(res, 200, new { ok = true });
                done?.Invoke(200, null);
            } catch (Exception ex) {
                log?.Error("HandleClientLog failed", ex);
                await WriteJson(res, 500, new { error = "internal error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleProjectsReset(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            try {
                SetDashboardMeta(TsProjectAssignmentsKey, null);
                SetDashboardMeta(TsTargetExclusionsKey,   null);
                // Custom projects key cleared too for full reset
                SetDashboardMeta("ts.customProjects", null);
                await WriteJson(res, 200, new { ok = true, reset = true });
                done?.Invoke(200, "projects reset");
            } catch (Exception ex) {
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleProjectReset(TcpHttpRequest req, TcpHttpResponse res, string projectGuid, Action<int, string> done) {
            try {
                if (string.IsNullOrEmpty(projectGuid)) {
                    await WriteJson(res, 400, new { error = "projectGuid required" });
                    done?.Invoke(400, "missing guid");
                    return;
                }
                var map = GetTargetExclusions();
                map.Remove(projectGuid);
                SetDashboardMeta(TsTargetExclusionsKey, JsonSerializer.Serialize(map));

                var assignments = GetProjectAssignments();
                var keysToRemove = new List<string>();
                foreach (var kv in assignments) {
                    kv.Value.RemoveAll(g => string.Equals(g, projectGuid, StringComparison.OrdinalIgnoreCase));
                    if (kv.Value.Count == 0) keysToRemove.Add(kv.Key);
                }
                foreach (var k in keysToRemove) assignments.Remove(k);
                SetDashboardMeta(TsProjectAssignmentsKey, JsonSerializer.Serialize(assignments));

                await WriteJson(res, 200, new { ok = true, projectGuid });
                done?.Invoke(200, $"project reset {projectGuid}");
            } catch (Exception ex) {
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        // Clears every in-memory cache keyed by sessionId. Report content on disk can
        // change out from under these caches via more than one path — Regenerate,
        // Resend, and the TNS resend endpoint all produce a fresh report.html — so
        // this is called from all of them rather than duplicating the four lines
        // (previously only Regenerate/RegenerateAll called this, which left Resend
        // able to leave a stale — sometimes permanently empty — thumbnail cache
        // behind even after the report itself was fine).
        public void InvalidateSessionCaches(string sessionId) {
            thumbnailCache.TryRemove(sessionId, out _);
            altitudeChartCache.TryRemove(sessionId, out _);
            DeleteCachedChartJson(sessionId);
            livestackCache.TryRemove(sessionId, out _);
        }

        private async Task HandleRegenerateReport(TcpHttpRequest req, TcpHttpResponse res, string sessionId, Action<int, string> done) {
            // Both primary and companion now have a local IReportRegenerator;
            // the older companion→primary proxy path was retired when the
            // companion gained its own CompanionReportRegenerator.
            if (_regen == null || !_regen.IsAvailable) {
                await WriteJson(res, 500, new { error = "Report generation not available" });
                done?.Invoke(500, "no regenerator");
                return;
            }

            // Primary mode (local _regen). If a bearer is present on the
            // request, require it to match a valid pairing token — that's the
            // companion-proxy path. Without a bearer, this is the local
            // primary dashboard (no auth needed; same-origin only).
            if (!string.IsNullOrEmpty(req.Authorization)) {
                if (!await RequireCompanionAuth(req, res, done)) return;
            }

            try {
                log?.Info($"Regenerating report for {sessionId}");

                // Read settings overrides from POST body
                var body = await ReadBodyCappedAsync(req, res, done);
                if (body == null) return;

                var overrides = string.IsNullOrEmpty(body) ? null :
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);

                if (overrides != null)
                    log?.Debug($"Regenerate {sessionId}: {overrides.Count} setting overrides");

                // A bulk run holds the gate for minutes, too long to keep the browser waiting.
                if (Volatile.Read(ref regenAllRunning) != 0) {
                    await WriteJson(res, 409, new { error = "Regenerate All is running. Try again when it finishes." });
                    done?.Invoke(409, "regenerate-all running");
                    return;
                }
                await _regenGate.WaitAsync();

                // Save current settings, apply overrides, generate, restore
                var s = _settings.Current;
                var saved = SnapshotSettings(s);

                try {
                    // Companion: seed from the synced sidecar first so charts /
                    // equipment overrides / filter classifications / etc match
                    // what the user had configured when the report was created.
                    // Without this, CompanionPluginSettings.Current returns
                    // vanilla defaults and the regen silently swaps user-chosen
                    // settings for "out-of-the-box."
                    if (string.Equals(_settings.Mode, "companion", StringComparison.OrdinalIgnoreCase)) {
                        var sidecar = LoadSidecarAsOverrides(sessionId);
                        if (sidecar != null) ApplyOverrides(s, sidecar);
                    }
                    ApplyOverrides(s, overrides);
                    // Primary regen embeds Tonight's Preview via a ~25s TS API call,
                    // and dashboard users already see the same data on the Stats >
                    // Tonight tab — embed is redundant + expensive there.
                    // Companion regen reads it from disk cache instantly, and reports
                    // viewed outside the dashboard (download/email) benefit from the
                    // section being present, so leave it enabled there.
                    if (!string.Equals(_settings.Mode, "companion", StringComparison.OrdinalIgnoreCase))
                        s.ShowNextNightPreview = false;
                    log?.Debug($"Regenerate {sessionId} effective settings: {FormatSettingsForLog(s)}");

                    var err = await _regen.RegenerateAsync(sessionId);
                    if (err != null) {
                        await WriteJson(res, 500, new { error = err });
                        done?.Invoke(500, err);
                        return;
                    }
                    await SaveSessionSettings(sessionId, s);

                    InvalidateSessionCaches(sessionId);
                    log?.Info($"Regenerated report for {sessionId}");
                    _external.Info($"NightSummary: Dashboard regenerated report for {sessionId}");
                    await WriteJson(res, 200, new { status = "ok", sessionId });
                    done?.Invoke(200, sessionId);
                } finally {
                    RestoreSettings(s, saved);
                    _regenGate.Release();
                }
            } catch (Exception ex) {
                log?.Error($"Regeneration failed for {sessionId}", ex);
                _external.Error($"NightSummary: Dashboard report regeneration failed. {ex.Message}");
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleRegenerateAll(TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            if (_regen == null || !_regen.IsAvailable) {
                await WriteJson(res, 500, new { error = "Report generation not available" });
                done?.Invoke(500, "no regenerator");
                return;
            }

            // Atomic check-and-set: only the caller that flips 0→1 wins. Without this
            // two simultaneous POSTs could both observe regenAllRunning==0, both pass
            // the gate, and run two concurrent regenerate-all loops corrupting counters.
            if (Interlocked.CompareExchange(ref regenAllRunning, 1, 0) != 0) {
                await WriteJson(res, 409, new { error = "Regeneration already in progress" });
                done?.Invoke(409, "already running");
                return;
            }

            try {
                var body = await ReadBodyCappedAsync(req, res, done);
                if (body == null) {
                    Interlocked.Exchange(ref regenAllRunning, 0);
                    return;
                }

                var overrides = string.IsNullOrEmpty(body) ? null :
                    JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);

                if (!File.Exists(dbPath)) {
                    Interlocked.Exchange(ref regenAllRunning, 0);
                    await WriteJson(res, 404, new { error = "Database not found" });
                    done?.Invoke(404, "no db");
                    return;
                }

                    var sessions = DbSessions();

                // Initialize progress
                regenAllCurrent = 0;
                regenAllTotal = sessions.Count;
                regenAllGenerated = 0;
                regenAllFailed = 0;
                regenAllStatus = "running";
                regenAllError = null;

                log?.Info($"Bulk regeneration started — {sessions.Count} sessions");

                // Return immediately, run in background
                await WriteJson(res, 202, new { status = "started", total = sessions.Count });
                done?.Invoke(202, $"{sessions.Count} sessions queued");

                // Fire and forget the actual work
                _ = Task.Run(async () => {
                    await _regenGate.WaitAsync();
                    var s = _settings.Current;
                    var saved = SnapshotSettings(s);
                    try {
                        // Companion: snapshot per-session sidecar settings BEFORE
                        // bulk overrides so each report regenerates with its own
                        // original chart/equipment/filter choices (the bulk
                        // override layer applies on top per-session inside the
                        // loop below). See HandleRegenerate for the rationale.
                        bool seedFromSidecar = string.Equals(_settings.Mode, "companion", StringComparison.OrdinalIgnoreCase);
                        ApplyOverrides(s, overrides);
                        // see HandleRegenerate for rationale — companion regen keeps
                        // the section since it reads from disk cache, not live TS API.
                        if (!string.Equals(_settings.Mode, "companion", StringComparison.OrdinalIgnoreCase))
                            s.ShowNextNightPreview = false;

                        for (int i = 0; i < sessions.Count; i++) {
                            regenAllCurrent = i + 1;
                            try {
                                // Per-session seed cycle (companion only): roll s
                                // back to bulk-override baseline, then seed from
                                // this session's sidecar, then re-apply the bulk
                                // overrides on top. Without this, every session
                                // in the bulk would render with the first one's
                                // settings (or vanilla defaults).
                                var perSessionSaved = seedFromSidecar ? SnapshotSettings(s) : null;
                                if (seedFromSidecar) {
                                    var sidecar = LoadSidecarAsOverrides(sessions[i].SessionId);
                                    if (sidecar != null) ApplyOverrides(s, sidecar);
                                    ApplyOverrides(s, overrides);
                                }

                                var err = await _regen.RegenerateAsync(sessions[i].SessionId);
                                if (err != null) {
                                    regenAllFailed++;
                                    if (perSessionSaved != null) RestoreSettings(s, perSessionSaved);
                                    continue;
                                }

                                await SaveSessionSettings(sessions[i].SessionId, s);
                                InvalidateSessionCaches(sessions[i].SessionId);
                                regenAllGenerated++;
                                log?.Debug($"Bulk regen {regenAllCurrent}/{sessions.Count}: {sessions[i].SessionId} OK");

                                if (perSessionSaved != null) RestoreSettings(s, perSessionSaved);
                            } catch (Exception ex) {
                                log?.Warn($"Bulk regen {regenAllCurrent}/{sessions.Count}: {sessions[i].SessionId} FAILED — {ex.Message}");
                                _external.Warn($"NightSummary: Failed to regenerate report for {sessions[i].SessionId}. {ex.Message}");
                                regenAllFailed++;
                            }
                        }

                        regenAllStatus = "done";
                        log?.Info($"Bulk regeneration complete — {regenAllGenerated} generated, {regenAllFailed} failed");
                        _external.Info($"NightSummary: Dashboard bulk regeneration complete — {regenAllGenerated} generated, {regenAllFailed} failed");
                    } catch (Exception ex) {
                        regenAllStatus = "error";
                        regenAllError = ex.Message;
                        log?.Error("Bulk regeneration failed", ex);
                        _external.Error($"NightSummary: Dashboard bulk regeneration failed. {ex.Message}");
                    } finally {
                        RestoreSettings(s, saved);
                        _regenGate.Release();
                        Interlocked.Exchange(ref regenAllRunning, 0);
                    }
                });
            } catch (Exception ex) {
                Interlocked.Exchange(ref regenAllRunning, 0);
                regenAllStatus = "error";
                regenAllError = ex.Message;
                log?.Error("Bulk regeneration failed to start", ex);
                _external.Error($"NightSummary: Dashboard bulk regeneration failed. {ex.Message}");
                await WriteJson(res, 500, new { error = "Internal server error" });
                done?.Invoke(500, ex.Message);
            }
        }

        private async Task HandleRegenAllStatus(TcpHttpResponse res) {
            await WriteJson(res, 200, new {
                status = regenAllStatus ?? "idle",
                current = regenAllCurrent,
                total = regenAllTotal,
                generated = regenAllGenerated,
                failed = regenAllFailed,
                error = regenAllError
            });
        }

        private async Task HandleGetSessionSettings(TcpHttpResponse res, string sessionId, Action<int, string> done) {
            var settingsPath = Path.Combine(reportsDir, $"{sessionId}.settings.json");
            if (File.Exists(settingsPath)) {
                var json = await File.ReadAllTextAsync(settingsPath);
                json = AugmentSidecarWithDefaults(json);
                log?.Debug($"Settings for {sessionId} (sidecar): {json}");
                res.StatusCode = 200;
                res.ContentType = "application/json; charset=utf-8";
                var bytes = Encoding.UTF8.GetBytes(json);
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                res.Close();
                done?.Invoke(200, $"{sessionId} (sidecar)");
            } else {
                // No saved settings — return current plugin settings as fallback
                log?.Debug($"Settings for {sessionId} (no sidecar, using plugin defaults): {FormatSettingsForLog(_settings.Current)}");
                await HandleGetSettings(res);
                done?.Invoke(200, $"{sessionId} (plugin defaults — no sidecar)");
            }
        }

        /// <summary>
        /// Sidecar files written before a setting was introduced lack that key, which
        /// would render the panel checkbox unchecked regardless of the user's actual
        /// preference. Patch missing keys with the current plugin default so old reports
        /// open with sensible defaults instead of phantom-off toggles.
        /// </summary>
        private string AugmentSidecarWithDefaults(string sidecarJson) {
            try {
                using var doc = JsonDocument.Parse(sidecarJson);
                var dict = new Dictionary<string, JsonElement>();
                foreach (var p in doc.RootElement.EnumerateObject()) dict[p.Name] = p.Value.Clone();
                bool patched = false;
                void PatchBool(string key, bool def) {
                    if (!dict.ContainsKey(key)) { dict[key] = JsonSerializer.SerializeToElement(def); patched = true; }
                }
                void PatchInt(string key, int def) {
                    if (!dict.ContainsKey(key)) { dict[key] = JsonSerializer.SerializeToElement(def); patched = true; }
                }
                var s = _settings.Current;
                PatchBool("timelineAltitudeDefault", s.TimelineAltitudeDefault);
                PatchInt("chartXAxisMetric",   s.ChartXAxisMetric);
                PatchInt("chartPrimaryMetric", s.ChartPrimaryMetric);
                PatchInt("chartSecondaryMetric", s.ChartSecondaryMetric);
                if (!patched) return sidecarJson;
                return JsonSerializer.Serialize(dict, JsonOpts);
            } catch (Exception ex) {
                log?.Warn($"AugmentSidecarWithDefaults: failed to parse, returning raw — {ex.Message}");
                return sidecarJson;
            }
        }

        /// <summary>
        /// Saves the current report display settings as a JSON sidecar file alongside
        /// the report HTML. This captures exactly what settings were used to generate
        /// the report, so the dashboard can accurately reflect them.
        /// </summary>
        private async Task SaveSessionSettings(string sessionId, NightSummarySettings s) {
            try {
                // Observer coords come from the IPluginSettings host. On primary
                // this proxies to NINA's active profile and returns real values.
                // On companion this returns 0 — preserve whatever is already in
                // the sidecar so a companion-side regen doesn't clobber the
                // primary-stamped lat/lon (which the altitude chart needs).
                double lat = _settings.ObserverLatitude;
                double lon = _settings.ObserverLongitude;
                if (lat == 0 && lon == 0) {
                    var settingsPathExisting = Path.Combine(reportsDir, $"{sessionId}.settings.json");
                    if (File.Exists(settingsPathExisting)) {
                        try {
                            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPathExisting));
                            if (doc.RootElement.TryGetProperty("observerLatitude",  out var elLat)
                                && elLat.ValueKind == JsonValueKind.Number
                                && doc.RootElement.TryGetProperty("observerLongitude", out var elLon)
                                && elLon.ValueKind == JsonValueKind.Number) {
                                lat = elLat.GetDouble();
                                lon = elLon.GetDouble();
                            }
                        } catch { /* malformed sidecar — fall through to zeros */ }
                    }
                }

                var settings = new {
                    reportDetailLevel      = s.ReportDetailLevel,
                    reportLightMode        = s.ReportLightMode,
                    expandSectionsDefault  = s.ExpandSectionsDefault,
                    showMoonCurve          = s.ShowMoonCurve,
                    showOverheadBreakdown  = s.ShowOverheadBreakdown,
                    showSkyThumbnails      = s.ShowSkyThumbnails,
                    showLiveStackImages    = s.ShowLiveStackImages,
                    showSessionHistory     = s.ShowSessionHistory,
                    showAltitudeChart      = s.ShowAltitudeChart,
                    showMinAltitude        = s.ShowMinAltitude,
                    showTSProgressBars     = s.ShowTSProgressBars,
                    showStarCountCV        = s.ShowStarCountCV,
                    showHFRGraph           = s.ShowHFRGraph,
                    showChartAfMarkers     = s.ShowChartAfMarkers,
                    showChartFlipMarkers   = s.ShowChartFlipMarkers,
                    showChartRoofMarkers   = s.ShowChartRoofMarkers,
                    showPerTargetIQ        = s.ShowPerTargetIQ,
                    showEquipmentProfile   = s.ShowEquipmentProfile,
                    timelineAltitudeDefault = s.TimelineAltitudeDefault,
                    chartXAxisMetric       = s.ChartXAxisMetric,
                    chartPrimaryMetric     = s.ChartPrimaryMetric,
                    chartSecondaryMetric   = s.ChartSecondaryMetric,
                    additionalChartConfigs = s.AdditionalChartConfigs,
                    equipmentVisibleFields = s.EquipmentVisibleFields,
                    filterClassifications  = s.FilterClassifications,
                    filterTypeOverrides    = s.FilterTypeOverrides,
                    equipmentOverrides     = s.EquipmentOverrides,
                    observerLatitude       = lat,
                    observerLongitude      = lon
                };
                var json = JsonSerializer.Serialize(settings, JsonOpts);
                var settingsPath = Path.Combine(reportsDir, $"{sessionId}.settings.json");
                await File.WriteAllTextAsync(settingsPath, json);
                log?.Debug($"Saved settings sidecar for {sessionId}");
            } catch (Exception ex) {
                log?.Warn($"Failed to save settings sidecar for {sessionId}: {ex.Message}");
                _external.Warn($"NightSummary: Failed to save settings for {sessionId}. {ex.Message}");
            }
        }

private static string FormatSettingsForLog(NightSummarySettings s) {
            var bools = new List<string>();
            if (s.ShowMoonCurve) bools.Add("Moon");
            if (s.ShowOverheadBreakdown) bools.Add("Overhead");
            if (s.ShowSkyThumbnails) bools.Add("Sky");
            if (s.ShowLiveStackImages) bools.Add("LiveStack");
            if (s.ShowSessionHistory) bools.Add("History");
            if (s.ShowAltitudeChart) bools.Add("Altitude");
            if (s.ShowMinAltitude) bools.Add("MinAlt");
            if (s.ShowTSProgressBars) bools.Add("TSProgress");
            if (s.ShowStarCountCV) bools.Add("StarCV");
            if (s.ShowHFRGraph) bools.Add("Metric");
            if (s.ShowChartAfMarkers) bools.Add("AFMarkers");
            if (s.ShowChartFlipMarkers) bools.Add("FlipMarkers");
            if (s.ShowChartRoofMarkers) bools.Add("RoofMarkers");
            if (s.ShowPerTargetIQ) bools.Add("PerTargetIQ");
            if (s.ShowEquipmentProfile) bools.Add("Equipment");
            if (s.ExpandSectionsDefault) bools.Add("Expand");
            if (s.ReportLightMode) bools.Add("Light");

            return $"detail={s.ReportDetailLevel}, " +
                $"sections=[{string.Join(",", bools)}], " +
                $"chart={s.ChartXAxisMetric}/{s.ChartPrimaryMetric}/{s.ChartSecondaryMetric}, " +
                $"additional=\"{s.AdditionalChartConfigs}\", " +
                $"filters=\"{s.FilterClassifications}\", " +
                $"eqVisible=\"{s.EquipmentVisibleFields}\", " +
                $"eqOverrides=\"{s.EquipmentOverrides}\"";
        }

        private static Dictionary<string, object> SnapshotSettings(NightSummarySettings s) {
            return new Dictionary<string, object> {
                ["ReportDetailLevel"]     = s.ReportDetailLevel,
                ["ReportLightMode"]       = s.ReportLightMode,
                ["ExpandSectionsDefault"] = s.ExpandSectionsDefault,
                ["ShowMoonCurve"]         = s.ShowMoonCurve,
                ["ShowOverheadBreakdown"] = s.ShowOverheadBreakdown,
                ["ShowSkyThumbnails"]     = s.ShowSkyThumbnails,
                ["ShowLiveStackImages"]   = s.ShowLiveStackImages,
                ["ShowSessionHistory"]    = s.ShowSessionHistory,
                ["ShowAltitudeChart"]     = s.ShowAltitudeChart,
                ["ShowMinAltitude"]       = s.ShowMinAltitude,
                ["ShowTSProgressBars"]    = s.ShowTSProgressBars,
                ["ShowStarCountCV"]       = s.ShowStarCountCV,
                ["ShowHFRGraph"]          = s.ShowHFRGraph,
                ["ShowChartAfMarkers"]    = s.ShowChartAfMarkers,
                ["ShowChartFlipMarkers"]  = s.ShowChartFlipMarkers,
                ["ShowChartRoofMarkers"]  = s.ShowChartRoofMarkers,
                ["ShowPerTargetIQ"]       = s.ShowPerTargetIQ,
                ["ShowNextNightPreview"]  = s.ShowNextNightPreview,
                ["ShowEquipmentProfile"]  = s.ShowEquipmentProfile,
                ["TimelineAltitudeDefault"] = s.TimelineAltitudeDefault,
                ["ChartXAxisMetric"]      = s.ChartXAxisMetric,
                ["ChartPrimaryMetric"]    = s.ChartPrimaryMetric,
                ["ChartSecondaryMetric"]  = s.ChartSecondaryMetric,
                ["AdditionalChartConfigs"]= s.AdditionalChartConfigs,
                ["EquipmentVisibleFields"]= s.EquipmentVisibleFields,
                ["FilterClassifications"] = s.FilterClassifications,
                ["FilterTypeOverrides"]   = s.FilterTypeOverrides,
                ["EquipmentOverrides"]    = s.EquipmentOverrides
            };
        }

        private static void RestoreSettings(NightSummarySettings s, Dictionary<string, object> saved) {
            s.ReportDetailLevel     = (int)saved["ReportDetailLevel"];
            s.ReportLightMode       = (bool)saved["ReportLightMode"];
            s.ExpandSectionsDefault = (bool)saved["ExpandSectionsDefault"];
            s.ShowMoonCurve         = (bool)saved["ShowMoonCurve"];
            s.ShowOverheadBreakdown = (bool)saved["ShowOverheadBreakdown"];
            s.ShowSkyThumbnails     = (bool)saved["ShowSkyThumbnails"];
            s.ShowLiveStackImages   = (bool)saved["ShowLiveStackImages"];
            s.ShowSessionHistory    = (bool)saved["ShowSessionHistory"];
            s.ShowAltitudeChart     = (bool)saved["ShowAltitudeChart"];
            s.ShowMinAltitude       = (bool)saved["ShowMinAltitude"];
            s.ShowTSProgressBars    = (bool)saved["ShowTSProgressBars"];
            s.ShowStarCountCV       = (bool)saved["ShowStarCountCV"];
            s.ShowHFRGraph          = (bool)saved["ShowHFRGraph"];
            s.ShowChartAfMarkers    = (bool)(saved.ContainsKey("ShowChartAfMarkers") ? saved["ShowChartAfMarkers"] : true);
            s.ShowChartFlipMarkers  = (bool)(saved.ContainsKey("ShowChartFlipMarkers") ? saved["ShowChartFlipMarkers"] : true);
            s.ShowChartRoofMarkers  = (bool)(saved.ContainsKey("ShowChartRoofMarkers") ? saved["ShowChartRoofMarkers"] : false);
            s.ShowPerTargetIQ       = (bool)saved["ShowPerTargetIQ"];
            s.ShowNextNightPreview  = (bool)saved["ShowNextNightPreview"];
            s.ShowEquipmentProfile  = (bool)saved["ShowEquipmentProfile"];
            s.TimelineAltitudeDefault = (bool)(saved.ContainsKey("TimelineAltitudeDefault") ? saved["TimelineAltitudeDefault"] : true);
            s.ChartXAxisMetric      = (int)saved["ChartXAxisMetric"];
            s.ChartPrimaryMetric    = (int)saved["ChartPrimaryMetric"];
            s.ChartSecondaryMetric  = (int)saved["ChartSecondaryMetric"];
            s.AdditionalChartConfigs= (string)saved["AdditionalChartConfigs"];
            s.EquipmentVisibleFields= (string)saved["EquipmentVisibleFields"];
            s.FilterClassifications = (string)saved["FilterClassifications"];
            s.FilterTypeOverrides   = saved.ContainsKey("FilterTypeOverrides") ? (string)saved["FilterTypeOverrides"] : "";
            s.EquipmentOverrides    = (string)saved["EquipmentOverrides"];
        }

        // Companion-side helper: loads the per-session sidecar JSON as the
        // override dictionary ApplyOverrides expects. Returns an empty dict
        // when the sidecar is missing or malformed — callers then layer the
        // POST body on top of nothing, matching the pre-sidecar behavior.
        //
        // Sidecar is the source of truth for "what settings was this report
        // generated with." On primary, _settings.Current is the user's live
        // NINA settings, so the sidecar mostly just snapshots them; on
        // companion CompanionPluginSettings.Current is a vanilla defaults
        // instance, so seeding from sidecar is the only way the regen
        // reflects user-configured chart/equipment/filter overrides.
        private Dictionary<string, JsonElement>? LoadSidecarAsOverrides(string sessionId) {
            try {
                var path = Path.Combine(reportsDir, $"{sessionId}.settings.json");
                if (!File.Exists(path)) return null;
                var json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                var dict = new Dictionary<string, JsonElement>();
                // Clone each element so it outlives the using-disposed doc.
                foreach (var p in doc.RootElement.EnumerateObject()) {
                    dict[p.Name] = p.Value.Clone();
                }
                return dict;
            } catch (Exception ex) {
                log?.Warn($"LoadSidecarAsOverrides({sessionId}): {ex.Message}");
                return null;
            }
        }

        private static void ApplyOverrides(NightSummarySettings s, Dictionary<string, JsonElement> overrides) {
            if (overrides == null) return;
            foreach (var kv in overrides) {
                switch (kv.Key) {
                    case "reportDetailLevel":     s.ReportDetailLevel     = kv.Value.GetInt32(); break;
                    case "reportLightMode":        s.ReportLightMode       = kv.Value.GetBoolean(); break;
                    case "expandSectionsDefault":  s.ExpandSectionsDefault = kv.Value.GetBoolean(); break;
                    case "showMoonCurve":          s.ShowMoonCurve         = kv.Value.GetBoolean(); break;
                    case "showOverheadBreakdown":  s.ShowOverheadBreakdown = kv.Value.GetBoolean(); break;
                    case "showSkyThumbnails":      s.ShowSkyThumbnails     = kv.Value.GetBoolean(); break;
                    case "showLiveStackImages":    s.ShowLiveStackImages   = kv.Value.GetBoolean(); break;
                    case "showSessionHistory":     s.ShowSessionHistory    = kv.Value.GetBoolean(); break;
                    case "showAltitudeChart":      s.ShowAltitudeChart     = kv.Value.GetBoolean(); break;
                    case "showMinAltitude":        s.ShowMinAltitude       = kv.Value.GetBoolean(); break;
                    case "showTSProgressBars":     s.ShowTSProgressBars    = kv.Value.GetBoolean(); break;
                    case "showStarCountCV":        s.ShowStarCountCV       = kv.Value.GetBoolean(); break;
                    case "showHFRGraph":           s.ShowHFRGraph          = kv.Value.GetBoolean(); break;
                    case "showChartAfMarkers":     s.ShowChartAfMarkers    = kv.Value.GetBoolean(); break;
                    case "showChartFlipMarkers":   s.ShowChartFlipMarkers  = kv.Value.GetBoolean(); break;
                    case "showChartRoofMarkers":   s.ShowChartRoofMarkers  = kv.Value.GetBoolean(); break;
                    case "showPerTargetIQ":        s.ShowPerTargetIQ       = kv.Value.GetBoolean(); break;
                    case "showEquipmentProfile":   s.ShowEquipmentProfile  = kv.Value.GetBoolean(); break;
                    case "timelineAltitudeDefault": s.TimelineAltitudeDefault = kv.Value.GetBoolean(); break;
                    case "chartXAxisMetric":       s.ChartXAxisMetric      = kv.Value.GetInt32(); break;
                    case "chartPrimaryMetric":     s.ChartPrimaryMetric    = kv.Value.GetInt32(); break;
                    case "chartSecondaryMetric":   s.ChartSecondaryMetric  = kv.Value.GetInt32(); break;
                    case "additionalChartConfigs": s.AdditionalChartConfigs= kv.Value.GetString(); break;
                    case "equipmentVisibleFields": s.EquipmentVisibleFields= kv.Value.GetString(); break;
                    case "filterClassifications":  s.FilterClassifications = kv.Value.GetString(); break;
                    case "filterTypeOverrides":    s.FilterTypeOverrides   = kv.Value.GetString(); break;
                    case "equipmentOverrides":     s.EquipmentOverrides    = kv.Value.GetString(); break;
                }
            }
        }

        // 10MB cap on POST bodies — keeps a malicious LAN client (or future Phase 2
        // public surface) from OOMing the server with an unbounded ReadToEndAsync.
        private const int MaxRequestBodyBytes = 10 * 1024 * 1024;

        // Reads the request body up to MaxRequestBodyBytes. Writes 413 + done callback
        // and returns null if Content-Length advertises overflow or the unknown-length
        // body exceeds the cap mid-read. Callers must early-return on null.
        private static async Task<string> ReadBodyCappedAsync(
            TcpHttpRequest req, TcpHttpResponse res, Action<int, string> done) {
            if (req.ContentLength64 > MaxRequestBodyBytes) {
                await WriteJson(res, 413, new { error = "Request body too large" });
                done?.Invoke(413, $"body {req.ContentLength64} > cap {MaxRequestBodyBytes}");
                return null;
            }
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
            if (req.ContentLength64 >= 0) {
                return await reader.ReadToEndAsync();
            }
            // Unknown length (chunked) — read in chunks and abort if we go over the cap.
            var buf = new char[16 * 1024];
            var sb = new StringBuilder();
            int total = 0;
            int n;
            while ((n = await reader.ReadAsync(buf, 0, buf.Length)) > 0) {
                total += n;
                if (total > MaxRequestBodyBytes) {
                    await WriteJson(res, 413, new { error = "Request body too large" });
                    done?.Invoke(413, $"body exceeded cap {MaxRequestBodyBytes}");
                    return null;
                }
                sb.Append(buf, 0, n);
            }
            return sb.ToString();
        }

        // ── Response Helpers ──────────────────────────────────────────────────

        // 302 redirect with an empty body. Used by the companion setup flow
        // to bounce / ↔ /setup based on IsComplete state.
        private static Task Redirect(TcpHttpResponse res, string location, Action<int, string> done, string traceMsg) {
            res.StatusCode = 302;
            res.Headers.Add("Location", location);
            done?.Invoke(302, traceMsg);
            return Task.CompletedTask;
        }

        private static async Task WriteJson(TcpHttpResponse res, int status, object data) {
            res.StatusCode = status;
            res.ContentType = "application/json; charset=utf-8";
            res.Headers.Add("Access-Control-Allow-Origin", "*");
            var json = JsonSerializer.Serialize(data, JsonOpts);
            var bytes = Encoding.UTF8.GetBytes(json);
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            res.Close();
        }

        private static async Task WriteJsonRaw(TcpHttpResponse res, int status, string json) {
            res.StatusCode = status;
            res.ContentType = "application/json; charset=utf-8";
            res.Headers.Add("Access-Control-Allow-Origin", "*");
            var bytes = Encoding.UTF8.GetBytes(json);
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            res.Close();
        }

        private static async Task WriteHtml(TcpHttpResponse res, int status, string html) {
            res.StatusCode = status;
            res.ContentType = "text/html; charset=utf-8";
            res.Headers.Add("Cache-Control", "no-cache, no-store, must-revalidate");
            res.Headers.Add("Pragma", "no-cache");
            var bytes = Encoding.UTF8.GetBytes(html);
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            res.Close();
        }

        // Cacheable-but-revalidated HTML: the browser keeps its copy and asks
        // "still this ETag?" on every load, so an unchanged page costs one round
        // trip and no body. Returns true when a 304 was sent (nothing more to do).
        // The small header icon as a data URI, for LegacyReportIcon. Null if the
        // asset is missing, in which case reports are served unchanged.
        private string _smallIconDataUri;
        private string SmallIconDataUri() {
            if (_smallIconDataUri != null) return _smallIconDataUri;
            var bytes = _webAssets.ReadAsync(AssetNames.HeaderIcon).GetAwaiter().GetResult();
            if (bytes == null || bytes.Length == 0) return null;
            return _smallIconDataUri = "data:image/png;base64," + Convert.ToBase64String(bytes);
        }

        // Content version of a report as served. "s2": bump when the served
        // transformation changes (s2 = legacy header icon swap).
        private string ReportVersion(FileInfo reportFile) => string.Format(
            System.Globalization.CultureInfo.InvariantCulture, "{0:x}-{1:x}-{2}-s2",
            reportFile.LastWriteTimeUtc.Ticks, reportFile.Length,
            Uri.EscapeDataString(_settings.PluginVersion ?? ""));

        private static bool TryNotModified(TcpHttpRequest req, TcpHttpResponse res, string etag) {
            res.Headers["Cache-Control"] = "no-cache";
            res.Headers["ETag"] = etag;
            if (req != null && req.Headers.TryGetValue("If-None-Match", out var inm)
                && HttpCaching.IfNoneMatchMatches(inm, etag)) {
                res.StatusCode = 304;
                res.Close();
                return true;
            }
            return false;
        }

        private static async Task WriteRevalidatedHtml(TcpHttpResponse res, string html) {
            res.StatusCode = 200;
            res.ContentType = "text/html; charset=utf-8";
            var bytes = Encoding.UTF8.GetBytes(html);
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            res.Close();
        }

        private static string ContentEtag(string text) {
            var hash = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(text));
            return "\"" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant() + "\"";
        }

        // ── Stats Summary ──────────────────────────────────────────────────────

        private async Task HandleGetStatsSummary(TcpHttpResponse res, Action<int, string> done) {
            if (!File.Exists(dbPath)) {
                await WriteJson(res, 200, new {
                    totalSessions = 0, totalIntegrationHours = 0.0, totalImages = 0,
                    targetCount = 0, firstSession = (string)null, lastSession = (string)null
                });
                done?.Invoke(200, "empty (no db)");
                return;
            }

            var summary = DbMemo("stats-summary", () => {
                var sessions = DbSessions();
                double totalIntegration = 0;
                int totalImages = 0;
                var allTargets = new HashSet<string>();

                foreach (var s in sessions) {
                    var images = DbImages(s.SessionId);
                    var lights = images.Where(i => string.IsNullOrEmpty(i.ImageType) || i.ImageType == "LIGHT").ToList();
                    totalImages += lights.Count(i => i.CountsAsAccepted);
                    totalIntegration += lights.Where(i => i.CountsAsAccepted).Sum(i => i.ExposureDuration);
                    foreach (var t in lights.Where(i => !string.IsNullOrEmpty(i.TargetName)).Select(i => i.TargetName))
                        allTargets.Add(t);
                }

                if (sessions.Count == 0) log?.Warn("Stats summary: 0 sessions in DB");
                return new StatsSummary {
                    totalSessions = sessions.Count,
                    totalIntegrationHours = Math.Round(totalIntegration / 3600.0, 1),
                    totalImages = totalImages,
                    targetCount = allTargets.Count,
                    firstSession = sessions.Count > 0 ? sessions.Last().SessionStart.ToString("o") : null,
                    lastSession = sessions.Count > 0 ? sessions.First().SessionStart.ToString("o") : null
                };
            });
            await WriteJson(res, 200, summary);
            done?.Invoke(200, $"{summary.totalSessions} sessions, {summary.targetCount} targets");
        }

        private sealed class StatsSummary {
            public int totalSessions { get; set; }
            public double totalIntegrationHours { get; set; }
            public int totalImages { get; set; }
            public int targetCount { get; set; }
            public string firstSession { get; set; }
            public string lastSession { get; set; }
        }

        // ── Tailscale Detection ──────────────────────────────────────────────────

        private static string GetTailscaleUrl(int port) {
            try {
                var psi = new System.Diagnostics.ProcessStartInfo {
                    FileName = "tailscale",
                    Arguments = "ip -4",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                var ip = proc.StandardOutput.ReadToEnd().Trim();
                proc.WaitForExit(3000);
                if (proc.ExitCode == 0 && !string.IsNullOrEmpty(ip) && ip.StartsWith("100.")) {
                    return $"http://{ip}:{port}";
                }
            } catch {
                // Tailscale not installed or not running — silently ignore
            }
            return null;
        }

        // ── ZeroTier Detection ───────────────────────────────────────────────────

        private static string GetZeroTierUrl(int port) {
            try {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()) {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (!nic.Name.Contains("ZeroTier") && !nic.Description.Contains("ZeroTier")) continue;
                    foreach (var addr in nic.GetIPProperties().UnicastAddresses) {
                        if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            return $"http://{addr.Address}:{port}";
                    }
                }
            } catch {
                // ZeroTier not installed or not running — silently ignore
            }
            return null;
        }

        // ── Dashboard HTML (from embedded resources) ──────────────────────────

        private string GetDashboardHtml() {
            if (cachedDashboardHtml != null && !_webAssets.HotReload) return cachedDashboardHtml;

            try {
                var html = ReadAssetText("dashboard.html");
                var css  = ReadAssetText("flatpickr.min.css") + "\n" + ReadAssetText("dashboard.css");
                var js   = ReadAssetText("flatpickr.min.js")  + "\n" + ReadAssetText("dashboard.js");
                // AssetNames.HeaderIcon, not the brand master: this is inlined as a
                // base64 data URI into every dashboard HTML response and rendered at
                // 48px (22px on mobile), so the master's ~600 KB would be ~800 KB of
                // base64 paid on every page load for pixels nobody sees.
                var iconBytes = _webAssets.ReadAsync(AssetNames.HeaderIcon).GetAwaiter().GetResult();
                var iconBase64 = iconBytes != null
                    ? "data:image/png;base64," + Convert.ToBase64String(iconBytes)
                    : "";
                // {{READONLY_ATTR}} → ' data-readonly="true"' on the <html> element when
                // this is a read-only mirror; empty otherwise. Lets CSS hide destructive UI
                // (regenerate, project-stats edits) via [data-readonly] selector without any
                // JS race on initial paint, and lets dashboard.js branch on the attribute
                // when truly needed.
                cachedDashboardHtml = html
                    .Replace("{{STYLES}}", css)
                    .Replace("{{SCRIPTS}}", js)
                    .Replace("{{ICON}}", iconBase64)
                    .Replace("{{VERSION}}", _settings.PluginVersion ?? "")
                    .Replace("{{READONLY_ATTR}}", _readOnly ? " data-readonly=\"true\"" : "");
            } catch (Exception ex) {
                _external.Error($"NightSummary: Failed to load dashboard resources. {ex.Message}");
                cachedDashboardHtml = "<!DOCTYPE html><html><body><h1>Dashboard failed to load</h1>" +
                    "<p>Check the NINA log for details.</p></body></html>";
            }

            return cachedDashboardHtml;
        }

        private string ReadAssetText(string name) {
            var bytes = _webAssets.ReadAsync(name).GetAwaiter().GetResult();
            if (bytes == null) throw new FileNotFoundException($"Web asset '{name}' not found");
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
    }
}
