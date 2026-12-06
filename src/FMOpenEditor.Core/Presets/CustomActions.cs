using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Presets;

/// <summary>A preset step that needs logic beyond setting properties, usually because it touches a related entity.</summary>
public interface ICustomAction
{
    string Name { get; }
    string Description { get; }

    /// <summary>Returns the number of values changed.</summary>
    int Apply(EditorSession session, Entity entity, string? parameter);
}

public static class CustomActions
{
    private static readonly Dictionary<string, ICustomAction> Registry =
        new ICustomAction[]
        {
            new ImproveTeamCohesion(),
            new MaximiseTacticalFamiliarity(),
            new ReleaseOnFree(),
            new TerminateLoan(),
            new HealSquad(),
            new InspireSquad(),
            new RemoveSquadBans(),
            new UnlockClubRules(),
        }.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<ICustomAction> All => Registry.Values;
    public static ICustomAction? Find(string name) => Registry.GetValueOrDefault(name);
    public static void Register(ICustomAction action) => Registry[action.Name] = action;

    private static bool TrySet(EditorSession s, Entity e, string key, object? value) =>
        s.CanEdit(e.Kind, key) && PresetEngine.ApplyOp(s, e, key, PresetOp.Set, value);

    /// <summary>Sets the player's and their club's team cohesion to the maximum.</summary>
    private sealed class ImproveTeamCohesion : ICustomAction
    {
        public string Name => "ImproveTeamCohesion";
        public string Description => "Maximise the team cohesion of the player's club.";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            var n = 0;
            if (e.Kind == EntityKind.Player && TrySet(s, e, "TeamCohesion", 100)) n++;
            var club = e.Kind == EntityKind.Club ? e
                : s.TryRead(e, "Contract.Club") is int id ? s.Database.Find(EntityKind.Club, id) : null;
            if (club is not null && TrySet(s, club, "TeamCohesion", 100)) n++;
            return n;
        }
    }

    /// <summary>Sets the player's and their club's tactical familiarity to the maximum.</summary>
    private sealed class MaximiseTacticalFamiliarity : ICustomAction
    {
        public string Name => "MaximiseTacticalFamiliarity";
        public string Description => "Maximise the tactical familiarity of the player and their club.";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            var n = 0;
            if (e.Kind == EntityKind.Player && TrySet(s, e, "TacticalFamiliarity", 100)) n++;
            var club = e.Kind == EntityKind.Club ? e
                : s.TryRead(e, "Contract.Club") is int id ? s.Database.Find(EntityKind.Club, id) : null;
            if (club is not null && TrySet(s, club, "TacticalFamiliarity", 100)) n++;
            return n;
        }
    }

    /// <summary>Cancels the contract: the player or staff member becomes a free agent.</summary>
    private sealed class ReleaseOnFree : ICustomAction
    {
        public string Name => "ReleaseOnFree";
        public string Description => "Terminate the contract and make them a free agent.";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            if (!s.CanEdit(e.Kind, "Contract.Club")) return 0;
            var n = 0;
            if (TrySet(s, e, "Contract.Club", null)) n++;
            if (TrySet(s, e, "Contract.Wage", 0)) n++;
            if (TrySet(s, e, "Contract.Expiry", null)) n++;
            if (TrySet(s, e, "Contract.Start", null)) n++;
            if (TrySet(s, e, "Contract.SquadStatus", 0)) n++;
            if (TrySet(s, e, "Contract.ReleaseClause", 0)) n++;
            return n;
        }
    }

    /// <summary>Terminates an active loan and returns the player to their parent club.</summary>
    private sealed class TerminateLoan : ICustomAction
    {
        public string Name => "TerminateLoan";
        public string Description => "End the player's current loan and return them to their parent club.";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            if (e.Kind != EntityKind.Player || !s.Transfers.IsOnLoan(e) || s.Transfers.TerminateLoanProblem(e) is not null)
                return 0;
            return s.Transfers.TerminateLoan(e);
        }
    }

    /// <summary>Restores condition and sharpness, removes fatigue and clears injuries for the whole squad.</summary>
    private sealed class HealSquad : ICustomAction
    {
        public string Name => "HealSquad";
        public string Description => "Restore condition, match sharpness, and clear injuries and fatigue for every player at the club.";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            if (e.Kind != EntityKind.Club) return 0;
            var n = 0;
            foreach (var p in s.Database.GetClubPlayers(e))
            {
                if (TrySet(s, p, "Condition", 10000)) n++;
                if (TrySet(s, p, "MatchSharpness", 10000)) n++;
                if (TrySet(s, p, "Jadedness", 0)) n++;
                if (TrySet(s, p, "IsInjured", false)) n++;
            }
            return n;
        }
    }

    /// <summary>Maximises team cohesion, tactical familiarity and every squad player's morale and happiness.</summary>
    private sealed class InspireSquad : ICustomAction
    {
        public string Name => "InspireSquad";
        public string Description => "Maximise team cohesion, tactical familiarity, and squad morale & happiness.";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            if (e.Kind != EntityKind.Club) return 0;
            var n = 0;
            if (TrySet(s, e, "TeamCohesion", 100)) n++;
            if (TrySet(s, e, "TacticalFamiliarity", 100)) n++;
            foreach (var p in s.Database.GetClubPlayers(e))
            {
                if (TrySet(s, p, "Morale", 20)) n++;
                if (TrySet(s, p, "Jadedness", 0)) n++;
                if (TrySet(s, p, "Contract.Happiness", 100)) n++;
                if (TrySet(s, p, "Contract.PlayingTimeHappiness", 100)) n++;
                if (TrySet(s, p, "Contract.UnhappinessReasons", 0)) n++;
            }
            return n;
        }
    }

    /// <summary>Clears active suspensions for every player at the club.</summary>
    private sealed class RemoveSquadBans : ICustomAction
    {
        public string Name => "RemoveSquadBans";
        public string Description => "Clear active bans for every player at the club.";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            if (e.Kind != EntityKind.Club) return 0;
            var n = 0;
            foreach (var p in s.Database.GetClubPlayers(e))
            {
                if (TrySet(s, p, "IsBanned", false)) n++;
            }
            return n;
        }
    }

    /// <summary>Turns on unsackable, anytime squad registration and anytime squad numbers for a human-managed club.</summary>
    private sealed class UnlockClubRules : ICustomAction
    {
        private static readonly string[] RuleKeys =
        [
            "Manager.Unsackable",
            "Manager.AllowSquadRegistrationAnytime",
            "Manager.AllowSquadNumbersAnytime",
            "AllowLicensedKits",
        ];

        public string Name => "UnlockClubRules";
        public string Description => "Enable Become unsackable, Allow squad registration anytime, and Allow squad numbers anytime (human-managed club only).";

        public int Apply(EditorSession s, Entity e, string? parameter)
        {
            if (e.Kind != EntityKind.Club) return 0;
            var n = 0;
            foreach (var key in RuleKeys)
            {
                if (s.CanEdit(EntityKind.Club, key) && s.TryRead(e, key) is not null && TrySet(s, e, key, true)) n++;
            }
            return n;
        }
    }
}
