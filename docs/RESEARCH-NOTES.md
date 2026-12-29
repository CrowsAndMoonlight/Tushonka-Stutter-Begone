# Tushonka-Stutter-Begone — Research Notes (dev documentation)

Working notes for the stutter investigation. Kept in the repo so findings/failed experiments are
not repeated. Numbers are from single runs (indicative, not statistically rigorous).

## Build modes

- **Release (no profiling, no debug):**
  `dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -o .\build-release`
  Default `Profiling=false`: `ProfilerRuntime.cs`, `EventLogWriter.cs`, `Models.cs`, `Diag.cs` are
  excluded from compilation, all logging helpers in `ContainersPoolRuntime` compile to no-ops, no
  JSONL files, no PlayerLoop markers, no per-hook status logs (only a single `loaded` line).
- **Development / diagnostics:**
  `dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Profiling=true -o .\build`
  Defines `TSB_PROFILING`: event JSONL profiler + PlayerLoop stage timing + `Diag.cs` timers. The
  profiling build exposes `Profiling\Enabled` in the config (default true) to enable/disable the
  profiler + diagnostics at startup; release builds contain no profiling code, no diagnostics and
  no `Profiling` config section. Logging helpers are `[Conditional("TSB_PROFILING")]` so release
  builds compile out all logging calls and argument evaluation.
- Release metadata: version `1.8.0` (dev `1.8.0-dev`), plugin GUID
  `com.crowsandmoonlight.tushonkastutterbegone`, repository/source/license links embedded as
  `AssemblyMetadata` attributes. Config keys: `General\Enabled`, `General\Prewarm`.
- Other properties: `-p:SPTRoot=<path>` (default `C:\SPT`).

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
- **HUD QuickAccessPanel keep-alive**: `BattleUIScreen.UpdatePanelsVisibility(false)` calls
  `QuickAccessPanel.Hide()` + `AnimatedHide(0)` while the HUD root is on-canvas; the HUD panel root is
  parked off-canvas (+100000 px) instead of Hide, `AnimatedHide` skipped, then on `Show(4)` restored and
  Show skipped. A per-frame guard re-applies the off-canvas move if layout resets it. (Saves ~0.6-0.8 ms
  on open + ~0.9-1.8 ms on close + canvas.)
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

## Useful tools (outside repo, in temp)

- `il2cpp-dump` (Cpp2IL wrapper with `typem:`, `findm:`, `dis:<rva>`, `addr:` helpers) and pre-generated dumps
  under `C:\Users\EasyPete\AppData\Local\Temp\opencode\il2cpp-dump`.
- `analysis/summarize_events.py`, `analysis/detail_events.py` (repo) and temp log scripts
  (`check_events.py`, `frame_detail.py`) for JSONL log review.
