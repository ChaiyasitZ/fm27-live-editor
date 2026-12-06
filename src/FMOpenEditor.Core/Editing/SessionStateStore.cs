using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FMOpenEditor.Core.Diagnostics;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

public sealed class SavedWatchEntry
{
    public EntityKind Kind { get; set; }
    public int EntityId { get; set; }
    public string Key { get; set; } = "";
    public WatchMode Mode { get; set; }
    public string? Value { get; set; }
}

public sealed class SavedTransferEntry
{
    public int PlayerId { get; set; }
    public int ToClubId { get; set; }
    public int? FromClubId { get; set; }
    public DateOnly Date { get; set; }
    public long Fee { get; set; }
    public long? Wage { get; set; }
    public DateOnly? ContractExpiry { get; set; }
    public bool MoveMoney { get; set; } = true;
}

public sealed class SavedBookmarkEntry
{
    public EntityKind Kind { get; set; }
    public int EntityId { get; set; }
}

/// <summary>
/// Persists frozen/only-up attribute watches and scheduled transfers by game Unique ID, isolated per
/// save identity so different careers never overwrite or auto-apply onto each other.
/// </summary>
public sealed class SessionStateStore
{
    private static readonly object FileLock = new();

    public string? SaveKey { get; set; }
    public List<SavedWatchEntry> Watches { get; set; } = [];
    public List<SavedTransferEntry> Transfers { get; set; } = [];
    public List<SavedBookmarkEntry> Bookmarks { get; set; } = [];

    [JsonIgnore]
    public bool IsEmpty => Watches.Count == 0 && Transfers.Count == 0 && Bookmarks.Count == 0;

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FMOpenEditor", "sessions");

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FMOpenEditor", "session-state.json");

    /// <summary>
    /// Computes a deterministic save identifier from the save's human managers (or top clubs when
    /// unemployed / in tests), keeping different careers separate.
    /// </summary>
    public static string GetSaveKey(EditorSession session)
    {
        var db = session.Database;
        var sb = new StringBuilder();
        var humans = db.HumanManagers.OrderBy(h => h.Id).ToList();
        if (humans.Count > 0)
        {
            sb.Append("mgr:");
            foreach (var h in humans)
            {
                var clubId = session.TryRead(h, "Contract.Club") as int? ?? 0;
                var dob = session.TryRead(h, "DateOfBirth") is DateOnly d ? d.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "";
                sb.Append($"{h.Id}:{clubId}:{dob};");
            }
        }
        else
        {
            sb.Append("clubs:");
            foreach (var c in db.GetAll(EntityKind.Club).OrderBy(c => c.Id).Take(8))
            {
                var name = session.TryRead(c, "Name") as string ?? "";
                sb.Append($"{c.Id}:{name};");
            }
        }
        var raw = sb.ToString();
        if (raw.Length <= 6) return "default";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
        return $"save-{hash}";
    }

    public static string PathForSave(EditorSession session, string? folder = null) =>
        Path.Combine(folder ?? DefaultFolder, $"{GetSaveKey(session)}.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static SessionStateStore Capture(EditorSession session, SessionStateStore? mergeUnresolvedFrom = null)
    {
        var store = new SessionStateStore { SaveKey = GetSaveKey(session) };
        var seenWatches = new HashSet<(EntityKind, int, string)>();
        foreach (var w in session.Watcher.Watches)
        {
            seenWatches.Add((w.Entity.Kind, w.Entity.Id, w.Key));
            store.Watches.Add(new SavedWatchEntry
            {
                Kind = w.Entity.Kind,
                EntityId = w.Entity.Id,
                Key = w.Key,
                Mode = w.Mode,
                Value = SerializeScalar(w.Value),
            });
        }
        if (mergeUnresolvedFrom is not null && mergeUnresolvedFrom.SaveKey == store.SaveKey)
        {
            foreach (var prev in mergeUnresolvedFrom.Watches)
            {
                if (seenWatches.Contains((prev.Kind, prev.EntityId, prev.Key))) continue;
                // Keep entries that could not be resolved because the entity wasn't loaded or editable yet.
                if (session.Database.Find(prev.Kind, prev.EntityId) is null || !session.CanEdit(prev.Kind, prev.Key))
                    store.Watches.Add(prev);
            }
        }

        var seenTransfers = new HashSet<int>();
        foreach (var t in session.Transfers.Scheduled)
        {
            seenTransfers.Add(t.Request.Player.Id);
            store.Transfers.Add(new SavedTransferEntry
            {
                PlayerId = t.Request.Player.Id,
                ToClubId = t.Request.ToClub.Id,
                FromClubId = t.FromClubId,
                Date = t.Date,
                Fee = t.Request.Fee,
                Wage = t.Request.Wage,
                ContractExpiry = t.Request.ContractExpiry,
                MoveMoney = t.Request.MoveMoney,
            });
        }
        if (mergeUnresolvedFrom is not null && mergeUnresolvedFrom.SaveKey == store.SaveKey)
        {
            foreach (var prev in mergeUnresolvedFrom.Transfers)
            {
                if (seenTransfers.Contains(prev.PlayerId)) continue;
                if (session.Database.Find(EntityKind.Player, prev.PlayerId) is null
                    || session.Database.Find(EntityKind.Club, prev.ToClubId) is null)
                    store.Transfers.Add(prev);
            }
        }

        var seenBookmarks = new HashSet<(EntityKind, int)>();
        foreach (var e in session.Shortlist.Items)
        {
            if (seenBookmarks.Add((e.Kind, e.Id)))
                store.Bookmarks.Add(new SavedBookmarkEntry { Kind = e.Kind, EntityId = e.Id });
        }
        if (mergeUnresolvedFrom is not null && mergeUnresolvedFrom.SaveKey == store.SaveKey)
        {
            foreach (var prev in mergeUnresolvedFrom.Bookmarks)
            {
                if (seenBookmarks.Contains((prev.Kind, prev.EntityId))) continue;
                if (session.Database.Find(prev.Kind, prev.EntityId) is null)
                    store.Bookmarks.Add(prev);
            }
        }
        return store;
    }

    /// <summary>Counts how many stored watches and transfers apply to live entities in <paramref name="session"/>.</summary>
    public (int MatchingWatches, int MatchingTransfers) CountMatches(EditorSession session)
    {
        if (SaveKey is not null && SaveKey != GetSaveKey(session)) return (0, 0);
        var watches = Watches.Count(w =>
            session.Database.Find(w.Kind, w.EntityId) is not null
            && session.CanEdit(w.Kind, w.Key)
            && PropertyCatalog.Find(w.Kind, w.Key) is not null);
        var transfers = Transfers.Count(t =>
            t.Date > session.GameDate
            && session.Database.Find(EntityKind.Player, t.PlayerId) is not null
            && session.Database.Find(EntityKind.Club, t.ToClubId) is not null);
        return (watches, transfers);
    }

    /// <summary>Counts how many stored bookmarks match live entities in <paramref name="session"/>.</summary>
    public int CountMatchingBookmarks(EditorSession session)
    {
        if (SaveKey is not null && SaveKey != GetSaveKey(session)) return 0;
        return Bookmarks.Count(b => session.Database.Find(b.Kind, b.EntityId) is not null);
    }

    public (int RestoredWatches, int RestoredTransfers) RestoreInto(EditorSession session, bool enforceSaveKey = false)
    {
        if (enforceSaveKey && SaveKey is not null && SaveKey != GetSaveKey(session)) return (0, 0);
        var watches = 0;
        var transfers = 0;
        foreach (var w in Watches)
        {
            if (session.Database.Find(w.Kind, w.EntityId) is not { } entity) continue;
            if (!session.CanEdit(w.Kind, w.Key)) continue;
            var def = PropertyCatalog.Find(w.Kind, w.Key);
            if (def is null) continue;
            var val = w.Value is null ? session.TryRead(entity, w.Key) : Values.Coerce(def, w.Value);
            session.Watcher.RestoreWatch(entity, w.Key, w.Mode, val);
            watches++;
        }
        foreach (var t in Transfers)
        {
            if (t.Date <= session.GameDate) continue;
            if (session.Database.Find(EntityKind.Player, t.PlayerId) is not { } player) continue;
            if (session.Database.Find(EntityKind.Club, t.ToClubId) is not { } toClub) continue;
            var req = new TransferRequest(player, toClub)
            {
                Date = t.Date,
                Fee = t.Fee,
                Wage = t.Wage,
                ContractExpiry = t.ContractExpiry,
                MoveMoney = t.MoveMoney,
            };
            if (session.Transfers.RestoreScheduled(new ScheduledTransfer(req, t.Date, t.FromClubId)))
                transfers++;
        }
        var restoredBookmarks = 0;
        foreach (var b in Bookmarks)
        {
            if (session.Database.Find(b.Kind, b.EntityId) is { } entity && session.Shortlist.Restore(entity))
                restoredBookmarks++;
        }
        if (restoredBookmarks > 0) session.Shortlist.NotifyChanged();
        return (watches, transfers);
    }

    public void Save(string path)
    {
        try
        {
            lock (FileLock)
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("SessionStateStore", ex, $"Save to {path}");
        }
    }

    public static SessionStateStore Load(string path)
    {
        try
        {
            lock (FileLock)
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<SessionStateStore>(File.ReadAllText(path), JsonOptions) ?? new();
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("SessionStateStore", ex, $"Load from {path}");
        }
        return new SessionStateStore();
    }

    private static string? SerializeScalar(object? value) => value switch
    {
        null => null,
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
