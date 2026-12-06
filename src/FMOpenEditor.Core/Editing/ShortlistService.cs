using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>Per-save bookmarks (shortlist) of players, staff, clubs or other entities.</summary>
public sealed class ShortlistService
{
    private readonly List<Entity> _items = [];
    private readonly HashSet<(EntityKind Kind, int Id)> _keys = [];

    public IReadOnlyList<Entity> Items => _items;
    public int Count => _items.Count;

    public event Action? Changed;

    public bool Contains(Entity entity) => _keys.Contains((entity.Kind, entity.Id));

    public bool Add(Entity entity)
    {
        if (!_keys.Add((entity.Kind, entity.Id))) return false;
        _items.Add(entity);
        Changed?.Invoke();
        return true;
    }

    public bool Remove(Entity entity)
    {
        if (!_keys.Remove((entity.Kind, entity.Id))) return false;
        _items.RemoveAll(e => e.Kind == entity.Kind && e.Id == entity.Id);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Adds <paramref name="entity"/> when absent or removes it when present; returns true if now shortlisted.</summary>
    public bool Toggle(Entity entity)
    {
        if (Contains(entity))
        {
            Remove(entity);
            return false;
        }
        Add(entity);
        return true;
    }

    public void Clear()
    {
        if (_items.Count == 0) return;
        _items.Clear();
        _keys.Clear();
        Changed?.Invoke();
    }

    internal bool Restore(Entity entity)
    {
        if (!_keys.Add((entity.Kind, entity.Id))) return false;
        _items.Add(entity);
        return true;
    }

    public void NotifyChanged() => Changed?.Invoke();

    internal bool Rebind(IGameDatabase db)
    {
        if (_items.Count == 0) return false;
        var changed = false;
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var e = _items[i];
            if (db.Find(e.Kind, e.Id) is not { } fresh)
            {
                _items.RemoveAt(i);
                _keys.Remove((e.Kind, e.Id));
                changed = true;
                continue;
            }
            if (fresh != e)
            {
                _items[i] = fresh;
                changed = true;
            }
        }
        return changed;
    }
}
