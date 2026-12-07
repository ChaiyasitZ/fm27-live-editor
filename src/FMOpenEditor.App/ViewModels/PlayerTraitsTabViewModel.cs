using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Search;

namespace FMOpenEditor.App.ViewModels;

/// <summary>One toggleable FM27 Player Trait checkbox inside the Traits tab.</summary>
public sealed partial class TraitItemViewModel : ObservableObject
{
    private readonly Action<TraitItemViewModel, bool> _onToggle;
    private bool _syncing;

    public PlayerTraitDef Trait { get; }
    public string Name => Trait.Name;
    public string Category => Trait.Category;
    public string? ConflictTooltip { get; }
    public bool IsEditable { get; }

    [ObservableProperty] private bool _isChecked;
    [ObservableProperty] private bool _isPending;

    public TraitItemViewModel(PlayerTraitDef trait, bool isEditable, Action<TraitItemViewModel, bool> onToggle)
    {
        Trait = trait;
        IsEditable = isEditable;
        _onToggle = onToggle;
        var conflicts = PlayerTraitsCatalog.ConflictsFor(trait.Bit)
            .Select(b => PlayerTraitsCatalog.ByBit.TryGetValue(b, out var t) ? t.Name : null)
            .Where(n => n is not null)
            .ToList();
        ConflictTooltip = conflicts.Count > 0
            ? $"Mutually exclusive with: {string.Join(", ", conflicts)}"
            : null;
    }

    public void SetCheckedSilent(bool value, bool pending)
    {
        _syncing = true;
        IsChecked = value;
        IsPending = pending;
        _syncing = false;
    }

    partial void OnIsCheckedChanged(bool value)
    {
        if (!_syncing) _onToggle(this, value);
    }
}

public sealed class TraitCategoryGroupViewModel(string name, IReadOnlyList<TraitItemViewModel> items)
{
    public string Name { get; } = name;
    public IReadOnlyList<TraitItemViewModel> Items { get; } = items;
}

/// <summary>Dedicated Traits (Preferred Moves) tab for players, backed by the 64-bit <c>PreferredMoves</c> bitmask.</summary>
public sealed partial class PlayerTraitsTabViewModel : EditorTabViewModel
{
    private readonly EditorSession _session;
    private readonly Entity _entity;
    private readonly Action<string>? _status;
    private readonly List<TraitItemViewModel> _allItems;

    [ObservableProperty] private string? _searchText;
    [ObservableProperty] private bool _autoClearConflicts = true;
    [ObservableProperty] private bool _showActiveOnly;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasActiveTraits))] private int _activeCount;
    [ObservableProperty] private string _summaryText = "";

    public ObservableCollection<TraitCategoryGroupViewModel> VisibleGroups { get; } = [];
    public bool IsEditable { get; }
    public bool HasActiveTraits => ActiveCount > 0;

    public PlayerTraitsTabViewModel(EditorSession session, Entity entity, Action<string>? status = null)
        : base("Traits")
    {
        _session = session;
        _entity = entity;
        _status = status;
        IsEditable = session.CanEdit(entity.Kind, PlayerTraitsCatalog.PropertyKey);
        _allItems = PlayerTraitsCatalog.All
            .Select(t => new TraitItemViewModel(t, IsEditable, OnItemToggled))
            .ToList();
        Reload();
    }

    private ulong ReadCurrentMask() =>
        _session.TryRead(_entity, PlayerTraitsCatalog.PropertyKey) is ulong u ? u : 0UL;

    private ulong ReadDatabaseMask()
    {
        try
        {
            return _session.Database.Read(_entity, PlayerTraitsCatalog.PropertyKey) is ulong u ? u : 0UL;
        }
        catch { return 0UL; }
    }

    public void Reload()
    {
        var current = ReadCurrentMask();
        var original = ReadDatabaseMask();
        var diff = current ^ original;
        foreach (var item in _allItems)
            item.SetCheckedSilent((current & item.Trait.Mask) != 0, (diff & item.Trait.Mask) != 0);
        ActiveCount = PlayerTraitsCatalog.CountActive(current);
        SummaryText = ActiveCount switch
        {
            0 => "No active traits · 61 available",
            1 => "1 active trait · 61 available",
            _ => $"{ActiveCount} active traits · 61 available",
        };
        RebuildVisibleGroups();
    }

    private void OnItemToggled(TraitItemViewModel item, bool enabled)
    {
        if (!IsEditable) return;
        var current = ReadCurrentMask();
        var next = PlayerTraitsCatalog.Toggle(current, item.Trait.Bit, enabled, AutoClearConflicts);
        if (next == current) return;
        _session.Set(_entity, PlayerTraitsCatalog.PropertyKey, next);
        Reload();
        var cleared = enabled && AutoClearConflicts
            ? PlayerTraitsCatalog.ConflictsFor(item.Trait.Bit).Count(b => (current & (1UL << b)) != 0)
            : 0;
        if (cleared > 0)
            _status?.Invoke($"Enabled \"{item.Name}\" (auto-cleared {cleared} conflicting trait(s)).");
    }

    [RelayCommand]
    private void ClearAll()
    {
        if (!IsEditable || ReadCurrentMask() == 0UL) return;
        _session.Set(_entity, PlayerTraitsCatalog.PropertyKey, 0UL);
        Reload();
        _status?.Invoke("Cleared all player traits.");
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = null;

    partial void OnSearchTextChanged(string? value) => RebuildVisibleGroups();
    partial void OnShowActiveOnlyChanged(bool value) => RebuildVisibleGroups();

    private void RebuildVisibleGroups()
    {
        VisibleGroups.Clear();
        var query = string.IsNullOrWhiteSpace(SearchText) ? null : SearchEngine.Normalize(SearchText);
        foreach (var cat in PlayerTraitsCatalog.Categories)
        {
            var matched = _allItems.Where(i =>
                i.Category == cat
                && (!ShowActiveOnly || i.IsChecked)
                && (query is null
                    || SearchEngine.Normalize(i.Name).Contains(query, StringComparison.Ordinal)
                    || SearchEngine.Normalize(i.Category).Contains(query, StringComparison.Ordinal)))
                .ToList();
            if (matched.Count > 0)
                VisibleGroups.Add(new TraitCategoryGroupViewModel(cat, matched));
        }
    }
}
