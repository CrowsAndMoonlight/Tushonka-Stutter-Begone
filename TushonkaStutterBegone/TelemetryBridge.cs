#if TSB_DIAG
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Diagnostic-build-only soft bridge to SPT-Telemetry (ODT-Telemetry v3.0+). Zero compile-time dependency:
/// OdtTelemetry.TelemetryBus is resolved by reflection once its assembly is loaded and all calls no-op
/// when Telemetry is absent. It registers a `tushonka` snapshot (TSB feature gates, compat state, kept UI,
/// prewarm progress, deferral queues and pool sizes; bundled into F10 captures as snapshots/ext_tushonka.json)
/// and forwards TSB's diagnostic log markers (LogNote/LogInfo/LogOnce) to Telemetry's QPC/frame-stamped
/// events.jsonl so TSB state transitions line up with the per-frame ring in telem timeline/explain.
/// Never compiled into release builds; TSB's own profiler/event-log writer was retired in favor of Telemetry.
/// </summary>
internal static class TelemetryBridge
{
    private const string TelemetryAssemblyName = "ODT-Telemetry";
    private const string TelemetryBusTypeName = "OdtTelemetry.TelemetryBus";

    private static bool _resolved;
    private static bool _registered;
    private static int _lastAssemblyCount = -1;
    private static MethodInfo? _registerSnapshot;
    private static MethodInfo? _emitEvent;

    /// <summary>Attempts resolution immediately; safe to call before Telemetry has loaded.</summary>
    internal static void Initialize()
    {
        TryResolve();
        TryRegister();
    }

    /// <summary>Cheap per-frame retry until Telemetry's assembly appears, then one-time snapshot registration.</summary>
    internal static void Tick()
    {
        if (_registered) return;
        TryResolve();
        TryRegister();
    }

    /// <summary>Forwards a TSB diagnostic marker to Telemetry's events.jsonl (no-op if Telemetry is absent).</summary>
    internal static void EmitLog(string context, string message)
    {
        if (!_resolved || _emitEvent == null) return;
        try
        {
            var data = new Dictionary<string, object?>
            {
                ["context"] = context,
                ["message"] = message,
            };
            _emitEvent.Invoke(null, new object?[] { "tsb-log", context, data, false });
        }
        catch { }
    }

    private static void TryResolve()
    {
        if (_resolved) return;
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (assemblies.Length == _lastAssemblyCount) return;
            _lastAssemblyCount = assemblies.Length;
            for (int i = 0; i < assemblies.Length; i++)
            {
                var asm = assemblies[i];
                if (asm == null || asm.IsDynamic) continue;
                if (!string.Equals(asm.GetName().Name, TelemetryAssemblyName, StringComparison.OrdinalIgnoreCase)) continue;
                var busType = asm.GetType(TelemetryBusTypeName, false);
                if (busType == null) return;
                const BindingFlags pubStatic = BindingFlags.Public | BindingFlags.Static;
                _registerSnapshot = busType.GetMethod("RegisterSnapshot", pubStatic);
                _emitEvent = busType.GetMethod("EmitEvent", pubStatic);
                if (_registerSnapshot == null || _emitEvent == null)
                {
                    _registerSnapshot = null;
                    _emitEvent = null;
                    return;
                }
                _resolved = true;
                return;
            }
        }
        catch
        {
            _resolved = false;
            _registerSnapshot = null;
            _emitEvent = null;
        }
    }

    private static void TryRegister()
    {
        if (_registered || !_resolved || _registerSnapshot == null) return;
        try
        {
            Func<Dictionary<string, string>, object> handler = _ => ContainersPoolRuntime.BuildTelemetrySnapshot();
            _registerSnapshot.Invoke(null, new object?[]
            {
                "tushonka",
                handler,
                "Tushonka-Stutter-Begone",
                Array.Empty<string>(),
            });
            _registered = true;
        }
        catch
        {
            // Registration failed (unexpected Telemetry API shape): do not retry every frame.
            _registered = true;
        }
    }
}

