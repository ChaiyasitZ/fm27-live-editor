using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.App.Services;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Presets;
using FMOpenEditor.Core.Search;

namespace FMOpenEditor.App.ViewModels;

public sealed record PresetOpOption(PresetOp Op, string Label)
{
    public static readonly IReadOnlyList<PresetOpOption> All =
    [
        new(PresetOp.Set, "Set to"), new(PresetOp.Add, "Add"), new(PresetOp.Multiply, "Multiply by"),
        new(PresetOp.AtLeast, "Raise to at least"), new(PresetOp.AtMost, "Lower to at most"),
    ];

    public override string ToString() => Label;
}

public sealed record QuickFilterOption(string Id, string Label, string Description);

public sealed partial class ColumnOption : ObservableObject
{
    private readonly Action _onChanged;

    public ColumnDef Def { get; }
    public string Label => Def.Header;
    public bool IsLocked { get; }
    public bool DefaultVisible { get; }

    [ObservableProperty] private bool _isVisible;

    public ColumnOption(ColumnDef def, bool defaultVisible, bool isLocked, Action onChanged)
    {
        Def = def;
        DefaultVisible = defaultVisible;
        IsLocked = isLocked;
        _isVisible = defaultVisible;
        _onChanged = onChanged;
    }

    partial void OnIsVisibleChanged(bool value) => _onChanged();
}

