using System.Collections.Concurrent;
using System.Text;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Diagnostics;

public sealed record DiagnosticEntry(DateTime TimestampUtc, string Level, string Source, string Message);

/// <summary>
/// Thread-safe ring buffer and file logger for errors, warnings and session diagnostics, plus a
/// copy-ready diagnostic report builder for bug reports.
/// </summary>
public static class DiagnosticLog
{
    private const int MaxEntries = 200;
    private static readonly ConcurrentQueue<DiagnosticEntry> Entries = new();
    private static readonly object FileLock = new();

    public static string DefaultLogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FMOpenEditor", "logs", "editor.log");

    public static IReadOnlyList<DiagnosticEntry> Recent => Entries.ToArray();

    public static void Clear() => Entries.Clear();

    public static void Info(string source, string message) => Record("INFO", source, message);

    public static void Warn(string source, string message) => Record("WARN", source, message);

    public static void Error(string source, Exception ex, string? context = null) =>
        Record("ERROR", source, context is null ? $"{ex.GetType().Name}: {ex.Message}" : $"{context} — {ex.GetType().Name}: {ex.Message}");

    private static void Record(string level, string source, string message)
    {
        var entry = new DiagnosticEntry(DateTime.UtcNow, level, source, message);
        Entries.Enqueue(entry);
        while (Entries.Count > MaxEntries && Entries.TryDequeue(out _)) { }

        try
        {
            var path = DefaultLogPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                lock (FileLock)
                {
                    Directory.CreateDirectory(dir);
                    File.AppendAllText(path,
                        $"[{entry.TimestampUtc:yyyy-MM-dd HH:mm:ss}Z] [{entry.Level}] [{entry.Source}] {entry.Message}{Environment.NewLine}");
                }
            }
        }
        catch (Exception)
        {
            // Logging must never crash the application if the filesystem is read-only or unavailable.
        }
    }

    /// <summary>Builds a human-readable diagnostic summary suitable for pasting into a GitHub issue.</summary>
    public static string BuildReport(EditorSession? session, string? appVersion = null, string? moduleInfo = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# FM27 Live Editor Diagnostics");
        sb.AppendLine($"- Timestamp (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine($"- App Version: {appVersion ?? "unknown"}");
        sb.AppendLine($"- OS: {Environment.OSVersion} ({(Environment.Is64BitProcess ? "x64" : "x86")})");
        sb.AppendLine($"- .NET Runtime: {Environment.Version}");
        if (!string.IsNullOrWhiteSpace(moduleInfo)) sb.AppendLine($"- Module: {moduleInfo}");

        if (session is null)
        {
            sb.AppendLine("- Session: Not connected");
        }
        else
        {
            var db = session.Database;
            sb.AppendLine($"- Database: {db.DisplayName} (Live={db.IsLive}, GameDate={session.GameDate:yyyy-MM-dd})");
            sb.AppendLine($"- Counts: Players={db.GetAll(EntityKind.Player).Count}, Staff={db.GetAll(EntityKind.Staff).Count}, Clubs={db.GetAll(EntityKind.Club).Count}");
            sb.AppendLine($"- State: PendingChanges={session.Changes.Count}, Watches={session.Watcher.Watches.Count}, ScheduledTransfers={session.Transfers.Scheduled.Count}");
            if (db is LiveDatabase live)
            {
                sb.AppendLine($"- Definition: {live.Definition.Version} (Verified={live.Definition.Verified}, ReadOnly={live.IsReadOnly})");
                if (live.ReadOnlyReason is { } reason) sb.AppendLine($"- ReadOnly Reason: {reason}");
                if (live.Warnings.Count > 0)
                {
                    sb.AppendLine("- Warnings:");
                    foreach (var w in live.Warnings) sb.AppendLine($"  - {w}");
                }
            }
        }

        var recent = Entries.ToArray();
        if (recent.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Recent Log Entries");
            foreach (var e in recent.TakeLast(50))
            {
                sb.AppendLine($"- `[{e.TimestampUtc:HH:mm:ss}] [{e.Level}] {e.Source}`: {e.Message}");
            }
        }

        return sb.ToString();
    }
}
