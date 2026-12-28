using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using NINA.Plugin.NightSummary.Companion.Adapters;
using NINA.Plugin.NightSummary.Dashboard.Abstractions;

namespace NINA.Plugin.NightSummary.Companion.Sync;

// The companion mirrors the rig, so a session the rig no longer has disappears here too.
// That is right when the user deleted it, and a disaster after the telescope PC was rebuilt
// or put back from an old backup: this copy may then be the only one left.
//
// So before a sync replaces the database, the sessions it would drop are copied to
// <dataDir>/kept/<time>/, laid out like the data dir itself: both databases whole, and the
// reports, live stacks and thumbnails of those sessions. sessions.txt names them, because the
// database copy also holds sessions the rig still has; it is written last, so a folder without
// it is an unfinished copy. This only ever copies. If it cannot finish, it throws, and the
// sync stops with the old data still in place.
internal static class HistoryKeeper {

    // Returns how many sessions were kept. Sessions without frames are not worth a copy.
    public static int KeepSessionsMissingFrom(string incomingDb, CompanionPaths paths, IDashboardLogger log, CancellationToken ct) {
        if (!File.Exists(paths.DatabasePath)) return 0; // the first sync
        // A damaged database is repaired by the download that follows, but it must not count as
        // "nothing here": the files still say which sessions there were.
        var here = ReadSessionIds(paths.DatabasePath, withFramesOnly: true) ?? IdsFromFiles(paths);
        if (here.Count == 0) return 0;

        var incoming = ReadSessionIds(incomingDb, withFramesOnly: false)
            ?? throw new InvalidDataException("the rig sent a database that cannot be read; keeping the copy already here");
        here.ExceptWith(incoming);
        // A sync that fails after this point is retried, and must not fill the disk with copies.
        var keptRoot = Path.Combine(paths.DataDir, Folder);
        here.ExceptWith(AlreadyKept(keptRoot));
        if (here.Count == 0) return 0;

        var stamp  = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        var target = Path.Combine(keptRoot, stamp);
        for (int n = 2; Directory.Exists(target); n++) target = Path.Combine(keptRoot, $"{stamp}_{n}");
        try {
            Directory.CreateDirectory(target);
            foreach (var db in new[] { paths.DatabasePath, paths.TsDatabasePath }.Where(File.Exists))
                CopyFile(db, paths.DataDir, target);
            foreach (var id in here)
                foreach (var file in FilesOf(id, paths)) {
                    ct.ThrowIfCancellationRequested();
                    CopyFile(file, paths.DataDir, target);
                }
            File.WriteAllLines(Path.Combine(target, KeptList), here.OrderBy(id => id, StringComparer.Ordinal));
        } catch {
            // Only the unfinished copy made just now; the originals are untouched.
            try { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); } catch { }
            throw;
        }
        log.Warn($"Sync: the rig no longer has {here.Count} session(s) that are here. Copied them to {target} before syncing.");
        return here.Count;
    }

    public const string Folder = "kept";
    private const string KeptList = "sessions.txt";

    private static IEnumerable<string> AlreadyKept(string keptRoot) => Directory.Exists(keptRoot)
        ? Directory.GetDirectories(keptRoot).Select(d => Path.Combine(d, KeptList)).Where(File.Exists).SelectMany(File.ReadAllLines)
        : Array.Empty<string>();

    // The sessions in the synced database, or null when it cannot be read just now.
    public static HashSet<string>? SessionsIn(CompanionPaths paths) => ReadSessionIds(paths.DatabasePath, withFramesOnly: false);

    // The session a file under reports/ belongs to: {id}.html, {id}.settings.json, livestack/{id}/...
    public static string SessionOfReportFile(string relativePath) {
        var parts = relativePath.Split('/');
        var name  = parts.Length > 1 && parts[0] == "livestack" ? parts[1] : parts[0];
        return name.Split('.')[0];
    }

    private static HashSet<string> IdsFromFiles(CompanionPaths paths) => FilesIn(paths.ReportsDir)
        .Select(f => SessionOfReportFile(Path.GetRelativePath(paths.ReportsDir, f).Replace('\\', '/')))
        .Concat(Directory.Exists(paths.ThumbsRoot) ? Directory.GetDirectories(paths.ThumbsRoot).Select(d => Path.GetFileName(d)!) : Array.Empty<string>())
        .Where(id => Guid.TryParse(id, out _))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Null when the file is missing, unreadable or not a Night Summary database.
    private static HashSet<string>? ReadSessionIds(string db, bool withFramesOnly) {
        if (!File.Exists(db)) return null;
        try {
            using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT SessionId FROM Sessions"
                + (withFramesOnly ? " WHERE SessionId IN (SELECT SessionId FROM Images)" : "");
            using var reader = cmd.ExecuteReader();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) ids.Add(reader.GetString(0));
            return ids;
        } catch (SqliteException) {
            return null;
        }
    }

    private static IEnumerable<string> FilesOf(string sessionId, CompanionPaths paths) {
        // Ids come from a database file, and are about to become part of a path.
        if (!Guid.TryParse(sessionId, out _)) return Array.Empty<string>();
        return new[] { paths.ReportHtmlPath(sessionId), paths.ReportSettingsPath(sessionId) }.Where(File.Exists)
            .Concat(FilesIn(paths.LivestackDir(sessionId)))
            .Concat(FilesIn(Path.Combine(paths.ThumbsRoot, sessionId)));
    }

    private static IEnumerable<string> FilesIn(string dir) => Directory.Exists(dir)
        ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
        : Array.Empty<string>();

    private static void CopyFile(string file, string fromRoot, string toRoot) {
        var dest = Path.Combine(toRoot, Path.GetRelativePath(fromRoot, file));
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Copy(file, dest, overwrite: true);
    }
}
