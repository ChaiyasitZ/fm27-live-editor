using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Data;

/// <summary>Game-engine native actions executed via FM27's own in-game editor routines.</summary>
public enum NativePlayerAction
{
    RemoveInjuries,
    RemoveUnhappiness,
    RemoveBans,
}

/// <summary>
/// The game's data, as seen by the editor. Values are typed per <see cref="ValueKind"/>
/// (see <see cref="Values.Coerce"/>). Derived properties are not handled here; see
/// <see cref="Editing.EditorSession"/>.
/// </summary>
public interface IGameDatabase : IDisposable
{
    string DisplayName { get; }

    /// <summary>True when values come from (and go to) a running game.</summary>
    bool IsLive { get; }

    /// <summary>The in-game date, used for ages and contract filters.</summary>
    DateOnly GameDate { get; }

    IReadOnlyList<Entity> GetAll(EntityKind kind);
    Entity? Find(EntityKind kind, int id);

    /// <summary>The managers the people playing this save control (none when the game version doesn't say).</summary>
    IReadOnlyList<Entity> HumanManagers => [];

    /// <summary>The currency id the game itself shows amounts in, when known.</summary>
    int? GameCurrencyId => null;

    /// <summary>Whether this source can read and write <paramref name="key"/> for <paramref name="kind"/>.</summary>
    bool Supports(EntityKind kind, string key);

    /// <summary>Whether <paramref name="key"/> may be written, not just read (some links are display-only).</summary>
    bool CanWrite(EntityKind kind, string key) => Supports(kind, key);

    /// <summary>
    /// Why writing <paramref name="value"/> to <paramref name="key"/> can't work right now, checked cheaply
    /// before anything is staged; null when nothing stands in the way that can be known in advance.
    /// </summary>
    string? WriteProblem(Entity entity, string key, object? value) => null;

    /// <summary>The game's per-position ability weights (see <see cref="Definitions.GameDefinition.AbilityWeights"/>), or null.</summary>
    IReadOnlyDictionary<string, Definitions.AbilityWeightsDef>? AbilityWeights => null;

    object? Read(Entity entity, string key);
    void Write(Entity entity, string key, object? value);

    /// <summary>All players currently contracted to <paramref name="club"/>.</summary>
    IReadOnlyList<Entity> GetClubPlayers(Entity club)
    {
        if (club.Kind != EntityKind.Club || !Supports(EntityKind.Player, "Contract.Club")) return [];
        var result = new List<Entity>();
        foreach (var player in GetAll(EntityKind.Player))
        {
            try
            {
                if (Read(player, "Contract.Club") is int cid && cid == club.Id)
                    result.Add(player);
            }
            catch { }
        }
        return result;
    }

    /// <summary>Whether creating a brand-new loan deal (assigning a non-null <c>Loan.Club</c>) is supported.</summary>
    bool CanAssignNewLoan => !IsLive && CanWrite(EntityKind.Player, "Loan.Club");

    /// <summary>Whether the game engine's native immediate-transfer function (generating Done Deal news &amp; career history) is available.</summary>
    bool CanExecuteNativeTransfer => false;

    /// <summary>Why an official in-game engine transfer cannot run right now, or null when it can.</summary>
    string? NativeTransferProblem(Entity player, Entity toClub, long fee) =>
        "Official in-game engine transfers are only available when connected to a supported live game.";

    /// <summary>Invokes the game engine's native immediate-transfer function directly.</summary>
    void ExecuteNativeTransfer(Entity player, Entity toClub, long fee) =>
        throw new NotSupportedException(NativeTransferProblem(player, toClub, fee));

    /// <summary>Whether the given single-player / squad-wide native engine action is available.</summary>
    bool CanExecuteNativeAction(NativePlayerAction action) => false;

    /// <summary>Why <paramref name="action"/> cannot execute natively on <paramref name="target"/> right now, or null when it can.</summary>
    string? NativeActionProblem(Entity target, NativePlayerAction action) =>
        "Native in-game engine actions are only available when connected to a supported live game.";

    /// <summary>Invokes <paramref name="action"/> via the game engine for a player or an entire club squad. Returns affected player count.</summary>
    int ExecuteNativeAction(Entity target, NativePlayerAction action) =>
        throw new NotSupportedException(NativeActionProblem(target, action));

    /// <summary>Re-reads entity lists (players move, regens are created while the game runs).</summary>
    void Refresh();
}
