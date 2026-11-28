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

    private static readonly int[] TacticalInstructionSlots = [0x00, 0x20, 0x40, 0x60, 0x80, 0xA0];

    private IEnumerable<nint> SquadPlayers(nint squadVector)
    {
        foreach (var ptr in ReadPointerList(squadVector))
        {
            if (ptr == 0) continue;
            if (_personByObjectStart.TryGetValue(ptr, out var person)
                || _personByObjectStart.TryGetValue(ptr + 0x288, out person)
                || _personByObjectStart.TryGetValue(ptr + 0x380, out person))
            {
                yield return person;
            }
        }
    }

    private nint? FindCohesionEntry(nint personAddr, nint list, int? clubRowIndex = null)
    {
        var begin = _memory.ReadPointer(list);
        var end = _memory.ReadPointer(list + 8);
        if (begin == 0 || end <= begin || (end - begin) % 8 != 0 || (end - begin) / 8 > MaxEntries) return null;

        if (clubRowIndex is null
            && Field(EntityKind.Player, "Contract.Club") is { } clubField
            && FieldAddress(personAddr, clubField) is { } clubPtrAddr
            && _memory.ReadPointer(clubPtrAddr) is var clubAddr and not 0)
        {
            clubRowIndex = _memory.ReadInt32(clubAddr + 0x8);
        }

        if (clubRowIndex is { } targetRow)
        {
            for (var e = end - 8; e >= begin; e -= 8)
            {
                if (_memory.ReadByte(e + 6) == 0
                    && _memory.ReadByte(e + 4) is 1 or 2
                    && _memory.ReadInt32(e) == targetRow)
                    return e;
            }
        }

        for (var e = end - 8; e >= begin; e -= 8)
            if (_memory.ReadByte(e + 6) == 0 && _memory.ReadByte(e + 4) == 1) return e;
        for (var e = end - 8; e >= begin; e -= 8)
            if (_memory.ReadByte(e + 6) == 0 && _memory.ReadByte(e + 4) is 1 or 2) return e;
        return null;
    }

    private int? ReadPlayerTeamCohesion(nint personAddr, FieldDef playerField, int? clubRowIndex = null)
    {
        if (FieldAddress(personAddr, playerField) is not { } list) return null;
        if (FindCohesionEntry(personAddr, list, clubRowIndex) is not { } entry) return null;
        return (int)Math.Round(_memory.ReadByte(entry + 5) / playerField.Scale);
    }

    private bool WritePlayerTeamCohesion(nint personAddr, FieldDef playerField, double amount, int? clubRowIndex = null)
    {
        if (FieldAddress(personAddr, playerField) is not { } list) return false;
        if (FindCohesionEntry(personAddr, list, clubRowIndex) is not { } entry) return false;
        var raw = (byte)Math.Clamp(Math.Round(amount * playerField.Scale), 0, 100);
        Put(entry + 5, [raw]);
        return true;
    }

    private object? ReadTeamCohesion(nint recordBase, FieldDef field)
    {
        if (_byAddress.TryGetValue(recordBase, out var ent) && ent.Kind == EntityKind.Club)
        {
            if (FieldAddress(recordBase, field) is not { } squadVec) return null;
            var playerField = Field(EntityKind.Player, "TeamCohesion")
                              ?? new FieldDef { Offset = "0x18", Path = ["0x78"], Type = FieldType.TeamCohesion, Scale = field.Scale };
            var clubRowIndex = _memory.ReadInt32(recordBase + 0x8);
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
                              ?? new FieldDef { Offset = "0x18", Path = ["0x78"], Type = FieldType.TeamCohesion, Scale = field.Scale };
            var clubRowIndex = _memory.ReadInt32(entity.Address + 0x8);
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
        long sum = 0;
        var count = 0;
        foreach (var slot in TacticalInstructionSlots)
        {
            var begin = _memory.ReadPointer(tactAddr + slot);
            var end = _memory.ReadPointer(tactAddr + slot + 8);
            if (begin == 0 || end <= begin || (end - begin) % 4 != 0 || (end - begin) > 80) continue;
            for (var e = begin; e < end; e += 4)
            {
                sum += _memory.ReadUInt32(e) & 0x3FFFu;
                count++;
            }
        }
        var fBegin = _memory.ReadPointer(tactAddr + 0xC0);
        var fEnd = _memory.ReadPointer(tactAddr + 0xC8);
        if (fBegin != 0 && fEnd > fBegin && (fEnd - fBegin) % 16 == 0 && (fEnd - fBegin) <= 16 * 32)
        {
            for (var e = fBegin; e < fEnd; e += 16)
            {
                sum += _memory.ReadUInt16(e + 0x0E);
                count++;
            }
        }
        return count == 0 ? null : (int)Math.Round(sum / (count * playerField.Scale));
    }

    private bool WritePlayerTacticalFamiliarity(nint personAddr, FieldDef playerField, double amount)
    {
        if (FieldAddress(personAddr, playerField) is not { } tactAddr || tactAddr == 0) return false;
        var raw = (uint)Math.Clamp(Math.Round(amount * playerField.Scale), 0, 10000);
        var wrote = false;
        foreach (var slot in TacticalInstructionSlots)
        {
            var begin = _memory.ReadPointer(tactAddr + slot);
            var end = _memory.ReadPointer(tactAddr + slot + 8);
            if (begin == 0 || end <= begin || (end - begin) % 4 != 0 || (end - begin) > 80) continue;
            for (var e = begin; e < end; e += 4)
            {
                var old = _memory.ReadUInt32(e);
                var next = (old & 0xFFFFC000u) | (raw & 0x3FFFu);
                Put(e, BitConverter.GetBytes(next));
                wrote = true;
            }
        }
        var fBegin = _memory.ReadPointer(tactAddr + 0xC0);
        var fEnd = _memory.ReadPointer(tactAddr + 0xC8);
        if (fBegin != 0 && fEnd > fBegin && (fEnd - fBegin) % 16 == 0 && (fEnd - fBegin) <= 16 * 32)
        {
            var wordBytes = BitConverter.GetBytes((ushort)raw);
            for (var e = fBegin; e < fEnd; e += 16)
            {
                Put(e + 0x0E, wordBytes);
                wrote = true;
            }
        }
        if (wrote) Put(tactAddr + 0xDC, [1]);
        return wrote;
    }

    private object? ReadTacticalFamiliarity(nint recordBase, FieldDef field)
    {
        if (_byAddress.TryGetValue(recordBase, out var ent) && ent.Kind == EntityKind.Club)
        {
            if (FieldAddress(recordBase, field) is not { } squadVec) return null;
            var playerField = Field(EntityKind.Player, "TacticalFamiliarity")
                              ?? new FieldDef { Offset = "0x0", Path = ["-0x188"], Type = FieldType.TacticalFamiliarity, Scale = field.Scale };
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
                              ?? new FieldDef { Offset = "0x0", Path = ["-0x188"], Type = FieldType.TacticalFamiliarity, Scale = field.Scale };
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
