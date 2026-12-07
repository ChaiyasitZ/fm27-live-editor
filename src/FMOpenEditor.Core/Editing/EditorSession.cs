using System.Collections.Concurrent;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Diagnostics;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>
/// The editor's view of a database: staged edits layered over the source, derived properties,
/// and freeze / only-up watches. UI, presets, search and mass edit all go through this.
/// </summary>
public sealed class EditorSession : IDisposable
{
    private readonly ConcurrentDictionary<(EntityKind, int), string> _names = new();
    private readonly ConcurrentDictionary<Entity, string> _displayNames = new();
    private readonly ConcurrentDictionary<Entity, string> _searchNames = new();
    private readonly ConcurrentDictionary<Entity, string> _bestPositions = new();
    private readonly ConcurrentDictionary<(Entity, string), object?> _sortValues = new();
    private readonly ConcurrentDictionary<EntityKind, int> _nameVersions = new();
    private int _refreshGeneration;
    private CancellationTokenSource? _warmUpCts;
    private Task? _warmUpTask;
    private DateOnly? _lastKnownGameDate;
    private readonly object _dateGate = new();

    /// <summary>Version token for cached names of <paramref name="kind"/>; increments when any name of that kind changes.</summary>
    public int NameVersionOf(EntityKind kind) => (_refreshGeneration << 16) ^ _nameVersions.GetValueOrDefault(kind);

    public IGameDatabase Database { get; }
    public ChangeSet Changes { get; } = new();
    public AttributeWatcher Watcher { get; }
    public TransferService Transfers { get; }
    public ShortlistService Shortlist { get; } = new();
    private readonly AbilityBalancer _ability;

    /// <summary>The stats last copied with Copy stats, ready to paste onto any player; null until then.</summary>
    public PlayerStats? CopiedStats
    {
        get => _copiedStats;
        set { _copiedStats = value; CopiedStatsChanged?.Invoke(); }
    }
    private PlayerStats? _copiedStats;

    public event Action? CopiedStatsChanged;

    /// <summary>
    /// When true (the default), editing a player's attributes moves current ability with them and keeps
    /// potential ability at or above it.
    /// </summary>
    public bool AutoAbility { get; set; } = true;

    /// <summary>When true, edits are written to the game immediately instead of being staged.</summary>
    public bool AutoSave { get; set; }

    /// <summary>Raised after any value changes (staged, saved, undone or written by a watch).</summary>
    public event Action? ValuesChanged;

    public EditorSession(IGameDatabase database)
    {
        Database = database;
        _lastKnownGameDate = database.GameDate;
        Watcher = new AttributeWatcher(this);
        _ability = new AbilityBalancer(this);
        Transfers = new TransferService(this);
        Changes.Changed += () => ValuesChanged?.Invoke();
    }

    public DateOnly GameDate => Database.GameDate;

    /// <summary>
    /// Checks whether the in-game date has advanced since the last check; when it has, clears cached
    /// sort values (CA, balance, reputation, age) so sorting reflects the new day's numbers.
    /// </summary>
    public bool CheckDateChanged()
    {
        var current = Database.GameDate;
        lock (_dateGate)
        {
            if (_lastKnownGameDate is null)
            {
                _lastKnownGameDate = current;
                return false;
            }
            if (current == _lastKnownGameDate.Value) return false;
            _lastKnownGameDate = current;
        }
        _sortValues.Clear();
        return true;
    }

    public IReadOnlyList<Entity> GetAll(EntityKind kind) => Database.GetAll(kind);

    public bool IsSupported(EntityKind kind, string key)
    {
        var def = PropertyCatalog.Find(kind, key);
        if (def is null) return false;
        if (!def.IsDerived) return Database.Supports(kind, key);
        return key switch
        {
            "Age" => Database.Supports(kind, "DateOfBirth"),
            "BestPosition" => kind == EntityKind.Player && (Database.Supports(kind, "Pos.ST") || Database.Supports(kind, "Pos.GK")),
            PropertyCatalog.DisplayName => Database.Supports(kind, "Name") || Database.Supports(kind, "LastName"),
            _ => false,
        };
    }

    public bool CanEdit(EntityKind kind, string key) =>
        PropertyCatalog.Find(kind, key) is { IsDerived: false } && Database.CanWrite(kind, key);

    public object? Read(Entity entity, string key)
    {
        if (Changes.TryGet(entity, key, out var staged)) return staged;
        var def = PropertyCatalog.Get(entity.Kind, key);
        if (def.IsDerived) return ReadDerived(entity, key);
        return Database.Supports(entity.Kind, key) ? Database.Read(entity, key) : null;
    }

