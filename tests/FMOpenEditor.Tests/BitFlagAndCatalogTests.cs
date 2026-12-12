using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Diagnostics;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Presets;

namespace FMOpenEditor.Tests;

public class BitFlagAndCatalogTests
{
    private const nint Module = 0x10000;
    private const nint Heap = 0x20000;

    [Fact]
    public void A_masked_bool_reads_and_writes_only_its_own_bit()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x1000);
        nint nation = Heap + 0x100;
        m.I64(Module + 0x800, Heap);     // Nations global -> table object
        m.I64(Heap, Heap + 0x80);        // pointer array
        m.I32(Heap + 8, 1);              // count
        m.I64(Heap + 0x80, nation);
        m.I32(nation, 7);
        m.Bytes(nation + 0x10, 0b1010_0101);

        var def = new GameDefinition
        {
            Roots = { ["Nations"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Nation"] = new CollectionDef { Root = "Nations", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Nation"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0x0", Type = FieldType.I32 },
                    ["Rules.EuFreeMovement"] = new FieldDef { Offset = "0x10", Type = FieldType.Bool, Mask = "0x10" },
                    ["Rules.WorkPermitsForNonEu"] = new FieldDef { Offset = "0x10", Type = FieldType.Bool, Mask = "0x04" },
                },
            },
        };
        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        var e = Assert.Single(db.GetAll(EntityKind.Nation));

        Assert.Equal(false, db.Read(e, "Rules.EuFreeMovement"));
        Assert.Equal(true, db.Read(e, "Rules.WorkPermitsForNonEu"));

        db.Write(e, "Rules.EuFreeMovement", true);
        db.Write(e, "Rules.WorkPermitsForNonEu", false);

        // Bits 0x10 and 0x04 flipped; the other six are untouched.
        var after = new byte[1];
        Assert.True(m.Read(nation + 0x10, after));
        Assert.Equal(0b1011_0001, after[0]);
    }

    [Fact]
    public void A_choice_with_stored_values_maps_between_the_list_and_the_game_numbers()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x1000);
        nint nation = Heap + 0x100;
        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 1);
        m.I64(Heap + 0x80, nation);
        m.I32(nation, 7);
        m.Bytes(nation + 0x10, 16);   // the game stores 16 for the third choice

        var def = new GameDefinition
        {
            Roots = { ["Nations"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Nation"] = new CollectionDef { Root = "Nations", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Nation"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0x0", Type = FieldType.I32 },
                    ["Continent"] = new FieldDef { Offset = "0x10", Type = FieldType.U8, Values = [0, 4, 16, 20] },
                },
            },
        };
        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        var e = Assert.Single(db.GetAll(EntityKind.Nation));

        Assert.Equal(2, db.Read(e, "Continent"));

        db.Write(e, "Continent", 3);
        var after = new byte[1];
        Assert.True(m.Read(nation + 0x10, after));
        Assert.Equal(20, after[0]);

        // A number the list does not know reads as empty instead of as a wrong choice.
        m.Bytes(nation + 0x10, 9);
        Assert.Null(db.Read(e, "Continent"));
    }

    [Fact]
    public void Every_kind_has_a_name_and_generated_properties_are_typed()
    {
        foreach (var kind in Enum.GetValues<EntityKind>())
        {
            Assert.NotNull(PropertyCatalog.Find(kind, PropertyCatalog.DisplayName));
            Assert.Equal(PropertyCatalog.For(kind).Count, PropertyCatalog.For(kind).Select(p => p.Key).Distinct().Count());
        }

        var capacity = PropertyCatalog.Get(EntityKind.Stadium, "Capacity");
        Assert.Equal(ValueKind.Integer, capacity.Kind);

        var city = PropertyCatalog.Get(EntityKind.Stadium, "City");
        Assert.Equal(ValueKind.Reference, city.Kind);
        Assert.Equal(EntityKind.City, city.RefKind);

        // A team has no name of its own; it points at its club.
        Assert.Equal(EntityKind.Club, PropertyCatalog.Get(EntityKind.Team, "Club").RefKind);
    }

    [Fact]
    public void Team_cohesion_and_tactical_familiarity_read_and_write_for_players_and_clubs()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x10000);
        nint club = Heap + 0x1000;
        nint teamVec = Heap + 0x1100;
        nint team = Heap + 0x1200;
        nint squadBuf = Heap + 0x1300;

        // Two players: person base sits at +0x288 from actual_player start.
        nint actual1 = Heap + 0x2000, person1 = actual1 + 0x288;
        nint actual2 = Heap + 0x3000, person2 = actual2 + 0x288;

        // Roots: People table (2 players) and Clubs table (1 club).
        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 2);
        m.I64(Heap + 0x80, person1);
        m.I64(Heap + 0x88, person2);

        m.I64(Module + 0x810, Heap + 0x40);
        m.I64(Heap + 0x40, Heap + 0xA0);
        m.I32(Heap + 0x48, 1);
        m.I64(Heap + 0xA0, club);

        // Club: row index = 42 at +0x8, unique ID = 9001 at +0xC, teams vector at +0x18 -> team.
        m.I32(club + 0x8, 42);
        m.I32(club + 0xC, 9001);
        m.I64(club + 0x18, teamVec);
        m.I64(club + 0x20, teamVec + 8);
        m.I64(teamVec, team);

        // Team: squad vector at +0x38..+0x40 holding actual_player pointers (person - 0x288).
        m.I64(team + 0x30, club);
        m.I64(team + 0x38, squadBuf);
        m.I64(team + 0x40, squadBuf + 16);
        m.I64(squadBuf, actual1);
        m.I64(squadBuf + 8, actual2);

        // Player 1 & Player 2 IDs and contracts pointing at team -> club.
        m.I32(person1 + 0xC, 101);
        m.I32(person2 + 0xC, 102);
        nint contract1 = Heap + 0x4000, contract2 = Heap + 0x4100;
        m.I64(person1 + 0xA8, contract1);
        m.I64(contract1 + 0x10, team);
        m.I64(person2 + 0xA8, contract2);
        m.I64(contract2 + 0x10, team);

        // Team cohesion relation holders at [person + 0x78] -> vector at +0x18..+0x20 of 8-byte entries.
        nint rel1 = Heap + 0x5000, relEntries1 = Heap + 0x5100;
        m.I64(person1 + 0x78, rel1);
        m.I64(rel1 + 0x18, relEntries1);
        m.I64(rel1 + 0x20, relEntries1 + 16);
        // Entry 0: an old club (row index 7, type 1, cohesion 30, kind 0).
        m.I32(relEntries1, 7);
        m.Bytes(relEntries1 + 4, 1, 30, 0, 0);
        // Entry 1: current club (row index 42, type 1, cohesion 60, kind 0).
        m.I32(relEntries1 + 8, 42);
        m.Bytes(relEntries1 + 12, 1, 60, 0, 0);

        nint rel2 = Heap + 0x5200, relEntries2 = Heap + 0x5300;
        m.I64(person2 + 0x78, rel2);
        m.I64(rel2 + 0x18, relEntries2);
        m.I64(rel2 + 0x20, relEntries2 + 8);
        m.I32(relEntries2, 42);
        m.Bytes(relEntries2 + 4, 1, 80, 0, 0);

        // Tactical familiarity structs at [person - 0x188] (0xE0 bytes each).
        nint tact1 = Heap + 0x6000, tactSlots1 = Heap + 0x6200, tactForm1 = Heap + 0x6300;
        m.I64(person1 - 0x188, tact1);
        m.I64(tact1 + 0x00, tactSlots1);
        m.I64(tact1 + 0x08, tactSlots1 + 8);
        // Pack key 5 in bits 14..19 and familiarity 5000 (50%) in bits 0..13; key 9 and familiarity 7000 (70%).
        m.I32(tactSlots1, (5 << 14) | 5000);
        m.I32(tactSlots1 + 4, (9 << 14) | 7000);
        m.I64(tact1 + 0xC0, tactForm1);
        m.I64(tact1 + 0xC8, tactForm1 + 16);
        m.I16(tactForm1 + 0x0E, 6000); // 60%

        nint tact2 = Heap + 0x6400, tactSlots2 = Heap + 0x6600;
        m.I64(person2 - 0x188, tact2);
        m.I64(tact2 + 0x20, tactSlots2);
        m.I64(tact2 + 0x28, tactSlots2 + 4);
        m.I32(tactSlots2, (3 << 14) | 8000); // 80%

        var def = new GameDefinition
        {
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Clubs"] = new RootDef { ModuleOffset = "0x810", Deref = ["0x0"] },
            },
            Collections =
            {
                ["Player"] = new CollectionDef
                {
                    Root = "People",
                    Layout = CollectionLayout.PointerArray,
                    CountOffset = "0x8",
                    Classes = [new RttiSourceDef { Class = "db::ACTUAL_PLAYER", VtableOffset = "0x288" }],
                },
                ["Club"] = new CollectionDef { Root = "Clubs", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
            },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Contract.Club"] = new FieldDef { Offset = "0x30", Path = ["0xA8", "0x10"], Type = FieldType.EntityPtr },
                    ["TeamCohesion"] = new FieldDef { Offset = "0x18", Path = ["0x78"], Type = FieldType.TeamCohesion, Scale = 1 },
                    ["TacticalFamiliarity"] = new FieldDef { Offset = "0x0", Path = ["-0x188"], Type = FieldType.TacticalFamiliarity, Scale = 100 },
                },
                ["Club"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["TeamCohesion"] = new FieldDef { Offset = "0x38", Path = ["0x18", "0x0"], Type = FieldType.TeamCohesion, Scale = 1 },
                    ["TacticalFamiliarity"] = new FieldDef { Offset = "0x38", Path = ["0x18", "0x0"], Type = FieldType.TacticalFamiliarity, Scale = 100 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        var p1 = db.Find(EntityKind.Player, 101)!;
        var p2 = db.Find(EntityKind.Player, 102)!;
        var c = db.Find(EntityKind.Club, 9001)!;

        // Player 1 reads current club entry (60, not old club 30); Player 2 reads 80; Club averages to 70.
        Assert.Equal(60, db.Read(p1, "TeamCohesion"));
        Assert.Equal(80, db.Read(p2, "TeamCohesion"));
        Assert.Equal(70, db.Read(c, "TeamCohesion"));

        // Player 1 tactical familiarity averages (5000 + 7000 + 6000) / 3 / 100 = 60; Player 2 = 80; Club = 70.
        Assert.Equal(60, db.Read(p1, "TacticalFamiliarity"));
        Assert.Equal(80, db.Read(p2, "TacticalFamiliarity"));
        Assert.Equal(70, db.Read(c, "TacticalFamiliarity"));

        // Writing Club.TeamCohesion and Club.TacticalFamiliarity updates every player in the squad.
        db.Write(c, "TeamCohesion", 100);
        Assert.Equal(100, db.Read(p1, "TeamCohesion"));
        Assert.Equal(100, db.Read(p2, "TeamCohesion"));
        Assert.Equal(100, db.Read(c, "TeamCohesion"));
        Assert.Equal(30, m.ReadByte(relEntries1 + 5)); // old club entry untouched

        db.Write(c, "TacticalFamiliarity", 100);
        Assert.Equal(100, db.Read(p1, "TacticalFamiliarity"));
        Assert.Equal(100, db.Read(p2, "TacticalFamiliarity"));
        Assert.Equal(100, db.Read(c, "TacticalFamiliarity"));
        // Instruction keys in bits 14..19 are preserved while lower 14 bits become 10000 (0x2710).
        Assert.Equal((uint)((5 << 14) | 10000), m.ReadUInt32(tactSlots1));
        Assert.Equal((uint)((9 << 14) | 10000), m.ReadUInt32(tactSlots1 + 4));
        Assert.Equal(10000, m.ReadUInt16(tactForm1 + 0x0E));
        Assert.Equal(1, m.ReadByte(tact1 + 0xDC));
    }

    [Fact]
    public void Identity_guard_blocks_writes_to_freed_entity_and_watcher_drops_it()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x2000);
        nint player = Heap + 0x200;
        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 1);
        m.I64(Heap + 0x80, player);

        // Vtable at +0x0, Id at +0xC, Pace at +0x20.
        nint vtable = Module + 0x400;
        m.I64(player, vtable);
        m.I32(player + 0xC, 777);
        m.Bytes(player + 0x20, 75); // 15 * 5

        var def = new GameDefinition
        {
            Roots = { ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Attr.Pace"] = new FieldDef { Offset = "0x20", Type = FieldType.U8, Scale = 5 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        using var session = new EditorSession(db);
        var p = Assert.Single(db.GetAll(EntityKind.Player));

        session.Watcher.Watch(p, "Attr.Pace", WatchMode.Freeze);
        Assert.True(session.Watcher.IsWatched(p));

        // The game changes Pace while the object is still alive: Watcher restores it to 15.
        m.Bytes(player + 0x20, 50);
        Assert.Equal(1, session.Watcher.Tick());
        Assert.Equal(75, m.ReadByte(player + 0x20));

        // Now the game frees the player and reuses the memory for another object (Id changes to 999).
        m.I32(player + 0xC, 999);
        m.Bytes(player + 0x20, 40);

        Assert.Throws<StaleEntityException>(() => db.Write(p, "Attr.Pace", 20));
        Assert.Equal(40, m.ReadByte(player + 0x20)); // untouched

        // Watcher detects the stale entity and unwatches it automatically instead of overwriting the new object.
        Assert.Equal(0, session.Watcher.Tick());
        Assert.False(session.Watcher.IsWatched(p));
        Assert.Equal(40, m.ReadByte(player + 0x20));

        // Even if the ID happened to match, a corrupted vtable at +0x0 is caught too.
        m.I32(player + 0xC, 777);
        m.I64(player, Module + 0x555);
        Assert.Throws<StaleEntityException>(() => db.Write(p, "Attr.Pace", 20));
    }

    [Fact]
    public void Version_matching_sorts_numerically_and_sanity_check_enforces_read_only_on_bad_data()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fmoe-defs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            new GameDefinition { Game = "FM27", Version = "27.9.0", ModuleVersions = ["27.9.0+100"] }
                .Save(Path.Combine(dir, "fm27-27.9.0.json"));
            new GameDefinition { Game = "FM27", Version = "27.10.0", ModuleVersions = ["27.10.0+200"] }
                .Save(Path.Combine(dir, "fm27-27.10.0.json"));

            var lib = DefinitionLibrary.LoadFolder(dir);
            var matched = lib.Match("27.11.0+300")!;
            Assert.Equal("27.10.0", matched.Version);
            Assert.False(DefinitionLibrary.IsExactMatch(matched, "27.11.0+300"));
            Assert.True(DefinitionLibrary.IsExactMatch(matched, "27.10.0+200"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        // Sanity check: valid players stay writable; corrupt CA/PA switches to read-only.
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x2000);
        nint p1 = Heap + 0x200, p2 = Heap + 0x300;
        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 2);
        m.I64(Heap + 0x80, p1);
        m.I64(Heap + 0x88, p2);

        m.I32(p1 + 0xC, 1); m.I16(p1 + 0x10, 140); m.I16(p1 + 0x12, 165);
        m.I32(p2 + 0xC, 2); m.I16(p2 + 0x10, 120); m.I16(p2 + 0x12, 150);

        var def = new GameDefinition
        {
            Roots = { ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["CurrentAbility"] = new FieldDef { Offset = "0x10", Type = FieldType.I16 },
                    ["PotentialAbility"] = new FieldDef { Offset = "0x12", Type = FieldType.I16 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        Assert.True(db.VerifySanity());
        Assert.False(db.IsReadOnly);
        Assert.True(db.CanWrite(EntityKind.Player, "CurrentAbility"));

        // Corrupt CA to 9999 -> VerifySanity fails and locks the database to read-only.
        m.I16(p1 + 0x10, 9999);
        Assert.False(db.VerifySanity());
        Assert.True(db.IsReadOnly);
        Assert.False(db.CanWrite(EntityKind.Player, "CurrentAbility"));
        var player = db.Find(EntityKind.Player, 2)!;
        Assert.Throws<NotSupportedException>(() => db.Write(player, "CurrentAbility", 130));
    }

    [Fact]
    public void Sort_cache_invalidates_when_game_date_advances_and_diagnostics_report_builds()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x2000);
        nint player = Heap + 0x200;
        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 1);
        m.I64(Heap + 0x80, player);
        m.I32(player + 0xC, 1);
        m.I16(player + 0x10, 130);

        // Clock root at Module + 0x900: day 100 of 2026
        m.I16(Module + 0x900, 100);
        m.I16(Module + 0x902, 2026);

        var def = new GameDefinition
        {
            DateDayBase = 1,
            GameDateRoot = "Clock",
            GameDate = new FieldDef { Offset = "0x0", Type = FieldType.FmDate },
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Clock"] = new RootDef { ModuleOffset = "0x900" },
            },
            Collections = { ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["CurrentAbility"] = new FieldDef { Offset = "0x10", Type = FieldType.I16 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        using var session = new EditorSession(db);
        var p = Assert.Single(db.GetAll(EntityKind.Player));

        Assert.Equal(130, session.SortValueOf(p, "CurrentAbility"));

        // The game changes CA in memory without moving the date: sort cache still holds 130.
        m.I16(player + 0x10, 145);
        Assert.Equal(130, session.SortValueOf(p, "CurrentAbility"));

        // Now the game advances to the next day (and refresh/clear date tick): sort cache auto-invalidates!
        m.I16(Module + 0x900, 101);
        db.Refresh(); // resets 1-second GameDate cache tick
        Assert.True(session.CheckDateChanged());
        Assert.Equal(145, session.SortValueOf(p, "CurrentAbility"));

        DiagnosticLog.Info("Test", "Diagnostics check");
        var report = DiagnosticLog.BuildReport(session, "v1.1.0", "game_plugin.dll");
        Assert.Contains("FM27 Live Editor Diagnostics", report);
        Assert.Contains("Diagnostics check", report);
    }

    [Fact]
    public void Batch_block_reader_serves_adjacent_fields_from_one_physical_read_and_invalidates_on_write()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x2000);
        nint player = Heap + 0x400; // leaves 0x200 bytes before and after
        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 1);
        m.I64(Heap + 0x80, player);

        m.I32(player + 0xC, 10);
        m.Bytes(player - 0x120, 60); // Attr.Corners = 12
        m.Bytes(player - 0x11F, 70); // Attr.Crossing = 14
        m.Bytes(player - 0x11E, 80); // Attr.Dribbling = 16
        m.Bytes(player - 0x11D, 90); // Attr.Finishing = 18
        m.Bytes(player + 0x70, 15);  // Attr.Adaptability = 15

        var def = new GameDefinition
        {
            Roots = { ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Attr.Corners"] = new FieldDef { Offset = "-0x120", Type = FieldType.U8, Scale = 5 },
                    ["Attr.Crossing"] = new FieldDef { Offset = "-0x11F", Type = FieldType.U8, Scale = 5 },
                    ["Attr.Dribbling"] = new FieldDef { Offset = "-0x11E", Type = FieldType.U8, Scale = 5 },
                    ["Attr.Finishing"] = new FieldDef { Offset = "-0x11D", Type = FieldType.U8, Scale = 5 },
                    ["Attr.Adaptability"] = new FieldDef { Offset = "0x70", Type = FieldType.U8, Scale = 1 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        var p = Assert.Single(db.GetAll(EntityKind.Player));

        using (db.BeginBatchRead())
        {
            var before = db.PhysicalReadCount;
            Assert.Equal(12, db.Read(p, "Attr.Corners"));
            Assert.Equal(14, db.Read(p, "Attr.Crossing"));
            Assert.Equal(16, db.Read(p, "Attr.Dribbling"));
            Assert.Equal(18, db.Read(p, "Attr.Finishing"));
            Assert.Equal(15, db.Read(p, "Attr.Adaptability"));
            // All 5 fields sit within [player - 0x200, player + 0x200) and were served by 1 block read!
            Assert.Equal(1, db.PhysicalReadCount - before);

            // Writing invalidates the cached block so the next read fetches fresh data.
            db.Write(p, "Attr.Finishing", 20);
            Assert.Equal(20, db.Read(p, "Attr.Finishing"));
        }
    }

    [Fact]
    public void Session_state_store_and_edit_recipe_persist_and_restore_by_entity_id()
    {
        using var s1 = new EditorSession(new DemoDatabase());
        var p1 = s1.GetAll(EntityKind.Player)[0];
        var c1 = s1.GetAll(EntityKind.Club).First(c => c.Id != (s1.TryRead(p1, "Contract.Club") as int?));

        // 1. Freeze an attribute, schedule a future transfer, and stage two edits in s1.
        s1.Watcher.Watch(p1, "Attr.Pace", WatchMode.Freeze);
        var futureDate = s1.GameDate.AddDays(30);
        var req = new TransferRequest(p1, c1) { Date = futureDate, Fee = 5_000_000, Wage = 50_000 };
        Assert.True(s1.Transfers.RestoreScheduled(new ScheduledTransfer(req, futureDate, s1.TryRead(p1, "Contract.Club") as int?)));
        s1.Set(p1, "Morale", 20);
        s1.Set(c1, "TeamCohesion", 99);

        var tempStateFile = Path.Combine(Path.GetTempPath(), "fmoe-state-" + Guid.NewGuid().ToString("N") + ".json");
        var tempRecipeFile = Path.Combine(Path.GetTempPath(), "fmoe-recipe-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            SessionStateStore.Capture(s1).Save(tempStateFile);
            EditRecipe.FromSession(s1, "My Boost").Save(tempRecipeFile);

            // 2. Open a fresh session s2 and restore both the watch list/transfers and the edit recipe.
            using var s2 = new EditorSession(new DemoDatabase());
            var p2 = s2.Database.Find(EntityKind.Player, p1.Id)!;
            var c2 = s2.Database.Find(EntityKind.Club, c1.Id)!;

            var (watches, transfers) = SessionStateStore.Load(tempStateFile).RestoreInto(s2);
            Assert.Equal(1, watches);
            Assert.Equal(1, transfers);
            Assert.True(s2.Watcher.IsWatched(p2));
            Assert.Equal(futureDate, s2.Transfers.ScheduledFor(p2)?.Date);

            var recipe = EditRecipe.Load(tempRecipeFile);
            var (applied, skipped) = recipe.ApplyTo(s2);
            Assert.Equal(2, applied);
            Assert.Equal(0, skipped);
            Assert.Equal(20, s2.Read(p2, "Morale"));
            Assert.Equal(99, s2.Read(c2, "TeamCohesion"));
        }
        finally
        {
            if (File.Exists(tempStateFile)) File.Delete(tempStateFile);
            if (File.Exists(tempRecipeFile)) File.Delete(tempRecipeFile);
        }
    }

    [Fact]
    public async Task Background_tick_defers_events_and_refresh_rebinds_watches_changes_and_transfers_to_new_addresses()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x4000);
        nint playerOld = Heap + 0x200, playerNew = Heap + 0x900;
        nint clubOld = Heap + 0x400, clubNew = Heap + 0xB00;

        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 1);
        m.I64(Heap + 0x80, playerOld);

        m.I64(Module + 0x810, Heap + 0x40);
        m.I64(Heap + 0x40, Heap + 0xA0);
        m.I32(Heap + 0x48, 1);
        m.I64(Heap + 0xA0, clubOld);

        m.I64(playerOld, Module + 0x300);
        m.I32(playerOld + 0xC, 101);
        m.Bytes(playerOld + 0x20, 75); // Pace = 15
        m.Bytes(playerOld + 0x21, 10); // Morale = 10

        m.I64(clubOld, Module + 0x310);
        m.I32(clubOld + 0xC, 500);

        var def = new GameDefinition
        {
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Clubs"] = new RootDef { ModuleOffset = "0x810", Deref = ["0x0"] },
            },
            Collections =
            {
                ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
                ["Club"] = new CollectionDef { Root = "Clubs", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
            },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Attr.Pace"] = new FieldDef { Offset = "0x20", Type = FieldType.U8, Scale = 5 },
                    ["Morale"] = new FieldDef { Offset = "0x21", Type = FieldType.U8, Scale = 1 },
                    ["Contract.Club"] = new FieldDef { Offset = "0x30", Type = FieldType.EntityPtr },
                },
                ["Club"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        using var session = new EditorSession(db);
        var pOld = Assert.Single(session.GetAll(EntityKind.Player));
        var cOld = Assert.Single(session.GetAll(EntityKind.Club));

        session.Watcher.Watch(pOld, "Attr.Pace", WatchMode.Freeze);
        session.Set(pOld, "Morale", 18);
        var futureDate = session.GameDate.AddDays(10);
        session.Transfers.RestoreScheduled(new ScheduledTransfer(new TransferRequest(pOld, cOld) { Date = futureDate }, futureDate, null));

        // 1. Background tick with raiseEvents: false does not fire events on the background thread.
        m.Bytes(playerOld + 0x20, 50);
        var valuesChangedFiredOnBg = false;
        void OnValuesChanged() => valuesChangedFiredOnBg = true;
        session.ValuesChanged += OnValuesChanged;
        var restored = await Task.Run(() => session.Watcher.Tick(raiseEvents: false, out _));
        session.ValuesChanged -= OnValuesChanged;
        Assert.Equal(1, restored);
        Assert.False(valuesChangedFiredOnBg);
        Assert.Equal(75, m.ReadByte(playerOld + 0x20));

        // 2. Simulate the game reallocating both player #101 and club #500 to new addresses and freeing the old ones.
        m.I64(playerNew, Module + 0x300);
        m.I32(playerNew + 0xC, 101);
        m.Bytes(playerNew + 0x20, 60); // Pace dropped to 12 at new address
        m.Bytes(playerNew + 0x21, 10);
        m.I32(playerOld + 0xC, 0); // old address freed

        m.I64(clubNew, Module + 0x310);
        m.I32(clubNew + 0xC, 500);
        m.I32(clubOld + 0xC, 0);

        m.I64(Heap + 0x80, playerNew);
        m.I64(Heap + 0xA0, clubNew);

        // Refresh rebinds watches, pending changes, and scheduled transfers to playerNew and clubNew!
        session.Refresh();
        var pNew = Assert.Single(session.GetAll(EntityKind.Player));
        var cNew = Assert.Single(session.GetAll(EntityKind.Club));
        Assert.Equal(playerNew, pNew.Address);
        Assert.Equal(clubNew, cNew.Address);

        Assert.True(session.Watcher.IsWatched(pNew));
        Assert.Equal(18, session.Read(pNew, "Morale"));
        Assert.Equal(cNew, session.Transfers.ScheduledFor(pNew)?.Request.ToClub);

        // Watcher and Save now write to playerNew (not playerOld) without StaleEntityException!
        Assert.Equal(1, session.Watcher.Tick());
        Assert.Equal(75, m.ReadByte(playerNew + 0x20));
        Assert.Empty(session.Save());
        Assert.Equal(18, m.ReadByte(playerNew + 0x21));
    }

    [Fact]
    public void Session_state_isolates_different_saves_and_merges_unresolved_entries()
    {
        using var careerA = new EditorSession(new DemoDatabase(seed: 27));
        using var careerB = new EditorSession(new DemoDatabase(seed: 99));

        // Different saves produce distinct save keys.
        var keyA = SessionStateStore.GetSaveKey(careerA);
        var keyB = SessionStateStore.GetSaveKey(careerB);
        Assert.NotEqual(keyA, keyB);

        var playerA = careerA.GetAll(EntityKind.Player)[0];
        careerA.Watcher.Watch(playerA, "Attr.Pace", WatchMode.Freeze);
        var storeA = SessionStateStore.Capture(careerA);
        // Also add an unresolved watch for an entity ID (999999) not currently in careerA.
        storeA.Watches.Add(new SavedWatchEntry { Kind = EntityKind.Player, EntityId = 999999, Key = "Attr.Pace", Mode = WatchMode.Freeze, Value = "15" });

        // Career B rejects Career A's state when enforceSaveKey is true and reports 0 matches.
        Assert.Equal((0, 0), storeA.CountMatches(careerB));
        Assert.Equal((0, 0), storeA.RestoreInto(careerB, enforceSaveKey: true));
        Assert.Empty(careerB.Watcher.Watches);

        // Merging preserves the unresolved entry (999999) while updating active watches for Career A.
        var merged = SessionStateStore.Capture(careerA, mergeUnresolvedFrom: storeA);
        Assert.Contains(merged.Watches, w => w.EntityId == playerA.Id);
        Assert.Contains(merged.Watches, w => w.EntityId == 999999);
    }

    private static string RepoFolder(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, name))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException(name), name);
    }

    [Fact]
    public void Bans_international_retirement_and_unhappiness_reasons_read_clear_and_undo()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x8000);
        nint person1 = Heap + 0x400, person2 = Heap + 0x800;

        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 2);
        m.I64(Heap + 0x80, person1);
        m.I64(Heap + 0x88, person2);

        // Clock root: day 200 of 2026 (1-based)
        m.I16(Module + 0x900, 200);
        m.I16(Module + 0x902, 2026);

        m.I32(person1 + 0xC, 101);
        m.I32(person2 + 0xC, 102);

        // Player 1: injury/ban holder at [person1 - 0x190] with 2 active ban pointers in +0x18..+0x20.
        nint holder1 = Heap + 0x1000, banVec1 = Heap + 0x1100;
        m.I64(person1 - 0x190, holder1);
        m.I64(holder1 + 0x18, banVec1);
        m.I64(holder1 + 0x20, banVec1 + 16);
        m.I64(holder1 + 0x28, banVec1 + 32);
        m.I64(banVec1, Heap + 0x1200);
        m.I64(banVec1 + 8, Heap + 0x1240);

        // Player 1: retired from international football at [person1 - 0x168] + 0x34 = 1.
        // Player 2: uncapped ([person2 - 0x168] == 0).
        nint intl1 = Heap + 0x1400;
        m.I64(person1 - 0x168, intl1);
        m.Bytes(intl1 + 0x34, 1);

        // Player 1: main contract at [person1 + 0xA8] with unhappiness ring buffer at [contract + 0x30]
        // (head = 9, count = 3 -> slots 9, 0, 1; 2 active 1900-01-01 + 1 already resolved in 2026),
        // plus secondary loan contract at [person1 + 0xB0] slot 0 with 1 active unhappiness entry.
        nint contractMain = Heap + 0x2000, unhMain = Heap + 0x2200;
        m.I64(person1 + 0xA8, contractMain);
        m.Bytes(person1 - 0x1C, 5); // Morale = 5
        m.Bytes(contractMain + 0x5A, 10);
        m.Bytes(contractMain + 0x5C, 10);
        m.I64(contractMain + 0x30, unhMain);
        m.Bytes(unhMain + 0x00, 3);
        m.Bytes(unhMain + 0x58, 9);

        nint eMain0 = Heap + 0x2300, eMain1 = Heap + 0x2340, eMain2 = Heap + 0x2380;
        m.I64(unhMain + 0x08 + 9 * 8, eMain0);
        m.I64(unhMain + 0x08 + 0 * 8, eMain1);
        m.I64(unhMain + 0x08 + 1 * 8, eMain2);
        // High flag bits (0x4000) in day word must be preserved when stamping resolution date!
        m.I16(eMain0 + 0x04, unchecked((short)(0x4000 | 1))); m.I16(eMain0 + 0x06, 1900); // active
        m.I16(eMain1 + 0x04, 150); m.I16(eMain1 + 0x06, 2026);                             // already resolved
        m.I16(eMain2 + 0x04, 1); m.I16(eMain2 + 0x06, 1900);                               // active

        nint secTable = Heap + 0x2500, contractLoan = Heap + 0x2600, unhLoan = Heap + 0x2700, eLoan0 = Heap + 0x2800;
        m.I64(person1 + 0xB0, secTable);
        m.I64(secTable, contractLoan);
        m.I64(contractLoan + 0x30, unhLoan);
        m.Bytes(unhLoan + 0x00, 1);
        m.Bytes(unhLoan + 0x58, 0);
        m.I64(unhLoan + 0x08, eLoan0);
        m.I16(eLoan0 + 0x04, 1); m.I16(eLoan0 + 0x06, 1900); // active

        var def = new GameDefinition
        {
            DateDayBase = 1,
            GameDateRoot = "Clock",
            GameDate = new FieldDef { Offset = "0x0", Type = FieldType.FmDate },
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Clock"] = new RootDef { ModuleOffset = "0x900" },
            },
            Collections = { ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Morale"] = new FieldDef { Offset = "-0x1C", Type = FieldType.U8 },
                    ["Contract.Happiness"] = new FieldDef { Offset = "0x5A", Path = ["0xA8"], Type = FieldType.I8 },
                    ["Contract.PlayingTimeHappiness"] = new FieldDef { Offset = "0x5C", Path = ["0xA8"], Type = FieldType.I8 },
                    ["IsBanned"] = new FieldDef { Offset = "0x18", Path = ["-0x190"], Type = FieldType.ListFlag, ElementBytes = 0 },
                    ["IsRetiredFromInternational"] = new FieldDef { Offset = "0x34", Path = ["-0x168"], Type = FieldType.Bool },
                    ["Contract.UnhappinessReasons"] = new FieldDef
                    {
                        Offset = "0x30",
                        Path = ["0xA8"],
                        Type = FieldType.Unhappiness,
                        Unhappiness = new UnhappinessLayoutDef(),
                    },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        using var session = new EditorSession(db);
        var p1 = db.Find(EntityKind.Player, 101)!;
        var p2 = db.Find(EntityKind.Player, 102)!;
        var presets = new PresetLibrary(RepoFolder("presets"), Path.Combine(Path.GetTempPath(), "fmoe-none"));

        // 1. International retirement: retired player reads true and clears to false; uncapped player reads false safely.
        Assert.Equal(true, session.Read(p1, "IsRetiredFromInternational"));
        Assert.Equal(false, session.Read(p2, "IsRetiredFromInternational"));
        db.Write(p2, "IsRetiredFromInternational", false); // safe no-op when [-0x168] is null
        Assert.Throws<NotSupportedException>(() => db.Write(p2, "IsRetiredFromInternational", true));

        session.Set(p1, "IsRetiredFromInternational", false);
        Assert.Empty(session.Save());
        Assert.Equal(false, session.Read(p1, "IsRetiredFromInternational"));
        Assert.Equal(0, m.ReadByte(intl1 + 0x34));

        // 2. Remove bans preset clears end = begin and Undo restores the ban vector.
        Assert.Equal(true, session.Read(p1, "IsBanned"));
        Assert.Equal(false, session.Read(p2, "IsBanned"));
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Remove bans"), [p1]);
        Assert.Empty(session.Save());
        Assert.Equal(false, session.Read(p1, "IsBanned"));
        Assert.Equal(banVec1, m.ReadPointer(holder1 + 0x20));
        session.UndoLastSave();
        Assert.Equal(true, session.Read(p1, "IsBanned"));
        Assert.Equal(banVec1 + 16, m.ReadPointer(holder1 + 0x20));

        // 3. Inspire preset clears all 3 active unhappiness reasons across main + loan contracts!
        Assert.Equal(3, session.Read(p1, "Contract.UnhappinessReasons"));
        var inspireResult = PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Inspire"), [p1]);
        Assert.DoesNotContain("Unhappiness reasons", inspireResult.Skipped);
        Assert.Empty(session.Save());
        Assert.Equal(0, session.Read(p1, "Contract.UnhappinessReasons"));
        Assert.Equal(20, session.Read(p1, "Morale"));
        // Flag bit 0x4000 preserved while day becomes 200 and year becomes 2026!
        Assert.Equal(0x4000 | 200, m.ReadUInt16(eMain0 + 0x04));
        Assert.Equal(2026, m.ReadUInt16(eMain0 + 0x06));
        Assert.Equal(150, m.ReadUInt16(eMain1 + 0x04)); // previously resolved entry untouched
        Assert.Equal(2026, m.ReadUInt16(eLoan0 + 0x06));

        session.UndoLastSave();
        Assert.Equal(3, session.Read(p1, "Contract.UnhappinessReasons"));
    }

    [Fact]
    public void Person_relations_read_update_append_via_donor_and_remove_cleanly()
    {
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x8000);
        nint p1 = Heap + 0x300, p2 = Heap + 0x500;
        nint club1 = Heap + 0x700, club2 = Heap + 0x800;
        nint nation1 = Heap + 0x900, nation2 = Heap + 0xA00;

        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x40);
        m.I32(Heap + 8, 2);
        m.I64(Heap + 0x40, p1);
        m.I64(Heap + 0x48, p2);

        m.I64(Module + 0x810, Heap + 0x80);
        m.I64(Heap + 0x80, Heap + 0xC0);
        m.I32(Heap + 0x88, 2);
        m.I64(Heap + 0xC0, club1);
        m.I64(Heap + 0xC8, club2);

        m.I64(Module + 0x820, Heap + 0x100);
        m.I64(Heap + 0x100, Heap + 0x140);
        m.I32(Heap + 0x108, 2);
        m.I64(Heap + 0x140, nation1);
        m.I64(Heap + 0x148, nation2);

        m.I32(p1 + 0xC, 1); m.I64(p1 + 0x68, nation1); m.I64(p1 + 0xA8, club1);
        m.I32(p2 + 0xC, 2); m.I64(p2 + 0x68, nation2); m.I64(p2 + 0xA8, club2);
        m.I32(club1 + 0xC, 501); m.I32(club2 + 0xC, 502);
        m.I32(nation1 + 0xC, 801); m.I32(nation2 + 0xC, 802);

        // Player 1 starts with a full 1-entry vector (count = 1, cap = 1, non-zero byte right after cap so block slack is unavailable):
        // Entry 0: TrainedInNation (kind 70) -> nation2.
        nint relHolder1 = Heap + 0x2000, buf1 = Heap + 0x2100;
        m.I64(p1 + 0x78, relHolder1);
        m.I64(relHolder1 + 0x00, buf1);
        m.I64(relHolder1 + 0x08, buf1 + 16);
        m.I64(relHolder1 + 0x10, buf1 + 16);
        m.I64(buf1, nation2);
        m.Bytes(buf1 + 8, 0, 0, 8, 70, 1, 0, 0x00, 0xFF);
        m.Bytes(buf1 + 16, 0xAA); // block slack occupied -> forces donor swap on append!

        // Player 2 (donor): count = 1, cap = 4 (plenty of room to swap with Player 1!).
        nint relHolder2 = Heap + 0x3000, buf2 = Heap + 0x3100;
        m.I64(p2 + 0x78, relHolder2);
        m.I64(relHolder2 + 0x00, buf2);
        m.I64(relHolder2 + 0x08, buf2 + 16);
        m.I64(relHolder2 + 0x10, buf2 + 64);
        m.I64(buf2, club2);
        m.Bytes(buf2 + 8, 0, 0, 1, 72, 1, 0, 0x00, 0xFF);

        RelationEntryDef Rel(int cat, int kind, int p1v, int p2v) => new()
        {
            Category = cat,
            Kind = kind,
            Param1 = p1v,
            Param2 = p2v,
            Donors = "Player",
            BlockSizes = [32, 48, 64, 80, 96],
        };

        var def = new GameDefinition
        {
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Clubs"] = new RootDef { ModuleOffset = "0x810", Deref = ["0x0"] },
                ["Nations"] = new RootDef { ModuleOffset = "0x820", Deref = ["0x0"] },
            },
            Collections =
            {
                ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
                ["Club"] = new CollectionDef { Root = "Clubs", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
                ["Nation"] = new CollectionDef { Root = "Nations", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
            },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Nation"] = new FieldDef { Offset = "0x68", Type = FieldType.EntityPtr },
                    ["Contract.Club"] = new FieldDef { Offset = "0xA8", Type = FieldType.EntityPtr },
                    ["SecondNation"] = new FieldDef { Offset = "0x0", Path = ["0x78"], Type = FieldType.EntityPtr, Relation = Rel(8, 9, 100, 80) },
                    ["TrainedAtClub"] = new FieldDef { Offset = "0x0", Path = ["0x78"], Type = FieldType.EntityPtr, Relation = Rel(1, 72, 1, 0) },
                    ["TrainedInNation"] = new FieldDef { Offset = "0x0", Path = ["0x78"], Type = FieldType.EntityPtr, Relation = Rel(8, 70, 1, 0) },
                },
                ["Club"] = new() { ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 } },
                ["Nation"] = new() { ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 } },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        using var session = new EditorSession(db);
        var player1 = db.Find(EntityKind.Player, 1)!;
        var player2 = db.Find(EntityKind.Player, 2)!;
        var presets = new PresetLibrary(RepoFolder("presets"), Path.Combine(Path.GetTempPath(), "fmoe-none"));

        Assert.Equal(802, session.Read(player1, "TrainedInNation"));
        Assert.Null(session.Read(player1, "TrainedAtClub"));
        Assert.Null(session.Read(player1, "SecondNation"));
        Assert.Equal(502, session.Read(player2, "TrainedAtClub"));

        // 1. Trained in nation preset updates existing kind 70 entry in place (802 -> 801).
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Trained in nation"), [player1]);
        // 2. Trained at current club preset appends kind 72 by borrowing Player 2's 4-slot buffer!
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Trained at current club"), [player1]);
        // 3. Setting SecondNation appends kind 9 into the newly borrowed spare capacity!
        session.Set(player1, "SecondNation", 802);
        Assert.Empty(session.Save());

        Assert.Equal(801, session.Read(player1, "TrainedInNation"));
        Assert.Equal(501, session.Read(player1, "TrainedAtClub"));
        Assert.Equal(802, session.Read(player1, "SecondNation"));
        // Donor Player 2's own relation was preserved intact in Player 1's old 1-slot buffer!
        Assert.Equal(502, session.Read(player2, "TrainedAtClub"));

        // 4. Clearing SecondNation shifts entries and removes kind 9 cleanly.
        session.Set(player1, "SecondNation", null);
        Assert.Empty(session.Save());
        Assert.Null(session.Read(player1, "SecondNation"));
        Assert.Equal(501, session.Read(player1, "TrainedAtClub"));
        Assert.Equal(801, session.Read(player1, "TrainedInNation"));
    }

    [Fact]
    public void Fm27_definition_maps_set_a_fields_and_staff_coaching_has_zero_unmapped_fields()
    {
        var def = GameDefinition.Load(Path.Combine(RepoFolder("definitions"), "fm27-27.0.1.json"));
        var playerFields = def.Structs["Player"];
        foreach (var key in new[] { "SecondNation", "TrainedAtClub", "TrainedInNation", "IsBanned", "IsRetiredFromInternational", "Contract.UnhappinessReasons" })
            Assert.True(playerFields[key].IsMapped, $"Expected Player.{key} to be mapped in fm27-27.0.1.json");

        var staffFields = def.Structs["Staff"];
        foreach (var prop in PropertyCatalog.For(EntityKind.Staff).Where(p => !p.IsDerived))
            Assert.True(staffFields.TryGetValue(prop.Key, out var f) && f.IsMapped, $"Expected Staff.{prop.Key} to be mapped in fm27-27.0.1.json");

        var coachingKeys = PropertyCatalog.For(EntityKind.Staff).Where(p => p.Category == "Coaching").Select(p => p.Key).ToHashSet();
        Assert.Contains("Goalkeeping", coachingKeys);
        Assert.Contains("Possession", coachingKeys);
        Assert.Contains("SetPieces", coachingKeys);
        Assert.DoesNotContain("Coach.GKDistribution", coachingKeys);
    }

    [Fact]
    public void Fm27_definition_maps_set_b_fields_and_human_only_flags()
    {
        var def = GameDefinition.Load(Path.Combine(RepoFolder("definitions"), "fm27-27.0.1.json"));
        var clubFields = def.Structs["Club"];
        foreach (var key in new[]
        {
            "Manager.Unsackable",
            "Manager.AllowSquadRegistrationAnytime",
            "Manager.AllowSquadNumbersAnytime",
            "Finance.ScoutingBudget",
            "Finance.TransferRevenueRetained",
        })
        {
            Assert.True(clubFields.TryGetValue(key, out var f) && f.IsMapped && f.Verified,
                $"Expected Club.{key} to be mapped and verified in fm27-27.0.1.json");
        }

        Assert.True(clubFields["Manager.Unsackable"].ViaHumanManager);
        Assert.True(clubFields["Manager.AllowSquadRegistrationAnytime"].ViaHumanManager);
        Assert.True(clubFields["Manager.AllowSquadNumbersAnytime"].ViaHumanManager);
        Assert.True(clubFields["Finance.ScoutingBudget"].ViaHumanManager);
        Assert.False(clubFields["Finance.TransferRevenueRetained"].ViaHumanManager);

        var staffFields = def.Structs["Staff"];
        Assert.True(staffFields.TryGetValue("Manager.Unsackable", out var sf) && sf.IsMapped && sf.Verified && sf.ViaHumanManager);
    }

    [Fact]
    public void Human_manager_flags_and_scouting_budget_read_write_only_for_human_club_and_manager()
    {
        var mem = new FakeMemory()
            .Map(Module, 0x10000, writable: false)
            .Map(Heap, 0x10000);

        nint AddRttiClass(string mangled, int offset, int objOffset)
        {
            var td = Module + offset;
            mem.I64(td, Module + 0x9000);
            mem.Bytes(td + 16, System.Text.Encoding.ASCII.GetBytes(mangled + "\0"));

            var col = Module + offset + 0x100;
            mem.I32(col, 1);
            mem.I32(col + 4, objOffset);
            mem.I32(col + 8, 0);
            mem.I32(col + 12, offset);
            mem.I32(col + 16, 0x3000);
            mem.I32(col + 20, offset + 0x100);

            mem.I64(Module + offset + 0x200, col);
            var vtable = Module + offset + 0x208;
            mem.I64(vtable, Module + 0x5000);
            return vtable;
        }

        var clubVt = AddRttiClass(".?AVCLUB@db@@", 0x1000, 0x0);
        var humanVt = AddRttiClass(".?AVHUMAN_NON_PLAYER@db@@", 0x1400, 0x440);
        var aiStaffVt = AddRttiClass(".?AVACTUAL_NON_PLAYER@db@@", 0x1800, 0x100);

        // Two clubs: Human Club (id 10) and AI Club (id 20).
        nint humanClub = Heap + 0x0800, aiClub = Heap + 0x0C00;
        nint humanFin = Heap + 0x2000, aiFin = Heap + 0x2800;
        mem.I64(humanClub, clubVt);
        mem.I32(humanClub + 0xC, 10);
        mem.I64(humanClub + 0x150, humanFin);
        mem.I32(humanFin + 0x7D0, 75);

        mem.I64(aiClub, clubVt);
        mem.I32(aiClub + 0xC, 20);
        mem.I64(aiClub + 0x150, aiFin);
        mem.I32(aiFin + 0x7D0, 40);

        // Human manager: object start + 0x440 = person base.
        nint humanObj = Heap + 0x3000, humanPerson = humanObj + 0x440;
        nint humanFinanceHelper = Heap + 0x4000;
        mem.I64(humanPerson, humanVt);
        mem.I32(humanPerson + 0xC, 1001);
        mem.I64(humanPerson + 0xA8, humanClub);
        mem.Bytes(humanPerson - 0x44, 0b0000_0100); // neighbor bit 0x4 must stay untouched
        mem.Bytes(humanPerson - 0x43, 0b0000_0001); // squad registration = true, squad numbers = false
        mem.I64(humanPerson - 0xB8, humanFinanceHelper);
        mem.I32(humanFinanceHelper + 0xD9C, 250_000);

        // AI staff: object start + 0x100 = person base, with canary bytes at person - 0x44..-0x43.
        nint aiStaffObj = Heap + 0x5000, aiStaffPerson = aiStaffObj + 0x100;
        nint aiStaffBogusHelper = Heap + 0x6000;
        mem.I64(aiStaffPerson, aiStaffVt);
        mem.I32(aiStaffPerson + 0xC, 2002);
        mem.I64(aiStaffPerson + 0xA8, aiClub);
        mem.Bytes(aiStaffPerson - 0x44, 0x5A, 0xA5);
        mem.I64(aiStaffPerson - 0xB8, aiStaffBogusHelper);
        mem.I32(aiStaffBogusHelper + 0xD9C, 999_999);

        var def = new GameDefinition
        {
            Collections =
            {
                ["Club"] = new CollectionDef
                {
                    Layout = CollectionLayout.RttiInstances,
                    Classes = [new RttiSourceDef { Class = "db::CLUB", VtableOffset = "0x0" }],
                },
                ["Staff"] = new CollectionDef
                {
                    Layout = CollectionLayout.RttiInstances,
                    Classes =
                    [
                        new RttiSourceDef { Class = "db::ACTUAL_NON_PLAYER", VtableOffset = "0x100" },
                        new RttiSourceDef { Class = "db::HUMAN_NON_PLAYER", VtableOffset = "0x440", Human = true },
                    ],
                },
            },
            Structs =
            {
                ["Staff"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Contract.Club"] = new FieldDef { Offset = "0xA8", Type = FieldType.EntityPtr },
                    ["Manager.Unsackable"] = new FieldDef { Offset = "-0x44", Type = FieldType.Bool, Mask = "0x2", ViaHumanManager = true },
                },
                ["Club"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Manager.Unsackable"] = new FieldDef { Offset = "-0x44", Type = FieldType.Bool, Mask = "0x2", ViaHumanManager = true },
                    ["Manager.AllowSquadRegistrationAnytime"] = new FieldDef { Offset = "-0x43", Type = FieldType.Bool, Mask = "0x1", ViaHumanManager = true },
                    ["Manager.AllowSquadNumbersAnytime"] = new FieldDef { Offset = "-0x43", Type = FieldType.Bool, Mask = "0x2", ViaHumanManager = true },
                    ["Finance.ScoutingBudget"] = new FieldDef { Offset = "0xD9C", Path = ["-0xB8"], Type = FieldType.I32, ViaHumanManager = true },
                    ["Finance.TransferRevenueRetained"] = new FieldDef { Offset = "0x7D0", Path = ["0x150"], Type = FieldType.I32 },
                },
            },
        };

        using var db = new LiveDatabase(mem, def, Module, 0x10000, "test");
        using var session = new EditorSession(db);

        var cHuman = db.Find(EntityKind.Club, 10)!;
        var cAi = db.Find(EntityKind.Club, 20)!;
        var sHuman = db.Find(EntityKind.Staff, 1001)!;
        var sAi = db.Find(EntityKind.Staff, 2002)!;

        // Reads on human club and human manager succeed; AI club & AI staff return null.
        Assert.Equal(false, session.Read(cHuman, "Manager.Unsackable"));
        Assert.Equal(true, session.Read(cHuman, "Manager.AllowSquadRegistrationAnytime"));
        Assert.Equal(false, session.Read(cHuman, "Manager.AllowSquadNumbersAnytime"));
        Assert.Equal(250_000L, session.Read(cHuman, "Finance.ScoutingBudget"));
        Assert.Equal(75, session.Read(cHuman, "Finance.TransferRevenueRetained"));
        Assert.Equal(false, session.Read(sHuman, "Manager.Unsackable"));

        Assert.Null(session.Read(cAi, "Manager.Unsackable"));
        Assert.Null(session.Read(cAi, "Manager.AllowSquadRegistrationAnytime"));
        Assert.Null(session.Read(cAi, "Manager.AllowSquadNumbersAnytime"));
        Assert.Null(session.Read(cAi, "Finance.ScoutingBudget"));
        Assert.Equal(40, session.Read(cAi, "Finance.TransferRevenueRetained"));
        Assert.Null(session.Read(sAi, "Manager.Unsackable"));

        // Writing to human-only fields on AI club/staff is refused without touching canary bytes.
        Assert.Throws<NotSupportedException>(() => db.Write(cAi, "Manager.Unsackable", true));
        Assert.Throws<NotSupportedException>(() => db.Write(cAi, "Finance.ScoutingBudget", 100_000L));
        Assert.Throws<NotSupportedException>(() => db.Write(sAi, "Manager.Unsackable", true));
        Assert.Equal(0x5A, mem.ReadByte(aiStaffPerson - 0x44));
        Assert.Equal(0xA5, mem.ReadByte(aiStaffPerson - 0x43));

        // Edit human club & transfer retained % on AI club via EditorSession and verify bit preservation & undo.
        session.Set(cHuman, "Manager.Unsackable", true);
        session.Set(cHuman, "Manager.AllowSquadNumbersAnytime", true);
        session.Set(cHuman, "Finance.ScoutingBudget", 1_200_000L);
        session.Set(cAi, "Finance.TransferRevenueRetained", 100);
        Assert.Empty(session.Save());

        Assert.Equal(0b0000_0110, mem.ReadByte(humanPerson - 0x44));
        Assert.Equal(0b0000_0011, mem.ReadByte(humanPerson - 0x43));
        Assert.Equal(true, session.Read(sHuman, "Manager.Unsackable"));
        Assert.Equal(1_200_000, mem.ReadInt32(humanFinanceHelper + 0xD9C));
        Assert.Equal(100, mem.ReadInt32(aiFin + 0x7D0));

        session.UndoLastSave();
        Assert.Equal(false, session.Read(cHuman, "Manager.Unsackable"));
        Assert.Equal(false, session.Read(cHuman, "Manager.AllowSquadNumbersAnytime"));
        Assert.Equal(250_000L, session.Read(cHuman, "Finance.ScoutingBudget"));
        Assert.Equal(40, session.Read(cAi, "Finance.TransferRevenueRetained"));
    }

    [Fact]
    public void Club_squad_and_rules_presets_apply_across_squad_and_unlock_rules()
    {
        IGameDatabase db = new DemoDatabase(seed: 27);
        using var session = new EditorSession(db);
        var presets = new PresetLibrary(RepoFolder("presets"), Path.Combine(Path.GetTempPath(), "fmoe-none"));

        var targetClub = db.GetAll(EntityKind.Club)[0];
        var otherClub = db.GetAll(EntityKind.Club)[1];
        var targetSquad = db.GetClubPlayers(targetClub);
        var otherPlayer = db.GetClubPlayers(otherClub)[0];
        Assert.NotEmpty(targetSquad);

        foreach (var p in targetSquad)
        {
            db.Write(p, "Condition", 5000);
            db.Write(p, "MatchSharpness", 4000);
            db.Write(p, "Jadedness", 2000);
            db.Write(p, "IsInjured", true);
            db.Write(p, "IsBanned", true);
            db.Write(p, "Morale", 3);
            db.Write(p, "Contract.Happiness", 10);
            db.Write(p, "Contract.PlayingTimeHappiness", 15);
            db.Write(p, "Contract.UnhappinessReasons", 2);
        }
        db.Write(otherPlayer, "IsBanned", true);
        db.Write(targetClub, "TeamCohesion", 40);
        db.Write(targetClub, "TacticalFamiliarity", 50);
        db.Write(targetClub, "Finance.TransferRevenueRetained", 30);

        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Heal squad"), [targetClub]);
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Inspire squad"), [targetClub]);
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Remove squad bans"), [targetClub]);
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Unlock club & manager rules"), [targetClub]);
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Rich owner"), [targetClub]);
        Assert.Empty(session.Save());

        foreach (var p in targetSquad)
        {
            Assert.Equal(10000, session.Read(p, "Condition"));
            Assert.Equal(10000, session.Read(p, "MatchSharpness"));
            Assert.Equal(0, session.Read(p, "Jadedness"));
            Assert.Equal(false, session.Read(p, "IsInjured"));
            Assert.Equal(false, session.Read(p, "IsBanned"));
            Assert.Equal(20, session.Read(p, "Morale"));
            Assert.Equal(100, session.Read(p, "Contract.Happiness"));
            Assert.Equal(100, session.Read(p, "Contract.PlayingTimeHappiness"));
            Assert.Equal(0, session.Read(p, "Contract.UnhappinessReasons"));
        }

        Assert.Equal(true, session.Read(otherPlayer, "IsBanned"));
        Assert.Equal(100, session.Read(targetClub, "TeamCohesion"));
        Assert.Equal(100, session.Read(targetClub, "TacticalFamiliarity"));
        Assert.Equal(true, session.Read(targetClub, "Manager.Unsackable"));
        Assert.Equal(true, session.Read(targetClub, "Manager.AllowSquadRegistrationAnytime"));
        Assert.Equal(true, session.Read(targetClub, "Manager.AllowSquadNumbersAnytime"));
        Assert.Equal(100, session.Read(targetClub, "Finance.TransferRevenueRetained"));
    }

    [Fact]
    public void Session_discard_single_change_and_derived_position_rca_work()
    {
        var db = new DemoDatabase(seed: 27);
        using var session = new EditorSession(db);
        var player = db.GetAll(EntityKind.Player)[0];
        var originalMorale = session.Read(player, "Morale");

        // BestPosition and RecommendedAbility resolve cleanly on players.
        Assert.True(session.IsSupported(EntityKind.Player, "BestPosition"));
        var bestPos = Assert.IsType<string>(session.Read(player, "BestPosition"));
        Assert.False(string.IsNullOrWhiteSpace(bestPos));
        var rca = session.RecommendedAbility(player);
        Assert.InRange(rca!.Value, 1, 200);

        // Changing a position updates BestPosition immediately.
        foreach (var pos in PropertyCatalog.PlayerPositions)
            session.Set(player, "Pos." + pos, pos == "MC" ? 20 : 1);
        Assert.Equal("MC", session.Read(player, "BestPosition"));

        // Per-change Discard removes only Morale while leaving position changes staged.
        session.Set(player, "Morale", 1);
        Assert.True(session.Changes.IsPending(player, "Morale"));
        Assert.True(session.Discard(player, "Morale"));
        Assert.False(session.Changes.IsPending(player, "Morale"));
        Assert.Equal(originalMorale, session.Read(player, "Morale"));
        Assert.True(session.Changes.IsPending(player, "Pos.MC"));
    }

    [Fact]
    public void Fm27_definition_maps_group_3_club_fields()
    {
        var def = GameDefinition.Load(Path.Combine(RepoFolder("definitions"), "fm27-27.0.1.json"));
        var clubFields = def.Structs["Club"];
        foreach (var key in new[]
        {
            "AllowLicensedKits",
            "Finance.MinTransferBudget",
            "Finance.CurrentWageBill",
            "Finance.SugarDaddy",
            "Finance.EmbargoStart",
            "Finance.EmbargoEnd",
            "Finance.EmbargoAppeal",
        })
        {
            Assert.True(clubFields.TryGetValue(key, out var f) && f.IsMapped && f.Verified,
                $"Expected Club.{key} to be mapped and verified in fm27-27.0.1.json");
        }
        Assert.True(clubFields["Finance.CurrentWageBill"].ReadOnly);
    }

    [Fact]
    public void Club_group_3_fields_and_remove_transfer_embargo_preset_work_and_undo()
    {
        var mem = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x4000);
        nint club = Heap + 0x200, teamVec = Heap + 0x400, team = Heap + 0x500, fin = Heap + 0x800;

        mem.I64(Module + 0x800, Heap);
        mem.I64(Heap, Heap + 0x80);
        mem.I32(Heap + 8, 1);
        mem.I64(Heap + 0x80, club);

        mem.I32(club + 0xC, 77);
        mem.I64(club + 0x18, teamVec);
        mem.I64(club + 0x20, teamVec + 8);
        mem.I64(teamVec, team);
        mem.Bytes(team + 0x2E, 0b0000_0100); // neighbor bit 0x4 must stay intact when toggling 0x8

        mem.I64(club + 0x150, fin);
        mem.I16(fin + 0x24, 10); mem.I16(fin + 0x26, 2026);   // EmbargoStart
        mem.I16(fin + 0x28, 200); mem.I16(fin + 0x2A, 2026);  // EmbargoEnd
        mem.I16(fin + 0x2C, 120); mem.I16(fin + 0x2E, 2026);  // EmbargoAppeal
        mem.Bytes(fin + 0x34, 0);                             // SugarDaddy = None
        mem.I32(fin + 0x7CC, 2_000_000);                      // MinTransferBudget
        mem.I32(fin + 0x814, 150_000);                        // CurrentWageBill (ReadOnly)

        var def = new GameDefinition
        {
            DateDayBase = 1,
            Roots = { ["Clubs"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Club"] = new CollectionDef { Root = "Clubs", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Club"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["AllowLicensedKits"] = new FieldDef { Offset = "0x2E", Path = ["0x18", "0x0"], Type = FieldType.Bool, Mask = "0x8" },
                    ["Finance.SugarDaddy"] = new FieldDef { Offset = "0x34", Path = ["0x150"], Type = FieldType.U8 },
                    ["Finance.MinTransferBudget"] = new FieldDef { Offset = "0x7CC", Path = ["0x150"], Type = FieldType.I32 },
                    ["Finance.CurrentWageBill"] = new FieldDef { Offset = "0x814", Path = ["0x150"], Type = FieldType.I32, ReadOnly = true },
                    ["Finance.EmbargoStart"] = new FieldDef { Offset = "0x24", Path = ["0x150"], Type = FieldType.FmDate },
                    ["Finance.EmbargoEnd"] = new FieldDef { Offset = "0x28", Path = ["0x150"], Type = FieldType.FmDate },
                    ["Finance.EmbargoAppeal"] = new FieldDef { Offset = "0x2C", Path = ["0x150"], Type = FieldType.FmDate },
                },
            },
        };

        using var db = new LiveDatabase(mem, def, Module, 0x1000, "test");
        using var session = new EditorSession(db);
        var target = Assert.Single(db.GetAll(EntityKind.Club));
        var presets = new PresetLibrary(RepoFolder("presets"), Path.Combine(Path.GetTempPath(), "fmoe-none"));

        Assert.Equal(false, session.Read(target, "AllowLicensedKits"));
        Assert.Equal(0, session.Read(target, "Finance.SugarDaddy"));
        Assert.Equal(2_000_000L, session.Read(target, "Finance.MinTransferBudget"));
        Assert.Equal(150_000L, session.Read(target, "Finance.CurrentWageBill"));
        Assert.False(session.CanEdit(EntityKind.Club, "Finance.CurrentWageBill"));
        Assert.Throws<NotSupportedException>(() => db.Write(target, "Finance.CurrentWageBill", 0L));

        session.Set(target, "AllowLicensedKits", true);
        session.Set(target, "Finance.SugarDaddy", 1); // Foreground
        session.Set(target, "Finance.MinTransferBudget", 25_000_000L);
        PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Remove transfer embargo"), [target]);
        Assert.Empty(session.Save());

        Assert.Equal(0b0000_1100, mem.ReadByte(team + 0x2E));
        Assert.Equal(1, mem.ReadByte(fin + 0x34));
        Assert.Equal(25_000_000, mem.ReadInt32(fin + 0x7CC));
        Assert.Null(session.Read(target, "Finance.EmbargoStart"));
        Assert.Null(session.Read(target, "Finance.EmbargoEnd"));
        Assert.Null(session.Read(target, "Finance.EmbargoAppeal"));

        session.UndoLastSave();
        Assert.Equal(0b0000_0100, mem.ReadByte(team + 0x2E));
        Assert.Equal(0, mem.ReadByte(fin + 0x34));
        Assert.Equal(2_000_000, mem.ReadInt32(fin + 0x7CC));
        Assert.NotNull(session.Read(target, "Finance.EmbargoEnd"));
    }

    [Fact]
    public void Shortlist_session_state_scouting_and_user_presets_work()
    {
        var tempState = Path.Combine(Path.GetTempPath(), "fmoe-state-" + Guid.NewGuid().ToString("N") + ".json");
        var tempPresets = Path.Combine(Path.GetTempPath(), "fmoe-user-presets-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var db = new DemoDatabase();
            using var session = new EditorSession(db);
            var players = session.GetAll(EntityKind.Player);
            var club = session.GetAll(EntityKind.Club)[0];

            var gk = players.First(p => Values.ToDouble(session.TryRead(p, "Pos.GK") ?? 0) >= 15);
            var outfield = players.First(p => Values.ToDouble(session.TryRead(p, "Pos.GK") ?? 0) < 15);

            // 1. Shortlist add / toggle / persist via SessionStateStore isolated by SaveKey.
            var changes = 0;
            session.Shortlist.Changed += () => changes++;
            Assert.True(session.Shortlist.Add(outfield));
            Assert.False(session.Shortlist.Add(outfield));
            Assert.True(session.Shortlist.Add(club));
            Assert.Equal(2, session.Shortlist.Count);
            Assert.False(session.Shortlist.Toggle(club));
            Assert.True(session.Shortlist.Toggle(club));
            Assert.Equal(4, changes);

            var captured = SessionStateStore.Capture(session);
            Assert.False(captured.IsEmpty);
            Assert.Equal(2, captured.Bookmarks.Count);
            captured.Save(tempState);

            using var db2 = new DemoDatabase();
            using var s2 = new EditorSession(db2);
            var reloadedStore = SessionStateStore.Load(tempState);
            Assert.Equal(2, reloadedStore.CountMatchingBookmarks(s2));
            reloadedStore.RestoreInto(s2, enforceSaveKey: true);
            Assert.Equal(2, s2.Shortlist.Count);
            Assert.True(s2.Shortlist.Contains(outfield));
            Assert.True(s2.Shortlist.Contains(club));

            // Mismatched SaveKey is ignored when enforceSaveKey is enabled.
            reloadedStore.SaveKey = "save-different";
            Assert.Equal(0, reloadedStore.CountMatchingBookmarks(s2));
            using var db3 = new DemoDatabase();
            using var s3 = new EditorSession(db3);
            reloadedStore.RestoreInto(s3, enforceSaveKey: true);
            Assert.Equal(0, s3.Shortlist.Count);

            // 2. Positional ratings & FindSimilar respect GK vs outfield and sort by suitability / similarity.
            var outfieldRatings = session.PositionalRatings(outfield);
            Assert.NotEmpty(outfieldRatings);
            Assert.All(outfieldRatings, r => Assert.InRange(r.EffectiveAbility, 1, 200));
            Assert.True(outfieldRatings[0].EffectiveAbility >= outfieldRatings[^1].EffectiveAbility);

            var gkRatings = session.PositionalRatings(gk);
            Assert.NotEmpty(gkRatings);
            Assert.Equal("GK", gkRatings[0].Position);

            var similarOutfield = PlayerScouting.FindSimilar(session, outfield, 10);
            Assert.NotEmpty(similarOutfield);
            Assert.True(similarOutfield.Count <= 10);
            Assert.DoesNotContain(similarOutfield, m => m.Player.Id == outfield.Id);
            Assert.All(similarOutfield, m =>
            {
                Assert.InRange(m.SimilarityPercent, 0, 100);
                Assert.True(Values.ToDouble(session.TryRead(m.Player, "Pos.GK") ?? 0) < 15);
            });
            for (var i = 1; i < similarOutfield.Count; i++)
                Assert.True(similarOutfield[i - 1].SimilarityPercent >= similarOutfield[i].SimilarityPercent);

            var similarGk = PlayerScouting.FindSimilar(session, gk, 10);
            Assert.NotEmpty(similarGk);
            Assert.DoesNotContain(similarGk, m => m.Player.Id == gk.Id);
            Assert.All(similarGk, m => Assert.True(Values.ToDouble(session.TryRead(m.Player, "Pos.GK") ?? 0) >= 15));

            // 3. PresetLibrary SaveUserPreset / DeleteUserPreset raise Changed and manage files cleanly.
            var lib = new PresetLibrary(RepoFolder("presets"), tempPresets);
            var libChanged = 0;
            lib.Changed += () => libChanged++;
            var custom = new Preset
            {
                Name = "Test Custom Boost",
                Description = "Boost Morale to 20",
                Target = EntityKind.Player,
                Actions = [new PresetAction { Property = "Morale", Op = PresetOp.Set, Value = 20 }],
            };
            var path = lib.SaveUserPreset(custom);
            Assert.True(File.Exists(path));
            Assert.False(custom.IsBuiltIn);
            Assert.Equal(1, libChanged);

            var libReloaded = new PresetLibrary(RepoFolder("presets"), tempPresets);
            Assert.Contains(libReloaded.Presets, p => p.Name == "Test Custom Boost" && !p.IsBuiltIn);

            Assert.True(lib.DeleteUserPreset(custom));
            Assert.False(File.Exists(path));
            Assert.Equal(2, libChanged);
            Assert.DoesNotContain(lib.Presets, p => p.Name == "Test Custom Boost");
        }
        finally
        {
            if (File.Exists(tempState)) File.Delete(tempState);
            if (Directory.Exists(tempPresets)) Directory.Delete(tempPresets, recursive: true);
        }
    }

    [Fact]
    public void Fm27_definition_maps_loan_fields_and_termination_layout()
    {
        var def = GameDefinition.Load(Path.Combine(RepoFolder("definitions"), "fm27-27.0.1.json"));
        var playerFields = def.Structs["Player"];

        var loanClub = playerFields["Loan.Club"];
        Assert.True(loanClub.IsMapped);
        Assert.False(loanClub.ReadOnly);
        Assert.NotNull(loanClub.LoanTermination);
        Assert.Equal(["0xB0"], loanClub.LoanTermination!.Slot.Path);
        Assert.Equal("0x0", loanClub.LoanTermination.Slot.Offset);
        Assert.Equal(["0xB0", "0x0"], loanClub.LoanTermination.LoanTeam.Path);
        Assert.Equal("0x10", loanClub.LoanTermination.LoanTeam.Offset);
        Assert.Equal(["0xA8"], loanClub.LoanTermination.ParentTeam.Path);
        Assert.Equal("0x10", loanClub.LoanTermination.ParentTeam.Offset);
        Assert.NotNull(loanClub.Members);
        Assert.Equal("0x38", loanClub.Members!.List);
        Assert.Equal(2, loanClub.AlsoStoreAt?.Count);

        foreach (var (key, offset, type) in new[]
        {
            ("Loan.Start", "0x44", FieldType.FmDate),
            ("Loan.Expiry", "0x48", FieldType.FmDate),
            ("Loan.MonthlyFee", "0xCC", FieldType.I32),
            ("Loan.UnusedFee", "0xD0", FieldType.I32),
        })
        {
            Assert.True(playerFields.TryGetValue(key, out var f) && f.IsMapped, $"Expected Player.{key} to be mapped");
            Assert.Equal(offset, f.Offset);
            Assert.Equal(type, f.Type);
            Assert.Equal(["0xB0", "0x0"], f.Path);
        }

        var presets = new PresetLibrary(RepoFolder("presets"), Path.Combine(Path.GetTempPath(), "fmoe-none"));
        Assert.Contains(presets.Presets, p => p.Name == "Terminate loan");
    }

    [Fact]
    public void Terminate_loan_updates_memory_squads_selections_undo_and_chained_transfer()
    {
        var m = new FakeMemory().Map(Module, 0x1000).Map(Heap, 0x12000);
        const long SelectionVt = 0x8888;

        // Roots
        m.I64(Module + 0x800, Heap);          // Players vector
        m.I64(Module + 0x900, Heap + 0x100);  // Clubs array
        m.I64(Module + 0xA00, Heap + 0x200);  // Teams array

        nint p1 = Heap + 0x1400, p2 = Heap + 0x1800, p3 = Heap + 0x1C00;
        nint clubA = Heap + 0x2000, clubB = Heap + 0x2100, clubC = Heap + 0x2200, clubDonor = Heap + 0x2300;
        nint teamA = Heap + 0x3000, teamB = Heap + 0x3100, teamB2 = Heap + 0x3200, teamC = Heap + 0x3300, teamDonor = Heap + 0x3400;
        nint fullContract = Heap + 0x4000, secTable = Heap + 0x4200, loanContract = Heap + 0x4400;
        nint selB = Heap + 0x9000;

        m.I64(Heap, Heap + 0x500); m.I64(Heap + 8, Heap + 0x518);
        m.I64(Heap + 0x500, p1); m.I64(Heap + 0x508, p2); m.I64(Heap + 0x510, p3);
        m.I64(Heap + 0x100, Heap + 0x600); m.I32(Heap + 0x108, 4);
        m.I64(Heap + 0x600, clubA); m.I64(Heap + 0x608, clubB); m.I64(Heap + 0x610, clubC); m.I64(Heap + 0x618, clubDonor);
        m.I64(Heap + 0x200, Heap + 0x700); m.I32(Heap + 0x208, 5);
        m.I64(Heap + 0x700, teamA); m.I64(Heap + 0x708, teamB); m.I64(Heap + 0x710, teamB2);
        m.I64(Heap + 0x718, teamC); m.I64(Heap + 0x720, teamDonor);

        void Vector(nint at, nint storage, int capacity, params nint[] items)
        {
            for (var i = 0; i < items.Length; i++) m.I64(storage + i * 8, items[i]);
            m.I64(at, storage); m.I64(at + 8, storage + items.Length * 8); m.I64(at + 16, storage + capacity * 8);
        }

        List<nint> ReadVec(nint at)
        {
            var b = m.ReadPointer(at);
            var e = m.ReadPointer(at + 8);
            var res = new List<nint>();
            for (var ptr = b; ptr < e; ptr += 8) res.Add(m.ReadPointer(ptr));
            return res;
        }

        // Clubs and their team lists
        m.I32(clubA + 0xC, 10); Vector(clubA + 0x18, Heap + 0x5000, 2, teamA);
        m.I32(clubB + 0xC, 20); Vector(clubB + 0x18, Heap + 0x5100, 2, teamB, teamB2);
        m.I32(clubC + 0xC, 30); Vector(clubC + 0x18, Heap + 0x5200, 2, teamC);
        m.I32(clubDonor + 0xC, 40); Vector(clubDonor + 0x18, Heap + 0x5300, 2, teamDonor);

        // Teams: teamA is initially FULL (cap 1, holds p3) so returning p1 exercises donor swap with teamDonor!
        m.I32(teamA + 0xC, 100); m.I64(teamA + 0x30, clubA); Vector(teamA + 0x38, Heap + 0x6000, 1, p3);
        m.I32(teamB + 0xC, 200); m.I64(teamB + 0x30, clubB); Vector(teamB + 0x38, Heap + 0x6100, 4, p1, p2);
        m.I32(teamB2 + 0xC, 201); m.I64(teamB2 + 0x30, clubB); Vector(teamB2 + 0x38, Heap + 0x6200, 2);
        m.I32(teamC + 0xC, 300); m.I64(teamC + 0x30, clubC); Vector(teamC + 0x38, Heap + 0x6300, 4);
        m.I32(teamDonor + 0xC, 400); m.I64(teamDonor + 0x30, clubDonor); Vector(teamDonor + 0x38, Heap + 0x6400, 6);

        // Players: p1 (parent clubA, loaned to clubB), p2 (clubB teammate), p3 (clubA teammate)
        m.I32(p1 + 0x8, 42); m.I32(p1 + 0xC, 701);
        m.I64(p1 + 0xA8, fullContract);
        m.I64(p1 + 0xB0, secTable);
        m.I64(p1 - 0x158, teamB);
        m.I64(p1 - 0x150, teamB);

        m.I32(p2 + 0x8, 43); m.I32(p2 + 0xC, 702);
        m.I32(p3 + 0x8, 44); m.I32(p3 + 0xC, 703);

        m.I64(fullContract + 0x10, teamA);
        m.I64(fullContract + 0x18, teamA);
        m.Bytes(fullContract + 0x57, 0x02); // loan-listed bit on

        m.I64(secTable + 0x0, loanContract);
        m.I64(loanContract + 0x10, teamB);
        m.I16(loanContract + 0x44, 182); m.I16(loanContract + 0x46, 2026); // 2026-07-01 (dayBase 1)
        m.I16(loanContract + 0x48, 151); m.I16(loanContract + 0x4A, 2027); // 2027-05-31
        m.I32(loanContract + 0xCC, 50_000);
        m.I32(loanContract + 0xD0, 75_000);

        // Club B human selection containing p1 (42) and p2 (43)
        m.I64(selB, SelectionVt);
        Vector(selB + 0x8, Heap + 0x9400, 2, p1, p2);
        for (var i = 0; i < 26; i++) m.I32(selB + 0x28 + i * 4, unchecked((int)0xFFFFFFFF));
        m.I32(selB + 0x28, 42);
        m.I32(selB + 0x2C, 43);

        var members = new MemberListDef { List = "0x38", SiblingsPath = ["0x30"], Siblings = "0x18", Donors = "Team" };
        var def = new GameDefinition
        {
            DateDayBase = 1,
            Selections = new SelectionDef { Class = "Sel", List = "0x8", Slots = "0x28", Count = 26, PersonId = "0x8" },
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Clubs"] = new RootDef { ModuleOffset = "0x900", Deref = ["0x0"] },
                ["Teams"] = new RootDef { ModuleOffset = "0xA00", Deref = ["0x0"] },
            },
            Collections =
            {
                ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerRange, BeginOffset = "0x0", EndOffset = "0x8" },
                ["Club"] = new CollectionDef { Root = "Clubs", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
                ["Team"] = new CollectionDef { Root = "Teams", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
            },
            Structs =
            {
                ["Club"] = new() { ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 } },
                ["Team"] = new() { ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 } },
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Contract.Club"] = new FieldDef
                    {
                        Offset = "0x30",
                        Type = FieldType.EntityPtr,
                        Path = ["0xA8", "0x10"],
                        StoreAt = new FieldLocation { Path = ["0xA8"], Offset = "0x10" },
                        StoreTarget = ["0x18", "0x0"],
                        Members = members,
                        AlsoStoreAt =
                        [
                            new FieldLocation { Path = ["0xA8"], Offset = "0x18" },
                            new FieldLocation { Offset = "-0x158" },
                            new FieldLocation { Offset = "-0x150" },
                        ],
                    },
                    ["Contract.LoanListed"] = new FieldDef { Offset = "0x57", Path = ["0xA8"], Type = FieldType.Bool, Mask = "0x2" },
                    ["Loan.Club"] = new FieldDef
                    {
                        Offset = "0x30",
                        Type = FieldType.EntityPtr,
                        Path = ["0xB0", "0x0", "0x10"],
                        LoanTermination = new LoanTerminationDef(),
                        Members = members,
                        AlsoStoreAt =
                        [
                            new FieldLocation { Offset = "-0x158" },
                            new FieldLocation { Offset = "-0x150" },
                        ],
                    },
                    ["Loan.Start"] = new FieldDef { Offset = "0x44", Path = ["0xB0", "0x0"], Type = FieldType.FmDate },
                    ["Loan.Expiry"] = new FieldDef { Offset = "0x48", Path = ["0xB0", "0x0"], Type = FieldType.FmDate },
                    ["Loan.MonthlyFee"] = new FieldDef { Offset = "0xCC", Path = ["0xB0", "0x0"], Type = FieldType.I32 },
                    ["Loan.UnusedFee"] = new FieldDef { Offset = "0xD0", Path = ["0xB0", "0x0"], Type = FieldType.I32 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        db.UseMoveClasses((nint)SelectionVt, [selB], 0);
        using var session = new EditorSession(db);
        var player = db.Find(EntityKind.Player, 701)!;
        var targetClub = db.Find(EntityKind.Club, 30)!;

        // 1. Loan fields read properly and non-null reassignment of Loan.Club is refused.
        Assert.Equal(20, session.Read(player, "Loan.Club"));
        Assert.Equal(new DateOnly(2026, 7, 1), session.Read(player, "Loan.Start"));
        Assert.Equal(new DateOnly(2027, 5, 31), session.Read(player, "Loan.Expiry"));
        Assert.Equal(50_000L, session.Read(player, "Loan.MonthlyFee"));
        Assert.Equal(75_000L, session.Read(player, "Loan.UnusedFee"));
        Assert.NotNull(db.WriteProblem(player, "Loan.Club", targetClub.Id));
        Assert.Throws<NotSupportedException>(() => db.Write(player, "Loan.Club", targetClub.Id));

        // 2. Direct edits to Loan.Expiry / Loan.MonthlyFee save and undo cleanly.
        session.Set(player, "Loan.Expiry", new DateOnly(2027, 1, 15));
        session.Set(player, "Loan.MonthlyFee", 100_000L);
        Assert.Empty(session.Save());
        Assert.Equal(new DateOnly(2027, 1, 15), db.Read(player, "Loan.Expiry"));
        Assert.Equal(100_000L, db.Read(player, "Loan.MonthlyFee"));
        session.UndoLastSave();
        Assert.Equal(new DateOnly(2027, 5, 31), db.Read(player, "Loan.Expiry"));
        Assert.Equal(50_000L, db.Read(player, "Loan.MonthlyFee"));

        // 3. TerminateLoan via preset / service updates slot 0, squad vectors, -0x158/-0x150, selection, and LoanListed.
        Assert.True(session.Transfers.CanTerminateLoan);
        Assert.True(session.Transfers.IsOnLoan(player));
        Assert.Contains("loan", session.Transfers.Problem(new TransferRequest(player, targetClub)));

        var presets = new PresetLibrary(RepoFolder("presets"), Path.Combine(Path.GetTempPath(), "fmoe-none"));
        var res = PresetEngine.Apply(session, presets.Presets.Single(p => p.Name == "Terminate loan"), [player]);
        Assert.True(res.Changes >= 1);
        Assert.Empty(session.Save());

        Assert.Equal(0, m.ReadPointer(secTable + 0x0));
        Assert.Equal(teamA, m.ReadPointer(p1 - 0x158));
        Assert.Equal(teamA, m.ReadPointer(p1 - 0x150));
        Assert.DoesNotContain(p1, ReadVec(teamB + 0x38));
        Assert.Contains(p2, ReadVec(teamB + 0x38));
        Assert.Contains(p1, ReadVec(teamA + 0x38));
        Assert.Contains(p3, ReadVec(teamA + 0x38));
        Assert.Equal(uint.MaxValue, m.ReadUInt32(selB + 0x28));
        Assert.Equal(43u, m.ReadUInt32(selB + 0x2C));
        Assert.Null(session.TryRead(player, "Loan.Club"));
        Assert.Equal(false, session.Read(player, "Contract.LoanListed"));

        // 4. UndoLastSave reverts EVERY byte back to the active loan state.
        session.UndoLastSave();
        Assert.Equal(loanContract, m.ReadPointer(secTable + 0x0));
        Assert.Equal(teamB, m.ReadPointer(p1 - 0x158));
        Assert.Equal(teamB, m.ReadPointer(p1 - 0x150));
        Assert.Contains(p1, ReadVec(teamB + 0x38));
        Assert.DoesNotContain(p1, ReadVec(teamA + 0x38));
        Assert.Equal(42u, m.ReadUInt32(selB + 0x28));
        Assert.Equal(20, session.TryRead(player, "Loan.Club"));

        // 5. Staging TerminateLoan + Transfer to Club C in ONE Save batch applies Loan.Club first, then Contract.Club!
        session.Transfers.TerminateLoan(player);
        Assert.Null(session.Transfers.Problem(new TransferRequest(player, targetClub)));
        Assert.Equal(TransferOutcome.Done, session.Transfers.Transfer(new TransferRequest(player, targetClub)));
        Assert.Empty(session.Save());

        Assert.Equal(0, m.ReadPointer(secTable + 0x0));
        Assert.Equal(teamC, m.ReadPointer(fullContract + 0x10));
        Assert.Equal(teamC, m.ReadPointer(p1 - 0x158));
        Assert.Equal(teamC, m.ReadPointer(p1 - 0x150));
        Assert.DoesNotContain(p1, ReadVec(teamB + 0x38));
        Assert.DoesNotContain(p1, ReadVec(teamA + 0x38));
        Assert.Contains(p1, ReadVec(teamC + 0x38));
    }

    private sealed class FakeRemoteMemory(FakeMemory inner, Func<byte[], byte[], RemoteCallResult> onExecute) : IMemoryAccess, IRemoteCodeExecutor
    {
        public bool CanExecuteRemoteCode { get; set; } = true;
        public bool Read(nint address, Span<byte> buffer) => inner.Read(address, buffer);
        public bool Write(nint address, ReadOnlySpan<byte> data) => inner.Write(address, data);
        public IEnumerable<MemoryRegion> Regions() => inner.Regions();
        public RemoteCallResult ExecuteRemoteStub(ReadOnlySpan<byte> paramBlock, ReadOnlySpan<byte> code, TimeSpan timeout) =>
            onExecute(paramBlock.ToArray(), code.ToArray());
    }

    [Fact]
    public void Native_transfer_definition_pattern_resolver_stub_and_post_sync_work()
    {
        // 1. Verify fm27-27.0.1.json nativeTransfer definition.
        var fm27 = GameDefinition.Load(Path.Combine(RepoFolder("definitions"), "fm27-27.0.1.json"));
        Assert.NotNull(fm27.NativeTransfer);
        var nt = fm27.NativeTransfer!;
        Assert.Equal("game_plugin::action_ui_handler_helper::PERSON_IMMEDIATE_TRANSFER_ACTION_UI_HANDLER_SERVER", nt.HandlerClass);
        Assert.Equal(7, nt.HandlerSlot);
        Assert.Equal(12, nt.CallOpcodeOffset);
        Assert.Equal("0x678", nt.PlayerCastSlot);
        Assert.Equal("0x698", nt.ActorCastSlot);

        // 2. Verify RTTI vtable slot -> E8 call pattern resolution.
        var raw = new FakeMemory().Map(Module, 0x4000).Map(Heap, 0x10000);
        nint handlerVt = Module + 0x2000;
        nint handlerFn = Module + 0x1000;
        nint targetFn = Module + 0x1800;
        raw.I64(handlerVt + 7 * 8, handlerFn);
        byte[] patternPrefix = [0x90, 0x90, 0x4C, 0x89, 0xF1, 0x4C, 0x89, 0xFA, 0x49, 0x89, 0xF8, 0x41, 0x89, 0xC1, 0xE8];
        raw.Bytes(handlerFn + 0x20, patternPrefix);
        var relDisp = (int)(targetFn - (handlerFn + 0x20 + patternPrefix.Length + 4));
        raw.I32(handlerFn + 0x20 + patternPrefix.Length, relDisp);

        Assert.Equal(targetFn, LiveDatabase.ResolveNativeTransferFromVtable(raw, Module, 0x4000, handlerVt, nt));
        // Corrupted opcode refuses cleanly (returns 0).
        raw.Bytes(handlerFn + 0x20 + 14, 0x90);
        Assert.Equal(0, LiveDatabase.ResolveNativeTransferFromVtable(raw, Module, 0x4000, handlerVt, nt));

        // 3. Verify x64 trampoline stub layout and parameter block serialization.
        var stub = LiveDatabase.BuildNativeTransferStub();
        Assert.Equal(0x62, stub.Length);
        Assert.Equal(new byte[] { 0x53, 0x56, 0x57, 0x48, 0x83, 0xEC, 0x20 }, stub[..7]);
        Assert.Equal(0x34, stub[0x22]); // jmp +0x34 from 0x23 -> 0x57
        Assert.Equal(0x18, stub[0x3E]); // jmp +0x18 from 0x3F -> 0x57
        Assert.Equal(0xC3, stub[^1]);   // ret

        // 4. Full fake-memory LiveDatabase native transfer with active human manager selection, loan flush & post-sync.
        nint p1 = Heap + 0x1400, hProfile = Heap + 0x1800, hReal = Heap + 0x1C00;
        nint clubA = Heap + 0x2000, clubB = Heap + 0x2100, clubL = Heap + 0x2200;
        nint teamA = Heap + 0x3000, teamB = Heap + 0x3100, teamL = Heap + 0x3200;
        nint cPlayer = Heap + 0x4000, cHuman = Heap + 0x4200, secTable = Heap + 0x4400, loanContract = Heap + 0x4600;

        raw.I64(Module + 0x800, Heap);
        raw.I64(Module + 0x880, Heap + 0x080);
        raw.I64(Module + 0x900, Heap + 0x100);
        raw.I64(Module + 0xA00, Heap + 0x200);

        raw.I64(Heap, Heap + 0x500); raw.I64(Heap + 8, Heap + 0x508); raw.I64(Heap + 0x500, p1);
        raw.I64(Heap + 0x080, Heap + 0x580); raw.I32(Heap + 0x088, 2);
        raw.I64(Heap + 0x580, hProfile); raw.I64(Heap + 0x588, hReal);
        raw.I64(Heap + 0x100, Heap + 0x600); raw.I32(Heap + 0x108, 3);
        raw.I64(Heap + 0x600, clubA); raw.I64(Heap + 0x608, clubB); raw.I64(Heap + 0x610, clubL);
        raw.I64(Heap + 0x200, Heap + 0x700); raw.I32(Heap + 0x208, 3);
        raw.I64(Heap + 0x700, teamA); raw.I64(Heap + 0x708, teamB); raw.I64(Heap + 0x710, teamL);

        void Vec(nint at, nint storage, int cap, params nint[] items)
        {
            for (var i = 0; i < items.Length; i++) raw.I64(storage + i * 8, items[i]);
            raw.I64(at, storage); raw.I64(at + 8, storage + items.Length * 8); raw.I64(at + 16, storage + cap * 8);
        }

        raw.I32(clubA + 0xC, 10); Vec(clubA + 0x18, Heap + 0x5000, 2, teamA);
        raw.I32(clubB + 0xC, 20); Vec(clubB + 0x18, Heap + 0x5100, 2, teamB);
        raw.I32(clubL + 0xC, 30); Vec(clubL + 0x18, Heap + 0x5200, 2, teamL);
        raw.I32(teamA + 0xC, 100); raw.I64(teamA + 0x30, clubA); Vec(teamA + 0x38, Heap + 0x6000, 4);
        raw.I32(teamB + 0xC, 200); raw.I64(teamB + 0x30, clubB); Vec(teamB + 0x38, Heap + 0x6100, 4);
        raw.I32(teamL + 0xC, 300); raw.I64(teamL + 0x30, clubL); Vec(teamL + 0x38, Heap + 0x6200, 4, p1);

        // p1 starts owned by clubA and out on loan at clubL
        raw.I32(p1 + 0xC, 701); raw.I64(p1 + 0xA8, cPlayer); raw.I64(p1 + 0xB0, secTable);
        raw.I64(p1 - 0x158, teamL); raw.I64(p1 - 0x150, teamL);
        raw.I64(cPlayer + 0x10, teamA); raw.I32(cPlayer + 0x20, 40_000);
        raw.I16(cPlayer + 0x48, 181); raw.I16(cPlayer + 0x4A, 2028);
        raw.I64(secTable + 0x0, loanContract); raw.I64(loanContract + 0x10, teamL);

        // Two human managers: hProfile (clubless online copy) and hReal (manages clubA)
        raw.I32(hProfile + 0xC, 901); raw.I64(hProfile + 0xA8, 0);
        raw.I32(hReal + 0xC, 902); raw.I64(hReal + 0xA8, cHuman); raw.I64(cHuman + 0x10, teamA);

        byte[]? capturedParams = null;
        var loanWasClearedBeforeEngine = false;
        uint nextStubResult = LiveDatabase.NativeTransferSuccessCode;
        var remoteMem = new FakeRemoteMemory(raw, (pBlock, code) =>
        {
            capturedParams = pBlock;
            loanWasClearedBeforeEngine = raw.ReadPointer(secTable + 0x0) == 0;
            var outBlock = (byte[])pBlock.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(outBlock.AsSpan(0x2C), (int)nextStubResult);
            if (nextStubResult == LiveDatabase.NativeTransferSuccessCode)
            {
                // Simulate engine moving player's contract to buyingTeam (teamB).
                raw.I64(cPlayer + 0x10, teamB);
            }
            return new RemoteCallResult(true, nextStubResult, outBlock);
        });

        var members = new MemberListDef { List = "0x38", SiblingsPath = ["0x30"], Siblings = "0x18", Donors = "Team" };
        var def = new GameDefinition
        {
            DateDayBase = 1,
            NativeTransfer = nt,
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Staff"] = new RootDef { ModuleOffset = "0x880", Deref = ["0x0"] },
                ["Clubs"] = new RootDef { ModuleOffset = "0x900", Deref = ["0x0"] },
                ["Teams"] = new RootDef { ModuleOffset = "0xA00", Deref = ["0x0"] },
            },
            Collections =
            {
                ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerRange, BeginOffset = "0x0", EndOffset = "0x8" },
                ["Staff"] = new CollectionDef { Root = "Staff", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
                ["Club"] = new CollectionDef { Root = "Clubs", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
                ["Team"] = new CollectionDef { Root = "Teams", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
            },
            Structs =
            {
                ["Club"] = new() { ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 } },
                ["Team"] = new() { ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 } },
                ["Staff"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Contract.Club"] = new FieldDef { Offset = "0x30", Path = ["0xA8", "0x10"], Type = FieldType.EntityPtr, ReadOnly = true },
                },
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Contract.Club"] = new FieldDef { Offset = "0x30", Path = ["0xA8", "0x10"], Type = FieldType.EntityPtr, ReadOnly = true },
                    ["Contract.Wage"] = new FieldDef { Offset = "0x20", Path = ["0xA8"], Type = FieldType.I32 },
                    ["Contract.Expiry"] = new FieldDef { Offset = "0x48", Path = ["0xA8"], Type = FieldType.FmDate },
                    ["Loan.Club"] = new FieldDef
                    {
                        Offset = "0x30",
                        Path = ["0xB0", "0x0", "0x10"],
                        Type = FieldType.EntityPtr,
                        LoanTermination = new LoanTerminationDef(),
                        Members = members,
                        AlsoStoreAt = [new FieldLocation { Offset = "-0x158" }, new FieldLocation { Offset = "-0x150" }],
                    },
                },
            },
        };

        using var db = new LiveDatabase(remoteMem, def, Module, 0x4000, "test");
        var humanProfile = db.Find(EntityKind.Staff, 901)!;
        var humanReal = db.Find(EntityKind.Staff, 902)!;
        db.UseNativeTransferFunction(targetFn, [humanProfile, humanReal]);

        using var session = new EditorSession(db);
        var player = db.Find(EntityKind.Player, 701)!;
        var buyer = db.Find(EntityKind.Club, 20)!;

        Assert.True(session.Transfers.CanUseInGameEngine);
        // Blocked while still out on loan.
        Assert.Contains("loan", session.Transfers.Problem(new TransferRequest(player, buyer) { Fee = 58_000_000, UseInGameEngine = true }));

        // Stage TerminateLoan (without saving yet), then run native engine transfer: loan must flush first!
        session.Transfers.TerminateLoan(player);
        var req = new TransferRequest(player, buyer)
        {
            Fee = 58_000_000,
            Wage = 120_000,
            ContractExpiry = new DateOnly(2030, 6, 30),
            UseInGameEngine = true,
        };
        Assert.Null(session.Transfers.Problem(req));
        var outcome = session.Transfers.Transfer(req);
        Assert.Equal(TransferOutcome.ExecutedInGame, outcome);
        Assert.True(loanWasClearedBeforeEngine);
        Assert.NotNull(capturedParams);
        Assert.Equal(teamB, (nint)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(capturedParams!.AsSpan(0x00)));
        Assert.Equal(p1, (nint)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(capturedParams.AsSpan(0x08)));
        Assert.Equal(hReal, (nint)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(capturedParams.AsSpan(0x10)));
        Assert.Equal(targetFn, (nint)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(capturedParams.AsSpan(0x18)));
        Assert.Equal(58_000_000, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(capturedParams.AsSpan(0x20)));
        Assert.Equal(0x678, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(capturedParams.AsSpan(0x24)));
        Assert.Equal(0x698, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(capturedParams.AsSpan(0x28)));
        // Post-transfer contract sync wrote Wage & Expiry directly and left 0 staged changes.
        Assert.Equal(20, db.Read(player, "Contract.Club"));
        Assert.Equal(120_000L, db.Read(player, "Contract.Wage"));
        Assert.Equal(new DateOnly(2030, 6, 30), db.Read(player, "Contract.Expiry"));
        Assert.Equal(0, session.Changes.Count);

        // Error codes (e.g., player cast null = 1) surface as InvalidOperationException.
        var clubAEnt = db.Find(EntityKind.Club, 10)!;
        nextStubResult = 1;
        Assert.Throws<InvalidOperationException>(() =>
            session.Transfers.Transfer(new TransferRequest(player, clubAEnt) { Fee = 1_000_000, UseInGameEngine = true }));

        // Disabling remote execution capability disables CanUseInGameEngine cleanly.
        remoteMem.CanExecuteRemoteCode = false;
        Assert.False(session.Transfers.CanUseInGameEngine);
    }

    [Fact]
    public void Native_player_actions_2hop_resolver_stub_and_squad_execution_work()
    {
        // 1. Verify fm27-27.0.1.json contains all three nativeActions definitions.
        var fm27 = GameDefinition.Load(Path.Combine(RepoFolder("definitions"), "fm27-27.0.1.json"));
        Assert.NotNull(fm27.NativeActions);
        Assert.True(fm27.NativeActions!.ContainsKey("RemoveInjuries"));
        Assert.True(fm27.NativeActions.ContainsKey("RemoveUnhappiness"));
        Assert.True(fm27.NativeActions.ContainsKey("RemoveBans"));

        // 2. Verify 2-hop ResolveNativeActionFromVtable (vtable[7] -> helper -> engine fn) & 52-byte stub.
        var mem = new FakeMemory().Map(Module, 0x4000, writable: false).Map(Heap, 0x4000);
        nint vt = Module + 0x100;
        nint slot7 = Module + 0x300;
        nint helper = Module + 0x600;
        nint engineFn = Module + 0x1200;
        mem.I64(vt + 7 * 8, slot7);
        var rel1 = (int)(helper - (slot7 + 0x10 + 3 + 5));
        var rel2 = (int)(engineFn - (helper + 0x30 + 3 + 5));
        mem.Bytes(slot7 + 0x10, 0x4C, 0x89, 0xC1, 0xE8, (byte)rel1, (byte)(rel1 >> 8), (byte)(rel1 >> 16), (byte)(rel1 >> 24));
        mem.Bytes(helper + 0x30, 0x4C, 0x89, 0xF9, 0xE8, (byte)rel2, (byte)(rel2 >> 8), (byte)(rel2 >> 16), (byte)(rel2 >> 24));

        var resolved = LiveDatabase.ResolveNativeActionFromVtable(mem, Module, 0x4000, vt, fm27.NativeActions["RemoveInjuries"]);
        Assert.Equal(engineFn, resolved);

        var stub = LiveDatabase.BuildNativePlayerActionStub();
        Assert.Equal(52, stub.Length);
        Assert.Equal(0x53, stub[0]);  // push rbx
        Assert.Equal(0xC3, stub[^1]); // ret

        // 3. Verify live single-player and squad-wide native action execution (skipping non-injured players in squad mode).
        var executedPersons = new List<nint>();
        var remoteMem = new FakeRemoteMemory(mem, (paramBlock, _) =>
        {
            var person = (nint)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(paramBlock.AsSpan(0x00));
            executedPersons.Add(person);
            var outBlock = (byte[])paramBlock.Clone();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(outBlock.AsSpan(0x14), (int)LiveDatabase.NativeActionSuccessCode);
            return new RemoteCallResult(true, LiveDatabase.NativeActionSuccessCode, outBlock);
        });

        nint club = Heap + 0x200;
        nint pInj = Heap + 0x600;
        nint pFit = Heap + 0x900;
        nint injHolder = Heap + 0xC00;
        nint injVecData = Heap + 0xD00;
        nint injElem = Heap + 0xE00;
        nint contractInj = Heap + 0xF00;
        nint contractFit = Heap + 0x1000;
        nint team = Heap + 0x1100;

        mem.I64(Module + 0x800, Heap);
        mem.I64(Heap, Heap + 0x80);
        mem.I32(Heap + 8, 2);
        mem.I64(Heap + 0x80, pInj);
        mem.I64(Heap + 0x88, pFit);

        mem.I64(Module + 0x810, Heap + 0x20);
        mem.I64(Heap + 0x20, Heap + 0x90);
        mem.I32(Heap + 0x28, 1);
        mem.I64(Heap + 0x90, club);

        mem.I32(club + 0xC, 1);
        mem.I64(team + 0x30, club);
        mem.I32(pInj + 0xC, 101);
        mem.I64(pInj + 0xA8, contractInj);
        mem.I64(contractInj + 0x10, team);
        mem.I64(pInj - 0x190, injHolder);
        mem.I64(injHolder + 0x0, injVecData);
        mem.I64(injHolder + 0x8, injVecData + 8);
        mem.I64(injVecData, injElem);
        mem.I32(injElem + 0x28, 14); // 14 days injured

        mem.I32(pFit + 0xC, 102);
        mem.I64(pFit + 0xA8, contractFit);
        mem.I64(contractFit + 0x10, team);

        var def = new GameDefinition
        {
            Roots =
            {
                ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] },
                ["Clubs"] = new RootDef { ModuleOffset = "0x810", Deref = ["0x0"] },
            },
            Collections =
            {
                ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
                ["Club"] = new CollectionDef { Root = "Clubs", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
            },
            Structs =
            {
                ["Club"] = new() { ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 } },
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["Contract.Club"] = new FieldDef { Offset = "0x30", Path = ["0xA8", "0x10"], Type = FieldType.EntityPtr },
                    ["IsInjured"] = new FieldDef { Offset = "0x0", Path = ["-0x190"], Type = FieldType.ListFlag, ElementOffset = "0x28", ElementBytes = 4 },
                },
            },
        };

        using var db = new LiveDatabase(remoteMem, def, Module, 0x4000, "test");
        db.UseNativeActionFunction(NativePlayerAction.RemoveInjuries, engineFn);
        using var session = new EditorSession(db);

        var clubEnt = db.Find(EntityKind.Club, 1)!;
        var res = session.RunQuickAction(clubEnt, NativePlayerAction.RemoveInjuries);
        Assert.True(res.UsedNativeEngine);
        Assert.Equal(1, res.AffectedCount);
        Assert.Equal([pInj], executedPersons);

        // 4. Graceful DemoDatabase fallback via RunQuickAction stages & saves cleanly.
        using var demo = new DemoDatabase();
        using var demoSession = new EditorSession(demo);
        var injuredDemo = demoSession.GetAll(EntityKind.Player).First(p => demoSession.TryRead(p, "IsInjured") is true);
        var demoRes = demoSession.RunQuickAction(injuredDemo, NativePlayerAction.RemoveInjuries, saveImmediately: true);
        Assert.False(demoRes.UsedNativeEngine);
        Assert.Equal(1, demoRes.AffectedCount);
        Assert.Equal(false, demo.Read(injuredDemo, "IsInjured"));
        Assert.Equal(10000, demo.Read(injuredDemo, "Condition"));
    }

    [Fact]
    public void Staff_move_and_send_on_loan_work_in_TransferService()
    {
        using var demo = new DemoDatabase();
        using var session = new EditorSession(demo);

        // 1. Staff transfer with Save + Undo
        Assert.True(session.Transfers.CanTransferStaff);
        var staff = session.GetAll(EntityKind.Staff).First(s => session.TryRead(s, "Contract.Club") is int);
        var origClubId = (int)session.Read(staff, "Contract.Club")!;
        var destClub = session.GetAll(EntityKind.Club).First(c => c.Id != origClubId);
        Assert.True(session.Transfers.CanTransferEntity(staff));
        Assert.Contains("only available for players", session.Transfers.Problem(new TransferRequest(staff, destClub) { UseInGameEngine = true }));

        var moveReq = new TransferRequest(staff, destClub) { Wage = 25_000 };
        Assert.Null(session.Transfers.Problem(moveReq));
        Assert.Equal(TransferOutcome.Done, session.Transfers.Transfer(moveReq));
        Assert.Empty(session.Save());
        Assert.Equal(destClub.Id, demo.Read(staff, "Contract.Club"));
        Assert.Equal(25_000L, demo.Read(staff, "Contract.Wage"));
        session.UndoLastSave();
        Assert.Equal(origClubId, demo.Read(staff, "Contract.Club"));

        // 2. Send on loan guards + execution + Undo
        Assert.True(session.Transfers.CanCreateLoan);
        var freeAgent = session.GetAll(EntityKind.Player).First(p => session.TryRead(p, "Contract.Club") is null);
        Assert.Contains("Free agents", session.Transfers.SendOnLoanProblem(new LoanRequest(freeAgent, destClub)));

        var player = session.GetAll(EntityKind.Player).First(p => session.TryRead(p, "Contract.Club") is int && session.TryRead(p, "Loan.Club") is null);
        var parentId = (int)session.Read(player, "Contract.Club")!;
        var parentClub = demo.Find(EntityKind.Club, parentId)!;
        var loanClub = session.GetAll(EntityKind.Club).First(c => c.Id != parentId);
        Assert.Contains("own parent club", session.Transfers.SendOnLoanProblem(new LoanRequest(player, parentClub)));

        var expiry = new DateOnly(2027, 5, 31);
        var loanReq = new LoanRequest(player, loanClub) { Expiry = expiry, MonthlyFee = 120_000, UnusedFee = 180_000 };
        Assert.Null(session.Transfers.SendOnLoanProblem(loanReq));
        Assert.True(session.Transfers.SendOnLoan(loanReq) >= 4);
        Assert.Empty(session.Save());
        Assert.Equal(loanClub.Id, demo.Read(player, "Loan.Club"));
        Assert.Equal(expiry, demo.Read(player, "Loan.Expiry"));
        Assert.Equal(120_000L, demo.Read(player, "Loan.MonthlyFee"));
        Assert.Equal(180_000L, demo.Read(player, "Loan.UnusedFee"));

        session.UndoLastSave();
        Assert.Null(demo.Read(player, "Loan.Club"));
    }

    [Fact]
    public void Player_traits_64bit_catalog_conflicts_and_u64_live_memory_roundtrip_work()
    {
        // 1. All 61 FM27 traits have unique bits in 0..63 and skip unused 48, 49, 53.
        Assert.Equal(61, PlayerTraitsCatalog.All.Count);
        Assert.Equal(61, PlayerTraitsCatalog.All.Select(t => t.Bit).Distinct().Count());
        Assert.False(PlayerTraitsCatalog.ByBit.ContainsKey(48));
        Assert.False(PlayerTraitsCatalog.ByBit.ContainsKey(49));
        Assert.False(PlayerTraitsCatalog.ByBit.ContainsKey(53));
        Assert.Equal("Plays Ball With Feet", PlayerTraitsCatalog.ByBit[63].Name);

        // 2. Conflict auto-clearing works for mutually exclusive pairs.
        var mask = PlayerTraitsCatalog.Toggle(0UL, 0, true); // Runs With Ball Down Left
        mask = PlayerTraitsCatalog.Toggle(mask, 1, true, clearConflicts: true); // Runs With Ball Down Right
        Assert.Equal(1UL << 1, mask);
        mask = PlayerTraitsCatalog.Toggle(mask, 37, true); // Dives Into Tackles
        mask = PlayerTraitsCatalog.Toggle(mask, 38, true, clearConflicts: true); // Does Not Dive Into Tackles
        Assert.Equal((1UL << 1) | (1UL << 38), mask);

        // 3. Exact 64-bit u64 read/write on LiveDatabase preserves high bit 63 (beyond double's 53-bit mantissa!).
        var m = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x2000);
        nint p = Heap + 0x200;
        m.I64(Module + 0x800, Heap);
        m.I64(Heap, Heap + 0x80);
        m.I32(Heap + 8, 1);
        m.I64(Heap + 0x80, p);
        m.I32(p + 0xC, 55);
        ulong initial = (1UL << 63) | (1UL << 57) | (1UL << 10) | (1UL << 0);
        m.I64(p + 0xC0, unchecked((long)initial));

        var def = new GameDefinition
        {
            Roots = { ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["PreferredMoves"] = new FieldDef { Offset = "0xC0", Type = FieldType.U64 },
                },
            },
        };

        using var db = new LiveDatabase(m, def, Module, 0x1000, "test");
        using var session = new EditorSession(db);
        var player = Assert.Single(db.GetAll(EntityKind.Player));
        Assert.Equal(initial, db.Read(player, "PreferredMoves"));

        ulong updated = (1UL << 63) | (1UL << 62) | (1UL << 7);
        session.Set(player, "PreferredMoves", updated);
        Assert.Empty(session.Save());
        Assert.Equal(updated, db.Read(player, "PreferredMoves"));

        // 4. EditRecipe JSON roundtrip preserves bit 63 without double precision loss.
        var recipe = EditRecipe.FromSession(session, "TraitsTest");
        var tmp = Path.Combine(Path.GetTempPath(), $"recipe-u64-{Guid.NewGuid():N}.json");
        try
        {
            recipe.Save(tmp);
            var loaded = EditRecipe.Load(tmp);
            session.Set(player, "PreferredMoves", 0UL);
            session.Save();
            var (applied, skipped) = loaded.ApplyTo(session);
            Assert.Equal(1, applied);
            Assert.Equal(0, skipped);
            Assert.Equal(updated, session.Read(player, "PreferredMoves"));
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public void Radar_profile_computes_8_axes_for_outfield_and_goalkeepers()
    {
        using var demo = new DemoDatabase();
        using var session = new EditorSession(demo);
        var outfield = session.GetAll(EntityKind.Player).First(p => Convert.ToInt32(session.Read(p, "Pos.GK")) < 10);
        var keeper = session.GetAll(EntityKind.Player).First(p => Convert.ToInt32(session.Read(p, "Pos.GK")) >= 15);

        var outRadar = PlayerScouting.ComputeRadar(session, outfield);
        Assert.NotNull(outRadar);
        Assert.False(outRadar!.IsGoalkeeper);
        Assert.Equal(8, outRadar.Axes.Count);
        Assert.Equal("Attacking", outRadar.Axes[0].Label);
        Assert.All(outRadar.Axes, a => Assert.InRange(a.Value, 1, 20));

        var gkRadar = PlayerScouting.ComputeRadar(session, keeper);
        Assert.NotNull(gkRadar);
        Assert.True(gkRadar!.IsGoalkeeper);
        Assert.Equal(8, gkRadar.Axes.Count);
        Assert.Equal("Shot Stop", gkRadar.Axes[0].Label);

        // Comparing outfield vs GK with forceGoalkeeper aligns axis labels cleanly.
        var aligned = PlayerScouting.ComputeRadar(session, keeper, forceGoalkeeper: false);
        Assert.NotNull(aligned);
        Assert.Equal(outRadar.Axes.Select(a => a.Label), aligned!.Axes.Select(a => a.Label));
    }

    [Fact]
    public void Fm27_27_2_0_build_is_verified_exact_match()
    {
        var library = DefinitionLibrary.LoadFolder(RepoFolder("definitions"));
        var def = library.Match("27.2.0+2531741");
        Assert.NotNull(def);
        Assert.True(DefinitionLibrary.IsExactMatch(def!, "27.2.0+2531741"));
        Assert.False(DefinitionLibrary.IsExactMatch(def!, "27.9.9+9999999"));
    }

    [Fact]
    public void LiveDatabase_safe_unlock_allows_unverified_build_after_sanity_pass_and_blocks_failed_sanity()
    {
        // Case 1: Plausible player on an unverified minor patch -> VerifySanity passes -> CanUnlockReadOnly becomes true.
        var goodMem = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x2000);
        nint pGood = Heap + 0x200;
        goodMem.I64(Module + 0x800, Heap);
        goodMem.I64(Heap, Heap + 0x80);
        goodMem.I32(Heap + 8, 1);
        goodMem.I64(Heap + 0x80, pGood);
        goodMem.I32(pGood + 0xC, 42);
        goodMem.I16(pGood + 0x10, 145); // CA
        goodMem.I16(pGood + 0x12, 165); // PA
        goodMem.Bytes(pGood + 0x14, 80); // Pace = 16 * 5

        var def = new GameDefinition
        {
            Roots = { ["People"] = new RootDef { ModuleOffset = "0x800", Deref = ["0x0"] } },
            Collections = { ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" } },
            Structs =
            {
                ["Player"] = new()
                {
                    ["Id"] = new FieldDef { Offset = "0xC", Type = FieldType.I32 },
                    ["CurrentAbility"] = new FieldDef { Offset = "0x10", Type = FieldType.I16 },
                    ["PotentialAbility"] = new FieldDef { Offset = "0x12", Type = FieldType.I16 },
                    ["Attr.Pace"] = new FieldDef { Offset = "0x14", Type = FieldType.U8, Scale = 5 },
                },
            },
        };

        using (var db = new LiveDatabase(goodMem, def, Module, 0x1000, "unverified-good"))
        {
            db.SetReadOnly("Unverified minor build");
            Assert.True(db.IsReadOnly);
            Assert.False(db.CanUnlockReadOnly); // cannot unlock before VerifySanity runs

            Assert.True(db.VerifySanity());
            Assert.True(db.SanityCheckPassed);
            Assert.False(db.SanityCheckFailed);
            Assert.True(db.CanUnlockReadOnly);

            var player = Assert.Single(db.GetAll(EntityKind.Player));
            Assert.Throws<NotSupportedException>(() => db.Write(player, "CurrentAbility", 150));

            Assert.True(db.UnlockReadOnly());
            Assert.False(db.IsReadOnly);
            Assert.Null(db.ReadOnlyReason);
            Assert.False(db.CanUnlockReadOnly);
            db.Write(player, "CurrentAbility", 150);
            Assert.Equal(150, db.Read(player, "CurrentAbility"));
        }

        // Case 2: Implausible player (shifted offsets) -> VerifySanity fails -> UnlockReadOnly is permanently refused.
        var badMem = new FakeMemory().Map(Module, 0x1000, writable: false).Map(Heap, 0x2000);
        nint pBad = Heap + 0x200;
        badMem.I64(Module + 0x800, Heap);
        badMem.I64(Heap, Heap + 0x80);
        badMem.I32(Heap + 8, 1);
        badMem.I64(Heap + 0x80, pBad);
        badMem.I32(pBad + 0xC, 99);
        badMem.I16(pBad + 0x10, 999); // implausible CA
        badMem.I16(pBad + 0x12, 999);
        badMem.Bytes(pBad + 0x14, 250);

        using (var db = new LiveDatabase(badMem, def, Module, 0x1000, "unverified-bad"))
        {
            db.SetReadOnly("Unverified minor build");
            Assert.False(db.VerifySanity());
            Assert.True(db.IsReadOnly);
            Assert.True(db.SanityCheckFailed);
            Assert.False(db.SanityCheckPassed);
            Assert.False(db.CanUnlockReadOnly);
            Assert.False(db.UnlockReadOnly());
            Assert.True(db.IsReadOnly);
            var player = Assert.Single(db.GetAll(EntityKind.Player));
            Assert.Throws<NotSupportedException>(() => db.Write(player, "CurrentAbility", 150));
        }
    }

    [Fact]
    public void PlayerScouting_key_attributes_for_position_returns_expected_keys()
    {
        using var demo = new DemoDatabase();
        using var session = new EditorSession(demo);

        Assert.Empty(PlayerScouting.KeyAttributesForPosition(session, "All"));
        Assert.Empty(PlayerScouting.KeyAttributesForPosition(session, null));

        var st = PlayerScouting.KeyAttributesForPosition(session, "ST");
        Assert.Equal(10, st.Count);
        Assert.Contains("Attr.Finishing", st);
        Assert.Contains("Attr.Acceleration", st);
        Assert.DoesNotContain("Attr.Reflexes", st);

        var dc = PlayerScouting.KeyAttributesForPosition(session, "Pos.DC");
        Assert.Contains("Attr.Tackling", dc);
        Assert.Contains("Attr.JumpingReach", dc);

        var gk = PlayerScouting.KeyAttributesForPosition(session, "GK");
        Assert.Contains("Attr.Reflexes", gk);
        Assert.Contains("Attr.Handling", gk);
    }
}
