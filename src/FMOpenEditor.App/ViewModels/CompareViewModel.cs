using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

public sealed record CompareRow(
    string Category,
    string Label,
    string A,
    string B,
    bool ABetter,
    bool BBetter,
    string Delta,
    bool IsDifferent,
    bool IsFirstInCategory,
    bool IsKeyAttribute = false);

/// <summary>Two players (or staff, clubs...) side by side; the better value of each attribute is highlighted.</summary>
public sealed partial class CompareViewModel : ObservableObject
{
    private readonly EditorSession _session;
    private readonly List<(string Key, CompareRow Row)> _allRows;

    public string NameA { get; }
    public string NameB { get; }
    public EntityPicture PictureA { get; }
    public EntityPicture PictureB { get; }
    public bool IsPlayerComparison { get; }
    public IReadOnlyList<string> PositionOptions => PlayerScouting.ComparePositionOptions;
    public IReadOnlyList<RadarAxis>? RadarA { get; }
    public IReadOnlyList<RadarAxis>? RadarB { get; }
    public bool HasRadar => RadarA is { Count: >= 3 } && RadarB is { Count: >= 3 };
    public ObservableCollection<CompareRow> Rows { get; } = [];

    [ObservableProperty] private bool _differencesOnly;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelectedPosition))] private string _selectedPosition = "All";
    [ObservableProperty] private bool _keyAttributesOnly;
    [ObservableProperty] private string _summaryText = "";

    public bool HasSelectedPosition => IsPlayerComparison && !string.Equals(SelectedPosition, "All", StringComparison.OrdinalIgnoreCase);

    public CompareViewModel(EditorSession session, Entity a, Entity b)
    {
        _session = session;
        IsPlayerComparison = a.Kind == EntityKind.Player && b.Kind == EntityKind.Player;
        NameA = session.TryRead(a, PropertyCatalog.DisplayName) as string ?? a.ToString();
        NameB = session.TryRead(b, PropertyCatalog.DisplayName) as string ?? b.ToString();
        PictureA = new EntityPicture(a, FMOpenEditor.Core.Graphics.GraphicSize.Large);
        PictureB = new EntityPicture(b, FMOpenEditor.Core.Graphics.GraphicSize.Large);

        if (IsPlayerComparison)
        {
            var profileA = PlayerScouting.ComputeRadar(session, a);
            if (profileA is not null)
            {
                var profileB = PlayerScouting.ComputeRadar(session, b, forceGoalkeeper: profileA.IsGoalkeeper);
                if (profileB is not null)
                {
                    RadarA = profileA.Axes;
                    RadarB = profileB.Axes;
                }
            }
        }

        _allRows = PropertyCatalog.For(a.Kind)
            .Where(p => p.Key != PropertyCatalog.DisplayName && session.IsSupported(a.Kind, p.Key))
            .Select(p =>
            {
                var va = session.TryRead(a, p.Key);
                var vb = session.TryRead(b, p.Key);
                var cmp = p.IsNumeric ? Values.Compare(va, vb) : 0;
                // Lower is better for a few hidden traits.
                if (p.Key is "Attr.InjuryProneness" or "Attr.Dirtiness" or "Attr.Controversy" or "Jadedness") cmp = -cmp;
                var fmtA = Values.Format(p, va, session.NameOf);
                var fmtB = Values.Format(p, vb, session.NameOf);
                var delta = FormatDelta(p.Kind, va, vb);
                var isDiff = !string.Equals(fmtA, fmtB, StringComparison.Ordinal);
                return (p.Key, new CompareRow(p.Category, p.Label, fmtA, fmtB, cmp > 0, cmp < 0, delta, isDiff, false));
            })
            .ToList();

        RebuildRows();
    }

    partial void OnDifferencesOnlyChanged(bool value) => RebuildRows();

    partial void OnSelectedPositionChanged(string value)
    {
        if (!HasSelectedPosition && KeyAttributesOnly)
            KeyAttributesOnly = false;
        RebuildRows();
    }

    partial void OnKeyAttributesOnlyChanged(bool value) => RebuildRows();

    private void RebuildRows()
    {
        Rows.Clear();
        var keyAttrs = HasSelectedPosition
            ? PlayerScouting.KeyAttributesForPosition(_session, SelectedPosition)
            : null;

        string? lastCategory = null;
        var diffCount = 0;
        var keyCount = 0;
        var visibleKeyCount = 0;
        foreach (var (key, row) in _allRows)
        {
            if (row.IsDifferent) diffCount++;
            var isKey = keyAttrs is not null && keyAttrs.Contains(key);
            if (isKey) keyCount++;

            if (DifferencesOnly && !row.IsDifferent) continue;
            if (KeyAttributesOnly && HasSelectedPosition && !isKey) continue;

            var first = !string.Equals(row.Category, lastCategory, StringComparison.Ordinal);
            lastCategory = row.Category;
            if (isKey) visibleKeyCount++;
            Rows.Add(row with { IsFirstInCategory = first, IsKeyAttribute = isKey });
        }

        if (HasSelectedPosition && KeyAttributesOnly)
        {
            SummaryText = DifferencesOnly
                ? $"Showing {Rows.Count} different {SelectedPosition} key attributes"
                : $"Showing {Rows.Count} key attributes for {SelectedPosition}";
        }
        else if (HasSelectedPosition)
        {
            SummaryText = DifferencesOnly
                ? $"Showing {Rows.Count} differences ({visibleKeyCount} {SelectedPosition} key)"
                : $"{_allRows.Count} fields compared ({diffCount} different · {keyCount} {SelectedPosition} key)";
        }
        else
        {
            SummaryText = DifferencesOnly
                ? $"Showing {Rows.Count} differences of {_allRows.Count} fields"
                : $"{_allRows.Count} fields compared ({diffCount} different)";
        }
    }

    private static string FormatDelta(ValueKind kind, object? va, object? vb)
    {
        if (va is null || vb is null) return "";
        switch (kind)
        {
            case ValueKind.Money:
            {
                var diff = (long)Math.Round(Values.ToDouble(va) - Values.ToDouble(vb));
                return diff == 0 ? "" : diff > 0 ? $"+{Money.Format(diff)}" : Money.Format(diff);
            }
            case ValueKind.Integer:
            {
                var diff = (int)Math.Round(Values.ToDouble(va) - Values.ToDouble(vb));
                return diff == 0 ? "" : diff > 0 ? $"+{diff}" : diff.ToString();
            }
            case ValueKind.Decimal:
            {
                var diff = Values.ToDouble(va) - Values.ToDouble(vb);
                return Math.Abs(diff) < 0.005 ? "" : diff > 0 ? $"+{diff:0.##}" : $"{diff:0.##}";
            }
            default:
                return "";
        }
    }
}
