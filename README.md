# Tushonka-Stutter-Begone

Client-side performance fixes for inventory, loot-container, corpse, Tasks and Overall UI stutter in **SPT 5.0.1** (Unity 6 / IL2CPP).

EFT's raid inventory rebuilds a lot of UI every time you open, close or switch panels, expand a quest or change Overall sub-tabs. This plugin keeps that UI alive, pools and reuses the views it cannot keep, prewarms the expensive screens during deploy, and spreads heavy row creation over quiet frames. It does **not** change items, inventory logic, quests, stats, balance, networking or profile data; the keep-alive, pooling, deferral and prewarm hooks are scoped to player UI in raid, and the only globally active effect is the RenderStack UI-blur suppression described below.

| | |
|---|---|
| Version | 2.9.3 |
| Requirements | SPT 5.0.1 with BepInEx 6 (IL2CPP) |
| License | MIT |
| Author | CrowsAndMoonlight |
| Contributors | CrowsAndMoonlight, DeepSeek V4.1 Flash 1214 |

## Installation

1. Download `Tushonka-Stutter-Begone-2.9.3.zip` from the [Releases](https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone/releases) page and extract it into your SPT folder, or copy `TushonkaStutterBegone.dll` into `C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\`.
2. Launch the game once. BepInEx creates the config at `C:\SPT\BepInEx\config\com.crowsandmoonlight.tushonkastutterbegone.cfg`.

No other files are needed at runtime. Lobby, trader and hideout inventory screens are intentionally left vanilla; only the global UI-blur suppression applies outside raids while TSB is enabled.

## Configuration

Edit `BepInEx\config\com.crowsandmoonlight.tushonkastutterbegone.cfg` (or use BepInEx Configuration Manager). Changes take effect after restarting the game.

| Key | Default | Description |
|---|---|---|
| `General\Enabled` | `true` | Master switch. `false` disables all of the mod's fixes. |
| `General\Prewarm` | `true` | During the hidden raid deploy countdown (and idle frames after it), prebuilds pooled slot views, rig/backpack grid layouts, the raid inventory screen, player Gear panels, quest warning, Tasks pool/prewarm objects and the Overall tab's stats layouts and preview setup, and warms first-close costs. `false` skips this work (fixes still run). |
| `General\DeferredBudgetMs` | `1.0` | Per-frame budget (0.2-5.0 ms) for creating deferred item views, slot icons, reward rows and stat rows on quiet frames (and on deploy-countdown frames for deploy-generated work). Lower = smoother, slower fill-in; higher = faster fill-in. |
| `Compatibility\AutoFallback` | `true` | Fold affected optimizations back to vanilla when an unknown mod Harmony-patches the same inventory UI code paths. `false` disables the auto-fallback. |

The diagnostic build adds `[Diagnostic] SimulateUnknownPatch`; this is not present in release builds.

## What it does

**Keep-alive and fast paths**
- Player `ContainersPanel`, `EquipmentTab`, `ItemsPanel`, health panels and the Quick Use bar stay built across opens, closes and tab switches instead of being destroyed and rebuilt. Hidden roots are moved off-canvas, not deactivated, and restored on the next open.
- Plain Gear open/close on the raid `InventoryScreen` uses a kept screen: close hides it off-canvas with the required side effects mirrored, and the next open fast-shows it without a full `Show(full)` rebuild. Loot and corpse opens flush the kept screen first and run the vanilla path.
- The corpse `ComplexStashPanel` is prewarmed in small steps during deploy and held built off-canvas on close, so reopening the same corpse is instant. Any other inventory/loot/corpse open tears the held UI down first.
- The raid HUD is hidden/restored by off-canvas moves instead of `SetActive` + fade. Its Quick Access bar is never intercepted and always runs vanilla.
- Switching Gear <-> Health keeps the open corpse/container loot panel displayed instead of closing and rebuilding it.
- In raid, the inventory Tasks tab (`TasksScreen`) is kept alive across top-level tab switches and across inventory close/reopen while it is the active tab: closing moves it off-canvas with its quest views/subscriptions intact, and the next open restores it with a fast-show instead of rebuilding the screen (the first open in a raid still builds vanilla). Kept-screen flush, screen retrack and world/compat/circuit-breaker reset tear the kept tab down with the vanilla `Close` path. Folded independently as `KeepTasks`.
- Inside the raid Tasks tab, switching between the Story view (`MainQuestTabView`) and the Side/Daily quest panel (`TasksPanel`) keeps both built off-canvas instead of closing and rebuilding the Story chapter icons/description/tasks/linked-items/notes or the quest list: each switch restores the sub-tab and refreshes refs, and the Side <-> Daily filter change flushes the panel to a fresh vanilla/virtual Show. Kept sub-tabs are torn down with the Tasks tab and on compatibility fold. Folded independently as `KeepTasks` (Story) and with the quest list virtualization below (`TasksPanel`).
- The raid Tasks tab quest list (`TasksPanel.Show`, the Side/Daily sub-tabs) is virtualized when it has 32+ quests: only the rows in the scroll viewport (plus overscan and the expanded row) exist as `NotesTask` views, offscreen rows are represented by layout gaps that preserve scroll height, scrolling reuses rows, and rows are pooled across sub-tab switches/opens instead of re-instantiated. Filtering/sorting uses EFT's native comparer list. This removes the all-rows `NotesTask` build freeze and the sustained per-frame cost of hundreds of active rows whose only job is to sit offscreen. Filtering, sorting, favorites, search and expanded descriptions still go through the native handlers. Small lists and non-raid screens stay vanilla (QSO handles the out-of-raid Tasks list). Folded independently as `VirtualTasksList`.
- Side quest expansions reuse pooled objective rows and pooled reward lists/reward views instead of destroying and re-instantiating them on every click. Long objective lists build the first rows immediately and fill the rest over the next frames (4 rows/frame within the deferred budget); heavy reward lists show the first two rewards immediately and append the rest at 1 row/frame; starting-equipment rewards are recycled through the same pool. The Story chapter linked-item list also reuses its rows.
- After the first Side/Daily build in a raid, a hidden prewarm quietly creates the objective/reward pool objects and warms the cold quest-description stages so the first task expansion is cheaper.
- The Overall tab caches its spawned stat-group layouts per profile/counters/sub-tab and replaces the all-at-once stat-row build with a light group show plus deferred rows (2-3 rows/frame within the budget). Switching between Overall / PMC / Scav reuses the cached layout instead of rebuilding it. The tab is kept alive hidden between opens (its 3D preview model, camera and subscriptions are closed normally; only the cached UI layout stays warm behind a hidden CanvasGroup), so reopening and toggling avoid the TMP text rebuild in vanilla. During deploy a hidden version of the real Overall tab is warmed once, including the Overall/PMC/Scav variants and preview model, and parked for the first real open. Cached stat columns are tracked only from the vertical groups TSB's own `CreateVerticalGroup` postfix sees for the tracked Overall `StatisticsSpawn`, and are retired for EFT's vanilla cleanup on world changes/eviction instead of being destroyed while cleanup delegates still reference them; the post-raid `SessionResultStatistics` screen is never touched by the Overall cache hooks.
- The RenderStack inventory/UI background blur (`InventoryBlur`, driven by `CameraManager.Blur`) is suppressed while TSB is enabled, so that post-process pass no longer runs when the inventory, containers, corpses or menu UI open. Folded independently as `DisableUiBlur` if another mod patches the blur effect.

**Pooling and prewarm**
- Slot views, `ContainedGridsView` layouts and non-templated `GridView` clones are pooled and reused instead of instantiated.
- Deploy prewarm runs inside the hidden raid deploy countdown window (starting at `GameWorld.OnGameStarted`, ending after its 10 s timer or when the first inventory/loot panel opens), one stage per frame without waiting for a quiet frame. After that window it falls back to normal quiet-frame pacing. It builds pooled slot views, the player's layouts and every runtime rig/backpack layout template, prebuilds the raid screen, player panels and quest warning off-canvas, and warms the Tasks pools and the hidden Overall tab (including its Overall/PMC/Scav stat variants and preview model).

**Deferred creation**
- Item views, slot icons, reward rows and Overall stat rows beyond a small in-frame budget are created on following quiet frames, capped by `General\DeferredBudgetMs`. The quiet check is framerate-agnostic and based only on observed frame times: a frame is quiet when it is at or below `max(12 ms, 20th-percentile baseline of the last ~2 s × 1.2)`, with a two-frame cooldown after a frame above the threshold. This works the same at 30/60/120 fps or uncapped. Deploy-generated deferred work also drains during the hidden deploy countdown window. Heavy 20+ item containers, corpses, large quest lists and reward lists fill in over a fraction of a second instead of stalling the open frame.

**Recovery and cleanup**
- The rare EFT `GridView.PrepareItems` `Collection was modified` abort on tracked loot grids is repaired by queueing the missing item views through the deferred path. Other exceptions and non-loot grids propagate untouched.
- Everything is raid-scoped: leaving a raid or entering the next one restores off-canvas roots and closes kept UI with EFT's vanilla paths before persistent screens are reused.
- Overall stat-cache cleanup: cached vertical groups are retired to EFT's own `StatisticsSpawn.Close` cleanup instead of being destroyed while the live spawn still holds delegates for them; a missing-template guard makes deploy prewarm/build skip cleanly instead of triggering vanilla NRE bursts. Post-raid RAID ENDED statistics (`SessionResultStatistics`, type `Session`) run fully vanilla.

**Reliability**
- Only concrete (closed) methods are hooked — generic instance methods are hooked through their constructed methods where needed (for example `ShowInitialBlock<Quest>`); no open generic definitions, no async `MoveNext` and no `GameWorld.Dispose` patch. Every hook is optional: a missing hook disables its feature and vanilla runs. The core keep-alive/prewarm machinery requires all of its prerequisite hooks and stays off if any fails to apply; independently verified features (Tasks keep/virtual list, UI blur suppression, compat shims) use their own hook gates.
- Failures are counted per feature: 3 failures disable that feature and trigger a full raid-scope reset on the next frame; 20 failures in one raid suspend all keep optimizations until the next raid starts. Counting is silent in release builds.
- A throttled state-integrity sweep clears tracking for tracked components destroyed behind TSB's back.
- Release builds write no files and log only `Tushonka-Stutter-Begone <version> loaded.`, plus bounded `compatibility fallback: unknown Harmony owner '…' (plugin 'Name Version [GUID]', assembly '…') patched Type.Method -> folded …` warnings when an unknown mod triggers the auto-fallback (max 8 trigger lines plus one cap-summary line). Known-compatible mods with an active shim produce no fallback warnings.

## Compatibility

**Automatic fallback (`CompatGuard`, feature-granular)**

If an unknown mod has Harmony patches on any TSB target or on a sensitive EFT inventory UI class (`InventoryScreen`, `ItemsPanel`, `UIScreen`, `EquipmentTab`, `ContainersPanel`, `ComplexStashPanel`, `SimpleStashPanel`, the quick-access/health/quest-warning panels, `TasksScreen`/`TasksPanel`/`TasksFilterManager`, quest objectives/reward views, the Overall stats classes, `UIElement`, and the grid/slot views), TSB folds only the affected feature groups back to vanilla. The fold policy is a pure method-level rule table (`FoldPolicy`) with conservative per-class fallbacks for unknown methods on sensitive classes.

`TsbFeature` groups: `KeepScreen`, `KeepHud`, `KeepCorpse`, `KeepPanels`, `KeepQuickAccess`, `KeepHealth`, `KeepQuestWarning`, `KeepTasks`, `VirtualTasksList`, `Prewarm`, `GridDeferral`, `SlotDeferral`, `SlotPool`, `GridPool`, `GridViewPool`, `PrepareRepair`, `DisableUiBlur`.

- Method-level rules fold only what depends on the patched method. Examples: `ComplexStashPanel.Show` folds corpse-keep + deferral; `SimpleStashPanel.Show` folds panel-keep + deferral; `GridView.CanDrag` folds gridview-pool; `SlotView.CanAccept`/`AcceptItem` fold nothing; `InventoryScreen.Close` folds screen-keep; `GridView.PrepareItems` folds prepare-repair.
- Unknown methods on sensitive classes keep the conservative fallbacks: lifecycle classes fold keep-alive/prewarm + deferral (`ContainersPanel` also folds slot-pool); `UIElement` and grid/slot classes fold everything.
- **Partial fallback:** folding only pools, deferral or `PrepareRepair` does not reset kept raid UI. Only folds touching a keep feature or `Prewarm` trigger the raid-scope reset, and pending deferred views are flushed only when deferral folds are added or a reset is due.
- `GameObject.get_activeSelf`: panel-keep folds. `GameWorld.OnGameStarted`: no fold (only the `__runOriginal` postfix guard applies).

The scan runs on the first game frame, at raid start and every 600 frames; the fold mask is sticky until the game restarts. With `AutoFallback = false` the unknown-owner scan is disabled, but verified compatibility shims still apply (including any small feature fold they explicitly own).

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
| Moxxaart-QuestScreenOptimization | 1.0.x | Verifies its four patches (`TasksPanel.Show`/`FilterSort`/`Sort`, `TasksFilterManager.Validate`). QSO only virtualizes the main-menu Character > Tasks list and its patches are no-ops in raid (`TasksPanel._isInRaid`); TSB's raid Tasks tab keep-alive and raid quest-list virtualization stay active with no feature folded. Unsupported versions fall back strictly. |
| Maximozev-FieldTerminal | 1.2.x | Verifies its three PDA patches (`SearchableItemView.Show` battery-in-slot prefix, `GridView`/`SlotView.HighlightItemViewPosition` green-highlight postfixes) and allowlists it with no TSB feature folded: slot/grid pools, item/slot deferral and corpse/container keep-alive stay active, so looting bodies with the terminal installed stays smooth. Unsupported versions or missing patches fall back strictly. |

**Kept screen with UIFixes / LootRadius:** TSB keeps its kept screen close/fast-show enabled with both mods. UIFixes's raid window-manager calls already run through Harmony; LootRadius's nearby-items panel is rebuilt by TSB's verified 1.6.x bridge on every fast-show (fresh scan at the player's current position) while the kept close closes the panel. If LootRadius 1.6.x changes an internal member, the shim stays allowlisted but falls back to vanilla `Show(full)`/`Close` (kept screen off) instead of breaking the panel.

**Known issues**
- **DynamicMaps minimap stutter on inventory close:** with the minimap enabled, the frame after close spikes (~15-27 ms total, ~+8-19 ms over baseline; ~9-10 ms with the minimap hidden) while DynamicMaps rebuilds the minimap. TSB's own close work is ~1 ms.
- **LiveGearPreview first-open stutter:** the first inventory open is heavier with LiveGearPreview installed (~34 ms window vs ~22-24 ms without; the deploy prebuild frame grows to ~83-85 ms for its first 3D preview build, plus two async preview-loading stalls before the first open). Later reopens are smooth (~11-13 ms).
- **Deploy-time Overall prewarm spikes (deferred):** ModProfiler captures still show a few `ModRuntime.Update` frames (~50-94 ms) during the hidden deploy-time Overall warm (prewarm completes in ~1.4 s). This happens behind the deploy countdown and is deferred to a later optimization pass.

## Performance

Indicative worst-frame numbers from development builds on SPT 5.0.1 (single runs; hardware and scene load vary; baseline frame time ~6.5-8 ms; `DeferredBudgetMs` 0.5 in most tests; kept-screen path active). Deltas are worst frame minus that event's baseline.

| Scenario | Worst frame |
|---|---|
| Plain Gear open / close | Follow-up open ~8-11 ms; first open ~22-24 ms (delta ~+15-17), first close ~15-16 ms (delta ~+8); later closes ~8-10 ms (delta ~+1-3) |
| Gear <-> Health tab switch | ~8-11 ms typical |
| Gear <-> Health with corpse open | ~10-11 ms |
| Gear <-> Health with container open | ~10-11 ms |
| Loot container open | Open-frame delta ~+2-4 ms typical; heavy 22-item crate +4.2 ms (4 in-frame + 18 deferred); first container of raid ~+7.8 ms; deferred fill on quiet frames |
| Loot container close | Smooth (no significant spike) |
| Corpse open | Open-frame delta ~+1.5-5.5 ms typical (48-item corpse +3.8 ms: 4 in-frame + 37 deferred); fill over ~0.3-0.5 s |
| Corpse close | Smooth; same-corpse reopen reuses held UI instantly |
| First inventory open per raid | ~22-24 ms (delta ~+15-17 ms) |
| First inventory close after first open | ~15-16 ms (delta ~+8 ms); later closes delta ~+1-3 ms |
| Tasks tab first open per raid | ~75-90 ms one-time (builds the Side/Daily screen); later opens are much cheaper |
| Tasks Side task expand | ~9-15 ms click typical; long objective/reward lists fill over the next frames (~8-11 ms fill frames) |
| Tasks Side <-> Daily / Story switches | ~8-12 ms typical after the first build |
| Overall tab first open per raid | Click ~9 ms, next frames ~9-11 ms; then steady ~6-9 ms (prewarmed in deploy) |
| Overall tab close / reopen / sub-tab toggle | Close ~10-11 ms; reopen ~12 ms; Overall/PMC/Scav toggles ~11-12 ms (cached layouts) |

Remaining costs are mostly EFT-internal: rebuilding corpse/loot grid wrappers, canvas rebuilds for visible content, first-time `InventoryScreen.Show(full)` setup and the first Tasks-tab build, first-close screen-manager/HUD-restore cold work, and `Diz.Jobs` main-thread continuations (~4.5-6.5 ms) for item icons never seen before in the session (cached afterwards). Deploy has one-time prebuild/prewarm frames hidden behind the deploy loading screen (including the Tasks pools and Overall tab warm-up). While the Overall tab is visible, its vanilla 3D preview model renders (~1.5 ms/frame extra camera work in captures) as usual; TSB tears that preview down when the tab closes and only keeps the cached UI layout warm. With verified mods such as FieldTerminal, or unknown mods handled by the automatic fallback such as StripperClips, only the specific feature group their patches overlap folds (for example `GridViewPool` for StripperClips' `GridView.CanAccept`); the rest of the corpse/container pooling and deferral stays active. Earlier-version measurements and per-build timings are in `docs/RESEARCH-NOTES.md`.

## Verification

- Tested on SPT 5.0.1 (player and scav) across raids, hideout and shooting range: inventory open/close, corpse and container loot, Gear <-> Health switches, held-corpse reopen, Quick Use bars, quest warning, Tasks tab/sub-tabs, quest expansion/rewards, Overall tab/toggles/reopen, and item drag/click interactions.
- **2.9.3** (Overall cache lifecycle + deploy-prewarm/session-stats fix):
  - Release build: 0 warnings / 0 errors; **242,688 bytes**, SHA-256 `2BBDB2788AE7B998DF40377E376A59F3F780B0D84E8899832856673E99255F49`; `tools/audit-release.ps1 -ExpectedVersion 2.9.3` PASS (16 checks: 19 release types, 2 bounded log calls, 4 config binds, no profiler/diagnostic/Telemetry code or strings in decompiled text or raw binary); pure-logic tests 26/26 passed.
  - Diagnostic build: **366,080 bytes**, SHA-256 `E923F3A88DD61B3E26AF74BBE2A3A8B2A2100A9A9334F52392B7D7DB54D36437`.
  - In-game validation (2.9.3-diag, 31-plugin list incl. FieldTerminal 1.2.0, DynamicMaps 1.4.2 and StripperClips 2.0.0, ForceMipStreaming disabled): Interchange and Ground Zero raids. Deploy prewarm completed cleanly (`overall: prewarm done 1390 ms roots=10 entries=4`, second raid `roots=9 entries=3`) with the only exception being the known single first-activation `OverallStatsPanel.FillStats` NRE; zero `TemplateList.CreateView`, `CreateVerticalGroup` or stale-cleanup NREs. An intermediate build exposed blank post-raid RAID ENDED statistics because the new template guard intercepted the `SessionResultStatistics` (`type=Session`) stats spawn; scoping `StatsSpawnPrefix` to Overall-type spawns only fixed it, and the follow-up run confirmed `StatsSpawn.SpawnStats=0.3 ms` on the RAID ENDED screen with no warnings and correct statistics (user confirmed).
  - Fixes: Overall cache now tracks only vertical groups returned by its tracked `StatisticsSpawn.CreateVerticalGroup` postfix (never scans `_statsContainer` children, so templates are never captured/destroyed); cache clear/eviction deactivates and retires roots for EFT's own `StatisticsSpawn.Close` cleanup instead of destroying them while vanilla delegates still reference them; a template/container liveness guard makes prewarm and build skip cleanly if state is ever invalid; post-raid `SessionResultStatistics` stats run completely vanilla. Deploy-time prewarm cost seen in ModProfiler (~50-94 ms `ModRuntime.Update` frames during the hidden Overall warm) remains for a later profiling pass.
  - Release-build validation (31 plugins, 3 Sandbox raids): only the expected StripperClips `gridview-pool` compatibility-fallback warning; zero TSB errors or TSB trampoline exceptions; clean post-raid RAID ENDED statistics on every raid; the single known first-activation `OverallStatsPanel.FillStats` NRE appeared once in the first raid only.
- **2.9.2** (full code-review + validation hardening pass):
  - Release build: 0 warnings / 0 errors; **241,664 bytes**, SHA-256 `AC5D78AC0A9A0CA3064E0CD9781D33B7821AC59BBB9DCB27539D62B1459C0417`; `tools/audit-release.ps1 -ExpectedVersion 2.9.2` PASS (16 checks: 19 release types, 2 bounded log calls, 4 config binds, no profiler/diagnostic/Telemetry code or strings in decompiled text or raw binary); pure-logic tests 26/26 passed.
  - Diagnostic build: **364,032 bytes**, SHA-256 `43A823E01F6788208652825AAC87040213EEEE7660DB707528148DA9E12847A1`.
  - Hardening from three independent review passes: one-shot circuit-breaker reset + HUD re-arm after in-raid reset; Overall kept-visible variant tracking (no overlapping variants on reopen) and spawn-change cache clearing; row-pool clearing no longer wipes linked/objective/reward pools (kept Story rows intact) with full quest-pool teardown on TasksScreen close; reward fill overflow flush and unpoolable-list cleanup; player ContainersPanel stale-slot pre-rebuild cleanup; GeneratedGridsView unpoolable-child cleanup; health-panel active-only keep; PrepareItems strict exception/queue handling; dead-sweep key/ref cleanup and corpse-sweep flags; screen-warm restore on abandoned/exception paths; fold-table fixes (`UIElement.Close`, `EquipmentTab` fallback, independent feature gating), exact transpiler replacement counts, assembly-strict shim allowlisting, broader release-audit regexes and config/doc wording corrections. See `docs/RESEARCH-NOTES.md` (“Post-2.9.1 full code review”) for details and residual notes.
- **2.9.1** (FieldTerminal 1.2.x compatibility + corpse compatibility-fold fix):
  - Release build: 0 warnings / 0 errors; **239,104 bytes**, SHA-256 `B33E5A667D7949494C571A5C30483A485E493D50C7D1419AB51BA19EDA6A7F73`; `tools/audit-release.ps1 -ExpectedVersion 2.9.1` PASS (16 checks: 19 release types, 2 bounded log calls, 4 config binds, no profiler/diagnostic/Telemetry code or strings in decompiled text or raw binary); pure-logic tests 26/26 passed.
  - Diagnostic build: **360,960 bytes**, SHA-256 `658719F6B3371FCE710ADB66A0AAA990A3E23DCCAE38F53EA65297C84D01A22D`.
  - In-game validation (full 30-plugin test list incl. FieldTerminal 1.2.0, Leave Containers Open 2.1.0, DynamicMaps 1.4.2, StripperClips 2.0.0): `compat: fieldterminal: v1.2.0.0 verified`; all three FieldTerminal patches shown as `(known owner)` and only StripperClips' `GridView.CanAccept` still folds `gridview-pool`; zero `compatibility fallback` warnings for FieldTerminal; body looting across multiple bodies with corpse hold/reuse and other-corpse teardowns logged, zero duplicate-key `TacticalVest` exceptions (was 8 before 2.9.1), user reported it worked. Only the known harmless prewarm `OverallStatsPanel.FillStats` NRE remained once in the diagnostic log.
- **2.9.0** (Tasks and Overall tab pass + framerate-agnostic pacing):
  - Release build: 0 warnings / 0 errors; 237,056 bytes, SHA-256 `7ACD4A72ADA88FDC56DE630859B6E4380AEEBDE6BCEE37B0B0BDFDFDD7E1F2D2`; audit PASS (16 checks); pure-logic tests 26/26 passed (feature masks, fold rules including Tasks/quest/Overall/blur/QSO, QuietFrameGate).
  - In-game validation (SPT 5.0.1 + SPT-Telemetry captures): latest Overall/Tasks capture p50 **6.92 ms**, p95 **10.20 ms**; first Overall open click **8.9 ms** / next **9.0 ms**, `Overall.Show=1.2 ms`, `TMP 0.8×40` (down from 2.7×191), toggles **11.7-12.2 ms** with cache restores, 3D preview camera torn down on tab close (`cam 2→1`, extra-camera time 0); Tasks typical opens ~8-18 ms with smooth deferred fill, heavy reward/objective lists staged; user reported no stutter on the final pass.
  - Compatibility validation from the 2.5.0 pass applies (UIFixes 7.0.2/7.1.0, LootRadius 1.6.0, Keycard Pouch 1.5.2, DynamicMaps 1.4.1, HealthyInventory 2.1.1, LiveGearPreview 1.5.0, SPTushonka 5.0.1, Configuration Manager 19.0.0); 2.9.0 verifies and allowlists Moxxaart-QuestScreenOptimization 1.0.x; 2.9.1 adds Maximozev-FieldTerminal 1.2.x.
- **v2.9.3 artifacts:** release DLL 242,688 bytes, SHA-256 `2BBDB2788AE7B998DF40377E376A59F3F780B0D84E8899832856673E99255F49`. Release ZIP size and SHA-256 are listed in the GitHub release notes and `docs/RESEARCH-NOTES.md`.
- **v2.9.2 artifacts:** release DLL 241,664 bytes, SHA-256 `AC5D78AC0A9A0CA3064E0CD9781D33B7821AC59BBB9DCB27539D62B1459C0417`. Release ZIP size and SHA-256 are listed in the GitHub release notes and `docs/RESEARCH-NOTES.md`. (The `2.5.0-dev` prerelease was the final build of the retired in-mod profiler; 2.9.2 ships release + diagnostic builds only.)

## Diagnostic build and profiling with SPT-Telemetry

Release builds contain **only the fixes**: no logging, no diagnostics, no Telemetry bridge and no file output.

- **Diagnostic build** (`-p:Diagnostic=true`, `2.9.3-diag`): logging/diagnostics only. It keeps TSB's `world:`/`corpse:`/`keep-alive:`/`defer:`/`prewarm:`/`compat:`/`hud:`/`hooks:` lines in `LogOutput.log`, adds `overall:`/`vtasks:`/`qprobe` frame timings (including Overall prewarm variants, kept-hidden close/show restore, quest objective/reward fill stages and Canvas/TMP rebuild probes), logs the loaded plugin list, every shared TSB target and sensitive neighbor method with resolved plugin and `known`/`UNKNOWN` classification, a conflict summary, owner-folded feature names and incremental auto-fallback lines, and exposes `[Diagnostic] SimulateUnknownPatch` (semicolon-separated `Type.Method` names, e.g. `ComplexStashPanel.Show;GridView.CanDrag`; accepts TSB targets and sensitive-class neighbor methods). TSB also logs the LootRadius kept-screen bridge activity (`lootradius: nearby panel closed on kept screen close` / `rebuilt on fast-show`) and pool reuse lines.
  - **Optional SPT-Telemetry bridge** (zero compile-time dependency, diagnostic build only): if SPT-Telemetry (`ODT-Telemetry` v3.0+) is installed, TSB registers a live `tushonka` snapshot (feature gates, compat state, kept UI, prewarm progress, quiet-gate baseline/threshold/pass/skip counters, deploy-window stage markers, deferral scope coverage counters, deferral queues, pool sizes; bundled into F10 captures as `snapshots/ext_tushonka.json`) and forwards its diagnostic log markers to Telemetry's QPC/frame-stamped `events.jsonl` (visible in `telem timeline` / `explain` / `REPORT.html`). Without Telemetry the bridge is a silent no-op; release builds contain none of it.
- **Frametime-spike profiling** uses **SPT-Telemetry v3.0.2** (install/uninstall as needed) instead of an in-mod profiler: reproduce the spike, press `F10`, then use `telem.exe explain latest --top 5`, `telem timeline latest --window <frames>`, `telem waits latest --tid main --frame <n>` (with WPR/PresentMon captures), `telem probe --file <preset.json>` for method-level timing/callers (TSB or EFT methods), `telem bench` for A/B sweeps (can toggle `General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs`), and `telem gpuprobe`/`alloc`/`snap harmony|memory|leaks|errors|hangs`. TSB no longer ships its own profiler or event-log writer; the `2.5.0-dev` prerelease was the last build of that retired profiler.

## Build from source

Requirements: .NET SDK 10 and SPT 5.0.1 at `C:\SPT` (override with `-p:SPTRoot=<path>`). Version is set once in `TushonkaStutterBegone/TushonkaStutterBegone.csproj` (`<VersionPrefix>`); the build generates `Plugin.PluginVersion` from it for release / `-diag`.

```powershell
# Release build (fixes only)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -o .\build-release
# Diagnostic build (log only)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Diagnostic=true -o .\build-diag
# Audit the release DLL (requires ilspycmd; fails on any profiler/diagnostic leak)
powershell -File .\tools\audit-release.ps1 -Dll .\build-release\TushonkaStutterBegone.dll -ExpectedVersion 2.9.3
# Pure-logic compatibility/fold-policy tests (no SPT files needed; also run by CI)
dotnet run --project .\tests\TsbLogicTests\TsbLogicTests.csproj -c Release
```

Deploy only `TushonkaStutterBegone.dll` (to `C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\`). The assembly embeds the source URL, license and version metadata.

## Repository layout

- `TushonkaStutterBegone/` - plugin source:
  - `ContainersPoolRuntime.cs` (shared state, feature gates, raid lifecycle/reset, errors, logging) and feature modules `ContainersPoolRuntime.Prewarm.cs`, `.Teardown.cs`, `.Panels.cs`, `.ScreenKeep.cs`, `.PrepareRepair.cs`, `.Containers.cs`, `.Corpse.cs`, `.EquipmentTab.cs`, `.Pools.cs`, `.Deferral.cs`, `.Tasks.cs` (raid Tasks tab keep-alive), `.TasksList.cs` (virtual quest list), `.QuestKeep.cs` (Story/Side sub-tab keep), `.QuestObjectivePool.cs`, `.QuestRewardPool.cs`, `.QuestLinkedPool.cs`, `.QuestPrewarm.cs` (Tasks pools/prewarm), `.Overall.cs` (Overall stats cache + hidden deploy warm + keep-hidden tab), `.OverallRows.cs` (staged stat rows) (partial class).
  - `FeatureModel.cs` (`TsbFeature` + pure `FoldPolicy`), `QuietFrameGate.cs` (pure framerate-agnostic quiet-frame gate), `CompatGuard.cs`, `CompatRegistry.cs`, `HookRegistry.cs` (declarative hook table), `UIFixesCompat.cs`, `QuestScreenOptimizationCompat.cs`, `FieldTerminalCompat.cs`, `DynamicMapsCompat.cs`, `HealthyInventoryCompat.cs`, `LiveGearPreviewCompat.cs`, `KeycardPouchCompat.cs`, `LootRadiusCompat.cs`, `HudKeepAlive.cs`, `Patches.cs`, `Plugin.cs`.
  - `TushonkaStutterBegone.csproj` - single `<VersionPrefix>` source and release/diagnostic build configuration.
  - Diagnostic-build-only (excluded from release builds): `TelemetryBridge.cs` (optional zero-dependency SPT-Telemetry bridge: `tushonka` snapshot + diagnostic-log event forwarding) and `DiagQuestProbes.cs` (Tasks/Overall/toggle/Canvas frame probes).
- `tests/TsbLogicTests/` - zero-dependency pure-logic tests for feature masks, `FoldPolicy` and `QuietFrameGate` (compiles `FeatureModel.cs` and `QuietFrameGate.cs` directly).
- `.github/workflows/ci.yml` - CI running the logic tests on push/PR (the mod build itself needs SPT interop DLLs and runs locally).
- `tools/audit-release.ps1` - release artifact audit (types, log calls, file output, config binds, version, diagnostic phrases, binary scan).
- `docs/RESEARCH-NOTES.md` - technical findings, native/IL2CPP notes, experiments, measurements and per-version validation records.
- `README.md`, `LICENSE`, `.gitignore`.

## Credits

- **CrowsAndMoonlight** - author; project direction, in-game testing, profiling runs and releases.
- **DeepSeek V4.1 Flash 1214** - AI coding assistant; fix implementation, profiling/analysis tooling, research notes and documentation.

## License

MIT License - see [`LICENSE`](LICENSE).

Source code: https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone
