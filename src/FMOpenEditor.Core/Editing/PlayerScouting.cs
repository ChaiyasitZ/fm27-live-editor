using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>Effective CA/suitability of a player at a specific position.</summary>
public sealed record PositionRating(string Position, int EffectiveAbility, int NaturalRating);

/// <summary>One candidate returned by <see cref="PlayerScouting.FindSimilar"/>.</summary>
public sealed record SimilarPlayerMatch(Entity Player, double SimilarityPercent);

/// <summary>Scouting helpers: positional suitability ratings and finding players with similar attribute profiles.</summary>
public static class PlayerScouting
{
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
