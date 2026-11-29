using System.Globalization;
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

/// <summary>
/// Persists frozen/only-up attribute watches and scheduled transfers by game Unique ID so closing
/// and reopening the editor (or reloading the save) restores them automatically.
/// </summary>
public sealed class SessionStateStore
{
    public List<SavedWatchEntry> Watches { get; set; } = [];
    public List<SavedTransferEntry> Transfers { get; set; } = [];

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FMOpenEditor", "session-state.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static SessionStateStore Capture(EditorSession session)
    {
        var store = new SessionStateStore();
        foreach (var w in session.Watcher.Watches)
        {
            store.Watches.Add(new SavedWatchEntry
            {
                Kind = w.Entity.Kind,
                EntityId = w.Entity.Id,
                Key = w.Key,
                Mode = w.Mode,
                Value = SerializeScalar(w.Value),
            });
        }
        foreach (var t in session.Transfers.Scheduled)
        {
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
        return store;
    }

    public (int RestoredWatches, int RestoredTransfers) RestoreInto(EditorSession session)
    {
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
        return (watches, transfers);
    }

    public void Save(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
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
            if (File.Exists(path))
                return JsonSerializer.Deserialize<SessionStateStore>(File.ReadAllText(path), JsonOptions) ?? new();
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
