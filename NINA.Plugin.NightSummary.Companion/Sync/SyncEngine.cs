using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NINA.Plugin.NightSummary.Companion.Adapters;
using NINA.Plugin.NightSummary.Dashboard.Abstractions;

namespace NINA.Plugin.NightSummary.Companion.Sync;

// Pulls a fresh copy of nightsummary.sqlite + the schedulerdb (when present) +
// the reports/ tree from the NINA machine into the companion's data dir.
//
// Order of operations (matches COMPANION_PLAN.md):
//   1. /api/health                           reachable + schema-compat check
//   2. /api/export/manifest                  full file list (used for orphan reconcile)
//   3. /api/export/reports?since=lastMtime   incremental zip → extract over reports/
//   4. /api/export/database                  VACUUM INTO snapshot → keep what it would drop
//                                            (HistoryKeeper) → atomic replace
//   5. /api/export/ts-database               same; 404 = skip
//   6. orphan delete                         files in local manifest but not remote
//   7. write last_synced.json
public sealed class SyncEngine {

    private readonly RigConfig _rig;
    private readonly int _dashboardPort;
    private readonly CompanionPaths _paths;
    private readonly IDashboardLogger _log;

    // Rig name prefix on every log line — the logs dir is shared across all rigs
    // (per the multi-rig design), so the tag is how you tell whose sync is whose.
    private string Tag => string.IsNullOrEmpty(_rig.Name) ? "" : "[" + _rig.Name + "] ";
    private readonly object _httpGate = new();
    private HttpClient _http;
    private readonly bool _externalHttp;

    // Server emits camelCase JSON; one shared reader instead of allocating fresh
    // options at every manifest deserialize.
    private static readonly JsonSerializerOptions ManifestJson =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // A download that delivers no bytes for this long is abandoned. A rig that
    // drops off the network mid-transfer never closes the connection, and
    // HttpClient.Timeout stops applying once the response headers have arrived
    // (we read bodies with ResponseHeadersRead), so without this guard the body
    // read waits forever. Every later sync then joins the stuck one in
    // CompanionController.TriggerSyncAsync, and the companion silently stops
    // updating (2026-11-03: three days with no sync on a long-running companion).
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromMinutes(2);

    // Upper bound on one whole sync: a backstop for anything the stall guard
    // cannot see, such as a connection that trickles a byte at a time. Generous
    // on purpose, so a first full pull over a slow link still finishes.
    internal TimeSpan SyncDeadline { get; set; } = TimeSpan.FromHours(2);

    // Canonical multi-rig ctor: one engine per paired rig. dashboardPort is the
    // companion's own listener port, advertised so the primary learns the push
    // URL — it's a companion-global value, not per-rig.
    public SyncEngine(RigConfig rig, int dashboardPort, CompanionPaths paths, IDashboardLogger log, HttpClient? http = null) {
        _rig           = rig;
        _dashboardPort = dashboardPort;
        _paths         = paths;
        _log           = log;
        _externalHttp  = http != null;
        _http          = http ?? BuildHttp(rig, dashboardPort);
    }

    // Single-rig convenience: drives the first rig. Used by the `sync` CLI path
    // and the existing test suite. Multi-rig serve constructs one engine per rig
    // via the ctor above.
    public SyncEngine(CompanionConfig config, CompanionPaths paths, IDashboardLogger log, HttpClient? http = null)
        : this(config.EnsureFirstRig(), config.Port, paths, log, http) { }

    private static HttpClient BuildHttp(RigConfig rig, int dashboardPort) {
        // Decompression matters for the thumbnail manifest: several MB of JSON on
        // every sync once a rig has a season of frames. Exports are never compressed.
        var handler = new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.GZip };
        var c = new HttpClient(handler) { BaseAddress = new Uri(rig.ResolvedNinaUrl()) };
        // One connection per request. A pooled connection to a rig that lost power
        // accepts the next request and then never answers, for as long as c.Timeout.
        c.DefaultRequestHeaders.ConnectionClose = true;
        c.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", rig.Nina.PairingToken ?? "");
        // Advertise our own dashboard port on every request so the primary
        // can auto-detect the reachable push URL (no manual entry needed in
        // NS Options). Pairs with TcpHttpRequest.CompanionDashboardPort +
        // RequireCompanionAuth.UpdatePushUrlFromRequest on the primary.
        c.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-Companion-Dashboard-Port", dashboardPort.ToString());
        c.Timeout = TimeSpan.FromMinutes(30);
        return c;
    }

    // Hot-reload after the user edits config in the dashboard. Swap the live
    // HttpClient — in-flight calls keep using the old one until they finish;
    // next call uses the new one. We deliberately don't dispose the old client
    // because in-flight requests still hold the reference; let the GC collect
    // it when nothing's using it. No-op when the engine was constructed with
    // an externally owned HttpClient — that owner controls its lifecycle.
    public void Reconfigure() {
        if (_externalHttp) return;
        var fresh = BuildHttp(_rig, _dashboardPort);
        lock (_httpGate) { _http = fresh; }
    }

    // Live progress callback, set by the controller. Invoked on phase changes
    // and periodically during the big streamed downloads so the setup wizard can
    // show a moving indicator. Null = nobody's listening (e.g. CLI sync).
    public Action<CompanionSyncProgress>? OnProgress { get; set; }

    // User-facing phases the wizard counts through. Kept coarse on purpose — the
    // engine has ~11 internal steps, but the user only cares about the big ones.
    private const int TotalPhases = 5;

    private void Report(int step, string phase, long bytes = 0, string? detail = null) {
        try { OnProgress?.Invoke(new CompanionSyncProgress(phase, step, TotalPhases, bytes, detail)); }
        catch { /* progress is best-effort — never let it break a sync */ }
    }

    // CopyToAsync that emits byte progress for the current phase every ~512 KB.
    // Used for every streamed download body so a multi-minute pull doesn't look
    // frozen on a single phase label. Each read must deliver data within
    // StallTimeout or the download is abandoned (see StallTimeout). A null phase
    // skips progress reporting but keeps the stall guard.
    private async Task CopyWithProgressAsync(System.IO.Stream src, System.IO.Stream dst,
                                             int step, string? phase, CancellationToken ct) {
        var buffer = new byte[81920];
        long total = 0, lastReport = 0;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true) {
            stall.CancelAfter(StallTimeout);   // restarts the timer for this read
            int read;
            try {
                read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), stall.Token);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                throw new TimeoutException(
                    $"no data from the rig for {StallTimeout.TotalSeconds:0} s after {total} bytes" +
                    $" ({phase ?? "download"}); connection abandoned");
            }
            if (read == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            total += read;
            if (phase != null && total - lastReport >= 524288) { Report(step, phase, total); lastReport = total; }
        }
        if (phase != null) Report(step, phase, total);
    }

    public sealed record SyncResult(
        bool Reachable,
        bool Success,
        string? Error,
        long DbBytes,
        long TsDbBytes,
        int FilesAdded,
        int FilesUpdated,
        int FilesDeleted,
        int ThumbsAdded,
        int ThumbsUpdated,
        int ThumbsDeleted,
        string? PrimaryVersion);

    public async Task<SyncResult> SyncAsync(CancellationToken ct = default) {
        _paths.EnsureExists();
        var statePath = Path.Combine(_paths.DataDir, "last_synced.json");
        var state = SyncState.Load(statePath);
        state.LastAttemptUtc = DateTime.UtcNow;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SyncDeadline);
        var syncCt = deadline.Token;

        try {
            // 1 — Reachability + schema check
            Report(1, "Connecting to your imaging rig");
            var (reachable, primaryVersion, primarySchema) = await CheckHealthAsync(syncCt);
            state.PrimaryVersion = primaryVersion;
            state.PrimarySchema  = primarySchema;
            if (!reachable) {
                state.LastError = "primary unreachable";
                state.Save(statePath);
                _log.Warn($"{Tag}Sync: primary unreachable at {_rig.ResolvedNinaUrl()}");
                return new SyncResult(false, false, "primary unreachable", 0, 0, 0, 0, 0, 0, 0, 0, null);
            }

            // 2 — Full remote manifest (used for orphan reconcile)
            var manifest = await FetchManifestAsync(since: null, syncCt);
            _log.Info($"{Tag}Sync: remote manifest reports {manifest.Files.Length} file(s)");

            // 3 — Incremental reports zip
            Report(2, "Downloading reports");
            var (added, updated) = await PullReportsZipAsync(state.LastReportMtimeUtc, syncCt, 2, "Downloading reports");

            // 4 — Main DB
            Report(3, "Downloading database");
            var dbBytes = await PullSqliteAsync("/api/export/database", _paths.DatabasePath, syncCt, 3, "Downloading database");

            // 5 — TS DB (optional)
            var tsBytes = await TryPullSqliteAsync("/api/export/ts-database", _paths.TsDatabasePath, syncCt, 3, "Downloading database");

            // 6a — Reports orphan reconcile (only when manifest is non-empty — never nuke on bad response)
            int deleted = manifest.Files.Length > 0
                ? DeleteOrphans(manifest)
                : 0;

            // 5b — Tonight's Preview cache. Primary serves a snapshot of its
            // tonight-preview-cache.json so the companion can render the Stats
            // → Tonight tab without trying to hit the primary's TS API (which
            // listens on the primary's loopback in NINA's process and is
            // unreachable from the companion's network). 404 = primary has no
            // cache yet (no human loaded Tonight + no proactive refresh has
            // run). Best-effort — sync continues on failure.
            try {
                await TryPullTonightCacheAsync(syncCt);
            } catch (Exception ex) {
                _log.Warn($"{Tag}Sync: tonight cache pull skipped — {ex.Message}");
            }

            // 6b — Thumbs: separate manifest + zip + orphan pass. Primary may
            // not have raw thumbnails enabled (older sessions, feature off) — the
            // server returns an empty manifest/zip in that case and we no-op.
            Report(4, "Downloading thumbnails");
            var thumbsManifest = await FetchThumbsManifestAsync(since: null, syncCt);
            _log.Info($"{Tag}Sync: remote thumbs manifest reports {thumbsManifest.Files.Length} file(s)");
            var (tAdded, tUpdated) = await PullThumbsZipAsync(state.LastThumbMtimeUtc, syncCt, 4, "Downloading thumbnails");
            int tDeleted = thumbsManifest.Files.Length > 0
                ? DeleteThumbOrphans(thumbsManifest)
                : 0;

            // 7 — Persist
            Report(5, "Finishing up");
            if (MaxMtimeUtc(manifest) is { } maxMtime) state.LastReportMtimeUtc = maxMtime;
            if (MaxMtimeUtc(thumbsManifest) is { } maxThumbMtime) state.LastThumbMtimeUtc = maxThumbMtime;
            state.LastSuccessUtc = DateTime.UtcNow;
            state.LastError      = null;
            state.Save(statePath);

            _log.Info($"{Tag}Sync: ok — db={dbBytes}B ts={tsBytes}B reports added={added} updated={updated} deleted={deleted}" +
                      $" thumbs added={tAdded} updated={tUpdated} deleted={tDeleted}");
            return new SyncResult(true, true, null, dbBytes, tsBytes, added, updated, deleted,
                                  tAdded, tUpdated, tDeleted, primaryVersion);

        } catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested) {
            var msg = $"sync took longer than {SyncDeadline.TotalMinutes:0.#} min and was abandoned";
            state.LastError = msg;
            state.Save(statePath);
            _log.Warn($"{Tag}Sync: {msg}");
            return new SyncResult(true, false, msg, 0, 0, 0, 0, 0, 0, 0, 0, null);
        } catch (Exception ex) {
            state.LastError = ex.Message;
            state.Save(statePath);
            _log.Error($"{Tag}Sync failed", ex);
            return new SyncResult(true, false, ex.Message, 0, 0, 0, 0, 0, 0, 0, 0, null);
        }
    }

    // ── Step 1: health ──────────────────────────────────────────────────────

    public async Task<(bool reachable, string? version, int? schema)> CheckHealthAsync(CancellationToken ct) {
        try {
            using var resp = await _http.GetAsync("/api/health", ct);
            if (!resp.IsSuccessStatusCode) return (false, null, null);
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var version = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            int? schema = doc.RootElement.TryGetProperty("schemaVersion", out var s) && s.ValueKind == JsonValueKind.Number
                ? s.GetInt32() : null;
            return (true, version, schema);
        } catch (Exception ex) {
            _log.Debug($"health check failed: {ex.Message}");
            return (false, null, null);
        }
    }

    // ── Step 2: manifest ────────────────────────────────────────────────────

    private Task<ManifestResponse> FetchManifestAsync(DateTime? since, CancellationToken ct) =>
        FetchManifestFromAsync("/api/export/manifest", since, allow404: false, ct);

    // Shared manifest fetch for both the reports and thumbs endpoints. allow404
    // lets the thumbs caller treat a primary that predates the endpoint as "empty"
    // instead of throwing.
    private async Task<ManifestResponse> FetchManifestFromAsync(string endpoint, DateTime? since,
                                                                bool allow404, CancellationToken ct) {
        var url = endpoint;
        if (since.HasValue) url += "?since=" + Uri.EscapeDataString(since.Value.ToString("o"));
        using var resp = await _http.GetAsync(url, ct);
        if (allow404 && resp.StatusCode == System.Net.HttpStatusCode.NotFound) {
            _log.Info($"{Tag}Sync: {endpoint} → 404 (primary predates this endpoint)");
            return new ManifestResponse();
        }
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<ManifestResponse>(json, ManifestJson) ?? new ManifestResponse();
    }

    // ── Step 3: reports zip ─────────────────────────────────────────────────

    private Task<(int added, int updated)> PullReportsZipAsync(DateTime? since, CancellationToken ct,
                                                              int step, string phase) =>
        PullZipAsync("/api/export/reports", _paths.ReportsDir, "ns-companion",
                     since, skipOn404: false, ct, step, phase);

    // Shared zip pull for the reports and thumbs trees: stream the (optionally
    // incremental) zip to a temp file, then extract each entry into rootDir with
    // path-traversal sanitisation, preserving the server's last-write time.
    // skipOn404 lets the thumbs caller no-op against a primary that predates the
    // endpoint; reports treat 404 as a hard error.
    private async Task<(int added, int updated)> PullZipAsync(string endpoint, string root, string tempPrefix,
                                                              DateTime? since, bool skipOn404,
                                                              CancellationToken ct, int step, string phase) {
        if (string.IsNullOrEmpty(root)) return (0, 0);

        var url = endpoint;
        if (since.HasValue) url += "?since=" + Uri.EscapeDataString(since.Value.ToString("o"));

        var tempZip = Path.Combine(Path.GetTempPath(), $"{tempPrefix}-{Guid.NewGuid():N}.zip");
        try {
            using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)) {
                if (skipOn404 && resp.StatusCode == System.Net.HttpStatusCode.NotFound) return (0, 0);
                resp.EnsureSuccessStatusCode();
                using var src = await resp.Content.ReadAsStreamAsync(ct);
                using var dst = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None,
                                               81920, useAsync: true);
                await CopyWithProgressAsync(src, dst, step, phase, ct);
            }

            Directory.CreateDirectory(root);
            int added = 0, updated = 0;
            using var fs = new FileStream(tempZip, FileMode.Open, FileAccess.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries) {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                var safeRel = SanitizeRelativePath(entry.FullName);
                if (safeRel == null) {
                    _log.Warn($"{Tag}Sync: skipping suspicious zip entry '{entry.FullName}'");
                    continue;
                }
                var dest = Path.Combine(root, safeRel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                bool existed = File.Exists(dest);
                using (var es = entry.Open())
                using (var ds = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None)) {
                    await es.CopyToAsync(ds, ct);
                }
                // Counterpart to entry.LastWriteTime = info.LastWriteTime on the server
                // — DOS-time stored as local wall-clock, so write back as local.
                File.SetLastWriteTime(dest, entry.LastWriteTime.DateTime);
                if (existed) updated++; else added++;
            }
            return (added, updated);
        } finally {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    // Refuses zip entries that try to escape the reports dir via "..", absolute
    // paths, or drive-rooted names. Returns the rel path unchanged on success.
    private static string? SanitizeRelativePath(string entryName) {
        var normalized = entryName.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal)) return null;
        if (Path.IsPathRooted(normalized)) return null;
        foreach (var part in normalized.Split('/')) {
            if (part == ".." || part == ".") return null;
        }
        return normalized;
    }

    // ── Step 4 & 5: SQLite snapshots ────────────────────────────────────────

    // Asks for a database and offers the hash of the copy already here, so the rig
    // can answer 304 when it would send the same bytes. The hash is taken from the
    // file itself, never remembered: a missing, damaged or edited copy simply does
    // not match and is downloaded again. Older plugins ignore the header.
    private async Task<HttpResponseMessage> GetUnlessUnchangedAsync(string url, string destPath, CancellationToken ct) {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        try {
            if (File.Exists(destPath)) {
                using var local = new FileStream(destPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                                                 81920, useAsync: true);
                var hash = await System.Security.Cryptography.SHA256.HashDataAsync(local, ct);
                request.Headers.TryAddWithoutValidation("If-None-Match", "\"" + Convert.ToHexString(hash) + "\"");
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            _log.Debug($"{Tag}Sync: could not hash {Path.GetFileName(destPath)}, downloading it: {ex.Message}");
        }
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private bool IsUnchanged(HttpResponseMessage resp, string url) {
        if (resp.StatusCode != System.Net.HttpStatusCode.NotModified) return false;
        _log.Info($"{Tag}Sync: {url} unchanged, download skipped");
        return true;
    }

    private async Task<long> PullSqliteAsync(string url, string destPath, CancellationToken ct,
                                             int step, string phase) {
        var temp = destPath + ".incoming";
        try {
            using (var resp = await GetUnlessUnchangedAsync(url, destPath, ct)) {
                if (IsUnchanged(resp, url)) return new FileInfo(destPath).Length;
                resp.EnsureSuccessStatusCode();
                using var src = await resp.Content.ReadAsStreamAsync(ct);
                using var dst = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                                               81920, useAsync: true);
                await CopyWithProgressAsync(src, dst, step, phase, ct);
            }
            HistoryKeeper.KeepSessionsMissingFrom(temp, _paths, _log, ct);
            // Atomic replace — never leave a half-written DB at the canonical path
            if (File.Exists(destPath)) File.Replace(temp, destPath, destPath + ".bak", ignoreMetadataErrors: true);
            else                       File.Move(temp, destPath);
            return new FileInfo(destPath).Length;
        } catch {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private async Task<long> TryPullSqliteAsync(string url, string destPath, CancellationToken ct,
                                                int step, string phase) {
        try {
            using var resp = await GetUnlessUnchangedAsync(url, destPath, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) {
                _log.Info($"{Tag}Sync: {url} → 404 (skipping; primary has no TS DB)");
                return 0;
            }
            if (IsUnchanged(resp, url)) return new FileInfo(destPath).Length;
            resp.EnsureSuccessStatusCode();
            // Stream into temp then atomic replace, same as PullSqliteAsync but with the
            // already-fetched response so we don't double-request.
            var temp = destPath + ".incoming";
            try {
                using (var src = await resp.Content.ReadAsStreamAsync(ct))
                using (var dst = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                                                81920, useAsync: true)) {
                    await CopyWithProgressAsync(src, dst, step, phase, ct);
                }
                if (File.Exists(destPath)) File.Replace(temp, destPath, destPath + ".bak", ignoreMetadataErrors: true);
                else                       File.Move(temp, destPath);
                return new FileInfo(destPath).Length;
            } catch {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
        } catch (HttpRequestException ex) {
            _log.Warn($"{Tag}Sync: {url} failed ({ex.Message}); continuing without TS DB");
            return 0;
        }
    }

    // Pulls the primary's tonight-preview-cache.json into the companion's data
    // dir. Atomic write via temp + replace. 404 = no cache yet, returns 0 (not
    // an error). The dashboard's HandleGetTonightPreview short-circuits to this
    // file in companion mode so Tonight tab renders without the unreachable
    // live TS API call. Side effect on the primary: stale cache triggers a
    // background TS refresh server-side, so the NEXT companion sync gets fresh
    // data even if no human ever loads Tonight on the primary.
    private async Task<long> TryPullTonightCacheAsync(CancellationToken ct) {
        var url = "/api/export/tonight-cache";
        try {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) {
                _log.Info($"{Tag}Sync: {url} → 404 (primary has no cache yet — will populate on next sync)");
                return 0;
            }
            resp.EnsureSuccessStatusCode();
            var destPath = Path.Combine(_paths.DataDir, "tonight-preview-cache.json");
            var temp = destPath + ".incoming";
            try {
                using (var src = await resp.Content.ReadAsStreamAsync(ct))
                using (var dst = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                                                81920, useAsync: true)) {
                    await CopyWithProgressAsync(src, dst, 0, null, ct);
                }
                if (File.Exists(destPath)) File.Replace(temp, destPath, null, ignoreMetadataErrors: true);
                else                       File.Move(temp, destPath);
                var bytes = new FileInfo(destPath).Length;
                _log.Info($"{Tag}Sync: tonight cache pulled ({bytes} bytes)");
                return bytes;
            } catch {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
        } catch (HttpRequestException ex) {
            _log.Warn($"{Tag}Sync: {url} failed ({ex.Message}); continuing without tonight cache");
            return 0;
        }
    }

    // ── Step 6: orphan reconcile ────────────────────────────────────────────

    // The rig removes a session's report and live stacks only together with the session. When they
    // are gone but the session is still in its database, the rig lost them, for example after a
    // reinstall with only the database put back, and the ones here are the last.
    private int DeleteOrphans(ManifestResponse remote) {
        var sessions = HistoryKeeper.SessionsIn(_paths);
        if (sessions == null) {
            _log.Warn($"{Tag}Sync: could not read the synced database, so no reports were cleaned up this time");
            return 0;
        }
        return DeleteOrphansIn(_paths.ReportsDir, remote, "orphan",
                               keep: rel => sessions.Contains(HistoryKeeper.SessionOfReportFile(rel)));
    }

    // Deletes local files under root that the remote manifest no longer lists, then
    // prunes the empty dirs left behind. Shared by the reports and thumbs trees;
    // label only varies the warning text. No-op on a missing/empty root.
    private int DeleteOrphansIn(string? root, ManifestResponse remote, string label, Func<string, bool>? keep = null) {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return 0;

        var remotePaths = new HashSet<string>(
            remote.Files.Select(f => Normalize(f.Path)),
            StringComparer.OrdinalIgnoreCase);

        int deleted = 0;
        foreach (var local in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) {
            var rel = Path.GetRelativePath(root, local).Replace('\\', '/');
            if (!remotePaths.Contains(rel) && keep?.Invoke(rel) != true) {
                try { File.Delete(local); deleted++; }
                catch (Exception ex) { _log.Warn($"{Tag}Sync: could not delete {label} '{rel}': {ex.Message}"); }
            }
        }
        // Best-effort prune empty subdirs created by deletes
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                                     .OrderByDescending(d => d.Length)) {
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch { /* ignore */ }
        }
        return deleted;
    }

    private static string Normalize(string p) => p.Replace('\\', '/').TrimStart('/');

    // Newest file mtime in a manifest as UTC, or null when the manifest is empty —
    // the high-water mark stored in sync state to drive the next incremental pull.
    private static DateTime? MaxMtimeUtc(ManifestResponse manifest) =>
        manifest.Files.Length > 0 ? manifest.Files.Max(f => f.Mtime).ToUniversalTime() : null;

    // ── Step 6b: thumbnail tree (manifest + zip + orphan) ───────────────────
    //
    // Thumbnails ride the same manifest/zip/orphan helpers as reports, against
    // the separate thumbs endpoints and rooted at ThumbsRoot so the two orphan
    // passes can never touch each other's tree. Thumbs tolerate a 404 (primary
    // predates the endpoint, or raw thumbnails disabled) — reports don't.

    private Task<ManifestResponse> FetchThumbsManifestAsync(DateTime? since, CancellationToken ct) =>
        FetchManifestFromAsync("/api/export/thumbs-manifest", since, allow404: true, ct);

    private Task<(int added, int updated)> PullThumbsZipAsync(DateTime? since, CancellationToken ct,
                                                             int step, string phase) =>
        PullZipAsync("/api/export/thumbs", _paths.ThumbsRoot, "ns-companion-thumbs",
                     since, skipOn404: true, ct, step, phase);

    private int DeleteThumbOrphans(ManifestResponse remote) =>
        DeleteOrphansIn(_paths.ThumbsRoot, remote, "orphan thumb");
}
