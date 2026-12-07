using System.Buffers.Binary;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;
using FMOpenEditor.Core.Research;

namespace FMOpenEditor.Core.Data;

/// <summary>
/// The parts of a move beyond the links themselves: a human manager's team selections, and a contract
/// for a free agent taken from the game's own pool.
/// </summary>
public sealed partial class LiveDatabase
{
    private nint _selectionVtable;
    private nint _contractVtable;
    private nint _nativeTransferFn;
    private readonly Dictionary<NativePlayerAction, nint> _nativeActionFns = [];

    private static nint Off(string text) => (nint)GameDefinition.ParseOffset(text);

    // ---- team selections ----

    /// <summary>
    /// The selection slots that hold <paramref name="person"/> in copies of his old club's selections:
    /// those whose filled slots are mostly players of <paramref name="oldTeams"/>. A national team's
    /// selection, full of other clubs' players, is left alone, and so is any copy without a sound list
    /// (a thread's stack, or a block the game has let go of).
    /// </summary>
    private List<nint> PlanSelectionClears(nint person, IEnumerable<nint> oldTeams, string squadList)
    {
        var plan = new List<nint>();
        var snap = _snapshot;
        if (_def.Selections is not { } sel || snap.Selections.Count == 0) return plan;
        var personId = Off(sel.PersonId);
        var offset = snap.ObjectOffset.GetValueOrDefault(person);
        var id = _memory.ReadUInt32(person + personId);

        var clubIds = new HashSet<uint>();
        foreach (var team in oldTeams)
            foreach (var obj in ReadPointerList(team + Off(squadList)))
                if (TryReadU32(obj + offset + personId) is { } pid) clubIds.Add(pid);
        if (clubIds.Count == 0) return plan;

        var slotsAt = Off(sel.Slots);
        foreach (var s in snap.Selections)
        {
            if (!TryReadPointer(s, out var vt) || vt != _selectionVtable) continue;
            if (!SoundList(s + Off(sel.List))) continue;
            byte[] raw;
            try { raw = _memory.ReadBytes(s + slotsAt, sel.Count * 4); }
            catch (MemoryAccessException) { continue; }
            var slots = Enumerable.Range(0, sel.Count).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(i * 4))).ToArray();
            var mine = Array.IndexOf(slots, id);
            if (mine < 0) continue;
            var filled = slots.Where(x => x != uint.MaxValue).ToList();
            if (filled.Count(clubIds.Contains) * 2 <= filled.Count) continue;
            for (var i = 0; i < slots.Length; i++)
                if (slots[i] == id) plan.Add(s + slotsAt + i * 4);
        }
        return plan;
    }

    private bool SoundList(nint vector)
    {
        if (!TryReadPointer(vector, out var b) || !TryReadPointer(vector + 8, out var e) || !TryReadPointer(vector + 16, out var c))
            return false;
        return b != 0 && e >= b && c >= e && c - b <= 0x10000 && (e - b) % 8 == 0;
    }

    private bool TryReadPointer(nint address, out nint value)
    {
        var buf = new byte[8];
        var ok = _memory.Read(address, buf);
        value = ok ? (nint)BinaryPrimitives.ReadInt64LittleEndian(buf) : 0;
        return ok;
    }

    private uint? TryReadU32(nint address)
    {
        var buf = new byte[4];
        return _memory.Read(address, buf) ? BinaryPrimitives.ReadUInt32LittleEndian(buf) : null;
    }

    /// <summary>How many selection objects the last refresh found (for diagnostics and tests).</summary>
    public int SelectionCount => _snapshot.Selections.Count;

    // ---- the contract pool ----

    private readonly record struct Pool(nint Header, nint FirstFree, uint Free, uint Used, uint SlotSize);

    /// <summary>
    /// Finds the contract pool in the module's writable data: a list of chunk pointers, the first free
    /// slot, the counts and the slot size, and objects of the contract class in its first chunk. Read
    /// fresh every time, as the game changes it whenever it makes or lets go of a contract.
    /// </summary>
    private Pool? FindContractPool()
    {
        if (_def.ContractPool is not { } def || _contractVtable == 0) return null;
        if (_poolHeader != 0)
        {
            try
            {
                if (ParsePool(_memory.ReadBytes(_poolHeader, 56), 0, _poolHeader, def) is { } known) return known;
            }
            catch (MemoryAccessException) { }
            _poolHeader = 0;
        }
        var end = _moduleBase + (nint)_moduleSize;
        foreach (var region in _memory.Regions())
        {
            if (!region.Writable || region.Start < _moduleBase || region.Start >= end) continue;
            var size = (int)Math.Min(region.Size, 64 << 20);
            byte[] data;
            try { data = _memory.ReadBytes(region.Start, size); }
            catch (MemoryAccessException) { continue; }
            for (var i = 0; i + 56 <= data.Length; i += 8)
                if (ParsePool(data, i, region.Start + i, def) is { } found)
                {
                    _poolHeader = found.Header;
                    return found;
                }
        }
        return null;
    }

    private nint _poolHeader;

    private Pool? ParsePool(byte[] data, int i, nint at, ContractPoolDef def)
    {
        var b = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i));
        var e = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i + 8));
        var c = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i + 16));
        if (b < 0x10000 || e <= b || c < e || (e - b) % 8 != 0 || (e - b) / 8 > 4096) return null;
        var slotSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 40));
        if (slotSize != def.Size) return null;
        var ff = (nint)BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i + 24));
        var free = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 32));
        var used = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 36));
        var first = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 44));
        var later = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i + 48));
        var chunks = (e - b) / 8;
        if (first == 0 || free + used != first + later * (chunks - 1) || (ff == 0) != (free == 0)) return null;
        if (!TryReadPointer((nint)b, out var chunk0)) return null;
        for (var k = 0; k < 4; k++)
            if (TryReadPointer(chunk0 + k * (nint)slotSize, out var vt) && vt == _contractVtable)
                return new Pool(at, ff, free, used, slotSize);
        return null;
    }

    /// <summary>Why a free agent can't be signed right now, or null when he can.</summary>
    private string? SigningProblem()
    {
        if (_def.ContractPool is null) return "Signing free agents isn't supported for this game version yet.";
        if (FindContractPool() is not { } pool) return "The game's list of contracts couldn't be found, so free agents can't be signed.";
        if (pool.Free == 0)
            return "The game has no spare contract to give a free agent yet. It makes them as it plays on: continue a day or two in the game and try again.";
        return null;
    }

    /// <summary>
    /// Works out a new contract for <paramref name="person"/> with <paramref name="team"/>: a team-mate's
    /// contract copied into the pool's first free slot and made his. Returns the writes, to be made
    /// after everything else has been checked.
    /// </summary>
    private (nint Slot, byte[] Bytes, nint Header, byte[] HeaderBytes) PlanSigning(nint person, nint team, string squadList, string contractAt)
    {
        var def = _def.ContractPool!;
        if (SigningProblem() is { } problem) throw new NotSupportedException(problem);
        var pool = FindContractPool()!.Value;
        var slot = pool.FirstFree;
        var nextFree = _memory.ReadPointer(slot);

        var template = PickTemplate(person, team, squadList, contractAt)
                       ?? throw new NotSupportedException("The new club's first team has no player contract to model the new one on.");
        var bytes = _memory.ReadBytes(template, def.Size);
        void Q(string at, long v) => BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan((int)Off(at)), v);

        Q(def.Owner, person);
        foreach (var t in def.Teams) Q(t, team);
        bytes[Off(def.Job)] = (byte)def.PlayerJob;
        var date = GameDate;
        foreach (var at in def.Dates)
        {
            var o = (int)Off(at);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(o)) & ~0x1FF;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(o), (ushort)(flags | (date.DayOfYear - 1 + _def.DateDayBase)));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(o + 2), (ushort)date.Year);
        }
        if (def.SquadNumber is { } sn) bytes[Off(sn)] = 255;
        if (def.Listing is { } l) bytes[Off(l)] = 0;
        foreach (var at in def.Cleared) Q(at, 0);

        var header = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(header, nextFree);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), pool.Free - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), pool.Used + 1);
        return (slot, bytes, pool.Header + 24, header);
    }

    /// <summary>
    /// The contract of a player in <paramref name="team"/>'s squad to copy: one whose squad status fits
    /// (a keeper's for a keeper), nearest in current ability.
    /// </summary>
    private nint? PickTemplate(nint person, nint team, string squadList, string contractAt)
    {
        var def = _def.ContractPool!;
        var offset = _snapshot.ObjectOffset.GetValueOrDefault(person);
        var player = FieldsFor(EntityKind.Player);
        int Ability(nint p) => player?.GetValueOrDefault("CurrentAbility") is { IsMapped: true } f ? (int)ReadRaw(p, f) : 0;
        bool Keeper(nint p) => player?.GetValueOrDefault("Pos.GK") is { IsMapped: true } f && ReadRaw(p, f) >= 15;
        var mine = Ability(person);
        var keeper = Keeper(person);

        (nint Contract, int Score)? best = null;
        foreach (var obj in ReadPointerList(team + Off(squadList)))
        {
            var p = obj + offset;
            if (!TryReadPointer(p + Off(contractAt), out var c) || c == 0) continue;
            if (!TryReadPointer(c + Off(def.Owner), out var owner) || owner != p) continue;
            if (!TryReadPointer(c + Off(def.Teams[0]), out var t) || t != team) continue;
            var status = TryReadU32(c + Off(def.SquadStatus)) is { } s ? s & 0xFF : 0;
            var fits = def.KeeperStatuses.Contains(status) == keeper;
            var score = Math.Abs(Ability(p) - mine) + (fits ? 0 : 1000);
            if (best is null || score < best.Value.Score) best = (c, score);
        }
        return best?.Contract;
    }

    /// <summary>Called once the RTTI classes are known: the vtables a move needs.</summary>
    private void NoteMoveClasses(IReadOnlyDictionary<string, RttiClass> byName)
    {
        static nint Primary(RttiClass c) => c.Vtables.FirstOrDefault(v => v.ObjectOffset == 0)?.Address ?? 0;
        _selectionVtable = _def.Selections is { } s && byName.TryGetValue(s.Class, out var sc) ? Primary(sc) : 0;
        _contractVtable = _def.ContractPool is { } c && byName.TryGetValue(c.Class, out var cc) ? Primary(cc) : 0;
        _nativeTransferFn = ResolveNativeTransferFunction(byName);
        ResolveNativeActionFunctions(byName);
    }

    // ---- native in-game engine transfer (with Done Deal news, social reactions & career history) ----

    internal const uint NativeTransferSuccessCode = 100;
    private static readonly TimeSpan NativeTransferTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Resolved address of the game engine's native immediate-transfer function (0 when unavailable).</summary>
    internal nint NativeTransferFunction => _nativeTransferFn;

    public bool CanExecuteNativeTransfer =>
        !IsReadOnly
        && !IsStale
        && _def.NativeTransfer is not null
        && _nativeTransferFn != 0
        && _memory is IRemoteCodeExecutor { CanExecuteRemoteCode: true };

    private nint ResolveNativeTransferFunction(IReadOnlyDictionary<string, RttiClass> byName)
    {
        if (_def.NativeTransfer is not { } cfg) return 0;
        if (string.IsNullOrWhiteSpace(cfg.HandlerClass) || string.IsNullOrWhiteSpace(cfg.CallPattern)) return 0;
        if (!byName.TryGetValue(cfg.HandlerClass, out var handlerClass)) return 0;
        var vt = handlerClass.Vtables.FirstOrDefault(v => v.ObjectOffset == 0)?.Address ?? 0;
        if (vt == 0) return 0;
        return ResolveNativeTransferFromVtable(_memory, _moduleBase, _moduleSize, vt, cfg);
    }

    internal static nint ResolveNativeTransferFromVtable(
        IMemoryAccess memory, nint moduleBase, long moduleSize, nint handlerVtable, NativeTransferDef cfg)
    {
        if (handlerVtable == 0 || cfg.HandlerSlot < 0 || cfg.ScanBytes <= 0) return 0;
        var moduleEnd = moduleBase + (nint)moduleSize;
        var slotAddr = handlerVtable + (nint)(cfg.HandlerSlot * 8);
        var buf8 = new byte[8];
        if (!memory.Read(slotAddr, buf8)) return 0;
        var handlerFn = (nint)BinaryPrimitives.ReadInt64LittleEndian(buf8);
        if (handlerFn < moduleBase || handlerFn >= moduleEnd) return 0;

        var code = new byte[cfg.ScanBytes];
        if (!memory.Read(handlerFn, code)) return 0;
        var sig = SignatureScanner.Parse(cfg.CallPattern);
        var hit = SignatureScanner.IndexOf(code, sig);
        if (hit < 0) return 0;

        var callAt = hit + cfg.CallOpcodeOffset;
        if (callAt < 0 || callAt + 5 > code.Length || code[callAt] != 0xE8) return 0;
        var disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(callAt + 1, 4));
        var target = handlerFn + callAt + 5 + disp;
        if (target < moduleBase || target >= moduleEnd) return 0;
        return target;
    }

    /// <summary>
    /// Builds the 64-byte parameter block passed in <c>RCX</c> to <see cref="BuildNativeTransferStub"/>:
    /// <c>+0x00 buyingTeam, +0x08 playerPerson, +0x10 actorPerson, +0x18 transferFn, +0x20 feePounds,
    /// +0x24 playerCastSlot, +0x28 actorCastSlot, +0x2C resultCode</c>.
    /// </summary>
    internal static byte[] BuildNativeTransferParams(
        nint buyingTeam, nint playerPerson, nint actorPerson, nint transferFn,
        int feePounds, int playerCastSlot, int actorCastSlot)
    {
        var block = new byte[0x40];
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(0x00), buyingTeam);
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(0x08), playerPerson);
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(0x10), actorPerson);
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(0x18), transferFn);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(0x20), feePounds);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(0x24), playerCastSlot);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(0x28), actorCastSlot);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(0x2C), 0);
        return block;
    }

    /// <summary>
    /// Builds a 98-byte Windows x64 trampoline stub that resolves <c>playerPerson-&gt;as_player()</c>
    /// and <c>actorPerson-&gt;as_human()</c> via their vtable slots and calls
    /// <c>ImmediateTransfer(buyingTeam, playerObj, humanObj, feePounds)</c>.
    /// </summary>
    internal static byte[] BuildNativeTransferStub() =>
    [
        // Prologue: push rbx, rsi, rdi (aligns RSP to 0 mod 16); sub rsp, 0x20 (32-byte shadow space)
        0x53, 0x56, 0x57,
        0x48, 0x83, 0xEC, 0x20,
        0x48, 0x89, 0xCB,                         // mov rbx, rcx (param block)

        // 1. rsi = playerPerson->vtable[playerCastSlot](playerPerson)
        0x48, 0x8B, 0x4B, 0x08,                   // mov rcx, [rbx+0x08]
        0x48, 0x8B, 0x01,                         // mov rax, [rcx]
        0x8B, 0x53, 0x24,                         // mov edx, [rbx+0x24]
        0xFF, 0x14, 0x10,                         // call qword ptr [rax+rdx]
        0x48, 0x85, 0xC0,                         // test rax, rax
        0x75, 0x07,                               // jnz +7 (-> 0x23)
        0xB8, 0x01, 0x00, 0x00, 0x00,             // mov eax, 1 (player cast null)
        0xEB, 0x34,                               // jmp +0x34 (-> 0x57 done)
        0x48, 0x89, 0xC6,                         // mov rsi, rax

        // 2. rdi = actorPerson->vtable[actorCastSlot](actorPerson)
        0x48, 0x8B, 0x4B, 0x10,                   // mov rcx, [rbx+0x10]
        0x48, 0x8B, 0x01,                         // mov rax, [rcx]
        0x8B, 0x53, 0x28,                         // mov edx, [rbx+0x28]
        0xFF, 0x14, 0x10,                         // call qword ptr [rax+rdx]
        0x48, 0x85, 0xC0,                         // test rax, rax
        0x75, 0x07,                               // jnz +7 (-> 0x3F)
        0xB8, 0x02, 0x00, 0x00, 0x00,             // mov eax, 2 (actor cast null)
        0xEB, 0x18,                               // jmp +0x18 (-> 0x57 done)
        0x48, 0x89, 0xC7,                         // mov rdi, rax

        // 3. Call ImmediateTransfer(rcx = buyingTeam, rdx = playerObj, r8 = humanObj, r9d = feePounds)
        0x48, 0x8B, 0x0B,                         // mov rcx, [rbx+0x00]
        0x48, 0x89, 0xF2,                         // mov rdx, rsi
        0x49, 0x89, 0xF8,                         // mov r8, rdi
        0x44, 0x8B, 0x4B, 0x20,                   // mov r9d, [rbx+0x20]
        0xFF, 0x53, 0x18,                         // call qword ptr [rbx+0x18]
        0xB8, 0x64, 0x00, 0x00, 0x00,             // mov eax, 100 (success)

        // done (0x57): record resultCode, restore stack & registers, return eax
        0x89, 0x43, 0x2C,                         // mov [rbx+0x2C], eax
        0x48, 0x83, 0xC4, 0x20,                   // add rsp, 0x20
        0x5F, 0x5E, 0x5B,                         // pop rdi; pop rsi; pop rbx
        0xC3,                                     // ret
    ];

    private Entity? ResolveActiveHumanActor()
    {
        var humans = _snapshot.HumanManagers;
        if (humans.Count == 0) return null;
        // Prefer a human manager linked to a club (skips FM27's clubless online profile copy).
        if (Supports(EntityKind.Staff, "Contract.Club"))
        {
            foreach (var h in humans)
            {
                if (!IsEntityIdentityValid(h)) continue;
                try
                {
                    if (Read(h, "Contract.Club") is int) return h;
                }
                catch { }
            }
        }
        return humans.FirstOrDefault(IsEntityIdentityValid);
    }

    public string? NativeTransferProblem(Entity player, Entity toClub, long fee)
    {
        if (IsReadOnly) return ReadOnlyReason ?? "This save is opened in read-only mode.";
        if (CheckStale()) return new StaleDataException().Message;
        if (_def.NativeTransfer is not { } cfg || _nativeTransferFn == 0)
            return "Official in-game engine transfer isn't available for this game build.";
        if (_memory is not IRemoteCodeExecutor { CanExecuteRemoteCode: true })
            return "The editor doesn't have permission to run an in-game engine transfer on this process.";
        if (player.Kind != EntityKind.Player) return "Only players can be transferred.";
        if (toClub.Kind != EntityKind.Club) return "Pick a club to move to.";
        if (!IsEntityIdentityValid(player)) return new StaleEntityException(player).Message;
        if (!IsEntityIdentityValid(toClub)) return new StaleEntityException(toClub).Message;
        if (fee is < 0 or > int.MaxValue) return $"Transfer fee must be between 0 and {int.MaxValue:N0} pounds for an official in-game transfer.";
        try
        {
            if (Follow(toClub.Address, cfg.ClubTeamPath) is not { } buyingTeam || buyingTeam == 0)
                return "That club has no first team to transfer into.";
            if (cfg.TeamClubPath is { Count: > 0 } clubPath && Follow(buyingTeam, clubPath) != toClub.Address)
                return "That club's first team link failed safety verification.";
        }
        catch (MemoryAccessException ex) { return ex.Message; }
        if (ResolveActiveHumanActor() is null)
            return "No active human manager was found in this save for an official in-game transfer.";
        return null;
    }

    public void ExecuteNativeTransfer(Entity player, Entity toClub, long fee)
    {
        if (NativeTransferProblem(player, toClub, fee) is { } problem)
            throw new InvalidOperationException(problem);

        var cfg = _def.NativeTransfer!;
        var executor = (IRemoteCodeExecutor)_memory;
        var buyingTeam = Follow(toClub.Address, cfg.ClubTeamPath)!.Value;
        var actor = ResolveActiveHumanActor()!;
        var playerCastSlot = (int)Off(cfg.PlayerCastSlot);
        var actorCastSlot = (int)Off(cfg.ActorCastSlot);

        var paramBlock = BuildNativeTransferParams(
            buyingTeam, player.Address, actor.Address, _nativeTransferFn,
            (int)fee, playerCastSlot, actorCastSlot);
        var stub = BuildNativeTransferStub();

        var result = executor.ExecuteRemoteStub(paramBlock, stub, NativeTransferTimeout);
        NotifyMemoryWritten();
        if (!result.Completed)
            throw new InvalidOperationException(result.Error ?? "Football Manager did not finish the transfer in time.");

        var code = result.OutputParamBlock.Length >= 0x30
            ? BinaryPrimitives.ReadInt32LittleEndian(result.OutputParamBlock.AsSpan(0x2C, 4))
            : (int)result.ExitCode;
        if (code == 1)
            throw new InvalidOperationException("The game could not resolve the player record for transfer. Try pressing Re-read first.");
        if (code == 2)
            throw new InvalidOperationException("The game could not resolve the human manager record for transfer. Try pressing Re-read first.");
        if (code != NativeTransferSuccessCode)
            throw new InvalidOperationException($"The game engine returned an unexpected transfer status ({code}).");
    }

    /// <summary>For unit tests on fake memory: installs a resolved native transfer function address and optional human managers.</summary>
    internal void UseNativeTransferFunction(nint transferFn, IEnumerable<Entity>? humanManagers = null)
    {
        _nativeTransferFn = transferFn;
        if (humanManagers is null) return;
        var s = _snapshot;
        _snapshot = new DatabaseSnapshot
        {
            Entities = s.Entities,
            ById = s.ById,
            ByAddress = s.ByAddress,
            ObjectOffset = s.ObjectOffset,
            ExpectedVtable = s.ExpectedVtable,
            PersonByObjectStart = s.PersonByObjectStart,
            HumanManagers = humanManagers.ToList(),
            Selections = s.Selections,
        };
    }

    // ---- native in-game single-player & squad-wide actions (remove injuries, unhappiness, bans) ----

    internal const uint NativeActionSuccessCode = 100;
    private static readonly TimeSpan NativeActionTimeout = TimeSpan.FromSeconds(5);

    internal nint NativeActionFunction(NativePlayerAction action) => _nativeActionFns.GetValueOrDefault(action);

    private void ResolveNativeActionFunctions(IReadOnlyDictionary<string, RttiClass> byName)
    {
        _nativeActionFns.Clear();
        if (_def.NativeActions is not { Count: > 0 } actions) return;
        foreach (var (name, cfg) in actions)
        {
            if (!Enum.TryParse<NativePlayerAction>(name, ignoreCase: true, out var action)) continue;
            if (string.IsNullOrWhiteSpace(cfg.HandlerClass)
                || string.IsNullOrWhiteSpace(cfg.HelperPattern)
                || string.IsNullOrWhiteSpace(cfg.TargetPattern))
                continue;
            if (!byName.TryGetValue(cfg.HandlerClass, out var handlerClass)) continue;
            var vt = handlerClass.Vtables.FirstOrDefault(v => v.ObjectOffset == 0)?.Address ?? 0;
            if (vt == 0) continue;
            var fn = ResolveNativeActionFromVtable(_memory, _moduleBase, _moduleSize, vt, cfg);
            if (fn != 0) _nativeActionFns[action] = fn;
        }
    }

    internal static nint ResolveNativeActionFromVtable(
        IMemoryAccess memory, nint moduleBase, long moduleSize, nint handlerVtable, NativeActionDef cfg)
    {
        if (handlerVtable == 0 || cfg.HandlerSlot < 0 || cfg.HelperScanBytes <= 0 || cfg.TargetScanBytes <= 0) return 0;
        var moduleEnd = moduleBase + (nint)moduleSize;
        var buf8 = new byte[8];
        if (!memory.Read(handlerVtable + (nint)(cfg.HandlerSlot * 8), buf8)) return 0;
        var slotFn = (nint)BinaryPrimitives.ReadInt64LittleEndian(buf8);
        if (slotFn < moduleBase || slotFn >= moduleEnd) return 0;

        var helperFn = ResolveCallTarget(memory, moduleBase, moduleEnd, slotFn, cfg.HelperScanBytes, cfg.HelperPattern, cfg.HelperOpcodeOffset);
        if (helperFn == 0) return 0;
        return ResolveCallTarget(memory, moduleBase, moduleEnd, helperFn, cfg.TargetScanBytes, cfg.TargetPattern, cfg.TargetOpcodeOffset);
    }

    private static nint ResolveCallTarget(
        IMemoryAccess memory, nint moduleBase, nint moduleEnd, nint fnStart, int scanBytes, string pattern, int opcodeOffset)
    {
        var code = new byte[scanBytes];
        if (!memory.Read(fnStart, code)) return 0;
        var sig = SignatureScanner.Parse(pattern);
        var hit = SignatureScanner.IndexOf(code, sig);
        if (hit < 0) return 0;
        var callAt = hit + opcodeOffset;
        if (callAt < 0 || callAt + 5 > code.Length || code[callAt] != 0xE8) return 0;
        var disp = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(callAt + 1, 4));
        var target = fnStart + callAt + 5 + disp;
        return target >= moduleBase && target < moduleEnd ? target : 0;
    }

    /// <summary>
    /// Builds the 32-byte parameter block passed in <c>RCX</c> to <see cref="BuildNativePlayerActionStub"/>:
    /// <c>+0x00 playerPerson, +0x08 actionFn, +0x10 playerCastSlot, +0x14 resultCode</c>.
    /// </summary>
    internal static byte[] BuildNativePlayerActionParams(nint playerPerson, nint actionFn, int playerCastSlot)
    {
        var block = new byte[0x20];
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(0x00), playerPerson);
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(0x08), actionFn);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(0x10), playerCastSlot);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(0x14), 0);
        return block;
    }

    /// <summary>
    /// Builds a 52-byte Windows x64 trampoline stub (16-byte stack aligned) that calls
    /// <c>playerPerson-&gt;as_player()</c> via <c>vtable[playerCastSlot]</c> and invokes
    /// <c>actionFn(playerObj)</c>.
    /// </summary>
    internal static byte[] BuildNativePlayerActionStub() =>
    [
        // Prologue: push rbx (aligns RSP to 0 mod 16); sub rsp, 0x20 (32-byte shadow space)
        0x53,
        0x48, 0x83, 0xEC, 0x20,
        0x48, 0x89, 0xCB,                         // mov rbx, rcx (param block)

        // 1. rax = playerPerson->vtable[playerCastSlot](playerPerson)
        0x48, 0x8B, 0x0B,                         // mov rcx, [rbx+0x00]
        0x48, 0x8B, 0x01,                         // mov rax, [rcx]
        0x8B, 0x53, 0x10,                         // mov edx, [rbx+0x10]
        0xFF, 0x14, 0x10,                         // call qword ptr [rax+rdx]
        0x48, 0x85, 0xC0,                         // test rax, rax
        0x75, 0x07,                               // jnz +7 (-> 0x20)
        0xB8, 0x01, 0x00, 0x00, 0x00,             // mov eax, 1 (player cast null)
        0xEB, 0x0B,                               // jmp +0x0B (-> 0x2B done)

        // 2. Call actionFn(rcx = playerObj)
        0x48, 0x89, 0xC1,                         // mov rcx, rax
        0xFF, 0x53, 0x08,                         // call qword ptr [rbx+0x08]
        0xB8, 0x64, 0x00, 0x00, 0x00,             // mov eax, 100 (success)

        // done (0x2B): record resultCode, restore stack & rbx, return eax
        0x89, 0x43, 0x14,                         // mov [rbx+0x14], eax
        0x48, 0x83, 0xC4, 0x20,                   // add rsp, 0x20
        0x5B,                                     // pop rbx
        0xC3,                                     // ret
    ];

    public bool CanExecuteNativeAction(NativePlayerAction action) =>
        !IsReadOnly
        && !IsStale
        && _nativeActionFns.GetValueOrDefault(action) != 0
        && _memory is IRemoteCodeExecutor { CanExecuteRemoteCode: true };

    public string? NativeActionProblem(Entity target, NativePlayerAction action)
    {
        if (IsReadOnly) return ReadOnlyReason ?? "This save is opened in read-only mode.";
        if (CheckStale()) return new StaleDataException().Message;
        if (_nativeActionFns.GetValueOrDefault(action) == 0)
            return $"Native in-game '{action}' isn't available for this game build.";
        if (_memory is not IRemoteCodeExecutor { CanExecuteRemoteCode: true })
            return "The editor doesn't have permission to run native in-game actions on this process.";
        if (target.Kind is not (EntityKind.Player or EntityKind.Club))
            return "Native actions apply to a player or a club squad.";
        if (!IsEntityIdentityValid(target)) return new StaleEntityException(target).Message;
        return null;
    }

    public int ExecuteNativeAction(Entity target, NativePlayerAction action)
    {
        if (NativeActionProblem(target, action) is { } problem)
            throw new InvalidOperationException(problem);

        var actionFn = _nativeActionFns[action];
        var castSlotStr = _def.NativeActions?.TryGetValue(action.ToString(), out var cfg) == true
            ? cfg.PlayerCastSlot
            : _def.NativeTransfer?.PlayerCastSlot ?? "0x678";
        var playerCastSlot = (int)Off(castSlotStr);
        var executor = (IRemoteCodeExecutor)_memory;
        var stub = BuildNativePlayerActionStub();

        var targets = target.Kind == EntityKind.Player
            ? new[] { target }
            : GetClubPlayers(target).Where(IsEntityIdentityValid).ToArray();

        var affected = 0;
        foreach (var player in targets)
        {
            if (target.Kind == EntityKind.Club && !PlayerNeedsAction(player, action))
                continue;
            ExecuteSinglePlayerNativeAction(executor, stub, player.Address, actionFn, playerCastSlot, action);
            affected++;
        }
        if (affected > 0) NotifyMemoryWritten();
        return affected;
    }

    private bool PlayerNeedsAction(Entity player, NativePlayerAction action)
    {
        try
        {
            return action switch
            {
                NativePlayerAction.RemoveInjuries => !Supports(EntityKind.Player, "IsInjured") || Read(player, "IsInjured") is true,
                NativePlayerAction.RemoveBans => !Supports(EntityKind.Player, "IsBanned") || Read(player, "IsBanned") is true,
                NativePlayerAction.RemoveUnhappiness => true,
                _ => true,
            };
        }
        catch { return true; }
    }

    private static void ExecuteSinglePlayerNativeAction(
        IRemoteCodeExecutor executor, byte[] stub, nint playerPerson, nint actionFn, int playerCastSlot, NativePlayerAction action)
    {
        var paramBlock = BuildNativePlayerActionParams(playerPerson, actionFn, playerCastSlot);
        var result = executor.ExecuteRemoteStub(paramBlock, stub, NativeActionTimeout);
        if (!result.Completed)
            throw new InvalidOperationException(result.Error ?? $"Football Manager did not finish '{action}' in time.");
        var code = result.OutputParamBlock.Length >= 0x18
            ? BinaryPrimitives.ReadInt32LittleEndian(result.OutputParamBlock.AsSpan(0x14, 4))
            : (int)result.ExitCode;
        if (code == 1)
            throw new InvalidOperationException("The game could not resolve the player record. Try pressing Refresh first.");
        if (code != NativeActionSuccessCode)
            throw new InvalidOperationException($"The game engine returned an unexpected status ({code}) for '{action}'.");
    }

    /// <summary>For unit tests on fake memory: installs a resolved native player action function address.</summary>
    internal void UseNativeActionFunction(NativePlayerAction action, nint fn) => _nativeActionFns[action] = fn;

    public string? WriteProblem(Entity entity, string key, object? value)
    {
        if (IsReadOnly) return ReadOnlyReason ?? "This save is opened in read-only mode.";
        if (IsStale) return new StaleDataException().Message;
        if (!IsEntityIdentityValid(entity)) return new StaleEntityException(entity).Message;
        var field = Field(entity.Kind, key);
        if (field is { LoanTermination: { } loanTerm })
        {
            if (value is not null) return "Loans can only be terminated (cleared), not created or reassigned.";
            try
            {
                _ = PlanLoanTermination(entity, field, loanTerm, PropertyCatalog.Get(entity.Kind, key));
                return null;
            }
            catch (Exception ex) when (ex is NotSupportedException or MemoryAccessException) { return ex.Message; }
        }
        if (field is not { StoreAt: { } storeAt } || value is null) return null;
        try
        {
            return Locate(entity.Address, storeAt) is null ? SigningProblem() : null;
        }
        catch (MemoryAccessException ex) { return ex.Message; }
    }

    /// <summary>For tests on fake memory, which has no RTTI: the classes a move needs and the selections.</summary>
    internal void UseMoveClasses(nint selectionVtable, IEnumerable<nint> selections, nint contractVtable)
    {
        _selectionVtable = selectionVtable;
        var s = _snapshot;
        _snapshot = new DatabaseSnapshot
        {
            Entities = s.Entities,
            ById = s.ById,
            ByAddress = s.ByAddress,
            ObjectOffset = s.ObjectOffset,
            ExpectedVtable = s.ExpectedVtable,
            PersonByObjectStart = s.PersonByObjectStart,
            HumanManagers = s.HumanManagers,
            Selections = selections.ToList(),
        };
        _contractVtable = contractVtable;
    }
}
