using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

public sealed record ColumnDef(string Key, string Header, double Width);

/// <summary>
/// An <see cref="ObservableCollection{T}"/> that can replace all items with a single Reset notification
/// instead of firing thousands of per-item Add events into the DataGrid.
/// </summary>
public sealed class BatchObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// A grid row. Cells are evaluated lazily on demand when the virtualized DataGrid binds visible rows,
/// so a 5,000-row search does not read 45,000 fields from process memory up front.
/// </summary>
public sealed class EntityRow : INotifyPropertyChanged
{
    private readonly Dictionary<string, string> _text = [];
    private readonly Dictionary<string, object?> _raw = [];
    private EditorSession? _session;
    private bool _hasPending;

    public EntityRow(Entity entity)
    {
        Entity = entity;
        Images.SetResolver(EnsureTarget);
    }

    public Entity Entity { get; }
    public bool HasPending => _hasPending;

    /// <summary>Faces and badges per column; see <see cref="RowImages"/>.</summary>
    public RowImages Images { get; } = new();

    public string this[string key] => _text.TryGetValue(key, out var s) ? s : LoadColumn(key).Text;
    public object? Raw(string key) => _raw.TryGetValue(key, out var v) ? v : LoadColumn(key).Raw;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh(EditorSession session, IEnumerable<ColumnDef> columns)
    {
        var hadLoaded = _text.Count > 0 || _raw.Count > 0;
        _session = session;
        _text.Clear();
        _raw.Clear();
        Images.Target(PropertyCatalog.DisplayName, Entity.Kind, Entity.Id);

        var pending = session.Changes.HasPending(Entity);
        var pendingChanged = _hasPending != pending;
        _hasPending = pending;

        if (hadLoaded)
        {
            // Avalonia's indexer bindings refresh on the indexer property's CLR name, "Item".
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        }
        if (hadLoaded || pendingChanged)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasPending)));
        }
    }

    private (string Text, object? Raw) LoadColumn(string key)
    {
        if (_session is not { } session) return ("", null);
        var def = PropertyCatalog.Get(Entity.Kind, key);
        var v = session.TryRead(Entity, key);
        var raw = def.Kind == ValueKind.Reference && v is int id && def.RefKind is { } k ? session.NameOf(k, id) : v;
        var text = Values.Format(def, v, session.NameOf);
        _raw[key] = raw;
        _text[key] = text;

        if (key == PropertyCatalog.DisplayName) Images.Target(key, Entity.Kind, Entity.Id);
        else if (def.Kind == ValueKind.Reference) Images.Target(key, v is int refId ? def.RefKind : null, v as int? ?? 0);
        return (text, raw);
    }

    private void EnsureTarget(string key)
    {
        if (key == PropertyCatalog.DisplayName)
        {
            Images.Target(key, Entity.Kind, Entity.Id);
            return;
        }
        if (!_raw.ContainsKey(key)) LoadColumn(key);
    }
}
