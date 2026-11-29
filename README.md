<div align="center">

<img src="docs/brand/icon-512.png" width="110" alt="Tiki, the FM OpenEditor bot" />

# FM27 Live Editor (Performance Edition)

**A high-performance, real-time in-memory editor for Football Manager 2027.**<br>
Built upon [FM OpenEditor](https://github.com/ElMariones/FM_EDITOR), optimized for instant search, zero UI freezing, and smooth navigation on large saves.

<br>

<a href="https://github.com/ChaiyasitZ/fm27-live-editor/releases/latest/download/FMOpenEditor-win-x64.zip">
  <img src="https://img.shields.io/badge/⬇%20Download%20for%20Windows-FM27%20Live%20Editor-22c55e?style=for-the-badge&labelColor=0f172a" height="50" alt="Download FM27 Live Editor for Windows" />
</a>

<br><br>

[![Latest release](https://img.shields.io/github/v/release/ChaiyasitZ/fm27-live-editor?label=latest&color=22c55e)](https://github.com/ChaiyasitZ/fm27-live-editor/releases/latest)
[![License: GPL v3](https://img.shields.io/badge/license-GPL--3.0-8b5cf6)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512bd4)](https://dotnet.microsoft.com/download)

</div>

<br>

![Players in a live FM27 save, best first, with faces from the graphics pack](docs/screenshots/players.png)

---

## ⚡ Performance Improvements (What Changed from Upstream)

This fork focuses on eliminating UI freezes, search lag, and selection delays when working with large Football Manager 2027 databases (30,000–150,000+ players and 50,000+ clubs):

### 1. Lazy Grid Evaluation & Batch Rendering (Phase 1)
- **On-Demand Cell Loading (`EntityRow`)**: Instead of eagerly reading and formatting all 9 columns across up to 5,000 matched rows (**45,000 field reads** via `ReadProcessMemory`) before rendering, cells are now evaluated lazily only for rows visible inside the virtualized `DataGrid` viewport (~25–30 rows).
- **Single-Pass Collection Updates (`BatchObservableCollection`)**: Replaced 5,000 sequential `ObservableCollection.Add` notifications per search/sort with a single batch `Reset` notification, preventing repeated layout and scrollbar recalculations on the UI thread.
- **Selective Cache Invalidation & `O(1)` Pending Lookup**: `EditorSession` now caches `DisplayName` alongside entity names and invalidates only modified records on `Save`, `Undo`, or `Discard` rather than clearing the entire database name cache. `ChangeSet.HasPending(Entity)` now runs in `O(1)` time.
- **Pre-Parsed Hex Offsets & Cached Game Date**: Memory field offsets and pointer paths in `GameDefinition` are parsed into native integers once instead of re-parsing hex strings on every memory read, and `LiveDatabase.GameDate` is cached to avoid thousands of redundant process memory reads when computing player ages.

### 2. Multi-Core Search, Async Cancellation & Background Warm-Up (Phase 2)
- **Multi-Core Parallel Search (`SearchEngine.RunParallel`)**: Large entity scans (> 2,000 records) distribute name matching, Advanced Search filtering, and sort-key extraction across CPU cores using lock-free index arrays while preserving deterministic ordering.
- **Non-Blocking Async Search with Cancellation (`BrowserViewModel`)**: Live text search executes on a background thread with `CancellationTokenSource` cancellation for superseded keystrokes and a tighter `120ms` input debounce, keeping the UI thread responsive while typing.
- **Sort-Value Caching & Background Warm-Up (`EditorSession.WarmUpAsync`)**: Sort values (`CurrentAbility`, `Finance.Balance`, `Reputation`, etc.) are cached in thread-safe `ConcurrentDictionary` structures and pre-warmed in the background immediately upon connecting to the game.

### 3. Instant Detail Editor & Shared Reference Cache (Phase 3)
- **Shared Reference Options Cache (`ReferenceEditorViewModel`)**: Reference dropdowns (`Club`, `City`, `Nation`, `Competition`, `Language`) now share a versioned, sorted options cache per `EditorSession` with an `O(1)` ID dictionary lookup instead of rebuilding and re-sorting 50,000+ clubs and 30,000+ cities every time a different player is selected.
- **Lazy Tab Construction (`PropertyGroupViewModel`)**: Selecting an entity in the grid now constructs and reads property editors only for the active tab (e.g., `Profile`), deferring other tabs (`Technical`, `Mental`, `Physical`, `Contract`, `Bonuses`, etc.) until the user switches to them.

### 4. New FM27 Memory Mappings: Team Cohesion & Tactical Familiarity
- **Team Cohesion (`0–100`)**: Reverse-engineered from FM27's official In-Game Editor handler (`TEAM_IMPROVE_TEAM_COHESION_ACTION_UI_HANDLER_SERVER`), reading and writing each player's active club cohesion entry inside `[person + 0x78] + 0x18..0x20` as well as full-squad club editing.
- **Tactical Familiarity (`0–100`)**: Reverse-engineered from FM27's tactical understanding handler (`TEAM_MAXIMISE_TACTICAL_UNDERSTANDING_ACTION_UI_HANDLER_SERVER`), reading and writing all 6 tactical instruction familiarity slots (`+0x00..+0xA0`) and formation familiarity (`+0xC0`) inside `[person - 0x188]` for individual players and entire club squads.
- **Enhanced `Inspire` Preset**: Maximizes both **Team Cohesion** and **Tactical Familiarity** for the player and their club in one click.

### 5. Memory Safety, Thread-Safe Refresh & Sanity Guard (Phase 4)
- **Per-Entity Identity Guard (`StaleEntityException`)**: Verifies every record's C++ vtable pointer and record ID in memory before any write, preventing writes to freed or reused objects and automatically dropping stale records from `AttributeWatcher` and `TransferService`.
- **Atomic Snapshot Swap & Non-Blocking Refresh**: `LiveDatabase.Refresh()` builds a complete immutable index snapshot and swaps it atomically (`volatile`), eliminating read/write dictionary race conditions with background warm-up or search threads. `RefreshCommand` now runs asynchronously off the UI thread.
- **Numeric Version Matching & Connection Sanity Self-Check**: Sorts definition versions numerically (`Version.TryParse`) and samples up to 200 live players on connect to validate CA/PA, birth dates, UTF-8 names, and attributes, automatically locking into **Read-Only mode** if offsets appear mismatched.

### 6. Data-Driven Schema, Background Watcher & Diagnostics (Phase 5)
- **100% Data-Driven Cohesion & Tactical Schema**: All struct layouts, vector offsets, masks, and dirty flags for `TeamCohesion` (`CohesionLayoutDef`) and `TacticalFamiliarity` (`TacticalLayoutDef`) reside in JSON definitions (`definitions/fm27-27.0.1.json`) rather than hardcoded C# constants.
- **Auto-Invalidate Sort Cache on `GameDate` Advance & Off-Thread Watcher**: Automatically clears cached sort values when the in-game date advances and runs periodic `Watcher.Tick()` / `Transfers.Tick()` checks on a background thread.
- **Diagnostics Logger (`DiagnosticLog`)**: Records errors and warnings to `%LOCALAPPDATA%/FMOpenEditor/logs/editor.log` and adds a one-click **Copy diagnostics** button in Settings.

### 7. Block Memory Reader, Watch Persistence & Edit Recipes (Phase 6)
- **Thread-Local Block Memory Cache (`1 KB` Window)**: Batches adjacent field reads around a record base (`[recordBase - 0x200, recordBase + 0x200)`) into a single `ReadProcessMemory` syscall during search, watcher ticks, ability balancing, and stats copy, invalidated immediately on any write.
- **Persistent Watch List & Scheduled Transfers (`SessionStateStore`)**: Automatically saves and restores frozen/only-up attribute watches and scheduled transfers across sessions by game **Unique ID** (`%LOCALAPPDATA%/FMOpenEditor/session-state.json`).
- **Portable Edit Recipes (`EditRecipe`)**: Export staged or committed edits to JSON keyed by Unique ID and re-apply them to another save or after reloading.

---

## ✨ Key Features

- **Live Player & Staff Editing**: Edit attributes, CA/PA (with automatic ability balancing), positions, reputation, condition, morale, **team cohesion**, **tactical familiarity**, and contract details. Edits are staged until you click **Save changes** (or enable **Save instantly**), with full **Undo last save** support.
- **One-Click Presets & Mass Edit**: Apply JSON presets (**Heal**, **Inspire**, **Make WonderKid**, **Max Attributes**, **Rich Owner**, **Top Facilities**, **Remove Bans**, **Remove Brexit**) or mass-edit any property across selected rows.
- **Advanced Search & Compare**: Filter by any combination of properties and compare two records side by side.
- **Club & Competition Management**: Edit club finances, transfer/wage budgets, facilities, kits, stadiums, and league standings across **17 record types and ~540 mapped fields**.
- **Live Transfers**: Move players between clubs (or sign free agents) immediately or on a scheduled date.
- **Freeze & Only-Up Watcher**: Lock player attributes or allow them to only increase while the game runs.
- **Graphics Pack Integration**: Automatically loads player faces, club badges, competition logos, and flags from your local Football Manager `graphics` folder.

| Player Editor | Club Finances | Club Squad |
|---|---|---|
| ![Player editor](docs/screenshots/player-editor.png) | ![Club finances](docs/screenshots/club-finances.png) | ![Club squad](docs/screenshots/club-squad.png) |

---

## 🛠️ Build & Run from Source

Requires **Windows 10/11 (64-bit)** and the **[.NET 10 SDK](https://dotnet.microsoft.com/download)**.

```bash
# Run the application
dotnet run --project src/FMOpenEditor.App

# Run with the built-in fictional demo database (no game required)
dotnet run --project src/FMOpenEditor.App -- --demo

# Run unit and headless UI tests
dotnet test

# Publish a self-contained single-file executable
dotnet publish src/FMOpenEditor.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/FMOpenEditor
```

> [!NOTE]
> If Football Manager 2027 is running as Administrator, run the editor as Administrator as well so it can attach to the game process. Always back up your save before editing, and use in **single-player** careers only.

More technical details can be found in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [docs/DEFINITIONS.md](docs/DEFINITIONS.md).

---

## 🙏 Credits & License

- **Original Project & FM27 Memory Mapping**: **[FM OpenEditor (ElMariones/FM_EDITOR)](https://github.com/ElMariones/FM_EDITOR)** created by **[Mario Landaburu (@ElMariones)](https://github.com/ElMariones)** and the FM OpenEditor community.
- **Performance Optimization & Enhancements**: Maintained in this fork.

Licensed under the [GNU General Public License v3.0 or later](LICENSE). This is an independent, non-commercial fan project and is not affiliated with or endorsed by Sports Interactive or SEGA.
