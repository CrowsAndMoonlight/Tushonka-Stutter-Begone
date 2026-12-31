# Tushonka-Stutter-Begone

Client-side performance fixes for inventory, loot-container and corpse UI stutter in **SPT 5.0.1** (Unity 6 / IL2CPP).

The plugin removes repeated UI rebuilds from EFT's raid inventory flows (slot views, inventory panels, loot panels, quick-use bar, health panels, grid layouts) by pooling, reusing and keeping built UI alive across opens, closes and tab switches, and by deferring heavy item-view creation to quiet frames. It does **not** change items, inventory logic, game balance, networking or profile data; every hook is scoped to the in-raid inventory UI.

| | |
|---|---|
| Version | 1.9.2 |
| Plugin GUID | `com.crowsandmoonlight.tushonkastutterbegone` |
| License | MIT |
| Source code | https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone |
| Author | CrowsAndMoonlight |
| Contributors | CrowsAndMoonlight, OpenCode (DeepSeek V4.1 Flash) |

## Requirements

- SPT 5.0.1 (Unity 6 / IL2CPP) with BepInEx 6 (IL2CPP) as shipped with SPT.
- Client-side plugin only. Lobby, trader and hideout inventory screens are intentionally not modified.

## Installation

1. Copy `TushonkaStutterBegone.dll` into `C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\`.
2. Launch the game once. BepInEx creates the config at `C:\SPT\BepInEx\config\com.crowsandmoonlight.tushonkastutterbegone.cfg`.
3. No other files are required at runtime.

## Configuration

Open `BepInEx\config\com.crowsandmoonlight.tushonkastutterbegone.cfg` (or BepInEx Configuration Manager). All changes require restarting the game.

| Section | Key | Default | Description |
|---|---|---|---|
| `General` | `Enabled` | `true` | Master switch. `false` disables the mod's fixes (useful for troubleshooting or A/B comparison). |
| `General` | `Prewarm` | `true` | Runs deploy/idle-frame prewarm work after a raid starts: pooled slot views, all rig/backpack grid layouts, the raid `InventoryScreen` / player Gear panels and quest warning (off-canvas prebuild during deploy), and first-close warm-ups. Disable to skip prewarm work (fixes still run, first open/close do more work). |
| `General` | `DeferredBudgetMs` | `1.0` | Milliseconds of deferred item-view/slot-icon creation allowed per quiet frame for raid inventory, loot-container and corpse opens. Clamped to `0.2-5.0`. Lower = work spread over more frames (smoother, slower fill-in); higher = faster fill-in. |
| `Profiling` | `Enabled` | `true` | **Profiling build only** (not present in release builds). Enables the JSONL event profiler and diagnostic timers. Set `false` to run the profiling build with the same code paths as release and no profiling overhead. |

## What is optimised

All fixes are active in the release build and scoped to the player's in-raid `InventoryScreen` / `ItemsPanel` / HUD. Tracking resets on world start, lobby screens and raid changes.

1. **Slot-view pool + Pockets layout fix**
   - `ContainersPanel.InstantiateSlotView` reuses pooled `SlotView`s keyed by equipment slot instead of `Object.Instantiate` (~6 ms per view). Views are closed and their Pockets layout spacing restored before reuse.
   - Non-player `ContainersPanel.Close` returns its views to the pool.
   - On reused Pockets slot views, EFT's `SearchableItemView` re-appends the grids child after `Dogtag Slot`; the grids child is moved back before it so the pocket cells are not pushed 145 px right.

2. **Player `ContainersPanel` keep-alive + first-build deferral**
   - First raid `ContainersPanel.Show` with the player's `InventoryEquipment` becomes tracked; later opens skip the rebuild and only refresh refs (panel re-activated if needed). `ContainersPanel.Close` is skipped for the player panel so it stays built.
   - On the first player-panel build, every grid item view is deferred to quiet frames (`_deferAllGridViewsOnce`), moving the cold first `GridItemView` and item creation out of the open frame.

3. **Player `EquipmentTab` keep-alive**
   - The player's gear tab is kept alive across inventory closes and tab switches (`Show`/`Hide`/`Close` replaced by ref refresh and off-canvas moves) instead of being destroyed and rebuilt.

4. **`ItemsPanel` keep-active + visibility**
   - The raid `ItemsPanel` root is no longer deactivated on close: its `UI.Dispose()` runs as vanilla, while a scoped `GameObject.get_activeSelf` override presents it as inactive only for the synchronous guard at the start of `ItemsPanel.Show`, so the full vanilla Show body runs without `SetActive(false/true)` and the associated OnDisable/OnEnable canvas re-dirty.
   - When another top-level tab (Overall, Skills, Tasks, Achievements, etc.) is shown, the kept `ItemsPanel` is moved off-canvas instead of drawing over/under that screen; its position is restored before the next `ItemsPanel.Show`.

5. **Loot panel kept across Gear <-> Health tab switch**
   - Health is a view of the same `ItemsPanel`; switching Gear <-> Health normally closes and re-shows the whole panel, rebuilding the open corpse/container loot panel. During that switch the loot panel's `Close`/`UnConfigure` and its re-`Show` are skipped so the corpse/container loot panel stays displayed and untouched. (Also fixes the duplicate-rig duplication that would otherwise come from unclosed reused container views.)

6. **Corpse `ComplexStashPanel` keep-alive, staged prewarm and held corpse UI**
   - The corpse loot panel normally instantiates a full copy of the Gear Panel Template on every corpse (`Object.Instantiate`, ~10-12 ms) and destroys it on close. Its EquipmentTab clone is prewarmed in small steps during deploy (after the slot/layout prewarms), kept across corpses, and reused with the vanilla setup skipped where safe.
   - The corpse ContainersPanel and Complex Loot Panel stay active (Complex Loot Panel moved off-canvas between corpses) so later corpse opens avoid the big `SetActive` calls.
   - On close the whole corpse loot UI is held built off-canvas (only `ComplexStashPanel.UI` is disposed to unregister the loot context); reopening the same corpse reuses it instantly. Any other inventory/loot/corpse open tears the held UI down first; item views detached during that urgent teardown are parked and `ItemView.Kill`ed on quiet frames.

7. **Raid `InventoryScreen` keep-alive (plain Gear open/close)**
   - Plain Gear closes skip `InventoryScreen.Close`/`ItemsPanel.Close` and hide the screen root off-canvas, replicating the needed side effects (camera blur, process stop, next-process lock, fade coroutine stop, alpha fix only if mid-fade).
   - The next plain Gear open skips `InventoryScreen.Show(full)` and restores the kept screen (refs refreshed, blur/sound replayed, and `PlayerInventoryController.SetNextProcessLocked(false)` mirrored from `Show(full)` so magazine load/unload operations work after a kept close). Loot/corpse opens flush the kept screen first and then run the normal path.

8. **Raid HUD keep-alive (`EftBattleUIScreen`)**
   - The HUD root is hidden/restored by off-canvas move instead of `UIScreen.HideGameObject`/`ShowGameObject` (`SetActive` + fade), only while a raid world is alive and the tracked HUD instance is used.
   - The HUD's `QuickAccessPanel` is **not** intercepted: vanilla `Hide` / `AnimatedHide` / `Show` always run, because its `Show` performs `ShowGameObject` + bound-view/selector setup needed for the bar to stay visible after closing the inventory.

9. **ItemsPanel Quick Use bar keep-alive**
   - The ItemsPanel Quick Use bar (inside the inventory screen) is kept shown and subscribed across inventory/tab close-show cycles (`Hide` skipped during the fake ItemsPanel close, `UIInputNode.Close` and `Show(4)` rebuild skipped, selection still refreshed).
   - The Keep-alive is also armed for the prebuilt first open so the first open's `Hide` / `Show(4)` are skipped too.

10. **Health panels keep-alive**
    - `HealthParametersPanel` and `InventoryScreenHealthPanel` are hidden off-canvas instead of closed and restored with `Show` skipped when returning to the Health view, keeping their subscriptions alive.

11. **`ContainedGridsView` + GridView-clone pooling and full layout prewarm**
    - `SearchableItemView.Show` normally destroys its old grid layout (`UIElement.Close` + `Object.Destroy`) and `ContainedGridsView.CreateGrids` calls `Object.Instantiate` on the layout prefab. The cleanup is intercepted: child grid/slot views are closed and the layout is parked in a pool keyed by layout template; `CreateGrids` reuses a pooled layout for the same layout name. Non-templated `GeneratedGridsView` grids (`<Show>b__1_0` clone) reuse pooled `GridView` clones per template.
    - Deploy prewarm builds pooled slot views, the player's own grid layouts, and **every** runtime rig/backpack layout template (77 at runtime, from `ItemFactory.ItemTemplates` via `VestTemplate.RigLayoutName` / `BackpackTemplate.GridLayoutName`) one per quiet frame within a 12 ms budget, so corpse/container opens rarely pay a cold `CreateGrids` (~2-10 ms).

12. **Always-on deferred item-view creation (smooth loot/corpse/player opens)**
    - During corpse rebuilds, `SimpleStashPanel` container loot, the player `ContainersPanel` / `EquipmentTab` open and the first-open prebuild, `GridView.CreateItemView` calls beyond a small per-open in-frame budget (4 views by default; 0 for the first player ContainersPanel build) are queued and created on following quiet frames instead of inside the open frame. `SlotView.CreateItemView` icons (plain `SlotView` + `SearchableSlotView`, re-applying search overlay state after deferred creation) are always deferred.
    - Deferred work only runs on frames with < 12 ms frame time and is capped to `General\DeferredBudgetMs` per frame (default 1.0 ms; 0.2-5.0). Parked item-view kills (from urgent held-corpse teardown) drain in the same budget, suppressed on request/open frames; a quiet pre-open frame is used to return parked item views to EFT's pool before the next open.

13. **First inventory open prewarm / prebuild during deploy**
    - The raid `InventoryScreen` is activated off-canvas during deploy and kept active off-canvas until the first open, so the first open does not pay `SetActive[InventoryScreen, True]` (~4.4 ms) or canvas warm-up.
    - After slot/layout/corpse prewarms finish, on a quiet deploy frame the mod activates the `ItemsPanel` root off-canvas and runs the raid `ItemsPanel.UpdateEquipment` there: `EquipmentTab.Show`, `HealthParametersPanel.Show` and `ContainersPanel.Show` are built ahead of time. On the real first open the existing keep-alive hooks skip those Shows while writing the real equipment context, controller, skills and insurance onto the slot views.
    - `MainQuestUnreadWarning.Show` (first call ~8 ms: quest/note/read-data enumeration + handlers) is prebuilt off-canvas on a later quiet deploy frame and kept alive; its `Show`/`Close` are skipped on the tracked raid screen.
    - The screen `CanvasGroup` is resolved while warming the screen, and `CameraManager.Blur(false)` + `SetNextProcessLocked(false)` are warmed during prebuild to remove cold first-close costs.
    - Prebuild has fallbacks: it is skipped if the screen/refs aren't ready or an open arrives first; if `UpdateEquipment` faults or is interrupted by an open, the normal first-open path (defer-all + keep-alive deferral) runs and synthetic refs never overwrite the real ones.

14. **Rare loot-grid `GridView.PrepareItems` recovery**
    - EFT can rarely throw `InvalidOperationException: Collection was modified` inside `GridView.PrepareItems` when a searchable container's search completes (the vanilla loop aborts after the first item view, leaving later items missing until the container is reopened). TSB attaches a finalizer to `GridView.PrepareItems`: on tracked raid loot grids it suppresses that exception and queues the missing item views (items present in the grid's collection but absent from `GridView.ItemViews`) through the normal deferred-creation path, so they appear on the next quiet frames without reopening. Other exceptions and non-loot grids are rethrown untouched.

15. **Raid-scope / world-transition cleanup (v1.9.1)**
    - All keep-alive state is raid-world scoped. When the player leaves raid scope (extract/death to hideout or menu, or entering the next raid), TSB restores every root it moved off-canvas and returns kept UI to EFT's vanilla closed state before the persistent CommonUI screens are reused: the HUD root is moved back and deactivated (mirroring the skipped `HideGameObject`), the kept raid `InventoryScreen` is stopped/disposed/field-cleared and deactivated, and `ItemsPanel` / player `EquipmentTab` / `ContainersPanel` / health panels / quick-use bar / container loot panel are closed with EFT's vanilla Close paths (their pooled slot views are returned to the share pool closed). This fixes missing HUD/interact-menu elements in hideout or a second raid, duplicated/stale inventory screens, and stale/empty player panels on the next raid.
    - Held/prewarmed corpse loot UI is fully torn down at world exit: the corpse `ContainersPanel` views are returned to the pool closed, vanilla `ComplexStashPanel.Close` + `UnConfigure` run (hiding the complex panel, hiding + destroying the TSB-kept `EquipmentTab` clone, closing containers, disposing UI, deactivating the root), and `DestroyStaleCorpseTabs` sweeps any orphan `EquipmentTab` clones under `_lootPanel` (also run on every corpse show/fast-show). This fixes the "corpse inventory from a previous raid is still open / both bodies lootable / new corpse backpack inaccessible" report.
    - Cleanup triggers are patch-free (TSB does **not** add another Harmony patch to `GameWorld.Dispose`, which LiveGearPreview also patches): a per-frame world-liveness watchdog (`ModRuntime.Update` → `HudKeepAliveRuntime.Tick` / `ContainersPoolRuntime.Tick`), full cleanup + reset in the existing `GameWorld.OnGameStarted` postfix, and a fallback when any non-raid (lobby/hideout) `InventoryScreen.Show` arrives while raid state is still tracked. While cleanup runs (and until the next world starts) every TSB keep/defer hook bails so the vanilla closes run unimpeded.

16. **Hideout / shooting-range HUD is never kept off-canvas (v1.9.2)**
    - The persistent `EftBattleUIScreen` is driven by `RaidBattleUIScreenController` in raids and by `HideoutBattleUIScreenController` in the hideout (including its shooting range, where the raid-like HUD panels are toggled via `OnShootingRangeStatus` → `UpdatePanelsVisibility`). Previously, right after a raid the old raid world was already dead on the first hideout HUD show while TSB's HUD keep-alive had hidden the root off-canvas on the last raid hide; TSB's HUD show hook returned early on the dead world without restoring the position, so the first shooting-range entry (and the rest of that hideout visit) used an off-canvas HUD until a later hide/show cycle.
    - The HUD keep-alive now only engages when the battle screen's controller is actually a `RaidBattleUIScreenController` (a compile-time type check on `BattleUIScreen._controller`) and the tracked raid world is alive. On any other/unknown controller, TSB runs the full raid-scope reset (restores/deactivates the HUD root, vanilla-closes leftover kept raid UI/corpse UI, clears state, disarms the HUD keep-alive) and lets vanilla `HideGameObject`/`ShowGameObject` run. `ContainersPoolRuntime.OnNonRaidHudScreen` handles this from both HUD show and hide hooks.

### Safety

- Only concrete, non-generic IL2CPP methods are hooked; no generic methods and no async `MoveNext` methods are patched.
- The `GridView.PrepareItems` recovery finalizer only suppresses `InvalidOperationException` on tracked raid loot grids after queueing the missing item views through the deferred path; all other exceptions and non-loot grids propagate unchanged.
- Every hook is optional at runtime: if a target method is missing or a hook fails to apply, that optimisation stays off and the vanilla path runs (e.g. the `ItemsPanel` keep-active path requires the `get_activeSelf` hook; the grid pool requires both `ContainedGridsView.CreateGrids` and cleanup hooks; deferral requires the GridView/SlotView hooks).
- Off-canvas moves only change `RectTransform.localPosition` of UI roots; `CanvasGroup` values are written only when a value is actually wrong (e.g. a mid-flight fade could leave alpha < 1), never on active hierarchies otherwise.
- Deploy prebuild runs only on the inactive-but-off-canvas raid `InventoryScreen` after raid world start; it is reset on world start/lobby/raid transitions, never runs on lobby/trader/hideout inventory screens, and any failure falls back to the normal first-open path.
- Raid-scope cleanup (`_worldEnding` guard) makes every keep/defer hook return the vanilla result while TSB closes the tracked UI with EFT's own Close methods, then clears all tracking fields, queues and pools; the HUD root is only restored/deactivated if TSB had moved it off-canvas. Cleanup is idempotent across the watchdog, non-raid-screen and world-start triggers.
- The prebuild equipment context is an `EmptyItemContext(EItemViewType.Inventory)` child for the player's equipment; the game's real raid controller context is also `EmptyItemContext` with viewType 3 (`Inventory`), verified in profiling logs.
- No files are written and no logging except the single `loaded` line in BepInEx's log (release build). No item, profile, quest, health or network state is modified.

### Compatibility notes

- **DynamicMaps 1.4.x** (tested with 1.4.1): DynamicMaps' `MapPeekComponent.Update` checks `InventoryScreen.gameObject.activeInHierarchy` to hide its minimap/peek overlay while the inventory is open. Because TSB keeps the raid `InventoryScreen` root active off-canvas while the inventory is logically closed (deploy prewarm and kept closes), TSB applies a small Harmony transpiler shim to `MapPeekComponent.Update` on raid start. The shim reports only TSB's off-canvas kept screen as inactive; every other object returns the real `activeInHierarchy` value. The minimap, peek overlay and Map tab work normally and TSB keeps its full screen keep-alive. For unknown DynamicMaps versions, or if the expected call site is not found, TSB falls back to not keeping the screen root active off-canvas (and skips the screen/panel prebuild) so DynamicMaps still behaves correctly.
- **Known issue - DynamicMaps minimap stutters on inventory close:** with DynamicMaps' minimap enabled, closing the inventory produces a frame-time spike on the frame after close (observed ~15-27 ms total, delta ~+8-19 ms depending on map/conditions; ~9-10 ms / delta ~+2.5-3 ms with the minimap hidden). The cost is DynamicMaps re-showing/rebuilding the minimap (`RequestMode(Mini)`: map-def reload, reparent/activation, map-view/canvas rebuild) once the inventory is reported closed, not TSB's close logic (~0.8-1.4 ms). A clean fix would require patching DynamicMaps' display teardown/re-show; out of scope for 1.9.0.
- **HealthyInventory 2.1.x** (tested with 2.1.1): HealthyInventory borrows the player's `InventoryScreenHealthPanel` into its combined right-hand health column on the raid Gear tab and reparents it. When HealthyInventory is loaded, TSB therefore leaves that panel's `Show`/`Close` completely vanilla (no health-panel off-canvas keep-alive). TSB keeps a closed corpse's `ComplexStashPanel` root active off-canvas for instant same-corpse reopen, but HealthyInventory's `HealthColumn.Refresh` checks `activeSelf` on the loot panels to decide whether loot is covering its column; TSB transpiles those checks so only TSB's held off-canvas corpse root is reported inactive (every other object returns its real value). TSB's kept inventory close also skips `InventoryScreen.Close` while HealthyInventory's own close postfix still runs and would dismantle the combined column before TSB's fast-show open (which skips `UpdateEquipment`); TSB guards HealthyInventory's `HealthColumn.End` and `InPlaceHealth.Untrack` so that cleanup is skipped once on each TSB kept close and the column stays alive across close/reopen. Real closes, loot opens, tab switches and world teardown still run HealthyInventory's normal cleanup/combine.
  - HealthyInventory's Health tab keeps its intended vanilla Health layout (the right column is Gear-tab only); switching back to Gear re-combines. If HealthyInventory's side-by-side column setting is off (health-key in-place mode), TSB disables its kept-close/fast-show path so vanilla `Show`/`UpdateEquipment` re-combines naturally. If an unsupported HealthyInventory version is loaded or a shim hook cannot be applied, TSB falls back to deactivating the held corpse root and disabling kept-close/fast-show so HealthyInventory's own checks and vanilla open path run.
  - Observed with HealthyInventory: its first combined Gear open includes HealthyInventory's own one-time column build (`TabGroup.SelectTabInternal` ~23.5 ms), which is separate from TSB's prebuild; later combined opens are ~1-2 ms.
- **LiveGearPreview 1.5.x** (tested with 1.5.0 SPT 5.0 build, GUID `com.mio.spt.livegearpreview`): LiveGearPreview hooks `EquipmentTab.Show`/`Hide` and `InventoryScreen.Close` to run its interactive 3D character preview on the Gear tab. TSB applies two small compatibility shims:
  - **Deploy prebuild:** TSB's off-canvas player prebuild calls `EquipmentTab.Show` before the raid screen has its `ScreenController`, so LiveGearPreview's own postfix would compute `inRaid=false` and build a menu-mode preview. TSB prefixes LiveGearPreview's large `GearModelController.ShowForGear` and forces `inRaid=true` during TSB's prebuild (scav transfer unaffected), so the prebuilt preview is raid-mode and cached for the first real open.
  - **Fast-show open:** LiveGearPreview suspends/hides its preview and turns off its preview camera in its `InventoryScreen.Close` postfix, which still runs on TSB's kept close (good for closed-inventory cost). TSB's fast-show open skips `Show(full)`/`EquipmentTab.Show`, so LiveGearPreview would never be asked to show it again; TSB calls `Plugin.ShowGearModel(panel, tab, inRaid: true, isScavScreen: false)` after a fast-show re-activation, mirroring LiveGearPreview's own postfix. Normal opens, Gear ↔ Health tab switches and loot/corpse panels keep LiveGearPreview's vanilla hooks. If an unknown LiveGearPreview version is loaded or its methods cannot be resolved/patched, TSB falls back to disabling kept-close/fast-show and the off-canvas player prebuild so LiveGearPreview sees vanilla `Show`/`Close`.
  - **Known issue - LiveGearPreview preview bring-up makes the first inventory open stutter more:** with LiveGearPreview installed, the first inventory open is perceived as a harder stutter than without it, while every subsequent reopen is smooth. Profiling shows the extra one-time cost is LiveGearPreview's live 3D preview/model/weapon bring-up rather than TSB's keep/fast-show path: the deploy prebuild frame grows to ~83-85 ms (delta ~+74-76 ms vs ~9 ms baseline; `ItemsPanel.UpdateEquipment` sync ~46-48 ms including LiveGearPreview's first `ShowForGear` preview creation) compared with ~46 ms without LiveGearPreview, and LiveGearPreview's async model/weapon load produces two ~47-51 ms GPU/presentation stalls in the seconds before the first open (`FinishFrameRendering`/unattributed main-thread work, low TSB hook activity). The first-open event window itself (~34 ms, delta +25 ms) is comparable to HealthyInventory alone (~37.6 ms, delta +30 ms) and is dominated by the one-time combined health-column build (`TabGroup.SelectTabInternal` ~21 ms) plus EFT's async continuation frame (`ScriptRunDelayedTasks` ~24 ms). Later fast reopens are 11.3-12.6 ms (delta ~+4.0-5.3 ms, including ~1.1 ms preview container re-activation) and closes 10.1-16.3 ms (delta ~+1.9-7.1 ms). A clean fix would need LiveGearPreview-side staged/deferred preview loading or first-render warm-up; out of scope for 1.9.0.

## Measured results

Indicative worst-frame numbers from development builds on SPT 5.0.1 (single runs; hardware/scene/system load vary; baseline frame time ~6.5-8 ms in the test raids). Deltas are worst frame minus that event's baseline; `DeferredBudgetMs` was 0.5 in most 1.9.0 dev tests.

| Scenario | v1.7.0 / earlier dev | v1.8.0 | v1.9.0 dev |
|---|---|---|---|
| Plain Gear open / close | ~9.6-11.2 / 9.6-12.5 ms | ~8.5-10 / ~9-11 ms | follow-up ~8-11 ms; **first open ~22-24 ms (delta ~+15-17 ms)**, **first close ~15-16 ms (delta ~+8 ms)**; later closes ~8-10 ms (delta ~+1-3) |
| Gear <-> Health tab switch | 14.8-18.7 ms | 8.2-9.5 ms typical | unchanged (~8-11 ms typical) |
| Gear <-> Health with corpse open | 18.9-26.5 ms | 10.4-10.8 ms | unchanged (~10-11 ms) |
| Gear <-> Health with container open | - | 10.1-10.6 ms | unchanged (~10-11 ms) |
| Loot container open | 19.3-24.9 ms | 10.6-13.7 ms (first ~11-14) | open-frame delta ~+2-4 ms typical; heavy 22-item crate +4.2 ms (4 in-frame + 18 deferred); first container of raid ~+7.8 ms (`SimpleStashPanel.Show` first-time setup); deferred fill on quiet frames |
| Loot container close | 12.8-14.0 ms | 10.5-12.5 ms | unchanged/smooth (first-close keep-alive warmups apply) |
| Corpse open | 31-45 ms | ~18-21 light, ~27-31 heavy | open-frame delta ~+1.5-5.5 ms typical (e.g. heavy 48-item corpse +3.8 ms: 4 in-frame + 37 deferred); deferred fill over ~0.3-0.5 s at 0.5 ms/frame on quiet frames |
| Corpse close | 14.2-18.7 ms | ~12-14 ms | smooth; held-corpse same-corpse reopen reuses UI instantly |
| First inventory open per raid | ~45-54 ms | ~34 ms | **~22-24 ms (delta ~+15-17 ms)**; follow-up frame ~12-14 ms (delta ~+5-7) |
| First inventory close after first open | ~17-19 ms | ~15-19 ms | **~15-16 ms (delta ~+8 ms)**; later closes delta ~+1-3 ms |

Remaining costs are mostly EFT-internal: rebuilding a corpse/loot grid's wrappers (`SearchableItemView.Show` / `GridView.Show` / slot `Show`), canvas rebuilds for visible content, the first-time screen-level `InventoryScreen.Show(full)` setup on first open (`TrySwitchTab` / `Tab.Deselect` / `SelectTabInternal` + HUD restore), first-close screen-manager/HUD-restore cold work, and `Diz.Jobs` main-thread continuations (~4.5-6.5 ms) that run only when a corpse contains item icons never seen before in the session (cached afterwards). Occasional single-frame spikes from GC, raid loading or system load are outside the mod's scope. Deploy has a one-time ~40-45 ms frame for the off-canvas player-panel prebuild plus an ~8 ms quiet-frame quest-warning prebuild (larger with HealthyInventory and/or LiveGearPreview; see compatibility notes).

Combined compatibility test (TSB + HealthyInventory 2.1.1 + LiveGearPreview 1.5.0, profiling build, single raid run): fast Gear reopens were ~11.3-12.6 ms (delta ~+4.0-5.3 ms), plain closes ~10.1-11.7 ms (delta ~+1.9-3.3 ms; first close 16.3 ms / +7.1 ms), and Gear ↔ Health ↔ Gear switches kept both the combined health column and the 3D preview with no mod errors. The deploy prebuild frame was ~85 ms (delta +76 ms, including LiveGearPreview's first `ShowForGear`) with two ~47-51 ms LiveGearPreview async preview-loading stalls before the first open, and the first open window was ~34 ms (delta +25 ms, including HealthyInventory's ~21 ms column build), matching the user's report of a harder first-open stutter and smooth subsequent reopens.

## Verification status

- Tested on SPT 5.0.1 in raid (player + scav): first inventory open/close, later opens/closes, corpse opens/closes, container loot opens, Gear/Health tab switches, held corpse reopen/teardown, Quick Use bars, tasks-tab unread warning and item drag/click interactions; all fix hooks applied, no mod errors.
- 1.9.0 dev profiling sessions verified: prebuild `equipment=True containers=True quick=True`, real first open context `EmptyItemContext viewType=3` matches prebuild `Inventory=3`, `MainQuestUnreadWarning.Show` skipped on open, first player `ContainersPanel`/`EquipmentTab` Shows skipped, deferred item/icon queues drained on quiet frames, no `SetActive[ItemsPanel]`/Canvas/ScrollRect spike on the first-open frame, first-close steps (CanvasGroup/Blur/SetNextProcessLocked/Coroutines) reduced to ~0.7 ms total, HUD Quick Use bar stays visible after close.
- Release build (1.9.0, final after post-Step-3 fixes) verified statically: clean build 0 warnings/errors, 100,352 bytes, SHA256 `F7497B5E9BC7E7458169ACD6B6209FA3D78F3892A9873DB2D34AEC86495FA158`; decompilation contains only `Plugin`, `ModRuntime`, `Patches`, `ContainersPoolRuntime`, `DynamicMapsCompat`, `HealthyInventoryCompat`, `LiveGearPreviewCompat`, `HudKeepAliveRuntime` (no `ProfilerRuntime`/`EventLogWriter`/`Models`/`Diag` types); all `LogNote`/`LogOnce`/`LogInfo`/`NoteError`/`NoteFirstOpenContext` helpers are `[Conditional("TSB_PROFILING")]` with zero call sites in release; no `events-`/`timing:`/`prebuild:`/`keep-alive`/`compat:`/`profile_status`/`jsonl`/`TSB_PROFILING`/`prepare-*` strings in decompiled text or binary; only functional Stopwatch budget timing remains; compat code holds only reflection names/Harmony ids for DynamicMaps/HealthyInventory/LiveGearPreview (no compile-time references); one release log call `Tushonka-Stutter-Begone 1.9.0 loaded.`; embedded metadata carries version `1.9.0` (1.9.0.0), repository/source URL and MIT license; config keys are `General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs` (no `Profiling` section).
- DynamicMaps 1.4.1 compatibility verified in raid (profiling build): shim applied to `MapPeekComponent.Update` (`2` `activeInHierarchy` calls), minimap/peek/Map tab and standard inventory, container and corpse flows worked, no mod or DynamicMaps errors. Known issue: with the minimap enabled, DynamicMaps' minimap re-show causes a frame-time spike on the frame after inventory close (`Update.ScriptRunBehaviourUpdate` 13.7-16.5 ms + `PlayerUpdateCanvases` 5.0-6.1 ms; worst ~24-27 ms / delta +17-19 ms in one raid, ~15-17 ms / delta +8-11 ms in another; close is ~9-10 ms with the minimap hidden).
- HealthyInventory 2.1.1 compatibility verified in raid (profiling build): log showed the `HealthColumn.Refresh` `activeSelf` shim (`3` calls), the cleanup guard on `HealthColumn.End` + `InPlaceHealth.Untrack`, the helper reporting TSB's held corpse root as inactive, and the cleanup-skip on kept close; user confirmed the right health column on every Gear open (plain close/reopen, after looting, after a Health-tab round trip), the vanilla Health tab, normal loot/container layout and no issues with performance, visuals or logic; no mod errors. Plain closes stayed in line with the table above (worst window ~9-16 ms, delta ~+2-8 ms); first combined open included HealthyInventory's own column build (`TabGroup.SelectTabInternal` 23.55 ms) on top of TSB's first open.
- LiveGearPreview 1.5.0 (SPT 5.0) compatibility verified in raid with HealthyInventory installed (profiling builds, three sessions): prebuild shim forced `inRaid=true` (`GearModelController.ShowForGear`), preview appeared on the first open with perimeter slots, dragging/moving items between slots worked and updated the preview, multiple close/reopen cycles kept the preview and right health column, and two Gear → Health → Gear round trips restored both the preview and the combined column; no TSB/HealthyInventory/LiveGearPreview errors. User reported no behavioral issues, but a harder first-open stutter with smooth subsequent reopens; profiling traced the extra one-time cost to LiveGearPreview's preview/model/weapon bring-up (see compatibility notes and `docs/RESEARCH-NOTES.md`).
- Magazine load/unload fix verified in profiling raid: after kept-close + fast-show and after Gear → Health → Gear, right-click Unload and loading loose ammo (drag/right-click) work with no `Next process is locked.` toast; log showed `PlayerInventoryController.SetNextProcessLocked(false) mirrored on fast-show`. Root cause/fix in `docs/RESEARCH-NOTES.md`.
- Container-search recovery verified across follow-up profiling raids: no `GridView.PrepareItems` exception recurred after adding the finalizer; a full-match run opened many containers (1-4 items each) with all 115 hooks `ok` (including `GridView.PrepareItems repair`), no mod errors and the user reported everything as expected. The rare EFT `Collection was modified` abort is documented in `docs/RESEARCH-NOTES.md`; the repair path stays dormant on the normal path.
- Final clean release build (100,352 bytes, SHA256 `F7497B5E9BC7E7458169ACD6B6209FA3D78F3892A9873DB2D34AEC86495FA158`) rebuilt and statically audited after the post-Step-3 fixes; deployed and verified in the final in-game smoke test with DynamicMaps + HealthyInventory + LiveGearPreview installed (user reported no issues; release log showed only `Tushonka-Stutter-Begone 1.9.0 loaded.`, no new `events-*.jsonl`, config has only the 3 `General` keys, DLL hash matched; only standard EFT exit noise). Release publishing proceeds after this validation.
- **v1.9.1 raid-transition / corpse-cleanup fixes** verified with the logging-only diagnostic build (`1.9.1-diag`, no profiler/Diag instrumentation hooks; diagnostics written to `LogOutput.log`):
  - All mods present (DynamicMaps 1.4.1 with server mod loading `/dynamicmaps/load` config, HealthyInventory 2.1.1, LiveGearPreview 1.5.0), 2 raids + hideout: both raid→hideout transitions logged `raid UI reset (non-raid-screen, hadState=True)` → `hud: raid HUD keep-alive state restored/deactivated (non-raid-screen)` → `corpse UI reset … (held=True, prewarmed=True)` → `raid InventoryScreen reset (kept=True, active=False)`, followed by HealthyInventory's normal lobby layout; 7 other-corpse teardowns, 5 held-corpse reuses, 5 search-in-progress vanilla closes, 1 Gear↔Health keep with corpse open, container loot, magazine/meds, DynamicMaps minimap/peek and LGP preview all clean; `ErrorLog.log` empty, no `err-`/failed hooks/stale clone/defer drops.
  - TSB only (DynamicMaps/HealthyInventory/LiveGearPreview client plugins removed), 3 raids + hideout: `compat: … not installed` for all three, 3 clean transitions each with HUD restore + corpse teardown + screen reset, 3 search-in-progress closes, 3 other-corpse teardowns, held reuse, Gear↔Health keep and the HealthyInventory-absent `InventoryScreenHealthPanel` off-canvas keep path; `ErrorLog.log` empty, no errors; user reported no issues.
  - Prewarm/pool across worlds: `pool=25` reused on later raid starts (0 new slot views after the first raid's 21–25 built).
- v1.9.1 clean release build (107,520 bytes, SHA256 `903C4DCBE39180BAB65A4A635E7C29E1A6E652B92ABA3F798CDA750BC5495882`) statically audited: 8 types only (`Plugin`, `ModRuntime`, `Patches`, `ContainersPoolRuntime`, `DynamicMapsCompat`, `HealthyInventoryCompat`, `LiveGearPreviewCompat`, `HudKeepAliveRuntime`); 39 `TryPatch` hooks + `GridView.PrepareItems` finalizer (no `GameWorld.Dispose` patch); one release log call (`Tushonka-Stutter-Begone 1.9.1 loaded.`); 3 config binds (`General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs`); no diagnostic strings (`world ending`, `raid UI reset`, `corpse UI reset`, `keep-alive:`, `defer:`, `events-`, `timing:`, `compat:` etc.) in decompiled text or raw binary string scan; logging helpers compile to empty `[Conditional("TSB_PROFILING")]`/`[Conditional("TSB_DIAG")]` no-ops; metadata 1.9.1 (1.9.1.0); compat plugins by reflection/string only.
- Final v1.9.1 release smoke test with all mods installed (DynamicMaps 1.4.1 + its server mod loading `/dynamicmaps/load` / `Loaded server config`, HealthyInventory 2.1.1, LiveGearPreview 1.5.0): user reported everything went well, no issues at all. `LogOutput.log` (3,029 lines) contained only `Loading [Tushonka-Stutter-Begone 1.9.1]`, the two standard IL2CPP inline/share-body warnings for `UIElement.Close` / `GameObject.get_activeSelf`, and `Tushonka-Stutter-Begone 1.9.1 loaded.` from TSB — no compat/keep-alive/defer diagnostic lines; `ErrorLog.log` was empty (0 bytes); no `events-*.jsonl` existed/was created; the config contained only the 3 `General` keys (`Enabled=true`, `Prewarm=true`, `DeferredBudgetMs=0.5`); the deployed DLL matched the audited artifact (107,520 bytes, SHA256 `903C4DCBE39180BAB65A4A635E7C29E1A6E652B92ABA3F798CDA750BC5495882`).
- **v1.9.2 hideout / shooting-range HUD fix** (reported on a maxed-hideout profile: after a raid, going directly into the hideout shooting range showed a wrong HUD on the first entry; walking out and back in fixed it; hideout itself and other flows were fine):
  - Reproduced with `1.9.2-diag` (logging-only diag build with a diagnostic `HideoutBattleUIScreenController.OnShootingRangeStatus` postfix and `hud:` state logs). At the first hideout HUD show after the raid (frame 16246) the persistent HUD root was still `moved=True localX=100000` from the raid's last keep-hide while `worldAlive=False ctrl=HideoutBattleUIScreenController`; the new controller guard logged `show: non-raid controller … -> raid-scope reset + vanilla show` → `non-raid battle HUD (non-raid-hud-show): resetting leftover raid scope` → `raid UI reset (non-raid-hud-show, hadState=True)` → `hud: raid HUD keep-alive state restored/deactivated (non-raid-hud-show)` → `corpse UI reset … (non-raid-hud-show)` → `raid InventoryScreen reset …`; `OnShootingRangeStatus(True/False)` toggled cleanly with TSB disarmed; the same clean reset happened after raid 2 (frame 30150), with normal `RaidBattleUIScreenController` HUD keep hide/show in both raids. `ErrorLog.log` 0 bytes, no errors/stale clones/defer drops; user confirmed the shooting-range HUD works on first entry.
  - v1.9.2 clean release build: **108,032 bytes**, SHA256 `E2090C92E951551EBEDC21C08AC97ED9F6A083C79328DA7417985CC05381D190`; statically audited: same 8 types, 39 `TryPatch` hooks + `GridView.PrepareItems` finalizer, no `GameWorld.Dispose` patch, diagnostic `OnShootingRangeStatus` hook and `LogState` body absent/empty in release, controller check is a compile-time type check (`is RaidBattleUIScreenController`), one log call (`Tushonka-Stutter-Begone 1.9.2 loaded.`), 3 config binds, metadata 1.9.2 (1.9.2.0), no diagnostic strings in decompiled text or binary scan.
  - Final v1.9.2 release smoke test with all mods installed (DynamicMaps 1.4.1 + server mod `/dynamicmaps/load` success + `Loaded server config`, HealthyInventory 2.1.1, LiveGearPreview 1.5.0; release DLL deployed, hash matched artifact): raid → hideout → shooting range directly + inventory/corpse flows, user reported no issues. `LogOutput.log` 2,285 lines, 254,699 bytes: TSB lines only `Loading [Tushonka-Stutter-Begone 1.9.2]`, the two standard Il2CppInterop inline/share-body warnings (`UIElement.Close`, `GameObject.get_activeSelf`), `Registered mono type … ModRuntime`, and `Tushonka-Stutter-Begone 1.9.2 loaded.`; no compat/keep-alive/defer/diag lines; `ErrorLog.log` 0 bytes; no `events-*.jsonl` directory/file; config 3 `General` keys (`DeferredBudgetMs=0.5`).
- Lobby stash/trader/hideout screens are intentionally not optimised; only the lobby `InventoryScreen.Show` path runs unmodified there.
- Not tested against other SPT/EFT versions. Hook targets are specific to SPT 5.0.1; on other versions missing hooks disable the corresponding fix.

## Profiling / development build

Release builds contain **only the fixes**: the profiler, diagnostic timers, event log writer, diagnostic hooks, debug logging and their references are excluded at compile time; all logging helpers are removed by the compiler (`[Conditional("TSB_PROFILING")]`) and profiling-only timing code is wrapped in `#if TSB_PROFILING`. The release DLL writes no files and emits only one `loaded` line to the BepInEx log.

For development, a profiling build is available by compiling with `-p:Profiling=true`:

```
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Profiling=true -o .\build-dev
```

- Version is `1.9.2-dev`.
- Adds `Profiling\Enabled` to the config; when `true` it enables the JSONL event profiler (frame stage timing, hooked inventory events, frame stutter records) written to `C:\SPT\Tushonka-Stutter-Begone\events-<timestamp>.jsonl`, plus diagnostic timers in the log (including first-open/close breakdowns). Set it to `false` to run the profiling build with profiling overhead off.
- A lighter logging-only diagnostic build is available with `-p:Diagnostic=true` (`1.9.2-diag`): it keeps only TSB's `world:` / `corpse:` / `keep-alive:` / `defer:` / `compat:` / `hud:` diagnostics in `LogOutput.log` (logging helpers are `[Conditional("TSB_PROFILING")]` / `[Conditional("TSB_DIAG")]`), while excluding `ProfilerRuntime`, `EventLogWriter`, `Models` and `Diag` (no event log, no profiling config key, no extra Diag instrumentation hooks). It is used for bug-report/validation runs where the full profiler's large hook footprint is unnecessary. Diagnostic builds also apply a dev-only logging postfix on `HideoutBattleUIScreenController.OnShootingRangeStatus`.
- Implementation details, native findings, failed experiments and close/first-open measurements are documented in [`docs/RESEARCH-NOTES.md`](docs/RESEARCH-NOTES.md). `analysis/summarize_events.py` and `analysis/detail_events.py` read the event logs.