/// <summary>A list of one entity kind with search, presets, mass edit and the detail editor.</summary>
public sealed partial class BrowserViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly PresetLibrary _presets;
    private readonly Action<string> _status;
    private readonly Action<Entity, Entity> _compare;
    private readonly Action<Entity> _navigate;
    private readonly RelationIndex? _relations;
    private readonly Action<Entity>? _transfer;
    private readonly Action<Entity>? _findSimilar;
    private readonly Func<IReadOnlyList<Entity>>? _source;
    private List<EntityRow> _selection = [];
    private bool _refreshQueued;
    private string? _sortKey;
    private bool _sortDescending;
    private bool _truncated;
    private CancellationTokenSource? _searchCts;

    /// <summary>The column the rows are ordered by, and which way; the view marks its header.</summary>
    public string? SortKey => _sortKey;
    public bool SortDescending => _sortDescending;
    public event Action? SortChanged;
    public event Action? ColumnsChanged;

    private bool _suppressColumnUpdate;
    public EntityKind Kind { get; }
    public string Title { get; }
    public IReadOnlyList<ColumnDef> Columns { get; private set; }
    public IReadOnlyList<ColumnOption> AvailableColumns { get; }
    public bool HasColumnChooser => AvailableColumns.Count > 1;
    public BatchObservableCollection<EntityRow> Rows { get; } = [];
    public ObservableCollection<FilterRowViewModel> Filters { get; } = [];
    public IReadOnlyList<PropertyDef> FilterProperties { get; }
    public IReadOnlyList<PropertyDef> EditableProperties { get; }
    [ObservableProperty] private IReadOnlyList<Preset> _quickPresets = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOtherPresets))] private IReadOnlyList<Preset> _otherPresets = [];
    public bool HasOtherPresets => OtherPresets.Count > 0;
    public IReadOnlyList<QuickFilterOption> QuickFilters { get; }
    public ObservableCollection<SavedSearchDef> SavedSearches { get; } = [];
    public bool HasSavedSearches => SavedSearches.Count > 0;
    public bool HasQuickFilters => QuickFilters.Count > 0 || SavedSearches.Count > 0;
    public IReadOnlyList<PresetOpOption> MassOps => PresetOpOption.All;
    public bool IsPeople => Kind is EntityKind.Player or EntityKind.Staff;
    public bool IsMassBool => MassProperty?.Kind == ValueKind.Boolean;
    public bool IsMassChoice => MassProperty?.Kind == ValueKind.Choice;
    public bool IsMassText => !IsMassBool && !IsMassChoice;
    public IReadOnlyList<PresetOpOption> AvailableMassOps => MassProperty?.IsNumeric == true ? PresetOpOption.All : [PresetOpOption.All[0]];
    public IReadOnlyList<string> MassChoiceOptions => IsMassBool ? ["Yes", "No"] : MassProperty?.Choices ?? [];

    [ObservableProperty] private string? _searchText;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private EntityEditorViewModel? _editor;
    [ObservableProperty] private bool _showFilters;
    [ObservableProperty] private bool _showMassEdit;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasActiveQuickFilter))] private string? _activeQuickFilter;
    public bool HasActiveQuickFilter => ActiveQuickFilter is not null;

    [ObservableProperty] private PropertyDef? _massProperty;
    [ObservableProperty] private PresetOpOption _massOp = PresetOpOption.All[0];
    [ObservableProperty] private string? _massValue;
    [ObservableProperty] private int _massChoiceIndex;
    [ObservableProperty] private string? _newPresetName;
    [ObservableProperty] private bool _newPresetQuick;
    [ObservableProperty] private string? _newSavedSearchName;

    public BrowserViewModel(EditorSession session, EntityKind kind, PresetLibrary presets,
        Action<string> status, Action<Entity, Entity> compare, Action<Entity>? navigate = null, RelationIndex? relations = null,
        Action<Entity>? transfer = null, Func<IReadOnlyList<Entity>>? source = null, string? title = null,
        Action<Entity>? findSimilar = null, bool preserveOrder = false)
    {
        _transfer = transfer;
        _findSimilar = findSimilar;
        _session = session;
        _presets = presets;
        _status = status;
        _compare = compare;
        _navigate = navigate ?? Open;
        _relations = relations;
        Kind = kind;
        _source = source;
        Title = title ?? PropertyCatalog.Plural(kind);

        // The five original kinds have hand-picked columns; the rest show their first few mapped fields.
        var hasDirectContinent = session.IsSupported(kind, "Continent");
        var columns = DefaultColumns(kind)
            .Where(c => !(c.Key == "Continent_Ncti" && hasDirectContinent))
            .Where(c => session.IsSupported(kind, c.Key));
        var defaults = (kind > EntityKind.Nation ? columns.Take(8) : columns).ToList();
        var seenCols = defaults.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var options = defaults
            .Select(c => new ColumnOption(c, defaultVisible: true, isLocked: c.Key == PropertyCatalog.DisplayName, OnColumnVisibilityChanged))
            .ToList();
        foreach (var extra in ExtraColumns(kind).Where(c => !seenCols.Contains(c.Key) && session.IsSupported(kind, c.Key)))
        {
            seenCols.Add(extra.Key);
            options.Add(new ColumnOption(extra, defaultVisible: false, isLocked: false, OnColumnVisibilityChanged));
        }
        AvailableColumns = options;
        if (AppServices.Settings.VisibleColumns.TryGetValue(kind.ToString(), out var savedCols) && savedCols.Count > 0)
        {
            var savedSet = savedCols.ToHashSet(StringComparer.Ordinal);
            _suppressColumnUpdate = true;
            try
            {
                foreach (var opt in options) opt.IsVisible = opt.IsLocked || savedSet.Contains(opt.Def.Key);
            }
            finally
            {
                _suppressColumnUpdate = false;
            }
            var restored = options.Where(c => c.IsVisible || c.IsLocked).Select(c => c.Def).ToList();
            Columns = restored.Count > 1 ? restored : defaults;
        }
        else
        {
            Columns = defaults;
        }
        FilterProperties = PropertyCatalog.For(kind).Where(p => session.IsSupported(kind, p.Key)).ToList();
        EditableProperties = PropertyCatalog.For(kind).Where(p => session.CanEdit(kind, p.Key)).ToList();
        _massProperty = EditableProperties.FirstOrDefault();

        // Best first: people by current ability, clubs by bank balance (unless the caller wants source order kept).
        var defaultSort = kind switch
        {
            EntityKind.Player or EntityKind.Staff => "CurrentAbility",
            EntityKind.Club => "Finance.Balance",
            _ => null,
        };
        if (!preserveOrder && defaultSort is not null && Columns.Any(c => c.Key == defaultSort))
        {
            _sortKey = defaultSort;
            _sortDescending = true;
        }

        ReloadPresets();

        var qf = new List<QuickFilterOption>();
        if (kind == EntityKind.Player)
        {
            if (FilterProperties.Any(p => p.Key == "Age") && FilterProperties.Any(p => p.Key == "PotentialAbility"))
                qf.Add(new("wonderkids", "Wonderkids", "Age ≤ 21 and Potential ability ≥ 150"));
            if (FilterProperties.Any(p => p.Key == "Contract.Club"))
                qf.Add(new("free-agents", "Free agents", "Players currently without a club"));
            if (FilterProperties.Any(p => p.Key == "Contract.Expiry"))
                qf.Add(new("expiring", "Expiring (6m)", "Contract expires within the next 6 months"));
            if (FilterProperties.Any(p => p.Key == "Contract.TransferListed"))
                qf.Add(new("transfer-listed", "Transfer listed", "Players currently listed for transfer"));
            if (FilterProperties.Any(p => p.Key == "Loan.Club"))
                qf.Add(new("on-loan", "On loan", "Players currently out on loan at another club"));
            if (FilterProperties.Any(p => p.Key == "IsInjured"))
                qf.Add(new("injured", "Injured", "Players with an active injury"));
        }
        QuickFilters = qf;
        ReloadSavedSearches();

        _presets.Changed += OnPresetsChanged;
        session.Shortlist.Changed += OnShortlistChanged;
        session.ValuesChanged += QueueRefresh;
        session.CopiedStatsChanged += () => Editor?.NotifyCopiedStats();
        ImageService.Instance.Changed += OnPicturesChanged;
        Search();
    }

    private static IEnumerable<ColumnDef> DefaultColumns(EntityKind kind) => kind switch
    {
        EntityKind.Player =>
        [
            new(PropertyCatalog.DisplayName, "Name", 180), new("Age", "Age", 50), new("BestPosition", "Pos", 62),
            new("Contract.Club", "Club", 150), new("Nation", "Nation", 110),
            new("CurrentAbility", "CA", 50), new("PotentialAbility", "PA", 50),
            new("Value", "Value", 78), new("Contract.Wage", "Wage", 72), new("Contract.Expiry", "Expires", 92),
        ],
        EntityKind.Staff =>
        [
            new(PropertyCatalog.DisplayName, "Name", 180), new("Age", "Age", 50), new("Role", "Role", 150),
            new("Contract.Club", "Club", 150), new("Nation", "Nation", 110),
            new("CurrentAbility", "CA", 50), new("PotentialAbility", "PA", 50),
        ],
        EntityKind.Club =>
        [
            new(PropertyCatalog.DisplayName, "Name", 180), new("League", "League", 150), new("Nation", "Nation", 110),
            new("Reputation", "Rep", 64), new("Finance.Balance", "Balance", 90), new("Finance.TransferBudget", "Transfer", 90),
            new("Standing.Position", "Pos", 48), new("Standing.Points", "Pts", 48),
        ],
        EntityKind.Competition =>
        [
            new(PropertyCatalog.DisplayName, "Name", 220), new("Nation", "Nation", 120),
            new("Reputation", "Rep", 64), new("PrizeMoney", "Prize money", 100),
        ],
        EntityKind.Nation =>
        [
            new(PropertyCatalog.DisplayName, "Name", 200),
            new("Continent", "Continent", 150),
            new("Continent_Ncti", "Continent", 150),
            new("Reputation", "Rep", 64), new("Rules.EuFreeMovement", "EU free movement", 130),
        ],
        // No hand-picked list: lead with what identifies a record (links to other records, then
        // capacities and reputations), and leave dates and colour numbers to the editor.
        _ => PropertyCatalog.For(kind)
            .Where(p => p.Key != "Name")
            .OrderBy(p => p.Key == PropertyCatalog.DisplayName ? 0
                : p.Category == "Colours" ? 9
                : p.Kind == ValueKind.Reference ? 1
                : p.Label.Contains("capacity", StringComparison.OrdinalIgnoreCase) || p.Label.Contains("reputation", StringComparison.OrdinalIgnoreCase) ? 2
                : p.Kind is ValueKind.Choice or ValueKind.Text ? 3
                : p.Kind is ValueKind.Integer or ValueKind.Money ? 4
                : 6)
            .Select(p => new ColumnDef(p.Key, p.Key == PropertyCatalog.DisplayName ? "Name" : p.Label,
                p.Key == PropertyCatalog.DisplayName ? 220 : p.Kind is ValueKind.Text or ValueKind.Reference ? 150 : 110)),
    };

    private static IEnumerable<ColumnDef> ExtraColumns(EntityKind kind) => kind switch
    {
        EntityKind.Player =>
        [
            new("Morale", "Morale", 64),
            new("Loan.Club", "On loan", 130),
            new("Condition", "Cond", 64),
            new("MatchSharpness", "Sharp", 64),
            new("IsInjured", "Injured", 68),
            new("IsBanned", "Banned", 68),
            new("Contract.Happiness", "Happy", 64),
            new("Contract.SquadNumber", "No.", 52),
            new("LeftFoot", "L Foot", 60),
            new("RightFoot", "R Foot", 60),
            new("Height", "Height", 64),
            new("TeamCohesion", "Cohesion", 72),
            new("TacticalFamiliarity", "Tactics", 68),
        ],
        EntityKind.Staff =>
        [
            new("Contract.Wage", "Wage", 78),
            new("Contract.Expiry", "Expires", 92),
            new("Reputation.Current", "Rep", 64),
            new("Manager.Unsackable", "Unsackable", 84),
        ],
        EntityKind.Club =>
        [
            new("TeamCohesion", "Cohesion", 72),
            new("TacticalFamiliarity", "Tactics", 68),
            new("Finance.WageBudget", "Wage budget", 96),
            new("Finance.ScoutingBudget", "Scouting", 90),
            new("Finance.TransferRevenueRetained", "Retained %", 80),
            new("Finance.SugarDaddy", "Benefactor", 110),
            new("Facilities.Training", "Training", 72),
            new("Facilities.Youth", "Youth", 64),
        ],
        _ => [],
    };

    private void OnColumnVisibilityChanged()
    {
        if (_suppressColumnUpdate) return;
        ApplyColumns(persist: true);
    }

    private void ApplyColumns(bool persist)
    {
        Columns = AvailableColumns.Where(c => c.IsVisible || c.IsLocked).Select(c => c.Def).ToList();
        if (persist)
        {
            AppServices.Settings.VisibleColumns[Kind.ToString()] = Columns.Select(c => c.Key).ToList();
            AppServices.Settings.Save();
        }
        foreach (var r in Rows) r.Refresh(_session, Columns);
        ColumnsChanged?.Invoke();
    }

    [RelayCommand]
    private void ResetColumns()
    {
        _suppressColumnUpdate = true;
        try
        {
            foreach (var c in AvailableColumns) c.IsVisible = c.DefaultVisible;
        }
        finally
        {
            _suppressColumnUpdate = false;
        }
        AppServices.Settings.VisibleColumns.Remove(Kind.ToString());
        AppServices.Settings.Save();
        ApplyColumns(persist: false);
    }

    /// <summary>Exports the current visible rows and columns to a UTF-8 BOM CSV file.</summary>
    public int ExportCsv(string path)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(string.Join(",", Columns.Select(c => CsvEscape(c.Header))));
        foreach (var row in Rows)
            sb.AppendLine(string.Join(",", Columns.Select(c => CsvEscape(row[c.Key]))));
        File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        _status($"Exported {Rows.Count:N0} {PropertyCatalog.Plural(Kind).ToLowerInvariant()} to {Path.GetFileName(path)}.");
        return Rows.Count;
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\r') || value.Contains('\n'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }

    public IReadOnlyList<Entity> SelectedEntities => _selection.Select(r => r.Entity).ToList();

    /// <summary>Called by the view when grid selection changes.</summary>
    public void SetSelection(IEnumerable<EntityRow> rows)
    {
        _selection = rows.ToList();
        SelectedCount = _selection.Count;
        var first = _selection.FirstOrDefault();
        if (first is null) return;
        if (Editor?.Entity != first.Entity) Editor = NewEditor(first.Entity);
    }

    private EntityEditorViewModel NewEditor(Entity entity) => new(_session, entity, _relations, _navigate, _transfer, _status, _findSimilar);

    /// <summary>Players can be moved to another club from the row menu.</summary>
    public bool CanTransfer => _transfer is not null && Kind == EntityKind.Player && _session.Transfers.CanTransfer;

    /// <summary>Active loans can be terminated from the row menu.</summary>
    public bool CanTerminateLoan => Kind == EntityKind.Player && _session.Transfers.CanTerminateLoan;

    /// <summary>Raised when <see cref="Open"/> wants the grid to select and show a row.</summary>
    public event Action<EntityRow>? RevealRequested;

    /// <summary>
    /// Shows <paramref name="entity"/> in the editor and selects its row, adding the row on top
    /// when the current search doesn't include it.
    /// </summary>
    public void Open(Entity entity)
    {
        if (entity.Kind != Kind) return;
        var row = Rows.FirstOrDefault(r => r.Entity == entity);
        if (row is null)
        {
            row = new EntityRow(entity);
            row.Refresh(_session, Columns);
            Rows.Insert(0, row);
            IsEmpty = false;
        }
        Editor = NewEditor(entity);
        RevealRequested?.Invoke(row);
    }

    /// <summary>The entity a reference cell points at (the player's club, the club's nation), if any.</summary>
    public Entity? ReferenceAt(EntityRow row, string key)
    {
        var def = PropertyCatalog.Get(Kind, key);
        if (def.Kind != ValueKind.Reference || def.RefKind is not { } refKind) return null;
        return _session.TryRead(row.Entity, key) is int id ? _session.Database.Find(refKind, id) : null;
    }

    /// <summary>Double-click on a reference cell: open what it points at in its own page.</summary>
    public void OpenReference(EntityRow row, string key)
    {
        if (ReferenceAt(row, key) is { } target) _navigate(target);
    }

    partial void OnSearchTextChanged(string? value)
    {
        if (_session.Database.IsLive) SearchAsync();
        else Search();
    }

    private bool TryBuildFilters(out List<Filter> filters)
    {
        try
        {
            filters = Filters.Select(f => f.ToFilter()).OfType<Filter>().ToList();
            return true;
        }
        catch (FormatException ex)
        {
            _status(ex.Message);
            filters = [];
            return false;
        }
    }

    private async void SearchAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var ct = cts.Token;

        if (!TryBuildFilters(out var filters)) return;

        var source = _source?.Invoke();
        var query = new SearchQuery { Kind = Kind, Source = source, Text = SearchText, Filters = filters, SortKey = _sortKey, SortDescending = _sortDescending };
        List<Entity> found;
        try
        {
            found = await Task.Run(() => SearchEngine.Run(_session, query, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (ct.IsCancellationRequested) return;
        ApplyResults(found, source, query.Limit);
    }

    [RelayCommand]
    private void Search()
    {
        _searchCts?.Cancel();
        if (!TryBuildFilters(out var filters)) return;

        var source = _source?.Invoke();
        var query = new SearchQuery { Kind = Kind, Source = source, Text = SearchText, Filters = filters, SortKey = _sortKey, SortDescending = _sortDescending };
        var found = SearchEngine.Run(_session, query);
        ApplyResults(found, source, query.Limit);
    }

    private void ApplyResults(List<Entity> found, IReadOnlyList<Entity>? source, int limit)
    {
        _truncated = found.Count >= limit;
        var rows = new List<EntityRow>(found.Count);
        foreach (var e in found)
        {
            var r = new EntityRow(e);
            r.Refresh(_session, Columns);
            rows.Add(r);
        }

        Rows.ReplaceAll(rows);
        IsEmpty = Rows.Count == 0;

        var total = source?.Count ?? _session.GetAll(Kind).Count;
        var plural = PropertyCatalog.Plural(Kind).ToLowerInvariant();
        Summary = found.Count >= limit
            ? $"Showing first {found.Count:N0} of {total:N0} — narrow your search"
            : found.Count == total ? $"{total:N0} {plural}" : $"{found.Count:N0} of {total:N0} {plural}";
    }

    public void SortBy(string key)
    {
        _sortDescending = _sortKey == key ? !_sortDescending : PropertyCatalog.Get(Kind, key).IsNumeric;
        _sortKey = key;
        SortChanged?.Invoke();
        // A capped result list only holds the top of the old order: ask the search for the new top.
        if (_truncated)
        {
            Search();
            return;
        }
        var sorted = Sort(Rows, key, _sortDescending);
        Rows.ReplaceAll(sorted);
    }

    private static List<EntityRow> Sort(IEnumerable<EntityRow> rows, string key, bool descending)
    {
        var list = rows.ToList();
        list.Sort((a, b) => Values.Compare(a.Raw(key), b.Raw(key)) * (descending ? -1 : 1));
        return list;
    }

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            foreach (var r in Rows) r.Refresh(_session, Columns);
            Editor?.Reload();
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    private void AddFilter()
    {
        Filters.Add(new FilterRowViewModel(_session, FilterProperties));
        ShowFilters = true;
    }

    [RelayCommand]
    private void RemoveFilter(FilterRowViewModel row)
    {
        Filters.Remove(row);
        Search();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        ActiveQuickFilter = null;
        Filters.Clear();
        SearchText = null;
        Search();
    }

    [RelayCommand]
    private void ApplyQuickFilter(QuickFilterOption option)
    {
        if (ActiveQuickFilter == option.Id)
        {
            ClearFilters();
            return;
        }
        ActiveQuickFilter = option.Id;
        Filters.Clear();
        void AddRow(string key, FilterOp op, string? val = null, string? val2 = null)
        {
            if (FilterProperties.FirstOrDefault(p => p.Key == key) is not { } prop) return;
            Filters.Add(new FilterRowViewModel(_session, FilterProperties)
            {
                SelectedProperty = prop,
                Op = OpOption.All.First(o => o.Op == op),
                Value = val,
                Value2 = val2,
            });
        }

        switch (option.Id)
        {
            case "wonderkids":
                AddRow("Age", FilterOp.AtMost, "21");
                AddRow("PotentialAbility", FilterOp.AtLeast, "150");
                break;
            case "free-agents":
                AddRow("Contract.Club", FilterOp.IsEmpty);
                break;
            case "expiring":
                AddRow("Contract.Expiry", FilterOp.Between,
                    _session.GameDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    _session.GameDate.AddMonths(6).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case "transfer-listed":
                AddRow("Contract.TransferListed", FilterOp.Equals, "yes");
                break;
            case "on-loan":
                AddRow("Loan.Club", FilterOp.IsNotEmpty);
                break;
            case "injured":
                AddRow("IsInjured", FilterOp.Equals, "yes");
                break;
        }
        Search();
    }

    partial void OnMassPropertyChanged(PropertyDef? value)
    {
        OnPropertyChanged(nameof(IsMassBool));
        OnPropertyChanged(nameof(IsMassChoice));
        OnPropertyChanged(nameof(IsMassText));
        OnPropertyChanged(nameof(AvailableMassOps));
        OnPropertyChanged(nameof(MassChoiceOptions));
        if (!AvailableMassOps.Contains(MassOp)) MassOp = AvailableMassOps[0];
        MassChoiceIndex = 0;
    }

    [RelayCommand]
    private void ToggleFilters()
    {
        ShowFilters = !ShowFilters;
        if (ShowFilters && Filters.Count == 0) AddFilter();
    }

    [RelayCommand] private void ToggleMassEdit() => ShowMassEdit = !ShowMassEdit;

    private void ReloadPresets()
    {
        var forKind = _presets.Presets.Where(p => p.Target == Kind).ToList();
        QuickPresets = forKind.Where(p => p.Quick).ToList();
        OtherPresets = forKind.Where(p => !p.Quick).ToList();
    }

    private void OnPresetsChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) ReloadPresets();
        else Dispatcher.UIThread.Post(ReloadPresets);
    }

    private void OnShortlistChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Editor?.NotifyShortlistChanged();
        else Dispatcher.UIThread.Post(() => Editor?.NotifyShortlistChanged());
    }

    private void ReloadSavedSearches()
    {
        SavedSearches.Clear();
        foreach (var s in AppServices.Settings.SavedSearches
            .Where(x => string.Equals(x.Kind, Kind.ToString(), StringComparison.OrdinalIgnoreCase)))
        {
            SavedSearches.Add(s);
        }
        OnPropertyChanged(nameof(HasSavedSearches));
        OnPropertyChanged(nameof(HasQuickFilters));
    }

    [RelayCommand]
    private void SaveCurrentSearch()
    {
        var name = NewSavedSearchName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            _status("Enter a name for the saved filter first.");
            return;
        }
        if (!TryBuildFilters(out _)) return;

        var rules = Filters
            .Where(f => f.SelectedProperty is not null && (!f.NeedsValue || !string.IsNullOrWhiteSpace(f.Value)))
            .Select(f => new SavedFilterRule
            {
                Property = f.SelectedProperty!.Key,
                Op = f.Op.Op.ToString(),
                Value = f.NeedsValue ? f.Value : null,
                Value2 = f.NeedsSecondValue ? f.Value2 : null,
            })
            .ToList();
        if (rules.Count == 0 && string.IsNullOrWhiteSpace(SearchText))
        {
            _status("Add at least one search term or condition before saving.");
            return;
        }

        var kindName = Kind.ToString();
        AppServices.Settings.SavedSearches.RemoveAll(s =>
            string.Equals(s.Kind, kindName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        AppServices.Settings.SavedSearches.Add(new SavedSearchDef
        {
            Name = name,
            Kind = kindName,
            Text = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
            Filters = rules,
        });
        AppServices.Settings.Save();
        ReloadSavedSearches();
        ActiveQuickFilter = "saved:" + name;
        NewSavedSearchName = null;
        _status($"Saved filter \"{name}\" to the Scout bar.");
    }

    [RelayCommand]
    private void ApplySavedSearch(SavedSearchDef? def)
    {
        if (def is null) return;
        var key = "saved:" + def.Name;
        if (ActiveQuickFilter == key)
        {
            ClearFilters();
            return;
        }
        ActiveQuickFilter = key;
        Filters.Clear();
        foreach (var rule in def.Filters)
        {
            if (FilterProperties.FirstOrDefault(p => p.Key == rule.Property) is not { } prop) continue;
            var op = Enum.TryParse<FilterOp>(rule.Op, ignoreCase: true, out var parsed)
                ? OpOption.All.FirstOrDefault(o => o.Op == parsed) ?? OpOption.All[0]
                : OpOption.All[0];
            Filters.Add(new FilterRowViewModel(_session, FilterProperties)
            {
                SelectedProperty = prop,
                Op = op,
                Value = rule.Value,
                Value2 = rule.Value2,
            });
        }
        SearchText = def.Text;
        Search();
    }

    [RelayCommand]
    private void DeleteSavedSearch(SavedSearchDef? def)
    {
        if (def is null) return;
        var removed = AppServices.Settings.SavedSearches.RemoveAll(s =>
            string.Equals(s.Kind, def.Kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(s.Name, def.Name, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;
        AppServices.Settings.Save();
        ReloadSavedSearches();
        if (ActiveQuickFilter == "saved:" + def.Name) ActiveQuickFilter = null;
        _status($"Deleted saved filter \"{def.Name}\".");
    }

    [RelayCommand]
    private void ApplyPreset(Preset preset)
    {
        var targets = SelectedEntities;
        if (preset.Scope == PresetScope.Selection && targets.Count == 0)
        {
            _status($"Select at least one row to apply {preset.Name}.");
            return;
        }
        var r = PresetEngine.Apply(_session, preset, targets);
        _status(Describe(preset.Name, r));
    }

    private object? ResolveMassEditValue()
    {
        if (MassProperty is null) throw new InvalidOperationException("Pick a property first.");
        if (IsMassBool) return MassChoiceIndex == 0;
        if (IsMassChoice) return Math.Clamp(MassChoiceIndex, 0, Math.Max(0, MassChoiceOptions.Count - 1));
        if (MassProperty.Kind == ValueKind.Money && MassOp.Op != PresetOp.Multiply && MassValue is not null)
            return ValueParser.ParseMoney(MassValue);
        if (MassOp.Op is PresetOp.Add or PresetOp.Multiply)
        {
            if (string.IsNullOrWhiteSpace(MassValue)
                || !double.TryParse(MassValue.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num))
                throw new FormatException($"'{MassValue}' isn't a valid number.");
            return num;
        }
        return ValueParser.Parse(_session, MassProperty, MassValue);
    }

    [RelayCommand]
    private void ApplyMassEdit()
    {
        if (MassProperty is null) return;
        var targets = SelectedEntities;
        if (targets.Count == 0)
        {
            _status("Select the rows to change first (Ctrl+A selects all results).");
            return;
        }
        try
        {
            var value = ResolveMassEditValue();
            var r = PresetEngine.MassEdit(_session, targets, MassProperty.Key, MassOp.Op, value);
            _status(Describe($"Mass edit of {MassProperty.Label}", r));
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NotSupportedException)
        {
            _status(ex.Message);
        }
    }

    [RelayCommand]
    private void SaveMassEditAsPreset()
    {
        var name = NewPresetName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            _status("Enter a name for the custom preset first.");
            return;
        }
        if (MassProperty is null) return;
        try
        {
            var value = ResolveMassEditValue();
            var preset = new Preset
            {
                Name = name,
                Description = $"Custom: {MassProperty.Label} ({MassOp.Label} {value})",
                Target = Kind,
                Category = PropertyCatalog.Plural(Kind),
                Order = 50,
                Quick = NewPresetQuick,
                Actions = [new PresetAction { Property = MassProperty.Key, Op = MassOp.Op, Value = value }],
            };
            _presets.SaveUserPreset(preset);
            NewPresetName = null;
            _status($"Saved custom preset \"{preset.Name}\".");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            _status(ex.Message);
        }
    }

    [RelayCommand]
    private void DeleteUserPreset(Preset? preset)
    {
        if (preset is null) return;
        if (_presets.DeleteUserPreset(preset))
            _status($"Deleted custom preset \"{preset.Name}\".");
    }

    [RelayCommand]
    private void AddToShortlist()
    {
        var added = 0;
        foreach (var e in SelectedEntities)
        {
            if (_session.Shortlist.Add(e)) added++;
        }
        _status(added > 0 ? $"Added {added} item(s) to shortlist." : "Selected item(s) are already in the shortlist.");
        Editor?.NotifyShortlistChanged();
    }

    [RelayCommand]
    private void RemoveFromShortlist()
    {
        var removed = 0;
        foreach (var e in SelectedEntities)
        {
            if (_session.Shortlist.Remove(e)) removed++;
        }
        _status(removed > 0 ? $"Removed {removed} item(s) from shortlist." : "None of the selected items were in the shortlist.");
        Editor?.NotifyShortlistChanged();
    }

    [RelayCommand]
    private void Compare()
    {
        if (_selection.Count != 2)
        {
            _status("Select exactly two rows to compare.");
            return;
        }
        _compare(_selection[0].Entity, _selection[1].Entity);
    }

    [RelayCommand]
    private void Transfer()
    {
        if (_selection.Count != 1)
        {
            _status("Select one player to transfer.");
            return;
        }
        if (CanTransfer) _transfer!(_selection[0].Entity);
    }

    [RelayCommand]
    private void TerminateLoan()
    {
        var n = 0;
        string? firstProblem = null;
        foreach (var e in SelectedEntities)
        {
            if (!_session.Transfers.IsOnLoan(e)) continue;
            if (_session.Transfers.TerminateLoanProblem(e) is { } p)
            {
                firstProblem ??= p;
                continue;
            }
            _session.Transfers.TerminateLoan(e);
            n++;
        }
        Editor?.Reload();
        _status(n > 0
            ? _session.AutoSave
                ? $"Terminated {n} loan(s)."
                : $"Terminated {n} loan(s). Save changes to apply in the game."
            : firstProblem ?? "None of the selected players are out on loan.");
    }

    [RelayCommand]
    private void ReleaseOnFree()
    {
        var n = 0;
        var action = CustomActions.Find("ReleaseOnFree")!;
        foreach (var e in SelectedEntities) n += action.Apply(_session, e, null) > 0 ? 1 : 0;
        _status(n > 0 ? $"Released {n} on a free transfer. Save changes to apply in the game."
                      : "Nothing to release (free agents, or contracts not supported for this version).");
    }

    [RelayCommand] private void Freeze() => Watch(WatchMode.Freeze);
    [RelayCommand] private void OnlyUp() => Watch(WatchMode.OnlyUp);

    private void Watch(WatchMode mode)
    {
        var n = 0;
        foreach (var e in SelectedEntities) n += _session.Watcher.WatchAttributes(e, mode) > 0 ? 1 : 0;
        _status(mode == WatchMode.Freeze ? $"Froze the attributes of {n}." : $"{n} can now only improve.");
        Editor?.Reload();
    }

    [RelayCommand]
    private void Unwatch()
    {
        foreach (var e in SelectedEntities) _session.Watcher.Unwatch(e);
        _status("Watch removed.");
        Editor?.Reload();
    }

    private static string Describe(string what, PresetResult r)
    {
        var s = r.Changes == 0 ? $"{what}: nothing to change." : $"{what}: {r.Changes} change(s) to {r.Entities} — ready to save.";
        if (r.Skipped.Count > 0) s += $" Not supported in this version: {string.Join(", ", r.Skipped.Take(4))}{(r.Skipped.Count > 4 ? "…" : "")}.";
        return s;
    }

    /// <summary>
    /// The display currency changed: rows show the new amounts, and the editor is rebuilt because its
    /// money boxes hold amounts (and limits) in the old currency.
    /// </summary>
    public void CurrencyChanged()
    {
        foreach (var r in Rows) r.Refresh(_session, Columns);
        if (Editor is not { } old) return;
        var tab = old.SelectedGroup?.Name;
        var editor = NewEditor(old.Entity);
        editor.SelectedGroup = editor.Tabs.FirstOrDefault(t => t.Name == tab) ?? editor.SelectedGroup;
        Editor = editor;
    }

    /// <summary>The graphics index finished loading (or was switched off): re-ask for every picture.</summary>
    private void OnPicturesChanged()
    {
        foreach (var r in Rows) r.Images.Reset();
        Editor?.Picture.Reload();
    }

    public void Detach()
    {
        _searchCts?.Cancel();
        _presets.Changed -= OnPresetsChanged;
        _session.Shortlist.Changed -= OnShortlistChanged;
        _session.ValuesChanged -= QueueRefresh;
        ImageService.Instance.Changed -= OnPicturesChanged;
    }
}
