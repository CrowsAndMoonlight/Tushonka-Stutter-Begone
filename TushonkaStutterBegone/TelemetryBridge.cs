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
            },
            ["state"] = new Dictionary<string, object?>
            {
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
