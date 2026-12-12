using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FMOpenEditor.App.Services;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Diagnostics;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Graphics;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Presets;

namespace FMOpenEditor.App.ViewModels;

/// <param name="Section">Heading shown above this entry when it starts a new group in the sidebar.</param>
public sealed partial class NavItem(string title, string icon, Func<object> createPage, string? section = null) : ObservableObject
{
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    public Func<object> CreatePage { get; } = createPage;
    public string? Section { get; } = section;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasBadge))] private int _badgeCount;
    public bool HasBadge => BadgeCount > 0;
}

public sealed record PendingChangeItem(PendingChange Change, string EntityName, string PropertyLabel, string FromText, string ToText);

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _watchTimer;
    private int _watchTickRunning;
    private bool _staleShown;
    private long _lastAutoReloadMs;
    private string? _sessionStatePath;
    private SessionStateStore? _pendingSavedState;
    private bool _sessionStateSyncEnabled;
    private readonly Dictionary<NavItem, object> _pages = [];
    private IMemoryAccess? _liveMemory;
    private string? _liveModuleInfo;
    private nint _liveModuleBase;
    private long _liveModuleSize;
    private RelationIndex? _relations;

    /// <summary>A place in the app: a page and the entity open on it, if any.</summary>
    private sealed record Spot(NavItem Page, Entity? Entity);

    // Browser-style history: pages switched to, links followed and rows opened.
    private readonly Stack<Spot> _back = new();
    private readonly Stack<Spot> _forward = new();
    private Spot? _here;
    private DateTime _lastPick;
    private bool _restoring;

    public PresetLibrary Presets { get; }
    public DefinitionLibrary Definitions { get; }
    public ObservableCollection<NavItem> Nav { get; } = [];
    public ObservableCollection<PendingChangeItem> PendingItems { get; } = [];
    private NavItem? _watchNav;
    private NavItem? _shortlistNav;
    private NavItem? _similarNav;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsConnected), nameof(ConnectionLabel))]
    private EditorSession? _session;
    [ObservableProperty] private NavItem? _selectedNav;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(GoBackCommand))] private bool _canGoBack;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(GoForwardCommand))] private bool _canGoForward;
    [ObservableProperty] private string? _backTip;
    [ObservableProperty] private string? _forwardTip;
    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private string _status = "Ready.";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasPending))] private int _pendingCount;
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _autoSave;
    [ObservableProperty] private string? _connectMessage;
    [ObservableProperty] private IReadOnlyList<string> _connectDetails = [];
    [ObservableProperty] private bool _isNight = true;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isIndexingGraphics;
    [ObservableProperty] private string? _graphicsStatus;
    [ObservableProperty] private bool _hasRestorableState;
    [ObservableProperty] private string? _restorableStatePrompt;
    [ObservableProperty] private bool _canUnlockReadOnly;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasAvailableUpdate))] private string? _availableUpdateText;
    private string? _availableUpdateUrl;

    public bool HasAvailableUpdate => !string.IsNullOrEmpty(AvailableUpdateText) && !string.IsNullOrEmpty(_availableUpdateUrl);

    private string? _edition;

    /// <summary>Appearance and graphics preferences (the gear in the top bar).</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>Raised when the user asks to compare two entities; the view opens a window.</summary>
    public event Action<CompareViewModel>? CompareRequested;

    /// <summary>Raised when the user asks to transfer a player; the view opens the Transfer window.</summary>
    public event Action<TransferViewModel>? TransferRequested;

    public bool IsConnected => Session is not null;
    public bool HasPending => PendingCount > 0;
    public string ConnectionLabel => Session?.Database.DisplayName ?? "Not connected";
    public string AppVersion => $"v{typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3)}";

    public MainWindowViewModel()
    {
        var baseDir = AppContext.BaseDirectory;
        Presets = new PresetLibrary(Path.Combine(baseDir, "presets"), PresetLibrary.DefaultUserFolder);
        Definitions = DefinitionLibrary.LoadFolder(Path.Combine(baseDir, "definitions"));

        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _watchTimer.Tick += async (_, _) => await RunWatchTickAsync();
        _watchTimer.Start();

        _autoSave = AppServices.Settings.AutoSave;
        Settings = new SettingsViewModel(StartGraphics, OnCurrencyChanged, CopyDiagnostics,
            p => ExportRecipe(p), p => ImportRecipe(p),
            v => { if (Session is not null) Session.AutoAbility = v; });
        ImageService.Instance.Changed += OnGraphicsChanged;
        IsNight = AppServices.IsNight;
        if (Avalonia.Application.Current is { } app)
            app.ActualThemeVariantChanged += (_, _) => IsNight = AppServices.IsNight;

        ShowHome();
        StartBackgroundUpdateCheck();
    }

    private void StartBackgroundUpdateCheck()
    {
        if (!AppServices.Settings.CheckForUpdates) return;
        // Skip network requests during headless UI tests.
        if (Avalonia.Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            return;
        var current = AppVersion;
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500).ConfigureAwait(false);
            var update = await UpdateChecker.CheckLatestAsync(current).ConfigureAwait(false);
            if (update is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                _availableUpdateUrl = update.ReleaseUrl;
                AvailableUpdateText = $"Update v{update.LatestVersion}";
            });
        });
    }

    [RelayCommand]
    private void OpenUpdate()
    {
        if (string.IsNullOrWhiteSpace(_availableUpdateUrl)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_availableUpdateUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("UpdateCheck", $"Could not open release page: {ex.Message}");
        }
    }

    /// <summary>Flips between Day and Night from the top bar.</summary>
    [RelayCommand]
    private void ToggleTheme()
    {
        var settings = AppServices.Settings;
        settings.Theme = IsNight ? ThemeChoice.Day : ThemeChoice.Night;
        settings.Save();
        AppServices.ApplyTheme(settings.Theme);
        IsNight = AppServices.IsNight;
        Settings.SyncTheme();
    }

    /// <summary>
    /// (Re)indexes the FM graphics folder for the open save. Pictures only make sense for a real
    /// save, whose ids match the packs; otherwise the UI shows names alone.
    /// </summary>
    private void StartGraphics()
    {
        var images = ImageService.Instance;
        var settings = AppServices.Settings;
        var usable = Session is { } s && (s.Database.IsLive || AppServices.PicturesForDemo);
        if (!usable || !settings.ShowPictures)
        {
            images.Disable();
            return;
        }

        var roots = GraphicsLocator.Find(_edition, settings.GraphicsFolder);
        if (roots.Count == 0)
        {
            images.Disable();
            return;
        }
        _ = images.IndexAsync(roots);
    }

    /// <summary>Every amount on screen is re-shown in the currency just chosen in Settings.</summary>
    private void OnCurrencyChanged()
    {
        foreach (var p in _pages.Values.OfType<BrowserViewModel>()) p.CurrencyChanged();
        Status = $"Amounts are now shown in {Money.Current.Name}.";
    }

    /// <summary>The save's currencies with the game's own exchange rates (units per pound).</summary>
    private static List<CurrencyDisplay> ReadCurrencies(EditorSession session)
    {
        const EntityKind kind = EntityKind.Currency;
        if (!session.IsSupported(kind, "ExchangeRate")) return [];
        var list = new List<CurrencyDisplay>();
        foreach (var e in session.GetAll(kind))
        {
            if (session.TryRead(e, "ExchangeRate") is not double rate || !(rate > 0) || !double.IsFinite(rate)) continue;
            if (session.TryRead(e, "Name") is not string { Length: > 0 } name) continue;
            string Text(string key) => session.IsSupported(kind, key) ? session.TryRead(e, key) as string ?? "" : "";
            list.Add(new CurrencyDisplay(e.Id, name, Text("Symbol"), Text("ShortName"), rate));
        }
        return list;
    }

    private void OnGraphicsChanged()
    {
        var images = ImageService.Instance;
        IsIndexingGraphics = images.IsIndexing;
        GraphicsStatus = images.IsIndexing ? "Reading graphics packs…"
            : images.Active && !images.Library.IsEmpty ? $"{images.Library.Count:N0} pictures" : null;
    }

    private void ShowHome()
    {
        Nav.Clear();
        _pages.Clear();
        CurrentPage = this; // the home page binds straight to this view model
    }

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is null) return;
        if (!_pages.TryGetValue(value, out var page)) _pages[value] = page = value.CreatePage();
        CurrentPage = page;
        if (!_restoring) Visit(new Spot(value, (page as BrowserViewModel)?.Editor?.Entity));
    }

    partial void OnSessionChanged(EditorSession? value) => Settings?.SetConnected(value is not null);

    partial void OnAutoSaveChanged(bool value)
    {
        AppServices.Settings.AutoSave = value;
        AppServices.Settings.Save();
        if (Session is null) return;
        Session.AutoSave = value;
        if (value && Session.Changes.Count > 0) Save();
    }

    [RelayCommand]
    private void OpenDemo() => Open(new DemoDatabase(), null, null);

    [RelayCommand]
    private async Task ConnectGame()
    {
        ConnectDetails = [];
        ConnectMessage = null;
        if (!OperatingSystem.IsWindows())
        {
            ConnectMessage = "Connecting to the game is only supported on Windows for now.";
            return;
        }

        IsBusy = true;
        try
        {
            // Finding the process and walking the game's lists can take a moment on a big save;
            // doing it off the UI thread keeps the loading animation moving.
            var game = await Task.Run(() => GameProcess.FindRunning());
            if (game is null)
            {
                ConnectMessage = "Football Manager isn't running. Start the game and load your save, then try again. " +
                                 "If the game is running as administrator, run FM OpenEditor as administrator too.";
                return;
            }

            var def = Definitions.Match(game.ModuleVersion);
            if (def is null)
            {
                ConnectMessage = $"No game definition matches FM build {game.ModuleVersion}. " +
                                 "Copy definitions/_template.json to start mapping it (docs/DEFINITIONS.md).";
                return;
            }

            var (memory, db) = await Task.Run(() => AttachLiveDatabase(game, def));
            _edition = def.Version.Split('.')[0];

            var mapped = def.Structs.Values.Sum(f => f.Values.Count(x => x.IsMapped));
            var total = def.Structs.Values.Sum(f => f.Count);
            var details = new List<string>
            {
                $"Definition: {Path.GetFileName(def.SourcePath)} — {mapped} of {total} fields mapped{(def.Verified ? "" : ", not yet verified")}.",
            };
            details.AddRange(db.Warnings);
            ConnectDetails = details;

            var info = $"{game.ProcessName}.exe (pid {game.ProcessId}) · {def.Module} at 0x{game.ModuleBase:X}, {game.ModuleSize / 1048576} MB";
            Open(db, memory, info, game.ModuleBase, game.ModuleSize);
            if (db.GetAll(EntityKind.Player).Count == 0)
            {
                ConnectMessage = "Attached, but no players were found: this game version isn't mapped yet. The Research tools are ready for mapping it.";
            }
            else if (db.IsReadOnly)
            {
                ConnectMessage = db.ReadOnlyReason;
                Status = db.ReadOnlyReason ?? "Opened in read-only mode.";
            }
            else
            {
                ConnectMessage = null;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("ConnectGame", ex);
            ConnectMessage = $"Couldn't attach to the game: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static (ProcessMemory Memory, LiveDatabase Database) AttachLiveDatabase(GameProcess game, GameDefinition def)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Connecting to the game is only supported on Windows.");
        var m = new ProcessMemory(game.ProcessId);
        try
        {
            var live = new LiveDatabase(m, def, game.ModuleBase, game.ModuleSize,
                $"FM {def.Version} · live (build {game.ModuleVersion})", owner: m);
            if (!DefinitionLibrary.IsExactMatch(def, game.ModuleVersion))
            {
                live.SetReadOnly($"FM build {game.ModuleVersion} is not verified for definition {def.Version}; opened in read-only mode to protect your save.");
            }
            live.VerifySanity();
            return (m, live);
        }
        catch
        {
            m.Dispose();
            throw;
        }
    }

    private void Open(IGameDatabase db, IMemoryAccess? memory, string? moduleInfo, nint moduleBase = 0, long moduleSize = 0)
    {
        Disconnect();
        _liveMemory = memory;
        _liveModuleInfo = moduleInfo;
        _liveModuleBase = moduleBase;
        _liveModuleSize = moduleSize;
        CanUnlockReadOnly = db is LiveDatabase { CanUnlockReadOnly: true };
        var session = new EditorSession(db) { AutoSave = AutoSave, AutoAbility = AppServices.Settings.AutoAbility };
        session.Changes.Changed += UpdatePending;
        if (db.IsLive)
        {
            _sessionStatePath = SessionStateStore.PathForSave(session);
            _pendingSavedState = SessionStateStore.Load(_sessionStatePath);
            var (matchingWatches, matchingTransfers) = _pendingSavedState.CountMatches(session);
            var matchingBookmarks = _pendingSavedState.CountMatchingBookmarks(session);
            if (matchingWatches > 0 || matchingTransfers > 0 || matchingBookmarks > 0)
            {
                HasRestorableState = true;
                var bits = new List<string>();
                if (matchingWatches > 0) bits.Add($"{matchingWatches} watch(es)");
                if (matchingTransfers > 0) bits.Add($"{matchingTransfers} scheduled transfer(s)");
                if (matchingBookmarks > 0) bits.Add($"{matchingBookmarks} shortlist item(s)");
                RestorableStatePrompt = $"Restore {string.Join(", ", bits)} from your last session on this save?";
                _sessionStateSyncEnabled = false;
            }
            else
            {
                HasRestorableState = false;
                RestorableStatePrompt = null;
                _sessionStateSyncEnabled = true;
            }
            void SaveSessionState()
            {
                if (!_sessionStateSyncEnabled || _sessionStatePath is null) return;
                SessionStateStore.Capture(session, _pendingSavedState).Save(_sessionStatePath);
            }
            session.Watcher.Changed += SaveSessionState;
            session.Transfers.Changed += SaveSessionState;
            session.Shortlist.Changed += SaveSessionState;
        }
        Session = session;
        if (db.IsLive) _ = session.WarmUpAsync();
        _relations = new RelationIndex(session);
        Settings.UseCurrencies(ReadCurrencies(session), db.GameCurrencyId);
        ClearHistory();
        if (!db.IsLive) _edition = null;
        StartGraphics();

        Nav.Clear();
        _pages.Clear();
        // Your own club first: the club of each manager the people playing this save control.
        var relations = _relations!;
        var myClubs = db.HumanManagers.Select(h => session.TryRead(h, "Contract.Club")).OfType<int>().Distinct()
            .Select(id => db.Find(EntityKind.Club, id)).OfType<Entity>().ToList();
        foreach (var club in myClubs)
        {
            var c = club;
            var name = session.NameOf(EntityKind.Club, c.Id);
            // With several human clubs (a network or multi-manager save), say whose squad each one is.
            var squad = myClubs.Count > 1 ? $"Squad · {name}" : "Squad";
            var staff = myClubs.Count > 1 ? $"Club staff · {name}" : "Club staff";
            Nav.Add(new NavItem(name, "club", () => NewBrowser(EntityKind.Club, () => [c]), Nav.Count == 0 ? "MY CLUB" : null));
            Nav.Add(new NavItem(squad, "player",
                () => NewBrowser(EntityKind.Player, () => relations.Find(EntityKind.Player, "Contract.Club", c.Id).ToList(), squad)));
            Nav.Add(new NavItem(staff, "staff",
                () => NewBrowser(EntityKind.Staff, () => relations.Find(EntityKind.Staff, "Contract.Club", c.Id).ToList(), staff)));
        }
        // Grouped so the record types read as four short lists. A type is listed only when this
        // game version has records for it (the demo database has just the first five).
        // Teams have no page: people look for clubs, and a club's page carries its first team's fields.
        (string Section, EntityKind[] Kinds)[] groups =
        [
            ("PEOPLE", [EntityKind.Player, EntityKind.Staff]),
            ("FOOTBALL", [EntityKind.Club, EntityKind.Competition, EntityKind.Stadium, EntityKind.Award, EntityKind.Derby]),
            ("WORLD", [EntityKind.Nation, EntityKind.Continent, EntityKind.City, EntityKind.LocalRegion, EntityKind.Language, EntityKind.Currency, EntityKind.Weather]),
            ("GAME DATA", [EntityKind.Injury, EntityKind.MediaSource, EntityKind.StageName]),
        ];
        foreach (var (section, kinds) in groups)
        {
            var first = true;
            foreach (var kind in kinds.Where(k => k <= EntityKind.Nation || db.GetAll(k).Count > 0))
            {
                var k = kind;
                Nav.Add(new NavItem(PropertyCatalog.Plural(k), KindIcon(k), () => NewBrowser(k), first ? section : null));
                first = false;
            }
        }
        session.Watcher.Changed += UpdateWatchBadge;
        session.Transfers.Changed += UpdateWatchBadge;
        session.Shortlist.Changed += UpdateShortlistBadge;
        _shortlistNav = new NavItem("Shortlist", "star",
            () => new ShortlistViewModel(session, Navigate, (a, b) => CompareRequested?.Invoke(new CompareViewModel(session, a, b)), s => Status = s), "TOOLS");
        Nav.Add(_shortlistNav);
        _watchNav = new NavItem("Watch list", "snow", () => new WatchListViewModel(session, Navigate));
        Nav.Add(_watchNav);
        Nav.Add(new NavItem("Research", "flask", () => new ResearchViewModel(_liveMemory, _liveModuleInfo, _liveModuleBase, _liveModuleSize)));
        SelectedNav = Nav[0];
        UpdateShortlistBadge();
        UpdateWatchBadge();
        UpdatePending();
        Status = $"Opened {db.DisplayName}: {db.GetAll(EntityKind.Player).Count:N0} players, {db.GetAll(EntityKind.Club).Count:N0} clubs.";
    }

    private BrowserViewModel NewBrowser(EntityKind kind, Func<IReadOnlyList<Entity>>? source = null, string? title = null, bool preserveOrder = false)
    {
        var browser = new BrowserViewModel(Session!, kind, Presets, s => Status = s,
            (a, b) => CompareRequested?.Invoke(new CompareViewModel(Session!, a, b)), Navigate, _relations,
            p => TransferRequested?.Invoke(new TransferViewModel(Session!, p, s => Status = s)), source, title,
            ShowSimilarPlayers, preserveOrder);
        // Opening a row is a step in the history too, so Back returns to the previous player.
        browser.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(BrowserViewModel.Editor) || _restoring) return;
            if (!ReferenceEquals(CurrentPage, browser) || SelectedNav is not { } page || browser.Editor?.Entity is not { } entity) return;
            Visit(new Spot(page, entity), pick: true);
        };
        return browser;
    }

    private static string KindIcon(EntityKind kind) => kind switch
    {
        EntityKind.Player => "player",
        EntityKind.Staff => "staff",
        EntityKind.Club or EntityKind.Team or EntityKind.Derby => "club",
        EntityKind.Competition or EntityKind.Award or EntityKind.StageName => "trophy",
        EntityKind.Nation or EntityKind.Stadium or EntityKind.City or EntityKind.LocalRegion or EntityKind.Continent => "globe",
        EntityKind.Injury => "bolt",
        EntityKind.Weather => "sun",
        _ => "folder",
    };

    /// <summary>Follows a link: switches to the page for <paramref name="entity"/>'s kind and opens it there.</summary>
    public void Navigate(Entity entity)
    {
        // A team (a derby's two sides, say) opens as the club it belongs to.
        if (entity.Kind == EntityKind.Team && Session is { } s)
        {
            if (s.TryRead(entity, "Club") is not int clubId || s.Database.Find(EntityKind.Club, clubId) is not { } club) return;
            entity = club;
        }
        var target = Nav.FirstOrDefault(n => n.Title == PropertyCatalog.Plural(entity.Kind));
        if (target is null) return;
        Show(new Spot(target, entity));
        Visit(new Spot(target, entity));
    }

    /// <summary>Back one step: the previous page, player, club…</summary>
    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack() => Step(_back, _forward);

    /// <summary>Forward again after going back.</summary>
    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void GoForward() => Step(_forward, _back);

    private void Step(Stack<Spot> from, Stack<Spot> to)
    {
        if (!from.TryPop(out var spot)) return;
        if (_here is { } here) to.Push(here);
        _here = spot;
        Show(spot);
        UpdateHistory();
    }

    /// <summary>Puts a spot on screen without recording it.</summary>
    private void Show(Spot spot)
    {
        _restoring = true;
        try
        {
            SelectedNav = spot.Page;
            if (spot.Entity is { } e) (CurrentPage as BrowserViewModel)?.Open(e);
        }
        finally
        {
            _restoring = false;
        }
    }

    /// <summary>
    /// Records arriving at <paramref name="spot"/>. Rows picked in quick succession (arrowing down the
    /// list) count as one step, and the first pick on a page replaces the empty page.
    /// </summary>
    private void Visit(Spot spot, bool pick = false)
    {
        var now = DateTime.UtcNow;
        if (_here is { } here)
        {
            if (here == spot) return;
            var samePage = here.Page == spot.Page;
            var replace = samePage && (here.Entity is null || pick && now - _lastPick < TimeSpan.FromMilliseconds(700));
            if (!replace) _back.Push(here);
            _forward.Clear();
        }
        _here = spot;
        if (pick) _lastPick = now;
        UpdateHistory();
    }

    private string Describe(Spot spot) =>
        spot.Entity is { } e && Session is { } s ? s.NameOf(e.Kind, e.Id) : spot.Page.Title;

    private void UpdateHistory()
    {
        CanGoBack = _back.Count > 0;
        CanGoForward = _forward.Count > 0;
        BackTip = _back.TryPeek(out var b) ? $"Back to {Describe(b)} (mouse back button, Alt+Left)" : "Back";
        ForwardTip = _forward.TryPeek(out var f) ? $"Forward to {Describe(f)} (mouse forward button, Alt+Right)" : "Forward";
    }

    private void ClearHistory()
    {
        _back.Clear();
        _forward.Clear();
        _here = null;
        UpdateHistory();
    }

    private void ShowSimilarPlayers(Entity target)
    {
        if (Session is not { } s || target.Kind != EntityKind.Player) return;
        var matches = PlayerScouting.FindSimilar(s, target, 30);
        var name = s.NameOf(target.Kind, target.Id);
        if (matches.Count == 0)
        {
            Status = $"No similar players found for {name}.";
            return;
        }
        var players = matches.Select(m => m.Player).ToList();
        if (_similarNav is not null)
        {
            if (_pages.Remove(_similarNav, out var oldPage) && oldPage is BrowserViewModel ob) ob.Detach();
            Nav.Remove(_similarNav);
        }
        var title = $"Similar · {name}";
        _similarNav = new NavItem(title, "search", () => NewBrowser(EntityKind.Player, () => players, title, preserveOrder: true));
        Nav.Add(_similarNav);
        SelectedNav = _similarNav;
        Status = $"Found {matches.Count} players most similar to {name} (top match {matches[0].SimilarityPercent:0.#}%).";
    }

    private void UpdateShortlistBadge()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateShortlistBadge);
            return;
        }
        if (_shortlistNav is null || Session is not { } s) return;
        _shortlistNav.BadgeCount = s.Shortlist.Count;
    }

    private void UpdateWatchBadge()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateWatchBadge);
            return;
        }
        if (_watchNav is null || Session is not { } s) return;
        _watchNav.BadgeCount = s.Watcher.Watches.Select(w => w.Entity).Distinct().Count() + s.Transfers.Scheduled.Count;
    }

    private void UpdatePending()
    {
        PendingCount = Session?.Changes.Count ?? 0;
        CanUndo = Session?.Changes.CanUndo ?? false;
        PendingItems.Clear();
        if (Session is not { } s) return;
        foreach (var c in s.Changes.Pending
            .Select(c =>
            {
                var entityName = s.TryRead(c.Entity, PropertyCatalog.DisplayName) as string ?? c.Entity.ToString();
                var def = PropertyCatalog.Find(c.Entity.Kind, c.Key);
                var label = def?.Label ?? c.Key;
                var fromText = def is null ? c.Original?.ToString() ?? "—" : Values.Format(def, c.Original, s.NameOf);
                var toText = def is null ? c.Value?.ToString() ?? "—" : Values.Format(def, c.Value, s.NameOf);
                return new PendingChangeItem(c, entityName, label, fromText, toText);
            })
            .OrderBy(i => i.EntityName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.PropertyLabel, StringComparer.OrdinalIgnoreCase))
        {
            PendingItems.Add(c);
        }
    }

    [RelayCommand]
    private void OpenPendingEntity(PendingChangeItem item) => Navigate(item.Change.Entity);

    [RelayCommand]
    private void DiscardPendingItem(PendingChangeItem item)
    {
        if (Session?.Discard(item.Change.Entity, item.Change.Key) == true)
            Status = $"Discarded change to {item.EntityName} ({item.PropertyLabel}).";
    }

    [RelayCommand]
    private void Save()
    {
        if (Session is null) return;
        var n = Session.Changes.Count;
        var failed = Session.Save();
        Status = failed.Count == 0
            ? $"Saved {n} change(s) to {(Session.Database.IsLive ? "the game" : "the demo save")}."
            : $"Saved {n - failed.Count}, {failed.Count} failed: {failed[0].Error.Message}";
    }

    [RelayCommand]
    private void Discard()
    {
        Session?.Discard();
        Status = "Pending changes discarded.";
    }

    [RelayCommand]
    private void Undo()
    {
        if (Session is null) return;
        try
        {
            var n = Session.UndoLastSave();
            Status = n > 0 ? $"Undid the last save ({n} value(s) restored)." : "Nothing to undo.";
        }
        catch (Exception ex) when (ex is UndoRefusedException or StaleDataException)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private void RestoreSavedState()
    {
        if (Session is not { } s || _pendingSavedState is null) return;
        HasRestorableState = false;
        RestorableStatePrompt = null;
        var (w, t) = _pendingSavedState.RestoreInto(s, enforceSaveKey: true);
        _sessionStateSyncEnabled = true;
        if (_sessionStatePath is not null)
            SessionStateStore.Capture(s, _pendingSavedState).Save(_sessionStatePath);
        Status = $"Restored {w} watch(es) and {t} scheduled transfer(s) for this save.";
    }

    [RelayCommand]
    private void DismissSavedState()
    {
        HasRestorableState = false;
        RestorableStatePrompt = null;
        _pendingSavedState = null;
        _sessionStateSyncEnabled = true;
        if (Session is { } s && _sessionStatePath is not null)
            SessionStateStore.Capture(s).Save(_sessionStatePath);
        Status = "Previous watch list dismissed for this save.";
    }

    private async Task RunWatchTickAsync()
    {
        if (Session is not { } s) return;
        if (Interlocked.Exchange(ref _watchTickRunning, 1) != 0) return;
        try
        {
            var (isStale, restored, done, dropped, watchesChanged, transfersChanged) = s.Database.IsLive
                ? await Task.Run(() => ExecuteWatchTick(s))
                : ExecuteWatchTick(s);

            if (isStale)
            {
                if (AppServices.Settings.AutoReloadOnSaveChange && s.Database.IsLive)
                {
                    var now = Environment.TickCount64;
                    if (now - _lastAutoReloadMs >= 4000)
                    {
                        _lastAutoReloadMs = now;
                        await TryAutoReloadSaveAsync(s);
                    }
                    return;
                }
                if (!_staleShown)
                {
                    _staleShown = true;
                    Status = "The game loaded another save or went back to its menu. Press Refresh to read it again; " +
                             "nothing is written until then.";
                }
                return;
            }
            _staleShown = false;

            // Fire all events on the UI thread after background memory I/O completes.
            if (watchesChanged) s.Watcher.NotifyChanged();
            if (transfersChanged) s.Transfers.NotifyChanged();
            if (restored > 0 || done > 0) s.RaiseValuesChanged();

            if (dropped.Count > 0)
            {
                var who = string.Join(", ", dropped.Select(d => s.NameOf(EntityKind.Player, d.Request.Player.Id)));
                Status = $"Scheduled transfer cancelled: {who} had already moved club in the game.";
            }
            else if (done > 0)
            {
                Status = done == 1 ? "A scheduled transfer went through." : $"{done} scheduled transfers went through.";
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("WatchTick", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchTickRunning, 0);
        }
    }

    /// <summary>
    /// Automatically refreshes a stale live session when FM27 reloads or switches saves. If FM27 is
    /// currently sitting on its main menu (0 players), keeps waiting until a save is loaded.
    /// </summary>
    internal async Task<bool> TryAutoReloadSaveAsync(EditorSession session)
    {
        IsBusy = true;
        try
        {
            await session.RefreshAsync();
            if (session.GetAll(EntityKind.Player).Count == 0 && session.GetAll(EntityKind.Club).Count == 0)
            {
                if (!_staleShown)
                {
                    _staleShown = true;
                    Status = "Game returned to menu — waiting for a save to load (auto-reload active)…";
                }
                return false;
            }
            if (session.Changes.Count > 0) session.Discard();
            _staleShown = false;
            foreach (var p in _pages.Values.OfType<BrowserViewModel>()) p.SearchCommand.Execute(null);
            UpdatePending();
            UpdateWatchBadge();
            UpdateShortlistBadge();
            Status = "Detected a reloaded save — refreshed game data automatically.";
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("AutoReload", ex.Message);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static (bool IsStale, int Restored, int Done, IReadOnlyList<ScheduledTransfer> Dropped, bool WatchesChanged, bool TransfersChanged) ExecuteWatchTick(EditorSession s)
    {
        if (s.Database is LiveDatabase live && live.CheckStale())
            return (true, 0, 0, [], false, false);
        s.CheckDateChanged();
        var restored = s.Watcher.Tick(raiseEvents: false, out var watchesChanged);
        var done = s.Transfers.Tick(raiseEvents: false, out var transfersChanged);
        var dropped = s.Transfers.TakeDropped();
        return (false, restored, done, dropped, watchesChanged, transfersChanged);
    }

    /// <summary>Builds a full diagnostic report for the current session and recent log events.</summary>
    public string BuildDiagnosticsReport() =>
        DiagnosticLog.BuildReport(Session, AppVersion, _liveModuleInfo);

    /// <summary>Exports staged pending edits (or the last saved batch) to a portable JSON recipe file.</summary>
    public int ExportRecipe(string path, string? name = null)
    {
        if (Session is not { } session)
            throw new InvalidOperationException("Connect to a save before exporting an edit recipe.");
        var recipeName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name;
        var recipe = EditRecipe.FromSession(session, string.IsNullOrWhiteSpace(recipeName) ? "Edit Recipe" : recipeName);
        if (recipe.Edits.Count == 0)
        {
            Status = "No pending or recently saved edits to export yet.";
            return 0;
        }
        recipe.Save(path);
        Status = $"Exported {recipe.Edits.Count} edit(s) to {Path.GetFileName(path)}.";
        return recipe.Edits.Count;
    }

    /// <summary>Loads a portable JSON recipe file and stages (or auto-saves) its edits into the current session.</summary>
    public (int Applied, int Skipped) ImportRecipe(string path)
    {
        if (Session is not { } session)
            throw new InvalidOperationException("Connect to a save before importing an edit recipe.");
        var recipe = EditRecipe.Load(path);
        var (applied, skipped) = recipe.ApplyTo(session);
        if (applied > 0 && AutoSave) Save();
        foreach (var p in _pages.Values.OfType<BrowserViewModel>()) p.Editor?.Reload();
        Status = applied == 0
            ? $"No edits from {Path.GetFileName(path)} matched editable fields in this save ({skipped} skipped)."
            : skipped == 0
                ? $"Imported {applied} edit(s) from {Path.GetFileName(path)}{(AutoSave ? " and saved" : ", ready to save")}."
                : $"Imported {applied} edit(s) from {Path.GetFileName(path)} ({skipped} skipped){(AutoSave ? " and saved" : ", ready to save")}.";
        return (applied, skipped);
    }

    [RelayCommand]
    private async Task CopyDiagnostics()
    {
        var report = BuildDiagnosticsReport();
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow.Clipboard: { } clipboard })
        {
            await clipboard.SetTextAsync(report);
            Status = "Copied diagnostics report to clipboard.";
        }
        else
        {
            Status = $"Diagnostics written to {DiagnosticLog.DefaultLogPath}.";
        }
    }

    [RelayCommand]
    private async Task Refresh()
    {
        if (Session is not { } session) return;
        if (session.Database.IsLive)
        {
            IsBusy = true;
            try
            {
                await session.RefreshAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }
        else
        {
            session.Refresh();
        }
        foreach (var p in _pages.Values.OfType<BrowserViewModel>()) p.SearchCommand.Execute(null);
        Status = "Re-read the game data.";
    }

    [RelayCommand]
    private void UnlockReadOnly()
    {
        if (Session?.Database is not LiveDatabase live || !live.UnlockReadOnly()) return;
        CanUnlockReadOnly = false;
        ConnectMessage = null;
        var currentNav = SelectedNav;
        var currentEntity = (CurrentPage as BrowserViewModel)?.Editor?.Entity;
        foreach (var p in _pages.Values)
        {
            if (p is BrowserViewModel b) b.Detach();
            if (p is WatchListViewModel w) w.Detach();
            if (p is ShortlistViewModel sl) sl.Detach();
        }
        _pages.Clear();
        if (currentNav is not null)
        {
            var page = currentNav.CreatePage();
            _pages[currentNav] = page;
            CurrentPage = page;
            if (currentEntity is not null && page is BrowserViewModel browser)
                browser.Open(currentEntity);
        }
        Status = "Unlocked editing for this unverified build (sanity check passed). Back up your save before saving changes.";
    }

    [RelayCommand]
    private void Disconnect()
    {
        foreach (var p in _pages.Values)
        {
            if (p is BrowserViewModel b) b.Detach();
            if (p is WatchListViewModel w) w.Detach();
            if (p is ShortlistViewModel sl) sl.Detach();
        }
        if (Session is { } s)
        {
            s.Changes.Changed -= UpdatePending;
            s.Watcher.Changed -= UpdateWatchBadge;
            s.Transfers.Changed -= UpdateWatchBadge;
            s.Shortlist.Changed -= UpdateShortlistBadge;
            s.Dispose();
        }
        Session = null;
        _watchNav = null;
        _shortlistNav = null;
        _similarNav = null;
        _relations = null;
        Settings.UseCurrencies([]);
        ClearHistory();
        ImageService.Instance.Disable();
        _liveMemory = null;
        CanUnlockReadOnly = false;
        SelectedNav = null;
        UpdatePending();
        ShowHome();
    }

    public void Dispose()
    {
        _watchTimer.Stop();
        Session?.Dispose();
    }
}
