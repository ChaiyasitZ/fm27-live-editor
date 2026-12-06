using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Search;

namespace FMOpenEditor.App.ViewModels;

public sealed class PropertyGroupViewModel : EditorTabViewModel
{
    private readonly Func<PropertyDef, PropertyEditorViewModel> _create;
    private readonly Dictionary<string, PropertyEditorViewModel> _byKey = [];
    private IReadOnlyList<PropertyEditorViewModel>? _editors;

    public PropertyGroupViewModel(string name, bool isAttributeGrid, IReadOnlyList<PropertyDef> definitions,
        Func<PropertyDef, PropertyEditorViewModel> create) : base(name)
    {
        IsAttributeGrid = isAttributeGrid;
        Definitions = definitions;
        _create = create;
    }

    public IReadOnlyList<PropertyDef> Definitions { get; }

    public PropertyEditorViewModel GetOrCreateEditor(PropertyDef def)
    {
        if (!_byKey.TryGetValue(def.Key, out var editor))
            _byKey[def.Key] = editor = _create(def);
        return editor;
    }

    public IReadOnlyList<PropertyEditorViewModel> Editors => _editors ??= Definitions.Select(GetOrCreateEditor).ToList();
    public bool IsLoaded => _editors is not null;
    public bool IsAttributeGrid { get; }

    public void ReloadLoaded()
    {
        foreach (var e in _byKey.Values) e.Load();
    }
}

