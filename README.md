# Tushonka-Stutter-Begone

Client-side profiling and fix toolkit for frametime spikes in SPT 5.0.1 (Unity 6 / IL2CPP).

The framework is general: any framedrop/event hook can emit a tagged record with a 60-frame tail and per-frame Unity player-loop stage timings. The currently hooked targets are the in-raid inventory flows: opening (`InventoryScreen.Show`, `ItemsPanel.Show`) and closing (`InventoryScreenController.CloseAction`, `InventoryScreen.Close`). An always-on detector also logs large unexplained frames that happen outside hooked event windows.

## What v1.7.0 records

All records are JSON Lines in `C:\SPT\Tushonka-Stutter-Begone\events-<timestamp>.jsonl`. The writer runs on a background thread.

### `session_start`
Plugin version, hook registration statuses, QPC frequency, tail length, log path.

### `profile_status`
Written on frames 1, 2, 4, 8, 16 and 32 after the first `Update`. Reports:
- whether the Unity PlayerLoop stage timing installed (`playerLoopTiming`, `stageNames`);
- which optional Unity profiler counters are valid (`mainThread`, `renderThread`, `gcAlloc`, `drawCalls`);
- any PlayerLoop installation error.

Stage timing works by inserting lightweight marker delegates before and after each step of every top-level PlayerLoop phase. Each frame keeps the top 10 stages plus total time inside Unity's loop; `wallMs - stagesTotalMs` is time outside the timed loop.

### `inventory_event`
Emitted for each hooked top-level call and its 60-frame tail:
- `trigger`: `InventoryScreen.Show(controller)`, `InventoryScreen.Show(full)`, `InventoryScreen.Close`, `InventoryScreenController.CloseAction`, `ItemsPanel.Show`, `ItemsPanel.UpdateEquipment`;
- context: controller type, `lootItem` runtime type, tab, `inRaid`, `showAsGrid`;
- call durations (top-level and nested calls);
- per-frame `wallMs` (QPC delta between Update ticks), `dtMs` (`Time.unscaledDeltaTime`), `mainMs`, GC collection count, Mono used heap, optional render/GC-allocation/draw counters;
- per-frame `stagesTotalMs` and `stages` (top 10 PlayerLoop stages);
- `worstFrameMs`, `toWorstFrameMs`, `baselineFrameMs` (median of previous 30 wall frames), GC/heap at start/end, and any exception.

An inventory open produces two linked records: `InventoryScreen.Show(controller)` first, then `ItemsPanel.Show` a few ms later. `InventoryScreen.Show(full)` is nested inside the first; `ItemsPanel.UpdateEquipment` is nested inside the second. Closing produces `inventory_close` records.

### `frame_stutter`
Always-on detector for frames outside any active hooked event window. A record is emitted when:
- no hooked event window is active,
- cooldown is zero (60 frames after the previous recorded stutter),
- `wallMs >= 30 ms`, and
- `wallMs >= 50 ms` (absolute) or `wallMs >= 2.5 x` the previous 30-frame median.

It stores the same stage breakdown, baseline, previous frame time, GC count, heap and main-thread time. Sustained low FPS is intentionally suppressed by the ratio test and cooldown.

### `world_start`
Written when `GameWorld.OnGameStarted` runs: increments `worldSession` and resets per-session indices and the rolling baseline.

## Fixes (`SmoothInventoryOpen`)

All fixes are scoped to the in-raid player's inventory. Lobby, trader and hideout inventory screens are not modified. No generic IL2CPP methods (such as `BattleUIScreen<,>`) are patched; only concrete, non-generic methods are hooked.

### 1. ContainersPanel slot-view pool (`PrewarmSlotViews`)
`ContainersPanel.Show` instantiates a `SlotView` per container slot and its native per-slot setup is expensive; loot/corpse panels would otherwise `Object.Instantiate` (~6 ms per view).

- a shared pool keyed by equipment slot is fed by `ContainersPanel.InstantiateSlotView` reuse; views are closed and their Pockets layout spacing restored before reuse;
- non-player `ContainersPanel.Close` returns its views to the pool instead of letting the native close destroy them;
- after `GameWorld.OnGameStarted`, pooled slot views are pre-built one per frame (25 views) so the first open and early loot panels reuse them;
- after `ContainersPanel.Show`, the Pockets slot view's grids child is moved back before the `Dogtag Slot` child when EFT's `SearchableItemView` re-appended it last on a reused view (fixes the pocket cells being pushed 145 px right on re-opened corpses).

### 2. Player ContainersPanel keep-alive (raid only)
- first in-raid `ContainersPanel.Show` with the player's own `InventoryEquipment` is tracked; its views are never detached;
- on inventory close, `ContainersPanel.Close` is skipped (the panel stays active; the inventory/HUD roots are hidden off-canvas as a whole);
- on later opens (Tab, loot, corpse), `ContainersPanel.Show` is skipped: slot-view refs are refreshed and the panel is re-activated only if needed.

### 3. Player EquipmentTab keep-alive (raid only)
- first in-raid `EquipmentTab.Show` with the player's own `InventoryEquipment` is tracked;
- `EquipmentTab.Show` is skipped on later opens while the tab is alive/open (re-activated + refs refreshed); `EquipmentTab.Hide` and `UIElement.Close` are skipped for that tab while the inventory is closing or the Gear tab is still the active `ItemsPanel` tab (`ItemsPanel._currentTab`);
- switching away from Gear (Health etc.) does not close the tab: it is moved off-canvas (+100000 px) so its views stay built, and switching back restores its position; the native show/close hooks are skipped for the player's tab in both directions. Lobby screens reset all raid tracking (`!controller.InRaid`) and on world start.

### 4. Corpse `ComplexStashPanel` EquipmentTab clone keep-alive (raid only)
- EFT's `ComplexStashPanel.Show` clones the full Gear Panel Template (`Object.Instantiate`, ~10-12 ms) on every corpse open and `Close` destroys the clone (`DestroyImmediate`) and nulls `_equipmentPanel`;
- `ComplexStashPanel.Close` is replaced with the vanilla teardown minus `DestroyImmediate` and the field reset, so the clone stays referenced and is hidden with the panel root;
- the next `ComplexStashPanel.Show` reuses that clone with the same logic as vanilla (owner name header, `_containersPanel.Show`, `_complexPanel.SetActive(true)`, clone as first sibling, `EquipmentTab.Show`, `RegisterView`, `UI.AddDisposable(UnregisterView)`, localized "LOOT" label) and skips `Instantiate`;
- the clone is prewarmed once on an idle frame (20+ frames after the first inventory open, only while the inventory is hidden) using the tracked `ItemsPanel._complexStashPanel` reference, so the first corpse of a raid also skips the Instantiate. At prewarm time the one-time first-use costs of the fast-show path are warmed too (TMP `set_text` init on the panel texts, `GetOwner`/`ContainerName` dispatch, `LocalizedValue("LOOT")`, `CompositeDisposable.AddDisposable`);
- all corpse tracking is raid-only and resets on world start / lobby inventory screens.

### 5. Raid InventoryScreen keep-alive (plain Gear tab)
- on a plain Gear-tab close (no loot item, settled frame), `InventoryScreen.Close` and `ItemsPanel.Close` are skipped; the side effects `InventoryScreen.Close` would perform are replicated (`CameraManager.Blur(false, 0.5)`, `StopProcesses`, `SetNextProcessLocked(true)`, fade coroutine stop, `CanvasGroup.alpha = 1` only if a fade was mid-flight);
- the screen is hidden by moving its root `RectTransform` off-canvas (+100000 px): no `CanvasGroup` writes, no `SetActive`, no `Selectable` notifications;
- on the next plain open, `InventoryScreen.Show(full)` is skipped: controller/data refs are refreshed, the root is moved back, blur re-enabled and the backpack open sound played; no fade;
- any other open (loot/corpse) flushes the kept screen first (stops coroutines, closes `ItemsPanel`, disposes screen subscriptions, deactivates and clears data fields, keeping `ScreenController` so the in-flight `Show(full)` can read it) and runs the normal path.

### 6. Raid HUD keep-alive (`EftBattleUIScreen`)
- EFT hides the HUD when the inventory opens (`UIScreen.HideGameObject` -> `SetActive(false)`, ~0.8-0.9 ms) and re-shows it when the inventory closes (`UIScreen.ShowGameObject(false)` -> `SetActive(true)` + soft show, ~1.3-1.5 ms), and each `SetActive` also forces a next-frame canvas rebuild;
- `UIScreen.HideGameObject` is replaced for the live raid HUD root by an off-canvas move and `UIScreen.ShowGameObject` by a position restore (no `SetActive`, no fade, `CanvasGroup` values are left untouched unless a value is actually wrong);
- only active while a raid `GameWorld` is alive and the tracked `EftBattleUIScreen` instance is the one being shown/hidden; the rest of EFT's HUD close/show logic (panel teardown and panel re-show) still runs unchanged.

Set `SmoothInventoryOpen = false` (and restart) for an exact unmodified A/B baseline. `PrewarmSlotViews = false` keeps pooling after the first open but disables per-frame pre-building.

## Current state (v1.7.0)

With the fixes enabled in a normal raid (measured with the diag builds, single runs so treat as indicative):
- steady-state Gear Tab open/close: ~8.4-9.9 ms wall vs ~6.7 ms baseline (hooks themselves cost 0.01-0.15 ms; remaining overhead is EFT's HUD `QuickAccessPanel` hide/show ~1.5 ms per cycle and the HUD panel teardown/re-show inside `BattleUIScreen<,>.Close/Show`);
- Gear <-> Health tab switch: ~14.5-16 ms (dominated by EFT's `ItemsPanel.Show`/`Close`: root `SetActive(false/true)` ~2+3-4 ms and the resulting canvas rebuild ~7-8 ms inside `ScrollRect.LateUpdate -> Canvas.ForceUpdateCanvases`, which is intrinsic to EFT's panel toggle);
- loot container open: ~17.5-24 ms (same canvas rebuild + `SimpleStashPanel.Show` + delayed grid frames), close ~12-14 ms;
- first corpse open: worst frame ~27.5 ms (was ~38-45 ms), second/subsequent corpse opens ~21-39 ms depending on how many items the corpse carries (`ContainersPanel.Show` 5-15 ms + `EquipmentTab.Show` 2-5 ms + canvas), corpse close ~15-18 ms;
- the first inventory open in a raid still runs the native `InventoryScreen.Show(full)` + `ItemsPanel.Show` + first player `ContainersPanel.Show` (one-time slot-view Show ~23 ms), unchanged from vanilla.

Set `SmoothInventoryOpen = false` (and restart) for an exact unmodified A/B baseline. `PrewarmSlotViews = false` disables the per-frame slot-view pre-building and the corpse-tab prewarm; pooling still starts after the first open.
- `TushonkaStutterBegone/HudKeepAlive.cs` - raid HUD keep-alive via off-canvas move and position restore.
- `TushonkaStutterBegone/ProfilerRuntime.cs` - event state, always-on stutter detector, PlayerLoop stage timing, frame sampling.
- `TushonkaStutterBegone/Models.cs` - event/JSON records.
- `TushonkaStutterBegone/EventLogWriter.cs` - background JSONL writer.
- `analysis/summarize_events.py`, `analysis/detail_events.py` - log readers.

## Build and deploy

A portable .NET 10 SDK is kept at `C:\Users\EasyPete\AppData\Local\Temp\opencode\dotnet-sdk10`.

```powershell
cd D:\DEV\SPT\Tushonka-Stutter-Begone
& 'C:\Users\EasyPete\AppData\Local\Temp\opencode\dotnet-sdk10\dotnet.exe' build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -o .\build --nologo
New-Item -ItemType Directory -Force C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone | Out-Null
Copy-Item .\build\TushonkaStutterBegone.dll C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\TushonkaStutterBegone.dll -Force
```

Deploy only `TushonkaStutterBegone.dll`. The build's `.deps.json` is not needed.

The project resolves BepInEx/IL2CPP interop assemblies from `SPTRoot` (default `C:\SPT`); pass `-p:SPTRoot=<path>` to `dotnet build` if your SPT install lives elsewhere.

## Clean capture run

1. Active plugins should be SPT internals (`sptushonka`) plus `Tushonka-Stutter-Begone` only.
2. Launch SPT normally. In `BepInEx\LogOutput.log`, check for `Tushonka-Stutter-Begone 1.7.0 loaded` and all `hook ... -> ok` lines.
3. In `events-*.jsonl`, the first `profile_status` record should report `playerLoopTiming: true` and a non-empty `stageNames` list.
4. Run the test with no movement/looting between actions and about 4 seconds between cycles (Tab open/close, fixed container, lootable body/corpse as needed).
5. Share the newest `events-*.jsonl`; mention roughly when any unrelated large stutter happened (raid load, first seconds after spawn, combat, etc.) so it can be matched to `frame_stutter` records.
