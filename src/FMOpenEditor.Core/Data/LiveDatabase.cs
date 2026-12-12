using System.Buffers.Binary;
using System.Text;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Research;

namespace FMOpenEditor.Core.Data;

/// <summary>Reads and writes a running game's memory, driven entirely by a <see cref="GameDefinition"/>.</summary>
public sealed partial class LiveDatabase : IGameDatabase, IPatchJournal
{
    private readonly IMemoryAccess _memory;
    private readonly GameDefinition _def;
    private readonly nint _moduleBase;
    private readonly long _moduleSize;
    private readonly IDisposable? _owner;

    private readonly Dictionary<string, nint> _roots = [];
    private sealed class DatabaseSnapshot
    {
        public static readonly DatabaseSnapshot Empty = new();
        public Dictionary<EntityKind, List<Entity>> Entities { get; init; } = [];
        public Dictionary<EntityKind, Dictionary<int, Entity>> ById { get; init; } = [];
        public Dictionary<nint, Entity> ByAddress { get; init; } = [];
        // Where each RTTI-found record's object starts: the record is the vtable slot of one base class,
        // and squad lists hold the start of the whole object.
        public Dictionary<nint, int> ObjectOffset { get; init; } = [];
        public Dictionary<nint, nint> ExpectedVtable { get; init; } = [];
        public Dictionary<nint, nint> PersonByObjectStart { get; init; } = [];
        public IReadOnlyList<Entity> HumanManagers { get; init; } = [];
        public List<nint> Selections { get; init; } = [];
    }

    private volatile DatabaseSnapshot _snapshot = DatabaseSnapshot.Empty;
    private List<RttiClass>? _rttiClasses;
    private DateOnly? _cachedGameDate;
    private long _gameDateTick;
    private int _writeGeneration;
    private int _batchReadDepth;

    private struct BlockCacheSlot
    {
        public LiveDatabase? Db;
        public nint Start;
        public int Length;
        public int WriteGen;
        public long TickMs;
        public byte[] Buffer;
    }

    [ThreadStatic] private static BlockCacheSlot _tlsBlock0;
    [ThreadStatic] private static BlockCacheSlot _tlsBlock1;
    [ThreadStatic] private static int _tlsNextSlot;

    /// <summary>Number of underlying <see cref="IMemoryAccess.Read"/> block/direct calls performed (for diagnostics and tests).</summary>
    public long PhysicalReadCount => Interlocked.Read(ref _physicalReadCount);
    private long _physicalReadCount;

    /// <summary>
    /// Enables thread-local 1 KB block caching around record base addresses for the duration of a batch
    /// read operation (such as <see cref="Editing.AttributeWatcher.Tick"/>, search filtering, or loading an entity editor).
    /// Also active automatically when reading from a live <see cref="ProcessMemory"/>.
    /// </summary>
    public IDisposable BeginBatchRead()
    {
        Interlocked.Increment(ref _batchReadDepth);
        InvalidateThreadBlocks();
        return new BatchReadScope(this);
    }

    private sealed class BatchReadScope(LiveDatabase db) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Interlocked.Decrement(ref db._batchReadDepth);
            InvalidateThreadBlocks();
        }
    }

    internal void NotifyMemoryWritten()
    {
        Interlocked.Increment(ref _writeGeneration);
        InvalidateThreadBlocks();
    }

    private static void InvalidateThreadBlocks()
    {
        _tlsBlock0.Db = null;
        _tlsBlock1.Db = null;
    }

    private bool UseBlockCache => _batchReadDepth > 0 || _memory is ProcessMemory;

    private bool TryGetCachedSpan(nint address, int count, nint hintBase, out ReadOnlySpan<byte> span)
    {
        if (UseBlockCache && count is > 0 and <= 64)
        {
            var now = Environment.TickCount64;
            var gen = Volatile.Read(ref _writeGeneration);
            if (TrySpanFromSlot(ref _tlsBlock0, address, count, gen, now, out span)) return true;
            if (TrySpanFromSlot(ref _tlsBlock1, address, count, gen, now, out span)) return true;

            // Populate a 0x400-byte window around hintBase (or a 0x200-byte window around address).
            var blockStart = hintBase != 0 && address >= hintBase - 0x200 && address + count <= hintBase + 0x200
                ? hintBase - 0x200
                : address;
            var blockLen = blockStart == address ? 0x200 : 0x400;
            if (blockStart > 0 && address >= blockStart && address + count <= blockStart + blockLen)
            {
                var buf = new byte[blockLen];
                if (_memory.Read(blockStart, buf))
                {
                    Interlocked.Increment(ref _physicalReadCount);
                    ref var target = ref (_tlsNextSlot++ & 1) == 0 ? ref _tlsBlock0 : ref _tlsBlock1;
                    target = new BlockCacheSlot
                    {
                        Db = this,
                        Start = blockStart,
                        Length = blockLen,
                        WriteGen = gen,
                        TickMs = now,
                        Buffer = buf,
                    };
                    span = buf.AsSpan((int)(address - blockStart), count);
                    return true;
                }
            }
        }
        span = default;
        return false;
    }

    private void ReadSpan(nint address, Span<byte> dest, nint hintBase = 0)
    {
        if (TryGetCachedSpan(address, dest.Length, hintBase, out var cached))
        {
            cached.CopyTo(dest);
            return;
        }
        Interlocked.Increment(ref _physicalReadCount);
        if (!_memory.Read(address, dest)) throw new MemoryAccessException(address, dest.Length);
    }

    private nint ReadCachedPointer(nint address, nint hintBase = 0)
    {
        if (TryGetCachedSpan(address, 8, hintBase, out var cached))
            return (nint)BinaryPrimitives.ReadInt64LittleEndian(cached);
        Span<byte> buf = stackalloc byte[8];
        ReadSpan(address, buf, hintBase);
        return (nint)BinaryPrimitives.ReadInt64LittleEndian(buf);
    }

    private byte ReadCachedByte(nint address, nint hintBase = 0)
    {
        if (TryGetCachedSpan(address, 1, hintBase, out var cached)) return cached[0];
        Span<byte> buf = stackalloc byte[1];
        ReadSpan(address, buf, hintBase);
        return buf[0];
    }

    private bool TrySpanFromSlot(ref BlockCacheSlot slot, nint address, int count, int gen, long now, out ReadOnlySpan<byte> span)
    {
        if (ReferenceEquals(slot.Db, this)
            && slot.WriteGen == gen
            && now - slot.TickMs <= 50
            && address >= slot.Start
            && address + count <= slot.Start + slot.Length)
        {
            span = slot.Buffer.AsSpan((int)(address - slot.Start), count);
            return true;
        }
        span = default;
        return false;
    }

    public IReadOnlyList<Entity> HumanManagers => _snapshot.HumanManagers;

    /// <summary>When true, all writes are refused (for example, when attached to an unverified build or after a failed sanity check).</summary>
    public bool IsReadOnly { get; private set; }
    public string? ReadOnlyReason { get; private set; }

    /// <summary>True when <see cref="VerifySanity"/> sampled players and passed without exceeding the failure threshold.</summary>
    public bool SanityCheckPassed { get; private set; }

    /// <summary>True when <see cref="VerifySanity"/> detected implausible values and forced read-only mode.</summary>
    public bool SanityCheckFailed { get; private set; }

    /// <summary>
    /// True only when the database is read-only because of an unverified build string, while <see cref="VerifySanity"/>
    /// actually sampled players and passed. Never true if the sanity check failed or could not sample any players.
    /// </summary>
    public bool CanUnlockReadOnly => IsReadOnly && SanityCheckPassed && !SanityCheckFailed;

    public void SetReadOnly(string reason)
    {
        IsReadOnly = true;
        ReadOnlyReason = reason;
        if (!Warnings.Contains(reason)) Warnings.Add(reason);
    }

    /// <summary>
    /// Lifts read-only protection for an unverified build whose sanity check passed. Refuses to unlock if
    /// <see cref="VerifySanity"/> failed or never verified any players.
    /// </summary>
    public bool UnlockReadOnly()
    {
        if (!CanUnlockReadOnly) return false;
        IsReadOnly = false;
        ReadOnlyReason = null;
        return true;
    }

    public string DisplayName { get; }
    public bool IsLive => true;
    public GameDefinition Definition => _def;
    public int? GameCurrencyId => _def.ReadGameCurrencyId();

    public IReadOnlyDictionary<string, AbilityWeightsDef>? AbilityWeights => _def.AbilityWeights.Count > 0 ? _def.AbilityWeights : null;

    /// <summary>Problems found while resolving roots and collections; non-empty means partial support.</summary>
    public List<string> Warnings { get; } = [];

    public LiveDatabase(IMemoryAccess memory, GameDefinition definition, nint moduleBase, long moduleSize,
        string displayName, IDisposable? owner = null)
    {
        _memory = memory;
        _def = definition;
        _moduleBase = moduleBase;
        _moduleSize = moduleSize;
        _owner = owner;
        DisplayName = displayName;
        ResolveRoots();
        Refresh();
    }

    public DateOnly GameDate
    {
        get
        {
            var now = Environment.TickCount64;
            if (_cachedGameDate is { } cached && now - _gameDateTick < 1000) return cached;
            if (_def.GameDate is { IsMapped: true } f && _def.GameDateRoot is { } r && _roots.TryGetValue(r, out var root))
            {
                if (ReadField(root, f, ValueKind.Date) is DateOnly d)
                {
                    _cachedGameDate = d;
                    _gameDateTick = now;
                    return d;
                }
            }
            var fallback = DateOnly.FromDateTime(DateTime.Today);
            _cachedGameDate = fallback;
            _gameDateTick = now;
            return fallback;
        }
    }

    private void ResolveRoots()
    {
        foreach (var (name, root) in _def.Roots)
        {
            try
            {
                nint addr;
                if (!string.IsNullOrWhiteSpace(root.Pattern))
                {
                    var match = SignatureScanner.Find(_memory, _moduleBase, _moduleSize, root.Pattern)
                                ?? throw new InvalidOperationException("signature not found");
                    addr = SignatureScanner.ResolveRipRelative(_memory, match, root.DispOffset, root.InstructionLength);
                }
                else if (!string.IsNullOrWhiteSpace(root.ModuleOffset))
                {
                    addr = _moduleBase + (nint)GameDefinition.ParseOffset(root.ModuleOffset);
                }
                else
                {
                    Warnings.Add($"Root '{name}' is not mapped yet.");
                    continue;
                }

                foreach (var hop in root.Deref) addr = _memory.ReadPointer(addr + (nint)GameDefinition.ParseOffset(hop));
                _roots[name] = addr;
            }
            catch (Exception ex)
            {
                Warnings.Add($"Root '{name}': {ex.Message}");
            }
        }
    }

    public void Refresh()
    {
        _cachedGameDate = null;
        NotifyMemoryWritten();
        var entities = new Dictionary<EntityKind, List<Entity>>();
        var byId = new Dictionary<EntityKind, Dictionary<int, Entity>>();
        var byAddress = new Dictionary<nint, Entity>();
        var objectOffset = new Dictionary<nint, int>();
        var expectedVtable = new Dictionary<nint, nint>();
        var personByObjectStart = new Dictionary<nint, nint>();
        var rttiRecords = ScanRttiCollections(objectOffset, expectedVtable, out var humanRecords, out var selections);
        var humans = new List<Entity>();
        foreach (var kind in Enum.GetValues<EntityKind>())
        {
            var list = new List<Entity>();
            var ids = new Dictionary<int, Entity>();
            if (_def.Collections.TryGetValue(kind.ToString(), out var col))
            {
                IEnumerable<nint>? records = null;
                if (col.Layout == CollectionLayout.RttiInstances) records = rttiRecords.GetValueOrDefault(kind.ToString());
                else if (_roots.TryGetValue(col.Root, out var root)) records = EnumerateRecords(root, col);
                if (records is not null)
                try
                {
                    var idField = FieldsFor(kind)?.GetValueOrDefault("Id");
                    var canRecordHead = idField is { IsMapped: true } && idField.ParsedPath.Length == 0 && idField.ParsedOffset >= 8;
                    var index = 0;
                    foreach (var addr in records)
                    {
                        if (col.Filter is { IsMapped: true } filter && ReadRaw(addr, filter) != col.FilterValue) continue;
                        var id = idField is { IsMapped: true } ? (int)ReadRaw(addr, idField) : index;
                        index++;
                        var e = new Entity(kind, id, addr);
                        list.Add(e);
                        ids.TryAdd(id, e);
                        byAddress.TryAdd(addr, e);
                        if (canRecordHead && !expectedVtable.ContainsKey(addr) && TryReadPointer(addr, out var head) && head != 0)
                            expectedVtable[addr] = head;
                        if (kind == EntityKind.Player)
                        {
                            personByObjectStart.TryAdd(addr, addr);
                            personByObjectStart.TryAdd(addr - objectOffset.GetValueOrDefault(addr), addr);
                            foreach (var src in col.Classes ?? [])
                            {
                                var classOffset = (int)GameDefinition.ParseOffset(src.VtableOffset);
                                if (classOffset != 0) personByObjectStart.TryAdd(addr - classOffset, addr);
                            }
                        }
                        if (humanRecords.Contains(addr)) humans.Add(e);
                    }
                }
                catch (Exception ex)
                {
                    Warnings.Add($"{kind} list: {ex.Message}");
                }
            }
            entities[kind] = list;
            byId[kind] = ids;
        }
        _snapshot = new DatabaseSnapshot
        {
            Entities = entities,
            ById = byId,
            ByAddress = byAddress,
            ObjectOffset = objectOffset,
            ExpectedVtable = expectedVtable,
            PersonByObjectStart = personByObjectStart,
            HumanManagers = humans,
            Selections = selections,
        };
        TakeFingerprint();
    }

    /// <summary>
    /// Resolves every <see cref="CollectionLayout.RttiInstances"/> collection with one RTTI lookup and one
    /// pass over the heap. Keyed by entity kind name; each list is in address order without duplicates.
    /// </summary>
    private Dictionary<string, List<nint>> ScanRttiCollections(
        Dictionary<nint, int> objectOffset,
        Dictionary<nint, nint> expectedVtable,
        out HashSet<nint> humanRecords,
        out List<nint> selections)
    {
        var result = new Dictionary<string, List<nint>>();
        humanRecords = [];
        selections = [];
        var wanted = _def.Collections.Where(c => c.Value.Layout == CollectionLayout.RttiInstances).ToList();
        if (wanted.Count == 0) return result;

        try
        {
            _rttiClasses ??= RttiScanner.FindClasses(_memory, _moduleBase, _moduleSize);
        }
        catch (Exception ex)
        {
            Warnings.Add($"RTTI: {ex.Message}");
            return result;
        }
        var byName = _rttiClasses.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => g.First());
        NoteMoveClasses(byName);

        var vtablesByKind = new Dictionary<string, List<nint>>();
        var offsetOf = new Dictionary<nint, int>();
        var humanVtables = new List<nint>();
        foreach (var (kind, col) in wanted)
        {
            var list = vtablesByKind[kind] = [];
            foreach (var src in col.Classes ?? [])
            {
                if (!byName.TryGetValue(src.Class, out var cls)) { Warnings.Add($"{kind} list: class {src.Class} not found."); continue; }
                var offset = (int)GameDefinition.ParseOffset(src.VtableOffset);
                var vt = cls.Vtables.FirstOrDefault(v => v.ObjectOffset == offset);
                if (vt is null) { Warnings.Add($"{kind} list: {src.Class} has no vtable at offset 0x{offset:X}."); continue; }
                list.Add(vt.Address);
                offsetOf[vt.Address] = offset;
                if (src.Human) humanVtables.Add(vt.Address);
            }
        }

        var all = vtablesByKind.Values.SelectMany(v => v).Append(_selectionVtable).Where(v => v != 0)
            .Distinct().Select(v => new RttiVtable(v, 0, 0)).ToList();
        var max = wanted.Max(c => c.Value.MaxCount);
        var scan = RttiScanner.FindInstances(_memory, all, _moduleBase, _moduleSize, max);
        selections = _selectionVtable != 0 ? scan.Samples.GetValueOrDefault(_selectionVtable)?.ToList() ?? [] : [];
        humanRecords = humanVtables.SelectMany(v => scan.Samples.GetValueOrDefault(v) ?? []).ToHashSet();
        foreach (var (kind, vtables) in vtablesByKind)
        {
            foreach (var v in vtables)
            {
                foreach (var r in scan.Samples.GetValueOrDefault(v) ?? [])
                {
                    objectOffset.TryAdd(r, offsetOf[v]);
                    expectedVtable.TryAdd(r, v);
                }
            }
            var records = vtables.SelectMany(v => scan.Samples.GetValueOrDefault(v) ?? []).Distinct().Order().ToList();
            var cap = _def.Collections[kind].MaxCount;
            if (records.Count > cap) { Warnings.Add($"{kind} list: {records.Count:N0} objects, more than the {cap:N0} allowed."); records = records[..cap]; }
            result[kind] = records;
        }
        return result;
    }

    private IEnumerable<nint> EnumerateRecords(nint root, CollectionDef col)
    {
        switch (col.Layout)
        {
            case CollectionLayout.PointerRange:
            {
                var begin = _memory.ReadPointer(root + (nint)GameDefinition.ParseOffset(col.BeginOffset));
                var end = _memory.ReadPointer(root + (nint)GameDefinition.ParseOffset(col.EndOffset));
                var count = (end - begin) / 8;
                if (count < 0 || count > col.MaxCount) throw new InvalidDataException($"implausible count {count}");
                for (var i = 0; i < count; i++)
                {
                    var p = _memory.ReadPointer(begin + i * 8);
                    if (p != 0) yield return p;
                }
                break;
            }
            case CollectionLayout.PointerArray:
            case CollectionLayout.InlineArray:
            {
                var begin = _memory.ReadPointer(root + (nint)GameDefinition.ParseOffset(col.BeginOffset));
                var count = _memory.ReadInt32(root + (nint)GameDefinition.ParseOffset(col.CountOffset ?? "0x8"));
                if (count < 0 || count > col.MaxCount) throw new InvalidDataException($"implausible count {count}");
                for (var i = 0; i < count; i++)
                {
                    if (col.Layout == CollectionLayout.InlineArray)
                    {
                        yield return begin + i * col.Stride;
                        continue;
                    }
                    var p = _memory.ReadPointer(begin + i * 8);
                    if (p != 0) yield return p;
                }
                break;
            }
        }
    }

    public IReadOnlyList<Entity> GetAll(EntityKind kind) => _snapshot.Entities.GetValueOrDefault(kind) ?? [];

    public Entity? Find(EntityKind kind, int id) =>
        _snapshot.ById.TryGetValue(kind, out var map) && map.TryGetValue(id, out var e) ? e : null;

    private Dictionary<string, FieldDef>? FieldsFor(EntityKind kind) => _def.Structs.GetValueOrDefault(kind.ToString());

    private FieldDef? Field(EntityKind kind, string key) =>
        FieldsFor(kind)?.GetValueOrDefault(key) is { IsMapped: true } f ? f : null;

    public bool Supports(EntityKind kind, string key) => Field(kind, key) is not null;

    public bool CanWrite(EntityKind kind, string key) => !IsReadOnly && Field(kind, key) is { ReadOnly: false };

    /// <summary>
    /// Verifies that <paramref name="entity"/>'s memory address still holds the expected vtable and record ID.
    /// Throws <see cref="StaleEntityException"/> if the game has freed or reused that address.
    /// </summary>
    private void EnsureEntityIdentity(Entity entity)
    {
        if (entity.Address == 0) return;
        var snap = _snapshot;
        if (snap.ExpectedVtable.TryGetValue(entity.Address, out var expectedVt))
        {
            if (!TryReadPointer(entity.Address, out var actualVt) || actualVt != expectedVt)
                throw new StaleEntityException(entity);
        }
        if (FieldsFor(entity.Kind)?.GetValueOrDefault("Id") is { IsMapped: true } idField)
        {
            long actualId;
            try
            {
                if (FieldAddress(entity.Address, idField) is not { } idAddr)
                    throw new StaleEntityException(entity);
                actualId = (long)ReadNumber(idAddr, idField.Type);
            }
            catch (Exception ex) when (ex is not StaleEntityException)
            {
                throw new StaleEntityException(entity);
            }
            if ((int)actualId != entity.Id)
                throw new StaleEntityException(entity);
        }
    }

    private bool IsEntityIdentityValid(Entity entity)
    {
        try
        {
            EnsureEntityIdentity(entity);
            return true;
        }
        catch (StaleEntityException)
        {
            return false;
        }
    }

    /// <summary>
    /// Samples up to <paramref name="maxSample"/> players and checks that mapped core fields (CA/PA, birth
    /// date, name, attributes) hold plausible values. When more than <paramref name="maxFailureRate"/> fail,
    /// switches the database to read-only mode so corrupt offsets cannot damage the save.
    /// </summary>
    public bool VerifySanity(int maxSample = 200, double maxFailureRate = 0.25)
    {
        var players = GetAll(EntityKind.Player);
        if (players.Count == 0) return true;

        var hasCa = Supports(EntityKind.Player, "CurrentAbility");
        var hasPa = Supports(EntityKind.Player, "PotentialAbility");
        var hasDob = Supports(EntityKind.Player, "DateOfBirth");
        var hasName = Supports(EntityKind.Player, "FirstName") || Supports(EntityKind.Player, "LastName");
        var hasPace = Supports(EntityKind.Player, "Attr.Pace");
        if (!hasCa && !hasPa && !hasDob && !hasName && !hasPace) return true;

        var step = Math.Max(1, players.Count / Math.Max(1, maxSample));
        var sampled = 0;
        var failed = 0;
        for (var i = 0; i < players.Count && sampled < maxSample; i += step)
        {
            var p = players[i];
            sampled++;
            var ok = true;
            try
            {
                if (hasCa)
                {
                    var ca = Read(p, "CurrentAbility") as int?;
                    if (ca is not (>= 1 and <= 200)) ok = false;
                    if (ok && hasPa)
                    {
                        var pa = Read(p, "PotentialAbility") as int?;
                        if (pa is not ((>= 1 and <= 200) or (>= -100 and <= -1))) ok = false;
                    }
                }
                if (ok && hasDob)
                {
                    if (Read(p, "DateOfBirth") is not DateOnly dob || dob.Year is < 1900 or > 2150) ok = false;
                }
                if (ok && hasName)
                {
                    var first = Supports(EntityKind.Player, "FirstName") ? Read(p, "FirstName") as string : null;
                    var last = Supports(EntityKind.Player, "LastName") ? Read(p, "LastName") as string : null;
                    var combined = $"{first}{last}";
                    if (string.IsNullOrWhiteSpace(combined) || combined.Any(c => c == '\uFFFD' || char.IsControl(c)))
                        ok = false;
                }
                if (ok && hasPace)
                {
                    if (Read(p, "Attr.Pace") is not int pace || pace is < 1 or > 20) ok = false;
                }
            }
            catch (Exception)
            {
                ok = false;
            }
            if (!ok) failed++;
        }

        if (sampled > 0 && failed > sampled * maxFailureRate)
        {
            SanityCheckFailed = true;
            SanityCheckPassed = false;
            SetReadOnly($"Sanity check failed ({failed} of {sampled} sampled players had implausible values); opened in read-only mode to protect your save.");
            return false;
        }
        if (sampled > 0)
        {
            SanityCheckFailed = false;
            SanityCheckPassed = true;
        }
        return true;
    }

    private Entity? ResolveHumanManager(Entity entity)
    {
        var humans = _snapshot.HumanManagers;
        if (humans.Count == 0) return null;
        if (entity.Kind == EntityKind.Staff)
        {
            foreach (var h in humans)
                if (h.Address == entity.Address) return h;
            return null;
        }
        if (entity.Kind == EntityKind.Club && Supports(EntityKind.Staff, "Contract.Club"))
        {
            foreach (var h in humans)
            {
                try
                {
                    if (Read(h, "Contract.Club") is int clubId && clubId == entity.Id)
                        return h;
                }
                catch { }
            }
        }
        return null;
    }

    public IReadOnlyList<Entity> GetClubPlayers(Entity club)
    {
        if (club.Kind != EntityKind.Club) return [];
        if (Field(EntityKind.Player, "Contract.Club")?.Members is { Siblings: { } siblings, List: { } list })
        {
            var teams = ReadPointerList(club.Address + (nint)GameDefinition.ParseOffset(siblings));
            if (teams.Count > 0)
            {
                var listOffset = (nint)GameDefinition.ParseOffset(list);
                var seen = new HashSet<int>();
                var players = new List<Entity>();
                foreach (var team in teams)
                {
                    if (team == 0) continue;
                    foreach (var ptr in ReadPointerList(team + listOffset))
                    {
                        var resolved = _snapshot.PersonByObjectStart.TryGetValue(ptr, out var personAddr) ? personAddr : ptr;
                        if (_snapshot.ByAddress.TryGetValue(resolved, out var player)
                            && player.Kind == EntityKind.Player
                            && seen.Add(player.Id))
                        {
                            players.Add(player);
                        }
                    }
                }
                if (players.Count > 0) return players;
            }
        }
        if (!Supports(EntityKind.Player, "Contract.Club")) return [];
        var fallback = new List<Entity>();
        foreach (var player in GetAll(EntityKind.Player))
        {
            try
            {
                if (Read(player, "Contract.Club") is int cid && cid == club.Id)
                    fallback.Add(player);
            }
            catch { }
        }
        return fallback;
    }

    public object? Read(Entity entity, string key)
    {
        var field = Field(entity.Kind, key) ?? throw new NotSupportedException($"{entity.Kind}.{key} is not mapped for {_def.Version}.");
        var recordBase = entity.Address;
        if (field.ViaHumanManager)
        {
            if (ResolveHumanManager(entity) is not { } human) return null;
            recordBase = human.Address;
        }
        return ReadField(recordBase, field, PropertyCatalog.Get(entity.Kind, key).Kind);
    }

    public void Write(Entity entity, string key, object? value)
    {
        if (IsReadOnly) throw new NotSupportedException(ReadOnlyReason ?? "This save is opened in read-only mode.");
        var field = Field(entity.Kind, key) ?? throw new NotSupportedException($"{entity.Kind}.{key} is not mapped for {_def.Version}.");
        var prop = PropertyCatalog.Get(entity.Kind, key);
        if (field.ReadOnly) throw new NotSupportedException($"{prop.Label} can be read but not changed in this version.");
        if (IsStale) throw new StaleDataException();
        EnsureEntityIdentity(entity);
        var recordBase = entity.Address;
        if (field.ViaHumanManager)
        {
            var human = ResolveHumanManager(entity)
                ?? throw new NotSupportedException($"{prop.Label} is only available for a human manager or a human-managed club.");
            if (human.Address != entity.Address) EnsureEntityIdentity(human);
            recordBase = human.Address;
        }
        if (field is { Type: FieldType.EntityPtr, StoreAt: not null })
        {
            // A move, which may start from no contract at all (a free agent).
            WriteStoredLink(entity, field, prop, value);
            return;
        }
        if (field is { Type: FieldType.EntityPtr, LoanTermination: { } loanTerm })
        {
            WriteLoanTermination(entity, field, loanTerm, prop, value);
            return;
        }
        if (field.Type == FieldType.ListFlag)
        {
            if (value is not null && Values.ToDouble(value) != 0)
                throw new NotSupportedException($"{prop.Label} can be cleared but not set.");
            if (field.ElementBytes <= 0)
            {
                if (FieldAddress(entity.Address, field) is { } vecAddr)
                {
                    var begin = _memory.ReadPointer(vecAddr);
                    var end = _memory.ReadPointer(vecAddr + 8);
                    if (begin != 0 && end > begin) Put(vecAddr + 8, BitConverter.GetBytes((long)begin));
                }
                return;
            }
            var zeros = new byte[field.ElementBytes];
            foreach (var element in ListElements(entity.Address, field))
                Put(element + (nint)GameDefinition.ParseOffset(field.ElementOffset!), zeros);
            return;
        }
        if (field.Type == FieldType.TeamCohesion)
        {
            WriteTeamCohesion(entity, field, prop, value);
            return;
        }
        if (field.Type == FieldType.TacticalFamiliarity)
        {
            WriteTacticalFamiliarity(entity, field, prop, value);
            return;
        }
        if (field.Type == FieldType.Unhappiness)
        {
            WriteUnhappiness(entity, field, prop, value);
            return;
        }
        if (field is { Type: FieldType.EntityPtr, Relation: { } rel })
        {
            WriteRelation(entity, field, rel, prop, value);
            return;
        }
        if (FieldAddress(recordBase, field) is not { } addr)
        {
            if (field.Type == FieldType.Bool && (value is null || Values.ToDouble(value) == 0)) return;
            throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
        }
        if (field.ListEntry is { } entry)
        {
            WriteEntry(addr, field, entry, prop, value);
            return;
        }

        switch (field.Type)
        {
            case FieldType.FmDate:
                var d = value as DateOnly? ?? default;
                var dateBytes = new byte[4];
                var dayBase = _def.DateDayBase;
                var emptyYear = dayBase == 1 ? 1900 : 0;
                BinaryPrimitives.WriteUInt16LittleEndian(dateBytes, (ushort)(value is null ? dayBase : d.DayOfYear - 1 + dayBase));
                BinaryPrimitives.WriteUInt16LittleEndian(dateBytes.AsSpan(2), (ushort)(value is null ? emptyYear : d.Year));
                Put(addr, dateBytes);
                break;
            case FieldType.Utf16Inline:
                var text = ((string?)value ?? "")[..Math.Min(((string?)value ?? "").Length, field.MaxLength - 1)];
                var textBytes = new byte[field.MaxLength * 2];
                Encoding.Unicode.GetBytes(text, textBytes);
                Put(addr, textBytes);
                break;
            case FieldType.Utf16Ptr or FieldType.Utf8Ptr:
                // Growing a heap string means allocating in the game; overwrite in place when it fits.
                var target = _memory.ReadPointer(addr);
                var enc = field.Type == FieldType.Utf16Ptr ? Encoding.Unicode : Encoding.UTF8;
                var current = _memory.ReadString(target, enc, field.MaxLength);
                var next = (string?)value ?? "";
                if (next.Length > current.Length)
                    throw new NotSupportedException($"{prop.Label} can be at most {current.Length} characters in a live game.");
                var bytes = enc.GetBytes(next + "\0");
                Put(target, bytes);
                break;
            case FieldType.FmString:
            {
                // Same rule as other heap strings: rewrite in place, never longer than what is there.
                var str = _memory.ReadPointer(addr);
                if (str == 0) throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
                var currentBytes = _memory.ReadInt32(str);
                var newBytes = Encoding.UTF8.GetBytes((string?)value ?? "");
                if (currentBytes < 0 || newBytes.Length > currentBytes)
                    throw new NotSupportedException($"{prop.Label} can be at most {currentBytes} bytes (UTF-8) in a live game.");
                var block = new byte[4 + currentBytes + 1];
                BinaryPrimitives.WriteInt32LittleEndian(block, newBytes.Length);
                newBytes.CopyTo(block, 4);
                Put(str, block);
                break;
            }
            case FieldType.EntityPtr when field.StoreAt is not null:
                WriteStoredLink(entity, field, prop, value);
                break;
            case FieldType.EntityPtr:
                var refKind = prop.RefKind ?? throw new InvalidDataException($"{key} has no reference kind.");
                var ptr = value is int id && Find(refKind, id) is { } refEntity ? refEntity.Address : 0;
                Put(addr, BitConverter.GetBytes((long)ptr));
                break;
            case FieldType.U64:
                Put(addr, BitConverter.GetBytes(value is ulong u64 ? u64 : value is null ? 0UL : Convert.ToUInt64(value)));
                break;
            case FieldType.Bool when !string.IsNullOrWhiteSpace(field.Mask):
            {
                // One flag in a shared byte: change that bit and leave its neighbours alone.
                var mask = (byte)GameDefinition.ParseOffset(field.Mask);
                var flags = _memory.ReadByte(addr);
                var on = value is not null && Values.ToDouble(value) != 0;
                Put(addr, [(byte)(on ? flags | mask : flags & ~mask)]);
                break;
            }
            case var _ when field.Values is { Count: > 0 } stored:
            {
                var index = value is null ? -1 : (int)Values.ToDouble(value);
                if (index < 0 || index >= stored.Count) throw new NotSupportedException($"{prop.Label} has no choice number {index}.");
                WriteNumber(addr, field, stored[index]);
                break;
            }
            default:
                var scaled = value is null ? 0 : Values.ToDouble(value) * field.Scale;
                WriteNumber(addr, field, scaled);
                foreach (var also in field.AlsoStoreAt ?? [])
                {
                    if (Locate(recordBase, also) is { } alsoAddr)
                        WriteNumber(alsoAddr, field, scaled);
                }
                break;
        }
    }

    /// <summary>
    /// Writes a link that is read through a chain one link earlier (see <see cref="FieldDef.StoreAt"/>):
    /// a transfer. Everything is checked before the first byte is written, so a move that can't be
    /// made completely is refused rather than left half done.
    /// </summary>
    private void WriteStoredLink(Entity entity, FieldDef field, PropertyDef prop, object? value)
    {
        var refKind = prop.RefKind ?? throw new InvalidDataException($"{prop.Key} has no reference kind.");
        if (value is not int id || Find(refKind, id) is not { } target)
            throw new NotSupportedException($"{prop.Label} can't be emptied in a live game; release the player on a free instead.");
        EnsureEntityIdentity(target);

        var next = Follow(target.Address, field.StoreTarget)
                   ?? throw new NotSupportedException($"{prop.Label}: that {refKind.ToString().ToLowerInvariant()} has nothing to link to here.");
        var members = field.Members;
        var store = Locate(entity.Address, field.StoreAt!);

        // No contract: a free agent. He gets one from the game's pool, already pointing at the new team.
        (nint Slot, byte[] Bytes, nint Header, byte[] HeaderBytes)? signing = null;
        nint holderOfContract = 0;
        if (store is null)
        {
            if (field.StoreAt!.Path is not { Count: 1 } hops || members is null)
                throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
            holderOfContract = entity.Address + (nint)GameDefinition.ParseOffset(hops[0]);
            signing = PlanSigning(entity.Address, next, members.List, hops[0]);
        }
        var previous = store is { } at0 ? _memory.ReadPointer(at0) : 0;

        // The old owner and its siblings (a club's other teams): links into this group move with the record.
        var oldGroup = new HashSet<nint>();
        if (previous != 0)
        {
            oldGroup.Add(previous);
            if (members?.Siblings is { } siblings && Follow(previous, members.SiblingsPath) is { } holder)
                oldGroup.UnionWith(ReadPointerList(holder + (nint)GameDefinition.ParseOffset(siblings)).Where(x => x != 0));
        }
        oldGroup.Remove(next);

        var member = entity.Address - _snapshot.ObjectOffset.GetValueOrDefault(entity.Address);
        var list = members is null ? 0 : (nint)GameDefinition.ParseOffset(members.List);
        var add = members is null ? null : PlanAdd(next + list, member, members, oldGroup.Select(o => o + list).ToHashSet(), prop.Label);
        var selections = members is null || oldGroup.Count == 0 ? [] : PlanSelectionClears(entity.Address, oldGroup, members.List);

        if (signing is { } sign)
        {
            Put(sign.Slot, sign.Bytes);
            Put(sign.Header, sign.HeaderBytes);
            Put(holderOfContract, BitConverter.GetBytes((long)sign.Slot));
        }
        else Put(store!.Value, BitConverter.GetBytes((long)next));
        foreach (var slot in selections) Put(slot, [0xFF, 0xFF, 0xFF, 0xFF]);
        foreach (var also in field.AlsoStoreAt ?? [])
        {
            if (Locate(entity.Address, also) is not { } at) continue;
            var current = _memory.ReadPointer(at);
            if (current == previous || oldGroup.Contains(current)) Put(at, BitConverter.GetBytes((long)next));
        }
        if (members is null) return;
        foreach (var owner in oldGroup) RemoveFromList(owner + list, member);
        add?.Invoke();
    }

    private readonly record struct LoanTerminationPlan(
        nint SlotAddress,
        nint LoanTeam,
        nint ParentTeam,
        HashSet<nint> LoanGroup,
        nint Member,
        nint ListOffset,
        Action? AddToParent,
        List<nint> SelectionSlots);

    /// <summary>
    /// Validates and plans a loan termination without writing any bytes. Returns null when the player
    /// is not currently out on loan. Throws <see cref="NotSupportedException"/> if any invariant fails.
    /// </summary>
    private LoanTerminationPlan? PlanLoanTermination(Entity entity, FieldDef field, LoanTerminationDef term, PropertyDef prop)
    {
        var slotAddr = Locate(entity.Address, term.Slot);
        if (slotAddr is null || _memory.ReadPointer(slotAddr.Value) == 0) return null;

        var loanTeamAddr = Locate(entity.Address, term.LoanTeam);
        var loanTeam = loanTeamAddr is { } lta ? _memory.ReadPointer(lta) : 0;
        if (loanTeam == 0)
            throw new NotSupportedException($"{prop.Label}: the loan contract's team cannot be read safely.");

        var parentTeamAddr = Locate(entity.Address, term.ParentTeam);
        var parentTeam = parentTeamAddr is { } pta ? _memory.ReadPointer(pta) : 0;
        if (parentTeam == 0)
            throw new NotSupportedException($"{prop.Label}: this player has no parent club contract to return to.");
        if (term.TeamClubPath is { Count: > 0 } clubPath && Follow(parentTeam, clubPath) is null)
            throw new NotSupportedException($"{prop.Label}: this player's parent club could not be resolved safely.");

        var members = field.Members;
        var loanGroup = new HashSet<nint> { loanTeam };
        if (members?.Siblings is { } siblings && Follow(loanTeam, members.SiblingsPath) is { } loanClub)
            loanGroup.UnionWith(ReadPointerList(loanClub + (nint)GameDefinition.ParseOffset(siblings)).Where(x => x != 0));
        loanGroup.Remove(parentTeam);

        var member = entity.Address - _snapshot.ObjectOffset.GetValueOrDefault(entity.Address);
        var listOffset = members is null ? 0 : (nint)GameDefinition.ParseOffset(members.List);
        var addToParent = members is null
            ? null
            : PlanAdd(parentTeam + listOffset, member, members, loanGroup.Select(o => o + listOffset).ToHashSet(), prop.Label);
        var selections = members is null || loanGroup.Count == 0
            ? []
            : PlanSelectionClears(entity.Address, loanGroup, members.List);

        return new LoanTerminationPlan(slotAddr.Value, loanTeam, parentTeam, loanGroup, member, listOffset, addToParent, selections);
    }

    private void WriteLoanTermination(Entity entity, FieldDef field, LoanTerminationDef term, PropertyDef prop, object? value)
    {
        if (value is not null)
            throw new NotSupportedException("Loans can only be terminated (cleared), not created or reassigned.");
        if (PlanLoanTermination(entity, field, term, prop) is not { } plan) return;

        // 1. Detach the loan contract from person's secondary-contracts slot 0.
        Put(plan.SlotAddress, new byte[8]);
        // 2. Clear the player from any human tactics selections at the loan club.
        foreach (var slot in plan.SelectionSlots) Put(slot, [0xFF, 0xFF, 0xFF, 0xFF]);
        // 3. Repoint secondary squad-team links (person - 0x158 / - 0x150) back to the parent team.
        foreach (var also in field.AlsoStoreAt ?? [])
        {
            if (Locate(entity.Address, also) is not { } at) continue;
            var current = _memory.ReadPointer(at);
            if (current == plan.LoanTeam || plan.LoanGroup.Contains(current))
                Put(at, BitConverter.GetBytes((long)plan.ParentTeam));
        }
        // 4. Move the player out of the loan club's squad vectors and back into the parent club's squad vector.
        if (field.Members is null) return;
        foreach (var owner in plan.LoanGroup) RemoveFromList(owner + plan.ListOffset, plan.Member);
        plan.AddToParent?.Invoke();
    }

    private nint? Locate(nint record, FieldLocation location) =>
        Follow(record, location.Path) is { } at ? at + (nint)GameDefinition.ParseOffset(location.Offset) : null;

    private readonly record struct ListState(nint Vector, nint Begin, int Count, int Capacity);

    private ListState? ReadListState(nint vector)
    {
        var begin = _memory.ReadPointer(vector);
        var end = _memory.ReadPointer(vector + 8);
        var cap = _memory.ReadPointer(vector + 16);
        if (begin == 0 || end < begin || cap < end || (cap - begin) / 8 > MaxListLength) return null;
        return new ListState(vector, begin, (int)((end - begin) / 8), (int)((cap - begin) / 8));
    }

    /// <summary>
    /// Works out how <paramref name="item"/> joins the list at <paramref name="vector"/>, without writing.
    /// A list with room takes it at the end. A full one swaps storage with a roomier list of the same
    /// kind (<see cref="MemberListDef.Donors"/>): both blocks were allocated by the game and each stays
    /// owned by exactly one list, so the game can grow or free them as usual. Growing a list in place
    /// would mean allocating inside the game, which the editor never does.
    /// </summary>
    private Action? PlanAdd(nint vector, nint item, MemberListDef members, HashSet<nint> exclude, string label)
    {
        var target = ReadListState(vector)
                     ?? throw new NotSupportedException($"{label}: the new squad list can't be read, so the move wasn't made.");
        var items = ReadPointerList(vector);
        if (items.Contains(item)) return null;

        if (target.Capacity > target.Count)
            return () =>
            {
                Put(target.Begin + target.Count * 8, BitConverter.GetBytes((long)item));
                Put(vector + 8, BitConverter.GetBytes((long)(target.Begin + (target.Count + 1) * 8)));
            };

        if (BlockRoom(target, members.BlockSizes) is { } blockEnd)
            return () =>
            {
                Put(target.Begin + target.Count * 8, BitConverter.GetBytes((long)item));
                var b = new byte[16];
                BinaryPrimitives.WriteInt64LittleEndian(b, target.Begin + (target.Count + 1) * 8);
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(8), blockEnd);
                Put(vector + 8, b);
            };

        if (members.Donors is not { } donorKind || !Enum.TryParse<EntityKind>(donorKind, out var kind))
            throw new NotSupportedException($"{label}: the new squad list is full, so the move wasn't made.");
        var list = (nint)GameDefinition.ParseOffset(members.List);
        ListState? donor = null;
        foreach (var owner in GetAll(kind))
        {
            var v = owner.Address + list;
            if (v == vector || exclude.Contains(v) || ReadListState(v) is not { } d) continue;
            if (d.Capacity <= target.Count || d.Count > target.Capacity) continue;
            if (donor is null || d.Capacity < donor.Value.Capacity) donor = d;
        }
        if (donor is not { } give)
            throw new NotSupportedException(
                $"{label}: the new club's squad list is full and no spare list could be borrowed, so the move wasn't made. " +
                "Lists free up as the game plays on; try again in a few days.");

        return () =>
        {
            var donorItems = ReadPointerList(give.Vector);
            var mine = new byte[(target.Count + 1) * 8];
            for (var i = 0; i < target.Count; i++) BinaryPrimitives.WriteInt64LittleEndian(mine.AsSpan(i * 8), items[i]);
            BinaryPrimitives.WriteInt64LittleEndian(mine.AsSpan(target.Count * 8), item);

            Put(give.Begin, mine);
            if (donorItems.Count > 0)
            {
                var theirs = new byte[donorItems.Count * 8];
                for (var i = 0; i < donorItems.Count; i++) BinaryPrimitives.WriteInt64LittleEndian(theirs.AsSpan(i * 8), donorItems[i]);
                Put(target.Begin, theirs);
            }
            Put(vector, Triple(give.Begin, target.Count + 1, give.Capacity));
            Put(give.Vector, Triple(target.Begin, donorItems.Count, target.Capacity));
        };
    }

    /// <summary>
    /// Where the allocator block holding a full list ends, when the room between its capacity and that
    /// end is unused (all zeros) and holds at least one more pointer; null otherwise. See
    /// <see cref="MemberListDef.BlockSizes"/>.
    /// </summary>
    private nint? BlockRoom(ListState list, List<int>? sizes)
    {
        if (sizes is not { Count: > 0 }) return null;
        var used = list.Capacity * 8;
        if (used <= sizes[0] || used > sizes[^1]) return null;
        var block = sizes.First(s => s >= used);
        if (block - used < 8) return null;
        var capEnd = list.Begin + used;
        byte[] tail;
        try { tail = _memory.ReadBytes(capEnd, block - used); }
        catch (Exception) { return null; }
        if (tail.Length != block - used || tail.Any(x => x != 0)) return null;
        return list.Begin + block / 8 * 8;
    }

    private static byte[] Triple(nint begin, int count, int capacity)
    {
        var b = new byte[24];
        BinaryPrimitives.WriteInt64LittleEndian(b, begin);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(8), begin + count * 8);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), begin + capacity * 8);
        return b;
    }

    private nint? Follow(nint addr, IEnumerable<string>? hops)
    {
        foreach (var hop in hops ?? [])
        {
            addr = _memory.ReadPointer(addr + (nint)GameDefinition.ParseOffset(hop));
            if (addr == 0) return null;
        }
        return addr;
    }

    private const int MaxListLength = 10_000;

    private List<nint> ReadPointerList(nint vector)
    {
        var begin = _memory.ReadPointer(vector);
        var end = _memory.ReadPointer(vector + 8);
        var count = (end - begin) / 8;
        if (begin == 0 || count <= 0 || count > MaxListLength) return [];
        var list = new List<nint>((int)count);
        for (var i = 0; i < count; i++) list.Add(_memory.ReadPointer(begin + i * 8));
        return list;
    }

    /// <summary>Takes <paramref name="item"/> out of a (begin, end, capacity) list in place, keeping the order.</summary>
    private void RemoveFromList(nint vector, nint item)
    {
        var items = ReadPointerList(vector);
        var index = items.IndexOf(item);
        if (index < 0) return;
        var begin = _memory.ReadPointer(vector);
        items.RemoveAt(index);
        var bytes = new byte[(items.Count + 1) * 8];
        for (var i = 0; i < items.Count; i++) BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * 8), items[i]);
        Put(begin + index * 8, bytes.AsSpan(index * 8));
        Put(vector + 8, BitConverter.GetBytes((long)(begin + items.Count * 8)));
    }

    /// <summary>The field's address, or null when a pointer along its <see cref="FieldDef.Path"/> is empty.</summary>
    private nint? FieldAddress(nint recordBase, FieldDef field)
    {
        var addr = recordBase;
        var path = field.ParsedPath;
        for (var i = 0; i < path.Length; i++)
        {
            addr = ReadCachedPointer(addr + path[i], i == 0 ? recordBase : 0);
            if (addr == 0) return null;
        }
        return addr + field.ParsedOffset;
    }

    private long ReadRaw(nint recordBase, FieldDef field) =>
        FieldAddress(recordBase, field) is { } addr ? (long)ReadNumber(addr, field.Type, field.ParsedPath.Length == 0 ? recordBase : 0) : 0;

    /// <summary>The non-null element pointers of a <see cref="FieldType.ListFlag"/> vector (none when the path is empty).</summary>
    private List<nint> ListElements(nint recordBase, FieldDef field)
    {
        var list = new List<nint>();
        if (FieldAddress(recordBase, field) is not { } addr) return list;
        var begin = _memory.ReadPointer(addr);
        var end = _memory.ReadPointer(addr + 8);
        var count = (long)(end - begin) / 8;
        if (begin == 0 || count is < 0 or > 64) return list;   // guard against a wrong definition
        for (var i = 0; i < count; i++)
            if (_memory.ReadPointer(begin + (nint)(i * 8)) is var e and not 0) list.Add(e);
        return list;
    }

    private object? ReadField(nint recordBase, FieldDef field, ValueKind kind)
    {
        if (field.Type == FieldType.ListFlag)
        {
            var elements = ListElements(recordBase, field);
            if (field.ElementBytes <= 0) return elements.Count > 0;
            var at = field.ParsedElementOffset;
            return elements.Any(e => _memory.ReadBytes(e + at, field.ElementBytes).Any(b => b != 0));
        }
        if (field.Type == FieldType.TeamCohesion) return ReadTeamCohesion(recordBase, field);
        if (field.Type == FieldType.TacticalFamiliarity) return ReadTacticalFamiliarity(recordBase, field);
        if (field.Type == FieldType.Unhappiness) return ReadUnhappiness(recordBase, field);
        if (FieldAddress(recordBase, field) is not { } addr) return field.Type == FieldType.Bool ? false : null;
        if (field.Relation is { } rel) return ReadRelation(addr, rel);
        if (field.ListEntry is { } entry) return ReadEntry(addr, field, entry, kind);
        var hint = field.ParsedPath.Length == 0 ? recordBase : 0;
        switch (field.Type)
        {
            case FieldType.FmDate:
                Span<byte> dateRaw = stackalloc byte[4];
                ReadSpan(addr, dateRaw, hint);
                var day = BinaryPrimitives.ReadUInt16LittleEndian(dateRaw) - _def.DateDayBase;
                var year = BinaryPrimitives.ReadUInt16LittleEndian(dateRaw[2..]);
                if (year is < 1 or > 9999 || day < 0) return null;
                if (_def.DateDayBase == 1 && year <= 1900) return null;
                return new DateOnly(year, 1, 1).AddDays(Math.Min(day, 365));
            case FieldType.FmString:
                var str = ReadCachedPointer(addr, hint);
                if (str == 0) return null;
                var length = _memory.ReadInt32(str);
                if (length <= 0 || length > field.MaxLength * 4) return length == 0 ? "" : null;
                return Encoding.UTF8.GetString(_memory.ReadBytes(str + 4, length));
            case FieldType.Utf16Ptr:
                return _memory.ReadString(ReadCachedPointer(addr, hint), Encoding.Unicode, field.MaxLength);
            case FieldType.Utf8Ptr:
                return _memory.ReadString(ReadCachedPointer(addr, hint), Encoding.UTF8, field.MaxLength);
            case FieldType.Utf16Inline:
                return _memory.ReadString(addr, Encoding.Unicode, field.MaxLength);
            case FieldType.EntityPtr:
                var p = ReadCachedPointer(addr, hint);
                return p != 0 && _snapshot.ByAddress.TryGetValue(p, out var e) ? e.Id : null;
            case FieldType.U64:
                Span<byte> u64Buf = stackalloc byte[8];
                ReadSpan(addr, u64Buf, hint);
                return BinaryPrimitives.ReadUInt64LittleEndian(u64Buf);
        }

        if (field.Type == FieldType.Bool && !string.IsNullOrWhiteSpace(field.Mask))
            return (ReadCachedByte(addr, hint) & field.ParsedMask) != 0;

        if (field.Values is { Count: > 0 } stored)
        {
            var index = stored.IndexOf((long)ReadNumber(addr, field.Type, hint));
            return index < 0 ? null : index;
        }

        var shown = ReadNumber(addr, field.Type, hint) / field.Scale;
        return kind switch
        {
            ValueKind.Boolean => shown != 0,
            ValueKind.Money => (long)Math.Round(shown),
            ValueKind.Decimal => shown,
            ValueKind.Reference => shown < 0 ? null : (int)shown,
            _ => (int)Math.Round(shown),
        };
    }

    private double ReadNumber(nint addr, FieldType type, nint hintBase = 0)
    {
        if (type is FieldType.U8 or FieldType.Bool) return ReadCachedByte(addr, hintBase);
        if (type == FieldType.I8) return (sbyte)ReadCachedByte(addr, hintBase);
        if (TryGetCachedSpan(addr, 8, hintBase, out var span))
        {
            return type switch
            {
                FieldType.U16 => BinaryPrimitives.ReadUInt16LittleEndian(span),
                FieldType.I16 => BinaryPrimitives.ReadInt16LittleEndian(span),
                FieldType.I32 => BinaryPrimitives.ReadInt32LittleEndian(span),
                FieldType.U32 => BinaryPrimitives.ReadUInt32LittleEndian(span),
                FieldType.I64 => BinaryPrimitives.ReadInt64LittleEndian(span),
                FieldType.F32 => BinaryPrimitives.ReadSingleLittleEndian(span),
                FieldType.F64 => BinaryPrimitives.ReadDoubleLittleEndian(span),
                _ => throw new NotSupportedException($"{type} is not numeric."),
            };
        }
        Span<byte> buf = stackalloc byte[8];
        var width = type switch
        {
            FieldType.U16 or FieldType.I16 => 2,
            FieldType.I32 or FieldType.U32 or FieldType.F32 => 4,
            FieldType.I64 or FieldType.F64 => 8,
            _ => throw new NotSupportedException($"{type} is not numeric."),
        };
        ReadSpan(addr, buf[..width], hintBase);
        return type switch
        {
            FieldType.U16 => BinaryPrimitives.ReadUInt16LittleEndian(buf),
            FieldType.I16 => BinaryPrimitives.ReadInt16LittleEndian(buf),
            FieldType.I32 => BinaryPrimitives.ReadInt32LittleEndian(buf),
            FieldType.U32 => BinaryPrimitives.ReadUInt32LittleEndian(buf),
            FieldType.I64 => BinaryPrimitives.ReadInt64LittleEndian(buf),
            FieldType.F32 => BinaryPrimitives.ReadSingleLittleEndian(buf),
            FieldType.F64 => BinaryPrimitives.ReadDoubleLittleEndian(buf),
            _ => throw new NotSupportedException($"{type} is not numeric."),
        };
    }

    private void WriteNumber(nint addr, FieldDef field, double raw)
    {
        var r = Math.Round(raw);
        byte[] bytes = field.Type switch
        {
            FieldType.U8 or FieldType.Bool => [(byte)Math.Clamp(r, 0, 255)],
            FieldType.I8 => [(byte)(sbyte)Math.Clamp(r, -128, 127)],
            FieldType.U16 => BitConverter.GetBytes((ushort)Math.Clamp(r, 0, ushort.MaxValue)),
            FieldType.I16 => BitConverter.GetBytes((short)Math.Clamp(r, short.MinValue, short.MaxValue)),
            FieldType.I32 => BitConverter.GetBytes((int)Math.Clamp(r, int.MinValue, int.MaxValue)),
            FieldType.U32 => BitConverter.GetBytes((uint)Math.Clamp(r, 0, uint.MaxValue)),
            FieldType.I64 => BitConverter.GetBytes((long)r),
            FieldType.F32 => BitConverter.GetBytes((float)raw),
            FieldType.F64 => BitConverter.GetBytes(raw),
            _ => throw new NotSupportedException($"{field.Type} is not numeric."),
        };
        Put(addr, bytes);
    }

    public void Dispose() => _owner?.Dispose();
}
