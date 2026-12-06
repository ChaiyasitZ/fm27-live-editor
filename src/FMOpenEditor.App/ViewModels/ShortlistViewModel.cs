using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

public sealed record ShortlistItem(Entity Entity, string Name, string KindLabel, string Detail, string? Badge)
{
    public EntityPicture Picture { get; } = new(Entity, FMOpenEditor.Core.Graphics.GraphicSize.Small);
    public bool HasBadge => !string.IsNullOrEmpty(Badge);
}

/// <summary>Per-save shortlist of bookmarked players, staff, clubs or other records.</summary>
public sealed partial class ShortlistViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly Action<Entity>? _open;
    private readonly Action<Entity, Entity>? _compare;
    private readonly Action<string>? _status;

    public ObservableCollection<ShortlistItem> Items { get; } = [];

    public ShortlistViewModel(EditorSession session, Action<Entity>? open = null,
        Action<Entity, Entity>? compare = null, Action<string>? status = null)
    {
        _session = session;
        _open = open;
        _compare = compare;
        _status = status;
        session.Shortlist.Changed += OnChanged;
        session.ValuesChanged += OnChanged;
        Reload();
    }

    public bool IsEmpty => Items.Count == 0;
    public bool HasItems => Items.Count > 0;
    public bool CanCompareTopTwo => Items.Count(i => i.Entity.Kind == EntityKind.Player) >= 2;

    private void OnChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Reload();
        else Dispatcher.UIThread.Post(Reload);
    }

    private void Reload()
    {
        Items.Clear();
        foreach (var e in _session.Shortlist.Items)
        {
            var name = _session.TryRead(e, PropertyCatalog.DisplayName) as string ?? e.ToString();
            var detail = BuildDetail(e);
            var badge = BuildBadge(e);
            Items.Add(new ShortlistItem(e, name, e.Kind.ToString(), detail, badge));
        }
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(CanCompareTopTwo));
    }

    private string BuildDetail(Entity e)
    {
        string Fmt(string key) =>
            _session.IsSupported(e.Kind, key) && PropertyCatalog.Find(e.Kind, key) is not null
                ? _session.Format(e, key) : "";

        return e.Kind switch
        {
            EntityKind.Player => string.Join("  ·  ", new[]
            {
                Fmt("BestPosition"),
                Fmt("Age") is { Length: > 0 } a && a != "—" ? $"{a} yrs" : "",
                Fmt("Contract.Club"),
                Fmt("Nation"),
            }.Where(s => s.Length > 0 && s != "—")),
            EntityKind.Staff => string.Join("  ·  ", new[]
            {
                Fmt("Role"),
                Fmt("Contract.Club"),
                Fmt("Nation"),
            }.Where(s => s.Length > 0 && s != "—")),
            EntityKind.Club => string.Join("  ·  ", new[]
            {
                Fmt("League"),
                Fmt("Nation"),
                Fmt("Finance.Balance"),
            }.Where(s => s.Length > 0 && s != "—")),
            _ => Fmt("Nation"),
        };
    }

    private string? BuildBadge(Entity e)
    {
        if (e.Kind is EntityKind.Player or EntityKind.Staff && _session.IsSupported(e.Kind, "CurrentAbility"))
        {
            var ca = _session.TryRead(e, "CurrentAbility");
            var pa = _session.IsSupported(e.Kind, "PotentialAbility") ? _session.TryRead(e, "PotentialAbility") : null;
            if (ca is not null && pa is not null) return $"CA {Values.ToDouble(ca):0} / PA {Values.ToDouble(pa):0}";
            if (ca is not null) return $"CA {Values.ToDouble(ca):0}";
        }
        if (e.Kind == EntityKind.Club && _session.IsSupported(e.Kind, "Reputation") && _session.TryRead(e, "Reputation") is { } rep)
            return $"Rep {Values.ToDouble(rep):0}";
        return null;
    }

    [RelayCommand] private void Open(ShortlistItem item) => _open?.Invoke(item.Entity);

    [RelayCommand]
    private void Remove(ShortlistItem item)
    {
        _session.Shortlist.Remove(item.Entity);
        _status?.Invoke($"Removed {item.Name} from shortlist.");
    }

    [RelayCommand]
    private void Clear()
    {
        _session.Shortlist.Clear();
        _status?.Invoke("Shortlist cleared.");
    }

    [RelayCommand]
    private void CompareTopTwo()
    {
        var two = Items.Where(i => i.Entity.Kind == EntityKind.Player).Take(2).ToList();
        if (two.Count == 2) _compare?.Invoke(two[0].Entity, two[1].Entity);
    }

    public void Detach()
    {
        _session.Shortlist.Changed -= OnChanged;
        _session.ValuesChanged -= OnChanged;
    }
}