## Build from source

Requirements: .NET SDK 10 and SPT 5.0.1 at `C:\SPT` (override with `-p:SPTRoot=<path>`).

```powershell
# Release build (fixes only, no profiling/debug)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -o .\build-release
# Diagnostic build (logging only to LogOutput.log; for validation / bug reports)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Diagnostic=true -o .\build-diag
# Profiling build (event profiler + Diag timers)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Profiling=true -o .\build-dev
# Deploy
Copy-Item .\build-release\TushonkaStutterBegone.dll 'C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\TushonkaStutterBegone.dll' -Force
```

Deploy only `TushonkaStutterBegone.dll`. The assembly embeds the source repository URL, license and version metadata.

## Repository layout

- `TushonkaStutterBegone/` - plugin source (`Plugin.cs`, `ContainersPoolRuntime.cs`, `HudKeepAlive.cs`, `Patches.cs`; development-only `Diag.cs`, `ProfilerRuntime.cs`, `Models.cs`, `EventLogWriter.cs`).
- `docs/RESEARCH-NOTES.md` - technical findings, native/IL2CPP notes, experiments and measurements.
- `analysis/` - small Python helpers for reading the development event logs.
- `README.md`, `LICENSE`, `.gitignore`.

## Contributors

- **CrowsAndMoonlight** - author; project direction, in-game testing, profiling runs and releases.
- **OpenCode (DeepSeek V4.1 Flash)** - AI coding assistant; fix implementation, profiling/analysis tooling, research notes and documentation.

## License and source

MIT License - see [`LICENSE`](LICENSE).

Source code: https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone
