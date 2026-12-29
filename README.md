# Tushonka-Stutter-Begone

Client-side performance fixes for inventory, loot-container and corpse UI stutter in **SPT 5.0.1** (Unity 6 / IL2CPP).

The plugin removes repeated UI rebuilds from EFT's raid inventory flows (slot views, inventory panels, loot panels, quick-use bar, health panels, grid layouts) by pooling, reusing and keeping built UI alive across opens, closes and tab switches. It does **not** change items, inventory logic, game balance, networking or profile data; every hook is scoped to the in-raid inventory UI.

| | |
|---|---|
| Version | 1.8.0 |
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
| `General` | `Prewarm` | `true` | Prebuilds pooled inventory views (slot views and grid layouts) one per idle frame after a raid starts, so the first inventory / container / corpse open has less work. Disable to skip prewarm work. |
| `Profiling` | `Enabled` | `true` | **Profiling build only** (not present in release builds). Enables the JSONL event profiler and diagnostic timers. Set `false` to run the profiling build with the same code paths as release and no profiling overhead. |

## What is optimised

All fixes are active in the release build and scoped to the player's in-raid `InventoryScreen` / `ItemsPanel` / HUD. Tracking resets on world start, lobby screens and raid changes.

1. **Slot-view pool + Pockets layout fix**
   - `ContainersPanel.InstantiateSlotView` reuses pooled `SlotView`s keyed by equipment slot instead of `Object.Instantiate` (~6 ms per view). Views are closed and their Pockets layout spacing restored before reuse.
   - Non-player `ContainersPanel.Close` returns its views to the pool.
   - On reused Pockets slot views, EFT's `SearchableItemView` re-appends the grids child after `Dogtag Slot`; the grids child is moved back before it so the pocket cells are not pushed 145 px right.

2. **Player `ContainersPanel` keep-alive**
   - First raid `ContainersPanel.Show` with the player's `InventoryEquipment` becomes tracked; later opens skip the rebuild and only refresh refs (panel re-activated if needed). `ContainersPanel.Close` is skipped for the player panel so it stays built.

3. **Player `EquipmentTab` keep-alive**
   - The player's gear tab is kept alive across inventory closes and tab switches (`Show`/`Hide`/`Close` replaced by ref refresh and off-canvas moves) instead of being destroyed and rebuilt.

4. **`ItemsPanel` keep-active + visibility**
   - The raid `ItemsPanel` root is no longer deactivated on close: its `UI.Dispose()` runs as vanilla, while a scoped `GameObject.get_activeSelf` override presents it as inactive only for the synchronous guard at the start of `ItemsPanel.Show`, so the full vanilla Show body runs without `SetActive(false/true)` and the associated OnDisable/OnEnable canvas re-dirty.
   - When another top-level tab (Overall, Skills, Tasks, Achievements, etc.) is shown, the kept `ItemsPanel` is moved off-canvas instead of drawing over/under that screen; its position is restored before the next `ItemsPanel.Show`.

5. **Loot panel kept across Gear ↔ Health tab switch**
   - Health is a view of the same `ItemsPanel`; switching Gear ↔ Health normally closes and re-shows the whole panel, rebuilding the open corpse/container loot panel. During that switch the loot panel's `Close`/`UnConfigure` and its re-`Show` are skipped so the corpse/container loot panel stays displayed and untouched. (Also fixes the duplicate-rig duplication that would otherwise come from unclosed reused container views.)

6. **Corpse `ComplexStashPanel` keep-alive**
   - The corpse loot panel normally instantiates a full copy of the Gear Panel Template on every corpse (`Object.Instantiate`, ~10–12 ms) and destroys it on close. Its EquipmentTab clone is now kept, prewarmed on an idle frame before the first corpse, and reused with the vanilla setup skipped where safe.
   - The corpse ContainersPanel and Complex Loot Panel stay active (Complex Loot Panel moved off-canvas between corpses) so later corpse opens avoid the big `SetActive` calls.

