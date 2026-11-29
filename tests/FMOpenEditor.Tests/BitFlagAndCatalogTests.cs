using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Diagnostics;
using FMOpenEditor.Core.Editing;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;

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
}