internal static partial class ContainersPoolRuntime
{
    private static int _diagDeployStartFrame;
    private static int _diagBlurSuppressed;
    private static int _diagDeployEndFrame;
    private static string _diagDeployEndReason = "";
    private static int _diagSlotsDoneFrame;
    private static int _diagGridDoneFrame;
    private static int _diagLayoutDoneFrame;
    private static int _diagScreenWarmDoneFrame;
    private static int _diagPrebuildDoneFrame;
    private static int _diagWarningDoneFrame;
    private static int _diagCorpseDoneFrame;

    private static int _diagGateSkipDeferral;
    private static int _diagGateSkipPendingClose;
    private static int _diagGateSkipCorpseTabHide;
    private static int _diagGateSkipPrewarmSlots;
    private static int _diagGateSkipPrewarmGrid;
    private static int _diagGateSkipScreenWarm;
    private static int _diagGateSkipPlayerPrebuild;
    private static int _diagGateSkipQuestWarning;
    private static int _diagGateSkipCorpsePrewarm;

    private static int _diagScopeSimple;
    private static int _diagScopeContainers;
    private static int _diagScopeEquipment;
    private static int _diagScopeComplex;
    private static int _diagScopePrebuild;
    private static int _diagGridsInScope;
    private static int _diagGridsOutOfScope;
    private static int _diagGridItemsInScope;
    private static int _diagGridItemsOutOfScope;
    private static int _diagGridItemsImmediate;
    private static IntPtr _diagImmediateGridKey;
    private static int _diagGridItemsQueued;
    private static int _diagGridQueueFull;
    private static int _diagGridItemViewsOutsideScope;
    private static int _diagSlotIconsQueued;
    private static int _diagSlotIconsOutOfScope;
    private static int _diagSlotIconsUnknownType;
    private static int _diagSlotIconQueueFull;
    private static int _diagDeferredGridCreated;
    private static int _diagDeferredGridDropped;
    private static int _diagDeferredSlotCreated;
    private static int _diagDeferredSlotDropped;
    private static int _diagDeferredCancelledGrid;
    private static int _diagDeferredCancelledSlot;
    private static int _diagDeferredClearedGrid;
    private static int _diagDeferredClearedSlot;
    private static int _diagDeferredFlushedGrid;
    private static int _diagDeferredFlushedSlot;

    private static void ResetRuntimeDiagnostics()
    {
        _diagDeployStartFrame = 0;
        _diagBlurSuppressed = 0;
        _diagTasksVanillaShows = 0;
        _diagTasksFastShows = 0;
        _diagTasksKeptCloses = 0;
        _diagVtStarts = 0;
        _diagVtErrors = 0;
        _diagVtRestores = 0;
        _diagVtRowsCreated = 0;
        _diagVtRowsReused = 0;
        _diagVtLastVisible = 0;
        _diagVtLastTotal = 0;
        _diagVtLastStartMs = 0.0;
        _diagDeployEndFrame = 0;
        _diagDeployEndReason = "";
        _diagSlotsDoneFrame = 0;
        _diagGridDoneFrame = 0;
        _diagLayoutDoneFrame = 0;
        _diagScreenWarmDoneFrame = 0;
        _diagPrebuildDoneFrame = 0;
        _diagWarningDoneFrame = 0;
        _diagCorpseDoneFrame = 0;

        _diagGateSkipDeferral = 0;
        _diagGateSkipPendingClose = 0;
        _diagGateSkipCorpseTabHide = 0;
        _diagGateSkipPrewarmSlots = 0;
        _diagGateSkipPrewarmGrid = 0;
        _diagGateSkipScreenWarm = 0;
        _diagGateSkipPlayerPrebuild = 0;
        _diagGateSkipQuestWarning = 0;
        _diagGateSkipCorpsePrewarm = 0;

        _diagScopeSimple = 0;
        _diagScopeContainers = 0;
        _diagScopeEquipment = 0;
        _diagScopeComplex = 0;
        _diagScopePrebuild = 0;
        _diagGridsInScope = 0;
        _diagGridsOutOfScope = 0;
        _diagGridItemsInScope = 0;
        _diagGridItemsOutOfScope = 0;
        _diagGridItemsImmediate = 0;
        _diagImmediateGridKey = IntPtr.Zero;
        _diagGridItemsQueued = 0;
        _diagGridQueueFull = 0;
        _diagGridItemViewsOutsideScope = 0;
        _diagSlotIconsQueued = 0;
        _diagSlotIconsOutOfScope = 0;
        _diagSlotIconsUnknownType = 0;
        _diagSlotIconQueueFull = 0;
        _diagDeferredGridCreated = 0;
        _diagDeferredGridDropped = 0;
        _diagDeferredSlotCreated = 0;
        _diagDeferredSlotDropped = 0;
        _diagDeferredCancelledGrid = 0;
        _diagDeferredCancelledSlot = 0;
        _diagDeferredClearedGrid = 0;
        _diagDeferredClearedSlot = 0;
        _diagDeferredFlushedGrid = 0;
        _diagDeferredFlushedSlot = 0;
    }

    private static bool DiagFrameInDeploy(int frame)
    {
        if (frame <= 0 || _diagDeployStartFrame <= 0 || frame < _diagDeployStartFrame) return false;
        return _diagDeployEndFrame == 0 ? _deployWindowActive : frame < _diagDeployEndFrame;
    }

    /// <summary>LIVE TSB state returned by the Telemetry `tushonka` snapshot (diagnostic builds only).</summary>
    internal static Dictionary<string, object?> BuildTelemetrySnapshot()
    {
        int gridPoolTotal = 0;
        foreach (var list in GridPool.Values) gridPoolTotal += list.Count;
        int gridViewPoolTotal = 0;
        foreach (var list in GridViewPool.Values) gridViewPoolTotal += list.Count;

        return new Dictionary<string, object?>
        {
            ["plugin_version"] = Plugin.PluginVersion,
            ["frame"] = Time.frameCount,
            ["enabled"] = _enabled,
            ["prewarm_enabled"] = _prewarmEnabled,
            ["keep_hooks_ok"] = _keepHooksOk,
            ["keep_suspended"] = _keepSuspended,
            ["errors_since_reset"] = _errorTotalSinceReset,
            ["world_alive"] = IsWorldAlive(_worldRef),
            ["blocked"] = CompatGuard.DescribeBlocked(),
            ["compat"] = new Dictionary<string, object?>
            {
                ["dynamicmaps"] = DynamicMapsCompat.KnownActive,
                ["healthyinventory"] = HealthyInventoryCompat.KnownActive,
                ["livegearpreview"] = LiveGearPreviewCompat.KnownActive,
                ["keycardpouch"] = KeycardPouchCompat.KnownActive,
                ["lootradius"] = LootRadiusCompat.KnownActive,
                ["lootradius_bridge"] = LootRadiusCompat.ScreenKeepBridgeAvailable,
                ["uifixes"] = UIFixesCompat.KnownActive,
                ["questscreenoptimization"] = QuestScreenOptimizationCompat.KnownActive,
            },
            ["state"] = new Dictionary<string, object?>
            {
                ["ui_blur_hook_ok"] = _uiBlurSuppressOk,
                ["ui_blur_suppressed"] = _diagBlurSuppressed,
                ["tasks_hook_ok"] = _tasksKeepHookOk,
                ["tasks_built"] = _tasksBuilt,
                ["tasks_kept"] = _tasksKept,
                ["tasks_moved"] = _tasksMoved,
                ["tasks_vanilla_shows"] = _diagTasksVanillaShows,
                ["tasks_fast_shows"] = _diagTasksFastShows,
                ["tasks_kept_closes"] = _diagTasksKeptCloses,
                ["mqv_built"] = _mqvBuilt,
                ["mqv_kept"] = _mqvKept,
                ["mqv_vanilla_shows"] = _diagMqvVanillaShows,
                ["mqv_fast_shows"] = _diagMqvFastShows,
                ["mqv_kept_closes"] = _diagMqvKeptCloses,
                ["tp_built"] = _tpBuilt,
                ["tp_kept"] = _tpKept,
                ["tp_dirty"] = _tpDirtyOnShow,
                ["tp_vanilla_shows"] = _diagTpVanillaShows,
                ["tp_fast_shows"] = _diagTpFastShows,
                ["tp_kept_closes"] = _diagTpKeptCloses,
                ["vtasks_hook_ok"] = _tasksVirtualHookOk,
                ["vtasks_active"] = _virtualTasksList != null,
                ["vtasks_visible"] = _virtualTasksList?.RowCount ?? 0,
                ["vtasks_total"] = _virtualTasksList?.TotalCount ?? 0,
                ["vtasks_starts"] = _diagVtStarts,
                ["vtasks_errors"] = _diagVtErrors,
                ["vtasks_restores"] = _diagVtRestores,
                ["vtasks_rows_created"] = _diagVtRowsCreated,
                ["vtasks_rows_reused"] = _diagVtRowsReused,
                ["vtasks_row_pool"] = VirtualTasksList.PooledRowCount,
                ["vtasks_last_start_ms"] = _diagVtLastStartMs,
                ["screen_kept"] = _screenKept,
                ["screen_moved"] = _screenMoved,
                ["keep_this_close"] = _keepThisClose,
                ["loot_shown"] = _lootShown,
                ["items_panel_moved"] = _itemsPanelMoved,
                ["tab_switch_keep_loot"] = _tabSwitchKeepLoot,
                ["quick_shown"] = _quickShown,
                ["quick_kept"] = _quickKept,
                ["complex_panel_shown"] = _complexPanelShown,
                ["corpse_held"] = _corpseHeld,
                ["simple_loot_shown"] = _simpleLootShown,
                ["simple_loot_fake_stash"] = _simpleLootIsFakeStash,
                ["pending_close"] = PendingClose.Count,
                ["parked_kills"] = ParkedKills.Count,
            },
            ["prewarm"] = new Dictionary<string, object?>
            {
                ["scheduled"] = _prewarmScheduled,
                ["slot_pool"] = Pool.Count,
                ["slot_views_built"] = _prewarmCreated,
                ["grid_pending"] = _gridPrewarmPending,
                ["layout_built"] = _layoutPrewarmBuilt,
                ["screen_warm_state"] = _screenWarmState,
                ["player_prebuild_state"] = _playerPrebuildState,
                ["player_panels_ready"] = _playerPrebuildPanelsReady,
                ["corpse_prewarm_pending"] = _corpsePrewarmPending,
                ["corpse_tab_cloned"] = _corpseTab != null,
            },
            ["deferral"] = new Dictionary<string, object?>
            {
                ["budget_ms"] = _deferredItemViewBudgetMs,
                ["grid_queue"] = DeferredItemViews.Count,
                ["slot_queue"] = DeferredSlotIcons.Count,
                ["slot_creating"] = _deferSlotCreating,
                ["loot_scope"] = _lootDeferScope,
            },
            ["gate"] = new Dictionary<string, object?>
            {
                ["frame_ms"] = QuietGate.FrameMs,
                ["baseline_ms"] = QuietGate.BaselineMs,
                ["threshold_ms"] = QuietGate.ThresholdMs,
                ["quiet"] = QuietGate.IsQuiet,
                ["background_quiet"] = BackgroundQuiet,
                ["samples"] = QuietGate.Samples,
                ["passes"] = QuietGate.Passes,
                ["skips"] = QuietGate.Skips,
                ["spike_skips"] = QuietGate.SpikeSkips,
                ["cooldown_skips"] = QuietGate.CooldownSkips,
                ["skip_deferral"] = _diagGateSkipDeferral,
                ["skip_pending_close"] = _diagGateSkipPendingClose,
                ["skip_corpse_tabhide"] = _diagGateSkipCorpseTabHide,
                ["skip_prewarm_slots"] = _diagGateSkipPrewarmSlots,
                ["skip_prewarm_grid"] = _diagGateSkipPrewarmGrid,
                ["skip_screen_warm"] = _diagGateSkipScreenWarm,
                ["skip_player_prebuild"] = _diagGateSkipPlayerPrebuild,
                ["skip_quest_warning"] = _diagGateSkipQuestWarning,
                ["skip_corpse_prewarm"] = _diagGateSkipCorpsePrewarm,
            },
            ["deploy"] = new Dictionary<string, object?>
            {
                ["active"] = _deployWindowActive,
                ["elapsed_s"] = _deployWindowElapsed,
                ["start_frame"] = _diagDeployStartFrame,
                ["end_frame"] = _diagDeployEndFrame,
                ["end_reason"] = _diagDeployEndReason,
                ["slots_done_frame"] = _diagSlotsDoneFrame,
                ["slots_in_deploy"] = DiagFrameInDeploy(_diagSlotsDoneFrame),
                ["grid_done_frame"] = _diagGridDoneFrame,
                ["grid_in_deploy"] = DiagFrameInDeploy(_diagGridDoneFrame),
                ["layout_done_frame"] = _diagLayoutDoneFrame,
                ["layout_in_deploy"] = DiagFrameInDeploy(_diagLayoutDoneFrame),
                ["screen_done_frame"] = _diagScreenWarmDoneFrame,
                ["screen_in_deploy"] = DiagFrameInDeploy(_diagScreenWarmDoneFrame),
                ["prebuild_done_frame"] = _diagPrebuildDoneFrame,
                ["prebuild_in_deploy"] = DiagFrameInDeploy(_diagPrebuildDoneFrame),
                ["warning_done_frame"] = _diagWarningDoneFrame,
                ["warning_in_deploy"] = DiagFrameInDeploy(_diagWarningDoneFrame),
                ["corpse_done_frame"] = _diagCorpseDoneFrame,
                ["corpse_in_deploy"] = DiagFrameInDeploy(_diagCorpseDoneFrame),
            },
            ["deferral_coverage"] = new Dictionary<string, object?>
            {
                ["scope_simple"] = _diagScopeSimple,
                ["scope_containers"] = _diagScopeContainers,
                ["scope_equipment"] = _diagScopeEquipment,
                ["scope_complex"] = _diagScopeComplex,
                ["scope_prebuild"] = _diagScopePrebuild,
                ["grids_in_scope"] = _diagGridsInScope,
                ["grids_out_of_scope"] = _diagGridsOutOfScope,
                ["grid_items_in_scope"] = _diagGridItemsInScope,
                ["grid_items_out_of_scope"] = _diagGridItemsOutOfScope,
                ["grid_items_immediate"] = _diagGridItemsImmediate,
                ["grid_items_queued"] = _diagGridItemsQueued,
                ["grid_queue_full"] = _diagGridQueueFull,
                ["grid_item_views_outside_scope"] = _diagGridItemViewsOutsideScope,
                ["slot_icons_queued"] = _diagSlotIconsQueued,
                ["slot_icons_out_of_scope"] = _diagSlotIconsOutOfScope,
                ["slot_icons_unknown_type"] = _diagSlotIconsUnknownType,
                ["slot_icon_queue_full"] = _diagSlotIconQueueFull,
                ["deferred_grid_created"] = _diagDeferredGridCreated,
                ["deferred_grid_dropped"] = _diagDeferredGridDropped,
                ["deferred_slot_created"] = _diagDeferredSlotCreated,
                ["deferred_slot_dropped"] = _diagDeferredSlotDropped,
                ["cancelled_grid"] = _diagDeferredCancelledGrid,
                ["cancelled_slot"] = _diagDeferredCancelledSlot,
                ["cleared_grid"] = _diagDeferredClearedGrid,
                ["cleared_slot"] = _diagDeferredClearedSlot,
                ["flushed_grid"] = _diagDeferredFlushedGrid,
                ["flushed_slot"] = _diagDeferredFlushedSlot,
            },
            ["pools"] = new Dictionary<string, object?>
            {
                ["slot_total"] = Pool.Count,
                ["grid_total"] = gridPoolTotal,
                ["grid_keys"] = GridKeys.Count,
                ["gridview_total"] = gridViewPoolTotal,
                ["gridview_templates"] = GridViewTemplates.Count,
                ["grid_pool_ok"] = _gridPoolOk,
                ["gridview_pool_ok"] = _gridViewPoolOk,
                ["grid_defer_ok"] = _gridDeferOk,
                ["slot_defer_ok"] = _slotDeferOk,
            },
        };
    }
}
#endif