7. **Raid `InventoryScreen` keep-alive (plain Gear open/close)**
   - Plain Gear closes skip `InventoryScreen.Close`/`ItemsPanel.Close` and hide the screen root off-canvas, replicating the needed side effects (camera blur, process stop, next-process lock, fade coroutine stop, alpha fix only if mid-fade).
   - The next plain Gear open skips `InventoryScreen.Show(full)` and restores the kept screen (refs refreshed, blur/sound replayed). Loot/corpse opens flush the kept screen first and then run the normal path.

8. **Raid HUD keep-alive (`EftBattleUIScreen`)**
   - The HUD root is hidden/restored by off-canvas move instead of `UIScreen.HideGameObject`/`ShowGameObject` (`SetActive` + fade), only while a raid world is alive and the tracked HUD instance is used.

9. **Quick-use bar keep-alive**
   - The ItemsPanel Quick Use bar is kept shown and subscribed across inventory/tab close-show cycles (`Hide` skipped during the fake ItemsPanel close, `UIInputNode.Close` and `Show(4)` rebuild skipped, selection still refreshed).
   - The HUD's separate QuickAccessPanel is parked off-canvas (instead of Hide + AnimatedHide) while the inventory is open and restored with its `Show(4)` skipped when the inventory closes.

10. **Health panels keep-alive**
    - `HealthParametersPanel` and `InventoryScreenHealthPanel` are hidden off-canvas instead of closed and restored with `Show` skipped when returning to the Health view, keeping their subscriptions alive.

11. **`ContainedGridsView` pooling + idle grid-layout prewarm**
    - `SearchableItemView.Show` normally destroys its old grid layout (`UIElement.Close` + `Object.Destroy`) and `ContainedGridsView.CreateGrids` calls `Object.Instantiate` on the layout prefab. The cleanup is intercepted: child grid/slot views are closed and the layout is parked in a pool keyed by layout template; `CreateGrids` reuses a pooled layout for the same layout name.
    - Idle prewarm after raid start builds pooled slot views (up to 25) and one `ContainedGridsView` per layout template found in the player's own equipment/containers, one per frame within a frame-time budget, so the first inventory open hits the pool.

### Safety

- Only concrete, non-generic IL2CPP methods are hooked; no generic methods and no async `MoveNext` methods are patched.
- Every hook is optional at runtime: if a target method is missing or a hook fails to apply, that optimisation stays off and the vanilla path runs (e.g. the `ItemsPanel` keep-active path requires the `get_activeSelf` hook; the grid pool requires both `ContainedGridsView.CreateGrids` and cleanup hooks).
- Off-canvas moves only change `RectTransform.localPosition` of UI roots; `CanvasGroup` values are written only when a value is actually wrong (e.g. a mid-flight fade could leave alpha < 1), never on active hierarchies otherwise.
- No files are written and no logging except the single `loaded` line in BepInEx's log (release build). No item, profile, quest, health or network state is modified.

## Measured results

Indicative worst-frame numbers from development builds on SPT 5.0.1 (single runs; hardware/scene/system load vary; baseline frame time ~6.5–7.5 ms in the test raid).

| Scenario | Before fixes (v1.7.0 measurements / earlier dev) | v1.8.0 |
|---|---|---|
| Plain Gear open / close | ~9.6–11.2 / 9.6–12.5 ms | ~8.5–10 / ~9–11 ms |
| Gear ↔ Health tab switch | 14.8–18.7 ms | **8.2–9.5 ms** typical |
| Gear ↔ Health with corpse open | 18.9–26.5 ms (before keep-loot) | **10.4–10.8 ms** |
| Gear ↔ Health with container open | — | **10.1–10.6 ms** |
| Loot container open | 19.3–24.9 ms | **10.6–13.7 ms** (first ~11–14 ms) |
| Loot container close | 12.8–14.0 ms | **10.5–12.5 ms** |
| Corpse open | 31–45 ms | **~18–21 ms** light corpses, **~27–31 ms** heavy rigs/backpacks (content rebuild) |
| Corpse close | 14.2–18.7 ms | **~12–14 ms** |
| First inventory open per raid | ~45–54 ms | **~34 ms** |

