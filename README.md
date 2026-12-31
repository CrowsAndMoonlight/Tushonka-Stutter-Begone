# Tushonka-Stutter-Begone

Client-side performance fixes for inventory, loot-container and corpse UI stutter in **SPT 5.0.1** (Unity 6 / IL2CPP).

EFT's raid inventory rebuilds a lot of UI every time you open, close or switch panels. This plugin keeps that UI alive, pools and reuses the views it cannot keep, and spreads heavy item-view creation over quiet frames. It does **not** change items, inventory logic, balance, networking or profile data; every hook is scoped to the player's in-raid inventory UI.

| | |
|---|---|
| Version | 2.5.0 |
| Requirements | SPT 5.0.1 with BepInEx 6 (IL2CPP) |
| License | MIT |
| Author | CrowsAndMoonlight |
| Contributors | CrowsAndMoonlight, OpenCode (DeepSeek V4.1 Flash) |

## Installation

1. Download `Tushonka-Stutter-Begone-2.5.0.zip` from the [Releases](https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone/releases) page and extract it into your SPT folder, or copy `TushonkaStutterBegone.dll` into `C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\`.
2. Launch the game once. BepInEx creates the config at `C:\SPT\BepInEx\config\com.crowsandmoonlight.tushonkastutterbegone.cfg`.

No other files are needed at runtime. Lobby, trader and hideout inventory screens are intentionally left untouched.

## Configuration

Edit `BepInEx\config\com.crowsandmoonlight.tushonkastutterbegone.cfg` (or use BepInEx Configuration Manager). Changes take effect after restarting the game.

| Key | Default | Description |
|---|---|---|
| `General\Enabled` | `true` | Master switch. `false` disables all of the mod's fixes. |
| `General\Prewarm` | `true` | During deploy/idle frames after a raid starts, prebuilds pooled slot views, rig/backpack grid layouts, the raid inventory screen, player Gear panels and quest warning, and warms first-close costs. `false` skips this work (fixes still run). |
| `General\DeferredBudgetMs` | `1.0` | Per-frame budget (0.2-5.0 ms) for creating deferred item views and slot icons on quiet frames. Lower = smoother, slower fill-in; higher = faster fill-in. |
| `Compatibility\AutoFallback` | `true` | Fold affected optimizations back to vanilla when an unknown mod Harmony-patches the same inventory UI code paths. `false` disables the auto-fallback. |

The diagnostic/profiling build adds `Profiling\Enabled` and `[Diagnostic] SimulateUnknownPatch`; these are not present in release builds.

## What it does

**Keep-alive and fast paths**
- Player `ContainersPanel`, `EquipmentTab`, `ItemsPanel`, health panels and the Quick Use bar stay built across opens, closes and tab switches instead of being destroyed and rebuilt. Hidden roots are moved off-canvas, not deactivated, and restored on the next open.
- Plain Gear open/close on the raid `InventoryScreen` uses a kept screen: close hides it off-canvas with the required side effects mirrored, and the next open fast-shows it without a full `Show(full)` rebuild. Loot and corpse opens flush the kept screen first and run the vanilla path.
- The corpse `ComplexStashPanel` is prewarmed in small steps during deploy and held built off-canvas on close, so reopening the same corpse is instant. Any other inventory/loot/corpse open tears the held UI down first.
- The raid HUD is hidden/restored by off-canvas moves instead of `SetActive` + fade. Its Quick Access bar is never intercepted and always runs vanilla.
- Switching Gear <-> Health keeps the open corpse/container loot panel displayed instead of closing and rebuilding it.

**Pooling and prewarm**
- Slot views, `ContainedGridsView` layouts and non-templated `GridView` clones are pooled and reused instead of instantiated.
- Deploy prewarm builds pooled slot views, the player's layouts and every runtime rig/backpack layout template one per quiet frame, then prebuilds the raid screen, player panels and quest warning off-canvas.

**Deferred creation**
- Item views and slot icons beyond a small in-frame budget are created on following quiet frames (frame time < 12 ms), capped by `General\DeferredBudgetMs`. Heavy 20+ item containers and corpses fill in over a fraction of a second instead of stalling the open frame.

**Recovery and cleanup**
- The rare EFT `GridView.PrepareItems` `Collection was modified` abort on tracked loot grids is repaired by queueing the missing item views through the deferred path. Other exceptions and non-loot grids propagate untouched.
- Everything is raid-scoped: leaving a raid or entering the next one restores off-canvas roots and closes kept UI with EFT's vanilla paths before persistent screens are reused.

**Reliability**
- Only concrete, non-generic methods are hooked; no async `MoveNext` and no `GameWorld.Dispose` patch. Every hook is optional: a missing hook disables its feature and vanilla runs. The keep-alive/prewarm machinery requires all of its prerequisite hooks and stays off if any fails to apply.
- Failures are counted per feature: 3 failures disable that feature and trigger a full raid-scope reset on the next frame; 20 failures in one raid suspend all keep optimizations until the next raid starts. Counting is silent in release builds.
- A throttled state-integrity sweep clears tracking for tracked components destroyed behind TSB's back.
- Release builds write no files and log only `Tushonka-Stutter-Begone <version> loaded.`, plus bounded `compatibility fallback: unknown Harmony owner '…' (plugin 'Name Version [GUID]', assembly '…') patched Type.Method -> folded …` warnings when an unknown mod triggers the auto-fallback (max 8 trigger lines plus one cap-summary line). Known-compatible mods with an active shim produce no fallback warnings.

## Compatibility

**Automatic fallback (`CompatGuard`, feature-granular)**

If an unknown mod has Harmony patches on any TSB target or on a sensitive EFT inventory UI class (`InventoryScreen`, `ItemsPanel`, `UIScreen`, `EquipmentTab`, `ContainersPanel`, `ComplexStashPanel`, `SimpleStashPanel`, the quick-access/health/quest-warning panels, `UIElement`, and the grid/slot views), TSB folds only the affected feature groups back to vanilla. The fold policy is a pure method-level rule table (`FoldPolicy`) with conservative per-class fallbacks for unknown methods on sensitive classes.

`TsbFeature` groups: `KeepScreen`, `KeepHud`, `KeepCorpse`, `KeepPanels`, `KeepQuickAccess`, `KeepHealth`, `KeepQuestWarning`, `Prewarm`, `GridDeferral`, `SlotDeferral`, `SlotPool`, `GridPool`, `GridViewPool`, `PrepareRepair`.

- Method-level rules fold only what depends on the patched method. Examples: `ComplexStashPanel.Show` folds corpse-keep + deferral; `SimpleStashPanel.Show` folds panel-keep + deferral; `GridView.CanDrag` folds gridview-pool; `SlotView.CanAccept`/`AcceptItem` fold nothing; `InventoryScreen.Close` folds screen-keep; `GridView.PrepareItems` folds prepare-repair.
- Unknown methods on sensitive classes keep the conservative fallbacks: lifecycle classes fold keep-alive/prewarm + deferral (`ContainersPanel` also folds slot-pool); `UIElement` and grid/slot classes fold everything.
- **Partial fallback:** folding only pools, deferral or `PrepareRepair` no longer resets kept raid UI. Only folds touching a keep feature or `Prewarm` trigger the raid-scope reset, and pending deferred views are flushed only when deferral folds are added or a reset is due.
- `GameObject.get_activeSelf`: panel-keep folds. `GameWorld.OnGameStarted`: no fold (only the `__runOriginal` postfix guard applies).

The scan runs on the first game frame, at raid start and every ~10 s; the fold mask is sticky until the game restarts. With `AutoFallback = false` the scan is disabled.

The fallback only sees Harmony patches. A mod that patches natively, or only polls `activeSelf`/`activeInHierarchy`, cannot trigger it automatically; the diagnostic build's loaded-plugin list and Harmony report identify such mods, and `[Diagnostic] SimulateUnknownPatch` can test the fold (it accepts TSB targets and sensitive-class neighbor methods, e.g. `ComplexStashPanel.Show;GridView.CanDrag`).

**Known-compatible mods** (allowlisted only while their version-gated shim is active; an unsupported or broken version gets the strict fallback):

| Mod | Versions | Behavior with TSB |
|---|---|---|
| SPTushonka core | 5.0.1 | Trusted platform code. |
| DynamicMaps | 1.4.x | Transpiles `MapPeekComponent.Update` so only TSB's off-canvas kept screen reads as inactive; minimap, peek overlay and Map tab keep working with full screen keep-alive. |
| HealthyInventory | 2.1.x | Leaves its borrowed health panel fully vanilla, transpiles corpse-root `activeSelf` checks so only TSB's held corpse root reads inactive, and skips its column cleanup once per TSB kept close so the combined column survives reopen. |
| LiveGearPreview | 1.5.x | Forces raid mode during TSB's off-canvas prebuild and re-shows the preview after a fast-show open. |
| Keycard Pouch | 1.5.x | Skips `PouchSlot.Place`/`PouchSlot.RemoveExisting` only when TSB skipped the matching `ContainersPanel.Show`/`Close`. The layout and GridView pools and layout-template prewarm stay active; only pouch-owned layouts/GridViews (template ID `6a1f0c0e0a11a00000000001` / grid IDs `6a1f0c0e0a11a000000000xx`) are excluded from pooling and destroyed vanilla so `PouchMapsView` reparenting stays intact. |
| DrakiaXYZ-LootRadius | 1.6.x | Verifies LootRadius's `LootRadiusPanel` bridge members and keeps TSB's kept screen close/fast-show active: on kept close the nearby panel is closed via its own `Close()`; on fast-show its show counter is bumped and a fresh `LootRadiusPanel` is built with the fresh item context/controller, so the nearby grid refreshes at the player's current position without `Show(full)`. Excludes the `lootRadiusGrid` fake grid from grid deferral, and excludes only the fake nearby stash from SimpleStash tab-switch keep (real container loot keeps its keep). If a bridge member is missing in a future 1.6.x build, it stays allowlisted and falls back to vanilla `Show(full)`/`Close` (kept screen off). |
| Tyfon.UIFixes | 7.0.x, 7.1.x | Verifies the five overlapping UIFixes patches and keeps TSB's kept screen close/fast-show active: HarmonyX still runs UIFixes's `InventoryShowPatch` postfix (raid `WindowManager.Clear()`) and `InventoryClosePatch` prefix (raid `WindowManager.SaveWindows()`) even when TSB skips `Show(full)`/`Close`. Folds only the Quick Use bar keep so UIFixes's `SetVisibility` override owns quick-bar visibility. Pools, deferral, HUD/panel/health/corpse keep and prewarm stay active. Unsupported versions fall back strictly. |

**Kept screen with UIFixes / LootRadius:** 2.5.0 keeps TSB's kept screen close/fast-show enabled with both mods. UIFixes's raid window-manager calls already run through Harmony; LootRadius's nearby-items panel is rebuilt by TSB's verified 1.6.x bridge on every fast-show (fresh scan at the player's current position) while the kept close closes the panel. If LootRadius 1.6.x changes an internal member, the shim stays allowlisted but falls back to vanilla `Show(full)`/`Close` (kept screen off) instead of breaking the panel.

**Known issues**
- **DynamicMaps minimap stutter on inventory close:** with the minimap enabled, the frame after close spikes (~15-27 ms total, ~+8-19 ms over baseline; ~9-10 ms with the minimap hidden) while DynamicMaps rebuilds the minimap. TSB's own close work is ~1 ms.
- **LiveGearPreview first-open stutter:** the first inventory open is heavier with LiveGearPreview installed (~34 ms window vs ~22-24 ms without; the deploy prebuild frame grows to ~83-85 ms for its first 3D preview build, plus two async preview-loading stalls before the first open). Later reopens are smooth (~11-13 ms).

## Performance

Indicative worst-frame numbers from development builds on SPT 5.0.1 (single runs; hardware and scene load vary; baseline frame time ~6.5-8 ms; `DeferredBudgetMs` 0.5 in most tests). Deltas are worst frame minus that event's baseline. 2.2.0-2.4.0 are compatibility/architecture releases and leave the measured hot paths unchanged. 2.5.0 restores the kept screen with UIFixes/LootRadius and the layout/GridView pools with Keycard Pouch, so the kept-screen measurements above apply again with those mods installed (LootRadius still performs its nearby scan and panel build per plain open, as it does in vanilla).

| Scenario | v1.7.0 / earlier dev | v1.8.0 | v1.9.0 dev |
|---|---|---|---|
| Plain Gear open / close | ~9.6-11.2 / 9.6-12.5 ms | ~8.5-10 / ~9-11 ms | follow-up ~8-11 ms; first open ~22-24 ms (delta ~+15-17), first close ~15-16 ms (delta ~+8); later closes ~8-10 ms (delta ~+1-3) |
| Gear <-> Health tab switch | 14.8-18.7 ms | 8.2-9.5 ms typical | unchanged (~8-11 ms typical) |
| Gear <-> Health with corpse open | 18.9-26.5 ms | 10.4-10.8 ms | unchanged (~10-11 ms) |
| Gear <-> Health with container open | - | 10.1-10.6 ms | unchanged (~10-11 ms) |
| Loot container open | 19.3-24.9 ms | 10.6-13.7 ms | open-frame delta ~+2-4 ms typical; heavy 22-item crate +4.2 ms (4 in-frame + 18 deferred); first container of raid ~+7.8 ms; deferred fill on quiet frames |
| Loot container close | 12.8-14.0 ms | 10.5-12.5 ms | unchanged/smooth |
| Corpse open | 31-45 ms | ~18-21 light, ~27-31 heavy | open-frame delta ~+1.5-5.5 ms typical (48-item corpse +3.8 ms: 4 in-frame + 37 deferred); fill over ~0.3-0.5 s |
| Corpse close | 14.2-18.7 ms | ~12-14 ms | smooth; same-corpse reopen reuses held UI instantly |
| First inventory open per raid | ~45-54 ms | ~34 ms | ~22-24 ms (delta ~+15-17 ms) |
| First inventory close after first open | ~17-19 ms | ~15-19 ms | ~15-16 ms (delta ~+8 ms); later closes delta ~+1-3 ms |

Remaining costs are mostly EFT-internal: rebuilding corpse/loot grid wrappers, canvas rebuilds for visible content, first-time `InventoryScreen.Show(full)` setup, first-close screen-manager/HUD-restore cold work, and `Diz.Jobs` main-thread continuations (~4.5-6.5 ms) for item icons never seen before in the session (cached afterwards). Deploy has a one-time ~40-45 ms prebuild frame plus an ~8 ms quiet-frame quest-warning prebuild (larger with HealthyInventory and/or LiveGearPreview).

## Verification

- Tested on SPT 5.0.1 (player and scav) across raids, hideout and shooting range: inventory open/close, corpse and container loot, Gear <-> Health switches, held-corpse reopen, Quick Use bars, quest warning, and item drag/click interactions.
- **2.5.0** tested with Tyfon.UIFixes 7.0.2 and 7.1.0, DrakiaXYZ-LootRadius 1.6.0, Keycard Pouch 1.5.2, DynamicMaps 1.4.1, HealthyInventory 2.1.1, LiveGearPreview 1.5.0, SPTushonka 5.0.1 and Configuration Manager 19.0.0:
  - 2.5.0-diag UIFixes 7.0.2 only: `9 TSB target(s) shared, 13 sensitive neighbor method(s), 0 unknown trigger source(s), blocked=quick-access-keep`; kept screen close/fast-show + LiveGearPreview re-show active, Quick Use bar and hideout window restore normal; zero TSB errors, `ErrorLog.log` 0 bytes.
  - 2.5.0-diag LootRadius 1.6.0 only: `7 TSB target(s) shared, 6 sensitive neighbor method(s), 0 unknown trigger source(s), blocked=none`; kept screen + nearby-panel bridge cycled ~39 times (closed on kept close, rebuilt fresh on fast-show) with zero bridge failures; nearby list, drops/pickups, quest-item lock, container/corpse tab keep verified; zero TSB errors, `ErrorLog.log` 0 bytes.
  - 2.5.0-diag all mods (UIFixes 7.0.2): `12 TSB target(s) shared, 15 sensitive neighbor method(s), 0 unknown trigger source(s), blocked=quick-access-keep`; kept screen + bridge 28 closes / 23 rebuilds, zero failures; layout/GridView pools active with pouch grids excluded (`grid-pool: reused ContainedGridsView` / `pooled GridView clone`, layout prewarm queued 77 layouts); pouch slot/map selector (18 grids) worked; container loot tab-switch keep active under LootRadius; zero TSB errors, `ErrorLog.log` 0 bytes.
  - 2.5.0-diag all mods with UIFixes 7.1.0: same compat report/folds, kept screen + bridge (14 closes / 11 rebuilds) + pools + container tab keep active, zero failures; zero TSB errors, `ErrorLog.log` 0 bytes.
  - Only external noise in the logs: Keycard Pouch's own auto-fill server-rejected warning and "No backpack or secure container in the container panel" warnings, a HealthyInventory effect-icon coroutine warning, bot-handbook `node for item id ... is null`, missing Scav quest.
  - Release smoke test (release DLL 145,920 bytes, SHA-256 `B7FAE55E…C7BA`; all mods installed): `LogOutput.log` 1,988 lines / 201,408 bytes; TSB lines only `Loading [Tushonka-Stutter-Begone 2.5.0]`, two standard Il2CppInterop warnings, mono-type registration and `Tushonka-Stutter-Begone 2.5.0 loaded.`; no `compatibility fallback` warnings and no compat/keep-alive/prewarm/defer/bridge lines; `ErrorLog.log` 0 bytes; 4 release config keys; no `events-*.jsonl` directory; user: "Test done".
- **Release build:** 0 warnings/errors; `tools/audit-release.ps1` PASS (16 checks: 16 release types, 2 bounded log calls, 4 config binds, no profiler/diagnostic code or strings in decompiled text or raw binary, version 2.5.0); `spt-il2cpp-doctor scan` CLEAN; pure-logic tests 17/17 passed (`tests/TsbLogicTests`, also run by `.github/workflows/ci.yml`).
- **v2.5.0 artifacts:** release DLL 145,920 bytes, SHA-256 `B7FAE55EF64FAAAE5CA280E05EB050F301E48F3FB17E94A473D1F1B60405C7BA`; dev DLL 243,200 bytes, SHA-256 `DE97E2F3FFFF105F898DD578A745B36370210A2BB3F9442CC86B3E2B4B837D96`. Release/dev ZIP sizes and SHA-256 hashes are listed in the GitHub release notes and `docs/RESEARCH-NOTES.md`.
- Full per-version validation logs, measurements, native findings and implementation details: [`docs/RESEARCH-NOTES.md`](docs/RESEARCH-NOTES.md).

## Diagnostic and profiling builds

Release builds contain **only the fixes**: the profiler, diagnostic timers, event log writer, diagnostic hooks and debug logging are excluded at compile time.

- **Profiling build** (`-p:Profiling=true`, published as the `2.5.0-dev` pre-release): adds `Profiling\Enabled` (default `true`), which writes a JSONL event log to `C:\SPT\Tushonka-Stutter-Begone\events-<timestamp>.jsonl` plus diagnostic timers in `LogOutput.log`. Set it to `false` to run without profiling overhead.
- **Diagnostic build** (`-p:Diagnostic=true`, `2.5.0-diag`): lighter logging-only build; keeps TSB's `world:`/`corpse:`/`keep-alive:`/`defer:`/`prewarm:`/`compat:`/`hud:`/`hooks:` lines in `LogOutput.log`, with no event log and no profiling key.
- Both log the loaded plugin list, every shared TSB target and sensitive neighbor method with patch counts, resolved plugin and `known`/`UNKNOWN` classification, a conflict summary, owner-folded feature names and incremental auto-fallback lines. Both expose `[Diagnostic] SimulateUnknownPatch` (semicolon-separated `Type.Method` names, e.g. `ComplexStashPanel.Show;GridView.CanDrag`) to attach a fake unknown Harmony owner to TSB targets or sensitive-class neighbor methods for testing the fold matrix. 2.5.0 also logs the LootRadius kept-screen bridge activity (`lootradius: nearby panel closed on kept screen close` / `rebuilt on fast-show`) and pool reuse lines.

See the [v2.5.0-dev release](https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone/releases/tag/v2.5.0-dev) for reporting instructions. `analysis/summarize_events.py` and `analysis/detail_events.py` read the event logs.

## Build from source

Requirements: .NET SDK 10 and SPT 5.0.1 at `C:\SPT` (override with `-p:SPTRoot=<path>`). Version is set once in `TushonkaStutterBegone/TushonkaStutterBegone.csproj` (`<VersionPrefix>`); the build generates `Plugin.PluginVersion` from it for release / `-diag` / `-dev`.

```powershell
# Release build (fixes only)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -o .\build-release
# Diagnostic build (log only)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Diagnostic=true -o .\build-diag
# Profiling build (event profiler + Diag timers)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Profiling=true -o .\build-dev
# Audit the release DLL (requires ilspycmd; fails on any profiler/diagnostic leak)
powershell -File .\tools\audit-release.ps1 -Dll .\build-release\TushonkaStutterBegone.dll -ExpectedVersion 2.5.0
# Pure-logic compatibility/fold-policy tests (no SPT files needed; also run by CI)
dotnet run --project .\tests\TsbLogicTests\TsbLogicTests.csproj -c Release
```

Deploy only `TushonkaStutterBegone.dll` (to `C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\`). The assembly embeds the source URL, license and version metadata.

## Repository layout

- `TushonkaStutterBegone/` - plugin source:
  - `ContainersPoolRuntime.cs` (shared state, feature gates, raid lifecycle/reset, errors, logging) and feature modules `ContainersPoolRuntime.Prewarm.cs`, `.Teardown.cs`, `.Panels.cs`, `.ScreenKeep.cs`, `.PrepareRepair.cs`, `.Containers.cs`, `.Corpse.cs`, `.EquipmentTab.cs`, `.Pools.cs`, `.Deferral.cs` (partial class).
  - `FeatureModel.cs` (`TsbFeature` + pure `FoldPolicy`), `CompatGuard.cs`, `CompatRegistry.cs`, `HookRegistry.cs` (declarative hook table), `UIFixesCompat.cs`, `DynamicMapsCompat.cs`, `HealthyInventoryCompat.cs`, `LiveGearPreviewCompat.cs`, `KeycardPouchCompat.cs`, `LootRadiusCompat.cs`, `HudKeepAlive.cs`, `Patches.cs`, `Plugin.cs`.
  - Development-only (excluded from release builds): `Diag.cs`, `ProfilerRuntime.cs`, `Models.cs`, `EventLogWriter.cs`.
- `tests/TsbLogicTests/` - zero-dependency pure-logic tests for feature masks and `FoldPolicy` (compiles `FeatureModel.cs` directly).
- `.github/workflows/ci.yml` - CI running the logic tests on push/PR (the mod build itself needs SPT interop DLLs and runs locally).
- `tools/audit-release.ps1` - release artifact audit (types, log calls, file output, config binds, version, diagnostic phrases, binary scan).
- `docs/RESEARCH-NOTES.md` - technical findings, native/IL2CPP notes, experiments, measurements and per-version validation records.
- `analysis/` - Python helpers for reading the development event logs.
- `README.md`, `LICENSE`, `.gitignore`.

## Contributors

- **CrowsAndMoonlight** - author; project direction, in-game testing, profiling runs and releases.
- **OpenCode (DeepSeek V4.1 Flash)** - AI coding assistant; fix implementation, profiling/analysis tooling, research notes and documentation.

## License

MIT License - see [`LICENSE`](LICENSE).

Source code: https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone
