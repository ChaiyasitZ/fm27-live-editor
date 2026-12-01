using System.Buffers.Binary;
using FMOpenEditor.Core.Definitions;
using FMOpenEditor.Core.Memory;
using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Data;

public sealed partial class LiveDatabase
{
    private const int MaxEntries = 256;

    /// <summary>Address of the first entry of <paramref name="list"/> whose key matches, or null.</summary>
    private (nint Begin, nint End, nint Entry)? FindEntry(nint list, ListEntryDef entry)
    {
        var begin = _memory.ReadPointer(list);
        var end = _memory.ReadPointer(list + 8);
        if (begin == 0 || end <= begin || (end - begin) % entry.Stride != 0 || (end - begin) / entry.Stride > MaxEntries)
            return null;
        var keyAt = entry.ParsedKeyOffset;
        for (var e = begin; e < end; e += entry.Stride)
            if ((long)ReadNumber(e + keyAt, entry.KeyType) == entry.Key) return (begin, end, e);
        return null;
    }

    private object? ReadEntry(nint list, FieldDef field, ListEntryDef entry, ValueKind kind)
    {
        if (FindEntry(list, entry) is not { } found) return null;
        var raw = (long)ReadNumber(found.Entry + entry.ParsedValueOffset, field.Type);
        if (entry.NoValue is { } none && raw == none) return null;
        var shown = Math.Round(raw / field.Scale);
        return kind == ValueKind.Money ? (object)(long)shown : (int)shown;
    }

    private void WriteEntry(nint list, FieldDef field, ListEntryDef entry, PropertyDef prop, object? value)
    {
        var found = FindEntry(list, entry);
        var amount = value is null ? 0 : Values.ToDouble(value);
        if (amount == 0)
        {
            if (found is not { } f) return;
            // Take the entry out: the ones after it move up, and the list ends one entry earlier.
            var tail = (int)(f.End - f.Entry - entry.Stride);
            if (tail > 0) Put(f.Entry, _memory.ReadBytes(f.Entry + entry.Stride, tail));
            Put(f.End - entry.Stride, new byte[entry.Stride]);
            Put(list + 8, BitConverter.GetBytes((long)(f.End - entry.Stride)));
            return;
        }
        if (found is not { } at)
            throw new NotSupportedException(
                $"This contract has no {prop.Label.ToLowerInvariant()} to change, and adding one needs room the game's list may not have.");
        WriteNumber(at.Entry + (nint)GameDefinition.ParseOffset(entry.ValueOffset), field, amount * field.Scale);
    }

    private static readonly CohesionLayoutDef DefaultCohesionLayout = new();
    private static readonly TacticalLayoutDef DefaultTacticalLayout = new();

    private IEnumerable<nint> SquadPlayers(nint squadVector)
    {
        var snap = _snapshot;
        foreach (var ptr in ReadPointerList(squadVector))
        {
            if (ptr == 0) continue;
            if (snap.PersonByObjectStart.TryGetValue(ptr, out var person))
            {
                if (snap.ByAddress.TryGetValue(person, out var playerEntity) && !IsEntityIdentityValid(playerEntity))
                    continue;
                yield return person;
            }
        }
    }

    private nint? FindCohesionEntry(nint personAddr, nint list, CohesionLayoutDef layout, int? clubRowIndex = null)
    {
        var stride = layout.Stride;
        if (stride <= 0) return null;
        var begin = _memory.ReadPointer(list);
        var end = _memory.ReadPointer(list + 8);
        if (begin == 0 || end <= begin || (end - begin) % stride != 0 || (end - begin) / stride > MaxEntries) return null;

        var rowAt = layout.ParsedOwnerRowOffset;
        var typeAt = layout.ParsedOwnerTypeOffset;
        var kindAt = layout.ParsedKindOffset;
        var clubRowAt = layout.ParsedClubRowIndexOffset;

        if (clubRowIndex is null
            && Field(EntityKind.Player, "Contract.Club") is { } clubField
            && FieldAddress(personAddr, clubField) is { } clubPtrAddr
            && _memory.ReadPointer(clubPtrAddr) is var clubAddr and not 0)
        {
            clubRowIndex = _memory.ReadInt32(clubAddr + clubRowAt);
        }

        if (clubRowIndex is { } targetRow)
        {
            for (var e = end - stride; e >= begin; e -= stride)
            {
                if (_memory.ReadByte(e + kindAt) == layout.Kind
                    && layout.OwnerTypes.Contains(_memory.ReadByte(e + typeAt))
                    && _memory.ReadInt32(e + rowAt) == targetRow)
                    return e;
            }
        }

        for (var e = end - stride; e >= begin; e -= stride)
            if (_memory.ReadByte(e + kindAt) == layout.Kind && _memory.ReadByte(e + typeAt) == layout.ClubOwnerType) return e;
        for (var e = end - stride; e >= begin; e -= stride)
            if (_memory.ReadByte(e + kindAt) == layout.Kind && layout.OwnerTypes.Contains(_memory.ReadByte(e + typeAt))) return e;
        return null;
    }

    private int? ReadPlayerTeamCohesion(nint personAddr, FieldDef playerField, int? clubRowIndex = null)
    {
        var layout = playerField.Cohesion ?? DefaultCohesionLayout;
        if (FieldAddress(personAddr, playerField) is not { } list) return null;
        if (FindCohesionEntry(personAddr, list, layout, clubRowIndex) is not { } entry) return null;
        return (int)Math.Round(_memory.ReadByte(entry + layout.ParsedValueOffset) / playerField.Scale);
    }

    private bool WritePlayerTeamCohesion(nint personAddr, FieldDef playerField, double amount, int? clubRowIndex = null)
    {
        var layout = playerField.Cohesion ?? DefaultCohesionLayout;
        if (FieldAddress(personAddr, playerField) is not { } list) return false;
        if (FindCohesionEntry(personAddr, list, layout, clubRowIndex) is not { } entry) return false;
        var raw = (byte)Math.Clamp(Math.Round(amount * playerField.Scale), 0, layout.MaxRaw);
        Put(entry + layout.ParsedValueOffset, [raw]);
        return true;
    }

    private object? ReadTeamCohesion(nint recordBase, FieldDef field)
    {
        if (_snapshot.ByAddress.TryGetValue(recordBase, out var ent) && ent.Kind == EntityKind.Club)
        {
            if (FieldAddress(recordBase, field) is not { } squadVec) return null;
            if (Field(EntityKind.Player, "TeamCohesion") is not { } playerField) return null;
            var layout = playerField.Cohesion ?? field.Cohesion ?? DefaultCohesionLayout;
            var clubRowIndex = _memory.ReadInt32(recordBase + layout.ParsedClubRowIndexOffset);
            var sum = 0;
            var count = 0;
            foreach (var p in SquadPlayers(squadVec))
            {
                if (ReadPlayerTeamCohesion(p, playerField, clubRowIndex) is { } v)
                {
                    sum += v;
                    count++;
                }
            }
            return count == 0 ? null : (int)Math.Round(sum / (double)count);
        }
        return ReadPlayerTeamCohesion(recordBase, field);
    }

    private void WriteTeamCohesion(Entity entity, FieldDef field, PropertyDef prop, object? value)
    {
        var amount = value is null ? 0 : Values.ToDouble(value);
        if (entity.Kind == EntityKind.Club)
        {
            var squadVec = FieldAddress(entity.Address, field)
                           ?? throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
            var playerField = Field(EntityKind.Player, "TeamCohesion")
                              ?? throw new NotSupportedException($"Player.TeamCohesion is not mapped for {_def.Version}.");
            var layout = playerField.Cohesion ?? field.Cohesion ?? DefaultCohesionLayout;
            var clubRowIndex = _memory.ReadInt32(entity.Address + layout.ParsedClubRowIndexOffset);
            var wrote = false;
            foreach (var p in SquadPlayers(squadVec))
                wrote |= WritePlayerTeamCohesion(p, playerField, amount, clubRowIndex);
            if (!wrote)
                throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
            return;
        }
        if (!WritePlayerTeamCohesion(entity.Address, field, amount))
            throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
    }

    private int? ReadPlayerTacticalFamiliarity(nint personAddr, FieldDef playerField)
    {
        if (FieldAddress(personAddr, playerField) is not { } tactAddr || tactAddr == 0) return null;
        var layout = playerField.Tactical ?? DefaultTacticalLayout;
        var mask = layout.ParsedInstructionMask;
        var iStride = layout.InstructionStride;
        long sum = 0;
        var count = 0;
        foreach (var slot in layout.ParsedInstructionSlots)
        {
            var begin = _memory.ReadPointer(tactAddr + slot);
            var end = _memory.ReadPointer(tactAddr + slot + 8);
            if (begin == 0 || end <= begin || iStride <= 0 || (end - begin) % iStride != 0 || (end - begin) > layout.MaxInstructionBytes) continue;
            for (var e = begin; e < end; e += iStride)
            {
                sum += _memory.ReadUInt32(e) & mask;
                count++;
            }
        }
        var fSlot = layout.ParsedFormationSlot;
        var fStride = layout.FormationStride;
        var fValAt = layout.ParsedFormationValueOffset;
        var fBegin = _memory.ReadPointer(tactAddr + fSlot);
        var fEnd = _memory.ReadPointer(tactAddr + fSlot + 8);
        if (fBegin != 0 && fEnd > fBegin && fStride > 0 && (fEnd - fBegin) % fStride == 0 && (fEnd - fBegin) <= fStride * layout.MaxFormationEntries)
        {
            for (var e = fBegin; e < fEnd; e += fStride)
            {
                sum += _memory.ReadUInt16(e + fValAt);
                count++;
            }
        }
        return count == 0 ? null : (int)Math.Round(sum / (count * playerField.Scale));
    }

    private bool WritePlayerTacticalFamiliarity(nint personAddr, FieldDef playerField, double amount)
    {
        if (FieldAddress(personAddr, playerField) is not { } tactAddr || tactAddr == 0) return false;
        var layout = playerField.Tactical ?? DefaultTacticalLayout;
        var mask = layout.ParsedInstructionMask;
        var iStride = layout.InstructionStride;
        var raw = (uint)Math.Clamp(Math.Round(amount * playerField.Scale), 0, layout.MaxRaw);
        var wrote = false;
        foreach (var slot in layout.ParsedInstructionSlots)
        {
            var begin = _memory.ReadPointer(tactAddr + slot);
            var end = _memory.ReadPointer(tactAddr + slot + 8);
            if (begin == 0 || end <= begin || iStride <= 0 || (end - begin) % iStride != 0 || (end - begin) > layout.MaxInstructionBytes) continue;
            for (var e = begin; e < end; e += iStride)
            {
                var old = _memory.ReadUInt32(e);
                var next = (old & ~mask) | (raw & mask);
                Put(e, BitConverter.GetBytes(next));
                wrote = true;
            }
        }
        var fSlot = layout.ParsedFormationSlot;
        var fStride = layout.FormationStride;
        var fValAt = layout.ParsedFormationValueOffset;
        var fBegin = _memory.ReadPointer(tactAddr + fSlot);
        var fEnd = _memory.ReadPointer(tactAddr + fSlot + 8);
        if (fBegin != 0 && fEnd > fBegin && fStride > 0 && (fEnd - fBegin) % fStride == 0 && (fEnd - fBegin) <= fStride * layout.MaxFormationEntries)
        {
            var wordBytes = BitConverter.GetBytes((ushort)raw);
            for (var e = fBegin; e < fEnd; e += fStride)
            {
                Put(e + fValAt, wordBytes);
                wrote = true;
            }
        }
        if (wrote && layout.ParsedDirtyOffset is { } dirtyAt) Put(tactAddr + dirtyAt, [1]);
        return wrote;
    }

