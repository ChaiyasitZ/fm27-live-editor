using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Search;

namespace FMOpenEditor.App.ViewModels;

/// <summary>One row in the detail editor. Subclasses pick the control via DataTemplates.</summary>
public abstract partial class PropertyEditorViewModel(EditorSession session, Entity entity, PropertyDef def) : ObservableObject
{
    protected EditorSession Session { get; } = session;
    public Entity Entity { get; } = entity;
    public PropertyDef Def { get; } = def;

    public string Label => Def.Label;
    public string? Tooltip => Def.Description ?? Def.Key;
    public bool IsEditable => Session.CanEdit(Entity.Kind, Def.Key);

    // Attributes sit two to a row, so they get a narrower label and spinner.
    public double LabelWidth => Def.IsAttribute ? 96 : 250;
    // The arrows take about 90 px; 150 leaves room for "$ 1,500" next to them, or "$ 1,500,000,000"
    // in a box without arrows (big money, see ShowSpinner). Attributes are 1-20 and need less.
    public double EditorWidth => Def.IsAttribute ? 108 : 150;

    [ObservableProperty] private bool _isPending;
    [ObservableProperty] private string? _error;

    private bool _loading;

    public static PropertyEditorViewModel Create(EditorSession s, Entity e, PropertyDef d, Action<Entity>? open = null) => d switch
    {
        { IsDerived: true } or { Kind: ValueKind.BitMask64 } => new ReadOnlyEditorViewModel(s, e, d),
        { Kind: ValueKind.Integer or ValueKind.Money or ValueKind.Decimal } => new NumberEditorViewModel(s, e, d),
        { Kind: ValueKind.Boolean } => new BoolEditorViewModel(s, e, d),
        { Kind: ValueKind.Date } => new DateEditorViewModel(s, e, d),
        { Kind: ValueKind.Choice } => new ChoiceEditorViewModel(s, e, d),
        { Kind: ValueKind.Reference } => new ReferenceEditorViewModel(s, e, d, open),
        _ => new TextEditorViewModel(s, e, d),
    };

    public void Load()
    {
        _loading = true;
        try
        {
            LoadValue(Session.TryRead(Entity, Def.Key));
            IsPending = Session.Changes.IsPending(Entity, Def.Key);
        }
        finally { _loading = false; }
    }

    protected abstract void LoadValue(object? value);

    protected void Commit(object? value)
    {
        if (_loading || !IsEditable) return;
        try
        {
            Session.Set(Entity, Def.Key, value);
            Error = null;
            IsPending = Session.Changes.IsPending(Entity, Def.Key);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }
}

public sealed partial class NumberEditorViewModel : PropertyEditorViewModel
{
    public NumberEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d)
    {
        // Money is edited in the currency chosen in Settings and stored in pounds.
        var rate = IsMoney ? Money.Current.Rate : 1;
        _minimum = (decimal)Math.Max(d.Min * rate, -1e24);
        _maximum = (decimal)Math.Min(d.Max * rate, 1e24);
        Increment = d.Kind == ValueKind.Money && d.Max > 1_000_000 ? 100_000 : d.Kind == ValueKind.Money ? 10 : d.Max >= 1000 ? 100 : 1;
        FormatString = d.Kind == ValueKind.Decimal ? "0.##" : "N0";
        Load();
    }

    // The range widens to take in whatever the game holds, so a value outside the catalog's range is
    // shown as it is instead of the spinner clipping it (and that clipped value being saved).
    [ObservableProperty] private decimal _minimum;
    [ObservableProperty] private decimal _maximum;
    public decimal Increment { get; }
    public string FormatString { get; }
    public bool IsMoney => Def.Kind == ValueKind.Money;
    public string CurrencySymbol => Money.Current.Symbol;
    // Wages, values and release clauses are typed, not stepped.
    public bool ShowSpinner => !(IsMoney && Def.Max > 1_000_000);

    [ObservableProperty] private decimal? _value;

    private decimal? _loaded;

    protected override void LoadValue(object? v)
    {
        decimal? shown = v is null ? null
            : IsMoney ? (decimal)Math.Round(Money.ToDisplay(Values.ToDouble(v)))
            : (decimal)Values.ToDouble(v);
        if (shown is { } n)
        {
            if (n < Minimum) Minimum = n;
            if (n > Maximum) Maximum = n;
        }
        _loaded = shown;
        Value = shown;
    }

    partial void OnValueChanged(decimal? value)
    {
        // Only the user's own changes are written; showing a value never changes it.
        if (value is { } shown && shown != _loaded)
        {
            _loaded = shown;
            Commit(IsMoney ? Money.ToBase((double)shown) : shown);
        }
        OnPropertyChanged(nameof(MoneyText));
    }

    // The short form (€1.5M) helps read big numbers; for small ones it would only repeat the box.
    public string MoneyText => Value is { } v && IsMoney && Math.Abs(v) >= 10_000 ? Values.FormatMoney(Money.ToBase((double)v)) : "";
}

public sealed partial class BoolEditorViewModel : PropertyEditorViewModel
{
    public BoolEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private bool _isChecked;

    protected override void LoadValue(object? v) => IsChecked = v is true;
    partial void OnIsCheckedChanged(bool value) => Commit(value);
}

public sealed partial class TextEditorViewModel : PropertyEditorViewModel
{
    public TextEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private string? _text;

    protected override void LoadValue(object? v) => Text = v as string ?? "";
    partial void OnTextChanged(string? value) => Commit(value ?? "");
}

public sealed partial class DateEditorViewModel : PropertyEditorViewModel
{
    public DateEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private DateTime? _date;

    protected override void LoadValue(object? v) => Date = v is DateOnly d ? d.ToDateTime(TimeOnly.MinValue) : null;
    partial void OnDateChanged(DateTime? value) => Commit(value is { } dt ? DateOnly.FromDateTime(dt) : null);
}

public sealed partial class ChoiceEditorViewModel : PropertyEditorViewModel
{
    public ChoiceEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    public IReadOnlyList<string> Choices => Def.Choices ?? [];

    [ObservableProperty] private int _selectedIndex = -1;

    protected override void LoadValue(object? v) => SelectedIndex = v is int i ? i : -1;
    partial void OnSelectedIndexChanged(int value)
    {
        if (value >= 0) Commit(value);
    }
}

public sealed record RefOption(int? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class ReferenceEditorViewModel : PropertyEditorViewModel
{
    private const int MaxPickerResults = 60;
    private static readonly RefOption NoneOption = new(null, "— none —");

    private sealed record CachedOptions(
        int Version,
        IReadOnlyList<RefOption> Options,
        IReadOnlyList<(RefOption Option, string Normalized)> Entries);

    private static readonly ConditionalWeakTable<EditorSession, ConcurrentDictionary<EntityKind, CachedOptions>> Cache = new();

    private readonly Action<Entity>? _open;

    public ReferenceEditorViewModel(EditorSession s, Entity e, PropertyDef d, Action<Entity>? open = null) : base(s, e, d)
    {
        _open = open;
        Load();
    }

    private static CachedOptions GetOrBuildOptions(EditorSession s, EntityKind kind)
    {
        var sessionCache = Cache.GetOrCreateValue(s);
        var version = s.NameVersionOf(kind);
        if (sessionCache.TryGetValue(kind, out var existing) && existing.Version == version)
            return existing;

        var all = s.GetAll(kind);
        if (all.Count > 1000)
        {
            Parallel.For(0, all.Count, i => _ = s.NameOf(kind, all[i].Id));
        }

        var sorted = all
            .Select(x => new RefOption(x.Id, s.NameOf(kind, x.Id)))
            .OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var options = new List<RefOption>(sorted.Count + 1) { NoneOption };
        var entries = new List<(RefOption Option, string Normalized)>(sorted.Count);
        foreach (var opt in sorted)
        {
            options.Add(opt);
            entries.Add((opt, SearchEngine.Normalize(opt.Name)));
        }

        var built = new CachedOptions(version, options, entries);
        sessionCache[kind] = built;
        return built;
    }

    public IReadOnlyList<RefOption> Options => GetOrBuildOptions(Session, Def.RefKind!.Value).Options;
    public ObservableCollection<RefOption> SearchResults { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanOpen), nameof(OpenTip), nameof(DisplayName), nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    private RefOption? _selected;

    [ObservableProperty] private string? _searchText;
    [ObservableProperty] private string _searchSummary = "";

    public string DisplayName => Selected?.Name ?? NoneOption.Name;
    public bool HasSelection => Selected?.Id is not null;

    /// <summary>Whether there is something to jump to (a value, and a page to show it in).</summary>
    public bool CanOpen => _open is not null && Selected?.Id is not null;
    public bool ShowOpen => _open is not null;
    public string OpenTip => Selected?.Id is null ? "" : $"Open {Selected.Name}";

    protected override void LoadValue(object? v) =>
        Selected = v is int id ? new RefOption(id, Session.NameOf(Def.RefKind!.Value, id)) : NoneOption;

    partial void OnSelectedChanged(RefOption? value)
    {
        if (value is not null) Commit(value.Id);
    }

    partial void OnSearchTextChanged(string? value) => RefreshSearch();

    /// <summary>Populates the picker's search list on demand (only when the user opens the picker).</summary>
    public void PrepareSearch()
    {
        if (!string.IsNullOrEmpty(SearchText)) SearchText = "";
        else RefreshSearch();
    }

    private void RefreshSearch()
    {
        var cached = GetOrBuildOptions(Session, Def.RefKind!.Value);
        SearchResults.Clear();
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            SearchResults.Add(NoneOption);
            var take = Math.Min(MaxPickerResults, cached.Entries.Count);
            for (var i = 0; i < take; i++) SearchResults.Add(cached.Entries[i].Option);
            SearchSummary = cached.Entries.Count > MaxPickerResults
                ? $"Showing first {MaxPickerResults} of {cached.Entries.Count:N0} — type to search"
                : $"{cached.Entries.Count:N0} option(s)";
            return;
        }

        var q = SearchEngine.Normalize(SearchText);
        var starts = new List<RefOption>();
        var contains = new List<RefOption>();
        var total = 0;
        foreach (var (opt, norm) in cached.Entries)
        {
            if (!norm.Contains(q, StringComparison.Ordinal)) continue;
            total++;
            if (norm.StartsWith(q, StringComparison.Ordinal))
            {
                if (starts.Count < MaxPickerResults) starts.Add(opt);
            }
            else if (starts.Count + contains.Count < MaxPickerResults)
            {
                contains.Add(opt);
            }
        }

        foreach (var opt in starts) SearchResults.Add(opt);
        var remaining = MaxPickerResults - starts.Count;
        for (var i = 0; i < Math.Min(remaining, contains.Count); i++) SearchResults.Add(contains[i]);

        SearchSummary = total == 0 ? "No matches"
            : total > MaxPickerResults ? $"Showing top {MaxPickerResults} of {total:N0} matches"
            : $"{total:N0} match(es)";
    }

    [RelayCommand]
    private void Choose(RefOption? option)
    {
        if (option is null) return;
        if (Session.Database.WriteProblem(Entity, Def.Key, option.Id) is { } problem)
        {
            Error = problem;
            return;
        }
        Error = null;
        Selected = option;
    }

    [RelayCommand]
    private void ClearSelection() => Choose(NoneOption);

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open()
    {
        if (Selected?.Id is { } id && Session.Database.Find(Def.RefKind!.Value, id) is { } target) _open?.Invoke(target);
    }
}

public sealed partial class ReadOnlyEditorViewModel : PropertyEditorViewModel
{
    public ReadOnlyEditorViewModel(EditorSession s, Entity e, PropertyDef d) : base(s, e, d) => Load();

    [ObservableProperty] private string _display = "";

    protected override void LoadValue(object? v) => Display = Values.Format(Def, v, Session.NameOf);
}
