# Tushonka-Stutter-Begone — Research Notes (dev documentation)

Working notes for the stutter investigation. Kept in the repo so findings/failed experiments are
not repeated. Numbers are from single runs (indicative, not statistically rigorous).

## Build modes

- **Release (fixes only):** `dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -o .\build-release`
  No logging, no diagnostics, no Telemetry bridge, no file output. Logging/diagnostic helpers compile to
  no-ops (`Conditional` on `TSB_DIAG`); only the single `loaded` LogInfo line and the bounded
  `compatibility fallback` LogWarning call in `CompatGuard` remain.
- **Diagnostic (log only):** `dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Diagnostic=true -o .\build-diag`
  Defines `TSB_DIAG`: TSB's `world:`/`corpse:`/`keep-alive:`/`defer:`/`prewarm:`/`compat:`/`hud:`
  diagnostics go to LogOutput.log, plus the diag Harmony report and `[Diagnostic] SimulateUnknownPatch`.
  `TelemetryBridge.cs` is compiled only in this mode: zero-dependency reflection bridge to
  SPT-Telemetry's `OdtTelemetry.TelemetryBus` (no-op when Telemetry is absent) registering a
  `tushonka` snapshot and forwarding LogNote/LogInfo/LogOnce markers to `events.jsonl`.
- **Frametime profiling:** handled by **SPT-Telemetry v3.0.2** (separate install; F10 rolling capture +
  `telem.exe explain/timeline/waits/probe/gpuprobe/alloc/bench`). TSB's own profiler/event-log writer
  (`ProfilerRuntime.cs`, `EventLogWriter.cs`, `Models.cs`, `Diag.cs`, `analysis/*.py`, the
  `-p:Profiling=true` build and `TSB_PROFILING` timers/hooks) was retired.
- **Version/config:** single source `<VersionPrefix>` in `TushonkaStutterBegone.csproj` (currently 2.9.3;
  the build generates `PluginVersion.g.cs` for `2.9.3` / `2.9.3-diag`). Plugin GUID
  `com.crowsandmoonlight.tushonkastutterbegone`; repository/source/license links embedded as
  `AssemblyMetadata` attributes. Release config keys: `General\Enabled`, `General\Prewarm`,
  `General\DeferredBudgetMs` (clamped 0.2-5.0, default 1.0), `Compatibility\AutoFallback`; the
  diagnostic build adds `[Diagnostic] SimulateUnknownPatch`.
- Other properties: `-p:SPTRoot=<path>` (default `C:\SPT`). Pure-logic tests: `tests/TsbLogicTests`;
  CI: `.github/workflows/ci.yml`.

## Where the time goes (v1.7.0 release measurements, baseline ≈ 6.8–7.6 ms)

| Action | Worst frame | Components |
|---|---|---|
| Plain Gear open | 9.6–11.2 ms | QuickAccessPanel.Hide 0.6, controller Show ~1.3 (incl. CameraManager.Blur + sound) |
| Plain Gear close | 9.6–12.5 ms | QuickAccessPanel.Show 0.9–1.1, BattleStancePanel.SetActive 0.3, keep-close work |
| Gear↔Health tab switch | 14.8–18.7 ms | `Items Panel.SetActive(false)` 1.9–2.5, `SetActive(true)` 3.1–4.9, Health panels 1.5–1.8, QuickAccess 1.5, next-frame `ScrollRect.EnsureLayoutHasRebuilt → Canvas.ForceUpdateCanvases` 6.4–9.2 |
| Loot container open | 19.3–24.9 ms | same ItemsPanel toggle + canvas rebuild; `SimpleStashPanel.Show` 1.0–4.8; delayed grid frames 2.0–6.7; delayed tasks 3.3–5.0 |
| Loot container close | 12.8–14.0 ms | `CloseAction` 3.1–4.5 (`SimpleStashPanel.Close` + `ItemsPanel.Close`: UI.Dispose + SetActive(false) 1.9–2.5), QuickAccess/HUD |
| First corpse open | ~27.5 ms (after warm-up; was ~45) | `ContainersPanel.Show` + `EquipmentTab.Show` + canvas 5.5–6.7 |
| Later corpse open | 21–39 ms (scales with items) | `ContainersPanel.Show` 5.4–14.8 + `EquipmentTab.Show` 2.0–8.0 + canvas 5–6.7 |
| Corpse close | 15.7–18.7 ms | `ComplexStashPanel.Close` ~3 (Complex Loot Panel SetActive(false) 1.2–1.8, EquipmentTab.Hide 0.9–1.3, ContainersPanel.Close, root), `Items Panel.SetActive(false)` 2–2.5, QuickAccess/HUD |
| First open per raid | ~44.8 ms | one-time: player `ContainersPanel.Show` ~23 (first `SlotView.Show` builds grids), first `EquipmentTab.Show` ~7, InventoryScreen SetActive 5.2, canvas 7.5 |

## Native / IL2CPP facts verified from the SPT 5.0.1 metadata + GameAssembly (dumps from Cpp2IL + Iced)

### ItemsPanel.Show guard (key for the keep-active fix)
- `EFT.UI.ItemsPanel.Show(...)` starts `EFT.UI.ItemsPanel+<Show>d__26::MoveNext` (RVA `0x165C0D0`).
- There is exactly **one** direct call to `GameObject.get_activeSelf` (RVA `0x5502800`) in MoveNext:
  `0x165C8B3`. If it returns true the state machine jumps to `0x165CD96` = normal `SetResult` and the
  whole Show body is skipped.
- If false: `SetActive(true)` → `_wasClosed (ItemsPanel @0x110) = 0` → `UI.AddDisposable(<Show>b__26_0)`
  (sets `_wasClosed = true` on dispose) → subscriptions → `await UpdateEquipment(...)` → loot panels /
  tab panel logic. `UpdateEquipment`'s state machine (`d__27`, RVA `0x165CF30`) never calls
  `get_activeSelf` (checked ISIL + scanned native calls).
- `UIElement.Close` = `UI.Dispose()` + `gameObject.SetActive(false)`; `ItemsPanel` has no own Close.
- `ItemsPanel.UI` holds the disposables for subpanels (`SimpleStashPanel`, `ComplexStashPanel`, ...);
  `UI.Dispose()` is what closes them on Close. So a "fake close" = `UI.Dispose()` only, leaving the root
  active.
- Tab switch path: `InventoryScreen.TrySwitchTab` → `Tab.Deselect` → `ItemsTabController.TryHide`
  (closes SimpleStashPanel if needed, then base `UIElementTabController.TryHide` → `IShowable.Close()`
  on ItemsPanel) → `TabGroup.SelectTabInternal` → controller Show → `ItemsPanel.Show`. Our existing
  `UIElement.Close` hook sees the ItemsPanel close on tab switches.
- Loot/corpse open from kept screen: `FlushKeptScreen` calls `ip.Close()`.
- Loot/corpse close: `InventoryScreen.Close` calls `_itemsPanel.Close()`.
- Consequence: keeping the root active + presenting `activeSelf=false` only during Show's guard lets
  the full vanilla Show body run with **no OnDisable/OnEnable**, avoiding SetActive(false/true) and the
  mass Graphic/Layout/TMP re-dirty → ScrollRect.OnEnable → ForceUpdateCanvases chain.
- `get_activeSelf` is a widely used engine getter; a Harmony prefix runs for every caller, so call
  frequency and wrapper overhead must be watched (Diag logs `get_activeSelf stats` every 300 frames).
  `Patches.GetActiveSelfPrefix` checks a static flag + exact pointer match, returns false with
  `__result=false` only for the tracked ItemsPanel during that window; `ItemsPanelShowPostfix` (and a
  one-frame safety clear in `Tick`) resets the flag.

### ComplexStashPanel (corpse panel)
- Fields: `_complexPanel @0x90` ("Complex Loot Panel"), `_equipmentPanelSource @0x88`, `_lootPanel @0x78`,
  `_containersPanel @0x80`, `_equipmentPanel @0xA8`, `_containerNamePanel @0x98`, `_containerName @0xA0`,
  `_complexGridName @0x70`, `UI @0x60`.
- Native `Show`: sets fields → `gameObject.SetActive(true)` → `owner = ContainerExtensions.GetOwner(equipment.Parent)`
  → `_containerName.text = owner.ContainerName` → `_containerNamePanel.SetActive(owner != inventoryController)`
  → `_complexPanel.SetActive(true)` → `_containersPanel.Show(...)` → **unconditional**
  `Object.Instantiate(_equipmentPanelSource, _lootPanel, false)` → `SetAsFirstSibling` → `EquipmentTab.Show`
  → `ItemUiContext.RegisterView` → `UI.AddDisposable(UnregisterView)` → `_complexGridName.text = LocalizationManager.Instance.LocalizedValue("LOOT")`.
- Native `Close`: `_complexPanel.SetActive(false)` (if active) → `_equipmentPanel.Hide()` →
  `DestroyImmediate(go)` → `_equipmentPanel = null` → `_containersPanel.Close()` → `UI.Dispose()` →
  `gameObject.SetActive(false)`. `UnConfigure` only nulls the context/refs fields.
- Fix: custom Close replays teardown minus DestroyImmediate/field reset; Show fast path reuses the kept
  clone with identical logic; clone is prewarmed after the first inventory close using
  `ItemsPanel._complexStashPanel` (no periodic polling; `Resources.FindObjectsOfTypeAll` polling every
  30 frames caused periodic ~50 ms hitches in v1.6.8 and was removed).
- First-show one-time costs inside the fast-show (measured 26.65 ms → 12.73 ms after warm-up):
  `ownerText` TMP `set_text` init 7.38 ms, `GetOwner` 2.63, root SetActive 1.65, `AddDisposable` 0.86,
  `LocalizedValue("LOOT")` + TMP 0.53. Prewarm warms TMP text set/restore, gridName text, GetOwner on
  player equipment, and a no-op `UI.AddDisposable`.

### ContainersPanel / SlotView / inner grid pipeline
- `ContainersPanel.Show` = `gameObject.SetActive(true)` (logged as "Containers Scrollview") + per slot:
  `IsAllowedToSeeSlot` → `InstantiateSlotView` (our pool intercepts) → pockets spacing/layout adjustments
  → `SetParent(_slotViewsContainer)` → `SlotView.Show(...)`.
- `SearchableSlotView.Show`: `UI.Dispose()` → base `SlotView.Show` → `ShowContent(item)` →
  `SearchableItemView.Show` + `CreateSlots(item)`.
- `SearchableSlotView.CreateSlots`: `Object.Instantiate(_specSlotTemplate)` for special slots each Show
  (not covered by the outer pool).
- `SearchableItemView.Show`: `UI.Dispose()` (runs previous cleanup lambda `<>c__DisplayClass12_0::<Show>b__0`
  = `UIElement.Close(oldGrids)` + `Object.Destroy(oldGrids.go, 0f)`) → `SetActive(true)` →
  `ContainedGridsView.CreateGrids(item, template)` which does raw `Object.Instantiate(ContainedGridsView template)`
  → registers new cleanup action → `SetParent(_gridsContainer)` → `SearchableView.Show` → `ShowContents()`
  → `ContainedGridsView.Show(...)` → loops `GridView.Show`.
- `ContainedGridsView.Show`: `UI.Dispose()` → collects item grids/slots → `GridView.Show(...)` per grid →
  slot views Show → `SetActive(true)`.
- `TemplatedGridsView.Show`: base `ContainedGridsView.Show` + many filter-button/event subscriptions
  (1367 ISIL instructions).
- `GridView.Show` → `PrepareItems` → `GridView.CreateItemView` → `ItemUiContext.CreateItemView` →
  `GridItemView.Create` → **`ItemViewFactory.CreateFromPool("grid_layout")`** (EFT already pools grid
  item views) → `NewGridItemView` + `ItemView.Init`.
- `SimpleStashPanel.Show` (2841 ISIL) calls `SearchableItemView.Show` on the loot item → same pipeline;
  explains SimpleStashPanel.Show 1–4.8 ms and `ScriptRunDelayedDynamicFrameRate` 2–6.7 ms (async grid
  creation/continuations).
- `EquipmentTab.Show`: `UI.Dispose()` → `SetActive(true)` → `CreateSlotViews()` if `_slotViews` empty →
  loops `_slotViews` → `SlotView.Show` (two generic virtual calls around offsets 332/344) → dogtag preview /
  context logic. `EquipmentTab.Hide`: loops `_slotViews` hiding/closing them → `SetActive(false)`.
  `SlotView.Show` itself does not start with `UI.Dispose`; `SlotView.Close` does.
- `EquipmentTab` clone on corpse is reused; its slot views still rebuild item content every Show.

### Other verified details
- `CameraManagerRs.Blur(bool, float)` is a 47-instruction method (sets `InventoryBlur.IsEnabled` + time);
  not a hotspot.
- `InventoryScreen.Show(full)` sync cost (3–4 ms on loot/corpse opens): includes `UI.Dispose`,
  `CreateFakeStashWithLootItem` (loot), `InsuranceCompany..ctor`, `TabGroup..ctor`/`InitTabs`/
  `ConfigureCustomizationTab`, profile bindings, `CameraManager.Blur`, `UIScreen.ShowGameObject` (our
  restore), then starts `<ShowWithTab>` async state machine.
- `InventoryScreen.Show(controller)` (+ Show(full)) creates/tracks raid screen; first open also does
  `InventoryScreen.SetActive(true)` 5.2 ms and first EquipmentTab/ContainersPanel builds.
- `Diz.Jobs.dll` and `RenderStack.dll` are separate interop assemblies not referenced by the plugin so far.
  `Diz.Jobs.JobScheduler::LateUpdate` calls `ExecuteContinuations` (time-budgeted); EFT has async grid item
  creation (`GridView.SetAsyncCreationAllowed`, `ItemViewFactory.GetItemSpriteAsync`). Strong candidate for
  the alternating 5–7 ms `LateUpdate` frames seen for ~0.5 s after some corpse opens (not proven yet).
- Alternating corpse-open `LateUpdate` spikes are NOT ScrollRect/DOTween/Player/ObservedCorpse/
  MirrorTransformChanges/BetterAudio/SpatialAudio/PlayerCameraController/GamePlayerOwner (timed ≈0–2 ms max).
  Still unverified candidates: `Diz.Jobs.JobScheduler`, RenderStack feature LateUpdates, other uncatalogued
  managed behaviours. Never auto-patch all LateUpdate methods again (see failed experiment below).

## Experiments and regressions to remember

- **v1.4.0-diag:** patched generic `BattleUIScreen<,>` → crash at launch (`0x80131506` in
  `DynamicResolver+DestroyScout.Finalize`). Never patch generic methods.
- **v1.6.1:** kept ItemsPanel root active AND skipped `ItemsPanel.Close` (UI.Dispose + no SetActive(false))
  without faking the guard → `ItemsPanel.Show` returned in 0.03–0.04 ms doing nothing (loot window missing,
  tab switch dead), because the whole body is behind `if (!activeSelf)`.
- **v1.6.5 / v1.6.7:** setting `ScrollRect.m_HasRebuiltLayout = true` (offset 0xFC) in `ItemsPanel.Show`
  postfix skipped `ScrollRect.EnsureLayoutHasRebuilt → ForceUpdateCanvases` inside LateUpdate, but only moved
  the rebuild to `PlayerUpdateCanvases` (8–12 ms) — total frame unchanged/slightly worse; reverted (also an
  unsafe offset write). Do not retry unless combined with removing the root toggle.
- **v1.6.6:** auto-patched every non-generic LateUpdate in Assembly-CSharp. Many EFT methods share the empty
  stub body at RVA `0x6C2000` (`StubAIData`, `AnyChart`, `GrounderFBBIK`, `ConnectionState`, …); patching
  them made ~26,000 timer calls/frame and constant ~40 ms stutter. Never auto-patch without excluding shared
  bodies; prefer curated explicit hooks.
- **v1.6.8:** corpse prewarm polled `Resources.FindObjectsOfTypeAll<ComplexStashPanel>()` +
  `GetComponentInParent<InventoryScreen>()` every 30 frames before the raid inventory existed → periodic
  ~58 ms Update hitches before first inventory open, stopped after first open. Removed; prewarm now runs once
  on an idle frame after the first inventory close using `ItemsPanel._complexStashPanel`.
- **v1.6.11 warm-up:** prewarming TMP `set_text`/`GetOwner`/`AddDisposable`/`LocalizedValue` at idle cut first
  corpse fast-show 26.65 → 12.73 ms, first corpse frame 45.6 → 27.5 ms.
- **v1.6.4:** corpse Close prefix initially returned the wrong boolean (negated in `Patches`), so vanilla
  Close ran right after the custom close and destroyed the kept clone (reuse never triggered). Watch
  Harmony prefix return conventions (true = run original, false = skip original).
- Pooling outer `SlotView`s + Pockets child-order fix (grids view re-appended after "Dogtag Slot" by EFT on
  reused views) — Pockets layout fix confirmed by user.

## Fix inventory (release build = fixes only)

1. `ContainersPoolRuntime.cs`
   - SlotView pool (`InstantiateSlotView` reuse/store, Pockets spacing restore, Pockets child order fix),
     raid prewarm one slot per frame (25 views), non-player ContainersPanel view reclaim on Close.
   - Player ContainersPanel keep-alive (Show/Close skipped, kept active).
   - Player EquipmentTab keep-alive across Gear↔Health (off-canvas move + Show skip; Hide/Close skip for
     closing/gear-active; refs refreshed on reuse).
   - Corpse ComplexStashPanel EquipmentTab clone keep-alive (custom Close without DestroyImmediate/field
     null, fast Show reuse, idle prewarm after first close + one-time cost warming, raid-only tracking reset).
   - Raid InventoryScreen keep-alive for plain Gear open/close: off-canvas hide/restore via
     `UIScreen.HideGameObject`/`ShowGameObject`, skip `InventoryScreen.Close`/`Show(full)` with side effects
     replicated (Blur, StopProcesses, SetNextProcessLocked, coroutines, alpha), `FlushKeptScreen` for
     loot/corpse opens.
   - **New (1.8.0 dev):** `ItemsPanel` keep-active:
     - `TryFakeCloseItemsPanel` in `UIElement.Close` prefix → `UI.Dispose()` only, skip `SetActive(false)`
       for the tracked raid ItemsPanel (all close flows except kept plain close which is skipped entirely).
     - `BeginItemsPanelShow` / `EndItemsPanelShow` + `ShouldFakeInactiveActiveSelf` + scoped
       `GameObject.get_activeSelf` prefix (`Patches.GetActiveSelfPrefix`): when tracked panel root is
       actually active at Show entry, present `activeSelf=false` only during the guard so the full vanilla
       Show body runs without deactivating/reactivating.
2. `HudKeepAlive.cs` — raid HUD (`EftBattleUIScreen`) keep-alive via off-canvas move/restore.
3. `Patches.cs` / `Plugin.cs` — hook registration; in release only fixes + one `loaded` log line; dev build
   adds profiler + Diag.

## v1.8.0-dev results (ItemsPanel keep-active + corpse panel keep-active)

ItemsPanel keep-active (fake `activeSelf=false` during Show guard):
- `get_activeSelf` override hit confirmed; engine getter hook cost measured at ~4–5 calls/frame, ~0.001 ms/frame (negligible).
- Tab switch: 14.8–18.7 → **9.1–11.8 ms** (`Items Panel` SetActive gone; canvas rebuild 6–9 → 1.4–2.05 ms; `ItemsPanel.Show` body 1.2–3.3 ms).
- Loot open: 19.3–24.9 → **11.7–17.9 ms** (later opens 11.6–12.4); close 12.8–14.0 → **10.1–11.8 ms** (`CloseAction` 1.1–2.6 ms).
- Plain open/close ~8–9 ms.

Corpse panel keep-active (complex panel moved off-canvas; corpse ContainersPanel.Close fake-closed):
- Corpse open: 31–38 → **18.6–31.0 ms** (light corpse 18.6; loaded 23–31). `Complex Loot Panel` SetActive true/false and `Containers Scrollview` SetActive(true) 3.8 ms gone after first corpse; `ContainersPanel.Show` 4.1–14.2 ms, `EquipmentTab.Show` 2.5–4.5 ms, `PlayerUpdateCanvases` 5.2–7.1 ms still.
- Corpse close: 14.2–17.5 → **11.5–13.0 ms**; `EquipmentTab.Hide` 1.3–1.7 ms is the main remaining corpse-close item.
- Next corpse targets: `ContainedGridsView.CreateGrids` 1.4–2.4 ms/corpse (7.6 ms first player open), `TemplatedGridsView.Show` 2.1–2.8 (GridView.Show 0.4–0.7 × grids), `SlotView.Show` 0.4–1.0 per slot, corpse canvas rebuild 5.2–7.1 ms, alternating LateUpdate 5–6.5 ms.

## v1.8.0-dev bug fixes (tabs + Gear/Health with loot)

- **Other top-level tabs drawn over Gear**: Overall/Skills/Tasks/Achievements etc. are separate screen
  objects next to `ItemsPanel` inside `InventoryScreen`; the keep-active ItemsPanel stayed active on-canvas
  after `ItemsPanel.Close`, so the Gear tab remained visible under the new screen. Fix: the fake-closed
  ItemsPanel root is moved +100000 px off-canvas (restored in `ItemsPanel.Show` prefix / reset). Health is
  not a separate screen — it re-shows the same `ItemsPanel` with `EItemsTab.Health`.
- **Gear <-> Health switch while looting**: Health top-level tab reuses the same `ItemsPanel`, so vanilla
  `ItemsTabController.TryHide` -> `ItemsPanel.Close` tears down the loot panel and the Health Show rebuilds
  it (`ComplexStashPanel.Show` / `SimpleStashPanel.Show`). Both corpse and container loot panels are now
  kept visible and untouched across a Gear<->Health switch: detected in `TabGroup.SelectionChangedHandler`
  (and `InventoryScreen.TrySwitchTab`) when old/new top-level tabs are Gear and Health, then the loot
  panel's Close is skipped inside the fake ItemsPanel Close and its re-Show is skipped on the next
  `ItemsPanel.Show`.
- **Pitfall found**: `ItemsPanel.Show` registers `ComplexStashPanel.UnConfigure()` as a separate disposable
  alongside `ComplexStashPanel.Close` on `ItemsPanel.UI`. `UI.Dispose()` therefore nulls
  `_equipment/_equipmentContext/_inventoryController/_skills/_insurance/_itemUiContext` even when `Close`
  is skipped. Skipping `Close` but not `UnConfigure` made the re-Show fast-path validation fail and
  `ComplexStashPanel.Show` ran on an unclosed corpse panel, duplicating container slot views (multiple
  "TACTICAL RIG" rows per switch). Fix: hook `ComplexStashPanel.UnConfigure` and skip it during the same
  tab-switch keep-loot scope; the skipped Close also arms a persistent `_complexKeptForTabSwitch` flag so
  the next Show is skipped regardless of frame gap. Same persistent flag added for `SimpleStashPanel`.
- Post-fix test (42/42 hooks ok, all keep-loot notes fired, no errors): **Gear<->Health with corpse open
  10.4–10.8 ms** (was 18.9–26.5 before UnConfigure fix, 10–17 ms `ItemsPanel.Show`), with container open
  10.1–10.6 ms. Corpse opens **20.5–26.7 ms** (first 26.7; later 20.5–21.1), closes **12.2–16.6 ms**
  (first 16.6, later 12.2–12.6). Loot containers open 13.0–17.1 (first 17.1), close 11.7–13.2. Plain
  fast reopen 8.7–11.4, close 9.7–10.4 (one 16.3), tab switch 10.1–11.0 (first 18.3). First open 52.3.
- Corpse worst frame is still the +2/+3 frame: `ScriptRunDelayedTasks` 9.5–14.1 (corpse `ContainersPanel.Show`
  4.5–5.5 + `EquipmentTab.Show` 2.9–4.4) + `PlayerUpdateCanvases` 5.1–5.9; alternating
  `ScriptRunBehaviourLateUpdate` 5.0–6.6 ms for ~10–15 frames after the open.

## v1.8.0 final development results

Additional optimisations after the tab/loot bug fixes:
- **ContainedGridsView pooling**: intercept the `SearchableItemView.Show` cleanup lambda (close children,
  park layout in pool keyed by `GridLayoutTemplate.LayoutName` / fallback prefab pointer) and
  `ContainedGridsView.CreateGrids` returns a pooled instance instead of `Object.Instantiate`. First
  corpse layout still cold (5.5 ms), later corpses/tabs reuse; first open layout pooled after prewarm.
- **Idle grid-layout prewarm**: after world start, walk the player's equipment/container tree once and
  build one pooled `ContainedGridsView` per unique layout template, one per idle frame under the 12 ms
  frame budget. First raid open dropped **53.8 -> 34.1 ms** (CreateGrids 7.77 -> 0.22 ms; `ItemsPanel.Show`
  call 20.0 -> 6.8 ms). Only layout `L:Commando` existed on the test player's gear; other slots had no
  `L:` grid layout (fallback `T:` template keys).
- **ItemsPanel Quick Use bar keep-alive**: fake-close skips the registered `Hide`, `UpdateEquipment`'s
  `UIInputNode.Close` + `Show(4)` rebuild skipped, `RefreshSelection` still runs. Plain tab switches
  dropped to **8.2-9.5 ms** typical (from 10.1-11.0). Persistent `_quickKept` without frame expiry is
  required: an earlier 300-frame expiry caused fresh opens after walking >5 s to rebuild the bar
  (`Quick Use Panel SetActive false/true`, 0.4+0.7 ms, Show 0.8 ms).
- **HUD QuickAccessPanel keep-alive**: (REMOVED in 1.9.0 - regression) `BattleUIScreen.UpdatePanelsVisibility(false)`
  called `QuickAccessPanel.Hide()` + `AnimatedHide(0)`; the panel root was parked off-canvas and `Show(4)` skipped.
  Skipping the HUD `Show` left the HUD quick-use bar invisible after closing the inventory; see v1.9.0 notes below.
  HUD `QuickAccessPanel` now always runs vanilla `Hide`/`AnimatedHide`/`Show`.
- **Health panels keep-alive**: `HealthParametersPanel` and `InventoryScreenHealthPanel` hidden off-canvas
  instead of `UIElement.Close`, restored + Show skipped on return (saves 0.3-0.5 ms on every open/switch
  and 0.9-1.6 ms on switching to Health).
- **LateUpdate tail identified**: `Diz.Jobs.JobScheduler.LateUpdate` 4.5-6.5 ms consecutive frames after
  some corpse opens is async item-icon generation (`ItemViewFactory.GetItemSpriteAsync` ->
  `IconCreatorBase.GetItemSpriteAsync` continuations) only for items whose icons were never generated
  in the session; repeated corpses with cached items show no spikes.
- **Remaining corpse cost**: heavy corpses (full rig `azimut1` + default pockets/backpack grids) reach
  29-33 ms: `ContainersPanel.Show` 13.3 ms (rig 2.65 + pockets/default grids 3.2 + backpack 1.6 + slot
  views), clone `EquipmentTab.Show` 3.9-6.4 ms (6 slot item views, `SlotView.CreateItemView` 0.4-1.4 ms
  each), canvas 4.3-5.9 ms. Light corpses 18-21 ms. Corpse close 12-14 ms.
- Full-raid test (all fixes): 67/67 hooks ok, no mod errors, full raid through to main menu verified by
  user. Lobby stash first open (~125 ms) is unmodified and out of scope.
- Release prep: GUID changed to `com.crowsandmoonlight.tushonkastutterbegone`; config keys renamed to
  `General\Enabled` / `General\Prewarm` (+ `Profiling\Enabled` only in profiling builds); assembly
  metadata embeds repository/source/license; release DLL verified free of profiler/event/diagnostic
  strings (64,000 bytes vs 107,008 profiling dev).

## Release verification (v1.8.0)

- Final test builds: profiling build `1.8.0-dev` (SHA prefix `ACCA492B41B0`) tested with profiling on
  (67/67 hooks ok, all keep-alive/grid-pool notes fired, no mod errors) and with `Profiling\Enabled=false`
  (no event file created, log `loaded (profiling disabled via config)`, 0 hook/timing lines, fixes active).
- Final release build (`dotnet build -c Release`, 0 warnings): 58,368 bytes, SHA256
  `5A8BC0DBBD6C7E557AE4B3A9FF03ADE3ED5DA335CABF4FAA7B8B6A483373F7F8`.
  Assembly version 1.8.0.0 / informational 1.8.0, product `Tushonka-Stutter-Begone`, company
  `CrowsAndMoonlight`; assembly metadata RepositoryUrl/SourceCode
  `https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone` and License `MIT`.
- Static metadata scan of release DLL: no `ProfilerRuntime`/`EventLogWriter`/`Diag` types, zero
  profiling member references, no `timing:`/`events-`/profiler strings (only the `TSB_PROFILING`
  symbol name inside the `[Conditional]` attribute metadata, no runtime effect). `NoteError` and the
  Log helpers are `[Conditional("TSB_PROFILING")]` so all call sites and argument strings are removed
  from release.
- Profiling-off test produced no event file: newest `events-*.jsonl` (20:12:38) predates the config
  change (`Profiling\Enabled=false` written 20:13:10) and the test run (log written 20:19:09).

## v1.9.0-dev findings (deferral, layout prewarm, held corpses, first open/close)

### Always-on deferral of item views and slot icons
- Deferral is active for all in-raid loot opens: corpse `ComplexStashPanel` rebuild, `SimpleStashPanel`
  container loot, player `ContainersPanel.Show`, `EquipmentTab.Show`, and the first-open prebuild.
- `GridView.Show` prefix opens a one-Show deferral window; `GridView.CreateItemView` prefix queues calls
  beyond the per-open in-frame budget (`DeferredImmediateViewsPerOpen = 4`; 0 for the first player
  `ContainersPanel` build). `PrepareItems` discards the returned `ItemView`, so deferred creation calls the
  same `GridView.CreateItemView` path later on quiet frames. Queue LIFO (`DeferredItemViews`, max 160).
- `SlotView.CreateItemView` defers icons for plain `SlotView` and `SearchableSlotView` only (unknown derived
  slot views stay in-frame); `SearchableSlotView` re-runs `SearchOperationsChangedHandler()` after deferred
  creation so search overlay/progress is applied. FIFO (`DeferredSlotIcons`, max 64).
- Deferred drain: `TickDeferredItemViews` runs only on frames with unscaled frame time < 12 ms and stops
  once elapsed >= `_deferredItemViewBudgetMs`; work is slot icons first, then grid item views, then parked
  item-view kills. Budget config `General\DeferredBudgetMs` default 1.0 ms, clamped 0.2-5.0; dev tests ran
  with 0.5 ms. Safety: defer window/scope expire after frame+1; `ClearDeferredItemViews` on reset.
- Fixed the container deferral bug: `SimpleStashPanel`'s `SearchableItemView` has an active
  `GridViewMagnifier` (`magnify=true`); removed the `|| magnify` skip so container grids defer too.
- Results at 0.5 ms budget (dev logs): heavy 48-item corpse open frame evt-83 **+3.8 ms** (4 in-frame + 37
  deferred; fills over 32 frames ~0.5 s, fill frames 6.5-11.6 ms); 7-item container grids +2.7/+2.0 ms;
  heavy 22-item crate evt-87 **+4.2 ms** (was +11.3 for 14-item crate); first container of raid ~+7.8 ms
  (`SimpleStashPanel.Show` 7.39 + default grids template 0.23); fresh corpse smoothing cut deferred frames
  from ~11-14.8 ms to ~7-11 ms. First deferred slot icon pays cold ~6.1-6.5 ms on a quiet frame (wall
  ~10-13 ms, off the open frame). At 1.0 ms budget fill-in is ~2x faster.

### Layout + GridView-clone prewarm and pools
- `ContainedGridsView` pool: `SearchableItemView.Show` cleanup lambda closes child grid/slot views and
  parks the layout in `GridPool` keyed by layout template (`L:<LayoutName>` for templated, else `T:` key);
  `ContainedGridsView.CreateGrids` reuses a pooled instance for the same key instead of
  `Object.Instantiate`. `GridPoolMaxTotal = 128`.
- Deploy prewarm builds the player's own grid layouts then **every** runtime rig/backpack layout template:
  `ItemFactory.ItemTemplates` (Comfort singleton) -> `VestTemplate.RigLayoutName` /
  `BackpackTemplate.GridLayoutName` -> `ResourcesCache.Pop<ContainedGridsView>("UI/Rig Layouts/"+name)` +
  `Object.Instantiate`, one per frame under the 12 ms budget, stored in `GridPool` as `L:<name>`.
  77 runtime layouts (78 names in items.json; one unused at runtime): `prewarm: 77 rig/backpack layout(s)
  queued`, `prewarm: grid layouts complete, 2 player + 77 template ContainedGridsView(s) built (344 ms
  total, max 9.4 ms)`. Verified no cold `CreateGrids` on corpse/container opens afterwards (only the
  player's own 5.3 ms x2 during prewarm and the default container template 0.21 ms first time).
- Pockets layout mismatch fixed: `ContainedGridsView.CreateGrids` 0.23 ms for Pockets (shared default
  grids template) vs vest layout pool reuse (`grid-pool: reused ContainedGridsView (L:azimut1)`).
- `GeneratedGridsView` clone pool: its `_Show_b__1_0` (`_Show_b__1_0` is the real interop name; the
  earlier guess `_ShowBy__1_0` matched nothing) clones `_gridViewTemplate`; prefix pops a pooled `GridView`
  clone for the same template pointer, postfix records the template when freshly instantiated, and
  teardown recycles clones (`GridViewPool`, max per template/total). Used by Pockets/default grids.

### Held corpse UI + staged corpse prewarm + parked kills
- Staged corpse EquipmentTab clone prewarm runs at deploy after slot/layout prewarms, steps 0-4 on
  `frame+2`: 0 instantiate clone (`_equipmentPanelSource`), 1 owner/ContainerName warm, 2 grid text
  `LocalizedValue("LOOT")`, 3 name text, 4 `UI.AddDisposable` no-op. The activation warm frame was
  removed: reactivation still paid full `SetActive` cost (~1.1 ms on first corpse) and warming it
  landed a 5.0+2.1 ms cost on the first close frame. Steps stop at 4.
- Held corpse UI: on corpse close the whole loot UI (clone tab, ContainersPanel, pooled slot views and
  their grid/item views) is kept built off-canvas; only `ComplexStashPanel.UI` is disposed to unregister
  the loot context. An unchanged reopen of the same corpse skips the entire rebuild. Any other
  inventory/loot/other-corpse open tears the held UI down first:
  - other corpse teardown is urgent and also drains one small chunk inline (`DeferredKillBudgetUrgentInlineMs`
    = 2.0 ms) on the request frame;
  - normal parking path: `ParkPendingViewClose` deactivates item views, reparents them to the inactive
    `TSB_ParkedItemViews` root, and `ItemView.Kill` runs later on quiet frames under the `DeferredBudgetMs`
    budget (uppressed on request/open frames; a quiet pre-open frame is used to kill parked views so EFT's
    `AssetPoolObject` gets them back before the next open - fixed the 3.18 ms
    `ItemViewFactory.CreateFromPool("grid_layout")` pool expansion).
- No `SetActive[grid_layout` pool expansion observed after the pre-open parked drain; first fresh corpse
  activation ~1.1 ms (`SetActive[Complex Loot Panel]` 0.59 + `SetActive[Gear Panel Template(Clone)]` 0.54)
  remains unavoidable.

### First inventory open (1.9.0 Step 1B)
Old first open (v1.8 baseline): evt-00000/00001 worst frame **38.9 ms, delta +31.2** (baseline 7.7):
- call frame: `InventoryScreen.Show(controller)` 17.8 ms incl. `Show(full)` 14.5; `ItemsPanel.Show` 11.37
  (`UpdateEquipment` 8.39: `EquipmentTab.Show` 4.96, `HealthParametersPanel.Show` 0.5, `SetActive[Items Panel]`
  0.8, gear toggles 0.7); `SetActive[InventoryScreen, True]` 4.2-4.4; Canvas 3.9.
- worst frame (log 3774): `ContainersPanel.Show` 26.16 ms (TacticalVest 15.69 incl. cold first
  `GridItemView` 5.29, Pockets 7.5 incl. `CreateSlots` 3.0 + `GeneratedGridsView.Show` 3.4, Secured 0.94)
  + Canvas 3.63 + ScrollRect 3.79 + base.
- first close: ~19.4 ms, delta +11.6-12.1.
Fixes and measured effect:
1. **Off-canvas `InventoryScreen` warm**: originally one warm frame + deactivate; activation cost 5.0 ms +
   deactivation 2.1 ms during deploy, but first open still paid `SetActive[InventoryScreen]` 4.44 ms
   (one-frame warm does not help because re-activation always costs). Changed to keep the warmed screen
   root active off-canvas from deploy until first open; `NoteRaidScreen`/`TryFastShowScreen` restore position
   on-canvas. First open skips the 4.4 ms SetActive + canvas work. Call frame 33.0 -> 28.4 ms.
2. **Defer every grid item view on first player ContainersPanel build**: `_deferAllGridViewsOnce` set in
   `TrySkipPlayerContainersShow` when the player panel is unbuilt; `OnContainersShowEnter` then starts the
   defer scope with in-frame budget 0. First open frame saves the cold GridItemView/item creation (worst
   38.9 -> 28.7 ms); slot icons and grid items fill over following quiet frames (one/frame at 0.5 ms).
3. **Deploy player prebuild**: after slot/layout/corpse/screen prewarms, on a quiet deploy frame activate
   the `ItemsPanel` root off-canvas and run `ip.UpdateEquipment(equipment, EmptyItemContext(Inventory), true, true)`:
   - `TryStartPlayerPrebuild` sets `ItemsPanel` fields (inventory controller/inventory/health/skills/insurance/
     profile/itemUiContext; `_currentTab=Gear`, `_wasClosed=false`), tracks player equipment/panel keys early
     (so the prebuild's own Show hooks mark EquipmentTab/ContainersPanel alive), activates the ItemsPanel
     root off-canvas, warms `CameraManager.Blur(false)` and `PlayerInventoryController.SetNextProcessLocked(false)`,
     then calls UpdateEquipment. The synthetic `EmptyItemContext(EItemViewType.Inventory)` creates the same
     `DefaultItemContext` shape as EFT's raid controller; verified the game's real context is
     `EmptyItemContext viewType=3 (Inventory)` matching prebuild.
   - Prebuild takes ~43-46 ms in one deploy frame (sync 10.3 ms + ContainersPanel 18.5 + canvas) plus one
     ~8 ms quiet-frame quest warning prebuild; deferred queues (5/8 PMC, 21/7 Scav) drain on deploy frames.
   - **Pitfall**: prebuilding while the `ItemsPanel` root was still inactive made the first open's
     `SetActive[Items Panel, True]` enable the whole prebuilt hierarchy at once (SetActive 3.01 ms,
     Canvas.PerformUpdate 7.45 ms, ScrollRect.LateUpdate 7.62 ms; call frame 28.7 ms). Activating ItemsPanel
     off-canvas before UpdateEquipment (activation ~1 ms during deploy, OnEnable/canvas/layout warm-up
     happens during deploy) removed all three first-open costs.
   - On the real first open the existing keep-alive hooks skip `EquipmentTab.Show`,
     `HealthParametersPanel.Show` and `ContainersPanel.Show`, applying real refs. `ItemsPanel.Show` dropped
     10.82 -> 0.75-0.95 ms; `UpdateEquipment` 8.39 -> 0.45-0.6 ms; follow-up frame (ItemsPanel.Show event)
     delta dropped +21.2 -> ~+5 ms. Failures degrade: missing refs retry then skip; faulted task or open
     during prebuild (`_playerPrebuildInterrupted`) stops synthetic refs from overwriting real ones; `!IsOpen`
     paths fall back to normal Show with defer-all.
4. **`MainQuestUnreadWarning` prebuild + keep-alive**: profiling `Show(full)` breakdown on first open showed
   `MainQuestUnreadWarning.Show` **7.96 ms** (enumerating quests/notes/read data + handlers + UpdateStateImmediate),
   dwarfing `InitTabs` 0.28, `ConfigureCustomizationTab` 0.38, `TrySwitchTab` 6.17 (`Tab.Deselect` 2.39 +
   `TabGroup.SelectTabInternal` 2.64). Fixed by prebuilding `_unreadQuestWarning.Show(questController, All,
   null, "0")` on a quiet deploy frame after the player prebuild drains, and hooking its `Show`/`Close`:
   Show skipped while the tracked raid screen is alive (same warning instance kept alive), Close skipped
   while tracked and not raid-closing. Tasks-tab warning/checkmarks verified working; first-open call frame
   dropped to ~21.9 ms (delta +15.3), warning Show skipped.
5. **Prebuilt Quick Use bar state**: prebuild's UpdateEquipment runs `QuickAccessPanel.Show(4)`; the first-open
   `NoteRaidScreen` reset used to clear `_quickShown`, so the first open's fake-close Hide (0.45 ms) and
   UpdateEquipment's Show(4) (0.86 ms) ran normally. Preserved `_quickShown` (and health params alive state)
   across the first-open reset when prebuild panels are ready; verified `quick=True`, Hide skipped + Show(4)
   skipped, first-open call frame and follow-up ~0.5/0.9 ms lighter.
6. **Failed/reverted experiment: skip initial Gear Tab.Deselect**: hooking `Tab.Deselect` to return completed
   `true` on first open let the prebuilt ItemsPanel stay shown, but the skipped work simply moved into
   `ItemsPanel.Show` (0.79 -> 1.66 ms; `TrySwitchTab` 6.09 -> 6.68 ms; first-open call frame 22.9 / delta 15.7
   vs 21.9 / 15.3). Reverted; vanilla `Tab.Deselect` runs.
7. Final first-open numbers (dev, 0.5 ms budget): PMC call frame 22.3-23.3 ms (delta +15.6-15.8), follow-up
   frame 12.2-14.4 ms (delta +5.0-6.9); Scav same structure (24.1 ms, delta +17.0; deferred 21/7, warning Show
   0.1 ms unread-free, quick=True, no errors). `ItemsPanel.Show` 0.75-0.8 ms, `UpdateEquipment` 0.45-0.6 ms.
   Remaining call-frame costs are EFT screen wrapper/HUD hide (~7.5 ms outside Show), `TrySwitchTab` ~5.6-6.1 ms
   and Show(full)'s own ~4.5-5 ms.

### First inventory close
Old first close (plain Gear open->close): worst frame 19.1-19.4 ms, delta +11.6-12.1 (`ScriptRunBehaviourUpdate`
11.8-12.2; only HUD `QuickAccessPanel.Show(4)` 0.9-1.4 + Canvas 1.6-1.8 logged). Our `TryKeepScreenOnClose`
side effects run in the Close prefix before the profiler's EnterCall, so they were not in the logged close call.
- Step timings added (profiling-only `#if TSB_PROFILING` KcBegin/KcMark/KcEnd): first close total 4.75 ms:
  `GetScreenCanvasGroup` first `GetComponent<CanvasGroup>()` **2.02 ms**, `CameraManager.Blur(false)` cold
  ~1.7 ms, `SetNextProcessLocked` 0.60 ms (method is a 1-instruction field write `_nextProcessLocked = status`;
  cold interop call), `Coroutines` 0.36 ms, move ~0.
- Fixes: cache screen CanvasGroup during deploy screen warm; warm `CameraManager.Blur(false)` and
  `PlayerInventoryController.SetNextProcessLocked(false)` during prebuild. First close `TryKeepScreenOnClose`
  total 4.75 -> **0.68 ms**; first close worst 19.3 -> **15.8 ms, delta +8.2** (second close 10.2 ms, delta +2.5).
  Remaining ~5 ms first-close extra in ScriptRunBehaviourUpdate is first-time cold screen-manager / HUD restore
  work outside our hooks (SetActive total 1.09 ms, HUD QuickAccessPanel.Show vanilla 1.25 ms, Canvas 1.77 ms,
  FinishFrameRendering 3.3 ms, WaitForLastPresentation 1.7 ms).
- **Regression: HUD QuickAccessPanel interception removed**: 1.9.0-dev briefly tracked the HUD root at deploy
  so HUD QuickAccess Hide was moved off-canvas from the first open and Show(4) skipped on close. User reported
  the HUD quick-use bar visible only while inventory was open after the first close. Cause: `QuickAccessPanel.Show`
  calls `ShowGameObject`, `ValidateCollections`, re-shows bound slot/item views and selectors, stops animation
  and resets canvas alpha; skipping it leaves the bar invisible. Fix: removed all HUD QuickAccess Preserve
  hide/canvas/Show/AnimatedHide interception and the early HUD scene tracking; HUD QuickAccess always runs
  vanilla. Cost: HUD QuickAccess Hide returns to first open (~1.0 ms) and Show(4) to first close (~1.25 ms).
  The inventory-screen ItemsPanel Quick Use bar keep remains (and works because its panel is kept shown, not
  skipped without re-show).

### Release hygiene (Step 2)
- Removed dead HUD QuickAccess keep code/fields (`_hudQuick*`, TickHudQuickKeep, IsHudQuickPanel) and
  `HudKeepAliveRuntime.IsHudChild/IsHudOffCanvas`; removed unused `_screenWarmOffFrame` and `_prebuiltQuestWarning`
  field; added own safety frame for `_inItemsPanelShow`.
- Wrapped all profiling-only timing variables/fields/Stopwatch computations in `#if TSB_PROFILING`:
  layout prewarm timings/totals, InventoryScreen warm activation, quest warning prebuild, player prebuild
  timing fields and messages, corpse step timings, keep-close Kc helpers. Marked `NoteFirstOpenContext`
  `[Conditional("TSB_PROFILING")]` so its call is removed from release. Release now computes Stopwatch only
  in functional deferral/urgent-close/park budget loops (`DrainPendingCloseUrgent`, `StagePendingViewClose`,
  `TickDeferredItemViews`, `ParkPendingViewClose`).
- Cleaned profiling-only `Diag` entries that had `target_not_found` (`InventoryController.StopProcesses`,
  `CameraManager.Blur`, `RaidBattleUIScreenController.ShowScreenAsPrevious`) and their postfixes; `Diag`
  remains development-only (`Diag.cs`/`ProfilerRuntime.cs`/`Models.cs`/`EventLogWriter.cs` excluded from release
  compilation). Removed the per-frame `GameObject.SetActive total` repeat-log bug (logs once per frame when
  accumulated total >= 1 ms during profiling only).
- Updated config descriptions: `Prewarm` covers pooled views, layout/screen/panel/quest-warning prebuilds and
  close warm-ups; `DeferredBudgetMs` covers raid inventory/loot/corpse opens (range 0.2-5.0, default 1.0).
- Release DLL static audit (clean `dotnet build -c Release`, 0 warnings, 0 errors):
  - size **84,992 bytes**, SHA256 **4087A5F343C6D2CE990A675BFD9D940936A8D899363AACDE74A87084593BBCDE**.
  - types only `ContainersPoolRuntime` (+ nested `PooledEntry` and compiler closures), `HudKeepAliveRuntime`,
    `Patches`, `Plugin`, `ModRuntime`; zero references to `ProfilerRuntime`, `EventLogWriter`, `Diag`,
    `Models`, event-file paths, `frame_stutter`, `timing:`, `prebuild:`, `keep-alive`, `SetActive total`,
    `keep-close`, `1.9.0-dev`; no calls to `LogNote`/`LogOnce`/`LogInfo`/`NoteError` helpers (empty conditional
    method bodies only); single `log.LogInfo` at load prints `Tushonka-Stutter-Begone 1.9.0 loaded.`; no hook status
    logs in release; config binds exactly 3 keys (`General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs`),
    no `Profiling` section; metadata version `1.9.0` (1.9.0.0), product/company/description, RepositoryUrl/
    SourceCode `https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone`, License `MIT`.
  - Only raw string remnants matching keywords are metadata field names (`_playerPrebuildState`, etc.),
    `System.Diagnostics` and the `TSB_PROFILING` symbol inside `[Conditional]` attribute metadata (no runtime effect).
  - Profiling build for reference: 153,088 bytes, SHA256 `AA80A8C032E2465ECB95DAA7423BD932D310066ACC2D33B5E65C013F53FA5302`.
### DynamicMaps compatibility (Step 3)
- DynamicMaps 1.4.1 (`com.mpstark.dynamicmaps`) uses SPT `ModulePatch` (Harmony) for its patches, e.g.
  `GameWorld.OnGameStarted` postfix, `RaidBattleUIScreenController.ShowAction`, `CommonUI.Awake`,
  `MapScreen.Show`/`Close` replacement and loot events; no direct hook overlap with TSB.
- Conflict found: `DynamicMaps.UI.Components.MapPeekComponent.Update` checks
  `inventoryScreen.gameObject.activeInHierarchy` every frame to hide the minimap/peek while the inventory
  is open. TSB keeps the raid `InventoryScreen` root active off-canvas from deploy warm through kept closes
  (and replaces `UIScreen.HideGameObject` with an off-canvas move), so DynamicMaps saw the inventory as
  permanently open and would leave the minimap/peek disabled for the whole raid.
- Fix (`DynamicMapsCompat.cs`): lazily detected at raid world start. For DynamicMaps 1.4.x a Harmony
  transpiler on `DynamicMaps.UI.Components.MapPeekComponent.Update` replaces the two
  `UnityEngine.GameObject::get_activeInHierarchy` callvirts with
  `ContainersPoolRuntime.IsActiveInHierarchyForDynamicMaps(GameObject)`. The helper returns false only for
  TSB's tracked off-canvas screen while deploy-warmed (`_screenWarmMoved` + `_screenWarmGoKey`) or kept
  closed (`(_screenMoved || _screenKept)` + `_screenGoKey`) and returns the real `activeInHierarchy` for all
  other objects. Fallback for other DynamicMaps versions / missing call site / exception:
  `DynamicMapsCompat.NoRootKeepAlive` skips screen warm, player prebuild and quest-warning prebuild and
  disables the screen keep-alive paths (`NoteCloseAction`, `TryKeepScreenOnClose`, `TryFastShowScreen`,
  `TryKeepInventoryScreenOnHide`/`OnShow`), leaving the screen root vanilla inactive.
- Verified in profiling raids (profiling build with shim, 159,744 bytes): log
  `compat: dynamicmaps: version 1.4.1.0, activeInHierarchy shim applied to MapPeekComponent.Update (2 call(s))`;
  helper logged once for the deploy-warmed screen and once for the kept-closed screen. User confirmed
  minimap visible/working, hidden while inventory open and restored after close, peek hotkey working, Map
  tab showing DynamicMaps map, switching back to Gear, corpse/container/loot flows normal; no mod or
  DynamicMaps errors (event log had 82 inventory events across the first test, 54 in the quick double-check).
- Known issue - minimap close stutter: with minimap enabled, inventory close worst frame lands on the frame
  after close: one raid showed ~23.9-26.9 ms (delta +17-19; `Update.ScriptRunBehaviourUpdate` 13.7-16.5 ms +
  `PlayerUpdateCanvases` 5.0-6.1 ms), a second Factory raid ~14.97-17.49 ms (delta +8-11; 7.3-9.4 + 5.3-5.8 ms).
  With minimap hidden, closes are ~9.0-9.5 ms (delta +2.5-3). TSB close side effects are 0.8-1.4 ms; the
  spike is DynamicMaps `RequestMode(Mini)` re-show work (map-def reload, reparent/activation, map-view/canvas
  rebuild) triggered once the shim reports the inventory closed. A clean fix needs patching DynamicMaps
  `RequestMode`/`HideDisplay` to park the minimap alive-hidden instead of teardown; deferred/out of scope.
- BepInEx Configuration Manager (F12) observation: while the config menu was open (matching
  `com.mpstark.dynamicmaps.cfg` save at 18:59:57 in the first DynamicMaps run), free-frame stutters occurred
  roughly every 1.1 s: 35-93 ms frames, mostly `PostLateUpdate.FinishFrameRendering` 30-74 ms plus occasional
  `PreUpdate.IMGUISendQueuedEvents` 68.9 ms, `TimeUpdate.WaitForLastPresentationAndUpdateTime` 23-25 ms,
  `PreLateUpdate.UIElementsUpdatePanels` 63 ms and `PostLateUpdate.ClearImmediateRenderers` 51 ms; heap grew
  +44-86 MB between stutters and dropped ~100 MB on GC-count increments (~0.5 MB/frame managed allocation).
  No TSB hook/timing activity in those frames; external Configuration Manager IMGUI allocation churn (more
  settings with DynamicMaps installed), not a TSB regression.
- Other observed cold spikes in the DynamicMaps session (outside TSB scope): first Tasks tab open f=6387
  = 69.4 ms (`TabGroup.SelectTabInternal` 61.7 + `Tasks Panel` SetActive 9.8 ms); first-time raid end/loading
  frames in the second run (`FixedUpdate.ScriptRunBehaviourFixedUpdate` 188.6 ms, `WaitForLastPresentation`
  37 ms, `UIElementsRenderBatchModeOffscreen` 42.1 ms).
- Final clean release rebuild/re-audit completed after Step 3 (see `Final release rebuild and audit`).

### HealthyInventory compatibility (Step 3)
- HealthyInventory 2.1.1 (`com.mybutthasarash.healthyinventory`, SPT 5.0 port, upstream
  `JoelHauser/healthyinventory` tag `v2.1.1` / commit `e601aaf`; installed `HealthyInventory.dll`
  58,368 bytes, SHA256 `DB9CC0652D3BA6FE2B5BE16B01B472519D1B54C4F6D92FCD30BB866BBCC62F6A`).
  It patches `InventoryScreen.Show(controller)` (prefix), `InventoryScreen.Close` (postfix),
  `ItemsPanel.UpdateEquipment` (prefix+postfix) and health-parameter value/colour methods. On the raid
  Gear tab (when `Show health beside gear in raid` is on) its `HealthColumn` borrows the player's
  `ItemsPanel._healthPanel` (`InventoryScreenHealthPanel`), reparents it under its own right-hand host
  and calls `_panel.Show`/`Close`; the vanilla Health tab keeps the normal left health panel (intended
  HealthyInventory design; the right column is Gear-tab only). With the column setting off,
  HealthyInventory uses its health-key in-place mode instead.
- Conflict 1 - borrowed health panel: TSB's `InventoryScreenHealthPanel` keep-alive moved/kept the
  panel off-canvas and intercepted HealthyInventory's `Show`/`Close` calls on it. Fix: when
  HealthyInventory is loaded, TSB leaves that panel completely vanilla (`Detected` guards
  `TrySkipPlayerHealthPanelClose`, `TrySkipPlayerHealthPanelShow`, `OnHealthPanelShowFinished`); no
  TSB health-panel off-canvas keep-alive in that case. HealthyInventory owns placement/teardown.
- Conflict 2 - held corpse loot root: TSB keeps a closed corpse's `ComplexStashPanel` root active
  off-canvas (`_corpseHeld` / `_complexPanelMoved`) for instant same-corpse reopen, but
  `HealthColumn.Refresh` checks `_simpleLoot.activeSelf`, `_complexLoot.activeSelf` and
  `this.gameObject.activeSelf` to decide whether loot is covering the column; it saw the held corpse as
  active loot and would hide its column after any corpse was looted. Fix (`HealthyInventoryCompat.cs`):
  Harmony transpiler on `HealthyInventory.HealthColumn.Refresh` redirects all 3
  `GameObject.get_activeSelf` calls to `ContainersPoolRuntime.IsActiveSelfForHealthyInventory(GameObject)`.
  The helper returns false only for TSB's tracked `_complexPanelRef` root while
  `_corpseHeld || _complexPanelMoved || !_complexPanelShown`; every other object returns its real
  `activeSelf`. Fallback for unsupported versions / missing call site / exception:
  `HealthyInventoryCompat.DeactivateHeldCorpseRoot` deactivates the held `ComplexStashPanel.gameObject`
  in both `TryKeepComplexStashOnClose` hold paths so HealthyInventory's own `activeSelf` check works.
- Conflict 3 - close cleanup on TSB kept close: TSB's kept close skips `InventoryScreen.Close` via a
  Harmony prefix returning false, but Harmony still runs HealthyInventory's close postfix, which calls
  `HealthColumn.EndFor`/`InPlaceHealth.UntrackFor` and dismantles the combined column (`Combined layout
  off; health panel returned to Left Panel` logged immediately after TSB's
  `InventoryScreen.Close skipped`). TSB's next fast-show open skips `Show(full)`/`UpdateEquipment`, so
  HealthyInventory never re-combined: first open was correct, later opens lost the right column until
  Gear -> Health -> Gear forced `UpdateEquipment`. Patching the tiny forwarding helper
  (`InventoryPatches.ScreenClosePostfix`) never fired (JIT-inlined), and patching the nested
  registered postfix (`InventoryPatches+ScreenClosePatch.Postfix`) also applied/logged but never fired
  (inlined into Harmony's Close wrapper). Fix: Harmony prefixes on the large non-inlined
  `HealthyInventory.HealthColumn.End()` and `HealthyInventory.InPlaceHealth.Untrack()`; a one-shot
  `_hiSkipClosePostfix` flag is armed in `TryKeepScreenOnClose` when HealthyInventory is detected and
  consumed by `ContainersPoolRuntime.ConsumeHealthyInventoryCloseSkip()`, whose prefix returns false to
  skip that cleanup once. Flag is cleared at `Tick()` start and consumed synchronously during the kept
  close, so real closes, loot flushes, tab switches and world teardown still run HealthyInventory's
  normal cleanup/combine and real opens re-combine via `UpdateEquipment`.
- Mode/fallback: `HealthyInventoryCompat.ScreenKeepDisabled => NoScreenKeep || (Detected &&
  !IsColumnEnabled())`, where `IsColumnEnabled()` reads HealthyInventory's `Plugin.Enabled.Value`
  (`Show health beside gear in raid`). With the column setting off (health-key in-place mode) TSB
  disables its kept-close/fast-show path so vanilla `Show`/`UpdateEquipment` handles the in-place view
  every open. `NoScreenKeep` is also forced when the cleanup hooks are missing/patch throws or when an
  unknown HealthyInventory version or failed refresh shim takes the fallback path (together with
  `DeactivateHeldCorpseRoot`). Both compat shims (`DynamicMapsCompat`, `HealthyInventoryCompat`) are
  applied on the first runtime `Tick()` as well as `OnWorldStarted`, before any inventory UI action.
- Verified in a profiling raid with HealthyInventory 2.1.1 only (DynamicMaps folder removed for
  isolation; tested build 166,400 bytes, SHA256
  `9C6317DBA4348D33125CC8F3A57B8920E8319F7398D14128113FD1BB7DD77E5D`; after the test the unsupported-
  version fallback was tightened to also disable kept-close/fast-show, rebuilt as profiling
  `B3F820F786E736581DFD523F5A15D5A672DAE341121D6861316C0520B8310929`, release
  `82D4D22E756190F3B8B014ABCE8CA0ABB64AE5957BD14FDFEF783E1391FAB3C1`; final release rebuild follows
  Step 3). Log showed `compat: healthyinventory: version 2.1.1.0, activeSelf shim applied to
  HealthColumn.Refresh (3 call(s))`, `cleanup guard applied to HealthColumn.End + InPlaceHealth.Untrack`,
  `compat: HealthyInventory saw held off-canvas corpse loot root as inactive`, and
  `compat: HealthyInventory cleanup skipped for TSB kept close (layout stays alive)` on the kept close;
  `Combined layout off` appeared only on the deliberate tab switch, loot flushes and final teardown,
  never on a plain kept close. User confirmed the right health column on every Gear open (plain
  close/reopen, after looting, after a Health-tab round trip), vanilla Health tab, normal loot/container
  layout, and no performance, visual or logic issues. No TSB or HealthyInventory errors; only standard
  EFT noise (`FirearmsAnimator.SetBoltCatch` NREs in `Player.OnDestroy` at raid end).
- Measurements from that run (`events-20261230-193930-291.jsonl`, 39 inventory events, all fix hooks
  `ok`, baseline ~6.4-8.0 ms; deltas = worstFrameMs - baselineFrameMs): first open
  `InventoryScreen.Show(controller)` 23.547 ms (delta +15.8); first `ItemsPanel.Show` window 37.613 ms
  (delta +29.86) including HealthyInventory's own one-time combined column build
  (`TabGroup.SelectTabInternal` 23.55 ms; later combined opens ~1.7 ms). Deploy `UpdateEquipment`
  window 46.285 ms (delta +37.33, includes deploy prebuild and quest-warning prebuild). Later plain
  fast-show opens `Show(controller)` 9.2-10.5 ms (delta +1.4-2.7), `ItemsPanel.Show` windows 8.3-16.4 ms
  (delta +1.8-8.5). Plain closes 9.2-16.0 ms (delta +2.0-8.1; first kept close +8.05, later mostly
  +2.0-3.6). Loot/container opens `ItemsPanel.Show` 9.4-14.2 ms (delta +3.1-7.9), loot close 14.4 ms
  (delta +7.7). No new spikes beyond HealthyInventory's first combined layout build.
- Benign HealthyInventory log warning `The health column's parent is not active; the health panel may
  show incomplete.` appears on combined opens before HealthyInventory activates its column; the layout
  is correct in game (verified), not a TSB error.
- Final clean release rebuild/re-audit completed after Step 3 (see `Final release rebuild and audit`).

### LiveGearPreview compatibility (Step 3)
- LiveGearPreview 1.5.0 SPT 5.0 IL2CPP build (`com.mio.spt.livegearpreview`, upstream
  `SakurabaMio/SPT-LiveGearPreview` tag `v1.5.0-spt5` / commit `d92babf`; release DLL 110,592 bytes,
  SHA256 `DD1768A0B70D1F29075C0CA6FC9D1F0565AD5AED39BC222C4F277BB906D9B5CE`). Patches:
  `InventoryScreen.Awake` (template capture), `InventoryScreen.Close` (preview suspend/cleanup),
  `ScavengerInventoryScreen.Close`, `EquipmentTab.Show` (prefix RestoreSlots + postfix ShowGearModel),
  `EquipmentTab.Hide` (HideView), `GameWorld.Dispose` (raid cleanup), plus slot/grid-item rotation
  hooks (`SlotView.SetupItemView`, `SlotView.ScaleItem`, `SlotView.SetSlotBackImage`,
  `GridItemView.OnRefreshItem`, `ItemView.set_ItemRotation`). Defaults: enabled, Perimeter
  (Horizontal) layout, Show in Menu/Raid/Scav true, CacheInRaid true.
- Conflict 1 - deploy prebuild built a menu-mode preview: TSB's off-canvas prebuild calls
  `ItemsPanel.UpdateEquipment` -> `EquipmentTab.Show` original while the raid screen has no
  `ScreenController` yet. LiveGearPreview's `EquipmentTab.Show` postfix therefore computes
  `inRaid = invScreen.ScreenController?.InRaid ?? false` = false and calls `Plugin.ShowGearModel(...,
  inRaid: false, ...)`, creating a menu-mode preview off-canvas. At the real first open its postfix
  runs again with `inRaid=true`, so `ShowForGear` sees `_loadedInRaid` mismatch (`sameContext` false)
  and reloads the model in raid mode. First shim attempt patched LiveGearPreview's small
  `Patches.OnEquipmentTabShow(EquipmentTab)` with a prefix; the prefix log never fired on either
  test build (the postfix is invoked through Harmony's EquipmentTab.Show wrapper/delegate and the
  prefix was bypassed), while LiveGearPreview's own postfix still activated
  `LiveGearPreviewContainer` during prebuild. Fix (`LiveGearPreviewCompat.cs`): Harmony prefix on
  the large non-inlined `LiveGearPreview.GearModelController.ShowForGear(ItemsPanel, EquipmentTab,
  ref bool inRaid, bool isScavScreen)`. When `ContainersPoolRuntime.GetLiveGearPreviewPrebuildPanel(tab)`
  reports the player tab is being shown by TSB's prebuild (`_prebuildActive && _playerPrebuildState == 2`,
  pointer matches `_playerEquipmentTabKey`, `_itemsPanelRef` alive) and `!inRaid && !isScavScreen`,
  the prefix sets `inRaid = true` (scav transfer unaffected). Verified log line:
  `compat: LiveGearPreview prebuild ShowForGear forced inRaid=true (raid-mode preview, avoids
  first-open reload)`.
- Conflict 2 - fast-show open left the preview suspended: TSB's kept close skips
  `InventoryScreen.Close`, but Harmony still runs LiveGearPreview's close postfix, which calls
  `CleanupForItemsPanel` -> `SuspendForClose` (CacheInRaid true, default) or `Cleanup` -> `HideView`
  (preview camera disabled, container inactive, vanilla silhouette restored, equipment events
  unsubscribed). That cleanup is desirable while closed. However the next TSB fast-show open skips
  `InventoryScreen.Show(full)`/`EquipmentTab.Show`, so LiveGearPreview's `OnEquipmentTabShow` postfix
  never runs and the preview stayed hidden. Fix: after a successful fast-show re-activation,
  `TryFastShowScreen` calls `LiveGearPreviewCompat.OnFastShow(_itemsPanelRef, _playerEquipmentTabRef)`,
  which invokes `LiveGearPreview.Plugin.ShowGearModel(panel, tab, inRaid: true, isScavScreen: false)`
  via reflection (mirroring LiveGearPreview's postfix; LiveGearPreview itself applies its
  Enabled/ShowInRaid/profile/cached-model checks). Verified log:
  `compat: LiveGearPreview preview re-shown after TSB fast-show (ShowGearModel invoked)`;
  `GameObject.SetActive[LiveGearPreviewContainer, True]` ~1.13-1.17 ms on each fast reopen.
- Gear <-> Health tab switches needed no shim: TSB skips `EquipmentTab.Hide` (moves the tab
  off-canvas) and `EquipmentTab.Show` (re-activates it), but LiveGearPreview's postfixes still run.
  Its `OnEquipmentTabHide` postfix calls `HideView` (preview hidden on Health), and its
  `OnEquipmentTabShow` postfix calls `ShowGearModel` with `inRaid=true` when returning to Gear
  (cached `sameContext` path); logs showed `LiveGearPreviewContainer` re-activation (~1.14 ms and
  0.36 ms) on both Gear returns. Corpse/loot panels remain untouched because LiveGearPreview ignores
  non-player EquipmentTabs.
- Fallback: unknown LiveGearPreview version or missing `ShowForGear`/`ShowGearModel` /
  patch exception -> `NoScreenKeep = true`, `NoPrebuild = true`: TSB disables kept-close/fast-show
  (`NoteCloseAction`, `TryKeepScreenOnClose`, `TryFastShowScreen`) and skips the off-canvas player
  prebuild (`TryStartPlayerPrebuild` sets state 4), so LiveGearPreview sees vanilla Show/Close.
  All three compat shims (`DynamicMapsCompat`, `HealthyInventoryCompat`, `LiveGearPreviewCompat`)
  are applied on the first runtime `Tick()` as well as `OnWorldStarted`.
- Verified in three profiling sessions with LiveGearPreview 1.5.0 and HealthyInventory 2.1.1
  installed (DynamicMaps absent; all fix hooks `ok`; no TSB/HealthyInventory/LiveGearPreview errors,
  only standard EFT `FirearmsAnimator.SetBoltCatch` NREs at raid end):
  - Session 1 (build 51CDF2B1, old `OnEquipmentTabShow` prefix inactive): 4 open/close cycles,
    preview visible with perimeter slots, dragging weapons to another slot updated the preview, no
    user-reported issues. Deploy prebuild window 29.9 ms (+20.5), fast opens 12.0-16.0 ms
    (+4.9-8.4), closes 11.0-11.7 ms (+2.6-3.8). Log showed no prebuild shim line.
  - Session 2 (build 51CDF2B1): two Gear -> Health -> Gear round trips; HealthyInventory logged
    combined off / Health vanilla / Gear combined each time, LiveGearPreview container re-activated
    1.14 ms and 0.36 ms; user confirmed both preview and right health column returned. Deploy
    prebuild 83.4 ms (+74.3), fast open 12.5 ms (+4.9), tab-switch windows 11.1-17.2 ms
    (+2.6-8.6), closes 11.0-13.1 ms (+2.2-4.2).
  - Session 3 (build C8CBDEB2 with `ShowForGear` prefix): prebuild shim log fired at f=2812
    (`ShowForGear` during deploy, sync `UpdateEquipment` 47.5 ms). Open/close cycles plus
    Gear <-> Health <-> Gear round trips; user reported no behavioral issues, preview drag/move
    worked, all UI restored, but the first inventory open felt harder than without LiveGearPreview
    while all subsequent reopens were smooth.
- Known issue - LiveGearPreview first-open / preview bring-up stutter (session 3,
  `events-20261230-200128-195.jsonl`, 27 inventory events, baseline ~8.7-9.2 ms; deltas =
  worstFrameMs - baselineFrameMs):
  - Deploy prebuild (event f=2812): `ItemsPanel.UpdateEquipment` call 45.921 ms (TSB log: sync
    47.5 ms, UpdateEquipment finished in 96 ms), worst window 85.396 ms at f=2813 (baseline 9.197,
    delta +76.20; stages `ScriptRunBehaviourUpdate` 53.24 + `ScriptRunDelayedTasks` 20.32 +
    `ScriptRunBehaviourLateUpdate` 5.74 + `FinishFrameRendering` 3.49); follow-up frames 13.9,
    13.9, 5.9, 15.9 ms and f=2825 29.85 ms (`ScriptRunDelayedTasks` 21.17). Without LiveGearPreview
    (HealthyInventory-only session) the deploy prebuild window was 46.285 ms (+37.33). The same
    ~83-85 ms prebuild occurred with the old build (83.36 / +74.27), so the `ShowForGear` prefix is
    not the cause: LiveGearPreview's first `ShowForGear` preview creation adds ~36 ms of sync work
    to the one-time deploy prebuild frame.
  - Async preview-loading stalls before the first open: f=3129 wall 47.297 ms (stages:
    `FinishFrameRendering` 5.29, other listed stages <1 ms, main work low -> GPU/presentation
    stall) and f=3196 wall 51.227 ms / mainMs 46.56 (`FinishFrameRendering` 5.53 +
    `ScriptRunBehaviourUpdate` 5.08, remaining main-thread time unattributed). Both occur 5-6 s
    after deploy prebuild and ~0.6-1.7 s before the first open; no TSB hook or timing activity in
    those frames. Consistent with LiveGearPreview's async `PlayerModelView.Show`/weapon bundle
    creation and first 3D render/RenderTexture upload completing off-canvas.
  - First open window (event f=3235): `InventoryScreen.Show(controller)` 23.843 vs 8.729 (+15.11);
    `ItemsPanel.Show` worst 34.054 vs 8.732 (+25.32) - frame 3236 `ScriptRunDelayedTasks` 24.13 ms
    (EFT async continuation), frame 3237 `ScriptRunBehaviourLateUpdate` 11.30 ms; HealthyInventory
    `TabGroup.SelectTabInternal` 20.89 ms (one-time combined column build). This window is
    comparable to HealthyInventory-only (37.613 ms / +29.86) and the old build (35.949 / +27.56);
    the event window itself is not larger with the prebuild fix. The perceived harder first-open
    stutter matches the combination of the one-time deploy prebuild (85 ms, including LiveGearPreview
    preview creation), the two ~47-51 ms preview-loading GPU stalls just before opening, and the
    preview's first on-screen display, on top of HealthyInventory's column build.
  - Subsequent opens are smooth: fast reopens `InventoryScreen.Show(controller)` 11.25-12.65 ms
    (+4.01-5.29, including ~1.1 ms `LiveGearPreviewContainer` reactivation), tab-switch
    `ItemsPanel.Show` windows 10.88-16.13 ms (+2.71-7.70), plain closes 10.05-11.75 ms
    (+1.89-3.29; first close 16.274 / +7.10).
  - A clean fix needs LiveGearPreview-side staged/deferred preview loading or a first-render
    warm-up; suppressing LiveGearPreview during TSB prebuild would move its preview creation onto
    the first open and make that open worse. Accepted as a known issue for 1.9.0.

### Post-Step-3 bug fixes (release smoke test findings)
- Magazine load/unload failed after TSB kept close - `Next process is locked.`
  - Release smoke test (all three compat mods installed: DynamicMaps 1.4.1, HealthyInventory
    2.1.1, LiveGearPreview 1.5.0) reported being unable to fill a magazine after several inventory
    opens/closes. Profiling reproduction: sixth open -> right-click magazine -> Unload -> red toast
    `Next process is locked.`; TSB itself logged no exception, and the game log showed repeated
    `Perform LOAD/UNLOAD with speed (...)` lines from the failed attempts (`LoadMagazine.MoveNext` /
    `UnloadMagazine.MoveNext` print that line before calling `WaitForProcess()`).
  - Root cause: `PlayerInventoryController._nextProcessLocked` (field offset 0x188). The constructor
    sets it `true`; `InventoryScreen.Show(full)` writes it `false` (x64 at 0x18158D968:
    `mov [r8+188h], r15b`, guarded by controller is `PlayerInventoryController`); vanilla
    `InventoryScreen.Close()` writes it `true` (x64 at 0x1815917FB: `mov byte [rdx+188h], 1`).
    TSB's kept close correctly mirrored Close's `SetNextProcessLocked(true)`, but the fast-show open
    skips `Show(full)` and did not mirror the `false` write. `LoadMagazine`/`UnloadMagazine` call
    `WaitForProcess()`, which returns `FailedResult("Next process is locked.")` whenever
    `_nextProcessLocked != 0`; so every magazine load/unload after a kept close + fast reopen failed
    until a full `Show(full)` (or a reopen path that ran it) cleared the flag. Other drag/drop
    interactions do not use `WaitForProcess`, which is why only magazines were affected.
  - Fix (commit `b19a8d6`): `TryFastShowScreen` eligible branch now calls
    `((PlayerInventoryController)inventoryController).SetNextProcessLocked(false)` alongside the
    other Show(full) ref copies; profiling logs once
    `keep-alive: PlayerInventoryController.SetNextProcessLocked(false) mirrored on fast-show`.
  - Verified in profiling raid: log line fired; user confirmed right-click magazine Unload and
    loading ammo (drag loose ammo onto magazine / right-click load) work after fast-show and after
    Gear -> Health -> Gear, with no `Next process is locked.` toast; later full-match run also clean.
- Searchable container first search occasionally showed only one item until reopened
  - User report after the magazine fix: opened a container, search completed, only one of two items
    was visible; exiting and reopening the container showed both normally.
  - Reproduction log (`events-20261230-202926-702.jsonl`): first searchable container was a
    `Wooden crate` / `lc_crate_weapon_wood` (template `578f87ad245977356274f2cc`, opened f=17002).
    Search completed at f=17247; `GridView.CreateItemView` took 1.03 ms for the first item, then
    Il2CppInterop logged an exception during the loop:
    `System.InvalidOperationException: Collection was modified; enumeration operation may not execute.`
    at `System.Collections.Generic.List<Item>.Enumerator.MoveNext()` -> `EFT.UI.DragAndDrop.GridView.PrepareItems()`.
    `PrepareItems` (x64 at 0x183B5A0) loads `Grid.ItemCollection.ItemsList` (+0x18), enumerates it,
    filters/search-checks each item, then calls
    `GridView.CreateItemView(item, GridItemCollection.GetLocation(item), _itemUiContext, null)`.
    The exception aborted the loop after the first item's view existed, leaving the second item
    without a view until reopening ran `PrepareItems` again (search already finished) and created both.
    TSB's deferral scope was not active (no `defer:` log), TSB hooks were not in the stack, and no
    TSB error was logged.
  - Follow-up profiling runs with diagnostics (`prepare-enter`, `prepare-mutation`, `prepare-exception`,
    plus hooks on `Grid.PlaceItem`/`RemoveItem`/`RemoveAll`/`AddInternal`/`RemoveInternal` and
    `GridItemCollection.Add`/`Remove`): next run opened a Jacket first (1 item) and later containers
    with 1/2/3 items - all clean; a wooden-crate-only run had counts 1, 1, 3 - all clean; full-match
    run had 91 `PrepareItems` entries with counts 1-4 - all clean. The only `prepare-mutation` lines
    were `Grid.RemoveInternal(sim=True)` simulations during `PrepareItems` (simulation checks, no
    ItemsList mutation, benign). The mutator that caused the original `Collection was modified` was
    never captured; it is a rare/intermittent EFT/SPT-side condition.
  - Defensive fix (commit `b19a8d6`): a Harmony finalizer on the concrete `GridView.PrepareItems`
    (`Patches.PrepareItemsFinalizer`, registered in `Plugin.Load` as `GridView.PrepareItems repair`)
    calls `ContainersPoolRuntime.TryRepairPrepareItemsAfterException` when `__exception` is an
    `InvalidOperationException`, the tracked raid screen is alive, and a raid loot grid is active
    (`_simpleLootShown || _complexPanelShown || _lootShown || _corpseHeld`). It snapshots
    `gv.Grid.ItemCollection.ItemsList`, finds items whose id is missing from `gv.ItemViews`, and
    queues them in TSB's existing `DeferredItemViews` with `ItemUiContext = gv._itemUiContext` and
    `ItemOwner = null` (the same arguments PrepareItems passes) so `TickDeferredItemViews` creates
    the missing views on following quiet frames without reopening the container. The finalizer then
    returns `null` to suppress that exception; non-`InvalidOperationException` exceptions and
    non-loot/untracked grids are returned unchanged and propagate. Profiling logs
    `prepare-repair f=... grid=... queued=N ex=...` if the recovery ever triggers.
  - Verified in a full-match profiling run (build `A4CBD962...`, 177,152 bytes): all 115 hooks `ok`
    including `GridView.PrepareItems repair`; magazine unlock log fired; `prepare-enter` counts 1-4
    across all opened containers; no `GridView.PrepareItems` exception, no `prepare-repair` needed,
    no TSB/HI/LGP/DynamicMaps errors; user reported no issues whatsoever. The repair path stayed
    dormant on the normal path; failure-path recovery is statically audited but was not re-triggered
    in game before release.

### Final release rebuild and audit (1.9.0, after post-Step-3 fixes)
- Clean rebuild: removed `build-release`, ran `dotnet build TushonkaStutterBegone.csproj -c Release`
  (`net10.0`, deterministic, no `Profiling`): **0 warnings, 0 errors**, final artifact
  `TushonkaStutterBegone.dll` **100,352 bytes**, SHA256
  `F7497B5E9BC7E7458169ACD6B6209FA3D78F3892A9873DB2D34AEC86495FA158`.
- Full release decompilation (`ilspycmd -p`, `release-final2-decomp`) contains only:
  `Plugin`, `ModRuntime`, `Patches`, `ContainersPoolRuntime`, `DynamicMapsCompat`,
  `HealthyInventoryCompat`, `LiveGearPreviewCompat`, `HudKeepAliveRuntime` (+ assembly info).
  Profiling types `ProfilerRuntime`, `EventLogWriter`, `Models`, `Diag` and all profiler/event
  types are absent; no `Console.`/`Debug.`/`File.`/`FileStream`/`StreamWriter` calls.
- Logging: exactly one release log call, `Plugin` `log.LogInfo("Tushonka-Stutter-Begone 1.9.0
  loaded.")`; `ModRuntime.Update` calls only `ContainersPoolRuntime.Tick()`. The 5
  `[Conditional("TSB_PROFILING")]` helpers (`NoteFirstOpenContext`, `NoteError`, `LogNote`,
  `LogInfo`, `LogOnce`) have zero call sites in the release (compiler removed all compat/debug log
  calls and string arguments); `NoteFirstOpenContext`/`NoteError`/`Log*` bodies are empty/no-op and
  unreachable. Decompiled text and raw UTF-16 string scan both have 0 hits for `events-`,
  `frame_stutter`, `timing:`, `keep-alive`, `prebuild:`, `compat:`, `profile_status`, `jsonl`,
  `TSB_PROFILING`, `Profiling`, `ProfilerRuntime`, `EventLogWriter`, `Diag`, `prepare-repair`,
  `prepare-mutation`, `prepare-enter` (the only `prewarm` hits are functional identifiers/config
  key; no logging strings).
- Stopwatch references are only functional budget timing (deferral/urgent-close budget loops in
  `ContainersPoolRuntime`), 10 lines / 16 mentions, all in those budget loops.
- Config: exactly 3 binds, `General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs`; no
  `Profiling` section.
- Metadata: `AssemblyVersion`/`AssemblyFileVersion` `1.9.0.0`, `AssemblyInformationalVersion`
  `1.9.0`, Product `Tushonka-Stutter-Begone`, Company `CrowsAndMoonlight`, Description, Copyright
  MIT, `AssemblyMetadata` RepositoryUrl/SourceCode
  `https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone`, License `MIT`.
- Compat/fix additions are reflection/strings only (no compile-time references to DynamicMaps,
  HealthyInventory or LiveGearPreview): functional strings kept for
  `DynamicMaps.UI.Components.MapPeekComponent.Update`, `HealthyInventory.HealthColumn.Refresh`/`.End`,
  `HealthyInventory.InPlaceHealth.Untrack`, `HealthyInventory.Plugin.Enabled`,
  `LiveGearPreview.GearModelController.ShowForGear`, `LiveGearPreview.Plugin.ShowGearModel`, and
  Harmony ids `com.crowsandmoonlight.tushonkastutterbegone.{dynamicmaps,healthyinventory,livegearpreview}`.
  Functional finalizer `PrepareItemsFinalizer` and `SetNextProcessLocked(false)` fast-show mirror are
  present in release; all hook targets remain concrete non-generic methods, no generic methods and
  no async `MoveNext` methods are patched.
- Final verification: deployed to `C:\SPT\BepInEx\Plugins\Tushonka-Stutter-Begone\TushonkaStutterBegone.dll`
  (100,352 bytes, SHA256 `F7497B5E9BC7E7458169ACD6B6209FA3D78F3892A9873DB2D34AEC86495FA158`) and
  tested in a full-release run with DynamicMaps 1.4.1 + HealthyInventory 2.1.1 + LiveGearPreview
  1.5.0 installed. User reported no issues, everything as expected (magazine load/unload, multiple
  container looting, open/close cycles, Gear <-> Health). Release log (`LogOutput.log`, 1361 lines)
  contained only `Loading [Tushonka-Stutter-Begone 1.9.0]` and `Tushonka-Stutter-Begone 1.9.0
  loaded.` from TSB (no compat/profiling lines); no new `events-*.jsonl` was created (newest event
  file remained the earlier profiling run `events-20261230-210143-895.jsonl`); only standard EFT
  exit-time noise (`FirearmsAnimator.SetBoltCatch` NREs in `Player.OnDestroy`, missing `Voice`
  asset). The config file still had a leftover `[Profiling]` section from profiling builds, which the
  release ignores and does not create; it was removed after the run so the config now contains only
  the 3 release keys (`General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs`). Deployed DLL
  hash matched the final artifact.

### v1.9.1 fixes: raid-to-raid / hideout transitions and stale corpse UI
- Reports after 1.9.0:
  - Missing HUD elements (quick select, health, stance, walk speed, crouch indicator, interaction dot, interact menu) after exiting a raid and loading a second raid or the hideout; duplicated inventory screen.
  - "If you look close enough at a container inventory, you will usually see a corpse inventory from a previous raid still open but inaccessible. When you open another corpse inventory both bodies are lootable, but the backpack on the new corpse is inaccessible."
  - "My inventory was empty at the beginning of the raid, and looting bodies the first time doesn't show their guns / gears until all of the loot has been searched on the body."
- Root causes:
  - `HudKeepAliveRuntime` hid the shared persistent `EftBattleUIScreen` by moving it +100000 off-canvas; if the raid ended while that state was active, world start (`Reset`) cleared `_hudMoved` without restoring the position. The same `EftBattleUIScreen` serves `RaidBattleUIScreenController` and `HideoutBattleUIScreenController`, so the HUD root stayed off-canvas in the hideout / next raid.
  - `ResetPlayerState` (old) only called `RestoreMovedScreenIfNeeded` / `RestoreItemsPanelIfNeeded` / `RestoreMovedEquipmentTabIfNeeded` / `RestoreAuxPanelsIfNeeded` / `RestoreComplexPanelIfNeeded` (moving roots back on-canvas and leaving them active) and then cleared the refs. Persistent `InventoryScreen` / `ItemsPanel` / player `EquipmentTab` / `ContainersPanel` stayed active and configured; the next world reused a still-open player `ContainersPanel` (`IsOpenContainersPanel` true, `_playerPanelKey` re-tracked -> `TrySkipPlayerContainersShow` skipped the Show) giving stale/empty player grids.
  - Held/prewarmed corpse UI: the held `ComplexStashPanel` moved off-canvas was restored on-canvas without cleanup/deactivation, and TSB's `EquipmentTab` clone stayed parented under `_lootPanel`. In the next raid vanilla `ComplexStashPanel.Show` instantiated a second clone; TSB's fast-show then called `tab.transform.SetAsFirstSibling()` on its tracked clone, placing it behind the stale clone in the hierarchy. The stale clone stayed visible and intercepted clicks (old body lootable, new backpack blocked).
  - Deferral diagnostics for the morningbullet report: added logs for dropped/cancelled deferred queues and slot-icon skip reasons (`defer: clear dropped pending views=… slotIcons=…`, `defer: SlotView.Close cancelled N pending slot icon(s)`, `defer: queued slot icon dropped (slot item changed/removed | slot view closed)`); no drops/cancellations occurred in validation runs.
- Fix (commit for 1.9.1):
  - `ContainersPoolRuntime`:
    - `_worldEnding` sticky guard (set by cleanup, cleared on next `GameWorld.OnGameStarted`); all keep/intercept predicates and deferral/pool take paths bail to the vanilla result while it is set, and `Tick` returns early while `_worldEnding` (no tracking/prewarm/deferred work in menus/hideout).
    - `ResetPlayerStateInternal(reason)` = cleanup + `ClearTrackedState()`; `CleanupRaidUiForReset` cancels transient scopes, restores all off-canvas roots, then:
      - `TearDownCorpseUiForReset`: detaches the corpse `ContainersPanel` views to the shared pool closed (`DetachViewsToPoolClosed`), runs vanilla `ComplexStashPanel.Close()` + `UnConfigure()` (nulls bound refs), explicitly destroys the current/tracked `EquipmentTab` clone if `Close` did not, nulls `_equipmentPanel` and runs `DestroyStaleCorpseTabs(panel, null, …)` over `_lootPanel` children (skips `_equipmentPanelSource` and the player tab).
      - `ClosePlayerUiForReset`: closes the deploy prebuilt `MainQuestUnreadWarning`, detaches player `ContainersPanel` views to the pool closed, runs vanilla `ItemsPanel.Close()` (UI.Dispose closes registered EquipmentTab/ContainersPanel/health panels/Quick Use/SimpleStash/ComplexStash), then defensively `Hide()` + `Close()` the player `EquipmentTab`, closes any remaining player ContainersPanel/health panels/QuickAccess/SimpleStashPanel/ComplexStashPanel, stops the raid screen's show/hide coroutines, disposes its UI, clears screen data fields (`_backEndSession`, `_insurance`, `_profile`, `_inventoryController`, `_healthController`, `_questController`, `_achievementsController`, `_prestigeController`, `_lootItem`) and deactivates the root.
      - `ClosePendingPoolViewsForReset`: closes free pooled slot views that were still pending deferred close and removes dead entries; `ClearTrackedState` clears grid/gridview pools, deferred queues, parked kills, pending close, prewarm queues/panels and every tracking field.
    - `DestroyStaleCorpseTabs` also runs in `OnComplexStashShowFinished` (destroys previously tracked clone if the panel/tab changed, then sweeps orphans) and in `TryFastComplexStashShow` before `SetAsFirstSibling`.
    - Triggers (patch-free):
      - `Tick` watchdog: if tracked `_worldRef` is dead (`Pointer == 0` / `m_CachedPtr == 0`) call `OnWorldEnding(null, "world-lost")`; `HudKeepAliveRuntime.Tick()` does the same for the HUD.
      - `GameWorld.OnGameStarted` postfix (`Patches.WorldStartedPostfix`): `ResetPlayerStateInternal("world-start")` then re-arms the new world; `HudKeepAliveRuntime.OnWorldStarted` restores/deactivates any leftover HUD and arms the new world.
      - `NoteRaidController` (non-raid `InventoryScreen.Show(controller)`, e.g. hideout/lobby inventory): if `HasTrackedRaidState()` -> `ResetPlayerStateInternal("non-raid-screen")`.
      - `ResetPlayerStateInternal` also calls `HudKeepAliveRuntime.OnRaidScopeReset(reason)` (restore/deactivate HUD, disarm until next raid world).
  - `HudKeepAliveRuntime`: `_worldEnding` guard; `RestoreHudForWorldEnd` restores `_hudHomeLocalPos` and deactivates the HUD root (mirrors the skipped `HideGameObject`); `OnWorldStarted` + `Tick` watchdog + `OnRaidScopeReset`.
  - `TickScreenWarm` requires `_worldRef != null` and no `_worldEnding`.
  - Tried first: a Harmony prefix on `GameWorld.Dispose`. Launch crashed with CoreCLR `Fatal error. Internal CLR error. (0x80131506)` at `System.Reflection.Emit.DynamicResolver+DestroyScout.Finalize()`; it was later proven to be a **corrupted SPT install** (see below; the crash also happened with TSB fully removed, during SPT's own plugin loading), but TSB still does not patch `GameWorld.Dispose` because LiveGearPreview 1.5.0 already patches that concrete method; the watchdog/OnGameStarted/non-raid triggers are patch-free.
- Diagnostic build mode: `-p:Diagnostic=true` defines `TSB_DIAG`, excludes `ProfilerRuntime.cs`, `EventLogWriter.cs`, `Models.cs`, `Diag.cs` and the Diz.Jobs/RenderStack references, keeps `LogNote`/`LogInfo`/`LogOnce`/`NoteError` emitted to `LogOutput.log` (`[Conditional("TSB_PROFILING")]` + `[Conditional("TSB_DIAG")]`), version `1.9.1-diag`, 3 config keys, no `events-*.jsonl`. Release (`1.9.1`) compiles all helpers to empty no-ops.
- Install corruption episode / test-methodology lessons:
  - Launch crash `EscapeFromTarkov.exe - System Error: Exception Processing Message 0xc0000005` / `Fatal error. Internal CLR error. (0x80131506) at System.Reflection.Emit.DynamicResolver+DestroyScout.Finalize() at System.GC.RunFinalizers()` appeared with the first 1.9.1-dev build. Windows .NET Runtime event log showed the same CoreCLR fault (same offset `+0xF9022`) had already happened on earlier dev builds (12-29 12:24, 12-30 13:35/13:36/22:07/22:08). It persisted with the logging-only diag build and finally with TSB completely removed (crashed during SPTushonka plugin loading, LogOutput only 3.5 KB, no TSB loaded). A clean SPT 5.0.1 reinstall fixed it; the later all-mods and TSB-only validation runs were clean.
  - BepInEx scans plugin DLLs recursively: renaming a plugin folder to `*.disabled` inside `BepInEx\plugins` does NOT disable it; the DLL must be moved outside `plugins`. The first "TSB disabled" A/B launch still loaded TSB 1.9.1-diag (caught from LogOutput) and was invalid.
  - After the clean reinstall the SPT server `SPT_Runtime\user\mods` folder was empty (0 server mods), so the first all-mods diag run had DynamicMaps client without its server mod (`/dynamicmaps/load` UNHANDLED). That run was discarded after DynamicMaps server mod was reinstalled; the official all-mods run below loaded `/dynamicmaps/load` and `Loaded server config`.
- Validation (diag build `8DEC21DC…`, ErrorLog.log 0 bytes in both):
  - All mods (DynamicMaps 1.4.1 + HealthyInventory 2.1.1 + LiveGearPreview 1.5.0), long run 2 raids (Customs, Ground Zero) + hideout, 3460 log lines: `raid UI reset (non-raid-screen, hadState=True)` ×2 each followed by `hud: raid HUD keep-alive state restored/deactivated (non-raid-screen)` + `corpse UI reset for world change (non-raid-screen): vanilla close + clone teardown (held=True, prewarmed=True)` + `raid InventoryScreen reset (non-raid-screen, kept=True, moved=False, active=False)`, then HealthyInventory's lobby layout; `world start` ×2 (second with `hadState=False`, prewarm `pool=25`, 0 new slot views); 7 other-corpse teardowns, 5 held reuses, 5 search-in-progress vanilla closes, 1 Gear↔Health keep with corpse panel open; `compat: DynamicMaps/LiveGearPreview/HealthyInventory …` shims fired as expected; DynamicMaps loaded server config and maps for both raids; no `err-`/failed hooks/`stale corpse`/`defer: clear dropped`/`cancelled`; user: "no issues at all to report, everything went as normal".
  - TSB only (HealthyInventory/LiveGearPreview/DynamicMaps client plugins moved out of `plugins`), 3 raids + hideout, 3635 log lines: `compat: … not installed` ×3; 3× (`world start`, then `raid UI reset (non-raid-screen, hadState=True)` + `hud: … (non-raid-screen)` + `corpse UI reset … (held=True, prewarmed=True)` + `raid InventoryScreen reset (kept=True, active=False)`), 3 search-in-progress closes, 3 other-corpse teardowns, 1 held reuse, Gear↔Health keep, and the HI-absent health panel keep path (`player InventoryScreenHealthPanel hidden off-canvas instead of Close` + `Show skipped`); no errors; user: "even did a third raid, haven't noticed any issues".
  - Log noted that in practice the raid `GameWorld` object was not observed dead before the hideout loaded, so the HUD was initially restored only at the next raid's `world-start`; `HudKeepAliveRuntime.OnRaidScopeReset` was added to the reset path so the HUD is restored/deactivated at the non-raid-screen cleanup (confirmed in the two validation runs above).
- 1.9.1 release build/audit: clean `dotnet build -c Release` 0 warnings/0 errors, **107,520 bytes**, SHA256 `903C4DCBE39180BAB65A4A635E7C29E1A6E652B92ABA3F798CDA750BC5495882`; decompilation contains only `Plugin`, `ModRuntime`, `Patches`, `ContainersPoolRuntime`, `DynamicMapsCompat`, `HealthyInventoryCompat`, `LiveGearPreviewCompat`, `HudKeepAliveRuntime`; 39 `TryPatch` hooks + `GridView.PrepareItems` finalizer (no `GameWorld.Dispose`); single log call `Tushonka-Stutter-Begone 1.9.1 loaded.`; 3 config binds (`General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs`); metadata 1.9.1 (1.9.1.0); logging helpers empty no-ops with `[Conditional("TSB_PROFILING")]`/`[Conditional("TSB_DIAG")]`; no diagnostic strings in decompiled text or binary scan (`world ending`, `raid UI reset`, `corpse UI reset`, `stale corpse`, `defer:`, `keep-alive:`, `prewarm:`, `prebuild:`, `compat:`, `timing:`, `events-` all absent); `Stopwatch` only in the 16 functional budget-timing mentions; compat plugins by reflection/string only; `ModRuntime.Update` calls `HudKeepAliveRuntime.Tick()` + `ContainersPoolRuntime.Tick()`.
- 1.9.1 final release smoke test (all mods installed: DynamicMaps 1.4.1 with server mod `/dynamicmaps/load` success + `Loaded server config`, HealthyInventory 2.1.1, LiveGearPreview 1.5.0; TSB 1.9.1 release DLL deployed, hash matched artifact): user reported everything went well, no issues. `LogOutput.log` 3,029 lines, 327,021 bytes: TSB lines only `Loading [Tushonka-Stutter-Begone 1.9.1]`, the two standard Il2CppInterop inline/share-body warnings (`UIElement.Close`, `GameObject.get_activeSelf`), and `Tushonka-Stutter-Begone 1.9.1 loaded.`; no compat/keep-alive/defer/event strings, `ErrorLog.log` 0 bytes, no `events-*.jsonl` present/created, config 3 `General` keys (`DeferredBudgetMs=0.5`). Deployed DLL 107,520 bytes, SHA256 `903C4DCBE39180BAB65A4A635E7C29E1A6E652B92ABA3F798CDA750BC5495882`.
- 1.9.1 dev/profiling pre-release (`-p:Profiling=true`, `1.9.1-dev`, same source): 189,440 bytes, SHA256 `430D68F17144ADDE449F9128E90340E632FF1E557AA9FF8C63CA5262158E6EAD`; adds `Profiling\Enabled`, JSONL event log and Diag instrumentation hooks (not gameplay-validated as a profiling build on the clean install; same fix/cleanup code as the validated release and diag builds).
- 1.9.1 release artifacts: `Tushonka-Stutter-Begone-1.9.1.zip` **58,847 bytes**, SHA256 `696F61316CE478C1E15E4AB975C7C7D8BFE5002F5F9B0448A90C1F00E279B849` (`BepInEx/plugins/Tushonka-Stutter-Begone/TushonkaStutterBegone.dll`, `LICENSE`, `README.md`); `Tushonka-Stutter-Begone-1.9.1-dev.zip` **86,882 bytes**, SHA256 `3B892F331A3430DF770B556C41D2D7DC67CD35A2BC84ADEB4974B76A4D368910` (same + `DEV-README.txt`, dev DLL 189,440 bytes).

### v1.9.2 fix: hideout / shooting-range HUD (persistent battle screen controller guard)
- Report (maxed-hideout profile): after a raid, going directly from the hideout into the shooting range showed a wrong HUD on first entry; walking out and back in made it work. Hideout itself was fine; direct hideout entry (no raid) was fine.
- Mechanism: the persistent `EftBattleUIScreen` is driven by `RaidBattleUIScreenController` in raids and by `HideoutBattleUIScreenController` in the hideout. In the shooting range the hideout controller toggles the raid-like panels via `OnShootingRangeStatus(bool)` → `BattleUIScreen.UpdatePanelsVisibility(status)` (`AllowQuickPanel/AllowHealthPanel/AllowStancePanel` return `_shootingRangeStatus`). After a raid, TSB's HUD keep-alive had hidden the HUD root off-canvas on the last raid hide (`_hudMoved = true`, `localX = 100000`). On the first hideout HUD show after the raid (logged at f=16246), the raid world was already dead (`worldAlive=False`) while the screen was the **same** `EftBattleUIScreen` instance now driven by `HideoutBattleUIScreenController` (`ctrl=HideoutBattleUIScreenController`, `moved=True`, `localX=100000`). The 1.9.1 `TryKeepOnShow` bailed at `!RaidWorldAlive()` and returned false **without restoring the off-canvas position** (only `Tick`'s watchdog / `RestoreHudForWorldEnd` did that, deactivating the root after vanilla `ShowGameObject` had already run on the still-off-canvas root). The hideout HUD therefore appeared with the root off-canvas/deactivated until a later hide/show cycle (walking out of the range and back in) fixed it. The hideout HUD show/hide calls arrive through the same `UIScreen.ShowGameObject`/`HideGameObject` hooks, so TSB could intercept them while armed with stale raid state.
- Fix:
  - `HudKeepAliveRuntime.IsRaidController(EftBattleUIScreen)` checks `screen._controller is EftBattleUIScreen.RaidBattleUIScreenController` (compile-time type check, no string literal; `_controller` is the `BattleUIScreen<TController,TScreenType>` field). Only a raid controller + alive tracked raid world may be kept off-canvas.
  - `TryKeepOnHide`/`TryKeepOnShow` check the controller **before** the world-alive check. For `HideoutBattleUIScreenController` or any unknown/null controller they call `ContainersPoolRuntime.OnNonRaidHudScreen(reason)`: if any raid-scope state is still tracked -> full `ResetPlayerStateInternal(reason)` (restores/deactivates the HUD root, vanilla-closes kept raid screen/ItemsPanel/player panels, tears down held/prewarmed corpse UI, clears state), else `HudKeepAliveRuntime.OnRaidScopeReset(reason)` (restores/disarms HUD); then they return false so vanilla `HideGameObject`/`ShowGameObject` run on the restored root. Logged as `non-raid-hud-show` / `non-raid-hud-hide`.
  - `HudKeepAliveRuntime.LogState` (diagnostics only, `[Conditional("TSB_PROFILING")]`/`[Conditional("TSB_DIAG")]`; body `#if TSB_PROFILING || TSB_DIAG`, empty no-op in release) logs `hide enter`/`show enter`/decisions with `worldAlive`, `moved`, `keySet`, `refAlive`, `activeSelf`, `activeInHierarchy`, `localX`, `alpha`, `ctrl`, `screenAlive`; calls added in `Tick`, `OnRaidScopeReset`, `OnWorldStarted`, `TryKeepOnHide`, `TryKeepOnShow`. Diagnostic builds also patch `HideoutBattleUIScreenController.OnShootingRangeStatus(bool)` with a postfix (`Patches.HideoutShootingRangeStatusPostfix`) that calls `LogState`; release excludes that hook.
- Validation (`1.9.2-diag` D2EE290D…, all mods present, two raids + hideout + shooting range; ErrorLog 0 bytes):
  - First hideout HUD show after raid 1: `hud: show enter f=16246 … worldAlive=False moved=True … localX=100000 … ctrl=HideoutBattleUIScreenController` → `hud: show: non-raid controller … -> raid-scope reset + vanilla show` → `hud: non-raid battle HUD (non-raid-hud-show): resetting leftover raid scope` → `world: raid UI reset (non-raid-hud-show, enabled=True, hadState=True)` → `hud: raid HUD keep-alive state restored/deactivated (non-raid-hud-show)` → `corpse: corpse UI reset for world change (non-raid-hud-show): vanilla close + clone teardown (held=False, prewarmed=True)` → `world: raid InventoryScreen reset (non-raid-hud-show, kept=True, moved=False, active=False)`; same clean reset after raid 2 (`non-raid-hud-show` at f=30150).
  - `HideoutBattleUIScreenController.OnShootingRangeStatus(True/False)` ×2 each logged with TSB disarmed (`ending=True`); in-raid HUD keep hide/show still worked with `ctrl=RaidBattleUIScreenController` (`hide -> off-canvas`, `show -> restored on-canvas`), `BattleUIScreen` panels and inventory/corpse flows worked; no errors/stale clones/defer drops. User confirmed the shooting-range HUD works on first entry.
- Release 1.9.2 build/audit (`-p:Release`): 0 warnings/0 errors, **108,032 bytes**, SHA256 `E2090C92E951551EBEDC21C08AC97ED9F6A083C79328DA7417985CC05381D190`; decompilation contains only the same 8 types; 39 `TryPatch` hooks + `GridView.PrepareItems` finalizer (no `GameWorld.Dispose` patch); diagnostic `OnShootingRangeStatus` hook absent (`HideoutShootingRangeStatusPostfix` not compiled) and `LogState` body empty; `IsRaidController` present as `controller is RaidBattleUIScreenController`; one log call `Tushonka-Stutter-Begone 1.9.2 loaded.`; 3 config binds; metadata 1.9.2 (1.9.2.0); conditional helpers `[Conditional("TSB_PROFILING")]`/`[Conditional("TSB_DIAG")]`; no diagnostic strings in decompiled text or binary scan (`world ending`, `raid UI reset`, `corpse UI reset`, `stale corpse`, `defer:`, `keep-alive:`, `prewarm:`, `prebuild:`, `compat:`, `timing:`, `events-`, `show enter`, `non-raid controller`, `OnShootingRangeStatus` all absent; only the Conditional attribute names `TSB_PROFILING`/`TSB_DIAG` appear as metadata blobs as before); `Stopwatch` only in the 16 functional budget-timing mentions.
- Release 1.9.2 smoke test (all mods: DynamicMaps 1.4.1 + server mod `/dynamicmaps/load` success + `Loaded server config`, HealthyInventory 2.1.1, LiveGearPreview 1.5.0; deployed DLL hash matched artifact): raid → hideout → shooting range directly + inventory/corpse flows; user reported no issues. `LogOutput.log` 2,285 lines / 254,699 bytes: TSB lines only `Loading [Tushonka-Stutter-Begone 1.9.2]`, the two standard Il2CppInterop warnings (`UIElement.Close` share-body, `get_activeSelf` inlined), `Registered mono type … ModRuntime`, `Tushonka-Stutter-Begone 1.9.2 loaded.`; no compat/keep-alive/defer/diag lines; `ErrorLog.log` 0 bytes; no `events-*.jsonl` present/created; config 3 `General` keys (`DeferredBudgetMs=0.5`); deployed DLL 108,032 bytes SHA256 `E2090C92…D190`.
- 1.9.2 dev/profiling build (`-p:Profiling=true`, `1.9.2-dev`, same source): 194,048 bytes, SHA256 `B39D5246B5BB25658894536FD4A7F933B0F1F3DF3C5599BDB856CBC1E2F6E9C2`.
- 1.9.2 release artifacts: `Tushonka-Stutter-Begone-1.9.2.zip` **60,311 bytes**, SHA256 `B00D566D0605EB0E43927C5FA834EC0A3B054A5D05A62D344C636563DE9C8075`; `Tushonka-Stutter-Begone-1.9.2-dev.zip` **89,582 bytes**, SHA256 `BDC085C69D2667589C354CE5251B5ADA0E30505E76F94E59C6B2E19E39A54336`.

### v1.9.3 reliability safeguards
- Goal: make TSB fail closed on game updates and stay out of the way when anything goes wrong, without changing normal-path performance or the release footprint (still 8 types, one log call, 3 `General` config keys, no debug strings/file output).
- **Fail-closed keep-alive hook gate:** `Plugin.Load()` computes `keepHooksOk` from all `statuses` except `GridView.PrepareItems repair` (independent finalizer safety net) and `GameObject.get_activeSelf` (own `EnableItemsPanelKeepActive` gate) -> 38 prerequisite hooks; calls `ContainersPoolRuntime.EnableKeepAlive(keepHooksOk)` and `HudKeepAliveRuntime.SetHooksOk(keepHooksOk)`. `KeepReady = _enabled && _keepHooksOk && !_keepSuspended`. Every keep/fast-show/skip function's guard now uses `!KeepReady` (plus its circuit-breaker check), prewarm scheduling (`OnWorldStarted`, `TickScreenWarm`) uses `KeepReady`; pooling/deferral keep their existing per-feature gates and `_enabled`. HUD keep (`TryKeepOnHide`/`TryKeepOnShow`) checks `_hooksOk && KeepOptimizationsAllowed && !ErrorsTripped(...)`; if disabled while `_hudMoved`, it restores `_hudHomeLocalPos` before letting vanilla `HideGameObject`/`ShowGameObject` run (never shows an off-canvas HUD root).
- **Exception boundaries:** `ModRuntime.Update`, `Patches.WorldStartedPostfix`, `ContainersPoolRuntime.OnWorldStarted` (wrapper), `OnNonRaidHudScreen`, and the previously unguarded patch entry points (`ContainersInstantiatePrefix/Postfix`, `EquipmentTabShowPostfix`, `QuickAccessShowPostfix`, `HealthParametersShowPostfix`, `HealthPanelShowPostfix`) wrap their bodies in try/catch that logs via the diag-only `LogError`. No suppressing Harmony finalizers are added (the profiling finalizer only records; EFT's own exceptions are never swallowed).
- **Circuit breaker (silent in release):** `GuardFeature` enum (nested in `ContainersPoolRuntime`, 38 ids: `DecideKeep`, `ItemsFakeClose`, `PrebuildWarningSkip/Close`, `TabSelection`, `TrySwitchTab`, Quick*, Health*, `KeepScreenClose`, `FastShow`, `KeepScreenHide/Show`, `ItemsOpenRequest`, Containers*, `CorpseContainersKeep`, Simple*, Complex*, Equipment*, `HudKeepHide/Show`); arrays `FeatureErrorCounts`/`FeatureTripped`. Non-conditional `NoteError(GuardFeature, Exception)` increments counters and logs only under `#if TSB_PROFILING || TSB_DIAG` (`err-<Feature>` once); 3 failures in a feature mark it tripped and set `_suspendResetPending` (unless `_worldEnding`); 20 failures in one raid set `_keepSuspended`. On the next `Tick`, `_suspendResetPending` runs `ResetPlayerStateInternal("circuit-breaker")` (restores all off-canvas roots, vanilla-closes kept UI/corpse UI, clears state) so no half-moved state remains; tripped/hung flags reset on `OnWorldStarted` and `Initialize`. Existing string-context logging calls were renamed `LogError(string, Exception)` and stay `[Conditional]` (diag-only). Initial variant used string keys in a non-conditional `NoteError`, which put context strings (`prepare-repair`, etc.) into the release binary; the new audit caught it, replaced with enum ids so release has only integer counting and no strings.
- **NaN/Infinity sanitize:** `_deferredItemViewBudgetMs = double.IsFinite(deferredBudgetMs) ? Math.Clamp(deferredBudgetMs, 0.2, 5.0) : DefaultDeferredItemViewBudgetMs` (a NaN budget made `elapsed >= budget` false, draining every deferred item view in one frame).
- **State-integrity sweep:** `SweepDeadTrackedObjects()` runs in `Tick` only when a relevant flag is set; checks `IsScreenAlive`/`IsPanelAlive`/`IsAliveTab`/`IsAliveComp` on the tracked roots and clears/flushes dead state: dead kept screen -> `FlushKeptScreen("dead-sweep")`, dead moved screen/ItemsPanel/EquipmentTab/health panels/complex panel -> clear moved flag + home pos, dead prewarmed screen -> `RestoreScreenWarmIfNeeded()`, dead tracked corpse panel while held/tracked -> `TearDownCorpseUiForReset("dead-sweep")`, dead tracked player EquipmentTab -> clear alive flag.
- **Diag-only Harmony conflict report:** compiled only under `#if TSB_PROFILING || TSB_DIAG`; `LogForeignHarmonyOwners()` called once in `OnWorldStartedInternal` after `DynamicMapsCompat/HealthyInventoryCompat/LiveGearPreviewCompat.EnsureApplied()`. Iterates `Harmony.GetAllPatchedMethods()`, `Harmony.GetPatchInfo(method)`, recognizes TSB's main + compat Harmony ids (`.dynamicmaps`, `.healthyinventory`, `.livegearpreview`) and logs `compat: harmony shared target <Type.Method>: other owners = …` for each method also owned by another mod, then `compat: harmony conflict report: N TSB target(s) also patched by other mods`.
- **Release audit tooling + build guard:** `tools/audit-release.ps1` (PowerShell 5.1 compatible; uses `ilspycmd` from `-IlSpyCmd`/`$env:ILSPYCMD`/PATH; 13 checks: expected/extra types, forbidden profiler/diag types & hooks, exactly one log/file/console call, loaded message, exactly 3 `General` binds, no `"Profiling"` bind, release PluginVersion + assembly informational version match + optional `-ExpectedVersion`, no diagnostic phrase in decompiled text, `Diag` only in `System.Diagnostics`, raw UTF-8 + UTF-16LE binary scan). Tested: release PASS (13/13), `1.9.3-diag` FAIL (6/13), `1.9.3-dev` FAIL. csproj target `TSBValidateBuildMode` errors when `Profiling=true` and `Diagnostic=true` are combined (verified: build fails with the message). Version bump 1.9.2 -> 1.9.3 (`PluginVersion` `1.9.3`/`1.9.3-diag`/`1.9.3-dev`, `VersionPrefix` 1.9.3).
- Validation (`1.9.3-diag` 18570E46…, all mods: DynamicMaps 1.4.1 + server mod, HealthyInventory 2.1.1, LiveGearPreview 1.5.0; two raids + hideout/shooting range; user reported no issues): `LogOutput.log` 2,772 lines / 337,104 bytes, `ErrorLog.log` 0 bytes, 253 TSB lines. `Loading [Tushonka-Stutter-Begone 1.9.3-diag]`, `hooks: keep-alive hook set -> ok`, `hud: diag hook HideoutBattleUIScreenController.OnShootingRangeStatus -> ok`, `loaded.`; both `world start (...) keepHooksOk=True` lines. Harmony report: `InventoryScreen.Show` (HealthyInventory), `InventoryScreen.Close` (LiveGearPreview, HealthyInventory), `ItemsPanel.UpdateEquipment` (HealthyInventory), `GameWorld.OnGameStarted` (`GameStartedPatch`, SPTushonka SinglePlayer), `EquipmentTab.Show`/`Hide` (LiveGearPreview); 6 shared targets total. Keep-alive normal: `hud: hide -> off-canvas` 27 + 2, `hud: show -> restored on-canvas` 27; corpse hold/teardown, Gear/Health tab-switch keep, fast-show + lock mirror, player panel reuse; `non-raid-screen` and `non-raid-hud-show` (`HideoutBattleUIScreenController`) resets of HUD/InventoryScreen/corpse UI. Zero `failed:`, zero `state sweep`, zero `circuit breaker tripped`, zero hook failures. Other `[Error]` lines in the log were unrelated game/SPT ones (missing quest id, discarded item ItemView, etc.).
- Release build/audit: 0 warnings / 0 errors, **112,128 bytes**, SHA256 `6EBDA1A586E719835B966AD6A0DD14B0CAD3CA951E77982A828E9CC928203712`; `tools/audit-release.ps1 -ExpectedVersion 1.9.3` PASS (13 checks): 8 expected types, one log call `log.LogInfo(val5)` (loaded line), 3 binds `General/DeferredBudgetMs`, `General/Enabled`, `General/Prewarm`, version `1.9.3`/`1.9.3`, no diagnostic phrases in decompiled text, no `Diag` outside `System.Diagnostics`, no diagnostic/profiling strings in UTF-8/UTF-16LE binary scan; `NoteError` decompiles to the silent per-feature counter (thresholds 3 and 20; no Log/File/Console calls).
- Release smoke test (release DLL deployed 112,128 bytes hash `6EBDA1A5…03712`; all mods installed; user: "Test done", no issues): `LogOutput.log` 1,601 lines / 170,107 bytes; TSB lines only `Loading [Tushonka-Stutter-Begone 1.9.3]`, two standard Il2CppInterop warnings (`UIElement.Close` share-body, `GameObject.get_activeSelf` inlined), `Registered mono type … ModRuntime`, `Tushonka-Stutter-Begone 1.9.3 loaded.`; no compat/keep-alive/defer/diag lines; `ErrorLog.log` 0 bytes; DynamicMaps server mod loaded (`/dynamicmaps/load` success, `Loaded server config`); no `events-*.jsonl` directory; config 3 `General` keys (`DeferredBudgetMs=0.5`).
- 1.9.3 dev/profiling build (`-p:Profiling=true`, `1.9.3-dev`, same source): 199,680 bytes, SHA256 `08339A76E87CC4B11930A4298F1FA1D2ABC4B38BB07AF9374E6C3F8AE2CC9859`.
- 1.9.3 release artifacts: `Tushonka-Stutter-Begone-1.9.3.zip` **64,389 bytes**, SHA256 `3AAB369B81B39ADF52884E67E0A4DF7A8BDF82DF16E1572CCEA41499B9E45B00`; `Tushonka-Stutter-Begone-1.9.3-dev.zip` **94,074 bytes**, SHA256 `DC3FF40B25E89BC20802FB95D113FAEFA0EBBB07E0FF152D37963022EDFD0596`.

### v1.9.4 safeguard verification fixes
- Goal: full-codebase verification pass over the v1.9.3 safeguards; no new features and no normal-path behavior change intended. Version bump 1.9.3 -> 1.9.4 (`PluginVersion` `1.9.4`/`1.9.4-diag`/`1.9.4-dev`, `VersionPrefix` 1.9.4).
- **In-raid circuit-breaker reset keeps `_worldRef`:** `ResetPlayerStateInternal` clears `_worldRef`; `Tick` now captures `_worldRef` before the `_suspendResetPending` reset and re-assigns it when `IsWorldAlive(trackedWorld)` afterwards, so the liveness watchdog and raid-scope tracking survive a per-feature/global trip for the rest of the raid.
- **Repaired `GridView.PrepareItems` views get the real owner:** `QueueMissingItemViews` reads `gv._itemOwner` (verified from the IL2CPP dump + interop: `GridView._itemOwner` is the owner `PrepareItems`/`CreateItemView` pass) and passes it as `ItemOwner` to `CreateItemView`, instead of `null`.
- **Cached `CanvasGroup` liveness:** `GetScreenCanvasGroup` and `HudKeepAliveRuntime.LogState`/`TryKeepOnShow` validate cached `CanvasGroup` wrappers with `cg.m_CachedPtr != IntPtr.Zero` in addition to `cg.Pointer != IntPtr.Zero`; destroyed cached wrappers are re-fetched (`TryKeepOnShow`) or skipped (`LogState`).
- **State-integrity sweep throttle:** `SweepDeadTrackedObjects()` now runs only when `(Time.frameCount & 7) == 0` and a tracked flag is set (<=8 frames / ~0.13 s detection instead of native pointer reads every frame).
- **Global suspension reset fires once:** `_errorTotalSinceReset` uses `== KeepSuspendErrorThreshold` (not `>=`) when setting `_keepSuspended` + `_suspendResetPending`, so later errors while already suspended don't re-arm full resets.
- **Housekeeping:** removed a stale leftover XML doc comment (the LiveGearPreview prebuild helper's doc sitting above `TryRepairPrepareItemsAfterException`) and a garbled comment in `ParkPendingViewClose`; `analysis/detail_events.py` prints `no event files` when no JSONL exists (removed unused `prev_heap`), `analysis/summarize_events.py` dropped unused `statistics` import; `tools/audit-release.ps1` reads decompiled `.cs` as UTF-8 explicitly.
- Static review: all 11 source files + csproj + scripts read; 157 static fields accounted for; 38/38 `GuardFeature` ids have both `ErrorsTripped` and `NoteError` call sites. Builds: release / `1.9.4-diag` / `1.9.4-dev` all 0 warnings / 0 errors. Audit: release PASS 13/13, diag FAIL 6/13, dev FAIL 11/13, missing DLL exit 1, `Profiling=true` + `Diagnostic=true` still rejected. Both analysis scripts compile and run on synthetic JSONL.
- Validation (`1.9.4-diag` `DA105F98…0200`, all mods: DynamicMaps 1.4.1 + server mod, HealthyInventory 2.1.1, LiveGearPreview 1.5.0; two raids + hideout/shooting range; user reported test done, no issues): `LogOutput.log` 1,886 lines / 221,732 bytes, `ErrorLog.log` 0 bytes, 176 TSB lines; `Loading [Tushonka-Stutter-Begone 1.9.4-diag]`, `hooks: keep-alive hook set -> ok`, `keepHooksOk=True` at both world starts, same 6 known shared Harmony targets, 17 HUD hide→off-canvas / 17 show→restored pairs, screen keep/fast-show, corpse hold/teardown, Gear↔Health keep, clean `non-raid-hud-show` reset at hideout; zero `failed:`/state sweep/circuit-breaker/hook-failure lines.
- Release build: **112,640 bytes**, SHA256 `4B1D0AC20917B9444EE550F485DD3A3222E9653CFC2D878ED0E973F33DE0E1AB`; `tools/audit-release.ps1 -ExpectedVersion 1.9.4` PASS (13 checks). Dev/profiling build (`1.9.4-dev`): 199,680 bytes, SHA256 `C032730C5B647B0E034D5C135478E5F6066696C46BEE9F82AFA4AA68B2C9257C`.
- Release smoke test (release DLL deployed 112,640 bytes hash `4B1D0AC2…E1AB`; all mods installed; user: "Test done"): `LogOutput.log` 1,590 lines / 170,162 bytes; TSB lines only `Loading [Tushonka-Stutter-Begone 1.9.4]`, two standard Il2CppInterop warnings (`UIElement.Close` share-body, `GameObject.get_activeSelf` inlined), `Registered mono type … ModRuntime`, `Tushonka-Stutter-Begone 1.9.4 loaded.`; no compat/keep-alive/defer/diag lines; `ErrorLog.log` 0 bytes; DynamicMaps server mod loaded (`/dynamicmaps/load` success, `Loaded server config`); no `events-*.jsonl` directory; config 3 `General` keys (`DeferredBudgetMs=0.5`).
- Release artifacts: `Tushonka-Stutter-Begone-1.9.4.zip` **64,676 bytes**, SHA256 `AD01CA3EA2868EE4AD6C4564215E40796B51DE87AA774873D4A3AA75F0033B3F`; `Tushonka-Stutter-Begone-1.9.4-dev.zip` **94,120 bytes**, SHA256 `F6E3CEE5AA957CE220A4B2FEE26B8A13ABCB040D60F7F0D733D16709A74AB835`.

### v2.0.0 global mod-compatibility auto-fallback
- Goal: make sure TSB cannot break other UI mods. When an unknown mod's Harmony patches touch the same inventory UI code paths, TSB folds the affected feature groups back to vanilla instead of competing; known-compatible mods keep their version-gated shims; bounded release warnings name the unknown owner/assembly/method so targeted allowlist entries or shims can be added later. Version bump 1.9.4 -> 2.0.0 (`PluginVersion` `2.0.0`/`2.0.0-diag`/`2.0.0-dev`, `VersionPrefix` 2.0.0).
- **New `CompatGuard` type (`TushonkaStutterBegone/CompatGuard.cs`):**
  - Nested `[Flags] enum Feature` (`KeepAlive=1`, `GridDeferral=2`, `SlotDeferral=4`, `SlotPool=8`, `GridPool=16`, `GridViewPool=32`, `PrepareRepair=64`); `Allows(feature)` checks the sticky `_blocked` mask, `KeepAliveAllowed`; `Initialize(log, autoFallback)`; `RegisterTarget(MethodBase)` (called from `Plugin.TryPatch` after a successful patch, plus `GridView.PrepareItems` finalizer); `Tick()` (first frame + every `RescanIntervalFrames=600` frames); `Evaluate(reason)` (direct registered targets + neighborhood scan via `Harmony.GetAllPatchedMethods()` / `GetPatchInfo`).
  - `FoldForMethod`: walks `DeclaringType` chain (depth <= 8) so compiler-generated closures/display classes map to their outer sensitive class; returns lifecycle fold (`KeepAlive | GridDeferral | SlotDeferral`) for `InventoryScreen`, `ItemsPanel`, `UIScreen`, `EquipmentTab`, `ComplexStashPanel`, `SimpleStashPanel`, `InventoryScreenQuickAccessPanel`, `UIInputNode`, `HealthParametersPanel`, `InventoryScreenHealthPanel`, `MainQuestUnreadWarning`, `TabGroup`; `Lifecycle | SlotPool` for `ContainersPanel`; `AllFold` for `UIElement` and `GridView`, `SlotView`, `SearchableSlotView`, `ContainedGridsView`, `GeneratedGridsView`, `SearchableItemView`; `KeepAlive` for `GameObject.get_activeSelf`; none for everything else (incl. `GameWorld.OnGameStarted`).
  - Ownership classification: TSB owners (`PluginGuid` + `.dynamicmaps`/`.healthyinventory`/`.livegearpreview`) skipped; foreign patch assembly (`Patch.PatchMethod.DeclaringType.Assembly`) checked: `SPTushonka*` always known; `HealthyInventory`, `LiveGearPreview`, `DynamicMaps` only when the matching compat shim's new `KnownActive` property is true (HI: `Detected && RefreshShimActive && !NoScreenKeep && !DeactivateHeldCorpseRoot`; LGP: `Detected && Applied && !NoScreenKeep && !NoPrebuild`; DynamicMaps: set true after its `MapPeekComponent.Update` transpiler applies, false on fallback); owner-id fallbacks (`com.sptushonka*`, `GameStartedPatch` only on GameWorld.OnGameStarted, HI/LGP GUIDs gated by `KnownActive`); everything else unknown.
  - Sticky `_blocked |= added`; unknown triggers deduped by `(MethodBase, owner)` in `SeenTriggers`. At evaluation, newly blocked groups call `ContainersPoolRuntime.OnCompatFallback(added)` (`FlushDeferredItemViews` if deferral blocked or a reset is due, then `ResetPlayerStateInternal("compat-fallback")` + restore live `_worldRef` if `HasTrackedRaidState()`).
  - Release logging (`#if !TSB_PROFILING && !TSB_DIAG`): single `_log?.LogWarning(msg)` call site; one line per new unknown owner+method: `compatibility fallback: unknown Harmony owner '<owner>' (assembly '<asm>') patched <Type.Method> -> folded <groups>`; `ReleaseLogTriggerCap=8` trigger lines + one `… additional unknown Harmony patch triggers suppressed (log cap 8 reached)` line; also logs fresh triggers on later evaluations when the group was already blocked. Group names: `keep-alive+prewarm`, `deferral`, `slot-pool`, `layout-pool`, `gridview-pool`, `prepare-repair`.
  - Diag/dev (`#if TSB_PROFILING || TSB_DIAG`): `LogDiagReportOnce` logs loaded BepInEx plugins via `IL2CPPChainloader.Instance.Plugins` (`compat: loaded plugins (N): Name Version [GUID]; …`), every shared TSB target and sensitive neighbor method with `owner[asm=…, pre=…, post=…, transpiler=…, finalizer=…, ilmanip=…, known|UNKNOWN]`, and summary `harmony conflict report: S TSB target(s) shared, N sensitive neighbor method(s), U unknown trigger source(s), autoFallback=…, blocked=…`; incremental `auto-fallback: unknown owner …` lines for new triggers after the first report; report runs even when `AutoFallback=false` (`auto-fallback disabled by config (report only, nothing folded)`). `InitDiagnosticSimulation(spec)` binds `[Diagnostic] SimulateUnknownPatch` (diag/dev only; semicolon/comma-separated `Type.Method` names) and patches matching registered targets with a parameterless `SimulatedOwnerPrefix` under Harmony id `tsb.diag.simulation` (assembly `TushonkaStutterBegone`, not allowlisted -> UNKNOWN).
- **Gates wired in `ContainersPoolRuntime`:** `KeepReady => _enabled && _keepHooksOk && !_keepSuspended && CompatGuard.KeepAliveAllowed` (covers all keep/fast-show/corpse/HUD/prewarm via `KeepOptimizationsAllowed`); `OnSimpleStashShowEnter`/`OnContainersShowEnter`/`OnEquipmentShowEnter` only arm if grid or slot deferral allowed; `OnGridViewShowEnter`, `TryDeferGridItemView` gate on `GridDeferral`; `TryDeferSlotItemView` on `SlotDeferral`; `TryTakePooledGridView`/`RememberGridViewTemplate`/`TryPoolGridView` on `GridViewPool`; `TryTakePooledGridForCreateGrids`/`RememberCreatedGrids`/`TryRecycleGridsForCleanup` on `GridPool`; `TryRepairPrepareItemsAfterException` on `PrepareRepair`; `ReclaimNonPlayerContainers`/`DetachBeforeClose`/`TryReuse`/`StoreNew`/`FixPocketsAfterShow` on `SlotPool` (slot pool previously only checked `_enabled`). `Tick` calls `CompatGuard.Tick()` after the compat `EnsureApplied()` calls; `OnWorldStartedInternal` runs `EnsureApplied` + `CompatGuard.Evaluate("world-start")` after the world-start reset but **before** `_worldRef = world`, so a new conflict folds gates without scheduling prewarm or triggering a reset. Removed old diag-only `LogForeignHarmonyOwners`/`IsTsbHarmonyId` from `ContainersPoolRuntime` (superseded by `CompatGuard`).
- **`__runOriginal` guards in `Patches.cs` (defense in depth):** `EquipmentTabShowPrefix`, `ComplexStashShowPrefix`, `SimpleStashShowPrefix`, `QuickAccessShowPrefix`, `HealthParametersShowPrefix`, `HealthPanelShowPrefix`, `ContainersShowPrefix` gained `out bool __state` (true only for TSB's own skip). Their postfixes (plus `WorldStartedPostfix`) gained `bool __runOriginal`; on a foreign skip (`!__runOriginal && !__state`) they only clean up TSB scopes/flags (`Exit*Defer`, `End*Scope`) or return early instead of recording state as if the method ran (`OnEquipmentShowFinished`, `OnComplexStashShowFinished`, `OnSimpleStashShowFinished`, `OnQuickAccessShowFinished`, `OnHealth*ShowFinished`, `FixPocketsAfterShow`); TSB's own skips keep prior behavior. `WorldStartedPostfix` bails when a foreign prefix skipped `GameWorld.OnGameStarted`. Harmony 2.16.1's `__state` is stored per patch declaring type, so other mods using `__state` on the same methods do not conflict.
- **Config/audit/tooling:** `Plugin.cs` binds `Compatibility\AutoFallback = true` (4 binds total) and calls `CompatGuard.Initialize`; `SemanticVersioning` reference added to csproj for the diag plugin-list metadata (`meta.Version`); `tools/audit-release.ps1` updated to 16 checks: 9 allowed types (+`CompatGuard`), forbidden diag hooks (`LogDiagReportOnce`, `LogLoadedPlugins`, `InitDiagnosticSimulation`, `SimulatedOwnerPrefix`, `LogDiagTriggers`, `DescribeForeignPatches`, `SimulateUnknownPatch`, `tsb.diag.simulation`; `GetAllPatchedMethods`/`GetPatchInfo` no longer forbidden because release scans Harmony), exactly 2 log calls (loaded `LogInfo` + compat `LogWarning`), no file/console/debug output, exactly 4 binds (3 `General` + `Compatibility/AutoFallback`), no `Profiling`/`Diagnostic` binds, new diagnostic phrases (`loaded plugins`, `harmony neighbor`, `auto-fallback`, `SimulateUnknownPatch`, `tsb.diag.simulation`, `world start skipped`) checked in decompiled text + UTF-8/UTF-16LE binary. Helper `LogDiagNote` renamed `LogCompatNote` to keep the audit's `Diag`-only-in-`System.Diagnostics` check green.
- Static review + builds: release / `2.0.0-diag` / `2.0.0-dev` all 0 warnings / 0 errors. Release audit PASS 16/16; diag FAIL 11/16, dev FAIL 13/16; `Profiling=true` + `Diagnostic=true` rejected; missing DLL exit 1. Decompiled release `CompatGuard` verified free of diag methods/strings (only release warning + allowlist + group-name strings; one `LogWarning` call site + Plugin's loaded `LogInfo`).
- **Validation:**
  - `2.0.0-diag` Test 1 (normal, all known mods: Configuration Manager 19.0.0, DynamicMaps 1.4.1 + server mod, HealthyInventory 2.1.1, LiveGearPreview 1.5.0, SPTushonka 5.0.1): `LogOutput.log` 1,830 lines / 213,146 bytes, `ErrorLog.log` 0 bytes, 143 TSB lines. `compat: loaded plugins (9): …`. Harmony report: 6 shared TSB targets (HealthyInventory on InventoryScreen.Show/Close + ItemsPanel.UpdateEquipment; LiveGearPreview on InventoryScreen.Close + EquipmentTab.Show/Hide; GameStartedPatch [asm=DynamicMaps] + com.sptushonka.singleplayer on GameWorld.OnGameStarted) and 4 sensitive neighbors (`InventoryScreen.Awake`, `SlotView.SetupItemView`, `SlotView.ScaleItem`, `SlotView.SetSlotBackImage`, all LiveGearPreview) — all `known`, `0 unknown trigger source(s), autoFallback=True, blocked=none`; `world start (…, compatBlocked=none)`. Keep-alive normal: 11 HUD hide→off-canvas / 10 show→restored, corpse prewarm/hold/reuse/other-corpse teardown, Gear↔Health keep-loot, fast-show + LGP preview re-show + next-process lock mirror, clean `non-raid-hud-show` reset and shooting-range toggles; zero `auto-fallback`, `failed:`, circuit breaker or state sweep. One unrelated EFT quick-access discarded-item error in the hideout.
  - `2.0.0-diag` Test 2 (simulated unknown owner `[Diagnostic] SimulateUnknownPatch = ComplexStashPanel.Show`, all known mods): `LogOutput.log` 1,727 lines / 190,659 bytes, `ErrorLog.log` 0 bytes, 67 TSB lines. `diag simulation: unknown owner 'tsb.diag.simulation' attached to ComplexStashPanel.Show`; report `7 TSB target(s) shared, 4 sensitive neighbor method(s), 1 unknown trigger source(s), autoFallback=True, blocked=keep-alive+prewarm, deferral`; `world start (…, compatBlocked=keep-alive+prewarm, deferral)`. Partial fold: zero off-canvas HUD moves, zero corpse/prewarm/keep-alive activity, defer scope never armed (`loot: defer scope not entered (… compat=keep-alive+prewarm, deferral …)`); slot + layout pools stayed active (`grid-pool: recycled/reused …`, `pool: pockets order fixed …`) and worked in vanilla flows; zero `failed:`/circuit/sweep; user reported test done, no issues.
  - Release build: **120,320 bytes**, SHA256 `D3277266B410157A3C20F6A79AB0496367160B7FC3CB8CB39A81C2F04ECA70E3`; deployed and audited on the deployed file (PASS 16/16).
  - Release unknown-mod Test 1 (Keycard Pouch 1.5.2 only; user had not copied the second mod yet): `LogOutput.log` 3,968 lines / 532,273 bytes, `ErrorLog.log` 0 bytes, 5 TSB lines = `Loading [Tushonka-Stutter-Begone 2.0.0]`, `Tushonka-Stutter-Begone 2.0.0 loaded.`, 4 bounded warnings: `unknown Harmony owner 'local.spt.keycardpouch' (assembly 'KeycardPouch.Client') patched ContainersPanel.Show -> folded keep-alive+prewarm, deferral, slot-pool`; same on `ContainersPanel.Close`; `ContainedGridsView.Show -> folded keep-alive+prewarm, deferral, slot-pool, layout-pool, gridview-pool, prepare-repair`; `SlotView.CanAccept ->` all groups. Known mods produced no warnings; no cap line; no diag lines; config 4 keys; no events dir. User confirmed UI behaved normally: key pouch slot worked, no stuck buttons or interactions.
  - Release unknown-mod Test 2 (Keycard Pouch 1.5.2 + DrakiaXYZ-LootRadius 1.6.0; LootRadius 13 patches applied): `LogOutput.log` 2,874 lines / 384,767 bytes, `ErrorLog.log` 0 bytes, 9 TSB lines = Loading, loaded, 7 bounded warnings: 4 Keycard Pouch (as above) + `unknown Harmony owner 'LootPanelOpenPatch' (assembly 'DrakiaXYZ-LootRadius') patched ItemsPanel.Show -> folded keep-alive+prewarm, deferral`; `'QuestItemDragPatch' … patched GridView.CanDrag -> folded … (all groups)`; `'DropItemHighlightPatch' … patched GridView.HighlightItemViewPosition -> folded … (all groups)`. Cap (8 + summary) not reached. Overall all groups folded (GridView/ContainedGridsView/SlotView triggers). User confirmed TSB behaved as fully off (normal UI stutter returned), LootRadius's loot tab showed loot correctly, Keycard Pouch, DynamicMaps, LiveGearPreview and all other mods behaved as expected, no issues; only one unrelated missing-Scav-quest `[Error]`.
  - v2.0.0 builds: `2.0.0-diag` **165,376 bytes**, SHA256 `A1FF65FFE3577D89B6B51A0305DA6A2F4412112D57BBA8C509B6FA06F9616E21`; `2.0.0-dev` **212,480 bytes**, SHA256 `07228C787138DDFBDB6B2B625DADA570ACF5D8F788E9BAC60B64DE8B59743A2F`.
  - v2.0.0 release artifacts: `Tushonka-Stutter-Begone-2.0.0.zip` **72,683 bytes**, SHA256 `B08B91748D01C1427E7B41CF49C3888C39D5B919B57CAAC3D82982ADE2A22E6E`; `Tushonka-Stutter-Begone-2.0.0-dev.zip` **104,503 bytes**, SHA256 `43B032F86C78F5F46083E2B237749A97E6A2198E0B68CF4108CEA53FAD4EC79F`.

### v2.1.0 targeted compatibility: Keycard Pouch 1.5.x + DrakiaXYZ-LootRadius 1.6.x
- Goal: the v2.0.0 auto-fallback correctly folded everything for these two unknown mods, but both have specific, shimmable conflicts; v2.1.0 keeps TSB's optimizations active alongside them with version-gated compatibility (unsupported versions/missing patches leave `KnownActive=false` and fall back to the strict v2.0.0 fold). Version bump 2.0.0 -> 2.1.0 (`PluginVersion` `2.1.0`/`2.1.0-diag`/`2.1.0-dev`, `VersionPrefix` 2.1.0).
- **Source analysis:** cloned `hajijimimi/KeycardPouch` (HEAD eacb454 = release 1.5.2, advanced 910f1fd; `KeycardPouch.Client` 1.5.2.0) and `DrakiaXYZ/SPT-LootRadius` (HEAD b9eec7d = tag 1.6.0; `DrakiaXYZ-LootRadius` 1.6.0.0) into temp `compat-src`; installed DLLs match those versions.
  - Keycard Pouch patches: `ContainersPanel.Show` postfix `PouchSlot.Place(panel, _slotViewsContainer, _slotViews)` (removes previous via `RemoveExisting`, instantiates `_defaultSlotTemplate`, creates `Slot("keycardpouch")`, `view.Show`, `LockItemCard`, forces layout rebuild); `ContainersPanel.Close` postfix `PouchSlot.RemoveExisting(_slotViewsContainer)`; `ContainedGridsView.Show` postfix `PouchMapsUi.Apply` (adds `PouchMapsView` to the view, reparents its GridViews into `PouchLayout/MapGrid`, hides untracked grids, customizes layout); `ItemView.CanDrag`/`ItemView.OnClick`/`SlotView.CanAccept` guards for the synthetic slot. TSB conflict: Harmony postfixes run even when TSB's prefix skips the original Show/Close, so Keycard Pouch would remove the pouch slot on a kept close and re-instantiate/rebuild it on kept opens, losing the slot after kept-close + fast-show; `PouchMapsView`'s reparenting conflicts with TSB layout-pool recycling/GridView-clone pool.
  - LootRadius patches: `ItemsPanel.Show` postfix (`LootPanelOpenPatch.PatchPostfix`, async void) awaits the Show task then creates `new LootRadiusPanel().Show(itemsPanel, player, sourceContext, inventoryController, sortingTable, searchAvailability, currentTab)`; `LootRadiusPanel` creates a fake `Stash` with a `ReferenceGrid("lootRadiusGrid")`, registers a Close disposable on `itemsPanel.UI.AddDisposable`, fills nearby items from `player.Position` via `Physics.OverlapSphere` + line-of-sight, calls `itemsPanel._simpleStashPanel.Show(_stash, …)`, sets `ItemUiContext._rightPanelItem = Array.Empty<CompoundItem>()`; `OnItemDropping`/`OnItemThrown` patches update the nearby grid via `GridView.CreateItemView`/`OnItemRemoved`; `GridView.CanDrag` prefix + `GridView.HighlightItemViewPosition` postfix check `LootRadiusPanel.IsLootRadiusGrid(gridView)` (`gridView.Grid?.ID == "lootRadiusGrid"`). TSB conflict: TSB's kept InventoryScreen close + fast-show skipped `ItemsPanel.Show` on reopen, so the old `LootRadiusPanel` stayed alive with the previous position's nearby items until a Gear↔Health switch forced a real `ItemsPanel.Show`; TSB's SimpleStash tab-switch keep shortcuts and grid deferral could also interfere with LootRadius's own `_stashPanel.Show/Close` and live item-view updates.
- **`KeycardPouchCompat` (`KeycardPouchCompat.cs`):** finds assembly `KeycardPouch.Client`; version gate Major 1 / Minor 5; verifies `local.spt.keycardpouch` patches exist on `ContainersPanel.Show`/`Close` (owner or patch assembly); resolves `KeycardPouch.PouchSlot.Place` (static, 3 params, first `ContainersPanel`) and `RemoveExisting(Transform)`; patches both with Harmony id `PluginGuid + ".keycardpouch"` prefixes (`PlacePrefix`, `RemovePrefix`). `ContainersPoolRuntime`/`Patches` call `ResetForContainersShow()` at every `ContainersShowPrefix`, `NoteContainersShowSkipped()` when TSB's `TrySkipPlayerContainersShow` skips, `ResetForContainersClose()` at every `ContainersClosePrefix`, `NoteContainersCloseSkipped()` when TSB keeps the player panel (`TryKeepPlayerContainersOnClose`) or corpse containers active (`TryKeepCorpseContainersActive`). `PouchSlot.Place` is skipped only while `_skipPlace` (consumed); the first `PouchSlot.RemoveExisting` after a kept close is skipped once (`_skipRemoveOnce`, consumed), so `Place`'s internal `RemoveExisting` during normal shows still runs. `KnownActive = Detected && Applied`; `FoldFeatures = GridPool | GridViewPool` while active -> `CompatGuard.Allows` blocks layout-pool reuse/cleanup and GridView-clone pool, `OnWorldStartedInternal` sets `_gridPrewarmPending = CompatGuard.Allows(GridPool)` so layout-template prewarm is skipped, and `TickGridPrewarm` clears pending if the pool becomes folded later. Keep-alive, prewarm (slot views/screen/corpse clone/player prebuild), slot-view pool and deferral remain active. Unsupported version/missing methods/patches -> `Applied=false`, diag `keycardpouch: falling back to strict auto-fallback (…)`, CompatGuard treats its owners as unknown.
- **`LootRadiusCompat` (`LootRadiusCompat.cs`):** finds assembly `DrakiaXYZ-LootRadius`; version gate Major 1 / Minor 6; verifies patches from that assembly on `ItemsPanel.Show`, `GridView.CanDrag`, `GridView.HighlightItemViewPosition`; `KnownActive = Detected && Applied`; `FoldFeatures = None`. Behavioral switches while active: `DisableScreenKeep` (gates `NoteCloseAction`, `TryKeepScreenOnClose`, `TryFastShowScreen` so plain opens run vanilla `InventoryScreen.Show(full)` + `ItemsPanel.Show` and LootRadius rebuilds its panel from the current position; HUD keep, screen hide/show position-restore, ItemsPanel/EquipmentTab/ContainersPanel keep-alive, corpse hold, prewarm, all pools and deferral remain), `DisableSimpleStashTabKeep` (gates TSB's SimpleStash tab-switch skip/keep shortcuts; Close still clears tracking), `IsFakeGrid(Grid?)` (grid ID `"lootRadiusGrid"` while active) used by `OnGridViewShowEnter` to bypass grid deferral for the nearby grid (after cancelling any stale deferred entries for that GridView pointer) and by `TryRepairPrepareItemsAfterException`. Compact summary log updated to mention screen kept-close/fast-show off. Unsupported version/missing patches -> strict auto-fallback.
- **`CompatGuard` changes:** `Allows(feature)` = not in sticky `_blocked` and not in `KeycardPouchCompat.FoldFeatures`/`LootRadiusCompat.FoldFeatures`; `KeepAliveAllowed => Allows(KeepAlive)`; `DescribeBlocked` unions `_blocked` with both compat fold masks (`layout-pool, gridview-pool` with Keycard Pouch active); `IsKnownCompatiblePatch` adds `KeycardPouch.Client` / `local.spt.keycardpouch` gated by `KeycardPouchCompat.KnownActive`, and `DrakiaXYZ-LootRadius` / `xyz.drakia.lootradius` / `LootPanelOpenPatch` / `QuestItemDragPatch` / `DropItemHighlightPatch` gated by `LootRadiusCompat.KnownActive`; `IsTsbOwner` adds `PluginGuid + ".keycardpouch"`. `ContainersPoolRuntime.Tick` and `OnWorldStartedInternal` call both `EnsureApplied()` methods before `CompatGuard.Tick()/Evaluate("world-start")`.
- **`GridView.PrepareItems` finalizer fix (found during v2.1.0-diag Test 2):** line 1303 of Test 2 log had `[Error :Il2CppInterop] … System.InvalidOperationException: Collection was modified; enumeration operation may not execute.` in `GridView.PrepareItems()`. Two causes: (1) IL2CPP surfaces the native exception as `Il2CppInterop.Runtime.Il2CppException` whose message embeds `System.InvalidOperationException: Collection was modified…` + IL2CPP stack (and no managed `InvalidOperationException` type), so `ex is not InvalidOperationException` rejected it; (2) LootRadius's fake `ReferenceGrid` is shown during a plain Gear open while `_simpleLootShown`/`_complexPanelShown`/`_lootShown`/`_corpseHeld` are all false (LootRadius's `SimpleStashPanel.Show` runs before TSB's postfix sets `_simpleLootShown`). `TryRepairPrepareItemsAfterException` now uses `IsPrepareItemsCollectionModified(ex)` (managed `InvalidOperationException`, or message containing both "Collection was modified" and "InvalidOperationException", or inner exception match up to depth 4) and allows `LootRadiusCompat.IsFakeGrid(grid)` in addition to the existing tracked loot/corpse flags; the rest (`IsTrackedRaidScreenAlive`, queue missing views via `QueueMissingItemViews`, Tick drain) is unchanged. Diag line `prepare-repair f=… grid=0x… queued=N ex=…` logs the repair. This also makes the repair effective for wrapped exceptions on ordinary loot/corpse grids.
- **Audit:** allowed release types 9 -> 11 (+`KeycardPouchCompat`, `LootRadiusCompat`), still 16 checks, 2 log calls, 4 binds, no diag strings/files; diag/dev builds fail as intended (11/16 and 13/16).
- **Validation (all with Keycard Pouch 1.5.2 + DrakiaXYZ-LootRadius 1.6.0 + DynamicMaps 1.4.1 + HealthyInventory 2.1.1 + LiveGearPreview 1.5.0 + SPTushonka 5.0.1 + Configuration Manager 19.0.0):**
  - `2.1.0-diag` Test 1 (screen keep still on): `LogOutput.log` 3,262 lines / 413,297 bytes, `ErrorLog.log` 0 bytes. `compat: keycardpouch: version 1.5.2.0, shim applied to PouchSlot.Place/RemoveExisting …` and `compat: lootradius: version 1.6.0.0, compatibility active (SimpleStash tab-switch keep off; nearby-items ReferenceGrid excluded from grid deferral)`; `harmony conflict report: 9 TSB target(s) shared, 8 sensitive neighbor method(s), 0 unknown trigger source(s), autoFallback=True, blocked=layout-pool, gridview-pool`; all Keycard Pouch and LootRadius owners classified `known`; world start `compatBlocked=layout-pool, gridview-pool`. Keycard Pouch worked; LootRadius's nearby window showed the previous spot's items after moving and reopening plain Gear until Gear↔Health forced `ItemsPanel.Show` (diagnosis above).
  - Fix 1 (`DisableScreenKeep`): `2.1.0-diag` Test 2: `LogOutput.log` 2,472 lines / 323,031 bytes, `ErrorLog.log` 0 bytes, 356 TSB lines; `lootradius: … (screen kept-close/fast-show off so nearby panel refreshes every open; …)`; 64 HUD hide→off-canvas / 63 show→restored; 0 `raid InventoryScreen.Close skipped`, 0 `raid InventoryScreen.Show(full) skipped`; 1 ItemsPanel fake-close, 1 screen hide/show position restore; 5 same-corpse reopens, 2 corpse teardowns, 5 non-raid resets; 0 `failed:`/error/Exception/circuit/sweep/auto-fallback; no `prewarm: 77 …` layout-prewarm line. User confirmed LootRadius grid updates perfectly and inventory-open performance is still good; Keycard Pouch always visible with no oddities. Log check found the single `GridView.PrepareItems` `Collection was modified` error at line 1303 (finalizer issue above).
  - Fix 2 (finalizer wrapper/fake-grid handling): final `2.1.0-diag` Test 3: `LogOutput.log` 2,244 lines / 279,262 bytes, `ErrorLog.log` 0 bytes, 204 TSB lines; same compat lines/`blocked=layout-pool, gridview-pool`; 28 HUD hide→off-canvas / 27 show→restored; 0 screen kept-close/fast-show lines; 2 same-corpse reopens, 1 corpse teardown, 5 non-raid resets; 0 `failed:`/error/Exception/circuit/sweep/auto-fallback; **0 `Collection was modified` / `PrepareItems` occurrences**. Keycard Pouch: 8 `Place` starts, 6 inserted, 6 map-selector builds, 0 failures; 2 expected `No backpack or secure container in the container panel` warnings on non-player ContainersPanel shows. Three unrelated `[Error]` lines: bot handbook price node null (`BotLootingData.GetLootPrice`), `GridItemView.OnRefreshItem`/`UpdateInfo` NRE at raid end (through LiveGearPreview's patched `OnRefreshItem`), missing Scav quest ID. User reported no issues.
  - Builds: release **126,464 bytes** SHA256 `A20C1C20FA7213A87C9E8A624DC49E03A90DE013066642CED1A65E20123B8F3F`; `2.1.0-diag` **173,056 bytes** SHA256 `4D8937A3B363A438A073B18108A4D8738DB7905AB185D6B1AD59125AFB9DDAF9`; `2.1.0-dev` **220,160 bytes** SHA256 `C444EE832D9B99A71B3E7EC566C6C1A3C9E1DAEBFADAE9FA5BA90A876B1C6EF3`; 0 warnings / 0 errors; release audit PASS 16/16 (11 types); diag FAIL 11/16, dev FAIL 13/16.
  - Release smoke test (release DLL deployed 126,464 bytes hash `A20C1C20…8F3F` matching artifact; Keycard Pouch 1.5.2 + DrakiaXYZ-LootRadius 1.6.0 + DynamicMaps 1.4.1 + HealthyInventory 2.1.1 + LiveGearPreview 1.5.0 + SPTushonka 5.0.1 + Configuration Manager 19.0.0 installed; user: "Test done, no issues to report"): `LogOutput.log` 1,956 lines / 217,478 bytes; TSB lines only `Loading [Tushonka-Stutter-Begone 2.1.0]`, two standard Il2CppInterop warnings (`UIElement.Close` share-body, `GameObject.get_activeSelf` inlined), `Registered mono type TushonkaStutterBegone.ModRuntime`, `Tushonka-Stutter-Begone 2.1.0 loaded.`; no `compatibility fallback` warnings (both mods allowlisted), no compat/keep-alive/defer/diag/`PrepareItems` lines; `ErrorLog.log` 0 bytes; only unrelated EFT noise (HarmonyX `__Generated` assembly warning, one missing Scav quest `[Error]`, Unity messages); no `events-*.jsonl` directory; config 4 release keys (`AutoFallback=true`, `Enabled=true`, `Prewarm=true`, `DeferredBudgetMs=0.5`; leftover empty `[Diagnostic]` section from the diag runs removed afterwards).
  - v2.1.0 release artifacts: `Tushonka-Stutter-Begone-2.1.0.zip` **77,816 bytes**, SHA256 `F93F10336564E266FED3F6FE3DAD2ED8CB8C6885B73BEC2DC9CD6F0730659350`; `Tushonka-Stutter-Begone-2.1.0-dev.zip` **110,099 bytes**, SHA256 `7BCD62A8B5E4BC2E267E3E78C6690B952AF76886658B1C028FD6D44EA481D10A`.

### v2.2.0 (Phase 0): compatibility architecture, UIFixes 7.0/7.1, tooling

- Goal: build the compatibility/tooling foundation for Phase 1/2 and add safe support for Tyfon.UIFixes 7.0.x/7.1.x instead of folding it as an unknown mod.
- **`HookRegistry.cs`:** declarative 40-hook table replaces the scattered per-method `harmony.Patch` calls in `Plugin.Load`; exposes per-hook status (`ok`/failure text) and helpers used to wire hook success into feature gates (`IsOk`, `AllOkExcept`, `GetActiveSelfHook`, `PrepareRepairHook`). `Plugin.Load` calls `HookRegistry.ApplyAll(harmony)` and enables pools/deferral/keep only when their prerequisite hooks applied.
- **`CompatRegistry.cs`:** single `EnsureAll()` entry point that runs every compat shim and provides `IsKnownPatch(owner, assembly, out fold)` / union `FoldFeatures` for `CompatGuard`.
- **`UIFixesCompat.cs`:** detects assembly `Tyfon.UIFixes` (GUID `com.tyfon.uifixes`); version gate Major 7, Minor 0 or 1; verifies five expected patches from that assembly: `InventoryShowPatch` (`InventoryScreen.Show(full)` postfix), `InventoryClosePatch` (`InventoryScreen.Close` prefix), `FixVisibilityPatch` (`InventoryScreenQuickAccessPanel.SetVisibility` prefix), `OpenSearchPatch` (`SimpleStashPanel.Show` postfix), `FixGridPrepareItemsPatch` (`GridView.PrepareItems` prefix). Active shim (a) disables TSB kept screen close/fast-show so UIFixes's WindowManager save/restore patches run on every open/close (`DisableScreenKeep`) and (b) folds only the Quick Use bar keep (`FoldFeatures` = `KeepQuickAccess`; Phase 1 expresses this as a feature fold; pre-Phase-1 the quick-access skip checks consulted UIFixes directly). Pools, deferral, HUD/panel/health/corpse keep and prewarm stay active. Missing expected patch or unsupported version leaves `KnownActive=false` so the strict auto-fallback applies.
- **`spt-il2cpp-doctor` findings fixed:** `SPTIL029` (IL2CPP wrapper `ReferenceEquals(owner, inventoryController)` on `IItemOwner` and other wrapper comparisons at several call sites -> native pointer comparisons / `SameNative` helper) and `SPTIL010` (added `ModRuntime(IntPtr ptr) : base(ptr)` constructor). Scan result: CLEAN (0 diagnostics).
- **Compat classes** expose `MatchesPatch(owner, assembly)` and `FoldFeatures`; audit allowed release types 12 -> 14 (+`CompatRegistry`, `HookRegistry`, `UIFixesCompat`).
- **Validation (2.2.0-diag, UIFixes 7.0.2 + Keycard Pouch 1.5.2 + LootRadius 1.6.0 + DynamicMaps 1.4.1 + HealthyInventory 2.1.1 + LiveGearPreview 1.5.0 + SPTushonka 5.0.1 + Configuration Manager 19.0.0):** `uifixes: version 7.0.2.0, compatibility active`; compat report `12 TSB target(s) shared, 18 sensitive neighbor method(s), 0 unknown trigger source(s), autoFallback=True, blocked=layout-pool, gridview-pool`; 193 TSB log lines; 0 TSB errors/failures; `ErrorLog.log` 0 bytes; only external noise: 3x `[Error :DrakiaXYZ-LootRadius]` NRE in `LootRadiusPanel.OnItemRemoved` -> `ReferenceGrid.CreateItemAddress(location)` -> `GridItemAddress..ctor` (stale item view after multi-select quick-move; matches UIFixes issue #190, exception aborts before `RemoveItemView`/`_grid.RemoveItem`; not TSB). Release audit PASS 16/16; doctor CLEAN.

### v2.3.0 (Phase 1): feature-granular compatibility (`TsbFeature` / `FoldPolicy`)

- Goal: replace the monolithic keep flag and class-level masks with independently foldable feature groups, method-level fold rules and partial fallback (folding a pool no longer throws away all keep-alive state).
- **`FeatureModel.cs` (new, pure/no EFT types):**
  - `[Flags] enum TsbFeature` with 14 features: `KeepScreen` (kept screen close/fast-show), `KeepHud` (raid HUD off-canvas keep), `KeepCorpse` (corpse `ComplexStashPanel` hold/fast reuse/clone tab + corpse ContainersPanel keep), `KeepPanels` (player ContainersPanel/EquipmentTab/ItemsPanel keep + Gear<->Health loot-tab keep), `KeepQuickAccess` (ItemsPanel Quick Use bar keep), `KeepHealth` (HealthParametersPanel + InventoryScreenHealthPanel keep), `KeepQuestWarning` (prebuilt MainQuestUnreadWarning keep), `Prewarm`, `GridDeferral`, `SlotDeferral`, `SlotPool`, `GridPool`, `GridViewPool`, `PrepareRepair`.
  - `FoldPolicy.ForMethod(typeFullName, methodName)` -> method-level rules for every TSB target: `InventoryScreen.Show` -> KeepScreen|KeepPanels|Prewarm; `Close`/`CloseAction` -> KeepScreen; `TrySwitchTab` -> KeepPanels|KeepHealth|KeepCorpse; `ItemsPanel.Show` -> KeepScreen|KeepPanels|KeepQuickAccess; `UpdateEquipment` -> KeepScreen|KeepPanels|KeepHealth|KeepQuickAccess|Prewarm; `UIScreen` any -> KeepHud|KeepScreen; `EquipmentTab.Show` -> KeepPanels|KeepCorpse|Prewarm; `Hide` -> KeepPanels|KeepCorpse; `Close` -> KeepPanels; `ContainersPanel.InstantiateSlotView` -> SlotPool|Prewarm; `Show` -> KeepPanels|KeepCorpse|Prewarm|DeferralMask; `Close` -> KeepPanels|KeepCorpse; `ComplexStashPanel.Show` -> KeepCorpse|DeferralMask; `Close`/`UnConfigure` -> KeepCorpse; `SimpleStashPanel.Show` -> KeepPanels|DeferralMask; `Close` -> KeepPanels; `QuickAccessPanel`/`UIInputNode` -> KeepQuickAccess; `HealthParametersPanel`/`InventoryScreenHealthPanel` `Show` -> KeepHealth|Prewarm, `Close` -> KeepHealth; `MainQuestUnreadWarning.Show` -> KeepQuestWarning|Prewarm, `Close` -> KeepQuestWarning; `TabGroup` -> KeepPanels|KeepHealth|KeepCorpse; `UIElement.Close` -> KeepScreen|KeepPanels|KeepHealth, other UIElement methods -> AllFold; `GridView.PrepareItems` -> PrepareRepair, `CreateItemView`/`Show`/`Close` -> grid deferral, `CanDrag`/`DisableHighlight`/etc. -> GridViewPool, unknown -> AllFold; `SlotView.CanAccept`/`AcceptItem`/`CheckAcceptHandler` -> None (no fold), `SetSlotGraphics`/`SetupItemView`/etc. -> SlotPool, unknown -> SlotDeferral|SlotPool; `ContainedGridsView`/`GeneratedGridsView`/`SearchableItemView`/`SearchableSlotView` pool rules; `GameObject.get_activeSelf` -> KeepPanels; `GameWorld.OnGameStarted` -> None. Nested/compiler-generated classes (`Outer+Inner`) strip `+...` and resolve to the outer type rule.
  - Conservative per-class fallbacks for unknown methods: lifecycle classes use `LifecycleFallback` (KeepMask|Prewarm|DeferralMask), `UIElement` and grid/slot classes use `AllFold` (+PoolMask).
  - `RequiresRaidReset(added)` = touches KeepMask or Prewarm; `BlocksDeferral(added)` = touches GridDeferral/SlotDeferral.
- **`CompatGuard` v2:** uses `FoldPolicy.ForMethod`; sticky `_blocked` union; `OnCompatFallback(added)` partial handling - only keep/prewarm folds call the full raid reset, deferral folds flush pending deferred views, pool/PrepareRepair folds leave kept raid UI intact. Owner -> plugin resolution via `IL2CPPChainloader.Instance.Plugins`; release warning now names the loaded plugin when resolvable: `compatibility fallback: unknown Harmony owner '<owner>' (plugin '<Name Version [GUID]>', assembly '<asm>') patched <Type.Method> -> folded <labels>` (cap 8 trigger lines + one cap-summary line; still the single release LogWarning call site). Diag report/details include resolved plugin (`plugin=`) and specific fold labels (`screen-keep`, `hud-keep`, `corpse-keep`, `panel-keep`, `quick-access-keep`, `health-keep`, `quest-warning-keep`, `prewarm`, `deferral`, `slot-pool`, `layout-pool`, `gridview-pool`, `prepare-repair`). Diag simulation extended: `[Diagnostic] SimulateUnknownPatch` still accepts TSB targets and now also resolves sensitive-class neighbor methods (`DiagSensitiveTypes` + `TryPatchSimulatedNeighbors`), e.g. `GridView.CanDrag`.
- **Runtime gates:** every gate uses `FeatureAllowed(feature)` (master switch + fail-closed hook gate + circuit breaker + `CompatGuard.Allows`). Composite gates: `ScreenKeepAllowed = KeepScreen & KeepPanels & KeepHealth & KeepQuickAccess`; `TabSwitchKeepAllowed = KeepPanels | KeepHealth | KeepCorpse`; `HudKeepAllowed = KeepHud`; `UIFixesCompat.FoldFeatures = KeepQuickAccess` (ad hoc quick-access checks removed).
- **Prewarm gating bug found and fixed during validation:** Run A (`FB30CE7D`) skipped screen warm/player prebuild because `TickScreenWarm`/`TickPlayerPrebuild`/`TryStartPlayerPrebuild` gated on `ScreenKeepAllowed`, which is false whenever `KeepQuickAccess` is folded (UIFixes). Added `PrewarmScreenAllowed = Prewarm & KeepScreen & KeepPanels` for those three guards (quick-access/health folds no longer block prewarm; screen keep itself still requires all four). Rebuilt and redeployed (`9280C1F3`).
- **Tests:** `tests/TsbLogicTests/` zero-dependency console runner compiling `FeatureModel.cs` directly; 17 test groups covering feature bit uniqueness, masks/composites, reset/deferral predicates, method rules for every sensitive class, `SlotView` no-fold methods, nested/compiler-generated class resolution, class fallbacks, unknown types/methods. `dotnet run --project tests/TsbLogicTests/TsbLogicTests.csproj -c Release` -> 17 passed, 0 failed.
- **Validation:**
  - `2.3.0-diag` `FB30CE7D` Run A (normal, all 7 mods): `compat: harmony conflict report: 12 TSB target(s) shared, 15 sensitive neighbor method(s), 0 unknown trigger source(s), autoFallback=True, blocked=quick-access-keep, layout-pool, gridview-pool`; neighbors 18 -> 15 because `SlotView.CanAccept`/`AcceptItem`/`CheckAcceptHandler` now map to None; 176 TSB lines; `ErrorLog.log` 0 bytes; 0 TSB errors/failures; external noise only (1 LootRadius `OnItemRemoved` NRE, 1 hideout `Trying to get owner of discarded item` trampoline error, 1 missing Scav quest). Exposed the prewarm gating bug above.
  - `2.3.0-diag` `9280C1F3` normal run (`tsb-230\LogOutput-normal-prewarmfix.log`, 214,637 bytes, 146 TSB lines): `prewarm: complete, 25 ContainersPanel slot view(s) built (pool=25)`, `prewarm: corpse EquipmentTab clone built ahead of first corpse open`, `compat: DynamicMaps saw deploy-warmed off-canvas InventoryScreen as inactive`, `compat: LiveGearPreview prebuild ShowForGear forced inRaid=true`, `prebuild: first open uses prebuilt player panels`, `prebuild: MainQuestUnreadWarning.Show skipped (prebuilt during deploy)`; HUD 15 hide / 14 show; player panel keep (Show/Close skipped, fake inactive), health hidden/restored, Gear/Health tab switch kept loot panel; corpse clone reused, 2 `ComplexStashPanel.Close replaced`, 1 `UnConfigure skipped`, 1 held-corpse reuse, 2 teardowns; 7 `timing: defer` lines; 0 TSB failures/circuit/sweep; `ErrorLog.log` 0 bytes; external: 1 missing Scav quest.
  - `2.3.0-diag` `9280C1F3` Run B (`[Diagnostic] SimulateUnknownPatch = ComplexStashPanel.Show;GridView.CanDrag`, log saved `tsb-230\LogOutput-runB-simulated.log`, 236,611 bytes, 125 TSB lines): diag simulation attached to `ComplexStashPanel.Show` and `GridView.CanDrag`; `ComplexStashPanel.Show` listed `UNKNOWN`; `harmony neighbor GridView.CanDrag (unknown owner -> fold gridview-pool)`; report `13 TSB target(s) shared, 15 sensitive neighbor method(s), 2 unknown trigger source(s), autoFallback=True, blocked=corpse-keep, quick-access-keep, deferral, layout-pool, gridview-pool`; world start carries the same `compatBlocked`; still active: 25-slot prewarm (no corpse clone), DynamicMaps/LiveGearPreview prebuild shims, prebuilt panels, MainQuest warning skip, HUD 11/10, player panel/health/tab-switch keep; folded: no corpse clone prewarm, no held-corpse reuse, no `ComplexStashPanel.Close replaced`/`UnConfigure skipped`, 0 `timing: defer`; 0 TSB failures/circuit/sweep; `ErrorLog.log` 0 bytes; external: bot-handbook `node for item id ... is null` (EFT `Handbook.GetBasePrice` from `BotLootingData`), missing Scav quest. (Simulation attaches at plugin load, so the partial fold is applied before world start; the mid-raid partial-reset/flush callback is covered by the pure-logic predicates and code review.)
  - **User-visible behavior with UIFixes 7.0.2 + LootRadius 1.6.0 installed:** user confirmed inventory/container/corpse open/close stutters like vanilla (prewarm fix restored first-open prebuild/pools/deferral, but kept screen close/fast-show stays off by design because both mods patch `InventoryScreen.Show(full)`/`Close`/`ItemsPanel.Show`), while Gear <-> Health stays smooth; no defects reported. Documented in README Compatibility.
- **Builds:** release **140,800 bytes** SHA256 `B25700A28EE369E4F012F99C90CA915774D66851BCD2BCA8FF5CD9F25F1A7879`; `2.3.0-diag` **189,952 bytes** SHA256 `9280C1F30AC472D4A5AB8424775C442C804E341BADE6D616677714A4B235F85A`; `2.3.0-dev` **237,056 bytes** SHA256 `C6CC96F5813EFB1FAD7BB85ABC9C8887075286DC2F49E9D1FB30460A430F8074`; all 0 warnings/0 errors; release audit PASS 16/16; `spt-il2cpp-doctor scan` CLEAN; tests 17/17.

### v2.4.0 (Phase 2): ContainersPoolRuntime module split, single version source, CI

- Goal: split the 5,926-line `ContainersPoolRuntime.cs` into cohesive feature modules with identical behavior, make the version single-sourced, and add CI for the pure-logic tests. No behavior change intended.
- **Module split (partial class, code moved verbatim):** `ContainersPoolRuntime` is now `internal static partial class` across 11 files. Line-range partition of the original class body; reassembly check verified the concatenated module bodies equal the original class body byte-for-byte before header edits; each module has balanced braces and preprocessor blocks; no methods/fields added, removed or edited. Files (lines incl. header): `ContainersPoolRuntime.cs` core/shared state, feature gates, raid lifecycle/reset, error accounting and logging (1,373); `ContainersPoolRuntime.Prewarm.cs` (894); `ContainersPoolRuntime.Teardown.cs` pending closes + parking (363); `ContainersPoolRuntime.Panels.cs` ItemsPanel fake-inactive, tab switch, Quick Use bar, health panels (716); `ContainersPoolRuntime.ScreenKeep.cs` kept-close/fast-show + DynamicMaps/HealthyInventory shims (474); `ContainersPoolRuntime.PrepareRepair.cs` (142); `ContainersPoolRuntime.Containers.cs` loot/player ContainersPanel + SimpleStash keep + open-request handling (293); `ContainersPoolRuntime.Corpse.cs` (639); `ContainersPoolRuntime.EquipmentTab.cs` (219); `ContainersPoolRuntime.Pools.cs` slot pool, GridView-clone pool, ContainedGridsView pool (704); `ContainersPoolRuntime.Deferral.cs` (396). Release types unchanged (16).
- **Single version source:** `<VersionPrefix>2.4.0</VersionPrefix>` in `TushonkaStutterBegone.csproj` is the only version literal; `Plugin` is `partial` and the MSBuild target `TSBGeneratePluginVersion` writes `$(IntermediateOutputPath)PluginVersion.g.cs` (`public const string PluginVersion = "$(Version)";` using `%3B`-escaped semicolons), so release `2.4.0`, `-diag` `2.4.0-diag` and `-dev` `2.4.0-dev` all derive from csproj `VersionPrefix` + build-mode suffix. Removed the duplicated `#if TSB_PROFILING/#elif TSB_DIAG` const block in `Plugin.cs`. Audit still sees the literal `PluginVersion = "..."` and `AssemblyInformationalVersion` match.
- **CI:** `.github/workflows/ci.yml` (push to main, PRs, workflow_dispatch) runs `dotnet run --project tests/TsbLogicTests/TsbLogicTests.csproj -c Release` on ubuntu-latest with .NET 10; the mod build itself needs SPT 5.0.1 interop assemblies and stays local. `tools/audit-release.ps1` example updated to `-ExpectedVersion 2.4.0`.
- **Validation:** release / `2.4.0-diag` / `2.4.0-dev` all 0 warnings/0 errors, versions 2.4.0 / 2.4.0-diag / 2.4.0-dev; tests 17/17; release audit PASS 16 checks/16 types (`-ExpectedVersion 2.4.0`); `spt-il2cpp-doctor scan` CLEAN. `2.4.0-diag` normal run (`tsb-240\LogOutput-2.4.0-diag-normal.log`, 241,206 bytes, 2,147 total log lines, 147 TSB lines): loaded `2.4.0-diag`; compat report `12 TSB target(s) shared, 15 sensitive neighbor method(s), 0 unknown trigger source(s), autoFallback=True, blocked=quick-access-keep, layout-pool, gridview-pool`; world start carries same `compatBlocked`; prewarm 25 slot views + corpse clone; `DynamicMaps saw deploy-warmed off-canvas InventoryScreen as inactive`; `LiveGearPreview prebuild ShowForGear forced inRaid=true`; `prebuild: first open uses prebuilt player panels`; `MainQuestUnreadWarning.Show skipped`; HUD 11 hide / 10 show; player panel keep, health keep, Gear/Health tab switch kept loot panel; corpse clone reused, 2 `ComplexStashPanel.Close replaced`, 1 `UnConfigure skipped`, 1 held-corpse teardown; 17 `timing: defer` lines; 2 `world: raid UI reset` (`world-start`, `non-raid-screen` exit); 0 TSB failures/circuit/sweep; `ErrorLog.log` 0 bytes; external noise only (HarmonyX `__Generated` type-load warning, Unity prewarm-shot NRE warnings, missing Scav quest). User reported behavior identical to the pre-split run, no issues; inventory/container/corpse open/close stutter as expected with UIFixes+LootRadius, Gear<->Health smooth. Differences vs the 2.3.0-diag normal run are gameplay-path counts only (HUD 11/10 vs 15/14, defer 17 vs 7, resets 2 vs 1).
- **Builds:** release **140,800 bytes** SHA256 `C79AF7DF17218113B68825AC315C93CBCACF68348F93704875EF62C13DEE5635`; `2.4.0-diag` **189,952 bytes** SHA256 `B45F000D7BF2C03598870E783B6B2B68AC8FB37355F6EF4DD2B9F49FE055E2DA`; `2.4.0-dev` **237,056 bytes** SHA256 `B56496BCE3551A5AFEBCE5F1A879079DB3D8BF59724B6ED8F0DCE98F1E12C641`.

- **Release smoke test:** release DLL **140,800 bytes** SHA-256 `C79AF7DF17218113B68825AC315C93CBCACF68348F93704875EF62C13DEE5635` deployed (2.4.0-diag backed up; audit PASS on the deployed file); all mods installed; user: "Test done, no issues to report". `tsb-240\LogOutput-2.4.0-release-smoke.log`: `LogOutput.log` 2,078 lines / 209,772 bytes; `ErrorLog.log` 0 bytes; config recreated as 4 release keys (`AutoFallback=true`, `Enabled=true`, `Prewarm=true`, `DeferredBudgetMs=0.5`; header now `created by plugin v2.4.0`); TSB lines only `Loading [Tushonka-Stutter-Begone 2.4.0]`, two standard Il2CppInterop warnings (`UIElement.Close` share-body, `GameObject.get_activeSelf` inlined), `Registered mono type TushonkaStutterBegone.ModRuntime`, `Tushonka-Stutter-Begone 2.4.0 loaded.`; zero `compat:` / `keep-alive:` / `prewarm:` / `prebuild:` / `timing:` / `defer:` / `world:` / `compatibility fallback` lines and no TSB warnings/errors; no `events-*.jsonl` directory. External noise only: bot-handbook `node for item id ... is null`, missing Scav quest `6b3675ba4b37c931083f67ec`, hideout `Trying to get owner of discarded item: ... pocket2` trampoline error.
- **v2.4.0 release artifacts:** `Tushonka-Stutter-Begone-2.4.0.zip` **65,163 bytes**, SHA256 `94641EFEEA970E2F8DDBEBDEA05332030173424E18CC935690DA6100B880D902`; `Tushonka-Stutter-Begone-2.4.0-dev.zip` **98,468 bytes**, SHA256 `31826F3774184A798166D2E5CCD788EDBD8B49D1F89EC4CF5706A568090E5A8B`. ZIP contents: `BepInEx/plugins/Tushonka-Stutter-Begone/TushonkaStutterBegone.dll`, `LICENSE`, `README.md` (dev adds `DEV-README.txt`); `testzip` OK; embedded DLL SHA-256 matches the standalone build artifacts (release `C79AF7DF...5635`, dev `B56496BC...C641`); embedded README matches repo README. Published as GitHub releases `v2.4.0` (standalone release DLL + release ZIP) and `v2.4.0-dev` (prerelease; standalone dev DLL + dev ZIP) with notes in `tsb-240\release-240\notes.md` / `tsb-240\release-240-dev\notes.md`.

### v2.5.0 compatibility completion: kept screen with UIFixes + LootRadius, scoped pools with Keycard Pouch

- Goal: restore TSB's kept-screen close/fast-show with UIFixes and LootRadius and restore the layout/GridView pools with Keycard Pouch, so plain inventory open/close, containers, corpses and Gear<->Health stay smooth with all three mods installed.
- **UIFixes 7.0.2 / 7.1.0 (Phase A - kept screen):**
  - Decompiled both releases: `InventoryShowPatch.Postfix` on `InventoryScreen.Show(full)` does `WindowManager.Instance.Clear()` in raid (`Plugin.InRaid()`) and only out of raid schedules `RestoreWindows(...)` one frame later; `InventoryClosePatch.Prefix` on `InventoryScreen.Close` only calls `WindowManager.Instance.SaveWindows()`.
  - HarmonyX `HarmonyManipulator` emits every prefix unconditionally (bool results are ANDed into `__runOriginal`; no short-circuit) and runs all postfixes regardless of whether TSB's bool prefix skipped the original. Therefore UIFixes's raid `Clear()`/`SaveWindows()` still run around TSB's skipped `Show(full)`/`Close`; out of raid TSB never keeps the screen. No replay code needed.
  - `UIFixesCompat`: removed `DisableScreenKeep`; added `HandlesQuickAccess => KnownActive`; `KeepQuickAccess` stays folded (UIFixes `FixVisibilityPatch` owns quick-bar visibility). `ScreenKeepAllowed` = `KeepScreen & KeepPanels & KeepHealth & (KeepQuickAccess | UIFixesCompat.HandlesQuickAccess)` so unknown mods folding quick-access still block screen keep. Removed UIFixes checks from `NoteCloseAction`, `TryKeepScreenOnClose`, `TryFastShowScreen`.
  - Known/verified in game: kept close + fast-show lines active with UIFixes 7.0.2 and 7.1.0; Quick Use bar visibility as intended; Look/peek etc. unaffected; hideout inventory window save/restore normal.
- **LootRadius 1.6.0 (Phase B - kept screen + nearby-panel bridge):**
  - Source: `LootPanelOpenPatch.PatchPostfix` is an async void postfix on `ItemsPanel.Show`; it increments `_showCount`, returns unless `inRaid && lootItem == null`, awaits `__result`, checks `showCount != _showCount || __instance == null || __instance._wasClosed`, then `new LootRadiusPanel().Show(itemsPanel, player, sourceContext, inventoryController, sortingTable, searchAvailability, currentTab)`. `LootRadiusPanel` creates a fake stash + `ReferenceGrid` id `lootRadiusGrid`, scans `Physics.OverlapSphere` + line of sight around `MainPlayer`, registers `Close` on `itemsPanel.UI`, sets `Current`, calls `_stashPanel.Show(...)` and sets `ItemUiContext.Instance._rightPanelItem = Array.Empty<CompoundItem>()`. Drop/throw patches use `LootRadiusPanel.Current`.
  - TSB skips `Show(full)`/`ItemsPanel.Show` on fast-show and skips `Close` on kept close, so the old panel stayed `Current` while hidden and no fresh scan happened on reopen. Bridge in `LootRadiusCompat`:
    - `CapturePlainOpen(...)`: TSB's existing `ItemsPanel.Show` prefix hook extended with `sourceContext, inventoryController, currentTab, sortingTable, searchAvailability`; stores them when `KnownActive && inRaid && lootItem == null`.
    - `OnKeptScreenClose()` (called from `TryKeepScreenOnClose` after hiding): invokes `LootRadiusPanel.Current.Close()` via cached reflection and nulls the private `_stashPanel` field, so the still-registered `ItemsPanel.UI` disposable becomes a harmless no-op later (no double Close).
    - `OnFastShow(itemsPanel, itemContext, inventoryController)` (called from the eligible fast-show branch after LiveGearPreview re-show): bumps `LootPanelOpenPatch._showCount` (invalidates in-flight async postfixes), closes any leftover `Current`, creates `new LootRadiusPanel()` and invokes `Show(itemsPanel, MainPlayer, itemContext ?? capturedSourceContext, inventoryController, capturedSortingTable, capturedSearchAvailability, capturedCurrentTab)` -> fresh nearby scan and fresh panel in the kept SimpleStashPanel. All reflection members (`LootRadiusPanel` type/ctor/`Show`/`Close`/`Current`/`_stashPanel`, `LootPanelOpenPatch._showCount`) are resolved and verified at init; if any is missing, `ScreenKeepBridgeAvailable=false` keeps the shim allowlisted with `DisableScreenKeep=true` (vanilla Show/Close, safe degraded mode).
  - Validation runs showed ~23-39 kept-close/fast-show cycles per session with zero bridge failures; nearby panel refreshed at the new position, drops/pickups/throws worked, quest-item drag lock intact.
- **Keycard Pouch 1.5.2 (Phase C1 - scoped pooling):**
  - Decompiled `PouchMapsUi.Apply`: attaches `KeycardPouch.PouchMapsView` to the pouch's `ContainedGridsView` when item `StringTemplateId == "6a1f0c0e0a11a00000000001"`; `PouchMapsView.Build` reparents the GridViews (grid IDs start with `6a1f0c0e0a11a000000000`) into its map-selector layout.
  - `KeycardPouchCompat.FoldFeatures` is now `TsbFeature.None`. `IsPouchItem(item)` (template ID) makes `TryTakePooledGridForCreateGrids` and `RememberCreatedGrids` skip pouch layouts entirely. `ContainsPouchGrids(view)` (grid-ID prefix scan on `ContainedGridsView.GridViews`) makes `TryRecycleGridsForCleanup` forget `GridKeys`/`GridViewTemplates` entries and return false so vanilla Close+Destroy runs (`PouchMapsView.OnDestroy` cleans up). Normal containers/corpses keep `GridPool`, `GridViewPool` and layout-template prewarm active while Keycard is installed.
  - All-mods run: `prewarm: 77 rig/backpack layout(s) queued for template prewarm`, `grid-pool: reused ContainedGridsView (L:blackrock)`, `grid-pool: reused pooled GridView clone instead of Instantiate`, grid-pool recycled lines; pouch slot inserted, 18-grid map selector opened and switched repeatedly, no Keycard/pool errors.
- **LootRadius + SimpleStash tab keep (Phase C2):**
  - `LootRadiusCompat.IsFakeStashItem(item)` checks whether `item.Grids` contains the `lootRadiusGrid` ReferenceGrid. TSB tracks `_simpleLootIsFakeStash` in `OnSimpleStashShowFinished`; `TrySkipSimpleStashShow` and `TryKeepSimpleStashOnClose` now exclude only the fake nearby stash instead of disabling SimpleStash tab-switch keep for all LootRadius sessions, so real container loot keeps its Gear<->Health keep.
  - All-mods/U71 runs logged `loot: SimpleStashPanel.Close skipped across Gear/Health tab switch (kept visible)` and `kept container loot panel across Gear/Health tab switch (SimpleStashPanel.Show skipped)` with the container loot panel staying visible/working.
- **Source changes:** `UIFixesCompat.cs`, `LootRadiusCompat.cs` (rewritten bridge), `KeycardPouchCompat.cs`, `ContainersPoolRuntime.cs` (ScreenKeepAllowed + `_simpleLootIsFakeStash` reset), `ContainersPoolRuntime.ScreenKeep.cs` (UIFixes flag removed, LootRadius bridge calls), `ContainersPoolRuntime.Panels.cs` (flag removal), `ContainersPoolRuntime.Containers.cs` (fake-stash exclusion), `ContainersPoolRuntime.Pools.cs` (pouch exclusions), `Patches.cs` (ItemsPanel.Show prefix extra args -> `CapturePlainOpen`), csproj `<VersionPrefix>2.5.0</VersionPrefix>`. Release types unchanged (16); no config changes; release logging unchanged (bridge lines are `LogNote`, stripped from release).
- **Validation (all with 2.5.0-diag `BF08898537EA2C18E9230A19A83ECDD7DD69F224CD2412812A90DC8A3742C05F`, 196,096 bytes):**
  - **Run U (UIFixes 7.0.2 only; LootRadius + Keycard disabled):** log `tsb-250\LogOutput-runU-uifixes-only.log` 225,812 bytes / 2,036 lines; 10 plugins; `uifixes: version 7.0.2.0, compatibility active (kept screen active; ...)`; report `9 TSB target(s) shared, 13 sensitive neighbor method(s), 0 unknown trigger source(s), blocked=quick-access-keep`; `keep-alive: raid InventoryScreen.Close skipped`, `PlayerInventoryController.SetNextProcessLocked(false) mirrored on fast-show`, `LiveGearPreview preview re-shown after TSB fast-show`, `raid InventoryScreen.Show(full) skipped`; prewarm/prebuild/corpse/pools/deferral active; 0 TSB errors/failures; `ErrorLog.log` 0 bytes; external: missing Scav quest. User: smooth inventory/container/corpse restored; UIFixes functionality, Quick Use bar and hideout inventory working; no oddities.
  - **Run L (LootRadius 1.6.0 only; UIFixes + Keycard disabled):** log `tsb-250\LogOutput-runL-lootradius-only.log` 214,481 bytes / 1,796 lines; 10 plugins; `lootradius: version 1.6.0.0, compatibility active (kept screen enabled with nearby-panel fast-show bridge; ...)`; report `7 TSB target(s) shared, 6 sensitive neighbor method(s), 0 unknown trigger source(s), blocked=none`; repeated `lootradius: nearby panel closed on kept screen close` / `rebuilt on fast-show (kept screen)` cycles with 0 bridge failures; prewarm/prebuild/corpse/deferral active; 0 TSB failures; `ErrorLog.log` 0 bytes; external: bot-handbook node null, missing Scav quest; no LootRadius errors. User: nearby list fresh, drops/pickups/quest lock, container/corpse and Gear<->Health smooth; all as expected.
  - **Run All (all mods; UIFixes 7.0.2 + LootRadius 1.6.0 + Keycard Pouch 1.5.2 + DynamicMaps/HealthyInventory/LiveGearPreview/SPTushonka/CM):** log `tsb-250\LogOutput-runAll-allmods.log` 295,441 bytes / 2,465 lines; 12 plugins; all three compat lines active (`keycardpouch ... layout + GridView pools active, pouch grids excluded from pooling`, `lootradius ... kept screen enabled with nearby-panel fast-show bridge`, `uifixes ... kept screen active`); report `12 TSB target(s) shared, 15 sensitive neighbor method(s), 0 unknown trigger source(s), blocked=quick-access-keep`; 28 `lootradius: nearby panel closed on kept screen close` / 23 `rebuilt on fast-show`, 0 bridge failures; 77 layouts queued for prewarm; `grid-pool: reused ContainedGridsView (L:blackrock)` + `reused pooled GridView clone` + recycle lines; SimpleStash container tab-switch keep lines; corpse clone reuse/held reopen/Close replaced x2; deferral 10; 0 TSB failures/circuit/sweep; `ErrorLog.log` 0 bytes; external noise: Keycard auto-fill `server rejected 67c04dac9320f644db06f45c: Can not execute`/`failed=1` (user-triggered auto-fill), Keycard "No backpack or secure container in the container panel" warnings on corpse panels, HealthyInventory effect-icon coroutine warnings, bot-handbook node null, missing Scav quest. User: everything worked perfectly.
  - **Run U71 (all mods; UIFixes 7.1.0 instead of 7.0.2):** log `tsb-250\LogOutput-runU71-uifixes710.log` 240,357 bytes / 2,136 lines; `uifixes: version 7.1.0.0, compatibility active (kept screen active; ...)`, same report/folds (`blocked=quick-access-keep`); 14 bridge closes / 11 rebuilds, 0 failures; pools + container tab keep lines active; 0 TSB failures; `ErrorLog.log` 0 bytes; external: bot-handbook node null, missing Scav quest. User: no issues. After the run the test install was restored to UIFixes 7.0.2 (7.1.0 DLLs kept in `plugins_disabled\UIFixes-7.1.0`).
- **Builds:** release **145,920 bytes** SHA256 `B7FAE55EF64FAAAE5CA280E05EB050F301E48F3FB17E94A473D1F1B60405C7BA`; `2.5.0-diag` **196,096 bytes** SHA256 `BF08898537EA2C18E9230A19A83ECDD7DD69F224CD2412812A90DC8A3742C05F`; `2.5.0-dev` **243,200 bytes** SHA256 `DE97E2F3FFFF105F898DD578A745B36370210A2BB3F9442CC86B3E2B4B837D96`; all 0 warnings/0 errors; tests 17/17; release audit PASS 16/16 (`-ExpectedVersion 2.5.0`); `spt-il2cpp-doctor scan` CLEAN.

- **Release smoke test:** release DLL **145,920 bytes** SHA-256 `B7FAE55EF64FAAAE5CA280E05EB050F301E48F3FB17E94A473D1F1B60405C7BA` deployed (2.5.0-diag backed up; test install restored to UIFixes 7.0.2 with LootRadius 1.6.0, Keycard Pouch 1.5.2, DynamicMaps, HealthyInventory, LiveGearPreview, SPTushonka, Configuration Manager); user: "Test done". `tsb-250\LogOutput-2.5.0-release-smoke.log`: `LogOutput.log` 1,988 lines / 201,408 bytes; `ErrorLog.log` 0 bytes; config 4 release keys (`AutoFallback=true`, `Enabled=true`, `Prewarm=true`, `DeferredBudgetMs=0.5`; header `created by plugin v2.5.0`); TSB lines only `Loading [Tushonka-Stutter-Begone 2.5.0]`, two standard Il2CppInterop warnings (`UIElement.Close` share-body, `GameObject.get_activeSelf` inlined), `Registered mono type TushonkaStutterBegone.ModRuntime`, `Tushonka-Stutter-Begone 2.5.0 loaded.`; zero `compat:` / `keep-alive:` / `prewarm:` / `prebuild:` / `timing:` / `defer:` / `world:` / `lootradius:` bridge / `compatibility fallback` lines and no TSB warnings/errors; no `events-*.jsonl` directory. External noise only: bot-handbook `node for item id ... is null`, missing Scav quest `6b3675ba4b37c931083f67ec`.
- **v2.5.0 release artifacts:** `Tushonka-Stutter-Begone-2.5.0.zip` **67,530 bytes**, SHA256 `926217A0559741F82C2B5D2482DA718ECA814C5D347C9256DB92FB8A42294623`; `Tushonka-Stutter-Begone-2.5.0-dev.zip` **101,209 bytes**, SHA256 `7B4D8F9A69E8F3C94EB1D7F05C0D254DA0A6995E2FA154C0B4A6BAE4ACF874E1`. ZIP contents: `BepInEx/plugins/Tushonka-Stutter-Begone/TushonkaStutterBegone.dll`, `LICENSE`, `README.md` (dev adds `DEV-README.txt`); `testzip` OK; embedded DLL SHA-256 matches the standalone build artifacts (release `B7FAE55E...C7BA`, dev `DE97E2F3...7D96`); embedded README matches repo README. Published as GitHub releases `v2.5.0` (standalone release DLL + release ZIP) and `v2.5.0-dev` (prerelease; standalone dev DLL + dev ZIP) with notes in `tsb-250\release-250\notes.md` / `tsb-250\release-250-dev\notes.md`.

### Post-release code review and cleanup (v2.5.0 source, no behavior change)

- Full source/docs/tooling review after 2.5.0: no functional defects found; changes were outdated/unnecessary cleanup only.
  - Stale comments corrected: `_worldEnding` / `OnWorldEnding` no longer claim a `GameWorld.Dispose` hook (world end is driven by the liveness watchdog / reset paths), and layout-pool prewarm comments no longer cite Keycard Pouch as folding the pool (2.5.0 excludes only pouch grids instead).
  - `ContainersPoolRuntime.Prewarm` corpse-warm step replaced the dummy `var unused` local with a discard (`_ = owner.ContainerName;`) plus comment; compiled output unchanged.
  - `tools/audit-release.ps1`: example version 2.5.0, removed stale forbidden identifiers from older releases, added diag phrase/binary guards for LootRadius bridge strings (`lootradius: `, `nearby panel rebuilt`, `nearby panel closed`).
  - `analysis/*.py`: removed the legacy `C:\SPT\InventoryProfiler` / `inventory-events-*.jsonl` fallback.
  - `.gitignore` now ignores `build-*/`; untracked scratch files were removed from the working tree.
  - README streamlined for 2.5.0 (current kept-screen behavior, single kept-screen performance table, compact verification); RESEARCH-NOTES build-modes section updated to release/diag/dev and the 2.5.0 single-version source.
- Verification: rebuilt release / diag / dev from the cleaned source -> byte-identical SHA256 to the validated/published 2.5.0 builds (`B7FAE55EF64FAAAE5CA280E05EB050F301E48F3FB17E94A473D1F1B60405C7BA` release 145,920 bytes; `BF08898537EA2C18E9230A19A83ECDD7DD69F224CD2412812A90DC8A3742C05F` diag 196,096 bytes; `DE97E2F3FFFF105F898DD578A745B36370210A2BB3F9442CC86B3E2B4B837D96` dev 243,200 bytes); tests 17/17; updated release audit PASS 16/16 (`-ExpectedVersion 2.5.0`); `spt-il2cpp-doctor scan` CLEAN. No runtime behavior change, so the published 2.5.0 release/dev artifacts remain current.

### v2.5.x dev workflow: retire in-mod profiler, profile with SPT-Telemetry

- Decision: frametime-spike profiling moves to SPT-Telemetry v3.0.2 (70-column QPC frame ring, F10 last-60s bundles, `telem explain/timeline/waits/probe/gpuprobe/alloc/bench`, ETW/PresentMon). TSB keeps only its diagnostic build (LogNote/LogInfo/LogOnce, compat report, SimulateUnknownPatch) for correctness debugging.
- Removed from TSB: `ProfilerRuntime.cs`, `EventLogWriter.cs`, `Models.cs`, `Diag.cs`, `analysis/detail_events.py`, `analysis/summarize_events.py` (and the `analysis/` folder), every `TSB_PROFILING` block/timer/hook (`KcBegin/KcMark/KcEnd`, `CallScope __state` params, layout/corpse/prewarm timing probes, `Profiling\Enabled` config, `SetProfilingActive`/`ProfilingActive`), the `-p:Profiling=true` / `-dev` build mode, and the profiling-only `Diz.Jobs`/`RenderStack` references. `NoteFirstOpenContext` (profiling-only helper) was removed with its call site; `ModRuntime.OnApplicationQuit` (empty profiling shutdown hook) was dropped.
- Added `TelemetryBridge.cs` (compiled only when `Diagnostic=true`, excluded from release via csproj):
  - reflection-only resolution of `ODT-Telemetry` / `OdtTelemetry.TelemetryBus` (no compile-time dependency, silent no-op when Telemetry is not installed); `Initialize()` at plugin load and cheap `Tick()` retry from `ModRuntime.Update` until the assembly appears;
  - `RegisterSnapshot("tushonka", ...)` returns live state: version, frame, enabled/prewarm/hook/keep flags, error count, world alive, `blocked`, per-shim compat active flags + LootRadius bridge, kept-screen/panel/quick/corpse state, prewarm stages, deferral queue/budget, slot/grid/GridView pool sizes; exported as `snapshots/ext_tushonka.json` in F10 captures and readable live via `telem snap tushonka`;
  - `LogNote`/`LogInfo`/`LogOnce` (TSB_DIAG only) now also call `TelemetryBridge.EmitLog(context, message)` -> `TelemetryBus.EmitEvent("tsb-log", context, {context, message})`, so TSB transitions appear QPC/frame-stamped in `events.jsonl` and `telem timeline`/`explain`/`REPORT.html`. Release builds contain none of this code.
- Audit updated: `tools/audit-release.ps1` now also rejects `TelemetryBridge`, `BuildTelemetrySnapshot`, `OdtTelemetry`, `ODT-Telemetry`, `TelemetryBus`, `tsb-log` (decompiled and binary scans).
- Verification (clean source): release build 145,408 bytes SHA256 `4217B4F3C621C6E82F5B62C5AC7E14C1736C56907487E299E18BBA87FD7B13E4`; diagnostic build 200,192 bytes SHA256 `C198725D77D7BE0EAE6660FDCF82BE9D39854E09A654142F0D27C7AA2C8BF3AA`; both 0 warnings/0 errors; tests 17/17; updated release audit PASS 16/16 (`-ExpectedVersion 2.5.0`); `spt-il2cpp-doctor scan` CLEAN. The release hash differs from the published 2.5.0 DLL only by removed profiling metadata (the `[Conditional("TSB_PROFILING")]` attributes, the dead `NoteFirstOpenContext` method/call and the empty `OnApplicationQuit` method); no runtime behavior change. In-game validation with Telemetry installed is pending (Telemetry is installed separately when profiling runs).

### v2.6.0 release: Telemetry profiling migration

- Version bump 2.5.0 -> 2.6.0 for the profiling/tooling release: in-mod profiler retired, diagnostic-only optional SPT-Telemetry bridge added; release runtime behavior unchanged from 2.5.0 (release diff is only removed profiling metadata/dead profiling code).
- Builds: release **145,408 bytes** SHA256 `5DD99220AF14A39EE068EA7893C0970831BECFD85299382750F957446C54A01A`; diagnostic **200,192 bytes** SHA256 `85F4F1174DDFAD2117607EDAE37C73BDD7691A689A84E492B20F86D48B03C64C`; both 0 warnings/0 errors. Tests 17/17; updated release audit PASS 16/16 (`-ExpectedVersion 2.6.0`); `spt-il2cpp-doctor scan` CLEAN.
- Release ZIP `Tushonka-Stutter-Begone-2.6.0.zip`: **67,102 bytes** SHA256 `84388CF78D57045AD89031FA133EF65578CA7AD95C39041D1B336B3D9A0EB7A5`; entries `BepInEx/plugins/Tushonka-Stutter-Begone/TushonkaStutterBegone.dll` (145,408 bytes, matches build), `LICENSE`, `README.md`; `testzip` OK. No `-dev`/profiling prerelease for 2.6.0 (the `v2.5.0-dev` release was the last profiling build; profiling now uses SPT-Telemetry).

### v2.9.0 cumulative release: raid Tasks & Overall tab pass, framerate-agnostic pacing, compatibility

All post-2.6.0 work landed together as **2.9.0** (no 2.7.0/2.8.0 releases). Release behavior is fixes-only as before: 4 config keys (`General\Enabled`, `General\Prewarm`, `General\DeferredBudgetMs`, `Compatibility\AutoFallback`), loaded line + bounded compatibility-fallback warnings, no diagnostics/Telemetry/file output; diagnostic build keeps all probes/logs + `TelemetryBridge` + `SimulateUnknownPatch`.

#### Raid Tasks tab keep-alive, sub-tabs and virtual quest list

- `TasksScreen` keep-alive:
  - `TasksScreen.Close` is intercepted (`UIElement.Close` prefix branch) and replaced by an off-canvas move on top-level tab switches while the raid `InventoryScreen` stays tracking; `TasksScreen.Show` is fast-shown by restoring the kept hierarchy, refreshing transient selection/blocked state and running `TasksPanel.FilterSort`; live `NotesTask` quest subscriptions keep updating. Vanilla full `Show` still runs for the first open in a raid, non-raid screens, inventory close/flush and world/reset teardown.
  - Folded as `KeepTasks` (`TasksScreen`/`TasksScreen+<Show>...` rules).
- Story/Side sub-tab keep-alive:
  - `MainQuestTabView` (Story) and `TasksPanel` (Side/Daily) stay built off-canvas across sub-tab switches; live quest subscriptions stay attached; re-entering restores position and refreshes refs; Side <-> Daily filter changes flush the panel to a fresh vanilla/virtual Show. Torn down with the Tasks tab/compat fold/reset. Folded under `KeepTasks` (Story) and `TasksPanel` (quest list feature).
- Quest-list virtualization (`TasksPanel.Show`, 32+ quests):
  - EFT's `TasksPanel.Show` instantiates one `NotesTask` row per quest synchronously (465 quests -> 465 rows; ~51 ms start + total ~73 ms on the first Side open) and keeps every row active. TSB builds an empty native `ViewList`, virtualizes the order, and creates only viewport rows + overscan + expanded row; offscreen space uses `LayoutElement` gaps preserving scroll height; scrolling reuses/drops rows; pooled rows persist across sub-tab switches/opens.
  - Filtering/sorting/favorites/search call native handlers/comparers; small lists (<32) and non-raid screens stay vanilla.
  - Folded as `VirtualTasksList` (`TasksPanel.Show`, `TasksFilterManager.Validate`, `TasksPanel.FilterSort`, `TasksPanel.Sort`).
  - Verified in capture `161927`: virtual Side list `11/465 rows`, first Side build total ~73 ms (one-time; native ~12 ms + virtual ~61 ms), subsequent opens 8-13 ms; scroll refresh 1-5 ms typical. Latest capture `175247` still shows the known one-time first Side build (~89 ms) on the first open in a raid.
  - Regression investigation: a diag-only one-time reward/objective UI hierarchy dump cost ~15 ms via Telemetry event logging (80 lines) on first task open; removed from diag builds. A suspected 18-20 ms `VirtualTasksList.RefreshViewport` `LayoutUtility.GetPreferredHeight` tail did not reproduce; `vtasks` probes showed `measure=0.0` and render 1-5 ms; added slow-refresh logging only.
- Side quest description objectives:
  - `QuestObjectivesView.StartCreateViewListOperation` prefix replaces `BindableViewList` with a plain `ViewList<Condition, QuestObjectiveView>` built from pooled rows (global pool max 48, `_destroyOnKill=false`, `_releaseView`, state cleanup via `view.UI.AddDisposable`). Progression: >8 conditions build first 8 rows immediately, queue the rest in `ObjectiveFillJob` (4 rows/frame, Stopwatch budget, first fill `Time.frameCount + 2`, paused while hidden, flushed/cancelled on list changes/dispose).
  - Result: 44-objective quest click 13.7 ms (`OpenTask=6.6`), next 15.2 ms, then 8.2-10.6 ms fill frames (was 31.8 + 39.9 + 13.6 ms).
- Side quest rewards:
  - Reward views pooled by prefab-name key (prefab templates are per-list children, so pointers differ); `QuestRewardList` roots pooled max 8; `ClearRewardContainer` prefix harvests active views/root via Close + detach into hidden pool root.
  - `ShowRewardList` prefix: empty lists return to vanilla early no-op; lists >2 rewards show header + first 2 rows immediately and queue `RewardFillJob` (1 row/frame, budget, `EarliestFrame=+1`); immediate 2-row paths reuse pool; fallback vanilla on failure.
  - `ShowInitialBlock<Quest>` fully replaced (patched via `MakeGenericMethod(typeof(Quest))` because the generic call site needs the concrete instance) to harvest/recycle the starting-equipment `QuestRewardList` + views (`isStartRewards=true`, `showUnknown = QuestStatus >= Started`, title `"QuestInitialsEquipment"`, `Rewards[Started]`).
  - Verified reward pool 0 misses; typical side open click 9-12 ms (`OpenTask 1.7-5.4`), heavy 9-reward lists ~10-15 ms.
- Story linked-items: `MainQuestLinkedItemsListView.Show(links)` pooled replacement keeps instantiated views under list container, re-runs `Show` only for new links; public `Show` (subscriptions) unchanged.
- Tasks prewarm: after the Side list first builds, a hidden active root `TSB_QuestPrewarmPool` under `TasksScreen` warms 48 objective views, 2 reward lists and reward views by prefab key (item 10, stat 8, trader 2, common 3, stash 2, quest 2, custom 2, unknown 2), then stages 0-6 including `ShowDescription<Quest>` on the cheapest inactive row with a warm one-objective subset; cleanup harvests objective/reward/info/initials containers. Runtime warm ran on frame 1 (`runtime warm done 37.8 ms f=1`). Pool/prewarm drops cleanly on reset.
- IL2CPP/Harmony lessons:
  - Patching `GameObjectExtensions.InstantiatePrefab<QuestRewardList>` installs but never fires (call site uses generic-shared direct call); `MakeGenericMethod` + patch works for `NotesTaskDescriptionShort.ShowInitialBlock<Quest>`, `ShowRewardsBlock<Quest>`, `ShowDescription<Quest>`.
  - Private `DestroyAllChildren(Transform,bool)` fails Harmony IL compile; `LayoutRebuilder.Rebuild`, `TMP_Text.Rebuild`, `CanvasUpdateRegistry.PerformUpdate`, `Toggle.Set` all patch fine.

#### Overall tab: stats cache, staged rows, hidden deploy warm, keep-hidden tab

- Cold path diagnosis (before 2.9.0 fixes):
  - First raid Overall open click 25.8 ms wall (30.4 ms main-thread), `Overall.Show=12.6 ms`: `Toggle.Set=5.0` (first Over tab on-transition + `UpdateStatistics` callback: `FillStats` + stats Close/restore), `StatisticsSpawn.SpawnStats=2.4` (StatInfoFactory + 6 `Add*Stats` + list/view setup), `PlayerModelWithStatsWindow.Show=1.7` (window show + SetImages 0.3 + ShortStats 0.1), `FillStats 0.5x2`, remaining ~2.4 ms panel/bindings; plus ~10.8 ms other Update (EFT tab/click + diag logging), next frames 11.6 (Canvas 2.7, Layout 0.8x19, TMP 1.1x47) and 15.4 ms. A main-menu Overall visit beforehand proved the path was cold: raid open then `Overall.Show=2.7`, `PlayerModel.Show=0.6`, `SpawnStats=0.4`.
  - 3D preview model: while Overall is open `cam_count` +1, skinned meshes +6, `other_cams_ms` average **1.48 ms/frame** (~20% of median 7.5 ms frame) in capture `175247`; closing drops cam back to 1 and `other_cams_ms` to 0. This is vanilla's preview render cost and is left untouched while the tab is visible.
- Stats layout cache (`ContainersPoolRuntime.Overall.cs`):
  - `StatisticsSpawn.SpawnStats` prefix + `CreateVerticalGroup` postfix + `UIElement.Close` branch cache spawned stat-group roots per `(profile.Pointer, counters.Pointer, type)`: Close parks entries; repeat SpawnStats restores parked roots instead of rebuilding; new keys build vanilla with tracked roots; max 6 entries, oldest evicted/destroyed; cache cleared/destroyed on reset/teardown/feature disable.
  - `StatGroupView.Show` replacement (`OverallRows.cs`): light show (active/header/caption/icon) + `StatRowFillJob` deferred rows (2-3 rows/frame, Stopwatch budget, paused while entry inactive, dropped on eviction/clear). Fixed PMC/Scav first-build spikes.
- Prewarm experiments/findings:
  - Template clones (`StatGroupView`/`StatItemView` warm clones) + deferred rows fixed the async row-creation spikes.
  - Attempted clone-only `PlayerModelView.Show` prewarm logged `loaded 102 ms` but was ineffective: capture frames kept `cam=1` and unchanged skinned count, and it never called `InventoryPlayerModelWithStatsWindow.Show` (probe 1.7 ms); removed.
  - `StatInfoFactory` + `FillStats` prewarm only moved SpawnStats 2.4 -> 1.6 ms while adding 8.5 + 5.2 ms deploy frames; removed.
- Final hidden deploy warm (real path):
  - Uses `TarkovApplication.Exist(out app) -> app.Session`, `session.AllProfiles`, `session.OverallAccountStats`, current profile and player `InventoryController`, and calls the real hidden `OverallScreen.Show(profile, session, allProfiles, overallStats, controller, false, false)` under the off-canvas kept `InventoryScreen` (same cold path: panel Show/FillStats, SpawnStats build/deferred rows, Toggle.Set + callback, PlayerModelWithStatsWindow.Show + model loader/camera).
  - Cycles `_pmcToggle -> _scavToggle -> _overallToggle` after each variant's rows drain, warming all cached variants: 4 entries / 12 roots / ~210 stat rows, `prewarm done 821-855 ms` (model loaded ~317-361 ms, one-time variant switches each fill rows ~1.1-1.5 ms/frame within budget). Leave-active default is the Overall toggle variant.
  - Success cleanup calls `OverallScreen.Close`; Stopwatch 8 s cap; abort on first inventory open/reset clears cache and force-closes.
- Keep-hidden `OverallScreen` (removes TMP rebuild):
  - After the real hidden warm, the first real open was 15.3 / 12.8 ms (`Overall.Show=2.7`, no Toggle/SpawnStats), but the restore `SetActive(true)` on cached roots + tab reactivation forced `TMP.Rebuild 2.7x191` / `Canvas 5.9 ms`; the same TMP rebuild occurred on every reopen because vanilla `OverallScreen.Close` sets its GameObject inactive.
  - New hooks `OverallScreen.Show` / `OverallScreen.Close` (gated separately by `EnableOverallScreenKeep`; if either hook fails the stats cache still works and close falls back to vanilla). Close prefix performs vanilla cleanup (`PlayerModelWithStatsWindow.Close` kills model/camera, `OverallStatsPanel.Close`, `overall.UI.Dispose()` so `statsSpawn.Close` parks entries) and hides the still-active tab with a `CanvasGroup(alpha=0, interactable=false, blocksRaycasts=false)` instead of `SetActive(false)`. During that close, stats parking only clears `Active` and leaves the active variant's roots `activeSelf=true` so TMP text/mesh data stays warm; other variants remain inactive. Show prefix restores the saved CanvasGroup values; cache restore activates an already-active root set (no SetActive/TMP rebuild). Reset/cache clear force-closes the kept tab and destroys cached roots.
  - Final capture `175247`: first Overall open click **8.9 ms** -> **9.0 ms** -> 11.0/10.9/4.7/9.5 ms; `Overall.Show=1.1-1.2`, `OverallStats.Show 0.3`, `FillStats 0.2-0.3`, `PlayerModel.Show 0.5`; `Canvas 1.9 ms`, `Layout 0.7x12`, `TMP 0.8x40` (was 5.9 / 2.7x191); no follow-up TMP rebuilds. Reopen (`173907` f=8033): same `Overall.Show=1.2`, `Canvas 1.5`, `TMP 0.6x40`. Toggles: cache restores with zero builds, frames 11.7-12.2 ms, `Toggle.Set 6.1-6.3 x2` (max ~4.0-4.2) + `FillStats 0.2-0.3`.
  - While hidden, the kept tab has no 3D preview (closed), no UI event subscriptions (UI disposed), only the active variant's 3 cached roots stay active under alpha 0; when the inventory is closed the whole kept screen is off-canvas so nothing is rendered; memory retains 4 entries / 12 roots / ~210 rows.
  - Known log noise: the hidden prewarm's first `OverallStatsPanel.FillStats` throws one non-fatal NRE inside the il2cpp trampoline next to EFT's `Empty _formatTemplate in LocalizedText` warning; real opens fill correctly (`FillStats 0.2-0.3 ms`) and the tab works; left as a diagnostic-build note.

#### Framerate-agnostic pacing, deploy window, UI blur, QSO compat

- `QuietFrameGate.cs`: replaced the fixed `<12 ms` quiet test with observed-frame-time gating: baseline = 20th percentile over last ~2 s (max 512 samples), quiet when current <= `max(12 ms, baseline * 1.2)`, 2-frame cooldown after any frame above threshold, cached per frame. No target-FPS or refresh-rate lookup; works at 30/60/120/150 fps/uncapped; tests cover uncapped/120/60/30, lone spikes, regime changes and per-frame caching.
- Deploy window: starts at `GameWorld.OnGameStarted`, lasts 10 s or ends on first inventory/loot open; `BackgroundQuiet = deployWindowActive || QuietGate.IsQuiet`. Deploy-generated deferred work and prewarm stages (slots, grids, layouts, screen, prebuild, quest warning, Tasks pools, Overall warm) run one stage/frame during deploy loading instead of waiting for quiet frames, then fall back to normal quiet-frame pacing. No new config keys.
- `DisableUiBlur`: suppresses the RenderStack `InventoryBlur` post-process via `CameraManagerRs.Blur` / `CameraManagerMono.Blur` hooks (same pattern as earlier blur work); folded independently as `DisableUiBlur`.
- `QuestScreenOptimizationCompat.cs`: version-gated verification of Moxxaart-QuestScreenOptimization 1.0.x (assembly `QuestScreenOptimization`, GUID `com.moxxaart.questscreenoptimization`): checks its four patches (`TasksPanel.Show`, `FilterSort`, `Sort`, `TasksFilterManager.Validate`); QSO prefixes are no-ops in raid (`_isInRaid`) and it only virtualizes the out-of-raid Character > Tasks list, so TSB's raid Tasks keep/virtualization stay active with **no feature folded**; unsupported or missing-patch versions are treated as unknown owners (strict fallback). Fold rules include QSO's target types under `KeepTasks`/`VirtualTasksList`.
- Feature model now has 17 feature bits (added `KeepTasks`, `VirtualTasksList`, `DisableUiBlur` over prior set; `KeepMask` covers eight keep features). New fold rules cover `TasksScreen`, `MainQuestTabView`, `ScrollRectNoDrag`, `MainQuestLinkedItemsListView`, `QuestObjectivesView`, `NotesTaskDescriptionShort`, `QuestRewardList`, `StatisticsSpawn`, `StatGroupView`, `OverallScreen`, `TasksPanel`, `TasksFilterManager`, `CameraManagerRs`/`Mono`, `InventoryBlur`.
- Diagnostic-only `DiagQuestProbes.cs`: installs Harmony timing probes for Tasks/Overall/toggle/Canvas/Layout/TMP paths (`qprobe:` lines per frame), `vtasks:` slow refresh logs and overall prewarm logs; forwards via TelemetryBridge to events.jsonl for QPC-frame correlation. Canvas watch only logs when >=0.5 ms. Release builds compile all of it out (audit verifies no diag/Telemetry strings or types).

#### Validation and artifacts (v2.9.0)

- Build: release + diag both 0 warnings / 0 errors; single version source `VersionPrefix 2.9.0`.
- Tests: `TsbLogicTests` **26/26 passed** (feature masks, fold rules including Tasks/quest/Overall/blur/QSO, QuietFrameGate); CI updated same.
- Release audit: `tools/audit-release.ps1 -ExpectedVersion 2.9.0` **PASS (16 checks, 18 release types)** — 2 bounded log calls, 4 config binds, version 2.9.0, no profiler/diagnostic/Telemetry code or strings in decompiled text or raw binary.
- Release DLL: **237,056 bytes**, SHA-256 `7ACD4A72ADA88FDC56DE630859B6E4380AEEBDE6BCEE37B0B0BDFDFDD7E1F2D2`.
- Diagnostic DLL: **358,400 bytes**, SHA-256 `7052423FFA32585E6670E9243C038795B44EA7529F69140477F22E3CE5A925AD`.
- Release zip `Tushonka-Stutter-Begone-2.9.0.zip`: **106,621 bytes**, SHA-256 `85F430C6EC884B85AC4B63D483F4D769AECD107C2B7A7CDA32A7253ABE944F40`; entries `BepInEx/plugins/Tushonka-Stutter-Begone/TushonkaStutterBegone.dll` (237,056 bytes, matches build), `LICENSE`, `README.md` (matches repo README at package time, 27,818 bytes / SHA-256 `3F11261393E7FBA27A8E1A2DBD754F3785D13F394E35D2406109775C982086B0`); `tar -tf` verified entry paths.
- In-game validation: diag build `C1E560BC...` (pre-version-bump equivalent source; runtime code identical to release) tested by user across several raids/captures: Overall first open/toggles/close, Tasks side opens, final capture `175247` p50 6.92 ms / p95 10.20 ms / p99 17.70 ms; user reported "no stutter at all" on the final Overall/Tasks pass. Captures used during the pass: `161927` (Tasks/Side), `164849`/`165400` (Overall cache), `170657` (main-menu warm reference), `171014`/`171622` (Overall cold breakdown/model), `172816` (real hidden OverallShow prewarm), `173907` (variants + keep-hidden; first open 15.3 -> 2.7 Show; TMP fix next), `175247` (final 8.9 ms first open / TMP 0.8x40 / toggles cached).
- Release smoke test for the final 2.9.0 release DLL was not independently run (diagnostic build from same source validated in-game; release audit + logic tests passed). Compatibility from 2.5.0 validation carries; QSO 1.0.x allowlist added (not part of 2.5.0 test matrix).

### v2.9.1: FieldTerminal 1.2.x compatibility + corpse ContainersPanel fold-safety fix

- **Bug report (2.9.0 release + 30 mods):** bodies' pockets/rigs from other bodies stayed stacked on screen (screenshot showed Scav Vest, MK3 TV-104, Scav Vest under Loot/Body). Release log had 8x:
  `System.ArgumentException: An item with the same key has already been added. Key: TacticalVest at EFT.UI.ContainersPanel.Show`.
- **Root cause:** Maximozev-FieldTerminal 1.2.0 patches `SlotView.HighlightItemViewPosition`, so the auto-fallback folded TSB's `SlotPool` (+ `SlotDeferral`). With `SlotPool` folded, `ReclaimNonPlayerContainers` / `DetachBeforeClose` intentionally return early, but `TryKeepCorpseContainersActive` still skipped vanilla `ContainersPanel.Close`. Vanilla Close is what clears `_slotViews` and destroys the old SlotViews; skipping it left the old body's slot entries/objects alive. The next corpse's `ContainersPanel.Show` then hit `_slotViews.Add(TacticalVest, ...)` duplicate-key exception partway through, aborting the rebuild and leaving previous/new rigs visible together.
- **Fixes:**
  - `TryKeepCorpseContainersActive` now requires `CompatGuard.Allows(TsbFeature.SlotPool)` and checks `_slotViews` is empty and `_dogtagSlotView` is null after reclaim; otherwise it returns false so vanilla `ContainersPanel.Close` runs (clears dictionary, destroys slot views, disposes UI, deactivates). Corpse ContainersPanel keep-active is therefore disabled cleanly whenever slot pooling is folded.
  - Defensive guard in `TryFastComplexStashShow`: before the fast-show `ContainersPanel.Show`, if `_slotViews`/`_dogtagSlotView` are non-empty, call `panel._containersPanel.Close()` first so stale entries can never trigger the duplicate-key exception again.
  - First diagnostic validation (`AB38F98A…`): 0 duplicate-key errors; corpse flow logged reuse/held-close and 3 `other-corpse` urgent teardowns; unchanged corpse reopened from held UI.
- **FieldTerminal compatibility (`FieldTerminalCompat.cs`):**
  - Assembly `FieldTerminal`, version `1.2.0.0`, GUID/owner `com.maximozev.fieldterminal`.
  - Inspected FieldTerminal 1.2.0 patches: `SearchableItemView.Show` prefix `PdaInInventory.KeepInside` (if compound item is a PDA inside a SearchableSlotView, keeps its gameObject active and skips the vanilla battery view; otherwise runs vanilla), `GridView.HighlightItemViewPosition` postfix `GreenInGrid` (colors highlight panel green/tooltip when a USB PDA drive is dragged over a valid target), `SlotView.HighlightItemViewPosition` postfix `GreenInSlot` (colors empty/full/selected borders green for the same drag target). None touches TSB's pooled views, deferred grid/slot creation or animation state; the fallback had folded features only because SearchableItemView/GridView/SlotView are conservative sensitive classes.
  - New shim verifies version major 1 / minor 2 and that all three patch targets carry a FieldTerminal patch (assembly name or owner ID); when verified, `FoldFeatures = TsbFeature.None` and the owner/assembly is allowlisted in `CompatRegistry`. Unsupported versions or missing patches leave `KnownActive` false and the strict auto-fallback applies (bounded fallback warnings still in release).
  - Result: TSB keeps slot-pool, slot/grid deferral, layout-pool and gridview-pool active with FieldTerminal installed; bodies/corpses stay on the smooth pooled/kept path. StripperClips 2.0.0 (`GridView.CanAccept`) still folds `gridview-pool` only (not deferral/slot-pool/corpse keep).
  - Audit expected release types updated to include `FieldTerminalCompat`.
- **Validation log (patched diag `6C7DD805…`, full 30-plugin list):**
  - `compat: fieldterminal: v1.2.0.0 verified (PDA item/highlight patches only; slot/grid pools + deferral + corpse/container keep stay active)`.
  - Harmony neighbor report lists all three FieldTerminal patches as `(known owner)` (`SearchableItemView.Show` pre=1, both highlights post=1); no `compatibility fallback` lines for `com.maximozev.fieldterminal`; only conflict left is StripperClips `GridView.CanAccept` -> blocked=`gridview-pool`.
  - Corpse flow: kept EquipmentTab clone reused, `ComplexStashPanel.Close` replaced (loot UI held intact), `UnConfigure` skipped, no `TacticalVest` duplicate-key errors, FieldTerminal PDA/Map UI messages active. Only exception in log was the known non-fatal prewarm `OverallStatsPanel.FillStats` NRE (hidden deploy Overall warm; `Empty _formatTemplate in LocalizedText`).
  - User: "Test done, seem to have worked!"
  - A separate `DialogLaptopPresenter.Close` NRE observed in the prior 2.9.0 run (disposing a `StatisticsSpawn.CreateVerticalGroup` closure during FieldTerminal laptop/PDA teardown) did not recur in the 2.9.1 validation log; keep an eye on it if FieldTerminal users report laptop close errors.
- **Artifacts:**
  - Release DLL: **239,104 bytes**, SHA-256 `B33E5A667D7949494C571A5C30483A485E493D50C7D1419AB51BA19EDA6A7F73`; 0 warnings/0 errors; tests 26/26; `audit-release.ps1 -ExpectedVersion 2.9.1` PASS 16/16 (19 release types incl. FieldTerminalCompat, 2 bounded log calls, 4 config binds, fixes-only).
  - Diagnostic DLL: **360,960 bytes**, SHA-256 `658719F6B3371FCE710ADB66A0AAA990A3E23DCCAE38F53EA65297C84D01A22D`.
  - Release zip `Tushonka-Stutter-Begone-2.9.1.zip`: **107,938 bytes**, SHA-256 `F58E63912BDD16DEEBA2EDC2DDB42647762001342A93E5DF713BCCA356F0B1B6`; entries `BepInEx/plugins/Tushonka-Stutter-Begone/TushonkaStutterBegone.dll` (239,104 bytes, matches build), `LICENSE`, `README.md` (29,341 bytes, SHA-256 `503E3D3FC0E223ABC4466435647A536E76D7084A89952568BF3051FE2D6C07E0`); `tar -tf` verified.
  - Final 2.9.1 release DLL was built from the tested source; in-game validation used the same source as `2.9.0-diag` (AB38/6C7D builds) before the version-string bump. Release audit + logic tests passed after bump; no separate release smoke test was run.

### v2.9.2: post-2.9.1 full code review + validation pass

Three independent read-only review passes covered core runtime/corpse/keep paths, Tasks/quest + Overall modules, and compatibility/HookRegistry/audit/tests. Fixes included in this release:

- **Circuit-breaker reset flag:** `_suspendResetPending` is now one-shot (cleared when `ResetPlayerStateInternal` runs), so a tripped feature no longer triggers a full raid reset + `QuietGate.Reset()` every frame.
- **HUD re-arm after in-raid reset:** added `HudKeepAliveRuntime.RearmForRaid(world)`; circuit-breaker and compat-fallback reset paths call it after restoring `_worldRef` when HUD keep is still allowed (previously HUD keep stayed disarmed until the next world start).
- **Player ContainersPanel pre-rebuild:** `DetachBeforeClose(..., allowPlayer: true)` actually reclaims/clears player slot views; if SlotPool is folded/failed and stale `_slotViews`/dogtag remain, vanilla `Close()` runs before the rebuild Show so the duplicate-key exception (`TacticalVest`) cannot hit the player panel.
- **GeneratedGridsView recycling:** `TryPoolGridView` checks caps before removing the template mapping; if a generated child GridView cannot be pooled it is destroyed and unmapped, so recycled layouts do not retain stale child GridViews.
- **Health panels:** `TrySkipPlayerHealthParamsClose`/`TrySkipPlayerHealthPanelClose` only skip Close and set `Moved` when the panel is actually active (no more `Moved=true` with default home position).
- **PrepareItems repair:** only suppresses exceptions whose message contains `Collection was modified` (plus `InvalidOperationException` for managed/wrapped forms), and `QueueMissingItemViews` reports `handledAll`; when queue capacity is reached (or queueing fails) the exception is no longer swallowed with missing views.
- **State sweep keys:** dead player EquipmentTab/ContainersPanel sweeps now clear keys/refs/moved state (and Show retracks when the old ref is dead); sweep trigger includes `_playerEquipmentTabKey`/`_playerPanelKey`; dead-corpse teardown clears `_complexPanelShown`/tab-hide flags.
- **Screen-warm cleanup:** `TickScreenWarm` restores/discards a warmed screen when it is abandoned (DynamicMaps no-root mode, screen retrack, exception in activation) and `CancelScreenWarmForOpen` restores the stale screen if a different InventoryScreen opens first.
- **Overall kept-hidden variants:** added `_overallKeptVisibleEntry`; keep-close records the visible entry whose roots stay `activeSelf=true`, and the next Show deactivates it if a different variant is restored or a new layout is built (fixes overlapping variants after switching sub-tab then closing/reopening). Cache clears when the StatisticsSpawn instance changes; dead duplicate-key entries are removed with `destroyRoots=true`.
- **Tasks/quest pool decoupling:** `VirtualTasksList.ClearRowPool` no longer wipes linked-item/objective/reward pools (first Side virtualization was destroying active kept Story linked rows and prewarmed pools/fill jobs); added `ClearQuestPoolsForTeardown()` called from `TearDownTasksScreen` after the TasksScreen closes (also resets quest prewarm). `ClearObjectiveViewPools` now disposes live objective list states first; pooled/extra linked-item views dispose `UI` before hiding/destroying; kept TasksPanel fast-show always runs `FilterSort`.
- **Reward pool:** `RewardFillJob` overflow flushes the oldest job synchronously instead of dropping its remaining rows; gate-off flush completes visible lists when not world-ending; `HarvestRewardContainer` destroys/unparents a reward list that cannot be pooled (pool full or PoolRewardList failure), fixing stale duplicate lists/orphans in `ShowInitialBlock`.
- **Compat/fold policy:** `UIElement.Close` fold now includes `KeepTasks | VirtualTasksList`; unknown `EquipmentTab` methods use `LifecycleFallback`; `FeatureAllowed` treats Tasks keep/virtual-list/UI-blur suppression as independently gated when core keep hooks fail; `HealthyInventory` requires exactly 3 `get_activeSelf` replacements and `DynamicMaps` exactly 2 `get_activeInHierarchy` replacements (else unpatch + strict fallback); `MatchesPatch` for compat shims now requires the expected assembly when the patch assembly name is available (owner fallback only when unavailable); AutoFallback config wording now says verified shims still apply.
- **Audit/tests/docs:** release audit regex now catches bare `Console`/`File`/`StreamWriter`/`Debug` calls and multi-line/non-generic `Config.Bind`; logic tests updated for new fold expectations; README/RESEARCH-NOTES version/type-count/scanner-frequency/generic-hook statements corrected; `Plugin.cs` config descriptions mention Tasks/Overall prewarm and reward/stat-row deferral (4 keys unchanged).
- **Artifacts (v2.9.2):** release DLL **241,664 bytes**, SHA-256 `AC5D78AC0A9A0CA3064E0CD9781D33B7821AC59BBB9DCB27539D62B1459C0417`; diagnostic DLL **364,032 bytes**, SHA-256 `43A823E01F6788208652825AAC87040213EEEE7660DB707528148DA9E12847A1`; release zip `Tushonka-Stutter-Begone-2.9.2.zip` hashes are listed in the GitHub v2.9.2 release notes. Release + diag builds 0 warnings/0 errors; `TsbLogicTests` 26/26; updated release audit PASS 16/16 (19 release types, 2 bounded log calls, 4 config binds, no diag/Telemetry/binary strings). In-game validation of this review-fix build is pending after release; the 2.9.1 validation (`B33E...`) and 2.9.0 captures carry forward as the baseline.
- **Residual notes from review:** kept TasksPanel fast-show now always runs `FilterSort`, but the virtual list still uses the quest snapshot/availability captured by the last vanilla Validate/Show (new quests added while the panel stays kept-hidden may require a panel flush/vanilla rebuild to appear); per-state objective cleanup callbacks on a long-lived `QuestObjectivesView` can accumulate until the view closes; `DialogLaptopPresenter.Close` NRE observed once in the 2.9.0 run was not reproduced in 2.9.1.

### v2.9.3: Overall deploy-prewarm root/template lifecycle fix (from 2027-01-02 ModProfiler capture)

Capture evidence (release 2.9.2; two ModProfiler exports `20270102-115955/modprofiler-20270102-121707` + `-123456`, cross-referenced with timestamped EFT logs under `C:\SPT\Logs\log_2027.01.02_11-59-58_1.3.5.1.48982\`):

- **In-raid stutter attribution:** Sandbox_start raid (export 1: p50 16.72 ms, p99 17.93, 23 spikes) and Interchange raid (export 2 delta: p50 16.72 ms, p95 17.39, p99 18.62, p999 29.50, 33 in-raid spikes: 7 deploy/loading + 26 live gameplay). `AICoreController.Update` was only the raid-start 151.9 ms spike (f=49495, 170.4 ms frame) and one live spike (`12:25:48` f=55435, 32.61 ms own in 38.4 ms frame). Most recurring 33-80 ms live spikes have low main-thread busy time and large `other_ms`/`post_late_update_ms`, and align with EFT `Mip 0 waiting timeout` log bursts (15 of 23 Sandbox spikes; 10 distinct clusters / 15 of 26 Interchange gameplay spike frames within +/-1 s), while `ForceMipStreaming` forced mip streaming on at raid start. Other independent hits: .NET mods GC 29.36 ms (`12:26:48`), DynamicMaps MapPeek 26.29 ms (`12:28:27`), end-of-raid combat cluster BAO 22.82 ms / HollywoodFX 23.25 ms / FieldTerminal 11.28 ms / SPT_Butter 11.37 ms, and a 383 ms update-stage frame with ~1.6 ms top mod time (`12:34:31`). TSB itself had no top-contributor live gameplay spike; delta total 1.59 s over 56,499 frames. User disabled ForceMipStreaming for the next test.
- **TSB bug found:** at Interchange deploy (`12:24:10.743-.956`) TSB had its only two top-contributor spikes (`ModRuntime.Update` 90.99 ms at f=49585 and 85.75 ms at f=49593; 103.3 / 100.5 ms frames). Same window logged 21 x `TemplateList<StatGroup,StatGroupView>.CreateView` NRE (via `AsyncViewList.CreateViews` <- `StatisticsSpawn.SpawnStats`), 7 x `StatisticsSpawn.CreateVerticalGroup` NRE, and previous transition / deploy logged 2 x NRE whose stack ends in `DialogLaptopPresenter.Close` (native body shared with `UIElement.Close`) disposing a `StatisticsSpawn.CreateVerticalGroup` cleanup delegate after its vertical group was already destroyed. Root causes:
  1. `TickOverallStatsCache` called `DiscoverOverallStatsRoots`, which attached every direct child of `spawn._statsContainer` to the building entry. That could include the vertical-group template object (and template hierarchy), so cache clearing/eviction destroyed the serialized template references `_horizontalGroup` / `_statGroupViewTemplate`; a later raid reusing the same OverallScreen then threw on every `CreateVerticalGroup` and async template `CreateView`, cascading into the prewarm NRE burst / logging cost.
  2. `ClearOverallStatsCache` / `RemoveOverallStatsEntry` destroyed cached vertical groups with `Object.Destroy` while the owning live `StatisticsSpawn` still had vanilla `CreateVerticalGroup` cleanup delegates registered on its UI composite (`() => Destroy(group.gameObject)`), so later `StatisticsSpawn.Close`/`UIElement.Close` disposal threw NRE on the destroyed component.
- **Fix:**
  - Removed container-child scanning entirely. The cache now tracks only GameObjects returned by the `StatisticsSpawn.CreateVerticalGroup` postfix (`OnOverallStatsVerticalGroupCreated(spawn, result)`), validated against the owning `StatisticsSpawn` pointer (`OverallStatsEntry.SpawnPtr`).
  - Added `RetiredOverallRoot` / `RetiredOverallStatsRoots`: on cache clear/eviction, cached roots are deactivated and retired while their owning spawn is alive, letting the vanilla cleanup delegates destroy them on the next vanilla `StatisticsSpawn.Close`; manual `Destroy` is used only when the owning spawn is already dead. Retired roots are pruned once Unity destroys them; root-owner markers are rebuilt from alive retired roots.
  - Added `OverallSpawnCanBuild(spawn)` validating `_statsContainer`, `_horizontalGroup` and `_statGroupViewTemplate` are alive. Deploy prewarm skips/aborts cleanly (diag note only) if templates are unavailable; `StatsSpawnPrefix` still restores cached roots but skips vanilla `SpawnStats` when templates are dead instead of triggering vanilla NRE storms.
  - VersionPrefix bumped to 2.9.3.
- **Validation round 1 (2.9.3-diag `9DEEC6A8...`):** deploy fix confirmed. Interchange prewarm completed cleanly (`prewarm done 1390 ms roots=10 entries=4`, only the known single first-activation `OverallStatsPanel.FillStats` NRE); no `TemplateList.CreateView` / `CreateVerticalGroup` / `DialogLaptopPresenter.Close` NREs at raid start, raid end, or hideout transition. Second raid (`Sandbox`) prewarm also completed cleanly (`roots=9 entries=3`).
- **Regression found in same run:** the post-raid `RAID ENDED / RAID STATISTICS` screen (`SessionResultStatistics`) showed only the map image/title, no stats. `SessionResultStatistics.Show` calls `this._statsSpawn.SpawnStats(profile, profile.EftStats.SessionCounters, 1)` with `EStatisticsType.Session` on its own `StatisticsSpawn`. `StatsSpawnPrefix` had been catching every `SpawnStats` call (not only Overall); the new `OverallSpawnCanBuild` guard rejected that session spawn (its prefab does not carry Overall's `_horizontalGroup`, which vanilla `CreateVerticalGroup` treats as optional fallback to `_statsContainer`) and the prefix returned `false`, skipping the vanilla session stats build. The warning `overall: stats spawn templates unavailable; stats build skipped` was logged once (LogOnce key) at Interchange end; second Ground Zero end was silently skipped by the same one-shot log and also blank.
- **Second fix:** `StatsSpawnPrefix` now returns `true` immediately unless `type == StatisticsSpawn.EStatisticsType.Overall`; all Overall cache hooks only ever see Overall-type spawns. `OnOverallStatsVerticalGroupCreated` already checks `building.SpawnPtr == spawn.Pointer`, and `TryKeepStatisticsSpawnOnClose` checks the tracked Overall spawn pointer, so post-raid `SessionResultStatistics` stats now run fully vanilla. Diag build also logs which of container/horizontal/template is unavailable if the Overall guard ever trips.
- **Validation round 2 (in-game confirmed, 2.9.3-diag `E923F3A8...`, 31 plugins, ForceMipStreaming disabled):** release build 0 warnings/0 errors, logic tests 26/26, `audit-release.ps1 -ExpectedVersion 2.9.3` PASS 16/16. Follow-up run log (`2027-01-02 13:33`): Overall prewarm built normally (`stats build new` entries 1-4, `roots=10 entries=4`), first inventory open aborted prewarm normally (`overall: prewarm aborted f=6843`) and real opens restored cached layouts; post-raid `SessionResultStatistics` logged `StatsSpawn.SpawnStats=0.3 ms`, no `stats spawn templates unavailable` warning, only 1 trampoline exception in the whole log (known one-time `OverallStatsPanel.FillStats` NRE), user confirmed the RAID ENDED statistics display correctly. Earlier round-1 run (deploy fix only) showed clean Interchange/Ground Zero prewarms (`roots=10 entries=4` / `roots=9 entries=3`) and no `TemplateList.CreateView` / `CreateVerticalGroup` / `DialogLaptopPresenter.Close` NREs.
- **Validation round 3 (release build 2.9.3, 31 plugins, 3 Sandbox raids):** clean logs — only the expected StripperClips `gridview-pool` compatibility-fallback warning, zero TSB errors/trampoline exceptions, clean post-raid RAID ENDED statistics after every raid, single known first-activation `OverallStatsPanel.FillStats` NRE in raid 1 only. Also reviewed a reported CMS Kit pistol-magazine unload during the medkit animation that left rounds unmoved with only the vanilla unloading circle in the log (`Perform UNLOAD` at `13:58:51.847`, close `13:58:58.430`, reopen `13:58:59.330`, later loads/unloads normal `13:59:15`-`13:59:31`): no `Next process is locked.` or StripperClips `Magazine strip loading is in progress.` message, no TSB warnings/errors; assessed as a vanilla EFT animation/inventory-operation edge case, no code change.
- **Artifacts (v2.9.3):** release DLL **242,688 bytes**, SHA-256 `2BBDB2788AE7B998DF40377E376A59F3F780B0D84E8899832856673E99255F49`; diagnostic DLL **366,080 bytes**, SHA-256 `E923F3A88DD61B3E26AF74BBE2A3A8B2A2100A9A9334F52392B7D7DB54D36437`; release ZIP `Tushonka-Stutter-Begone-2.9.3.zip`: **111,199 bytes**, SHA-256 `F199D9E58A08CFB292E553F842690A4A8B16814CD70337F0699FE319D87C2703` (entries `BepInEx/plugins/Tushonka-Stutter-Begone/TushonkaStutterBegone.dll`, `LICENSE`, `README.md`; embedded DLL matches the standalone release asset; repacked after the README Contributors row formatting fix on `main`). `2.9.3-diag` was installed in `C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\TushonkaStutterBegone.dll` for validation (2.9.2 release DLL backed up at `C:\Users\EasyPete\AppData\Local\Temp\opencode\tsb-293\backups\TushonkaStutterBegone-2.9.2-release.dll`).
- **Residual / deferred:** (1) ModProfiler exports of the 2.9.3-diag run still show a few deploy-time `ModRuntime.Update` frames (~50-94 ms) during the hidden Overall warm (ScreenWarm/OverallScreen activation/variants) even without the NRE burst; not addressed in 2.9.3, deferred to a later profiling pass. (2) The hidden prewarm's first activation still logs the known single non-fatal `OverallStatsPanel.FillStats` NRE (first `OverallScreen` activation toggle-group callback inside EFT); unrelated to the fixed burst.

## Useful tools (outside repo, in temp)

- `il2cpp-dump` (Cpp2IL wrapper with `typem:`, `findm:`, `dis:<rva>`, `addr:` helpers) and pre-generated dumps
  under `C:\Users\EasyPete\AppData\Local\Temp\opencode\il2cpp-dump`.
- SPT-Telemetry source clone (profiling platform docs: `AGENTS.md`, `docs/EXAMPLES.md`,
  `docs/MOD_INTEGRATION.md`) under `C:\Users\EasyPete\AppData\Local\Temp\opencode\compat-src\others\SPT-Telemetry`.
  Profiling uses `telem.exe` + F10 captures; the old TSB event-log analysis scripts were removed.