    private object? ReadTacticalFamiliarity(nint recordBase, FieldDef field)
    {
        if (_snapshot.ByAddress.TryGetValue(recordBase, out var ent) && ent.Kind == EntityKind.Club)
        {
            if (FieldAddress(recordBase, field) is not { } squadVec) return null;
            if (Field(EntityKind.Player, "TacticalFamiliarity") is not { } playerField) return null;
            var sum = 0;
            var count = 0;
            foreach (var p in SquadPlayers(squadVec))
            {
                if (ReadPlayerTacticalFamiliarity(p, playerField) is { } v)
                {
                    sum += v;
                    count++;
                }
            }
            return count == 0 ? null : (int)Math.Round(sum / (double)count);
        }
        return ReadPlayerTacticalFamiliarity(recordBase, field);
    }

    private void WriteTacticalFamiliarity(Entity entity, FieldDef field, PropertyDef prop, object? value)
    {
        var amount = value is null ? 0 : Values.ToDouble(value);
        if (entity.Kind == EntityKind.Club)
        {
            var squadVec = FieldAddress(entity.Address, field)
                           ?? throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
            var playerField = Field(EntityKind.Player, "TacticalFamiliarity")
                              ?? throw new NotSupportedException($"Player.TacticalFamiliarity is not mapped for {_def.Version}.");
            var wrote = false;
            foreach (var p in SquadPlayers(squadVec))
                wrote |= WritePlayerTacticalFamiliarity(p, playerField, amount);
            if (!wrote)
                throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
            return;
        }
        if (!WritePlayerTacticalFamiliarity(entity.Address, field, amount))
            throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
    }

    private static readonly UnhappinessLayoutDef DefaultUnhappinessLayout = new();

    private IEnumerable<nint> ActiveUnhappinessEntries(nint personAddr, FieldDef field, UnhappinessLayoutDef layout)
    {
        var holders = new List<nint>();
        if (FieldAddress(personAddr, field) is { } mainPtrAddr && _memory.ReadPointer(mainPtrAddr) is var mainHolder and not 0)
            holders.Add(mainHolder);

        if (layout.ParsedSecondaryContractsOffset is { } secOff && _memory.ReadPointer(personAddr + secOff) is var secTable and not 0)
        {
            var cUnhOff = layout.ParsedContractUnhappinessOffset;
            for (var s = 0; s < layout.SecondaryContractSlots; s++)
            {
                if (_memory.ReadPointer(secTable + s * 8) is var c and not 0
                    && _memory.ReadPointer(c + cUnhOff) is var h and not 0
                    && !holders.Contains(h))
                {
                    holders.Add(h);
                }
            }
        }

        var emptyYear = _def.DateDayBase == 1 ? 1900 : 0;
        var countAt = layout.ParsedCountOffset;
        var headAt = layout.ParsedHeadOffset;
        var entriesAt = layout.ParsedEntriesOffset;
        var dateAt = layout.ParsedResolvedDateOffset;
        var ring = layout.RingSize;
        if (ring <= 0) yield break;

        foreach (var holder in holders)
        {
            var count = _memory.ReadByte(holder + countAt);
            if (count == 0 || count > ring) continue;
            var head = _memory.ReadByte(holder + headAt);
            if (head >= ring) continue;
            for (var i = 0; i < count; i++)
            {
                var slot = (head + i) % ring;
                var entry = _memory.ReadPointer(holder + entriesAt + slot * 8);
                if (entry == 0) continue;
                var rawDay = _memory.ReadUInt16(entry + dateAt);
                var rawYear = _memory.ReadUInt16(entry + dateAt + 2);
                if (rawYear == emptyYear && (rawDay & 0x1FF) == _def.DateDayBase)
                    yield return entry;
            }
        }
    }

    private object? ReadUnhappiness(nint personAddr, FieldDef field)
    {
        var layout = field.Unhappiness ?? DefaultUnhappinessLayout;
        var hasContract = FieldAddress(personAddr, field) is not null
                          || (layout.ParsedSecondaryContractsOffset is { } secOff && _memory.ReadPointer(personAddr + secOff) != 0);
        if (!hasContract) return null;
        return ActiveUnhappinessEntries(personAddr, field, layout).Count();
    }

    private void WriteUnhappiness(Entity entity, FieldDef field, PropertyDef prop, object? value)
    {
        var layout = field.Unhappiness ?? DefaultUnhappinessLayout;
        var target = value is null ? 0 : (int)Math.Round(Values.ToDouble(value));
        var active = ActiveUnhappinessEntries(entity.Address, field, layout).ToList();
        if (target != 0)
        {
            if (active.Count == target) return;
            throw new NotSupportedException($"{prop.Label} can be cleared to 0, but new unhappiness reasons cannot be added.");
        }
        if (active.Count == 0) return;

        var today = GameDate;
        var dateAt = layout.ParsedResolvedDateOffset;
        foreach (var entry in active)
        {
            var rawDay = _memory.ReadUInt16(entry + dateAt);
            var flags = (ushort)(rawDay & ~0x1FF);
            var dateBytes = new byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(dateBytes, (ushort)(flags | (today.DayOfYear - 1 + _def.DateDayBase)));
            BinaryPrimitives.WriteUInt16LittleEndian(dateBytes.AsSpan(2), (ushort)today.Year);
            Put(entry + dateAt, dateBytes);
        }
    }

    private object? ReadRelation(nint vecAddr, RelationEntryDef rel)
    {
        if (rel.Stride <= 0) return null;
        var begin = _memory.ReadPointer(vecAddr);
        var end = _memory.ReadPointer(vecAddr + 8);
        if (begin == 0 || end <= begin || (end - begin) % rel.Stride != 0 || (end - begin) / rel.Stride > MaxEntries)
            return null;
        var kindAt = rel.ParsedKindOffset;
        var targetAt = rel.ParsedTargetOffset;
        for (var e = begin; e < end; e += rel.Stride)
        {
            if (_memory.ReadByte(e + kindAt) != rel.Kind) continue;
            var ptr = _memory.ReadPointer(e + targetAt);
            return ptr != 0 && _snapshot.ByAddress.TryGetValue(ptr, out var target) ? target.Id : null;
        }
        return null;
    }