/// <summary>The detail panel: every supported property of one entity, grouped into tabs by category.</summary>
public sealed partial class EntityEditorViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly Action<Entity>? _transfer;
    private readonly Action<Entity>? _findSimilar;

    public Entity Entity { get; }
    /// <summary>The field groups (Profile, Technical, …).</summary>
    public IReadOnlyList<PropertyGroupViewModel> Groups { get; }

    /// <summary>Every tab: the field groups, then who points here (a club's players, a nation's clubs).</summary>
    public IReadOnlyList<EditorTabViewModel> Tabs { get; }

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private string? _watchState;
    [ObservableProperty] private string? _abilityBadge;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsOnLoan), nameof(CanTerminateLoan))] private string? _loanBadge;
    [ObservableProperty] private string? _positionRatingsText;
    [ObservableProperty] private string? _positionRatingsTooltip;
    [ObservableProperty] private EditorTabViewModel? _selectedGroup;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFieldSearchActive), nameof(FieldSearchSummary), nameof(HasNoFieldMatches))]
    private string? _fieldSearchText;

    public ObservableCollection<PropertyEditorViewModel> FilteredEditors { get; } = [];
    public bool IsFieldSearchActive => !string.IsNullOrWhiteSpace(FieldSearchText);
    public bool HasNoFieldMatches => IsFieldSearchActive && FilteredEditors.Count == 0;
    public string FieldSearchSummary => FilteredEditors.Count == 1 ? "1 matching field" : $"{FilteredEditors.Count} matching fields";

    /// <summary>The face or badge shown in the header; hidden when the user has none.</summary>
    public EntityPicture Picture { get; }

    public bool IsFrozen => _session.Watcher.ModeOf(Entity) == WatchMode.Freeze;
    public bool IsOnlyUp => _session.Watcher.ModeOf(Entity) == WatchMode.OnlyUp;
    public bool IsWatched => IsFrozen || IsOnlyUp;
    public bool CanWatch => Entity.Kind is EntityKind.Player or EntityKind.Staff;
    public bool IsShortlisted => _session.Shortlist.Contains(Entity);
    public string ShortlistLabel => IsShortlisted ? "Shortlisted" : "Shortlist";
    public bool CanFindSimilar => IsPlayer && _findSimilar is not null;
    public bool IsOnLoan => _session.Transfers.IsOnLoan(Entity);
    public bool CanTerminateLoan => IsOnLoan && _session.Transfers.CanTerminateLoan;
    public string IdBadge => $"ID {Entity.Id}";

    public int UnsupportedCount { get; }
    public string? UnsupportedText => UnsupportedCount > 0 ? $"{UnsupportedCount} fields not mapped for this game version yet" : null;

    /// <summary>Record base address, for contributors working out offsets in Research.</summary>
    public string? AddressText => Entity.Address != 0 ? $"Record at 0x{Entity.Address:X}" : null;

    public EntityEditorViewModel(EditorSession session, Entity entity) : this(session, entity, null, null) { }

    /// <param name="relations">Reverse lookups for the related-list tabs; none are shown without it.</param>
    /// <param name="open">Opens another entity (a reference, a related row) in its own page.</param>
    /// <param name="transfer">Opens the Transfer window for a player; no Transfer button without it.</param>
    /// <param name="status">Shows a message in the status bar (copy and paste stats report there).</param>
    /// <param name="findSimilar">Opens a list of players with a similar attribute profile.</param>
    public EntityEditorViewModel(EditorSession session, Entity entity, RelationIndex? relations, Action<Entity>? open,
        Action<Entity>? transfer = null, Action<string>? status = null, Action<Entity>? findSimilar = null)
    {
        _session = session;
        _transfer = transfer;
        _status = status;
        _findSimilar = findSimilar;
        Entity = entity;
        Picture = new EntityPicture(entity, FMOpenEditor.Core.Graphics.GraphicSize.Large);

        var all = PropertyCatalog.For(entity.Kind);
        var supported = all.Where(p => session.IsSupported(entity.Kind, p.Key)).ToList();
        UnsupportedCount = all.Count - supported.Count;

        Groups = supported
            .Where(p => p.Key != PropertyCatalog.DisplayName)
            // A bonus the contract lacks or a human-manager-only field on an AI entity is hidden when it reads as null.
            .Where(p => (!p.HideWhenNull && p.Category != "Bonuses") || session.TryRead(entity, p.Key) is not null)
            .GroupBy(p => p.Category)
            .Select(g =>
            {
                var defs = g.ToList();
                var isAttrGrid = defs.Count > 0 && defs.All(d => d.IsAttribute);
                return new PropertyGroupViewModel(g.Key, isAttrGrid, defs,
                    p => PropertyEditorViewModel.Create(session, entity, p, open));
            })
            .ToList();
        var related = relations is null || open is null
            ? []
            : RelationSpec.For(entity.Kind)
                .Where(r => session.IsSupported(r.Kind, r.Key))
                .Select(r => (EditorTabViewModel)new RelatedListViewModel(session, relations, r, entity.Id, open));
        Tabs = [.. Groups, .. related];
        SelectedGroup = Tabs.FirstOrDefault();
        RefreshHeader();
    }

    /// <summary>Shows the Transfer button: players, when this game version can move them.</summary>
    public bool CanTransfer => _transfer is not null && Entity.Kind == EntityKind.Player && _session.Transfers.CanTransfer;

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void Transfer()
    {
        if (CanTransfer) _transfer!(Entity);
    }

    private readonly Action<string>? _status;

    /// <summary>Shows Copy stats and Paste stats: players only.</summary>
    public bool IsPlayer => Entity.Kind == EntityKind.Player;

    public bool CanPasteStats => IsPlayer && _session.CopiedStats is not null;

    public string PasteStatsTip => _session.CopiedStats is { } c
        ? $"Paste {c.From}'s CA, PA, attributes, positions and feet onto this player"
        : "Paste stats (copy a player's stats first)";

    /// <summary>Called when stats were copied anywhere, so the Paste button wakes up.</summary>
    public void NotifyCopiedStats()
    {
        OnPropertyChanged(nameof(CanPasteStats));
        OnPropertyChanged(nameof(PasteStatsTip));
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyStats()
    {
        if (!IsPlayer) return;
        _session.CopiedStats = StatsCopy.Copy(_session, Entity);
        NotifyCopiedStats();
        _status?.Invoke($"Copied {_session.CopiedStats.From}'s stats ({_session.CopiedStats.Values.Count} values). Open another player and press Paste stats.");
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void PasteStats()
    {
        if (!CanPasteStats) return;
        var stats = _session.CopiedStats!;
        var n = StatsCopy.Paste(_session, Entity, stats);
        Reload();
        _status?.Invoke(n == 0
            ? $"{Title} already has {stats.From}'s stats."
            : $"Pasted {stats.From}'s stats onto {Title}: {n} value(s) changed, ready to save.");
    }

    [RelayCommand]
    private void ToggleFreeze()
    {
        if (!CanWatch) return;
        if (IsFrozen)
        {
            _session.Watcher.Unwatch(Entity);
            _status?.Invoke($"Removed freeze on {Title}.");
        }
        else
        {
            _session.Watcher.WatchAttributes(Entity, WatchMode.Freeze);
            _status?.Invoke($"Froze the attributes of {Title}.");
        }
        RefreshHeader();
    }

    [RelayCommand]
    private void ToggleOnlyUp()
    {
        if (!CanWatch) return;
        if (IsOnlyUp)
        {
            _session.Watcher.Unwatch(Entity);
            _status?.Invoke($"Removed only-up watch on {Title}.");
        }
        else
        {
            _session.Watcher.WatchAttributes(Entity, WatchMode.OnlyUp);
            _status?.Invoke($"{Title} can now only improve.");
        }
        RefreshHeader();
    }

    [RelayCommand]
    private void ToggleShortlist()
    {
        var added = _session.Shortlist.Toggle(Entity);
        _status?.Invoke(added ? $"Added {Title} to shortlist." : $"Removed {Title} from shortlist.");
        NotifyShortlistChanged();
    }

    public void NotifyShortlistChanged()
    {
        OnPropertyChanged(nameof(IsShortlisted));
        OnPropertyChanged(nameof(ShortlistLabel));
    }

    [RelayCommand]
    private void FindSimilar()
    {
        if (CanFindSimilar) _findSimilar!(Entity);
    }

    [RelayCommand]
    private void TerminateLoan()
    {
        if (!CanTerminateLoan) return;
        try
        {
            _session.Transfers.TerminateLoan(Entity);
            var parent = _session.TryRead(Entity, "Contract.Club") is int cid ? _session.NameOf(EntityKind.Club, cid) : "their parent club";
            Reload();
            _status?.Invoke(_session.AutoSave
                ? $"Terminated {Title}'s loan — returned to {parent}."
                : $"Terminated {Title}'s loan — returning to {parent}. Save changes to apply in the game.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            _status?.Invoke(ex.Message);
        }
    }

    public void NotifyCopiedId() => _status?.Invoke($"Copied Unique ID {Entity.Id} to clipboard.");

    partial void OnFieldSearchTextChanged(string? value)
    {
        FilteredEditors.Clear();
        if (!string.IsNullOrWhiteSpace(value))
        {
            var q = SearchEngine.Normalize(value);
            var raw = value.Trim();
            foreach (var group in Groups)
            {
                foreach (var def in group.Definitions)
                {
                    if (SearchEngine.Normalize(def.Label).Contains(q, StringComparison.Ordinal)
                        || SearchEngine.Normalize(def.Category).Contains(q, StringComparison.Ordinal)
                        || def.Key.Contains(raw, StringComparison.OrdinalIgnoreCase))
                    {
                        FilteredEditors.Add(group.GetOrCreateEditor(def));
                    }
                }
            }
        }
        OnPropertyChanged(nameof(FieldSearchSummary));
        OnPropertyChanged(nameof(HasNoFieldMatches));
    }

    [RelayCommand]
    private void ClearFieldSearch() => FieldSearchText = null;

    public void Reload()
    {
        foreach (var g in Groups) g.ReloadLoaded();
        RefreshHeader();
    }

    private void RefreshHeader()
    {
        Title = _session.TryRead(Entity, PropertyCatalog.DisplayName) as string ?? Entity.ToString();
        Subtitle = Entity.Kind switch
        {
            EntityKind.Player or EntityKind.Staff => string.Join("  ·  ", new[]
            {
                Fmt("Age") is { Length: > 0 } age ? $"{age} years" : "",
                Fmt("Contract.Club"),
                Fmt("Nation"),
                Entity.Kind == EntityKind.Staff ? Fmt("Role") : "",
            }.Where(s => s.Length > 0 && s != "—")),
            EntityKind.Club => string.Join("  ·  ", new[] { Fmt("League"), Fmt("Nation") }.Where(s => s.Length > 0 && s != "—")),
            _ => Fmt("Nation"),
        };
        WatchState = _session.Watcher.ModeOf(Entity) switch
        {
            WatchMode.Freeze => "Attributes frozen",
            WatchMode.OnlyUp => "Attributes can only go up",
            _ => null,
        };
        if (Entity.Kind == EntityKind.Player)
        {
            var parts = new List<string>(3);
            if (_session.IsSupported(EntityKind.Player, "CurrentAbility") && _session.TryRead(Entity, "CurrentAbility") is { } ca)
                parts.Add($"CA {Values.ToDouble(ca):0}");
            if (_session.IsSupported(EntityKind.Player, "PotentialAbility") && _session.TryRead(Entity, "PotentialAbility") is { } pa)
                parts.Add($"PA {Values.ToDouble(pa):0}");
            if (_session.RecommendedAbility(Entity) is { } rca)
                parts.Add($"RCA {rca}");
            AbilityBadge = parts.Count > 0 ? string.Join(" · ", parts) : null;
            LoanBadge = _session.IsSupported(EntityKind.Player, "Loan.Club") && _session.TryRead(Entity, "Loan.Club") is int loanClubId
                ? $"On loan at {_session.NameOf(EntityKind.Club, loanClubId)}"
                : null;
            var ratings = _session.PositionalRatings(Entity);
            if (ratings.Count > 0)
            {
                PositionRatingsText = "Roles: " + string.Join(" · ", ratings.Take(3).Select(r => $"{r.Position} {r.EffectiveAbility}"));
                PositionRatingsTooltip = "Best positional suitability (effective ability / natural rating):\n"
                    + string.Join("\n", ratings.Take(6).Select(r => $"{r.Position}: {r.EffectiveAbility} (nat {r.NaturalRating})"));
            }
            else
            {
                PositionRatingsText = null;
                PositionRatingsTooltip = null;
            }
        }
        else
        {
            AbilityBadge = null;
            LoanBadge = null;
            PositionRatingsText = null;
            PositionRatingsTooltip = null;
        }
        OnPropertyChanged(nameof(IsFrozen));
        OnPropertyChanged(nameof(IsOnlyUp));
        OnPropertyChanged(nameof(IsWatched));
        OnPropertyChanged(nameof(IsOnLoan));
        OnPropertyChanged(nameof(CanTerminateLoan));
        NotifyShortlistChanged();
    }

    private string Fmt(string key) =>
        _session.IsSupported(Entity.Kind, key) && PropertyCatalog.Find(Entity.Kind, key) is not null ? _session.Format(Entity, key) : "";
}
