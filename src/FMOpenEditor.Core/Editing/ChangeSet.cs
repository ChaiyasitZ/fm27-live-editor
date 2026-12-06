using System.Collections.Concurrent;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

public sealed record PendingChange(Entity Entity, string Key, object? Original, object? Value);

/// <summary>
/// Edits waiting to be written to the game, plus a history of saved batches so a save can be undone.
/// </summary>
public sealed class ChangeSet
{
    private readonly ConcurrentDictionary<(Entity, string), PendingChange> _pending = new();
    private readonly ConcurrentDictionary<Entity, int> _pendingByEntity = new();
    private readonly Stack<(IReadOnlyList<PendingChange> Changes, IReadOnlyList<MemoryPatch>? Patches)> _history = new();

    public IReadOnlyCollection<PendingChange> Pending => (IReadOnlyCollection<PendingChange>)_pending.Values;
    public int Count => _pending.Count;
    public bool CanUndo => _history.Count > 0;
    public IReadOnlyList<PendingChange>? PeekUndo() => _history.TryPeek(out var b) ? b.Changes : null;

    public event Action? Changed;

    public bool TryGet(Entity entity, string key, out object? value)
    {
        if (_pending.TryGetValue((entity, key), out var change))
        {
            value = change.Value;
            return true;
        }
        value = null;
        return false;
    }

    public bool IsPending(Entity entity, string key) => _pending.ContainsKey((entity, key));

    public bool HasPending(Entity entity) => _pendingByEntity.ContainsKey(entity);

    /// <summary>Stages a value. Staging the original value back removes the pending change.</summary>
    public void Stage(Entity entity, string key, object? original, object? value)
    {
        var hadExisting = _pending.TryGetValue((entity, key), out var existing);
        if (hadExisting) original = existing!.Original;

        if (Values.AreEqual(original, value))
        {
            if (_pending.TryRemove((entity, key), out _)) DecrementEntity(entity);
        }
        else
        {
            _pending[(entity, key)] = new PendingChange(entity, key, original, value);
            if (!hadExisting) _pendingByEntity.AddOrUpdate(entity, 1, (_, c) => c + 1);
        }
        Changed?.Invoke();
    }

    private void DecrementEntity(Entity entity)
    {
        while (_pendingByEntity.TryGetValue(entity, out var count))
        {
            if (count <= 1)
            {
                if (_pendingByEntity.TryRemove(new KeyValuePair<Entity, int>(entity, count))) return;
            }
            else if (_pendingByEntity.TryUpdate(entity, count - 1, count))
            {
                return;
            }
        }
    }

    /// <summary>Writes every pending change. Changes that fail stay pending and are returned.</summary>
    public IReadOnlyList<(PendingChange Change, Exception Error)> Commit(IGameDatabase db)
    {
        var done = new List<PendingChange>();
        var failed = new List<(PendingChange, Exception)>();
        var journal = db as IPatchJournal;
        journal?.StartRecording();
        try
        {
            // Apply loan terminations before transfers, and transfers before other contract fields,
            // so staging Terminate Loan + Transfer (or Sign Free Agent + Wage) in one Save always works in order.
            static int CommitPriority(PendingChange c) => c.Key switch
            {
                "Loan.Club" => 0,
                "Contract.Club" => 1,
                _ => 2,
            };
            foreach (var change in _pending.Values.OrderBy(CommitPriority).ToList())
            {
                try
                {
                    db.Write(change.Entity, change.Key, change.Value);
                    done.Add(change);
                    if (_pending.TryRemove((change.Entity, change.Key), out _)) DecrementEntity(change.Entity);
                }
                catch (Exception ex)
                {
                    failed.Add((change, ex));
                }
            }
        }
        finally
        {
            var patches = journal?.StopRecording();
            if (done.Count > 0) _history.Push((done, patches));
        }
        Changed?.Invoke();
        return failed;
    }

    /// <summary>
    /// Undoes the last saved batch. Against a live game this puts back the exact bytes the save
    /// overwrote, and only while the game still holds what was written. Otherwise nothing is written,
    /// the batch is dropped from the history (the game has moved past it) and
    /// <see cref="UndoRefusedException"/> is thrown.
    /// </summary>
    public int UndoLastCommit(IGameDatabase db)
    {
        if (!_history.TryPop(out var batch)) return 0;
        try
        {
            if (batch.Patches is not null && db is IPatchJournal journal) journal.Revert(batch.Patches);
            else for (var i = batch.Changes.Count - 1; i >= 0; i--)
                db.Write(batch.Changes[i].Entity, batch.Changes[i].Key, batch.Changes[i].Original);
        }
        finally { Changed?.Invoke(); }
        return batch.Changes.Count;
    }

    public void Discard()
    {
        _pending.Clear();
        _pendingByEntity.Clear();
        Changed?.Invoke();
    }

    /// <summary>Discards one staged edit, returning true when it was pending.</summary>
    public bool Discard(Entity entity, string key)
    {
        if (!_pending.TryRemove((entity, key), out _)) return false;
        DecrementEntity(entity);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Updates every staged pending change to point at the refreshed <see cref="Entity"/> instance
    /// (with its new memory address) after <see cref="IGameDatabase.Refresh"/>, dropping entities
    /// that no longer exist in the database.
    /// </summary>
    internal bool Rebind(IGameDatabase db)
    {
        if (_pending.IsEmpty) return false;
        var entries = _pending.Values.ToList();
        _pending.Clear();
        _pendingByEntity.Clear();
        var changed = false;
        foreach (var c in entries)
        {
            if (db.Find(c.Entity.Kind, c.Entity.Id) is not { } fresh)
            {
                changed = true;
                continue;
            }
            if (fresh != c.Entity) changed = true;
            _pending[(fresh, c.Key)] = fresh == c.Entity ? c : c with { Entity = fresh };
            _pendingByEntity.AddOrUpdate(fresh, 1, (_, count) => count + 1);
        }
        return changed;
    }
}
