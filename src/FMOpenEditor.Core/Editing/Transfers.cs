using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>What the user asked for: who moves where, for how much, and when.</summary>
public sealed record TransferRequest(Entity Player, Entity ToClub)
{
    /// <summary>Fee in pounds (the game's base currency). 0 for a free transfer.</summary>
    public long Fee { get; init; }

    /// <summary>When the move happens; null (or a date not after the game date) means straight away.</summary>
    public DateOnly? Date { get; init; }

    /// <summary>Weekly wage at the new club, in pounds; null keeps the current wage.</summary>
    public long? Wage { get; init; }

    /// <summary>When the new contract ends; null keeps the current expiry.</summary>
    public DateOnly? ContractExpiry { get; init; }

    /// <summary>Take the fee from the buyer's balance and transfer budget and give it to the seller.</summary>
    public bool MoveMoney { get; init; } = true;

    /// <summary>
    /// When true and supported by the connected live game, invokes the game engine's native immediate-transfer
    /// routine so the game generates official Done Deal news, social reactions, solidarity payments, and
    /// career history rows. Runs immediately in-game and cannot be undone via Undo last save.
    /// </summary>
    public bool UseInGameEngine { get; init; }
}

/// <summary>What the user asked for when sending a player out on loan.</summary>
public sealed record LoanRequest(Entity Player, Entity ToClub)
{
    /// <summary>When the loan ends; defaults to end of season (~1 year) when null.</summary>
    public DateOnly? Expiry { get; init; }

    /// <summary>Monthly playing fee in pounds.</summary>
    public long MonthlyFee { get; init; }

    /// <summary>Monthly unused fee in pounds.</summary>
    public long UnusedFee { get; init; }
}

/// <summary>A future transfer the editor carries out itself when the game reaches its date.</summary>
/// <param name="FromClubId">The player's club when it was scheduled; null for a free agent.</param>
public sealed record ScheduledTransfer(TransferRequest Request, DateOnly Date, int? FromClubId);

public enum TransferOutcome
{
    /// <summary>Staged like any other edit (or written straight away with auto-save).</summary>
    Done,
    /// <summary>Booked in the game's own future-transfer fields.</summary>
    BookedInGame,
    /// <summary>Held by the editor until the game reaches the date.</summary>
    Scheduled,
    /// <summary>Executed directly by the game engine (with Done Deal news, social reactions &amp; career history).</summary>
    ExecutedInGame,
}

/// <summary>
/// Moves players between clubs. A transfer is a set of ordinary edits (club, wage, contract dates,
/// both clubs' money), so it is staged, saved and undone like everything else. A future transfer is
/// booked in the game's own fields when the version has them; otherwise the editor keeps it and makes
/// the move when the game date gets there, for as long as it stays connected.
/// </summary>
public sealed class TransferService(EditorSession session)
{
    private const string Club = "Contract.Club";
    private readonly List<ScheduledTransfer> _scheduled = [];

    public IReadOnlyList<ScheduledTransfer> Scheduled => _scheduled;

    /// <summary>Raised when the scheduled list changes or a scheduled transfer goes through.</summary>
    public event Action? Changed;

    /// <summary>
    /// Scheduled transfers dropped because the player had already moved by the time their date came
    /// (the game sold, released or loaned them). Cleared by <see cref="TakeDropped"/>.
    /// </summary>
    private readonly List<ScheduledTransfer> _dropped = [];

    /// <summary>Returns, and forgets, the scheduled transfers dropped since the last call.</summary>
    public IReadOnlyList<ScheduledTransfer> TakeDropped()
    {
        var list = _dropped.ToList();
        _dropped.Clear();
        return list;
    }

    /// <summary>Whether players can be moved at all in this game version.</summary>
    public bool CanTransfer => session.CanEdit(EntityKind.Player, Club);

    /// <summary>Whether staff members can be moved between clubs in this game version.</summary>
    public bool CanTransferStaff => session.CanEdit(EntityKind.Staff, Club);

    /// <summary>Whether <paramref name="entity"/> (player or staff) can be moved in this game version.</summary>
    public bool CanTransferEntity(Entity entity) => entity.Kind switch
    {
        EntityKind.Player => CanTransfer,
        EntityKind.Staff => CanTransferStaff,
        _ => false,
    };

