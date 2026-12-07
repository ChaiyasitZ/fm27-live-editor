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

## ✨ Key Features

- **Live Player & Staff Editing**: Edit attributes, CA/PA (with automatic ability balancing), positions, reputation, condition, morale, **team cohesion**, **tactical familiarity**, contract & **loan** details, and **positional suitability ratings**. Edits are staged until you click **Save changes** (or enable **Save instantly**), with full **Undo last save** support.
- **Official & Silent Live Transfers**: Execute **official in-game transfers** that generate real Done Deal news, Top Reactions, solidarity payouts, and Career History rows — or switch to silent memory transfers (immediate or scheduled) and one-click **Terminate Loan**.
- **One-Click Presets, Custom Presets & Mass Edit**: Apply built-in or custom JSON presets (**Heal**, **Inspire**, **Heal/Inspire Squad**, **Make WonderKid**, **Max Attributes**, **Rich Owner**, **Top Facilities**, **Unlock Club & Manager Rules**, **Remove Transfer Embargo**, **Remove Bans**, **Terminate Loan**, **Remove Brexit**) or mass-edit any property across selected rows.
- **Advanced Scouting, Shortlist & Compare**: Filter with saved scout filters or quick filters (`On loan`, wonderkids, expiring contracts, etc.), bookmark targets to a persistent **Shortlist**, find statistically **Similar Players**, export tables to **CSV**, and compare two records side by side.
- **Club & Competition Management**: Edit club finances, transfer/wage/scouting budgets, transfer embargoes, board/squad rules, facilities, kits, stadiums, and league standings across **17 record types and ~540 mapped fields**.
- **Freeze & Only-Up Watcher + Portable Recipes**: Lock or only-increase player attributes automatically while the game runs, and export/import portable JSON **Edit Recipes** across saves.
- **Graphics Pack Integration**: Automatically loads player faces, club badges, competition logos, and flags from your local Football Manager `graphics` folder.

| Player Editor | Club Finances | Club Squad |
|---|---|---|
| ![Player editor](docs/screenshots/player-editor.png) | ![Club finances](docs/screenshots/club-finances.png) | ![Club squad](docs/screenshots/club-squad.png) |

---

## 🚀 What's Enhanced in This Edition

Built for large Football Manager 2027 saves (30,000–150,000+ players and 50,000+ clubs), this fork adds deeper FM27 functionality alongside major speed and safety improvements over upstream:

### Transfers & Loan Management
- **Official In-Game Transfers (Done Deal News & History)**: Invokes FM27's native transfer engine (resolved automatically via RTTI from `PERSON_IMMEDIATE_TRANSFER_ACTION_UI_HANDLER_SERVER`, with zero hardcoded RVAs) to generate genuine **Transfer Overview — Done Deal** cards, inbox transfer news, **Top Reactions** social posts, automatic **solidarity contributions**, and **Career History** transfer fee rows while syncing your chosen wage and contract expiry onto the new contract.
- **Optional Silent Transfer Mode**: Uncheck the in-game news option anytime to perform direct memory-write transfers (immediate or scheduled) with full **Undo last save** support and manual club-balance adjustment.
- **Loan Contract Editing & Safe Loan Termination**: Edit `Loan.Start`, `Loan.Expiry`, `Loan.MonthlyFee`, and `Loan.UnusedFee`, find loaned players via the **"On loan"** quick filter, and terminate active loans with one click (from the player editor, grid context menu, presets, or inside the Transfer dialog) with checked Undo support.

### Expanded FM27 Memory Mappings
- **Team Cohesion & Tactical Familiarity (`0–100`)**: Reverse-engineered from FM27's official In-Game Editor handlers and defined declaratively in JSON (`definitions/fm27-27.0.1.json`), supporting individual and full-squad editing of club cohesion, all 6 tactical instruction slots, and formation familiarity.
- **Club Rules & Expanded Finances**: Edit `AllowLicensedKits`, `Manager.Unsackable`, `AllowSquadRegistrationAnytime`, `AllowSquadNumbersAnytime`, `Finance.SugarDaddy`, `Finance.EmbargoStart/End/Appeal`, `Finance.ScoutingBudget`, `Finance.MinTransferBudget`, and `Finance.CurrentWageBill`.
- **Squad-Wide & Utility Presets**: Includes ready-to-use presets for **Heal squad**, **Inspire squad**, **Remove squad bans**, **Unlock club & manager rules**, **Remove transfer embargo**, and **Terminate loan**.

### Scouting & Workflow Tools
- **Shortlist, Positional Ratings & Similar Players**: Maintain a persistent per-save **Shortlist**, inspect calculated **Positional Suitability Ratings** on every player, and use **Find Similar Players** to locate statistical matches across the database.
- **Custom Presets & Saved Scout Filters**: Save any Mass Edit action as a reusable custom JSON preset (`Save as preset…`) and store complex Advanced Search queries as one-click **Saved Filters** (`Save filter…`).
- **Searchable Reference Picker & Cross-Tab Field Filter**: Instant top-60 searchable picker for massive reference lists (36k+ clubs, 58k+ cities), a cross-tab **Field Filter** box in the entity editor, customizable grid columns with **CSV export**, and persisted editor settings (including **Auto-adjust CA/PA** and **Save instantly**).
- **Persistent Session State & Portable Edit Recipes**: Automatically persists frozen/only-up attribute watches and scheduled transfers across sessions by game **Unique ID** (`%LOCALAPPDATA%/FMOpenEditor/session-state.json`), and lets you export or re-apply staged/committed edits across saves via portable JSON **Edit Recipes**.

### Performance & Responsiveness
- **Lazy Grid Evaluation & Single-Pass Updates**: Evaluates table cells on demand only for rows visible in the virtualized `DataGrid` viewport (`EntityRow`) and updates search/sort results in a single batch notification (`BatchObservableCollection`), eliminating UI freezes.
- **Multi-Core Parallel Search & Background Warm-Up**: Distributes large scans (> 2,000 records) across CPU cores (`SearchEngine.RunParallel`) with non-blocking async execution, `CancellationTokenSource` cancellation, `120ms` debounce, and pre-warmed sort caches that auto-invalidate when `GameDate` advances.
- **Instant Detail Editor & Shared Reference Cache**: Shares a versioned, sorted lookup cache across entity selections (`ReferenceEditorViewModel`), builds property editor tabs lazily (`PropertyGroupViewModel`), pre-parses hex offsets once, caches `GameDate`, and invalidates only modified records on save/undo/discard.
- **Block Memory Reader (`1 KB` Window)**: Batches adjacent field reads around each record base into a single `ReadProcessMemory` call during search, watcher ticks, ability balancing, and stats copy, invalidated immediately on any write.

### Memory Safety & Reliability
- **Per-Entity Identity Guard (`StaleEntityException`)**: Validates every record's C++ vtable pointer and record ID before writing, preventing writes to freed/reused game memory and automatically pruning stale records from the watcher and transfer queue.
- **Atomic Snapshot Refresh & Connection Sanity Check**: Rebuilds live indexes off the UI thread and swaps them atomically (`volatile`), checks up to 200 sampled players on attach to automatically lock into **Read-Only mode** if a patch shifts offsets, and runs periodic watcher/transfer checks off the UI thread.
- **Diagnostics Logging**: Logs warnings and errors to `%LOCALAPPDATA%/FMOpenEditor/logs/editor.log` with a one-click **Copy diagnostics** button in Settings.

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
