using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>Effective CA/suitability of a player at a specific position.</summary>
public sealed record PositionRating(string Position, int EffectiveAbility, int NaturalRating);

/// <summary>One candidate returned by <see cref="PlayerScouting.FindSimilar"/>.</summary>
public sealed record SimilarPlayerMatch(Entity Player, double SimilarityPercent);

/// <summary>One spoke of the 8-axis player attribute radar polygon (0–20 scale).</summary>
public sealed record RadarAxis(string Label, double Value, double Max = 20.0);

/// <summary>Complete 8-axis radar profile for an outfield player or goalkeeper.</summary>
public sealed record PlayerRadarProfile(bool IsGoalkeeper, IReadOnlyList<RadarAxis> Axes);

/// <summary>Scouting helpers: positional suitability ratings, radar profiles, and finding players with similar attribute profiles.</summary>
public static class PlayerScouting
{
    private static readonly (string Label, string[] Keys)[] OutfieldRadarAxes =
    [
        ("Attacking", ["Attr.Finishing", "Attr.OffTheBall", "Attr.Composure"]),
        ("Technical", ["Attr.Technique", "Attr.FirstTouch", "Attr.Dribbling"]),
        ("Vision", ["Attr.Passing", "Attr.Vision", "Attr.Flair", "Attr.Crossing"]),
        ("Defending", ["Attr.Marking", "Attr.Tackling", "Attr.Positioning"]),
        ("Aerial", ["Attr.Heading", "Attr.JumpingReach"]),
        ("Speed", ["Attr.Pace", "Attr.Acceleration", "Attr.Agility"]),
        ("Physical", ["Attr.Strength", "Attr.Stamina", "Attr.Balance", "Attr.NaturalFitness"]),
        ("Mental", ["Attr.Decisions", "Attr.Anticipation", "Attr.Determination", "Attr.WorkRate", "Attr.Teamwork"]),
    ];

    private static readonly (string Label, string[] Keys)[] GoalkeeperRadarAxes =
    [
        ("Shot Stop", ["Attr.Reflexes", "Attr.OneOnOnes"]),
        ("Handling", ["Attr.Handling", "Attr.CommandOfArea"]),
        ("Aerial", ["Attr.AerialReach", "Attr.JumpingReach"]),
        ("Distribution", ["Attr.Kicking", "Attr.Throwing", "Attr.Passing"]),
        ("Command", ["Attr.Communication", "Attr.RushingOut", "Attr.Positioning"]),
        ("Mental", ["Attr.Concentration", "Attr.Decisions", "Attr.Anticipation", "Attr.Composure"]),
        ("Speed", ["Attr.Agility", "Attr.Acceleration", "Attr.Pace"]),
        ("Physical", ["Attr.Strength", "Attr.Balance", "Attr.Stamina"]),
    ];

    /// <summary>
    /// Computes an 8-axis attribute radar profile (0–20 scale) for a player. Pass <paramref name="forceGoalkeeper"/>
    /// when comparing two players so both share identical axis labels.
    /// </summary>
    public static PlayerRadarProfile? ComputeRadar(EditorSession session, Entity player, bool? forceGoalkeeper = null)
    {
        if (player.Kind != EntityKind.Player) return null;
        var isKeeper = forceGoalkeeper ?? (session.IsSupported(EntityKind.Player, "Pos.GK")
            && session.TryRead(player, "Pos.GK") is { } gkRaw
            && Values.ToDouble(gkRaw) >= 15);
        var spec = isKeeper ? GoalkeeperRadarAxes : OutfieldRadarAxes;

        var axes = new List<RadarAxis>(spec.Length);
        var anyData = false;
        foreach (var (label, keys) in spec)
        {
            double sum = 0;
            var count = 0;
            foreach (var key in keys)
            {
                if (!session.IsSupported(EntityKind.Player, key)) continue;
                if (session.TryRead(player, key) is { } raw)
                {
                    sum += Math.Clamp(Values.ToDouble(raw), 0, 20);
                    count++;
                }
            }
            var avg = count > 0 ? Math.Round(sum / count, 1) : 0;
            if (count > 0) anyData = true;
            axes.Add(new RadarAxis(label, avg));
        }
        return anyData ? new PlayerRadarProfile(isKeeper, axes) : null;
    }
    /// <summary>
    /// Finds players with the closest attribute profile to <paramref name="target"/> who can play at least
    /// one of the target's top positions.
    /// </summary>
    public static IReadOnlyList<SimilarPlayerMatch> FindSimilar(EditorSession session, Entity target, int maxResults = 30)
    {
        if (target.Kind != EntityKind.Player || maxResults <= 0) return [];

        var live = session.Database as Data.LiveDatabase;
        var isKeeper = session.IsSupported(EntityKind.Player, "Pos.GK")
            && session.TryRead(target, "Pos.GK") is { } gkRaw
            && Values.ToDouble(gkRaw) >= 15;

        var categories = isKeeper
            ? new HashSet<string> { "Goalkeeping", "Mental", "Physical" }
            : new HashSet<string> { "Technical", "Mental", "Physical" };

        var attrKeys = PropertyCatalog.For(EntityKind.Player)
            .Where(p => p.IsAttribute && p.Key.StartsWith("Attr.", StringComparison.Ordinal) && categories.Contains(p.Category))
            .Where(p => session.IsSupported(EntityKind.Player, p.Key))
            .Select(p => p.Key)
            .ToArray();
        if (attrKeys.Length == 0) return [];

        var targetAttrs = new double[attrKeys.Length];
        var validCount = 0;
        var targetPositions = new List<string>();
        using (live?.BeginBatchRead())
        {
            for (var i = 0; i < attrKeys.Length; i++)
            {
                if (session.TryRead(target, attrKeys[i]) is { } raw)
                {
                    targetAttrs[i] = Values.ToDouble(raw);
                    validCount++;
                }
                else
                {
                    targetAttrs[i] = double.NaN;
                }
            }
            if (validCount == 0) return [];

            if (!isKeeper)
            {
                var posScores = new List<(string Key, double Rating)>();
                foreach (var pos in PropertyCatalog.PlayerPositions)
                {
                    if (pos == "GK") continue;
                    var pk = "Pos." + pos;
                    if (session.IsSupported(EntityKind.Player, pk) && session.TryRead(target, pk) is { } pr)
                        posScores.Add((pk, Values.ToDouble(pr)));
                }
                if (posScores.Count > 0)
                {
                    var maxPos = posScores.Max(x => x.Rating);
                    var cutoff = Math.Max(15, maxPos - 2);
                    targetPositions.AddRange(posScores.Where(x => x.Rating >= cutoff).Select(x => x.Key));
                }
            }
        }

        var hasGkField = session.IsSupported(EntityKind.Player, "Pos.GK");
        var matches = new List<SimilarPlayerMatch>();

        foreach (var candidate in session.GetAll(EntityKind.Player))
        {
            if (candidate.Id == target.Id) continue;

            if (hasGkField)
            {
                var candGk = session.TryRead(candidate, "Pos.GK") is { } cg ? Values.ToDouble(cg) : 0;
                if (isKeeper && candGk < 15) continue;
                if (!isKeeper && candGk >= 15) continue;
            }

            if (!isKeeper && targetPositions.Count > 0)
            {
                var playsRole = false;
                foreach (var pk in targetPositions)
                {
                    if (session.TryRead(candidate, pk) is { } cr && Values.ToDouble(cr) >= 12)
                    {
                        playsRole = true;
                        break;
                    }
                }
                if (!playsRole) continue;
            }

            double sumSq = 0;
            var compared = 0;
            for (var i = 0; i < attrKeys.Length; i++)
            {
                if (double.IsNaN(targetAttrs[i])) continue;
                if (session.TryRead(candidate, attrKeys[i]) is not { } raw) continue;
                var d = targetAttrs[i] - Values.ToDouble(raw);
                sumSq += d * d;
                compared++;
            }
            if (compared == 0) continue;

            var rms = Math.Sqrt(sumSq / compared);
            var sim = Math.Clamp(100.0 * (1.0 - rms / 19.0), 0.0, 100.0);
            matches.Add(new SimilarPlayerMatch(candidate, Math.Round(sim, 1)));
        }

        return matches
            .OrderByDescending(m => m.SimilarityPercent)
            .Take(maxResults)
            .ToList();
    }
}
