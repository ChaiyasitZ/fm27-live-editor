using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.App.ViewModels;

/// <summary>One club in the picker: badge, name and where it plays.</summary>
public sealed class ClubOption(Entity club, string name, string detail, bool isCurrent)
{
    public Entity Club { get; } = club;
    public string Name { get; } = name;
    /// <summary>League and nation, e.g. "Bundesliga · Germany".</summary>
    public string Detail { get; } = detail;
    public bool IsCurrent { get; } = isCurrent;
    public EntityPicture Badge { get; } = new(club, FMOpenEditor.Core.Graphics.GraphicSize.Small);
    public override string ToString() => Name;
}

/// <summary>The Transfer window: pick a club, then the fee, the date, the wage and the contract.</summary>
public sealed partial class TransferViewModel : ObservableObject
{
    private const int MaxResults = 60;

    private readonly EditorSession _session;
    private readonly Action<string> _status;
    private List<(Entity Club, string Name, int Reputation)>? _clubs;
    private readonly int? _currentClubId;

    public Entity Player { get; }
    public string PlayerName { get; }
    public string CurrentClub { get; }
    public string CurrentWageText { get; }
    public string CurrencySymbol => Money.Current.Symbol;

    /// <summary>The player's face, when the user's graphics have one.</summary>
    public EntityPicture Picture { get; }

    public ObservableCollection<ClubOption> Results { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SearchHint))] private string? _clubSearch;

    /// <summary>The club chosen to move to.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasClub), nameof(Problem), nameof(HasProblem), nameof(Summary), nameof(CanCancelPicking), nameof(ShowKeepChoice))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private ClubOption? _selectedClub;

    /// <summary>The row under the keyboard cursor in the results; Enter chooses it.</summary>
    [ObservableProperty] private ClubOption? _highlighted;

    /// <summary>True while the search is showing; false once a club is chosen and shown as a card.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsChosen), nameof(ShowKeepChoice))] private bool _isPicking = true;

    public bool IsChosen => !IsPicking;
    public bool CanCancelPicking => SelectedClub is not null;
    /// <summary>"Keep current choice": only while searching again after a club was chosen.</summary>
    public bool ShowKeepChoice => IsPicking && SelectedClub is not null;

    /// <summary>Shown under the search box when there is nothing to list.</summary>
    public string? SearchHint => (ClubSearch?.Trim().Length ?? 0) switch
    {
        0 => "Type at least two letters of the club's name.",
        1 => "Keep typing…",
        _ => Results.Count == 0 ? "No club by that name." : null,
    };

    /// <summary>Fee in the currency chosen in Settings.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem), nameof(Summary))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private decimal? _fee = 0;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsFuture), nameof(Problem), nameof(HasProblem), nameof(Summary), nameof(FutureNote), nameof(ShowMoveMoneyOption), nameof(ShowSilentCareerNote))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _isNow = true;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem), nameof(Summary))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private DateTime? _date;

    /// <summary>Weekly wage at the new club, in the currency chosen in Settings. Starts at the current wage.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private decimal? _wage;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private DateTime? _contractExpiry;

    [ObservableProperty] private bool _moveMoney = true;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem), nameof(Summary), nameof(ShowMoveMoneyOption), nameof(ShowSilentCareerNote), nameof(TransferModeNote))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _useInGameEngine;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsLoanDeal), nameof(Eyebrow), nameof(ConfirmButtonText), nameof(Problem), nameof(HasProblem), nameof(Summary), nameof(ShowNativeEngineOption), nameof(ShowMoveMoneyOption), nameof(ShowSilentCareerNote))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _isPermanent = true;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem), nameof(Summary))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private DateTime? _loanExpiry;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem), nameof(Summary))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private decimal? _loanMonthlyFee = 0;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Problem), nameof(HasProblem), nameof(Summary))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private decimal? _loanUnusedFee = 0;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasScheduled))] private string? _scheduledText;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasActiveLoan), nameof(CanTerminateLoan))] private string? _loanBannerText;

    public bool IsFuture
    {
        get => !IsNow;
        set => IsNow = !value;
    }

    public bool IsLoanDeal
    {
        get => !IsPermanent;
        set => IsPermanent = !value;
    }

    public bool IsStaff => Player.Kind == EntityKind.Staff;
    public bool CanCreateLoan => !IsStaff && _session.Transfers.CanCreateLoan;
    public string Eyebrow => IsStaff ? "STAFF MOVE" : IsLoanDeal ? "LOAN DEAL" : "TRANSFER";
    public string ConfirmButtonText => IsLoanDeal ? "Send on loan" : "Transfer";

    public bool HasClub => SelectedClub is not null;
    public bool HasResults => Results.Count > 0;
    public bool HasSearchHint => SearchHint is not null;
    public bool HasScheduled => ScheduledText is not null;
    public bool HasActiveLoan => LoanBannerText is not null;
    public bool CanTerminateLoan => HasActiveLoan && _session.Transfers.CanTerminateLoan;
    public bool CanEditWage => _session.CanEdit(Player.Kind, "Contract.Wage");
    public bool CanEditExpiry => _session.CanEdit(Player.Kind, "Contract.Expiry");
    public bool CanMoveMoney => _session.CanEdit(EntityKind.Club, "Finance.Balance");
    public bool CanUseInGameEngine => !IsStaff && _session.Transfers.CanUseInGameEngine;
    public bool ShowNativeEngineOption => CanUseInGameEngine && IsPermanent;
    public bool ShowMoveMoneyOption => IsPermanent && CanMoveMoney && !(UseInGameEngine && IsNow);
    public bool ShowSilentCareerNote => IsPermanent && !IsStaff && IsLive && !(UseInGameEngine && IsNow);
    public bool IsLive => _session.Database.IsLive;
    public DateTime GameDate => _session.GameDate.ToDateTime(TimeOnly.MinValue);

    public string TransferModeNote => UseInGameEngine
        ? "Runs through Football Manager's own transfer engine: creates Done Deal news, Top Reactions, solidarity payments, and Career History. Takes effect immediately (cannot be undone) — use while the game is idle, not during a match or day advance."
        : "Silent memory edit: stages the move for Save changes and supports Undo last save, but creates no in-game transfer news or Career History fee row.";

    public string FutureNote => _session.Transfers.CanBookInGame
        ? "The game will make the move on that date."
        : "The editor makes the move when the game reaches that date, so keep it open and connected until then. "
          + "If the game moves him to another club first, the game's move stands and this one is cancelled.";

    /// <summary>Raised when the window should close.</summary>
    public event Action? CloseRequested;

    public TransferViewModel(EditorSession session, Entity player, Action<string> status)
    {
        _session = session;
        _status = status;
        Player = player;
        PlayerName = session.Format(player, PropertyCatalog.DisplayName);
        _currentClubId = session.IsSupported(player.Kind, "Contract.Club") ? session.TryRead(player, "Contract.Club") as int? : null;
        CurrentClub = _currentClubId is { } id ? session.NameOf(EntityKind.Club, id) : "No club";
        Picture = new EntityPicture(player, FMOpenEditor.Core.Graphics.GraphicSize.Large);

        var wage = session.TryRead(player, "Contract.Wage") is { } w ? (long)Values.ToDouble(w) : 0;
        CurrentWageText = Values.FormatMoney(wage);
        _wage = (decimal)Math.Round(Money.ToDisplay(wage));

        var game = session.GameDate;
        _date = game.AddMonths(1).ToDateTime(TimeOnly.MinValue);
        _loanExpiry = new DateOnly(game.Year + 1, 5, 31).ToDateTime(TimeOnly.MinValue);
        var expiry = session.TryRead(player, "Contract.Expiry") as DateOnly?;
        _contractExpiry = (expiry is { } e && e > game.AddMonths(6) ? e : game.AddYears(3)).ToDateTime(TimeOnly.MinValue);
        _useInGameEngine = !IsStaff && session.Transfers.CanUseInGameEngine;
        RefreshScheduled();
        RefreshLoan();
        Results.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(SearchHint));
            OnPropertyChanged(nameof(HasSearchHint));
        };
    }

    partial void OnClubSearchChanged(string? value)
    {
        Search(value);
        OnPropertyChanged(nameof(HasSearchHint));
    }

    private void Search(string? text)
    {
        Results.Clear();
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < 2) return;
        _clubs ??= LoadClubs();
        // The best-known clubs first: the save also holds placeholder copies of big clubs with no squad,
        // and those have next to no reputation.
        foreach (var (club, name, _) in _clubs
                     .Where(c => c.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase))
                     .OrderByDescending(c => c.Reputation)
                     .ThenBy(c => c.Name.StartsWith(text, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
                     .ThenBy(c => c.Name.Length)
                     .Take(MaxResults))
        {
            Results.Add(new ClubOption(club, name, DetailOf(club), club.Id == _currentClubId));
        }
        Highlighted = Results.FirstOrDefault();
    }

    private List<(Entity, string, int)> LoadClubs()
    {
        var reputation = _session.IsSupported(EntityKind.Club, "Reputation");
        var all = _session.GetAll(EntityKind.Club);
        if (all.Count > 1000)
        {
            Parallel.For(0, all.Count, i =>
            {
                var c = all[i];
                _ = _session.NameOf(EntityKind.Club, c.Id);
                if (reputation) _ = _session.SortValueOf(c, "Reputation");
            });
        }
        return all
            .Select(c => (c, _session.NameOf(EntityKind.Club, c.Id),
                          reputation && _session.SortValueOf(c, "Reputation") is { } r ? (int)Values.ToDouble(r) : 0))
            .Where(c => c.Item2.Length > 0 && !c.Item2.StartsWith('#'))
            .ToList();
    }

    private string DetailOf(Entity club)
    {
        string Ref(string key, EntityKind kind) =>
            _session.IsSupported(EntityKind.Club, key) && _session.TryRead(club, key) is int id ? _session.NameOf(kind, id) : "";
        var parts = new[] { Ref("League", EntityKind.Competition), Ref("Nation", EntityKind.Nation) };
        return string.Join("  ·  ", parts.Where(p => p.Length > 0 && !p.StartsWith('#')));
    }

    /// <summary>Picks a club from the results and folds the search away.</summary>
    [RelayCommand]
    private void Choose(ClubOption? option)
    {
        option ??= Highlighted;
        if (option is null) return;
        SelectedClub = option;
        IsPicking = false;
    }

    /// <summary>Opens the search again to pick a different club.</summary>
    [RelayCommand]
    private void ChangeClub() => IsPicking = true;

    /// <summary>Back to the club already chosen, without changing it.</summary>
    [RelayCommand]
    private void CancelPicking()
    {
        if (SelectedClub is not null) IsPicking = false;
    }

    private TransferRequest? Request()
    {
        if (SelectedClub is null) return null;
        return new TransferRequest(Player, SelectedClub.Club)
        {
            Fee = Money.ToBase((double)(Fee ?? 0)),
            Date = IsNow || Date is null ? null : DateOnly.FromDateTime(Date.Value),
            Wage = CanEditWage && Wage is { } w ? Money.ToBase((double)w) : null,
            ContractExpiry = CanEditExpiry && ContractExpiry is { } e ? DateOnly.FromDateTime(e) : null,
            MoveMoney = MoveMoney,
            UseInGameEngine = CanUseInGameEngine && UseInGameEngine,
        };
    }

    private LoanRequest? BuildLoanRequest()
    {
        if (SelectedClub is null) return null;
        return new LoanRequest(Player, SelectedClub.Club)
        {
            Expiry = LoanExpiry is { } e ? DateOnly.FromDateTime(e) : null,
            MonthlyFee = Money.ToBase((double)(LoanMonthlyFee ?? 0)),
            UnusedFee = Money.ToBase((double)(LoanUnusedFee ?? 0)),
        };
    }

    public string? Problem
    {
        get
        {
            if (IsLoanDeal)
            {
                if (!CanCreateLoan) return "Creating new loan deals isn't supported for this game version yet.";
                if (SelectedClub is null) return null;
                return BuildLoanRequest() is { } lr ? _session.Transfers.SendOnLoanProblem(lr) : null;
            }
            if (!_session.Transfers.CanTransferEntity(Player))
                return IsStaff ? "Moving staff isn't supported for this game version yet." : "Moving players isn't supported for this game version yet.";
            if (SelectedClub is null) return null;
            if (IsFuture && Date is null) return "Pick the date of the move.";
            return Request() is { } r ? _session.Transfers.Problem(r) : null;
        }
    }

    public bool HasProblem => Problem is not null;

    public string Summary
    {
        get
        {
            if (SelectedClub is null) return "";
            if (IsLoanDeal)
            {
                var until = LoanExpiry is { } e ? $" until {DateOnly.FromDateTime(e):dd MMM yyyy}" : "";
                var fee = LoanMonthlyFee is > 0 ? $" ({Values.FormatMoney(Money.ToBase((double)LoanMonthlyFee))}/month)" : "";
                return $"{PlayerName} joins {SelectedClub.Name} on loan{until}{fee}.";
            }
            var feeText = Fee is > 0 ? $"for {Values.FormatMoney(Money.ToBase((double)Fee))}" : "on a free";
            var when = IsNow || Date is null ? "now" : $"on {DateOnly.FromDateTime(Date.Value):dd MMM yyyy}";
            var suffix = CanUseInGameEngine && UseInGameEngine && (IsNow || Date is null)
                ? " (official in-game deal with news)"
                : "";
            return $"{PlayerName} joins {SelectedClub.Name} {feeText}, {when}{suffix}.";
        }
    }

    private bool CanConfirm() => SelectedClub is not null && Problem is null;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        if (IsLoanDeal)
        {
            if (BuildLoanRequest() is not { } loanReq) return;
            try
            {
                _session.Transfers.SendOnLoan(loanReq);
                var club = SelectedClub!.Name;
                _status(_session.AutoSave
                    ? $"{PlayerName} joined {club} on loan."
                    : $"{PlayerName} joins {club} on loan. Save changes to apply in the game.");
                CloseRequested?.Invoke();
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
                _status(ex.Message);
            }
            return;
        }

        if (Request() is not { } request) return;
        try
        {
            var outcome = _session.Transfers.Transfer(request);
            var club = SelectedClub!.Name;
            _status(outcome switch
            {
                TransferOutcome.ExecutedInGame => $"{PlayerName} completed an official move to {club} in-game (Done Deal news & career history created).",
                TransferOutcome.Scheduled => $"{PlayerName} will join {club} on {request.Date:dd MMM yyyy}. Keep the editor connected until then.",
                TransferOutcome.BookedInGame => $"{PlayerName}'s move to {club} is booked for {request.Date:dd MMM yyyy}. Save changes to apply in the game.",
                _ when _session.AutoSave => $"{PlayerName} joined {club}.",
                _ => $"{PlayerName} joins {club}. Save changes to apply in the game.",
            });
            CloseRequested?.Invoke();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            _status(ex.Message);
        }
    }

    [RelayCommand]
    private void CancelScheduled()
    {
        _session.Transfers.Cancel(Player);
        RefreshScheduled();
        _status($"Cancelled {PlayerName}'s scheduled transfer.");
    }

    [RelayCommand]
    private void TerminateLoan()
    {
        if (!CanTerminateLoan) return;
        try
        {
            _session.Transfers.TerminateLoan(Player);
            RefreshLoan();
            OnPropertyChanged(nameof(Problem));
            OnPropertyChanged(nameof(HasProblem));
            ConfirmCommand.NotifyCanExecuteChanged();
            _status(_session.AutoSave
                ? $"Terminated {PlayerName}'s loan — returned to {CurrentClub}."
                : $"Terminated {PlayerName}'s loan — returning to {CurrentClub}. You can transfer them now.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            _status(ex.Message);
        }
    }

    [RelayCommand] private void Close() => CloseRequested?.Invoke();

    private void RefreshLoan()
    {
        LoanBannerText = _session.IsSupported(Player.Kind, "Loan.Club") && _session.TryRead(Player, "Loan.Club") is int loanClubId
            ? $"{PlayerName} is currently on loan at {_session.NameOf(EntityKind.Club, loanClubId)}. Terminate the loan to return them to {CurrentClub} before transferring."
            : null;
    }

    private void RefreshScheduled()
    {
        ScheduledText = _session.Transfers.ScheduledFor(Player) is { } s
            ? $"Already set to join {_session.NameOf(EntityKind.Club, s.Request.ToClub.Id)} on {s.Date:dd MMM yyyy}. A new transfer replaces it."
            : null;
    }
}
