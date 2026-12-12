using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FMOpenEditor.App.Services;
using FMOpenEditor.App.ViewModels;
using FMOpenEditor.App.Views;
using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.UiTests;

/// <summary>Drives the real window against the demo save. Screenshots land in docs/screenshots/demo when SCREENSHOTS=1.</summary>
public class MainWindowTests
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Shot(Window w, string name)
    {
        Pump();
        if (Environment.GetEnvironmentVariable("SCREENSHOTS") != "1") return;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "docs"))) dir = dir.Parent;
        var outDir = Path.Combine(dir!.FullName, "docs", "screenshots", "demo");
        Directory.CreateDirectory(outDir);
        w.CaptureRenderedFrame()?.Save(Path.Combine(outDir, name + ".png"));
    }

    [AvaloniaFact]
    public void Copy_and_paste_stats_are_small_icon_buttons_that_leave_the_name_room()
    {
        var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        vm.OpenDemoCommand.Execute(null);
        Pump();
        var browser = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        var grid = w.GetVisualDescendants().OfType<DataGrid>().Single();
        grid.SelectedIndex = 0;
        Pump();

        var editor = w.GetVisualDescendants().OfType<EntityEditorView>().Single();
        var copy = editor.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CopyStatsButton");
        var paste = editor.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PasteStatsButton");
        Assert.True(copy.IsVisible && copy.Bounds.Width <= 32);
        Assert.False(paste.IsEnabled);
        var title = editor.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("h1"));
        Assert.True(title.Bounds.Width >= 120, $"the name only got {title.Bounds.Width}px");

        browser.Editor!.CopyStatsCommand.Execute(null);
        Pump();
        Assert.True(paste.IsEnabled);

        var shot = Environment.GetEnvironmentVariable("EDITOR_SHOT");
        if (!string.IsNullOrEmpty(shot)) w.CaptureRenderedFrame()?.Save(shot);
    }

    [AvaloniaFact]
    public void Home_then_demo_then_edit_preset_and_save()
    {
        var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        Shot(w, "home");

        vm.OpenDemoCommand.Execute(null);
        Pump();
        var browser = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Equal(EntityKind.Player, browser.Kind);
        Assert.True(browser.Rows.Count > 1000);

        var grid = w.GetVisualDescendants().OfType<DataGrid>().Single();
        Assert.Equal(browser.Columns.Count, grid.Columns.Count);

        grid.SelectedIndex = 0;
        Pump();
        Assert.NotNull(browser.Editor);
        var first = browser.Rows[0];
        Assert.Equal(first.Entity, browser.Editor!.Entity);
        Assert.False(string.IsNullOrEmpty(first[PropertyCatalog.DisplayName]));
        Shot(w, "players");

        // Edit through the generated editor, as the user would.
        var finishing = browser.Editor.Groups.SelectMany(g => g.Editors).OfType<NumberEditorViewModel>()
            .Single(e => e.Def.Key == "Attr.Finishing");
        finishing.Value = 20;
        Assert.True(finishing.IsPending);
        Assert.Equal(1, vm.PendingCount);

        browser.ApplyPresetCommand.Execute(vm.Presets.Presets.Single(p => p.Name == "Make WonderKid"));
        Assert.True(vm.PendingCount > 1);
        browser.Editor.SelectedGroup = browser.Editor.Groups.Single(g => g.Name == "Technical");
        Shot(w, "player-editor");

        vm.SaveCommand.Execute(null);
        Pump();
        Assert.Equal(0, vm.PendingCount);
        Assert.Equal(20, vm.Session!.Database.Read(first.Entity, "Attr.Finishing"));

        // Advanced search: young high-potential players.
        browser.ShowFilters = true;
        Pump();
        browser.AddFilterCommand.Execute(null);
        Pump();
        browser.Filters[0].Op = OpOption.All.Single(o => o.Op == Core.Search.FilterOp.AtMost);
        browser.Filters[0].Value = "19";
        Pump();
        browser.SearchCommand.Execute(null);
        Pump();
        Assert.All(browser.Rows, r => Assert.True(int.Parse(r["Age"]) <= 19));
        Shot(w, "advanced-search");

        // Clubs page.
        vm.SelectedNav = vm.Nav.Single(n => n.Title == "Clubs");
        Pump();
        var clubs = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        var clubGrid = w.GetVisualDescendants().OfType<DataGrid>().Single();
        clubGrid.SelectedIndex = 0;
        Pump();
        clubs.Editor!.SelectedGroup = clubs.Editor.Groups.Single(g => g.Name == "Finances");
        Shot(w, "club-finances");

        w.Close();
    }

    [AvaloniaFact]
    public void Links_between_players_clubs_and_nations()
    {
        var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        vm.OpenDemoCommand.Execute(null);
        Pump();

        // Player → club, as a double-click on the club cell does.
        var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        var player = players.Rows.First(r => players.ReferenceAt(r, "Contract.Club") is not null);
        var club = players.ReferenceAt(player, "Contract.Club")!;
        players.OpenReference(player, "Contract.Club");
        Pump();
        var clubs = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Equal(EntityKind.Club, clubs.Kind);
        Assert.Equal(club, clubs.Editor!.Entity);
        Assert.True(vm.CanGoBack);
        var clubGrid = w.GetVisualDescendants().OfType<DataGrid>().Single();
        Assert.Equal(club, Assert.IsType<EntityRow>(clubGrid.SelectedItem).Entity);

        // The club's squad lists the player, and clicking the row opens them again.
        var squad = Assert.IsType<RelatedListViewModel>(clubs.Editor.Tabs.Single(t => t.Name == "Players"));
        clubs.Editor.SelectedGroup = squad;
        Shot(w, "club-squad");
        var row = squad.Items.Single(i => i.Entity == player.Entity);
        squad.OpenCommand.Execute(row);
        Pump();
        Assert.Same(players, vm.CurrentPage);
        Assert.Equal(player.Entity, players.Editor!.Entity);

        // Club → nation through the editor's reference field.
        vm.GoBackCommand.Execute(null);
        Pump();
        Assert.Same(clubs, vm.CurrentPage);
        Assert.Equal(club, clubs.Editor!.Entity);
        var nationField = clubs.Editor.Groups.SelectMany(g => g.Editors).OfType<ReferenceEditorViewModel>().Single(e => e.Def.Key == "Nation");
        nationField.OpenCommand.Execute(null);
        Pump();
        var nations = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Equal(EntityKind.Nation, nations.Kind);
        var nationClubs = Assert.IsType<RelatedListViewModel>(nations.Editor!.Tabs.Single(t => t.Name == "Clubs"));
        Assert.Contains(nationClubs.Items, i => i.Entity == club);

        w.Close();
    }

    [AvaloniaFact]
    public void Lists_open_best_first_and_history_steps_back_and_forward()
    {
        var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        vm.OpenDemoCommand.Execute(null);
        Pump();

        // Players arrive sorted by current ability, highest first, and the header says so.
        var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Equal("CurrentAbility", players.SortKey);
        var ca = players.Rows.Select(r => Convert.ToDouble(r.Raw("CurrentAbility"))).ToList();
        Assert.Equal(ca.OrderByDescending(x => x), ca);
        var grid = w.GetVisualDescendants().OfType<DataGrid>().Single();
        Assert.Equal("CA ↓", grid.Columns.Single(c => (string)c.Tag! == "CurrentAbility").Header);
        Assert.True(grid.Columns.Single(c => (string)c.Tag! == "Age").ActualWidth <= 50);

        // Opening a row, then another page, are both steps back.
        grid.SelectedIndex = 0;
        Pump();
        var top = players.Editor!.Entity;
        Assert.False(vm.CanGoBack); // the first pick replaces the empty page
        vm.SelectedNav = vm.Nav.Single(n => n.Title == "Clubs");
        Pump();
        var clubs = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Equal("Finance.Balance", clubs.SortKey);
        var balance = clubs.Rows.Select(r => Convert.ToDouble(r.Raw("Finance.Balance"))).ToList();
        Assert.Equal(balance.OrderByDescending(x => x), balance);
        Assert.True(vm.CanGoBack);

        // The mouse's back button returns to the player; forward goes to clubs again.
        w.MouseDown(new Avalonia.Point(700, 400), MouseButton.XButton1);
        w.MouseUp(new Avalonia.Point(700, 400), MouseButton.XButton1);
        Pump();
        Assert.Same(players, vm.CurrentPage);
        Assert.Equal(top, players.Editor!.Entity);
        Assert.True(vm.CanGoForward);
        w.MouseDown(new Avalonia.Point(700, 400), MouseButton.XButton2);
        w.MouseUp(new Avalonia.Point(700, 400), MouseButton.XButton2);
        Pump();
        Assert.Same(clubs, vm.CurrentPage);
        Assert.False(vm.CanGoForward);

        w.Close();
    }

    [AvaloniaFact]
    public void Settings_export_and_import_recipe_roundtrips_edits_across_sessions()
    {
        var tempRecipe = Path.Combine(Path.GetTempPath(), "fmoe-ui-recipe-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var vm1 = new MainWindowViewModel();
            Assert.False(vm1.Settings.CanUseRecipes);
            vm1.OpenDemoCommand.Execute(null);
            Pump();
            Assert.True(vm1.Settings.CanUseRecipes);

            var player = vm1.Session!.GetAll(EntityKind.Player)[0];
            var club = vm1.Session.GetAll(EntityKind.Club)[0];
            vm1.Session.Set(player, "Morale", 20);
            vm1.Session.Set(club, "TeamCohesion", 98);

            vm1.Settings.ExportRecipe(tempRecipe);
            Assert.True(File.Exists(tempRecipe));
            Assert.Null(vm1.Settings.RecipeStatus);

            vm1.DisconnectCommand.Execute(null);
            Assert.False(vm1.Settings.CanUseRecipes);

            using var vm2 = new MainWindowViewModel();
            vm2.OpenDemoCommand.Execute(null);
            Pump();
            vm2.Settings.ImportRecipe(tempRecipe);
            Assert.Equal(2, vm2.PendingCount);
            vm2.SaveCommand.Execute(null);

            var p2 = vm2.Session!.Database.Find(EntityKind.Player, player.Id)!;
            var c2 = vm2.Session.Database.Find(EntityKind.Club, club.Id)!;
            Assert.Equal(20, vm2.Session.Read(p2, "Morale"));
            Assert.Equal(98, vm2.Session.Read(c2, "TeamCohesion"));
        }
        finally
        {
            if (File.Exists(tempRecipe)) File.Delete(tempRecipe);
        }
    }

    [AvaloniaFact]
    public void Watch_list_navigates_to_entities_and_manages_scheduled_transfers()
    {
        using var vm = new MainWindowViewModel();
        vm.OpenDemoCommand.Execute(null);
        Pump();

        var session = vm.Session!;
        var player = session.GetAll(EntityKind.Player).First(p => session.TryRead(p, "Loan.Club") is null);
        var currentClubId = session.TryRead(player, "Contract.Club") as int?;
        var toClub = session.GetAll(EntityKind.Club).First(c => c.Id != currentClubId);

        session.Watcher.Watch(player, "Attr.Pace", WatchMode.Freeze);
        var futureDate = session.GameDate.AddDays(30);
        new SessionStateStore
        {
            Transfers =
            [
                new SavedTransferEntry
                {
                    PlayerId = player.Id,
                    ToClubId = toClub.Id,
                    FromClubId = currentClubId,
                    Date = futureDate,
                    Fee = 5_000_000,
                },
            ],
        }.RestoreInto(session);

        vm.SelectedNav = vm.Nav.Single(n => n.Title == "Watch list");
        Pump();
        var watch = Assert.IsType<WatchListViewModel>(vm.CurrentPage);
        Assert.False(watch.IsAllEmpty);
        var watchedItem = Assert.Single(watch.Items);
        var transferItem = Assert.Single(watch.Transfers);

        watch.OpenCommand.Execute(watchedItem);
        Pump();
        var playerBrowser = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Equal(player, playerBrowser.Editor!.Entity);

        vm.SelectedNav = vm.Nav.Single(n => n.Title == "Watch list");
        Pump();
        watch.OpenClubCommand.Execute(transferItem);
        Pump();
        var clubBrowser = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Equal(toClub, clubBrowser.Editor!.Entity);

        vm.SelectedNav = vm.Nav.Single(n => n.Title == "Watch list");
        Pump();
        watch.CancelTransferCommand.Execute(transferItem);
        Pump();
        Assert.Empty(watch.Transfers);
        Assert.Empty(session.Transfers.Scheduled);
    }

    [AvaloniaFact]
    public void Group1_ux_upgrades_pending_popover_scout_filters_editor_header_mass_edit_badge_and_compare()
    {
        using var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        vm.OpenDemoCommand.Execute(null);
        Pump();

        var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
        Assert.Contains(players.Columns, c => c.Key == "BestPosition");
        Assert.True(players.HasQuickFilters);

        // 1. Scout quick filters narrow results and toggle back cleanly.
        var wonderkids = players.QuickFilters.Single(f => f.Id == "wonderkids");
        players.ApplyQuickFilterCommand.Execute(wonderkids);
        Pump();
        Assert.Equal("wonderkids", players.ActiveQuickFilter);
        Assert.NotEmpty(players.Rows);
        Assert.All(players.Rows, r =>
        {
            Assert.True(Convert.ToInt32(r.Raw("Age")) <= 21);
            Assert.True(Convert.ToInt32(r.Raw("PotentialAbility")) >= 150);
        });
        players.ApplyQuickFilterCommand.Execute(wonderkids);
        Pump();
        Assert.Null(players.ActiveQuickFilter);

        // 2. EntityEditor header shows RCA badge, IdBadge, and watch toggles that update Sidebar Watch list badge.
        var p1 = players.Rows[0].Entity;
        var p2 = players.Rows[1].Entity;
        players.Open(p1);
        Pump();
        var editor = players.Editor!;
        Assert.Contains("CA ", editor.AbilityBadge);
        Assert.Contains("RCA ", editor.AbilityBadge);
        Assert.Equal($"ID {p1.Id}", editor.IdBadge);

        var watchNav = vm.Nav.Single(n => n.Title == "Watch list");
        Assert.Equal(0, watchNav.BadgeCount);
        editor.ToggleFreezeCommand.Execute(null);
        Pump();
        Assert.True(editor.IsFrozen);
        Assert.Equal(1, watchNav.BadgeCount);
        editor.ToggleFreezeCommand.Execute(null);
        Pump();
        Assert.False(editor.IsWatched);
        Assert.Equal(0, watchNav.BadgeCount);

        // 3. Pending Changes popover lists items, discards one item, and navigates to entity.
        vm.Session!.Set(p1, "Morale", 20);
        vm.Session.Set(p2, "CurrentAbility", 190);
        Pump();
        Assert.Equal(2, vm.PendingItems.Count);
        var p2Pending = vm.PendingItems.Single(i => i.Change.Entity == p2);
        vm.OpenPendingEntityCommand.Execute(p2Pending);
        Pump();
        Assert.Equal(p2, players.Editor!.Entity);
        var p1Pending = vm.PendingItems.Single(i => i.Change.Entity == p1);
        vm.DiscardPendingItemCommand.Execute(p1Pending);
        Pump();
        Assert.Single(vm.PendingItems);
        vm.DiscardCommand.Execute(null);
        Pump();

        // 4. Smart Mass Edit adapts options for Boolean properties.
        players.MassProperty = players.EditableProperties.Single(p => p.Key == "IsInjured");
        Assert.True(players.IsMassBool);
        Assert.False(players.IsMassText);
        Assert.Single(players.AvailableMassOps);
        players.SetSelection([players.Rows[0]]);
        players.MassChoiceIndex = 0; // Yes
        players.ApplyMassEditCommand.Execute(null);
        Assert.Equal(true, vm.Session.Read(players.Rows[0].Entity, "IsInjured"));
        vm.DiscardCommand.Execute(null);

        // 5. CompareViewModel computes Delta and filters DifferencesOnly.
        var cmp = new CompareViewModel(vm.Session, p1, p2);
        Assert.NotEmpty(cmp.Rows);
        Assert.Contains(cmp.Rows, r => !string.IsNullOrEmpty(r.Delta));
        cmp.DifferencesOnly = true;
        Assert.All(cmp.Rows, r => Assert.True(r.IsDifferent));
        Assert.Contains(cmp.Rows, r => r.IsFirstInCategory);

        w.Close();
    }

    [AvaloniaFact]
    public void Group2_csv_export_related_list_filter_and_column_chooser_work()
    {
        var tempCsv = Path.Combine(Path.GetTempPath(), "fmoe-ui-export-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            using var vm = new MainWindowViewModel();
            var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
            w.Show();
            vm.OpenDemoCommand.Execute(null);
            Pump();

            var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
            var grid = w.GetVisualDescendants().OfType<DataGrid>().Single();
            var defaultColCount = players.Columns.Count;
            Assert.Equal(defaultColCount, grid.Columns.Count);
            Assert.True(players.HasColumnChooser);

            // 1. Toggle an extra column on and reset back to defaults.
            var moraleCol = players.AvailableColumns.Single(c => c.Def.Key == "Morale");
            Assert.False(moraleCol.IsVisible);
            moraleCol.IsVisible = true;
            Pump();
            Assert.Equal(defaultColCount + 1, players.Columns.Count);
            Assert.Equal(defaultColCount + 1, grid.Columns.Count);

            // 2. Export CSV writes BOM header + visible rows including the toggled Morale column.
            var exported = players.ExportCsv(tempCsv);
            Assert.Equal(players.Rows.Count, exported);
            var lines = File.ReadAllLines(tempCsv, System.Text.Encoding.UTF8);
            Assert.Equal(exported + 1, lines.Length);
            Assert.Contains("Morale", lines[0]);

            players.ResetColumnsCommand.Execute(null);
            Pump();
            Assert.Equal(defaultColCount, players.Columns.Count);
            Assert.Equal(defaultColCount, grid.Columns.Count);

            // 3. RelatedList search filter narrows a club's Players tab.
            vm.SelectedNav = vm.Nav.Single(n => n.Title == "Clubs");
            Pump();
            var clubs = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
            clubs.Open(clubs.Rows[0].Entity);
            Pump();
            var squad = Assert.IsType<RelatedListViewModel>(clubs.Editor!.Tabs.Single(t => t.Name == "Players"));
            var totalSquad = squad.Items.Count;
            Assert.True(totalSquad > 1);
            var targetName = squad.Items[0].Name;
            squad.FilterText = targetName;
            Pump();
            Assert.NotEmpty(squad.Items);
            Assert.True(squad.Items.Count <= totalSquad);
            Assert.Contains(" of ", squad.Summary);

            // 4. Nations page has a single Continent column.
            vm.SelectedNav = vm.Nav.Single(n => n.Title == "Nations");
            Pump();
            var nations = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
            Assert.Single(nations.Columns, c => c.Header == "Continent");

            w.Close();
        }
        finally
        {
            if (File.Exists(tempCsv)) File.Delete(tempCsv);
        }
    }

    [AvaloniaFact]
    public void GroupA_searchable_reference_picker_settings_persistence_and_field_filter_work()
    {
        var tempSettings = Path.Combine(Path.GetTempPath(), "fmoe-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var vm = new MainWindowViewModel();
            var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
            w.Show();
            vm.OpenDemoCommand.Execute(null);
            Pump();

            var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
            players.Open(players.Rows[0].Entity);
            Pump();
            var editor = players.Editor!;

            // 1. Searchable Reference Picker searches without eagerly loading and commits chosen/cleared values.
            var nationField = editor.Groups.SelectMany(g => g.Editors).OfType<ReferenceEditorViewModel>()
                .Single(e => e.Def.Key == "Nation");
            Assert.False(string.IsNullOrWhiteSpace(nationField.DisplayName));
            nationField.PrepareSearch();
            Assert.NotEmpty(nationField.SearchResults);
            nationField.SearchText = "Eng";
            var england = Assert.Single(nationField.SearchResults, o => o.Name == "England");
            nationField.ChooseCommand.Execute(england);
            Assert.Equal("England", nationField.DisplayName);
            Assert.Equal(england.Id, vm.Session!.Read(editor.Entity, "Nation"));
            nationField.ClearSelectionCommand.Execute(null);
            Assert.Null(vm.Session.Read(editor.Entity, "Nation"));
            Assert.False(nationField.HasSelection);
            vm.DiscardCommand.Execute(null);

            // 2. AutoAbility toggle disables automatic CA adjustment when editing attributes, and AutoSave persists.
            Assert.True(vm.Settings.AutoAbility);
            Assert.True(vm.Session.AutoAbility);
            vm.Settings.AutoAbility = false;
            Assert.False(AppServices.Settings.AutoAbility);
            Assert.False(vm.Session.AutoAbility);
            var caBefore = vm.Session.Read(editor.Entity, "CurrentAbility");
            vm.Session.Set(editor.Entity, "Attr.Finishing", 20);
            vm.Session.Set(editor.Entity, "Attr.Pace", 20);
            Assert.Equal(caBefore, vm.Session.Read(editor.Entity, "CurrentAbility"));
            vm.DiscardCommand.Execute(null);

            vm.AutoSave = true;
            Assert.True(AppServices.Settings.AutoSave);
            vm.AutoSave = false;
            Assert.False(AppServices.Settings.AutoSave);

            // 3. VisibleColumns persists across new sessions and ResetColumns clears it.
            var moraleCol = players.AvailableColumns.Single(c => c.Def.Key == "Morale");
            moraleCol.IsVisible = true;
            Pump();
            Assert.Contains("Morale", AppServices.Settings.VisibleColumns["Player"]);

            using (var vm2 = new MainWindowViewModel())
            {
                vm2.OpenDemoCommand.Execute(null);
                Pump();
                var players2 = Assert.IsType<BrowserViewModel>(vm2.CurrentPage);
                Assert.Contains(players2.Columns, c => c.Key == "Morale");
                players2.ResetColumnsCommand.Execute(null);
                Assert.False(AppServices.Settings.VisibleColumns.ContainsKey("Player"));
            }

            // 4. Cross-tab field filter finds matching fields across categories and shares live editor instances.
            editor.FieldSearchText = "finishing";
            Pump();
            Assert.True(editor.IsFieldSearchActive);
            var match = Assert.Single(editor.FilteredEditors, e => e.Def.Key == "Attr.Finishing");
            var tabInstance = editor.Groups.Single(g => g.Name == "Technical").Editors.Single(e => e.Def.Key == "Attr.Finishing");
            Assert.Same(tabInstance, match);
            editor.ClearFieldSearchCommand.Execute(null);
            Pump();
            Assert.False(editor.IsFieldSearchActive);
            Assert.Empty(editor.FilteredEditors);

            // 5. AppSettings JSON round-trip preserves AutoAbility, AutoSave, and VisibleColumns.
            var saved = AppSettings.Load(tempSettings);
            saved.AutoAbility = false;
            saved.AutoSave = true;
            saved.VisibleColumns["Player"] = ["FullName", "Morale"];
            saved.Save();
            var reloaded = AppSettings.Load(tempSettings);
            Assert.False(reloaded.AutoAbility);
            Assert.True(reloaded.AutoSave);
            Assert.Equal(["FullName", "Morale"], reloaded.VisibleColumns["Player"]);

            w.Close();
        }
        finally
        {
            AppServices.Settings.AutoAbility = true;
            AppServices.Settings.AutoSave = false;
            AppServices.Settings.VisibleColumns.Clear();
            if (File.Exists(tempSettings)) File.Delete(tempSettings);
        }
    }

    [AvaloniaFact]
    public void GroupB_shortlist_custom_presets_saved_searches_and_similar_players_work()
    {
        FMOpenEditor.Core.Presets.Preset? createdPreset = null;
        BrowserViewModel? playersForCleanup = null;
        try
        {
            using var vm = new MainWindowViewModel();
            var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
            w.Show();
            vm.OpenDemoCommand.Execute(null);
            Pump();

            var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
            playersForCleanup = players;
            var shortlistNav = vm.Nav.Single(n => n.Title == "Shortlist");
            Assert.Equal(0, shortlistNav.BadgeCount);

            // 1. Shortlist toggle on EntityEditor, badge update, Shortlist page open & context menu add/remove.
            var firstPlayer = players.Rows[0].Entity;
            players.Open(firstPlayer);
            Pump();
            var editor = players.Editor!;
            Assert.False(editor.IsShortlisted);

            editor.ToggleShortlistCommand.Execute(null);
            Pump();
            Assert.True(editor.IsShortlisted);
            Assert.Equal("Shortlisted", editor.ShortlistLabel);
            Assert.Equal(1, shortlistNav.BadgeCount);

            vm.SelectedNav = shortlistNav;
            Pump();
            var shortlistVm = Assert.IsType<ShortlistViewModel>(vm.CurrentPage);
            Assert.Single(shortlistVm.Items);
            Assert.True(shortlistVm.HasItems);
            Assert.False(shortlistVm.IsEmpty);
            Assert.False(shortlistVm.CanCompareTopTwo);

            shortlistVm.OpenCommand.Execute(shortlistVm.Items[0]);
            Pump();
            Assert.Same(players, vm.CurrentPage);
            Assert.Equal(firstPlayer, players.Editor?.Entity);

            players.SetSelection([players.Rows[1]]);
            players.AddToShortlistCommand.Execute(null);
            Pump();
            Assert.Equal(2, shortlistNav.BadgeCount);
            Assert.True(shortlistVm.CanCompareTopTwo);

            players.RemoveFromShortlistCommand.Execute(null);
            Pump();
            Assert.Equal(1, shortlistNav.BadgeCount);

            shortlistVm.ClearCommand.Execute(null);
            Pump();
            Assert.Equal(0, shortlistNav.BadgeCount);
            Assert.True(shortlistVm.IsEmpty);

            // 2. Positional suitability badge & Find Similar Players.
            players.Open(firstPlayer);
            Pump();
            editor = players.Editor!;
            Assert.NotNull(editor.PositionRatingsText);
            Assert.StartsWith("Roles: ", editor.PositionRatingsText);
            Assert.False(string.IsNullOrWhiteSpace(editor.PositionRatingsTooltip));
            Assert.True(editor.CanFindSimilar);

            editor.FindSimilarCommand.Execute(null);
            Pump();
            var similarPage = Assert.IsType<BrowserViewModel>(vm.CurrentPage);
            Assert.StartsWith("Similar · ", similarPage.Title);
            Assert.Null(similarPage.SortKey);
            Assert.NotEmpty(similarPage.Rows);
            Assert.DoesNotContain(similarPage.Rows, r => r.Entity.Id == firstPlayer.Id);

            // 3. Saved custom searches in the Scout bar.
            vm.SelectedNav = vm.Nav.Single(n => n.Title == "Players");
            Pump();
            players.ClearFiltersCommand.Execute(null);
            players.AddFilterCommand.Execute(null);
            var filter = Assert.Single(players.Filters);
            filter.SelectedProperty = players.FilterProperties.Single(p => p.Key == "Age");
            filter.Op = OpOption.All.Single(o => o.Op == FMOpenEditor.Core.Search.FilterOp.AtMost);
            filter.Value = "22";
            players.NewSavedSearchName = "U22 Prospects";
            players.SaveCurrentSearchCommand.Execute(null);
            Pump();

            var savedSearch = Assert.Single(players.SavedSearches, s => s.Name == "U22 Prospects");
            Assert.Contains(AppServices.Settings.SavedSearches, s => s.Name == "U22 Prospects");

            players.ClearFiltersCommand.Execute(null);
            var fullCount = players.Rows.Count;
            players.ApplySavedSearchCommand.Execute(savedSearch);
            Pump();
            Assert.True(players.Rows.Count < fullCount);
            Assert.All(players.Rows, r => Assert.True(FMOpenEditor.Core.Model.Values.ToDouble(vm.Session!.Read(r.Entity, "Age")!) <= 22));

            players.DeleteSavedSearchCommand.Execute(savedSearch);
            Pump();
            Assert.DoesNotContain(players.SavedSearches, s => s.Name == "U22 Prospects");
            Assert.DoesNotContain(AppServices.Settings.SavedSearches, s => s.Name == "U22 Prospects");

            // 4. Custom presets saved from Mass Edit and deleted cleanly.
            var presetName = "UI Test Morale " + Guid.NewGuid().ToString("N")[..6];
            players.MassProperty = players.EditableProperties.Single(p => p.Key == "Morale");
            players.MassOp = PresetOpOption.All[0];
            players.MassValue = "20";
            players.NewPresetName = presetName;
            players.NewPresetQuick = false;
            players.SaveMassEditAsPresetCommand.Execute(null);
            Pump();

            createdPreset = Assert.Single(players.OtherPresets, p => p.Name == presetName);
            Assert.False(createdPreset.IsBuiltIn);
            Assert.NotNull(createdPreset.SourcePath);
            Assert.True(File.Exists(createdPreset.SourcePath));

            vm.Session!.Set(players.Rows[0].Entity, "Morale", 5);
            players.SetSelection([players.Rows[0]]);
            players.ApplyPresetCommand.Execute(createdPreset);
            Assert.Equal(20, vm.Session.Read(players.Rows[0].Entity, "Morale"));
            vm.DiscardCommand.Execute(null);

            players.DeleteUserPresetCommand.Execute(createdPreset);
            Pump();
            Assert.DoesNotContain(players.OtherPresets, p => p.Name == presetName);
            Assert.False(File.Exists(createdPreset.SourcePath));
            createdPreset = null;

            w.Close();
        }
        finally
        {
            if (createdPreset is not null)
            {
                playersForCleanup?.DeleteUserPresetCommand.Execute(createdPreset);
                if (!string.IsNullOrWhiteSpace(createdPreset.SourcePath) && File.Exists(createdPreset.SourcePath))
                    File.Delete(createdPreset.SourcePath);
            }
            AppServices.Settings.SavedSearches.Clear();
        }
    }

    [AvaloniaFact]
    public void GroupC_terminate_loan_on_loan_scout_and_transfer_workflow_work()
    {
        using var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        vm.OpenDemoCommand.Execute(null);
        Pump();

        var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);

        // 1. "On loan" scout quick filter returns all 12 demo loaned players.
        var onLoanFilter = players.QuickFilters.Single(f => f.Id == "on-loan");
        players.ApplyQuickFilterCommand.Execute(onLoanFilter);
        Pump();
        Assert.Equal(12, players.Rows.Count);
        Assert.All(players.Rows, r => Assert.NotNull(vm.Session!.TryRead(r.Entity, "Loan.Club")));

        // 2. EntityEditor shows LoanBadge, TerminateLoan button, and loan contract fields.
        var firstLoaned = players.Rows[0].Entity;
        var secondLoaned = players.Rows[1].Entity;
        players.Open(firstLoaned);
        Pump();
        var editor = players.Editor!;
        Assert.True(editor.IsOnLoan);
        Assert.True(editor.CanTerminateLoan);
        Assert.NotNull(editor.LoanBadge);
        Assert.StartsWith("On loan at ", editor.LoanBadge);
        var contractGroup = editor.Groups.Single(g => g.Name == "Contract");
        Assert.Contains(contractGroup.Definitions, d => d.Key == "Loan.Club");
        Assert.Contains(contractGroup.Definitions, d => d.Key == "Loan.Expiry");

        // 3. TransferWindow shows loan banner, blocks transfer while loaned, and TerminateLoan unblocks immediately.
        var transferVm = new TransferViewModel(vm.Session!, firstLoaned, _ => { });
        Assert.True(transferVm.HasActiveLoan);
        Assert.True(transferVm.CanTerminateLoan);
        var parentClubId = (int)vm.Session!.Read(firstLoaned, "Contract.Club")!;
        var destClub = vm.Session.GetAll(EntityKind.Club).First(c => c.Id != parentClubId);
        transferVm.ChooseCommand.Execute(new ClubOption(destClub, vm.Session.NameOf(EntityKind.Club, destClub.Id), "", false));
        Assert.True(transferVm.HasProblem);
        Assert.False(transferVm.ConfirmCommand.CanExecute(null));

        transferVm.TerminateLoanCommand.Execute(null);
        Assert.False(transferVm.HasActiveLoan);
        Assert.False(transferVm.HasProblem);
        Assert.True(transferVm.ConfirmCommand.CanExecute(null));
        transferVm.ConfirmCommand.Execute(null);
        Assert.Null(vm.Session.TryRead(firstLoaned, "Loan.Club"));
        Assert.Equal(destClub.Id, vm.Session.Read(firstLoaned, "Contract.Club"));

        // 4. Context menu TerminateLoan in BrowserViewModel terminates loan on second player, saves, and undoes.
        players.SetSelection([players.Rows.Single(r => r.Entity == secondLoaned)]);
        players.TerminateLoanCommand.Execute(null);
        Pump();
        Assert.Null(vm.Session.TryRead(secondLoaned, "Loan.Club"));
        Assert.False(players.Editor!.IsOnLoan);

        vm.SaveCommand.Execute(null);
        Assert.Null(vm.Session.Database.Read(secondLoaned, "Loan.Club"));
        vm.UndoCommand.Execute(null);
        Assert.NotNull(vm.Session.Database.Read(secondLoaned, "Loan.Club"));

        w.Close();
    }

    private sealed class NativeCapableDemoDb(DemoDatabase inner) : IGameDatabase
    {
        public int NativeTransferCalls { get; private set; }
        public long LastFee { get; private set; }
        public string DisplayName => inner.DisplayName;
        public bool IsLive => true;
        public DateOnly GameDate => inner.GameDate;
        public IReadOnlyList<Entity> GetAll(EntityKind kind) => inner.GetAll(kind);
        public Entity? Find(EntityKind kind, int id) => inner.Find(kind, id);
        public bool Supports(EntityKind kind, string key) => inner.Supports(kind, key);
        public object? Read(Entity entity, string key) => inner.Read(entity, key);
        public void Write(Entity entity, string key, object? value) => inner.Write(entity, key, value);
        public bool CanExecuteNativeTransfer => true;
        public string? NativeTransferProblem(Entity player, Entity toClub, long fee) => fee < 0 ? "Negative fee" : null;
        public void ExecuteNativeTransfer(Entity player, Entity toClub, long fee)
        {
            NativeTransferCalls++;
            LastFee = fee;
            inner.Write(player, "Contract.Club", toClub.Id);
        }
        public void Refresh() => inner.Refresh();
        public void Dispose() => inner.Dispose();
    }

    [AvaloniaFact]
    public void Native_engine_transfer_toggle_works_in_TransferWindow()
    {
        // 1. On DemoDatabase, native engine transfer option is hidden and disabled.
        using (var demoSession = new FMOpenEditor.Core.Editing.EditorSession(new DemoDatabase()))
        {
            var p = demoSession.GetAll(EntityKind.Player)[0];
            var demoVm = new TransferViewModel(demoSession, p, _ => { });
            Assert.False(demoVm.CanUseInGameEngine);
            Assert.False(demoVm.ShowNativeEngineOption);
            Assert.False(demoVm.UseInGameEngine);
            Assert.True(demoVm.ShowMoveMoneyOption);
        }

        // 2. On a live game with native transfer support, option defaults ON, toggles cleanly, and executes in-game.
        using var nativeDb = new NativeCapableDemoDb(new DemoDatabase());
        using var session = new EditorSession(nativeDb);
        var player = session.GetAll(EntityKind.Player).First(p => session.TryRead(p, "Loan.Club") is null && session.TryRead(p, "Contract.Club") is int);
        var fromId = (int)session.Read(player, "Contract.Club")!;
        var dest = session.GetAll(EntityKind.Club).First(c => c.Id != fromId);

        string? statusMsg = null;
        var vm = new TransferViewModel(session, player, s => statusMsg = s);
        var tw = new TransferWindow { DataContext = vm };
        tw.Show();
        Pump();

        var nativeToggle = tw.FindControl<CheckBox>("UseInGameEngineBox");
        Assert.NotNull(nativeToggle);
        Assert.True(nativeToggle!.IsChecked);
        Assert.True(vm.CanUseInGameEngine);
        Assert.True(vm.ShowNativeEngineOption);
        Assert.True(vm.UseInGameEngine);
        Assert.False(vm.ShowMoveMoneyOption);
        Assert.False(vm.ShowSilentCareerNote);

        vm.ChooseCommand.Execute(new ClubOption(dest, session.NameOf(EntityKind.Club, dest.Id), "", false));
        vm.Fee = (decimal)Money.ToDisplay(15_000_000);
        Pump();
        Assert.Contains("official in-game deal with news", vm.Summary);

        // Switching to silent mode re-enables MoveMoney and shows the silent Career note.
        vm.UseInGameEngine = false;
        Pump();
        Assert.False(nativeToggle.IsChecked);
        Assert.True(vm.ShowMoveMoneyOption);
        Assert.True(vm.ShowSilentCareerNote);
        Assert.DoesNotContain("official in-game deal with news", vm.Summary);

        // Switching back ON executes via the engine and reports Done Deal news creation.
        vm.UseInGameEngine = true;
        var newExpiry = session.GameDate.AddYears(4);
        vm.ContractExpiry = newExpiry.ToDateTime(TimeOnly.MinValue);
        vm.ConfirmCommand.Execute(null);
        Pump();
        tw.Close();

        Assert.Equal(1, nativeDb.NativeTransferCalls);
        Assert.Equal(dest.Id, nativeDb.Read(player, "Contract.Club"));
        Assert.Equal(newExpiry, nativeDb.Read(player, "Contract.Expiry"));
        Assert.NotNull(statusMsg);
        Assert.Contains("Done Deal news", statusMsg);
    }

    [AvaloniaFact]
    public void Groups_1_to_4_status_badges_loan_tabs_traits_radar_and_update_checker_work()
    {
        // 1. UpdateChecker version comparison (pure logic, no network).
        Assert.True(UpdateChecker.IsNewerVersion("v1.6.0", "v1.7.0"));
        Assert.True(UpdateChecker.IsNewerVersion("1.6.0", "2.0.0"));
        Assert.False(UpdateChecker.IsNewerVersion("v1.7.0", "v1.7.0"));
        Assert.False(UpdateChecker.IsNewerVersion("v1.7.0", "v1.6.9"));

        using var vm = new MainWindowViewModel();
        var w = new MainWindow { DataContext = vm, Width = 1440, Height = 880 };
        w.Show();
        vm.OpenDemoCommand.Execute(null);
        Pump();

        var session = vm.Session!;
        var players = Assert.IsType<BrowserViewModel>(vm.CurrentPage);

        // 2. Group 1: Injured/unhappy player shows badges and HealInjury / ClearUnhappiness clears them.
        var injured = session.GetAll(EntityKind.Player).First(p => session.TryRead(p, "IsInjured") is true);
        session.Set(injured, "Contract.UnhappinessReasons", 2);
        players.Open(injured);
        Pump();
        var pEditor = players.Editor!;
        Assert.True(pEditor.IsInjuredStatus);
        Assert.True(pEditor.CanHealInjury);
        Assert.True(pEditor.HasUnhappinessStatus);
        Assert.True(pEditor.CanClearUnhappiness);

        pEditor.HealInjuryCommand.Execute(null);
        pEditor.ClearUnhappinessCommand.Execute(null);
        Pump();
        Assert.False(pEditor.IsInjuredStatus);
        Assert.False(pEditor.HasUnhappinessStatus);

        // 3. Group 3: Traits tab toggles conflicting traits cleanly & Home-grown quick button works.
        Assert.NotNull(pEditor.TraitsTab);
        Assert.Contains(pEditor.Tabs, t => t.Name == "Traits");
        var traitsTab = pEditor.TraitsTab!;
        traitsTab.ClearAllCommand.Execute(null);
        Assert.Equal(0, traitsTab.ActiveCount);
        var runLeft = traitsTab.VisibleGroups.SelectMany(g => g.Items).Single(i => i.Trait.Bit == 0);
        var runRight = traitsTab.VisibleGroups.SelectMany(g => g.Items).Single(i => i.Trait.Bit == 1);
        runLeft.IsChecked = true;
        Assert.Equal(1, traitsTab.ActiveCount);
        runRight.IsChecked = true;
        Assert.False(runLeft.IsChecked); // auto-cleared conflicting trait
        Assert.True(runRight.IsChecked);
        Assert.Equal(1, traitsTab.ActiveCount);

        var notHomeGrown = session.GetAll(EntityKind.Player)
            .First(p => session.TryRead(p, "Contract.Club") is int cid && session.TryRead(p, "TrainedAtClub") as int? != cid);
        players.Open(notHomeGrown);
        Pump();
        Assert.True(players.Editor!.CanSetTrainedAtCurrentClub);
        players.Editor.SetTrainedAtCurrentClubCommand.Execute(null);
        Pump();
        Assert.False(players.Editor.CanSetTrainedAtCurrentClub);
        Assert.True(players.Editor.HasHomeGrownSummary);

        // 4. Group 4: Player Profile Radar and CompareWindow dual-radar render cleanly.
        var profileGroup = players.Editor.Groups.Single(g => g.Name == "Profile");
        Assert.True(profileGroup.HasRadar);
        Assert.Equal(8, profileGroup.RadarAxes!.Count);

        var pA = session.GetAll(EntityKind.Player)[0];
        var pB = session.GetAll(EntityKind.Player)[1];
        var cmpVm = new CompareViewModel(session, pA, pB);
        Assert.True(cmpVm.HasRadar);
        var cmpWin = new CompareWindow { DataContext = cmpVm };
        cmpWin.Show();
        Pump();
        var radarCtrl = cmpWin.FindControl<FMOpenEditor.App.Controls.RadarChartControl>("CompareRadar");
        Assert.NotNull(radarCtrl);
        cmpWin.Close();

        // 5. Group 2: Club Loaned In / Out on Loan tabs, Staff move, and Send on Loan in TransferWindow.
        var loanedPlayer = session.GetAll(EntityKind.Player).First(p => session.TryRead(p, "Loan.Club") is int);
        var loanClubId = (int)session.Read(loanedPlayer, "Loan.Club")!;
        var parentClubId = (int)session.Read(loanedPlayer, "Contract.Club")!;
        var relIndex = new RelationIndex(session);
        var loanClubEditor = new EntityEditorViewModel(session, session.Database.Find(EntityKind.Club, loanClubId)!, relIndex, _ => { });
        var loanedInTab = Assert.IsType<RelatedListViewModel>(loanClubEditor.Tabs.Single(t => t.Name == "Loaned In"));
        Assert.Contains(loanedInTab.Items, i => i.Entity.Id == loanedPlayer.Id);
        Assert.True(loanClubEditor.CanHealSquad);

        var parentClubEditor = new EntityEditorViewModel(session, session.Database.Find(EntityKind.Club, parentClubId)!, relIndex, _ => { });
        var outOnLoanTab = Assert.IsType<RelatedListViewModel>(parentClubEditor.Tabs.Single(t => t.Name == "Out on Loan"));
        Assert.Contains(outOnLoanTab.Items, i => i.Entity.Id == loanedPlayer.Id);

        // Send on Loan in TransferWindow
        var candidate = session.GetAll(EntityKind.Player).First(p => session.TryRead(p, "Contract.Club") is int && session.TryRead(p, "Loan.Club") is null);
        var candParentId = (int)session.Read(candidate, "Contract.Club")!;
        var loanDest = session.GetAll(EntityKind.Club).First(c => c.Id != candParentId);
        var tvm = new TransferViewModel(session, candidate, _ => { });
        var tw = new TransferWindow { DataContext = tvm };
        tw.Show();
        Pump();
        Assert.True(tvm.CanCreateLoan);
        tvm.IsLoanDeal = true;
        tvm.ChooseCommand.Execute(new ClubOption(loanDest, session.NameOf(EntityKind.Club, loanDest.Id), "", false));
        Pump();
        Assert.Equal("Send on loan", tvm.ConfirmButtonText);
        Assert.Contains("on loan", tvm.Summary);
        tvm.ConfirmCommand.Execute(null);
        Pump();
        tw.Close();
        Assert.Equal(loanDest.Id, session.TryRead(candidate, "Loan.Club"));

        w.Close();
    }

    [AvaloniaFact]
    public void CompareWindow_position_selector_highlights_key_attributes_and_filters()
    {
        using var demo = new DemoDatabase();
        using var session = new EditorSession(demo);
        var pA = session.GetAll(EntityKind.Player)[0];
        var pB = session.GetAll(EntityKind.Player)[1];

        var cmpVm = new CompareViewModel(session, pA, pB);
        var cmpWin = new CompareWindow { DataContext = cmpVm };
        cmpWin.Show();
        Pump();

        Assert.True(cmpVm.IsPlayerComparison);
        Assert.Equal("All", cmpVm.SelectedPosition);
        Assert.False(cmpVm.HasSelectedPosition);
        Assert.All(cmpVm.Rows, r => Assert.False(r.IsKeyAttribute));
        var totalRows = cmpVm.Rows.Count;

        var posBox = cmpWin.FindControl<ComboBox>("ComparePositionBox");
        var keyOnlyBox = cmpWin.FindControl<CheckBox>("KeyAttributesOnlyBox");
        Assert.NotNull(posBox);
        Assert.NotNull(keyOnlyBox);

        cmpVm.SelectedPosition = "ST";
        Pump();
        Assert.True(cmpVm.HasSelectedPosition);
        Assert.Contains("ST key", cmpVm.SummaryText);
        var keyRows = cmpVm.Rows.Where(r => r.IsKeyAttribute).ToList();
        Assert.NotEmpty(keyRows);
        Assert.Contains(keyRows, r => r.Label == "Finishing");

        cmpVm.KeyAttributesOnly = true;
        Pump();
        Assert.Equal(keyRows.Count, cmpVm.Rows.Count);
        Assert.All(cmpVm.Rows, r => Assert.True(r.IsKeyAttribute));
        Assert.Contains("key attributes for ST", cmpVm.SummaryText);

        cmpVm.SelectedPosition = "All";
        Pump();
        Assert.False(cmpVm.HasSelectedPosition);
        Assert.False(cmpVm.KeyAttributesOnly);
        Assert.Equal(totalRows, cmpVm.Rows.Count);

        cmpWin.Close();
    }
}
