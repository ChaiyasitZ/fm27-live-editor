using FMOpenEditor.Core.Data;
using FMOpenEditor.Core.Definitions;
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
                ["Player"] = new CollectionDef { Root = "People", Layout = CollectionLayout.PointerArray, CountOffset = "0x8" },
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
}