    private void WriteRelation(Entity entity, FieldDef field, RelationEntryDef rel, PropertyDef prop, object? value)
    {
        var stride = rel.Stride;
        if (stride < 16) throw new InvalidDataException($"{prop.Key} relation stride must be at least 16 bytes.");
        var vecAddr = FieldAddress(entity.Address, field)
                      ?? throw new NotSupportedException($"{prop.Label} is empty for this record, so there is nothing to edit in place.");
        var begin = _memory.ReadPointer(vecAddr);
        var end = _memory.ReadPointer(vecAddr + 8);
        var cap = _memory.ReadPointer(vecAddr + 16);
        if (begin == 0 || end < begin || cap < end || (end - begin) % stride != 0 || (cap - begin) % stride != 0 || (cap - begin) / stride > MaxEntries)
            throw new NotSupportedException($"{prop.Label}: the relation list cannot be read safely for this record.");

        var kindAt = rel.ParsedKindOffset;
        var targetAt = rel.ParsedTargetOffset;
        if (value is null)
        {
            var kept = new List<byte[]>();
            var removed = 0;
            for (var e = begin; e < end; e += stride)
            {
                if (_memory.ReadByte(e + kindAt) == rel.Kind) removed++;
                else kept.Add(_memory.ReadBytes(e, stride));
            }
            if (removed == 0) return;
            var totalBytes = (int)(end - begin);
            var packed = new byte[totalBytes];
            for (var i = 0; i < kept.Count; i++) kept[i].CopyTo(packed, i * stride);
            Put(begin, packed);
            Put(vecAddr + 8, BitConverter.GetBytes((long)(begin + kept.Count * stride)));
            return;
        }

        var refKind = prop.RefKind ?? throw new InvalidDataException($"{prop.Key} has no reference kind.");
        if (value is not int id || Find(refKind, id) is not { } target)
            throw new NotSupportedException($"{prop.Label}: target {refKind.ToString().ToLowerInvariant()} not found.");
        EnsureEntityIdentity(target);

        for (var e = begin; e < end; e += stride)
        {
            if (_memory.ReadByte(e + kindAt) == rel.Kind)
            {
                Put(e + targetAt, BitConverter.GetBytes((long)target.Address));
                return;
            }
        }

        var entryBytes = new byte[stride];
        BinaryPrimitives.WriteInt64LittleEndian(entryBytes.AsSpan((int)targetAt), target.Address);
        entryBytes[(int)rel.ParsedCategoryOffset] = (byte)rel.Category;
        entryBytes[(int)kindAt] = (byte)rel.Kind;
        entryBytes[(int)rel.ParsedParam1Offset] = (byte)rel.Param1;
        entryBytes[(int)rel.ParsedParam2Offset] = (byte)rel.Param2;
        BinaryPrimitives.WriteUInt16LittleEndian(entryBytes.AsSpan((int)rel.ParsedTailOffset), (ushort)rel.Tail);

        var count = (int)((end - begin) / stride);
        var capacity = (int)((cap - begin) / stride);
        if (capacity > count)
        {
            Put(end, entryBytes);
            Put(vecAddr + 8, BitConverter.GetBytes((long)(end + stride)));
            return;
        }

        if (StrideBlockRoom(begin, capacity, stride, rel.BlockSizes) is { } blockEnd)
        {
            Put(end, entryBytes);
            var hdr = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(hdr, end + stride);
            BinaryPrimitives.WriteInt64LittleEndian(hdr.AsSpan(8), blockEnd);
            Put(vecAddr + 8, hdr);
            return;
        }

        if (rel.Donors is { } donorKindName && Enum.TryParse<EntityKind>(donorKindName, out var donorKind))
        {
            (nint Vec, nint Begin, int Count, int Cap)? donor = null;
            foreach (var owner in GetAll(donorKind))
            {
                if (owner.Address == entity.Address || FieldAddress(owner.Address, field) is not { } dv || dv == vecAddr) continue;
                var db = _memory.ReadPointer(dv);
                var de = _memory.ReadPointer(dv + 8);
                var dc = _memory.ReadPointer(dv + 16);
                if (db == 0 || de < db || dc < de || (de - db) % stride != 0 || (dc - db) % stride != 0) continue;
                var dCount = (int)((de - db) / stride);
                var dCap = (int)((dc - db) / stride);
                if (dCap > MaxEntries || dCap <= count || dCount > capacity) continue;
                if (donor is null || dCap < donor.Value.Cap) donor = (dv, db, dCount, dCap);
            }
            if (donor is { } give)
            {
                var theirs = give.Count > 0 ? _memory.ReadBytes(give.Begin, give.Count * stride) : null;
                var mine = new byte[(count + 1) * stride];
                if (count > 0) _memory.ReadBytes(begin, count * stride).CopyTo(mine, 0);
                entryBytes.CopyTo(mine, count * stride);
                Put(give.Begin, mine);
                if (theirs is not null) Put(begin, theirs);
                Put(vecAddr, StrideTriple(give.Begin, count + 1, give.Cap, stride));
                Put(give.Vec, StrideTriple(begin, give.Count, capacity, stride));
                return;
            }
        }

        throw new NotSupportedException($"{prop.Label}: the relation list is full and no spare buffer could be borrowed.");
    }

    private nint? StrideBlockRoom(nint begin, int capacity, int stride, List<int>? sizes)
    {
        if (sizes is not { Count: > 0 }) return null;
        var used = capacity * stride;
        if (used <= sizes[0] || used > sizes[^1]) return null;
        var block = sizes.First(s => s >= used);
        if (block - used < stride) return null;
        var capEnd = begin + used;
        byte[] tail;
        try { tail = _memory.ReadBytes(capEnd, block - used); }
        catch (Exception) { return null; }
        if (tail.Length != block - used || tail.Any(x => x != 0)) return null;
        return begin + block / stride * stride;
    }

    private static byte[] StrideTriple(nint begin, int count, int capacity, int stride)
    {
        var b = new byte[24];
        BinaryPrimitives.WriteInt64LittleEndian(b, begin);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(8), begin + count * stride);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), begin + capacity * stride);
        return b;
    }
}
