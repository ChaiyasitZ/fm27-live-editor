#!/usr/bin/env python3
"""Verify FM27 binary invariants against game_plugin.dll after a game patch.

Zero third-party dependencies (Python 3.10+ stdlib only). Reads
`definitions/fm27-27.0.1.json` and inspects `game_plugin.dll` on disk via
PE + MSVC x64 RTTI to confirm that after a game patch:

1. `nativeTransfer.handlerClass` vtable[handlerSlot] still matches `callPattern`
   and resolves a valid `ImmediateTransfer(buyingTeam, playerObj, humanObj, fee)` RVA.
2. `nativeActions` (`RemoveInjuries`, `RemoveUnhappiness`, `RemoveBans`) 2-hop
   RTTI handlers still resolve valid executable targets.
3. `db::ACTUAL_PLAYER` (+0x288) `playerCastSlot` adjusts `rcx` by -0x288 and
   `actorCastSlot` returns null, while `db::HUMAN_NON_PLAYER` (+0x440)
   `actorCastSlot` adjusts `rcx` by -0x440 and `playerCastSlot` returns null.
4. `PreferredMoves` (Player Traits, `person + 0xC0`) getter at `db::ACTUAL_PLAYER`
   vtable slot `0x4C0` matches the expected vbtable lookup.
5. `db::LOAN_CONTRACT` date getters (`Loan.Start` / `Loan.Expiry`) are present.
6. All RTTI collection classes (`collections`, `selections`, `contractPool`) exist
   at their expected subobject `vtableOffset` values.
7. Core `db::ACTUAL_PLAYER` (`CurrentAbility`, `PotentialAbility`) and
   `db::HUMAN_NON_PLAYER` rule-flag (`Manager.Unsackable`) offsets match the binary.
8. `db::CLUB` (`Nation`) and `db::CLUB_FINANCE` (`TransferBudget`, `WageBudget`)
   offsets match the binary.

Usage:
    python tools/research/verify_native_transfer.py
    python tools/research/verify_native_transfer.py --dll "D:\\Steam\\...\\game_plugin.dll"
"""

from __future__ import annotations

import argparse
import json
import pathlib
import struct
import sys

DEFAULT_DLL = (
    r"C:\Program Files (x86)\Steam\steamapps\common\Football Manager 27"
    r"\fm_Data\Plugins\x86_64\game_plugin.dll"
)
REPO_ROOT = pathlib.Path(__file__).resolve().parents[2]
DEFAULT_DEF = REPO_ROOT / "definitions" / "fm27-27.0.1.json"


class PeImage:
    """Minimal x64 PE reader for RVA <-> file-offset conversion and RTTI lookup."""

    def __init__(self, path: pathlib.Path) -> None:
        self.path = path
        self.raw = path.read_bytes()
        if self.raw[:2] != b"MZ":
            raise ValueError(f"{path} is not a valid PE file (missing MZ header)")
        pe_off = struct.unpack_from("<I", self.raw, 0x3C)[0]
        if self.raw[pe_off : pe_off + 4] != b"PE\0\0":
            raise ValueError(f"{path} is not a valid PE file (missing PE signature)")
        nsec = struct.unpack_from("<H", self.raw, pe_off + 6)[0]
        opt_size = struct.unpack_from("<H", self.raw, pe_off + 20)[0]
        self.image_base = struct.unpack_from("<Q", self.raw, pe_off + 24 + 24)[0]
        self.sections: list[tuple[str, int, int, int, int, int]] = []
        off = pe_off + 24 + opt_size
        for _ in range(nsec):
            name = self.raw[off : off + 8].rstrip(b"\0").decode("ascii", errors="replace")
            vsize, va, rsize, roff = struct.unpack_from("<IIII", self.raw, off + 8)
            chars = struct.unpack_from("<I", self.raw, off + 36)[0]
            self.sections.append((name, va, vsize, roff, rsize, chars))
            off += 40

    def rva_to_off(self, rva: int) -> int | None:
        for _, va, _, roff, rsize, _ in self.sections:
            if va <= rva < va + rsize:
                return roff + (rva - va)
        return None

    def off_to_rva(self, off: int) -> int | None:
        for _, va, _, roff, rsize, _ in self.sections:
            if roff <= off < roff + rsize:
                return va + (off - roff)
        return None

    def is_executable_rva(self, rva: int) -> bool:
        for _, va, vsize, _, rsize, chars in self.sections:
            if va <= rva < va + max(vsize, rsize):
                return bool(chars & 0x20000000)  # IMAGE_SCN_MEM_EXECUTE
        return False

    def read_bytes(self, rva: int, size: int) -> bytes:
        off = self.rva_to_off(rva)
        if off is None or off + size > len(self.raw):
            raise ValueError(f"RVA 0x{rva:X} (+{size}) is out of bounds")
        return self.raw[off : off + size]

    def read_u64(self, rva: int) -> int:
        return struct.unpack("<Q", self.read_bytes(rva, 8))[0]

    def find_vtables(self, class_name: str) -> dict[int, list[int]]:
        """Return {subobject_offset: [vtable_rva, ...]} for an MSVC x64 class."""
        parts = class_name.split("::")
        mangled_suffix = "@".join(reversed(parts)).encode("ascii") + b"@@\0"
        candidates = (b".?AV" + mangled_suffix, b".?AU" + mangled_suffix)

        td_rvas: list[int] = []
        for needle in candidates:
            pos = 0
            while True:
                idx = self.raw.find(needle, pos)
                if idx < 0:
                    break
                pos = idx + 1
                name_rva = self.off_to_rva(idx)
                if name_rva is not None and name_rva >= 0x10:
                    td_rvas.append(name_rva - 0x10)

        result: dict[int, list[int]] = {}
        for td_rva in td_rvas:
            td_needle = struct.pack("<I", td_rva)
            pos = 0
            while True:
                idx = self.raw.find(td_needle, pos)
                if idx < 0:
                    break
                pos = idx + 1
                col_off = idx - 0x0C
                if col_off < 0 or col_off + 0x18 > len(self.raw):
                    continue
                col_rva = self.off_to_rva(col_off)
                if col_rva is None:
                    continue
                sig, voff, _cd_off, p_td, _p_chd, p_self = struct.unpack_from("<IIIIII", self.raw, col_off)
                if sig != 1 or p_td != td_rva or p_self != col_rva:
                    continue
                meta_needle = struct.pack("<Q", self.image_base + col_rva)
                mpos = 0
                while True:
                    midx = self.raw.find(meta_needle, mpos)
                    if midx < 0:
                        break
                    mpos = midx + 1
                    meta_rva = self.off_to_rva(midx)
                    if meta_rva is None:
                        continue
                    vtable_rva = meta_rva + 8
                    # Sanity check: slot 0 must point into an executable section.
                    try:
                        slot0_va = self.read_u64(vtable_rva)
                    except ValueError:
                        continue
                    slot0_rva = slot0_va - self.image_base
                    if self.is_executable_rva(slot0_rva):
                        result.setdefault(voff, []).append(vtable_rva)
        return result


def parse_hex_int(value: str | int) -> int:
    if isinstance(value, int):
        return value
    s = value.strip()
    return int(s, 16) if s.lower().startswith(("0x", "-0x")) else int(s)


def parse_pattern(pattern: str) -> list[int | None]:
    tokens = pattern.split()
    out: list[int | None] = []
    for tok in tokens:
        if tok in ("?", "??"):
            out.append(None)
        else:
            out.append(int(tok, 16))
    return out


def match_pattern(buf: bytes, pat: list[int | None]) -> int:
    plen = len(pat)
    limit = len(buf) - plen + 1
    for i in range(max(0, limit)):
        if all(b is None or buf[i + j] == b for j, b in enumerate(pat)):
            return i
    return -1


def describe_cast_thunk(code: bytes) -> tuple[str, int | None]:
    """Recognise common MSVC x64 downcast / null-return virtual thunks."""
    # xor eax, eax; ret
    if code[:3] in (b"\x33\xC0\xC3", b"\x31\xC0\xC3"):
        return ("return null (xor eax, eax; ret)", None)
    # xor rax, rax; ret
    if code[:4] in (b"\x48\x33\xC0\xC3", b"\x48\x31\xC0\xC3"):
        return ("return null (xor rax, rax; ret)", None)
    # MSVC vtordisp adjustor thunk:
    #   xor eax, eax; sub eax, [rcx - 4]; cdqe; lea rax, [rcx + rax + disp32]; ret
    if code[:11] in (
        b"\x31\xC0\x2B\x41\xFC\x48\x98\x48\x8D\x84\x01",
        b"\x33\xC0\x2B\x41\xFC\x48\x98\x48\x8D\x84\x01",
    ) and len(code) >= 16 and code[15:16] == b"\xC3":
        disp = struct.unpack_from("<i", code, 11)[0]
        return (f"vtordisp adjustor: lea rax, [rcx - [rcx-4] {disp:+#x}]; ret", disp)
    # lea rax, [rcx + disp32]; ret
    if code[:3] == b"\x48\x8D\x81" and code[7:8] == b"\xC3":
        disp = struct.unpack_from("<i", code, 3)[0]
        return (f"lea rax, [rcx {disp:+#x}]; ret", disp)
    # lea rax, [rcx + disp8]; ret
    if code[:3] == b"\x48\x8D\x41" and code[4:5] == b"\xC3":
        disp = struct.unpack_from("<b", code, 3)[0]
        return (f"lea rax, [rcx {disp:+#x}]; ret", disp)
    # mov rax, rcx; ret
    if code[:4] in (b"\x48\x8B\xC1\xC3", b"\x48\x89\xC8\xC3"):
        return ("mov rax, rcx; ret", 0)
    # sub rcx, imm32; mov rax, rcx; ret (or jmp)
    if code[:3] == b"\x48\x81\xE9":
        imm = struct.unpack_from("<i", code, 3)[0]
        if code[7:11] in (b"\x48\x8B\xC1\xC3", b"\x48\x89\xC8\xC3"):
            return (f"sub rcx, 0x{imm:X}; mov rax, rcx; ret", -imm)
    # test rcx, rcx; jz ... ; lea rax, [rcx + disp32]; ret
    if code[:3] in (b"\x48\x85\xC9", b"\x48\x85\xC0"):
        idx = code.find(b"\x48\x8D\x81")
        if 0 <= idx <= 12 and idx + 7 < len(code):
            disp = struct.unpack_from("<i", code, idx + 3)[0]
            return (f"null-checked lea rax, [rcx {disp:+#x}]", disp)
    return (f"unrecognised ({code[:12].hex(' ')})", -1)


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify FM27 native transfer & loan mappings.")
    parser.add_argument("--dll", type=pathlib.Path, default=pathlib.Path(DEFAULT_DLL), help="Path to game_plugin.dll")
    parser.add_argument("--def", dest="def_path", type=pathlib.Path, default=DEFAULT_DEF, help="Path to fm27 definition JSON")
    args = parser.parse_args()

    if not args.dll.is_file():
        print(f"ERROR: game_plugin.dll not found at: {args.dll}", file=sys.stderr)
        return 2
    if not args.def_path.is_file():
        print(f"ERROR: Definition JSON not found at: {args.def_path}", file=sys.stderr)
        return 2

    defn = json.loads(args.def_path.read_text(encoding="utf-8"))
    nt = defn.get("nativeTransfer")
    if not nt:
        print("ERROR: definition JSON is missing 'nativeTransfer' section.", file=sys.stderr)
        return 1

    print(f"Loading PE image: {args.dll}")
    pe = PeImage(args.dll)
    failures = 0

    # --- 1. Native Transfer Handler & ImmediateTransfer RVA ---
    print("\n[1/8] Native Transfer handler resolution")
    handler_class = nt["handlerClass"]
    handler_slot = int(nt["handlerSlot"])
    call_pat = parse_pattern(nt["callPattern"])
    call_op_off = int(nt["callOpcodeOffset"])
    scan_bytes = int(nt["scanBytes"])

    vts = pe.find_vtables(handler_class)
    if 0 not in vts or not vts[0]:
        print(f"  FAIL: RTTI vtable (voff=0) not found for {handler_class}")
        failures += 1
    else:
        vt_rva = vts[0][0]
        slot_va = pe.read_u64(vt_rva + handler_slot * 8)
        slot_rva = slot_va - pe.image_base
        code = pe.read_bytes(slot_rva, scan_bytes)
        hit = match_pattern(code, call_pat)
        if hit < 0:
            print(f"  FAIL: callPattern not found within {scan_bytes} bytes of vtable[{handler_slot}] (RVA 0x{slot_rva:X})")
            failures += 1
        elif code[hit + call_op_off] != 0xE8:
            print(f"  FAIL: opcode at hit+0x{call_op_off:X} is 0x{code[hit + call_op_off]:02X}, expected 0xE8 (CALL rel32)")
            failures += 1
        else:
            rel32 = struct.unpack_from("<i", code, hit + call_op_off + 1)[0]
            target_rva = slot_rva + hit + call_op_off + 5 + rel32
            if not pe.is_executable_rva(target_rva):
                print(f"  FAIL: resolved target RVA 0x{target_rva:X} is not in an executable section")
                failures += 1
            else:
                prologue = pe.read_bytes(target_rva, 8).hex(" ")
                print(f"  OK: {handler_class}")
                print(f"      vtable=0x{vt_rva:X}, slot[{handler_slot}]=0x{slot_rva:X}, hit=+0x{hit:X}")
                print(f"      ImmediateTransfer RVA = 0x{target_rva:X}  (prologue: {prologue})")

    # --- 2. Native Player Actions (2-hop RTTI resolution) ---
    print("\n[2/8] Native Player Actions (RemoveInjuries / RemoveUnhappiness / RemoveBans)")
    native_actions = defn.get("nativeActions") or {}
    if not native_actions:
        print("  FAIL: definition JSON is missing 'nativeActions' section")
        failures += 1
    else:
        for action_name, acfg in native_actions.items():
            avts = pe.find_vtables(acfg["handlerClass"])
            if 0 not in avts or not avts[0]:
                print(f"  FAIL: {action_name}: RTTI vtable not found for {acfg['handlerClass']}")
                failures += 1
                continue
            avt = avts[0][0]
            aslot = int(acfg["handlerSlot"])
            sfn_rva = pe.read_u64(avt + aslot * 8) - pe.image_base
            sc1 = pe.read_bytes(sfn_rva, int(acfg["helperScanBytes"]))
            h1 = match_pattern(sc1, parse_pattern(acfg["helperPattern"]))
            op1 = int(acfg["helperOpcodeOffset"])
            if h1 < 0 or sc1[h1 + op1] != 0xE8:
                print(f"  FAIL: {action_name}: helperPattern did not match in vtable[{aslot}] (0x{sfn_rva:X})")
                failures += 1
                continue
            rel1 = struct.unpack_from("<i", sc1, h1 + op1 + 1)[0]
            helper_rva = sfn_rva + h1 + op1 + 5 + rel1
            sc2 = pe.read_bytes(helper_rva, int(acfg["targetScanBytes"]))
            h2 = match_pattern(sc2, parse_pattern(acfg["targetPattern"]))
            op2 = int(acfg["targetOpcodeOffset"])
            if h2 < 0 or sc2[h2 + op2] != 0xE8:
                print(f"  FAIL: {action_name}: targetPattern did not match in helper (0x{helper_rva:X})")
                failures += 1
                continue
            rel2 = struct.unpack_from("<i", sc2, h2 + op2 + 1)[0]
            tgt_rva = helper_rva + h2 + op2 + 5 + rel2
            if not pe.is_executable_rva(tgt_rva):
                print(f"  FAIL: {action_name}: resolved target RVA 0x{tgt_rva:X} is not executable")
                failures += 1
                continue
            print(f"  OK: {action_name:18s} s7=0x{sfn_rva:X} -> helper=0x{helper_rva:X} -> target=0x{tgt_rva:X}")

    # --- 3. db::PERSON downcast vtable slots (as_player / as_human) ---
    print("\n[3/8] db::PERSON downcast vtable slots (playerCastSlot / actorCastSlot)")
    player_slot_off = parse_hex_int(nt["playerCastSlot"])
    actor_slot_off = parse_hex_int(nt["actorCastSlot"])

    player_cls_def = defn["collections"]["Player"]["classes"][0]
    player_class = player_cls_def["class"]
    player_voff = parse_hex_int(player_cls_def["vtableOffset"])

    human_cls_def = next(c for c in defn["collections"]["Staff"]["classes"] if c.get("human"))
    human_class = human_cls_def["class"]
    human_voff = parse_hex_int(human_cls_def["vtableOffset"])

    p_vts = pe.find_vtables(player_class)
    if player_voff not in p_vts:
        print(f"  FAIL: {player_class} vtable at voff=0x{player_voff:X} not found")
        failures += 1
    else:
        p_vt = p_vts[player_voff][0]
        as_player_rva = pe.read_u64(p_vt + player_slot_off) - pe.image_base
        as_human_rva = pe.read_u64(p_vt + actor_slot_off) - pe.image_base
        p_desc, p_disp = describe_cast_thunk(pe.read_bytes(as_player_rva, 24))
        h_desc, h_disp = describe_cast_thunk(pe.read_bytes(as_human_rva, 24))
        if p_disp == -player_voff and h_disp is None:
            print(f"  OK: {player_class} (+0x{player_voff:X}) vtable=0x{p_vt:X}")
            print(f"      slot[0x{player_slot_off:X}] -> 0x{as_player_rva:X}: {p_desc}")
            print(f"      slot[0x{actor_slot_off:X}] -> 0x{as_human_rva:X}: {h_desc}")
        else:
            print(f"  FAIL: {player_class} downcast mismatch: as_player={p_desc} (expected {-player_voff:+#x}), as_human={h_desc} (expected null)")
            failures += 1

    h_vts = pe.find_vtables(human_class)
    if human_voff not in h_vts:
        print(f"  FAIL: {human_class} vtable at voff=0x{human_voff:X} not found")
        failures += 1
    else:
        h_vt = h_vts[human_voff][0]
        as_human_rva = pe.read_u64(h_vt + actor_slot_off) - pe.image_base
        as_player_rva = pe.read_u64(h_vt + player_slot_off) - pe.image_base
        h_desc, h_disp = describe_cast_thunk(pe.read_bytes(as_human_rva, 24))
        p_desc, p_disp = describe_cast_thunk(pe.read_bytes(as_player_rva, 24))
        if h_disp == -human_voff and p_disp is None:
            print(f"  OK: {human_class} (+0x{human_voff:X}) vtable=0x{h_vt:X}")
            print(f"      slot[0x{actor_slot_off:X}] -> 0x{as_human_rva:X}: {h_desc}")
            print(f"      slot[0x{player_slot_off:X}] -> 0x{as_player_rva:X}: {p_desc}")
        else:
            print(f"  FAIL: {human_class} downcast mismatch: as_human={h_desc} (expected {-human_voff:+#x}), as_player={p_desc} (expected null)")
            failures += 1

    # --- 4. PreferredMoves (Player Traits) 64-bit bitmask getter check ---
    print("\n[4/8] PreferredMoves (person + 0xC0) 64-bit bitmask getter check")
    if 0 not in p_vts:
        print(f"  FAIL: {player_class} vtable at voff=0 not found")
        failures += 1
    else:
        p_vt0 = p_vts[0][0]
        ppm_get_rva = pe.read_u64(p_vt0 + 0x4C0) - pe.image_base
        ppm_code = pe.read_bytes(ppm_get_rva, 20)
        # Expect: mov rax, [rcx+8]; movsxd rax, [rax+8]; mov rax, [rcx+rax+0xA0]; ret
        expected_ppm = b"\x48\x8B\x41\x08\x48\x63\x40\x08\x48\x8B\x84\x01\xA0\x00\x00\x00\xC3"
        if ppm_code.startswith(expected_ppm):
            print(f"  OK: {player_class}(voff=0) slot[0x4C0] -> 0x{ppm_get_rva:X}")
            print("      reads u64 [obj + vbtable[2] + 0xA0] == person + 0xC0 (PreferredMoves)")
        else:
            print(f"  FAIL: PreferredMoves getter mismatch at 0x{ppm_get_rva:X} ({ppm_code[:17].hex(' ')})")
            failures += 1

    # --- 5. db::LOAN_CONTRACT vtable check ---
    print("\n[5/8] db::LOAN_CONTRACT RTTI & date getter sanity check")
    loan_vts = pe.find_vtables("db::LOAN_CONTRACT")
    if 0 not in loan_vts:
        print("  FAIL: db::LOAN_CONTRACT vtable (voff=0) not found")
        failures += 1
    else:
        l_vt = loan_vts[0][0]
        start_rva = pe.read_u64(l_vt + 0xE0) - pe.image_base
        expiry_rva = pe.read_u64(l_vt + 0xE8) - pe.image_base
        start_code = pe.read_bytes(start_rva, 16)
        expiry_code = pe.read_bytes(expiry_rva, 16)
        # Expect lea rax, [rcx + 0x44] (48 8d 41 44) and mov ecx/eax, [rcx + 0x48] (8b .. 48)
        start_ok = pe.is_executable_rva(start_rva) and b"\x41\x44" in start_code[:8]
        expiry_ok = pe.is_executable_rva(expiry_rva) and b"\x49\x48" in expiry_code[:10]
        if start_ok and expiry_ok:
            print(f"  OK: db::LOAN_CONTRACT vtable=0x{l_vt:X}")
            print(f"      slot[0xE0] (Loan.Start  +0x44) -> 0x{start_rva:X}  ({start_code[:8].hex(' ')})")
            print(f"      slot[0xE8] (Loan.Expiry +0x48) -> 0x{expiry_rva:X}  ({expiry_code[:8].hex(' ')})")
        else:
            print(f"  FAIL: db::LOAN_CONTRACT date getter slots mismatch (start={start_code[:8].hex(' ')}, expiry={expiry_code[:8].hex(' ')})")
            failures += 1

    # --- 6. All RTTI Collections + Selections + ContractPool ---
    print("\n[6/8] All RTTI collections, selections, and contractPool vtableOffsets")
    checked_classes = 0
    col_failures = 0
    for kind, col in (defn.get("collections") or {}).items():
        if col.get("layout") != "rttiInstances":
            continue
        for cls_def in col.get("classes") or []:
            checked_classes += 1
            cname = cls_def["class"]
            voff = parse_hex_int(cls_def["vtableOffset"])
            cvts = pe.find_vtables(cname)
            if voff not in cvts or not cvts[voff]:
                print(f"  FAIL: {kind}: {cname} missing vtable at voff=0x{voff:X}")
                col_failures += 1
    for extra_name, extra_key in (("Selections", "selections"), ("ContractPool", "contractPool")):
        extra_cls = (defn.get(extra_key) or {}).get("class")
        if not extra_cls:
            continue
        checked_classes += 1
        evts = pe.find_vtables(extra_cls)
        if 0 not in evts or not evts[0]:
            print(f"  FAIL: {extra_name}: {extra_cls} missing vtable at voff=0x0")
            col_failures += 1
    if col_failures == 0:
        print(f"  OK: All {checked_classes} RTTI collection / pool classes verified at exact vtableOffsets")
    else:
        failures += col_failures

    # --- 7. Core Player CA/PA & HumanManager rule-flag offsets ---
    print("\n[7/8] Core Player CA/PA & HumanManager rule-flag offsets")
    player_fields = (defn.get("structs") or {}).get("Player") or {}
    ca_off = parse_hex_int(player_fields["CurrentAbility"]["offset"])
    pa_off = parse_hex_int(player_fields["PotentialAbility"]["offset"])
    expected_ca_obj_off = player_voff + ca_off
    expected_pa_obj_off = player_voff + pa_off
    if 0 not in p_vts:
        print(f"  FAIL: {player_class} vtable at voff=0 not found for CA/PA check")
        failures += 1
    else:
        p_vt0 = p_vts[0][0]
        ca_fn = pe.read_u64(p_vt0 + 8) - pe.image_base
        pa_fn = pe.read_u64(p_vt0 + 16) - pe.image_base
        ca_code = pe.read_bytes(ca_fn, 12)
        pa_code = pe.read_bytes(pa_fn, 12)
        want_ca = b"\x0F\xB7\x81" + struct.pack("<I", expected_ca_obj_off) + b"\xC3"
        want_pa = b"\x0F\xB7\x81" + struct.pack("<I", expected_pa_obj_off) + b"\xC3"
        if ca_code.startswith(want_ca) and pa_code.startswith(want_pa):
            print(f"  OK: {player_class} CA (slot[1]=0x{ca_fn:X} -> +0x{expected_ca_obj_off:X} == {ca_off:+#x}), PA (slot[2]=0x{pa_fn:X} -> +0x{expected_pa_obj_off:X} == {pa_off:+#x})")
        else:
            print(f"  FAIL: CA/PA getters mismatch (CA={ca_code[:8].hex(' ')}, PA={pa_code[:8].hex(' ')})")
            failures += 1

    club_fields = (defn.get("structs") or {}).get("Club") or {}
    unsack_off = parse_hex_int(club_fields["Manager.Unsackable"]["offset"])
    expected_flag_obj_off = human_voff + unsack_off
    unsack_vts = pe.find_vtables("game_plugin::action_ui_handler_helper::BECOME_UNSACKABLE_ACTION_UI_HANDLER_SERVER")
    if 0 not in unsack_vts or not unsack_vts[0]:
        print("  FAIL: BECOME_UNSACKABLE_ACTION_UI_HANDLER_SERVER vtable not found")
        failures += 1
    else:
        us7 = pe.read_u64(unsack_vts[0][0] + 7 * 8) - pe.image_base
        ub1 = pe.read_bytes(us7, 64)
        uh1 = match_pattern(ub1, parse_pattern("4C 89 C1 E8 ?? ?? ?? ??"))
        if uh1 < 0:
            print(f"  FAIL: BECOME_UNSACKABLE slot[7] helper call not found (0x{us7:X})")
            failures += 1
        else:
            uc1 = us7 + uh1 + 8 + struct.unpack_from("<i", ub1, uh1 + 4)[0]
            ub2 = pe.read_bytes(uc1, 0x80)
            uh2 = match_pattern(ub2, parse_pattern("BA 02 00 00 00 E8 ?? ?? ?? ??"))
            if uh2 < 0:
                print(f"  FAIL: BECOME_UNSACKABLE shared setter call not found in 0x{uc1:X}")
                failures += 1
            else:
                uc2 = uc1 + uh2 + 10 + struct.unpack_from("<i", ub2, uh2 + 6)[0]
                ub3 = pe.read_bytes(uc2, 0x100)
                want_disp = struct.pack("<I", expected_flag_obj_off)
                if want_disp in ub3:
                    print(f"  OK: HumanManager rule flags (setter=0x{uc2:X} references +0x{expected_flag_obj_off:X} == {unsack_off:+#x})")
                else:
                    print(f"  FAIL: HumanManager rule-flag setter 0x{uc2:X} does not reference +0x{expected_flag_obj_off:X}")
                    failures += 1

    # --- 8. db::CLUB (Nation) & db::CLUB_FINANCE (TransferBudget / WageBudget) ---
    print("\n[8/8] db::CLUB (Nation) & db::CLUB_FINANCE (TransferBudget / WageBudget) offsets")
    expected_nation_off = parse_hex_int(club_fields["Nation"]["offset"])
    expected_tb_off = parse_hex_int(club_fields["Finance.TransferBudget"]["offset"])
    expected_wb_off = parse_hex_int(club_fields["Finance.WageBudget"]["offset"])

    club_vts = pe.find_vtables("db::CLUB")
    if 0 not in club_vts or not club_vts[0]:
        print("  FAIL: db::CLUB vtable (voff=0) not found")
        failures += 1
    else:
        c_vt = club_vts[0][0]
        want_nation_getter = b"\x48\x8B\x81" + struct.pack("<I", expected_nation_off) + b"\xC3"
        found_nation_slot = None
        for slot_off in range(0, 0x300, 8):
            fn_rva = pe.read_u64(c_vt + slot_off) - pe.image_base
            if pe.is_executable_rva(fn_rva) and pe.read_bytes(fn_rva, 8) == want_nation_getter:
                found_nation_slot = (slot_off, fn_rva)
                break
        if found_nation_slot is not None:
            print(f"  OK: db::CLUB Nation (+0x{expected_nation_off:X}) confirmed at vtable slot[0x{found_nation_slot[0]:X}] -> 0x{found_nation_slot[1]:X}")
        else:
            print(f"  FAIL: db::CLUB Nation getter for +0x{expected_nation_off:X} not found in vtable")
            failures += 1

    cf_vts = pe.find_vtables("db::CLUB_FINANCE")
    if 0 not in cf_vts or not cf_vts[0]:
        print("  FAIL: db::CLUB_FINANCE vtable (voff=0) not found")
        failures += 1
    else:
        cf_vt = cf_vts[0][0]
        cf_set_rva = pe.read_u64(cf_vt + 16) - pe.image_base
        cf_code = pe.read_bytes(cf_set_rva, 0x800)
        has_tb = struct.pack("<I", expected_tb_off) in cf_code
        has_wb = struct.pack("<I", expected_wb_off) in cf_code
        if has_tb and has_wb:
            print(f"  OK: db::CLUB_FINANCE set_field (0x{cf_set_rva:X}) references TransferBudget (+0x{expected_tb_off:X}) & WageBudget (+0x{expected_wb_off:X})")
        else:
            print(f"  FAIL: db::CLUB_FINANCE set_field (0x{cf_set_rva:X}) missing budget offsets (tb={has_tb}, wb={has_wb})")
            failures += 1

    print()
    if failures == 0:
        print("ALL 8 CHECKS PASSED.")
        return 0
    print(f"FAILED: {failures} check(s) did not pass.", file=sys.stderr)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
