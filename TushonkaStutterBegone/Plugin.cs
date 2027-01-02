using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.Achievements;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Health;
using EFT.UI.Insurance;
using EFT.UI.Quests;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;

namespace TushonkaStutterBegone;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed partial class Plugin : BasePlugin
{
    public const string PluginGuid = "com.crowsandmoonlight.tushonkastutterbegone";
    public const string PluginName = "Tushonka-Stutter-Begone";
    // PluginVersion is generated from VersionPrefix in TushonkaStutterBegone.csproj
    // (obj/.../PluginVersion.g.cs), which is the single source for release/-diag versions.

    public override void Load()
    {
        var harmony = new Harmony(PluginGuid);

        var enabledCfg = Config.Bind(
            "General",
            "Enabled",
            true,
            "Master switch for all Tushonka-Stutter-Begone fixes and performance improvements. Set to false to disable the mod's behavior (troubleshooting / A-B comparison). Requires restarting the game.");
        var prewarmCfg = Config.Bind(
            "General",
            "Prewarm",
            true,
            "During the hidden raid deploy countdown (and quiet idle frames after it): prebuilds pooled inventory views (slot views, all rig/backpack grid layouts), the raid InventoryScreen / player Gear panels and quest warning off-canvas, warms the Tasks pool/prewarm objects and the Overall tab's stats layouts (Overall/PMC/Scav) and preview setup, and warms the first-close costs, so the first inventory / container / corpse / Tasks / Overall open and close are smoother. Requires restarting the game.");
        var deferredBudgetCfg = Config.Bind(
            "General",
            "DeferredBudgetMs",
            1.0f,
            new ConfigDescription(
                "Milliseconds of deferred item-view/slot-icon/reward-row/stat-row creation allowed per quiet frame for raid inventory, loot-container, corpse and Tasks/Overall opens (also on hidden deploy-countdown frames for deploy-generated work; clamped 0.2-5.0, default 1.0). Lower = work spread over more frames (smoother, slower fill-in); higher = faster fill-in. Requires restarting the game.",
                new AcceptableValueRange<float>(0.2f, 5.0f)));
        var autoFallbackCfg = Config.Bind(
            "Compatibility",
            "AutoFallback",
            true,
            "Automatically fold TSB's affected optimizations back to vanilla behavior when another mod's Harmony patches touch the same inventory UI code paths. Unknown owners trigger compatibility fallback; known-compatible mods with active compatibility shims are allowed. Set to false to disable unknown-owner compatibility fallback; verified compatibility shims still apply. Requires restarting the game.");
        CompatGuard.Initialize(Log, autoFallbackCfg.Value);
        ContainersPoolRuntime.Initialize(Log, enabledCfg.Value, prewarmCfg.Value, deferredBudgetCfg.Value);
        HudKeepAliveRuntime.Initialize(enabledCfg.Value);

        var statuses = HookRegistry.ApplyAll(harmony);
        ContainersPoolRuntime.EnableItemsPanelKeepActive(HookRegistry.IsOk(statuses, HookRegistry.GetActiveSelfHook));
        ContainersPoolRuntime.EnableGridPool(HookRegistry.IsOk(statuses, "ContainedGridsView.CreateGrids")
            && HookRegistry.IsOk(statuses, "SearchableItemView.Show cleanup"));
        ContainersPoolRuntime.EnableGridViewPool(HookRegistry.IsOk(statuses, "GeneratedGridsView.Show grid clone"));
        ContainersPoolRuntime.EnableGridDeferral(
            HookRegistry.IsOk(statuses, "GridView.Show")
            && HookRegistry.IsOk(statuses, "GridView.CreateItemView")
            && HookRegistry.IsOk(statuses, "GridView.Close"));
        ContainersPoolRuntime.EnableSlotDeferral(
            HookRegistry.IsOk(statuses, "SlotView.CreateItemView")
            && HookRegistry.IsOk(statuses, "SlotView.Close"));
        ContainersPoolRuntime.EnableUiBlurSuppression(
            HookRegistry.IsOk(statuses, HookRegistry.DisableUiBlurRsHook)
            && HookRegistry.IsOk(statuses, HookRegistry.DisableUiBlurMonoHook));
        ContainersPoolRuntime.EnableTasksKeep(
            HookRegistry.IsOk(statuses, HookRegistry.TasksShowHook),
            HookRegistry.IsOk(statuses, HookRegistry.MainQuestTabShowHook));
        ContainersPoolRuntime.EnableLinkedItemPool(HookRegistry.IsOk(statuses, HookRegistry.LinkedItemsShowHook));
        ContainersPoolRuntime.EnableObjectiveViewPool(HookRegistry.IsOk(statuses, HookRegistry.ObjectiveTemplateHook));
        ContainersPoolRuntime.EnableRewardViewPool(
            HookRegistry.IsOk(statuses, HookRegistry.RewardClearHook)
            && HookRegistry.IsOk(statuses, HookRegistry.RewardShowListHook)
            && HookRegistry.IsOk(statuses, HookRegistry.RewardAddHook)
            && HookRegistry.IsOk(statuses, HookRegistry.RewardInitialBlockHook));
        ContainersPoolRuntime.EnableOverallStatsCache(
            HookRegistry.IsOk(statuses, HookRegistry.StatisticsSpawnHook)
            && HookRegistry.IsOk(statuses, HookRegistry.StatisticsCreateVerticalGroupHook)
            && HookRegistry.IsOk(statuses, HookRegistry.StatGroupViewShowHook));
        ContainersPoolRuntime.EnableOverallScreenKeep(
            HookRegistry.IsOk(statuses, HookRegistry.OverallScreenShowHook)
            && HookRegistry.IsOk(statuses, HookRegistry.OverallScreenCloseHook));
        ContainersPoolRuntime.EnableTasksListVirtualization(
            HookRegistry.IsOk(statuses, HookRegistry.TasksPanelShowHook)
            && HookRegistry.IsOk(statuses, HookRegistry.TasksFilterValidateHook)
            && HookRegistry.IsOk(statuses, HookRegistry.TasksFilterSortHook)
            && HookRegistry.IsOk(statuses, HookRegistry.TasksSortHook));

        // Fail-closed gate for the keep-alive/fast-show/prewarm machinery: if any of its hooks failed to
        // apply, none of the keep logic runs and the vanilla Show/Close paths handle everything.
        // GridView.PrepareItems repair is an independent finalizer safety net, GameObject.get_activeSelf,
        // TasksScreen.Show, MainQuestTabView.Show and the TasksPanel virtual-list hooks have their own
        // gates, and CameraManager.Blur is an independent optional visual optimization.
        bool keepHooksOk = HookRegistry.AllOkExcept(statuses, HookRegistry.PrepareRepairHook, HookRegistry.GetActiveSelfHook,
            HookRegistry.DisableUiBlurRsHook, HookRegistry.DisableUiBlurMonoHook, HookRegistry.TasksShowHook,
            HookRegistry.MainQuestTabShowHook, HookRegistry.NotesScrollUpdateLayoutHook, HookRegistry.LinkedItemsShowHook,
            HookRegistry.ObjectiveTemplateHook,
            HookRegistry.RewardClearHook, HookRegistry.RewardShowListHook, HookRegistry.RewardAddHook,
            HookRegistry.RewardInitialBlockHook,
            HookRegistry.StatisticsSpawnHook, HookRegistry.StatisticsCreateVerticalGroupHook, HookRegistry.StatGroupViewShowHook,
            HookRegistry.OverallScreenShowHook, HookRegistry.OverallScreenCloseHook,
            HookRegistry.TasksPanelShowHook, HookRegistry.TasksFilterValidateHook, HookRegistry.TasksFilterSortHook,
            HookRegistry.TasksSortHook);
        ContainersPoolRuntime.EnableKeepAlive(keepHooksOk);
        HudKeepAliveRuntime.SetHooksOk(keepHooksOk);

#if TSB_DIAG
        // Diagnostic-only hook: log the HUD state when the hideout shooting range toggles its HUD panels.
        // Optional Telemetry bridge (no-op when SPT-Telemetry is not installed): registers the `tushonka`
        // snapshot and forwards diagnostic log markers to Telemetry's events.jsonl.
        try
        {
            var hideoutCtrl = AccessTools.Inner(typeof(EftBattleUIScreen), "HideoutBattleUIScreenController");
            var shootingRange = hideoutCtrl != null ? AccessTools.Method(hideoutCtrl, "OnShootingRangeStatus", new[] { typeof(bool) }) : null;
            if (shootingRange == null) statuses["diag HideoutBattleUIScreenController.OnShootingRangeStatus"] = "target_not_found";
            else
            {
                harmony.Patch(shootingRange, postfix: new HarmonyMethod(AccessTools.Method(typeof(Patches), nameof(Patches.HideoutShootingRangeStatusPostfix))));
                statuses["diag HideoutBattleUIScreenController.OnShootingRangeStatus"] = "ok";
            }
        }
        catch (Exception ex) { statuses["diag HideoutBattleUIScreenController.OnShootingRangeStatus"] = $"patch_failed: {ex.GetType().Name}: {ex.Message}"; }
        ContainersPoolRuntime.LogNote("hud", $"diag hook HideoutBattleUIScreenController.OnShootingRangeStatus -> {(statuses.TryGetValue("diag HideoutBattleUIScreenController.OnShootingRangeStatus", out var srs) ? srs : "missing")}");
        try
        {
            var simulateCfg = Config.Bind(
                "Diagnostic",
                "SimulateUnknownPatch",
                "",
                "Diagnostic builds only: semicolon-separated TSB target names (Type.Method, e.g. ComplexStashPanel.Show;GridView.Show) that a simulated unknown Harmony owner patches, to test automatic compatibility fallback. Release builds have no such option.");
            CompatGuard.InitDiagnosticSimulation(simulateCfg.Value);
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("compat", $"diag simulation init failed: {ex.GetType().Name}: {ex.Message}"); }
        TelemetryBridge.Initialize();
        DiagQuestProbes.Install(harmony);
#endif

        AddComponent<ModRuntime>();
#if TSB_DIAG
        // Diagnostic build: logging/diagnostics only (no profiler/Diag instrumentation hooks): one loaded
        // line, warnings only for hooks that failed to apply, plus TSB's world/corpse/keep-alive/defer
        // LogNote diagnostics and the optional Telemetry bridge.
        Log.LogInfo($"{PluginName} {PluginVersion} loaded.");
        foreach (var status in statuses)
        {
            if (status.Value != "ok") Log.LogWarning($"hook {status.Key} -> {status.Value}");
        }
#else
        Log.LogInfo($"{PluginName} {PluginVersion} loaded.");
#endif
    }

    public override bool Unload()
    {
        return true;
    }

}

public class ModRuntime : MonoBehaviour
{
    public ModRuntime(IntPtr ptr) : base(ptr) { }

    private void Update()
    {
        // Boundary guard: an exception escaping Update would abort the rest of TSB's per-frame work.
        try
        {
#if TSB_DIAG
            TelemetryBridge.Tick();
#endif
            HudKeepAliveRuntime.Tick();
            ContainersPoolRuntime.Tick();
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogError("mod-update", ex);
        }
    }

    private void LateUpdate()
    {
        // Late-frame virtual list viewport refresh (after layout/scroll updates, like QSO's driver).
        try { ContainersPoolRuntime.LateTick(); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("mod-lateupdate", ex); }
#if TSB_DIAG
        DiagQuestProbes.Flush();
#endif
    }
}
