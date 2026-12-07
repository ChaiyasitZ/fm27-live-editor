using System.Numerics;

namespace FMOpenEditor.Core.Model;

/// <summary>One official FM27 Player Trait (Preferred Move) bit in the 64-bit <c>PreferredMoves</c> bitmask at <c>person + 0xC0</c>.</summary>
public sealed record PlayerTraitDef(int Bit, string Code, string Name, string Category)
{
    public ulong Mask => 1UL << Bit;
}

/// <summary>
/// All 61 official Football Manager 2027 Player Traits (Preferred Moves), extracted directly from
/// <c>game_plugin.dll</c> (<c>field_code_to_ppm_mask</c>) and <c>shared/data/editor.fmf</c>, grouped
/// by football domain with mutually exclusive trait pairs.
/// </summary>
public static class PlayerTraitsCatalog
{
    public const string PropertyKey = "PreferredMoves";

    public static readonly IReadOnlyList<PlayerTraitDef> All =
    [
        // Movement & Positioning
        new(0, "PMrl", "Runs With Ball Down Left", "Movement & Positioning"),
        new(1, "PMrr", "Runs With Ball Down Right", "Movement & Positioning"),
        new(2, "PMrc", "Runs With Ball Through The Centre", "Movement & Positioning"),
        new(3, "PMoa", "Gets Into Opposition Area", "Movement & Positioning"),
        new(4, "PMmc", "Moves Into Channels", "Movement & Positioning"),
        new(5, "PMgf", "Gets Forward Whenever Possible", "Movement & Positioning"),
        new(13, "PMot", "Likes To Try To Break Offside Trap", "Movement & Positioning"),
        new(18, "PMbg", "Plays With Back To Goal", "Movement & Positioning"),
        new(19, "PMcd", "Comes Deep To Get Ball", "Movement & Positioning"),
        new(31, "PMaa", "Arrives Late In Opposition Area", "Movement & Positioning"),
        new(33, "PMsb", "Stays Back At All Times", "Movement & Positioning"),
        new(39, "PMci", "Cuts Inside From Both Wings", "Movement & Positioning"),
        new(40, "PMhl", "Hugs Line", "Movement & Positioning"),
        new(54, "PMbp", "Penalty Box Player", "Movement & Positioning"),
        new(57, "PMcl", "Cuts Inside From Left Wing", "Movement & Positioning"),
        new(58, "PMcr", "Cuts Inside From Right Wing", "Movement & Positioning"),

        // Passing & Playmaking
        new(6, "PMss", "Plays Short Simple Passes", "Passing & Playmaking"),
        new(7, "PMkb", "Tries Killer Balls Often", "Passing & Playmaking"),
        new(20, "PM12", "Plays One-Twos", "Passing & Playmaking"),
        new(22, "PMdi", "Dictates Tempo", "Passing & Playmaking"),
        new(24, "PMlp", "Looks For Pass Rather Than Attempting To Score", "Passing & Playmaking"),
        new(25, "PMnt", "Plays No Through Balls", "Passing & Playmaking"),
        new(32, "PMpw", "Tries To Play Way Out Of Trouble", "Passing & Playmaking"),
        new(43, "PMrp", "Tries Long Range Passes", "Passing & Playmaking"),
        new(44, "PMb2", "Likes Ball Played Into Feet", "Passing & Playmaking"),
        new(47, "PMof", "Likes To Switch Ball To Wide Areas", "Passing & Playmaking"),
        new(59, "PMce", "Crosses Early", "Passing & Playmaking"),
        new(60, "PMbb", "Bring Ball Out of Defence", "Passing & Playmaking"),

        // Shooting & Finishing
        new(8, "PMsl", "Shoots From Distance", "Shooting & Finishing"),
        new(9, "PMsp", "Shoots With Power", "Shooting & Finishing"),
        new(10, "PMps", "Places Shots", "Shooting & Finishing"),
        new(11, "PMcb", "Curls Ball", "Shooting & Finishing"),
        new(12, "PMrk", "Likes To Round Keeper", "Shooting & Finishing"),
        new(21, "PMlk", "Likes To Lob Keeper", "Shooting & Finishing"),
        new(23, "PMok", "Attempts Overhead Kicks", "Shooting & Finishing"),
        new(42, "PMft", "Tries First Time Shots", "Shooting & Finishing"),
        new(56, "PMrf", "Refrains From Taking Long Shots", "Shooting & Finishing"),

        // Dribbling & Technique
        new(14, "PMoo", "Uses Outside Of Foot", "Dribbling & Technique"),
        new(26, "PMst", "Stops Play", "Dribbling & Technique"),
        new(27, "PMpo", "Knocks Ball Past Opponent", "Dribbling & Technique"),
        new(28, "PMMR", "Moves Ball To Right Foot Before Dribble Attempt", "Dribbling & Technique"),
        new(29, "PMML", "Moves Ball To Left Foot Before Dribble Attempt", "Dribbling & Technique"),
        new(30, "PMdb", "Dwells On Ball", "Dribbling & Technique"),
        new(34, "PMaw", "Avoids Using Weaker Foot", "Dribbling & Technique"),
        new(35, "PMtt", "Tries Tricks", "Dribbling & Technique"),
        new(46, "PMBM", "Likes To Beat Opponent Repeatedly", "Dribbling & Technique"),
        new(51, "PMro", "Runs With Ball Often", "Dribbling & Technique"),
        new(52, "PMbr", "Runs With Ball Rarely", "Dribbling & Technique"),

        // Defending, Set Pieces & Goalkeeping
        new(15, "PMmt", "Marks Opponent Tightly", "Defending, Set Pieces & Goalkeeping"),
        new(16, "PMWu", "Winds Up Opponents", "Defending, Set Pieces & Goalkeeping"),
        new(17, "PMao", "Argues With Officials", "Defending, Set Pieces & Goalkeeping"),
        new(36, "PMlr", "Tries Long Range Free Kicks", "Defending, Set Pieces & Goalkeeping"),
        new(37, "PMdt", "Dives Into Tackles", "Defending, Set Pieces & Goalkeeping"),
        new(38, "PMnd", "Does Not Dive Into Tackles", "Defending, Set Pieces & Goalkeeping"),
        new(41, "PMGc", "Gets Crowd Going", "Defending, Set Pieces & Goalkeeping"),
        new(45, "PMfp", "Hits Free Kicks With Power", "Defending, Set Pieces & Goalkeeping"),
        new(50, "PMlf", "Possesses Long Flat Throw", "Defending, Set Pieces & Goalkeeping"),
        new(55, "PMul", "Uses Long Throw To Start Counter Attacks", "Defending, Set Pieces & Goalkeeping"),
        new(61, "PMdf", "Demands to Take Free Kicks", "Defending, Set Pieces & Goalkeeping"),
        new(62, "PMdp", "Demands to Take Penalties", "Defending, Set Pieces & Goalkeeping"),
        new(63, "PMpf", "Plays Ball With Feet", "Defending, Set Pieces & Goalkeeping"),
    ];

