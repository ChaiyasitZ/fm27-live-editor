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
}