    /// <summary>Whether the connected live game supports native engine transfers (generating Done Deal news &amp; career history).</summary>
    public bool CanUseInGameEngine => session.Database.CanExecuteNativeTransfer;

    /// <summary>Whether active loans can be terminated in this game version.</summary>
    public bool CanTerminateLoan => session.CanEdit(EntityKind.Player, "Loan.Club");

    /// <summary>Whether a new loan deal can be created in this game version.</summary>
    public bool CanCreateLoan => session.Database.CanAssignNewLoan && session.CanEdit(EntityKind.Player, "Loan.Club");

    /// <summary>Whether <paramref name="player"/> currently has an active loan contract.</summary>
    public bool IsOnLoan(Entity player) =>
        player.Kind == EntityKind.Player
        && session.IsSupported(EntityKind.Player, "Loan.Club")
        && session.TryRead(player, "Loan.Club") is int;

    /// <summary>Why <paramref name="player"/>'s loan cannot be terminated, or null when it can.</summary>
    public string? TerminateLoanProblem(Entity player)
    {
        if (!CanTerminateLoan) return "Terminating loans isn't supported for this game version yet.";
        if (player.Kind != EntityKind.Player) return "Only players can have a loan terminated.";
        if (session.TryRead(player, "Loan.Club") is not int) return "This player is not currently out on loan.";
        if (session.Database.WriteProblem(player, "Loan.Club", null) is { } why) return why;
        return null;
    }

    /// <summary>
    /// Terminates <paramref name="player"/>'s active loan, returning them to their parent club.
    /// Staged like any other edit (or written straight away with auto-save).
    /// </summary>
    public int TerminateLoan(Entity player)
    {
        if (TerminateLoanProblem(player) is { } problem) throw new InvalidOperationException(problem);
        var changes = 0;
        session.Set(player, "Loan.Club", null);
        changes++;
        if (!session.Database.IsLive)
        {
            if (Can(player, "Loan.Start") && session.TryRead(player, "Loan.Start") is not null)
            {
                session.Set(player, "Loan.Start", null);
                changes++;
            }
            if (Can(player, "Loan.Expiry") && session.TryRead(player, "Loan.Expiry") is not null)
            {
                session.Set(player, "Loan.Expiry", null);
                changes++;
            }
            if (Can(player, "Loan.MonthlyFee") && session.TryRead(player, "Loan.MonthlyFee") is { } mf && Values.ToDouble(mf) != 0)
            {
                session.Set(player, "Loan.MonthlyFee", 0L);
                changes++;
            }
            if (Can(player, "Loan.UnusedFee") && session.TryRead(player, "Loan.UnusedFee") is { } uf && Values.ToDouble(uf) != 0)
            {
                session.Set(player, "Loan.UnusedFee", 0L);
                changes++;
            }
        }
        if (Can(player, "Contract.LoanListed") && session.TryRead(player, "Contract.LoanListed") is true)
        {
            session.Set(player, "Contract.LoanListed", false);
            changes++;
        }
        return changes;
    }

    /// <summary>Why <paramref name="request"/> cannot send the player on loan right now, or null when it can.</summary>
    public string? SendOnLoanProblem(LoanRequest request)
    {
        if (!CanCreateLoan) return "Creating new loan deals isn't supported for a live game save yet; you can edit or terminate existing loans.";
        if (request.Player.Kind != EntityKind.Player) return "Only players can be sent out on loan.";
        if (request.ToClub.Kind != EntityKind.Club) return "Pick a club to loan the player to.";
        if (session.TryRead(request.Player, Club) is not int parentClubId)
            return "Free agents cannot be sent on loan — sign them to a club first.";
        if (parentClubId == request.ToClub.Id) return "A player cannot be loaned to their own parent club.";
        if (session.TryRead(request.Player, "Loan.Club") is int)
            return "This player is already out on loan. Terminate their current loan first.";
        if (request.MonthlyFee < 0 || request.UnusedFee < 0) return "Loan fees cannot be negative.";
        if (request.Expiry is { } end && end <= session.GameDate) return "The loan must end after today's game date.";
        return null;
    }

    /// <summary>Stages (or immediately saves with AutoSave) a new loan deal for <paramref name="request"/>.</summary>
    public int SendOnLoan(LoanRequest request)
    {
        if (SendOnLoanProblem(request) is { } problem) throw new InvalidOperationException(problem);
        var p = request.Player;
        var expiry = request.Expiry ?? new DateOnly(session.GameDate.Year + 1, 5, 31);
        var changes = 0;
        session.Set(p, "Loan.Club", request.ToClub.Id);
        changes++;
        if (Can(p, "Loan.Start")) { session.Set(p, "Loan.Start", session.GameDate); changes++; }
        if (Can(p, "Loan.Expiry")) { session.Set(p, "Loan.Expiry", expiry); changes++; }
        if (Can(p, "Loan.MonthlyFee")) { session.Set(p, "Loan.MonthlyFee", request.MonthlyFee); changes++; }
        if (Can(p, "Loan.UnusedFee")) { session.Set(p, "Loan.UnusedFee", request.UnusedFee); changes++; }
        if (Can(p, "Contract.LoanListed") && session.TryRead(p, "Contract.LoanListed") is true)
        {
            session.Set(p, "Contract.LoanListed", false);
            changes++;
        }
        return changes;
    }

    /// <summary>Whether the game's own future-transfer fields are available.</summary>
    public bool CanBookInGame =>
        session.CanEdit(EntityKind.Player, "Transfer.FutureClub") && session.CanEdit(EntityKind.Player, "Transfer.FutureDate");

    /// <summary>Why <paramref name="request"/> can't go ahead, or null when it can.</summary>
    public string? Problem(TransferRequest request)
    {
        var isStaff = request.Player.Kind == EntityKind.Staff;
        var immediate = request.Date is null || request.Date <= session.GameDate;
        var nativeImmediate = request.UseInGameEngine && immediate;
        if (request.Player.Kind is not (EntityKind.Player or EntityKind.Staff)) return "Only players or staff can be moved.";
        if (isStaff && !CanTransferStaff) return "Moving staff isn't supported for this game version yet.";
        if (!isStaff && !nativeImmediate && !CanTransfer) return "Moving players isn't supported for this game version yet.";
        if (isStaff && request.UseInGameEngine) return "Official in-game engine transfer is only available for players.";
        if (request.ToClub.Kind != EntityKind.Club) return "Pick a club to move to.";
        if (session.TryRead(request.Player, Club) is int current && current == request.ToClub.Id)
            return isStaff ? "They already work for that club." : "They already play for that club.";
        if (!isStaff && session.TryRead(request.Player, "Loan.Club") is int)
            return CanTerminateLoan
                ? "Players out on loan must have their loan terminated before transferring."
                : "Players out on loan can't be transferred yet. Wait until the loan ends.";
        if (nativeImmediate)
        {
            if (session.Database.NativeTransferProblem(request.Player, request.ToClub, request.Fee) is { } nativeWhy)
                return nativeWhy;
        }
        else if (session.Database.WriteProblem(request.Player, Club, request.ToClub.Id) is { } why)
        {
            return why;
        }
        if (request.Fee < 0) return "The fee can't be negative.";
        if (request.Wage < 0) return "The wage can't be negative.";
        var start = StartDate(request);
        if (request.ContractExpiry is { } end && end <= start) return "The contract has to end after the transfer date.";
        return null;
    }

    public TransferOutcome Transfer(TransferRequest request)
    {
        if (Problem(request) is { } problem) throw new InvalidOperationException(problem);

        if (request.Date is { } date && date > session.GameDate)
        {
            if (CanBookInGame)
            {
                session.Set(request.Player, "Transfer.FutureClub", request.ToClub.Id);
                session.Set(request.Player, "Transfer.FutureDate", date);
                if (session.CanEdit(EntityKind.Player, "Transfer.FutureFee")) session.Set(request.Player, "Transfer.FutureFee", request.Fee);
                return TransferOutcome.BookedInGame;
            }
            _scheduled.RemoveAll(s => s.Request.Player == request.Player);
            _scheduled.Add(new ScheduledTransfer(request, date, session.TryRead(request.Player, Club) as int?));
            Changed?.Invoke();
            return TransferOutcome.Scheduled;
        }

        if (request.UseInGameEngine)
        {
            ExecuteNative(request);
            return TransferOutcome.ExecutedInGame;
        }

        Apply(request, session.Set);
        return TransferOutcome.Done;
    }

    private void ExecuteNative(TransferRequest r)
    {
        var player = r.Player;
        var from = session.TryRead(player, Club) is int fromId ? session.Database.Find(EntityKind.Club, fromId) : null;

        // If the user staged a loan termination right before clicking Transfer, flush it to the live game
        // first so the engine sees the player cleanly back at their parent club.
        if (session.Changes.TryGet(player, "Loan.Club", out var stagedLoan) && stagedLoan is null)
        {
            session.Database.Write(player, "Loan.Club", null);
            session.Discard(player, "Loan.Club");
        }

        session.Database.ExecuteNativeTransfer(player, r.ToClub, r.Fee);

        // Clear any stale staged contract edits on this player so the fresh contract is reflected cleanly.
        foreach (var key in new[] { Club, "Contract.Wage", "Contract.Start", "Contract.Expiry", "Contract.Joined", "Contract.SquadNumber", "Contract.TransferListed", "Contract.LoanListed", "Loan.Club" })
            session.Discard(player, key);

        // Sync requested Wage & ContractExpiry onto the newly generated contract when supported.
        if (r.Wage is { } wage && Can(player, "Contract.Wage"))
        {
            try
            {
                var def = PropertyCatalog.Get(player.Kind, "Contract.Wage");
                session.Database.Write(player, "Contract.Wage", Values.Coerce(def, wage));
            }
            catch (Exception ex)
            {
                Diagnostics.DiagnosticLog.Warn("NativeTransfer", $"Transfer succeeded but could not sync wage for {player}: {ex.Message}");
            }
        }
        if (r.ContractExpiry is { } expiry && Can(player, "Contract.Expiry"))
        {
            try
            {
                var def = PropertyCatalog.Get(player.Kind, "Contract.Expiry");
                session.Database.Write(player, "Contract.Expiry", Values.Coerce(def, expiry));
            }
            catch (Exception ex)
            {
                Diagnostics.DiagnosticLog.Warn("NativeTransfer", $"Transfer succeeded but could not sync contract expiry for {player}: {ex.Message}");
            }
        }

        session.InvalidateExternalEntities(player, from, r.ToClub);
    }

    public void Cancel(Entity player)
    {
        if (_scheduled.RemoveAll(s => s.Request.Player == player) > 0) Changed?.Invoke();
    }

    internal bool RestoreScheduled(ScheduledTransfer scheduled)
    {
        if (!CanTransfer || scheduled.Date <= session.GameDate) return false;
        _scheduled.RemoveAll(s => s.Request.Player == scheduled.Request.Player);
        _scheduled.Add(scheduled);
        Changed?.Invoke();
        return true;
    }

    public ScheduledTransfer? ScheduledFor(Entity player) => _scheduled.FirstOrDefault(s => s.Request.Player == player);

    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>
    /// Updates scheduled transfers to point at refreshed <see cref="Entity"/> instances after a
    /// database refresh, dropping transfers whose player or target club no longer exists.
    /// </summary>
    internal bool Rebind(Data.IGameDatabase db)
    {
        if (_scheduled.Count == 0) return false;
        var changed = false;
        for (var i = _scheduled.Count - 1; i >= 0; i--)
        {
            var s = _scheduled[i];
            if (db.Find(EntityKind.Player, s.Request.Player.Id) is not { } freshPlayer
                || db.Find(EntityKind.Club, s.Request.ToClub.Id) is not { } freshClub)
            {
                _scheduled.RemoveAt(i);
                changed = true;
                continue;
            }
            if (freshPlayer != s.Request.Player || freshClub != s.Request.ToClub)
            {
                _scheduled[i] = s with { Request = s.Request with { Player = freshPlayer, ToClub = freshClub } };
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Carries out every scheduled transfer whose date has come. These go straight into the game
    /// rather than waiting in the pending edits, since nobody is there to press Save at that moment.
    /// If the player is no longer at the club they were at when it was scheduled, the game (or the
    /// user) has moved them meanwhile: that move wins and the scheduled one is dropped, see
    /// <see cref="TakeDropped"/>. Returns how many went through.
    /// </summary>
    public int Tick() => Tick(raiseEvents: true, out _);

    public int Tick(bool raiseEvents, out bool transfersChanged)
    {
        transfersChanged = false;
        var due = _scheduled.Where(s => s.Date <= session.GameDate).ToList();
        if (due.Count == 0) return 0;
        transfersChanged = true;
        var done = 0;
        foreach (var s in due)
        {
            _scheduled.Remove(s);
            if (session.TryRead(s.Request.Player, Club) as int? != s.FromClubId
                || Problem(s.Request with { Date = null }) is not null)
            {
                _dropped.Add(s);
                continue;
            }
            try
            {
                if (s.Request.UseInGameEngine && CanUseInGameEngine)
                {
                    ExecuteNative(s.Request with { Date = null });
                }
                else
                {
                    Apply(s.Request, (e, k, v) =>
                    {
                        var def = PropertyCatalog.Get(e.Kind, k);
                        session.Database.Write(e, k, Values.Coerce(def, v));
                    });
                }
                done++;
            }
            catch (Data.StaleEntityException ex)
            {
                _dropped.Add(s);
                Diagnostics.DiagnosticLog.Warn("Transfers", ex.Message);
            }
            catch (Exception ex)
            {
                Diagnostics.DiagnosticLog.Error("Transfers", ex, $"Scheduled transfer for {s.Request.Player}");
            }
        }
        if (raiseEvents)
        {
            session.RaiseValuesChanged();
            Changed?.Invoke();
        }
        return done;
    }

    private DateOnly StartDate(TransferRequest r) =>
        r.Date is { } d && d > session.GameDate ? d : session.GameDate;

    private void Apply(TransferRequest r, Action<Entity, string, object?> write)
    {
        var player = r.Player;
        var from = session.TryRead(player, Club) is int fromId ? session.Database.Find(EntityKind.Club, fromId) : null;
        var start = StartDate(r);

        // A captain of the club he leaves gives the armband up; the club picks a new one, as the game does.
        if (from is not null)
            foreach (var role in new[] { "Captain", "ViceCaptain" })
                if (Can(from, role) && session.TryRead(from, role) is int id && id == player.Id)
                    write(from, role, null);

        write(player, Club, r.ToClub.Id);
        if (r.Wage is { } wage && Can(player, "Contract.Wage")) write(player, "Contract.Wage", wage);
        if (Can(player, "Contract.Start")) write(player, "Contract.Start", start);
        if (Can(player, "Contract.Joined")) write(player, "Contract.Joined", start);
        if (Can(player, "DateJoined")) write(player, "DateJoined", start);
        if (from is not null && Can(player, "LastClub")) write(player, "LastClub", from.Id);
        // His number belonged to the old club, and he is no longer for sale or loan.
        if (Can(player, "Contract.SquadNumber")) write(player, "Contract.SquadNumber", 255);
        if (Can(player, "Contract.TransferListed")) write(player, "Contract.TransferListed", false);
        if (Can(player, "Contract.LoanListed")) write(player, "Contract.LoanListed", false);
        if (r.ContractExpiry is { } end && Can(player, "Contract.Expiry")) write(player, "Contract.Expiry", end);
        if (Can(player, "Contract.ReleaseClause")) write(player, "Contract.ReleaseClause", 0L);

        if (!r.MoveMoney || r.Fee <= 0) return;
        AddMoney(r.ToClub, "Finance.Balance", -r.Fee, write);
        AddMoney(r.ToClub, "Finance.TransferBudget", -r.Fee, write, floor: 0);
        AddMoney(r.ToClub, "Finance.TransferExpenditure", r.Fee, write);
        AddMoney(r.ToClub, "Finance.TransferExpenditureThisMonth", r.Fee, write);
        if (from is not null)
        {
            AddMoney(from, "Finance.Balance", r.Fee, write);
            AddMoney(from, "Finance.TransferBudget", r.Fee, write);
            AddMoney(from, "Finance.TransferIncome", r.Fee, write);
            AddMoney(from, "Finance.TransferIncomeThisMonth", r.Fee, write);
        }
    }

    private bool Can(Entity e, string key) => session.CanEdit(e.Kind, key);

    private void AddMoney(Entity club, string key, long amount, Action<Entity, string, object?> write, long? floor = null)
    {
        if (!Can(club, key) || session.TryRead(club, key) is not { } now) return;
        var next = (long)Values.ToDouble(now) + amount;
        if (floor is { } f) next = Math.Max(f, next);
        write(club, key, next);
    }
}