    public static readonly IReadOnlyDictionary<int, PlayerTraitDef> ByBit = All.ToDictionary(t => t.Bit);

    public static readonly IReadOnlyList<string> Categories =
    [
        "Movement & Positioning",
        "Passing & Playmaking",
        "Shooting & Finishing",
        "Dribbling & Technique",
        "Defending, Set Pieces & Goalkeeping",
    ];

    /// <summary>Mutually exclusive trait pairs verified against FM27's conflict table.</summary>
    private static readonly (int A, int B)[] IncompatiblePairs =
    [
        (0, 1), (0, 2), (1, 2),
        (0, 58), (1, 57), (39, 57), (39, 58),
        (51, 52), (52, 0), (52, 1), (52, 2), (52, 39),
        (3, 31), (3, 33), (5, 33), (5, 19), (32, 33),
        (4, 40), (4, 54), (13, 54), (18, 31),
        (6, 7), (6, 43), (7, 25),
        (8, 56), (9, 10),
        (28, 29),
        (37, 38),
    ];

    private static readonly Dictionary<int, int[]> ConflictMap = BuildConflictMap();

    private static Dictionary<int, int[]> BuildConflictMap()
    {
        var map = new Dictionary<int, HashSet<int>>();
        foreach (var (a, b) in IncompatiblePairs)
        {
            if (!map.TryGetValue(a, out var sa)) map[a] = sa = [];
            if (!map.TryGetValue(b, out var sb)) map[b] = sb = [];
            sa.Add(b);
            sb.Add(a);
        }
        return map.ToDictionary(kv => kv.Key, kv => kv.Value.Order().ToArray());
    }

    public static IReadOnlyList<int> ConflictsFor(int bit) =>
        ConflictMap.TryGetValue(bit, out var list) ? list : [];

    public static IReadOnlyList<PlayerTraitDef> ActiveTraits(ulong mask) =>
        All.Where(t => (mask & t.Mask) != 0).ToList();

    public static int CountActive(ulong mask) => BitOperations.PopCount(mask);

    /// <summary>Sets or clears <paramref name="bit"/> on <paramref name="mask"/>, optionally clearing incompatible traits.</summary>
    public static ulong Toggle(ulong mask, int bit, bool enabled, bool clearConflicts = true)
    {
        if (bit is < 0 or > 63) return mask;
        if (!enabled) return mask & ~(1UL << bit);
        var next = mask | (1UL << bit);
        if (clearConflicts)
        {
            foreach (var conflictBit in ConflictsFor(bit))
                next &= ~(1UL << conflictBit);
        }
        return next;
    }
}