    /// <summary>Reads, returning null instead of throwing when memory can't be read.</summary>
    public object? TryRead(Entity entity, string key)
    {
        try { return Read(entity, key); }
        catch (Exception) { return null; }
    }

    private object? ReadDerived(Entity e, string key)
    {
        switch (key)
        {
            case "Age":
                if (TryRead(e, "DateOfBirth") is not DateOnly dob) return null;
                var age = GameDate.Year - dob.Year;
                if (GameDate < dob.AddYears(age)) age--;
                return age;
            case "BestPosition":
                if (_bestPositions.TryGetValue(e, out var cachedPos)) return cachedPos;
                var ratings = new List<(string Pos, int Rating)>();
                foreach (var pos in PropertyCatalog.PlayerPositions)
                {
                    var pk = "Pos." + pos;
                    if (Database.Supports(e.Kind, pk) && TryRead(e, pk) is { } raw && (int)Values.ToDouble(raw) is var r and > 0)
                        ratings.Add((pos, r));
                }
                if (ratings.Count == 0) return _bestPositions[e] = "";
                var maxRating = ratings.Max(x => x.Rating);
                var bestPos = string.Join("/", ratings.Where(x => x.Rating == maxRating).Take(2).Select(x => x.Pos));
                return _bestPositions[e] = bestPos;
            case PropertyCatalog.DisplayName:
                if (_displayNames.TryGetValue(e, out var cachedDisplay)) return cachedDisplay;
                string display;
                if (e.Kind is EntityKind.Player or EntityKind.Staff)
                {
                    if (e.Kind == EntityKind.Player && TryRead(e, "CommonName") is string { Length: > 0 } common) display = common;
                    else display = $"{TryRead(e, "FirstName")} {TryRead(e, "LastName")}".Trim();
                }
                else if (Database.Supports(e.Kind, "Name"))
                {
                    display = TryRead(e, "Name") as string ?? "";
                }
                else
                {
                    // No name of its own (a team): borrow its club's.
                    display = PropertyCatalog.Find(e.Kind, "Club") is { RefKind: { } owner } && TryRead(e, "Club") is int clubId
                        ? NameOf(owner, clubId)
                        : "";
                }
                _displayNames[e] = display;
                if (display.Length > 0) _names[(e.Kind, e.Id)] = display;
                return display;
            default:
                return null;
        }
    }

    public string NameOf(EntityKind kind, int id)
    {
        if (_names.TryGetValue((kind, id), out var cached)) return cached;
        var e = Database.Find(kind, id);
        var name = e is null ? $"#{id}" : TryRead(e, PropertyCatalog.DisplayName) as string ?? $"#{id}";
        _names[(kind, id)] = name;
        return name;
    }

    /// <summary>
    /// The display name as search compares it (see <see cref="Search.SearchEngine.Normalize"/>), kept
    /// until the next edit, save or refresh, so typing doesn't re-read every name from the game.
    /// </summary>
    public string SearchNameOf(Entity entity)
    {
        if (_searchNames.TryGetValue(entity, out var cached)) return cached;
        return _searchNames[entity] = Search.SearchEngine.Normalize(TryRead(entity, PropertyCatalog.DisplayName) as string);
    }

    /// <summary>
    /// Cached sort key value for an entity (references resolve to their target display name),
    /// avoiding repeated process memory reads when sorting search results on every keystroke.
    /// </summary>
    public object? SortValueOf(Entity entity, string key)
    {
        if (_sortValues.TryGetValue((entity, key), out var cached)) return cached;
        var def = PropertyCatalog.Get(entity.Kind, key);
        var v = TryRead(entity, key);
        var sortVal = def.Kind == ValueKind.Reference && v is int id && def.RefKind is { } k ? NameOf(k, id) : v;
        _sortValues[(entity, key)] = sortVal;
        return sortVal;
    }

    /// <summary>
    /// Warms up name and default sort-value caches in the background across worker threads so
    /// searching and sorting large live databases feels instantaneous.
    /// </summary>
    public Task WarmUpAsync()
    {
        _warmUpCts?.Cancel();
        var cts = _warmUpCts = new CancellationTokenSource();
        var token = cts.Token;
        return _warmUpTask = Task.Run(() =>
        {
            try
            {
                (EntityKind Kind, string? DefaultSort)[] targets =
                [
                    (EntityKind.Nation, "Reputation"),
                    (EntityKind.Competition, "Reputation"),
                    (EntityKind.Club, "Finance.Balance"),
                    (EntityKind.Player, "CurrentAbility"),
                    (EntityKind.Staff, "CurrentAbility"),
                    (EntityKind.City, null),
                    (EntityKind.Language, null),
                ];
                var options = new ParallelOptions
                {
                    CancellationToken = token,
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2),
                };
                foreach (var (kind, sortKey) in targets)
                {
                    token.ThrowIfCancellationRequested();
                    var list = GetAll(kind);
                    if (list.Count == 0) continue;
                    var hasSort = sortKey is not null && IsSupported(kind, sortKey);
                    Parallel.For(0, list.Count, options, i =>
                    {
                        var e = list[i];
                        _ = SearchNameOf(e);
                        if (hasSort) _ = SortValueOf(e, sortKey!);
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { DiagnosticLog.Error("WarmUp", ex); }
        }, token);
    }

    public string Format(Entity entity, string key)
    {
        var def = PropertyCatalog.Get(entity.Kind, key);
        return Values.Format(def, TryRead(entity, key), NameOf);
    }

    /// <summary>Sets a value: staged by default, or written straight away when <see cref="AutoSave"/> is on.</summary>
    public void Set(Entity entity, string key, object? value)
    {
        var watched = AutoAbility && _ability.Watches(entity, key);
        var before = watched ? TryRead(entity, key) : null;
        SetValue(entity, key, value);

        if (key == "CurrentAbility") _ability.Forget(entity);
        else if (watched)
        {
            foreach (var (k, v) in _ability.OnAttributeSet(entity, key, before).ToList())
            {
                if (CanEdit(entity.Kind, k)) SetValue(entity, k, v);
            }
        }
    }

    private void SetValue(Entity entity, string key, object? value)
    {
        var def = PropertyCatalog.Get(entity.Kind, key);
        if (def.IsDerived) throw new InvalidOperationException($"{def.Label} is calculated and can't be edited.");
        if (!Database.Supports(entity.Kind, key))
            throw new NotSupportedException($"{def.Label} isn't supported for this game version yet.");

        var coerced = Values.Coerce(def, value);
        InvalidateField(entity, key);

        if (AutoSave)
        {
            var original = Database.Read(entity, key);
            Changes.Stage(entity, key, original, coerced);
            Save();
        }
        else
        {
            var original = Changes.IsPending(entity, key) ? null : Database.Read(entity, key);
            Changes.Stage(entity, key, original, coerced);
        }
        Watcher.OnEdited(entity, key, coerced);
    }

    private void InvalidateName(Entity entity)
    {
        _names.TryRemove((entity.Kind, entity.Id), out _);
        _displayNames.TryRemove(entity, out _);
        _searchNames.TryRemove(entity, out _);
        _sortValues.TryRemove((entity, PropertyCatalog.DisplayName), out _);
        _nameVersions.AddOrUpdate(entity.Kind, 1, (_, v) => v + 1);
        if (entity.Kind is EntityKind.Club or EntityKind.Nation or EntityKind.Competition)
        {
            // Reference columns sort by target name, and teams borrow their club's name.
            _sortValues.Clear();
            if (entity.Kind == EntityKind.Club)
            {
                _nameVersions.AddOrUpdate(EntityKind.Team, 1, (_, v) => v + 1);
                foreach (var t in GetAll(EntityKind.Team))
                {
                    _names.TryRemove((EntityKind.Team, t.Id), out _);
                    _displayNames.TryRemove(t, out _);
                    _searchNames.TryRemove(t, out _);
                }
            }
        }
    }

    /// <summary>Recommended current ability computed from attributes and positions, or null if unsupported.</summary>
    public int? RecommendedAbility(Entity entity) => _ability.RecommendedAbility(entity);

    /// <summary>Effective ability ratings across each position for a player, best first.</summary>
    public IReadOnlyList<PositionRating> PositionalRatings(Entity entity) => _ability.PositionalRatings(entity);

    private void InvalidateField(Entity entity, string key)
    {
        _sortValues.TryRemove((entity, key), out _);
        if (key == "DateOfBirth") _sortValues.TryRemove((entity, "Age"), out _);
        if (key.StartsWith("Pos.", StringComparison.Ordinal))
        {
            _bestPositions.TryRemove(entity, out _);
            _sortValues.TryRemove((entity, "BestPosition"), out _);
        }
        if (key is "Name" or "FirstName" or "LastName" or "CommonName" or "Club") InvalidateName(entity);
    }

    private void InvalidateFields(IEnumerable<PendingChange> changes)
    {
        foreach (var c in changes) InvalidateField(c.Entity, c.Key);
    }

    /// <summary>
    /// Clears cached sort values for entities modified directly inside the live game (e.g. by a native
    /// engine transfer) and notifies open views to re-read their data.
    /// </summary>
    internal void InvalidateExternalEntities(params Entity?[] entities)
    {
        var set = entities.OfType<Entity>().ToHashSet();
        if (set.Count > 0)
        {
            foreach (var key in _sortValues.Keys)
                if (set.Contains(key.Item1)) _sortValues.TryRemove(key, out _);
        }
        RaiseValuesChanged();
    }

    /// <summary>Result of running a player or squad-wide quick fix (via FM27's native engine when live, or staged fallback).</summary>
    public sealed record QuickActionResult(int AffectedCount, bool UsedNativeEngine, string Message);

    /// <summary>Whether <paramref name="action"/> can be performed on <paramref name="target"/> (either natively or via editable fields).</summary>
    public bool CanRunQuickAction(Entity target, NativePlayerAction action)
    {
        if (target.Kind is not (EntityKind.Player or EntityKind.Club)) return false;
        if (Database.CanExecuteNativeAction(action) && Database.NativeActionProblem(target, action) is null)
            return true;
        var fallbackKey = action switch
        {
            NativePlayerAction.RemoveInjuries => "IsInjured",
            NativePlayerAction.RemoveUnhappiness => "Contract.UnhappinessReasons",
            NativePlayerAction.RemoveBans => "IsBanned",
            _ => "",
        };
        return CanEdit(EntityKind.Player, fallbackKey);
    }

    /// <summary>
    /// Clears injuries, unhappiness, or bans for a player or an entire club squad. Uses FM27's native
    /// engine routine when available on a live save (clearing real injury/ban/concern objects immediately);
    /// otherwise falls back to editing the mapped memory fields.
    /// </summary>
    public QuickActionResult RunQuickAction(Entity target, NativePlayerAction action, bool saveImmediately = false)
    {
        var label = action switch
        {
            NativePlayerAction.RemoveInjuries => "injuries",
            NativePlayerAction.RemoveUnhappiness => "unhappiness",
            NativePlayerAction.RemoveBans => "bans",
            _ => action.ToString().ToLowerInvariant(),
        };
        var targetName = TryRead(target, PropertyCatalog.DisplayName) as string ?? target.ToString();

        if (Database.CanExecuteNativeAction(action) && Database.NativeActionProblem(target, action) is null)
        {
            var affected = Database.ExecuteNativeAction(target, action);
            var playersToInvalidate = target.Kind == EntityKind.Player
                ? new[] { target }
                : Database.GetClubPlayers(target).Append(target).ToArray();

            // Clear any conflicting stale staged edits on those fields.
            var clearedKey = action switch
            {
                NativePlayerAction.RemoveInjuries => "IsInjured",
                NativePlayerAction.RemoveUnhappiness => "Contract.UnhappinessReasons",
                NativePlayerAction.RemoveBans => "IsBanned",
                _ => null,
            };
            if (clearedKey is not null)
                foreach (var p in playersToInvalidate)
                    Changes.Discard(p, clearedKey);

            // Bonus polish: when healing injuries or clearing unhappiness on a single player, also boost Condition / Morale if editable.
            if (target.Kind == EntityKind.Player && affected > 0)
            {
                if (action == NativePlayerAction.RemoveInjuries)
                {
                    if (CanEdit(EntityKind.Player, "Condition")) Set(target, "Condition", 10000);
                    if (CanEdit(EntityKind.Player, "Jadedness")) Set(target, "Jadedness", 0);
                    if (saveImmediately && !AutoSave) Save();
                }
                else if (action == NativePlayerAction.RemoveUnhappiness)
                {
                    if (CanEdit(EntityKind.Player, "Morale")) Set(target, "Morale", 20);
                    if (saveImmediately && !AutoSave) Save();
                }
            }

            InvalidateExternalEntities(playersToInvalidate);
            var msg = target.Kind == EntityKind.Player
                ? $"Cleared {label} in-game for {targetName}."
                : affected == 0
                    ? $"No squad players at {targetName} had active {label}."
                    : $"Cleared {label} in-game for {affected} squad player(s) at {targetName}.";
            return new QuickActionResult(affected, true, msg);
        }

        // Graceful fallback (Demo save or non-remote-exec): edit the mapped fields cleanly with Undo support.
        var players = target.Kind == EntityKind.Player
            ? new[] { target }
            : Database.GetClubPlayers(target).ToArray();
        var count = 0;
        foreach (var p in players)
        {
            switch (action)
            {
                case NativePlayerAction.RemoveInjuries:
                    if (CanEdit(EntityKind.Player, "IsInjured") && (target.Kind == EntityKind.Player || TryRead(p, "IsInjured") is true))
                    {
                        Set(p, "IsInjured", false);
                        if (CanEdit(EntityKind.Player, "Condition")) Set(p, "Condition", 10000);
                        if (CanEdit(EntityKind.Player, "Jadedness")) Set(p, "Jadedness", 0);
                        count++;
                    }
                    break;
                case NativePlayerAction.RemoveUnhappiness:
                    if (CanEdit(EntityKind.Player, "Contract.UnhappinessReasons") && (target.Kind == EntityKind.Player || TryRead(p, "Contract.UnhappinessReasons") is int u && u > 0))
                    {
                        Set(p, "Contract.UnhappinessReasons", 0);
                        if (CanEdit(EntityKind.Player, "Morale")) Set(p, "Morale", 20);
                        count++;
                    }
                    break;
                case NativePlayerAction.RemoveBans:
                    if (CanEdit(EntityKind.Player, "IsBanned") && (target.Kind == EntityKind.Player || TryRead(p, "IsBanned") is true))
                    {
                        Set(p, "IsBanned", false);
                        count++;
                    }
                    break;
            }
        }
        if (count > 0 && saveImmediately && !AutoSave) Save();
        var fallbackMsg = target.Kind == EntityKind.Player
            ? $"Cleared {label} for {targetName}{(saveImmediately ? " and saved" : " (staged — click Save changes)")}."
            : count == 0
                ? $"No squad players at {targetName} had active {label}."
                : $"Cleared {label} for {count} squad player(s) at {targetName}{(saveImmediately ? " and saved" : " (staged — click Save changes)")}.";
        return new QuickActionResult(count, false, fallbackMsg);
    }

    public IReadOnlyList<(PendingChange Change, Exception Error)> Save()
    {
        var pending = Changes.Pending.ToList();
        var failed = Changes.Commit(Database);
        InvalidateFields(pending);
        return failed;
    }

    public int UndoLastSave()
    {
        var batch = Changes.PeekUndo();
        var n = Changes.UndoLastCommit(Database);
        if (batch is not null) InvalidateFields(batch);
        _ability.Reset();
        return n;
    }

    public void Discard()
    {
        var pending = Changes.Pending.ToList();
        Changes.Discard();
        InvalidateFields(pending);
        _ability.Reset();
    }

    /// <summary>Discards a single staged edit and refreshes cached derived/sort values.</summary>
    public bool Discard(Entity entity, string key)
    {
        if (!Changes.Discard(entity, key)) return false;
        InvalidateField(entity, key);
        if (key == "CurrentAbility" || key.StartsWith("Attr.", StringComparison.Ordinal) || key.StartsWith("Pos.", StringComparison.Ordinal))
            _ability.Forget(entity);
        return true;
    }

    public void Refresh()
    {
        _warmUpCts?.Cancel();
        if (_warmUpTask is { IsCompleted: false } task)
        {
            try { task.Wait(1000); }
            catch (Exception) { }
        }
        Database.Refresh();
        ResetCachesAfterRefresh();
    }

    /// <summary>Cancels and awaits any in-flight warm-up, refreshes the database off the UI thread, and restarts warm-up.</summary>
    public async Task RefreshAsync()
    {
        _warmUpCts?.Cancel();
        if (_warmUpTask is { } task)
        {
            try { await task; }
            catch (Exception) { }
        }
        if (Database.IsLive) await Task.Run(() => Database.Refresh());
        else Database.Refresh();
        ResetCachesAfterRefresh();
    }

    private void ResetCachesAfterRefresh()
    {
        _refreshGeneration++;
        lock (_dateGate) _lastKnownGameDate = Database.GameDate;
        _names.Clear();
        _displayNames.Clear();
        _bestPositions.Clear();
        _ability.Reset();
        _searchNames.Clear();
        _sortValues.Clear();
        _nameVersions.Clear();
        var watchesRebound = Watcher.Rebind(Database);
        var changesRebound = Changes.Rebind(Database);
        var transfersRebound = Transfers.Rebind(Database);
        var shortlistRebound = Shortlist.Rebind(Database);
        if (watchesRebound) Watcher.NotifyChanged();
        if (transfersRebound) Transfers.NotifyChanged();
        if (shortlistRebound) Shortlist.NotifyChanged();
        if (changesRebound) ValuesChanged?.Invoke();
        ValuesChanged?.Invoke();
        if (Database.IsLive) _ = WarmUpAsync();
    }

    public void RaiseValuesChanged()
    {
        _sortValues.Clear();
        ValuesChanged?.Invoke();
    }

    public void Dispose()
    {
        _warmUpCts?.Cancel();
        Database.Dispose();
    }
}
