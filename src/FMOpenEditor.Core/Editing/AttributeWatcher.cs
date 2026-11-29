using FMOpenEditor.Core.Diagnostics;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

public enum WatchMode
{
    /// <summary>Any change the game makes is reverted.</summary>
    Freeze,
    /// <summary>Increases are kept, decreases are reverted.</summary>
    OnlyUp,
}

public sealed record Watch(Entity Entity, string Key, WatchMode Mode)
{
    public object? Value { get; set; }
}

/// <summary>
/// Keeps chosen values from going down (or changing at all) while the game runs. Call
/// <see cref="Tick"/> periodically; it writes directly to the database, bypassing staging,
/// because the point is to undo what the game did.
/// </summary>
public sealed class AttributeWatcher(EditorSession session)
{
    private readonly Dictionary<(Entity, string), Watch> _watches = [];
    private readonly object _gate = new();

    public IReadOnlyCollection<Watch> Watches
    {
        get { lock (_gate) return _watches.Values.ToList(); }
    }
    public event Action? Changed;

    public bool IsWatched(Entity entity)
    {
        lock (_gate) return _watches.Keys.Any(k => k.Item1 == entity);
    }

    public WatchMode? ModeOf(Entity entity)
    {
        lock (_gate) return _watches.Values.FirstOrDefault(w => w.Entity == entity)?.Mode;
    }

    /// <summary>Watches every attribute of <paramref name="entity"/> that the game version supports.</summary>
    public int WatchAttributes(Entity entity, WatchMode mode)
    {
        var count = 0;
        var props = PropertyCatalog.For(entity.Kind).Where(p => p.IsAttribute && session.CanEdit(entity.Kind, p.Key)).ToList();
        using var batch = (session.Database as Data.LiveDatabase)?.BeginBatchRead();
        lock (_gate)
        {
            foreach (var p in props)
            {
                _watches[(entity, p.Key)] = new Watch(entity, p.Key, mode) { Value = session.TryRead(entity, p.Key) };
                count++;
            }
        }
        Changed?.Invoke();
        return count;
    }

    public void Watch(Entity entity, string key, WatchMode mode)
    {
        var val = session.TryRead(entity, key);
        lock (_gate) _watches[(entity, key)] = new Watch(entity, key, mode) { Value = val };
        Changed?.Invoke();
    }

    internal void RestoreWatch(Entity entity, string key, WatchMode mode, object? value)
    {
        lock (_gate) _watches[(entity, key)] = new Watch(entity, key, mode) { Value = value };
        Changed?.Invoke();
    }

    public void Unwatch(Entity entity) => Unwatch(entity, raiseEvent: true);

    private void Unwatch(Entity entity, bool raiseEvent)
    {
        var removed = false;
        lock (_gate)
        {
            foreach (var k in _watches.Keys.Where(k => k.Item1 == entity).ToList())
                removed |= _watches.Remove(k);
        }
        if (removed && raiseEvent) Changed?.Invoke();
    }

    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>
    /// Updates every watched entity to its current record instance in <paramref name="db"/> after a
    /// refresh (preserving its new memory address), and drops watches for entities that no longer exist.
    /// </summary>
    internal bool Rebind(Data.IGameDatabase db)
    {
        var changed = false;
        lock (_gate)
        {
            if (_watches.Count == 0) return false;
            var entries = _watches.Values.ToList();
            _watches.Clear();
            foreach (var w in entries)
            {
                if (db.Find(w.Entity.Kind, w.Entity.Id) is not { } fresh)
                {
                    changed = true;
                    continue;
                }
                if (fresh != w.Entity) changed = true;
                _watches[(fresh, w.Key)] = fresh == w.Entity ? w : new Watch(fresh, w.Key, w.Mode) { Value = w.Value };
            }
        }
        return changed;
    }

    public void Clear()
    {
        lock (_gate) _watches.Clear();
        Changed?.Invoke();
    }

    /// <summary>An edit by the user becomes the new value to hold.</summary>
    internal void OnEdited(Entity entity, string key, object? value)
    {
        lock (_gate)
        {
            if (_watches.TryGetValue((entity, key), out var w)) w.Value = value;
        }
    }

    /// <summary>Checks every watch against the game. Returns how many values were restored.</summary>
    public int Tick() => Tick(raiseEvents: true, out _);

    /// <summary>
    /// Checks every watch against the game. When <paramref name="raiseEvents"/> is false (background tick),
    /// callers inspect <paramref name="watchesChanged"/> and raise events on the UI thread.
    /// </summary>
    public int Tick(bool raiseEvents, out bool watchesChanged)
    {
        watchesChanged = false;
        List<Watch> snapshot;
        lock (_gate)
        {
            if (_watches.Count == 0) return 0;
            snapshot = _watches.Values.ToList();
        }
        var restored = 0;
        List<Entity>? stale = null;
        using var batch = (session.Database as Data.LiveDatabase)?.BeginBatchRead();
        foreach (var w in snapshot)
        {
            if (stale is not null && stale.Contains(w.Entity)) continue;
            object? now;
            try { now = session.Database.Read(w.Entity, w.Key); }
            catch (Exception) { continue; }

            var cmp = Values.Compare(now, w.Value);
            if (cmp == 0) continue;
            if (w.Mode == WatchMode.OnlyUp && cmp > 0)
            {
                w.Value = now;
                continue;
            }

            // A staged edit wins over the watch; the user's latest intent is what we hold.
            if (session.Changes.IsPending(w.Entity, w.Key)) continue;
            try
            {
                session.Database.Write(w.Entity, w.Key, w.Value);
                restored++;
            }
            catch (Data.StaleEntityException ex)
            {
                stale ??= [];
                stale.Add(w.Entity);
                DiagnosticLog.Warn("Watcher", ex.Message);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Error("Watcher", ex, $"Restore {w.Entity} {w.Key}");
            }
        }
        if (stale is not null)
        {
            foreach (var dead in stale) Unwatch(dead, raiseEvent: raiseEvents);
            watchesChanged = true;
        }
        if (restored > 0 && raiseEvents) session.RaiseValuesChanged();
        return restored;
    }
}
