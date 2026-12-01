using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

public sealed record WatchedEntity(Entity Entity, string Name, string Mode, int Count, bool IsFrozen)
{
    public EntityPicture Picture { get; } = new(Entity, FMOpenEditor.Core.Graphics.GraphicSize.Small);
    public string Icon => IsFrozen ? "snow" : "up";
}

public sealed record ScheduledTransferItem(
    ScheduledTransfer Transfer,
    Entity Player,
    Entity ToClub,
    string PlayerName,
    string ToClubName,
    string DateText,
    string FeeText)
{
    public EntityPicture Picture { get; } = new(Player, FMOpenEditor.Core.Graphics.GraphicSize.Small);
}

/// <summary>Everyone whose attributes are frozen/only-up, plus transfers scheduled for a future date.</summary>
public sealed partial class WatchListViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly Action<Entity>? _open;

    public ObservableCollection<WatchedEntity> Items { get; } = [];
    public ObservableCollection<ScheduledTransferItem> Transfers { get; } = [];

    public WatchListViewModel(EditorSession session, Action<Entity>? open = null)
    {
        _session = session;
        _open = open;
        session.Watcher.Changed += OnDataChanged;
        session.Transfers.Changed += OnDataChanged;
        Reload();
    }

    public bool HasItems => Items.Count > 0;
    public bool HasTransfers => Transfers.Count > 0;
    public bool IsEmpty => Items.Count == 0;
    public bool IsAllEmpty => Items.Count == 0 && Transfers.Count == 0;

    private void OnDataChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Reload();
        else Dispatcher.UIThread.Post(Reload);
    }

    private void Reload()
    {
        Items.Clear();
        foreach (var g in _session.Watcher.Watches.GroupBy(w => w.Entity))
        {
            var mode = g.First().Mode == WatchMode.Freeze ? "Frozen" : "Only up";
            Items.Add(new WatchedEntity(g.Key, _session.TryRead(g.Key, PropertyCatalog.DisplayName) as string ?? g.Key.ToString(),
                mode, g.Count(), g.First().Mode == WatchMode.Freeze));
        }

        Transfers.Clear();
        foreach (var t in _session.Transfers.Scheduled.OrderBy(x => x.Date))
        {
            var playerName = _session.TryRead(t.Request.Player, PropertyCatalog.DisplayName) as string ?? t.Request.Player.ToString();
            var clubName = _session.TryRead(t.Request.ToClub, PropertyCatalog.DisplayName) as string ?? t.Request.ToClub.ToString();
            var dateText = t.Date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
            var feeText = t.Request.Fee > 0 ? Money.Format(t.Request.Fee) : "Free";
            Transfers.Add(new ScheduledTransferItem(t, t.Request.Player, t.Request.ToClub, playerName, clubName, dateText, feeText));
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasTransfers));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsAllEmpty));
    }

    [RelayCommand] private void Open(WatchedEntity item) => _open?.Invoke(item.Entity);
    [RelayCommand] private void OpenPlayer(ScheduledTransferItem item) => _open?.Invoke(item.Player);
    [RelayCommand] private void OpenClub(ScheduledTransferItem item) => _open?.Invoke(item.ToClub);
    [RelayCommand] private void CancelTransfer(ScheduledTransferItem item) => _session.Transfers.Cancel(item.Player);
    [RelayCommand] private void ClearTransfers()
    {
        foreach (var t in _session.Transfers.Scheduled.ToList()) _session.Transfers.Cancel(t.Request.Player);
    }
    [RelayCommand] private void Remove(WatchedEntity item) => _session.Watcher.Unwatch(item.Entity);
    [RelayCommand] private void Clear() => _session.Watcher.Clear();

    public void Detach()
    {
        _session.Watcher.Changed -= OnDataChanged;
        _session.Transfers.Changed -= OnDataChanged;
    }
}