Remaining costs are mostly EFT-internal: rebuilding a heavy corpse's rig/pockets/backpack grids (`SearchableItemView.Show` / `GridView.Show` / slot `CreateItemView`), canvas rebuilds for newly visible content, and `Diz.Jobs` main-thread continuations (~4.5–6.5 ms) that run only when a corpse contains item icons never seen before in the session (cached afterwards). Occasional single-frame spikes from GC, raid loading or system load are outside the mod's scope.

## Verification status

- Tested on SPT 5.0.1 in raid: full raid from start to finish and back to the main menu, no mod errors; all fix hooks applied. The profiling build applies all fix hooks plus diagnostic hooks (67/67 in the final test run); the release build compiles out the diagnostic hooks and profiler.
- Profiling toggle verified in-game: with `Profiling\Enabled = false` the profiling build starts with `loaded (profiling disabled via config)`, writes no `events-*.jsonl`, logs no hook/timing lines, and behaves identically in raid.
- Release build (1.8.0, 58,368 bytes) verified statically: 0 warnings, no `ProfilerRuntime`/`EventLogWriter`/`Diag` types, no profiler/event/diagnostic member references, no event/log/timing strings; embedded metadata carries version `1.8.0`, repository URL, source code URL and MIT license.
- Lobby stash/trader/hideout screens are intentionally not optimised; only the lobby `InventoryScreen.Show` path runs unmodified there.
- Not tested against other SPT/EFT versions. Hook targets are specific to SPT 5.0.1; on other versions missing hooks disable the corresponding fix.

## Profiling / development build

Release builds contain **only the fixes**: the profiler, diagnostic timers, event log writer, debug logging and their references are excluded at compile time; all logging helpers are removed by the compiler (`[Conditional("TSB_PROFILING")]`). The release DLL writes no files and emits only one `loaded` line to the BepInEx log.

For development, a profiling build is available by compiling with `-p:Profiling=true`:

```
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -p:Profiling=true -o .\build-dev
```

- Version is `1.8.0-dev`.
- Adds `Profiling\Enabled` to the config; when `true` it enables the JSONL event profiler (frame stage timing, hooked inventory events, frame stutter records) written to `C:\SPT\Tushonka-Stutter-Begone\events-<timestamp>.jsonl`, plus diagnostic timers in the log. Set it to `false` to run the profiling build with profiling overhead off.
- Implementation details, native findings and failed experiments are documented in [`docs/RESEARCH-NOTES.md`](docs/RESEARCH-NOTES.md). `analysis/summarize_events.py` and `analysis/detail_events.py` read the event logs.

## Build from source

Requirements: .NET SDK 10 and SPT 5.0.1 at `C:\SPT` (override with `-p:SPTRoot=<path>`).

```powershell
# Release build (fixes only, no profiling/debug)
dotnet build .\TushonkaStutterBegone\TushonkaStutterBegone.csproj -c Release -o .\build-release
# Deploy
Copy-Item .\build-release\TushonkaStutterBegone.dll 'C:\SPT\BepInEx\plugins\Tushonka-Stutter-Begone\TushonkaStutterBegone.dll' -Force
```

Deploy only `TushonkaStutterBegone.dll`. The assembly embeds the source repository URL, license and version metadata.

## Repository layout

- `TushonkaStutterBegone/` – plugin source (`Plugin.cs`, `ContainersPoolRuntime.cs`, `HudKeepAlive.cs`, `Patches.cs`; development-only `Diag.cs`, `ProfilerRuntime.cs`, `Models.cs`, `EventLogWriter.cs`).
- `docs/RESEARCH-NOTES.md` – technical findings, native/IL2CPP notes, experiments and measurements.
- `analysis/` – small Python helpers for reading the development event logs.
- `README.md`, `LICENSE`, `.gitignore`.

## Contributors

- **CrowsAndMoonlight** – author; project direction, in-game testing, profiling runs and releases.
- **OpenCode (DeepSeek V4.1 Flash)** – AI coding assistant; fix implementation, profiling/analysis tooling, research notes and documentation.

## License and source

MIT License – see [`LICENSE`](LICENSE).

Source code: https://github.com/CrowsAndMoonlight/Tushonka-Stutter-Begone
