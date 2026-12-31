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
public sealed class Plugin : BasePlugin
{
    public const string PluginGuid = "com.crowsandmoonlight.tushonkastutterbegone";
    public const string PluginName = "Tushonka-Stutter-Begone";
#if TSB_PROFILING
    public const string PluginVersion = "2.0.0-dev";
#elif TSB_DIAG
    public const string PluginVersion = "2.0.0-diag";
#else
    public const string PluginVersion = "2.0.0";
#endif

    public override void Load()
    {
        var harmony = new Harmony(PluginGuid);
        var statuses = new Dictionary<string, string>();

        var enabledCfg = Config.Bind(
            "General",
            "Enabled",
            true,
            "Master switch for all Tushonka-Stutter-Begone fixes and performance improvements. Set to false to disable the mod's behavior (troubleshooting / A-B comparison). Requires restarting the game.");
        var prewarmCfg = Config.Bind(
            "General",
            "Prewarm",
            true,
            "During deployment/idle frames after a raid starts: prebuilds pooled inventory views (slot views, all rig/backpack grid layouts), the raid InventoryScreen / player Gear panels and quest warning off-canvas, and warms the first-close costs, so the first inventory / container / corpse open and close are smoother. Requires restarting the game.");
        var deferredBudgetCfg = Config.Bind(
            "General",
            "DeferredBudgetMs",
            1.0f,
            new ConfigDescription(
                "Milliseconds of deferred item-view/slot-icon creation allowed per quiet frame for raid inventory, loot-container and corpse opens (clamped 0.2-5.0, default 1.0). Lower = work spread over more frames (smoother, slower fill-in); higher = faster fill-in. Requires restarting the game.",
                new AcceptableValueRange<float>(0.2f, 5.0f)));
        var autoFallbackCfg = Config.Bind(
            "Compatibility",
            "AutoFallback",
            true,
            "Automatically fold TSB's affected optimizations back to vanilla behavior when another mod's Harmony patches touch the same inventory UI code paths. Unknown owners trigger fallback; known-compatible mods with active compatibility shims are allowed. Set to false to disable compatibility fallback and keep all TSB features enabled. Requires restarting the game.");
#if TSB_PROFILING
        var profilingCfg = Config.Bind(
            "Profiling",
            "Enabled",
            true,
            "Profiling/dev build only: enables the event profiler (events-*.jsonl) and diagnostic timers. Disable to run the profiling build without profiling overhead. Release builds contain no profiling code. Requires restarting the game.");
        bool profilingOn = profilingCfg.Value;
#endif
#if TSB_PROFILING
        ContainersPoolRuntime.SetProfilingActive(profilingOn);
#endif
        CompatGuard.Initialize(Log, autoFallbackCfg.Value);
        ContainersPoolRuntime.Initialize(Log, enabledCfg.Value, prewarmCfg.Value, deferredBudgetCfg.Value);
        HudKeepAliveRuntime.Initialize(enabledCfg.Value);

        // Event hooks (recorded into events-*.jsonl by ProfilerRuntime in development builds; in release
        // builds these hooks only drive the fixes).
        TryPatch(harmony, statuses, "InventoryScreen.Show(controller)",
            AccessTools.Method(typeof(InventoryScreen), "Show", new[] { typeof(InventoryScreen.InventoryScreenController) }),
            prefix: nameof(Patches.ShowControllerPrefix));

        TryPatch(harmony, statuses, "InventoryScreen.Show(full)",
            AccessTools.Method(typeof(InventoryScreen), "Show", new[]
            {
                typeof(IHealthController), typeof(InventoryController), typeof(QuestController), typeof(AchievementsController),
                typeof(PrestigeController), typeof(CompoundItem), typeof(EInventoryTab), typeof(IEftSession), typeof(ItemContext), typeof(bool),
            }),
            prefix: nameof(Patches.ShowFullPrefix));

        TryPatch(harmony, statuses, "InventoryScreen.Close",
            AccessTools.Method(typeof(InventoryScreen), "Close"),
            prefix: nameof(Patches.ClosePrefix));

        TryPatch(harmony, statuses, "InventoryScreenController.CloseAction",
            AccessTools.Method(typeof(InventoryScreen.InventoryScreenController), "CloseAction", new[] { typeof(bool) }),
            prefix: nameof(Patches.CloseActionPrefix));

        TryPatch(harmony, statuses, "ItemsPanel.Show",
            AccessTools.Method(typeof(ItemsPanel), "Show"),
            prefix: nameof(Patches.ItemsPanelShowPrefix),
            postfix: nameof(Patches.ItemsPanelShowPostfix));

        TryPatch(harmony, statuses, "ItemsPanel.UpdateEquipment",
            AccessTools.Method(typeof(ItemsPanel), "UpdateEquipment"),
            prefix: nameof(Patches.UpdateEquipmentPrefix));

        TryPatch(harmony, statuses, "GameWorld.OnGameStarted",
            AccessTools.Method(typeof(GameWorld), "OnGameStarted"),
            postfix: nameof(Patches.WorldStartedPostfix));
        // World-end cleanup (restore HUD/screens, tear down held corpse UI before the next world) is driven
        // without patching GameWorld.Dispose: that concrete method is already Harmony-patched by
        // LiveGearPreview, and adding a second Harmony patch from TSB made launch crash in
        // DynamicResolver+DestroyScout.Finalize (GC). Instead a liveness watchdog in Tick detects the
        // destroyed raid world (and OnGameStarted cleans leftovers), so no world-end hook is needed.

        // Fix hooks: slot-view pool + raid player-inventory / HUD keep-alive.
        TryPatch(harmony, statuses, "ContainersPanel.InstantiateSlotView",
            AccessTools.Method(typeof(ContainersPanel), "InstantiateSlotView"),
            prefix: nameof(Patches.ContainersInstantiatePrefix),
            postfix: nameof(Patches.ContainersInstantiatePostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "ContainersPanel.Show",
            AccessTools.Method(typeof(ContainersPanel), "Show"),
            prefix: nameof(Patches.ContainersShowPrefix),
            postfix: nameof(Patches.ContainersShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "ContainersPanel.Close",
            AccessTools.Method(typeof(ContainersPanel), "Close"),
            prefix: nameof(Patches.ContainersClosePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "EquipmentTab.Show",
            AccessTools.Method(typeof(EquipmentTab), "Show"),
            prefix: nameof(Patches.EquipmentTabShowPrefix),
            postfix: nameof(Patches.EquipmentTabShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "EquipmentTab.Hide",
            AccessTools.Method(typeof(EquipmentTab), "Hide"),
            prefix: nameof(Patches.EquipmentTabHidePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "UIElement.Close",
            AccessTools.Method(typeof(UIElement), "Close"),
            prefix: nameof(Patches.UiElementClosePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "UIScreen.HideGameObject",
            AccessTools.Method(typeof(UIScreen), "HideGameObject"),
            prefix: nameof(Patches.UiScreenHideGameObjectPrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "UIScreen.ShowGameObject",
            AccessTools.Method(typeof(UIScreen), "ShowGameObject"),
            prefix: nameof(Patches.UiScreenShowGameObjectPrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "ComplexStashPanel.Show",
            AccessTools.Method(typeof(ComplexStashPanel), "Show"),
            prefix: nameof(Patches.ComplexStashShowPrefix),
            postfix: nameof(Patches.ComplexStashShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "ComplexStashPanel.Close",
            AccessTools.Method(typeof(ComplexStashPanel), "Close"),
            prefix: nameof(Patches.ComplexStashClosePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "ComplexStashPanel.UnConfigure",
            AccessTools.Method(typeof(ComplexStashPanel), "UnConfigure"),
            prefix: nameof(Patches.ComplexStashUnconfigurePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "ContainedGridsView.CreateGrids",
            AccessTools.Method(typeof(ContainedGridsView), "CreateGrids"),
            prefix: nameof(Patches.CreateGridsPrefix),
            postfix: nameof(Patches.CreateGridsPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "SearchableItemView.Show cleanup",
            AccessTools.Method(typeof(SearchableItemView.__c__DisplayClass12_0), "_Show_b__0"),
            prefix: nameof(Patches.SearchableGridsCleanupPrefix),
            useDefaultFinalizer: false);

        var gridViewCloneTarget = AccessTools.Method(typeof(GeneratedGridsView), "_Show_b__1_0")
            ?? AccessTools.Method(typeof(GeneratedGridsView), "<Show>b__1_0");
        TryPatch(harmony, statuses, "GeneratedGridsView.Show grid clone",
            gridViewCloneTarget,
            prefix: nameof(Patches.GeneratedGridViewCreatePrefix),
            postfix: nameof(Patches.GeneratedGridViewCreatePostfix),
            useDefaultFinalizer: false);

        // Heavy corpse grid item-view deferral (smooths item-view creation over following frames).
        TryPatch(harmony, statuses, "GridView.Show",
            AccessTools.Method(typeof(GridView), "Show"),
            prefix: nameof(Patches.GridViewShowPrefix),
            postfix: nameof(Patches.GridViewShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "GridView.CreateItemView",
            AccessTools.Method(typeof(GridView), "CreateItemView", new[] { typeof(Item), typeof(LocationInGrid), typeof(ItemUiContext), typeof(IItemOwner) }),
            prefix: nameof(Patches.GridCreateItemViewPrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "GridView.Close",
            AccessTools.Method(typeof(GridView), "Close"),
            prefix: nameof(Patches.GridViewClosePrefix),
            useDefaultFinalizer: false);

        // Defensive recovery for EFT's rare GridView.PrepareItems "Collection was modified" abort on
        // searchable raid loot grids: suppress the exception and queue the missing item views through
        // TSB's deferred creation path so all items appear without reopening the container.
        var prepareItems = AccessTools.Method(typeof(GridView), "PrepareItems");
        if (prepareItems == null) statuses["GridView.PrepareItems repair"] = "target_not_found";
        else
        {
            try
            {
                harmony.Patch(prepareItems, finalizer: new HarmonyMethod(AccessTools.Method(typeof(Patches), nameof(Patches.PrepareItemsFinalizer))));
                CompatGuard.RegisterTarget(prepareItems);
                statuses["GridView.PrepareItems repair"] = "ok";
            }
            catch (Exception ex) { statuses["GridView.PrepareItems repair"] = $"patch_failed: {ex.GetType().Name}: {ex.Message}"; }
        }

        TryPatch(harmony, statuses, "SlotView.CreateItemView",
            AccessTools.Method(typeof(SlotView), "CreateItemView", new[] { typeof(Item), typeof(IItemOwner) }),
            prefix: nameof(Patches.SlotCreateItemViewPrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "SlotView.Close",
            AccessTools.Method(typeof(SlotView), "Close"),
            prefix: nameof(Patches.SlotViewClosePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "SimpleStashPanel.Show",
            AccessTools.Method(typeof(SimpleStashPanel), "Show"),
            prefix: nameof(Patches.SimpleStashShowPrefix),
            postfix: nameof(Patches.SimpleStashShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "SimpleStashPanel.Close",
            AccessTools.Method(typeof(SimpleStashPanel), "Close"),
            prefix: nameof(Patches.SimpleStashClosePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "TabGroup.SelectionChangedHandler",
            AccessTools.Method(typeof(TabGroup), "SelectionChangedHandler"),
            prefix: nameof(Patches.TabGroupSelectionHandlerPrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "InventoryScreen.TrySwitchTab",
            AccessTools.Method(typeof(InventoryScreen), "TrySwitchTab"),
            prefix: nameof(Patches.TrySwitchTabPrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "UIInputNode.Close",
            AccessTools.Method(typeof(UIInputNode), "Close"),
            prefix: nameof(Patches.UiInputNodeClosePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "InventoryScreenQuickAccessPanel.Show(4)",
            AccessTools.Method(typeof(InventoryScreenQuickAccessPanel), "Show", new[] { typeof(InventoryController), typeof(ItemUiContext), typeof(GamePlayerOwner), typeof(InsuranceCompany) }),
            prefix: nameof(Patches.QuickAccessShowPrefix),
            postfix: nameof(Patches.QuickAccessShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "InventoryScreenQuickAccessPanel.Hide",
            AccessTools.Method(typeof(InventoryScreenQuickAccessPanel), "Hide"),
            prefix: nameof(Patches.QuickAccessHidePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "InventoryScreenQuickAccessPanel.AnimatedHide",
            AccessTools.Method(typeof(InventoryScreenQuickAccessPanel), "AnimatedHide"),
            prefix: nameof(Patches.QuickAccessAnimatedHidePrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "HealthParametersPanel.Show",
            AccessTools.Method(typeof(HealthParametersPanel), "Show"),
            prefix: nameof(Patches.HealthParametersShowPrefix),
            postfix: nameof(Patches.HealthParametersShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "InventoryScreenHealthPanel.Show",
            AccessTools.Method(typeof(InventoryScreenHealthPanel), "Show"),
            prefix: nameof(Patches.HealthPanelShowPrefix),
            postfix: nameof(Patches.HealthPanelShowPostfix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "MainQuestUnreadWarning.Show",
            AccessTools.Method(typeof(MainQuestUnreadWarning), "Show"),
            prefix: nameof(Patches.QuestWarningShowPrefix),
            useDefaultFinalizer: false);

        TryPatch(harmony, statuses, "MainQuestUnreadWarning.Close",
            AccessTools.Method(typeof(MainQuestUnreadWarning), "Close"),
            prefix: nameof(Patches.QuestWarningClosePrefix),
            useDefaultFinalizer: false);


        var getActiveSelfTarget = typeof(GameObject).GetMethod("get_activeSelf", Type.EmptyTypes);
        TryPatch(harmony, statuses, "GameObject.get_activeSelf",
            getActiveSelfTarget,
            prefix: nameof(Patches.GetActiveSelfPrefix),
            useDefaultFinalizer: false);
        ContainersPoolRuntime.EnableItemsPanelKeepActive(getActiveSelfTarget != null && statuses["GameObject.get_activeSelf"] == "ok");
        ContainersPoolRuntime.EnableGridPool(statuses.TryGetValue("ContainedGridsView.CreateGrids", out var cgStatus) && cgStatus == "ok"
            && statuses.TryGetValue("SearchableItemView.Show cleanup", out var gcStatus) && gcStatus == "ok");
        ContainersPoolRuntime.EnableGridViewPool(statuses.TryGetValue("GeneratedGridsView.Show grid clone", out var gvStatus) && gvStatus == "ok");
        ContainersPoolRuntime.EnableGridDeferral(
            statuses.TryGetValue("GridView.Show", out var gsStatus) && gsStatus == "ok"
            && statuses.TryGetValue("GridView.CreateItemView", out var gciStatus) && gciStatus == "ok"
            && statuses.TryGetValue("GridView.Close", out var gvcStatus) && gvcStatus == "ok");
        ContainersPoolRuntime.EnableSlotDeferral(
            statuses.TryGetValue("SlotView.CreateItemView", out var scStatus) && scStatus == "ok"
            && statuses.TryGetValue("SlotView.Close", out var svcStatus) && svcStatus == "ok");

        // Fail-closed gate for the keep-alive/fast-show/prewarm machinery: if any of its hooks failed to
        // apply, none of the keep logic runs and the vanilla Show/Close paths handle everything.
        // GridView.PrepareItems repair is an independent finalizer safety net and GameObject.get_activeSelf
        // has its own gate (EnableItemsPanelKeepActive).
        bool keepHooksOk = true;
        foreach (var st in statuses)
        {
            if (st.Key == "GridView.PrepareItems repair" || st.Key == "GameObject.get_activeSelf") continue;
            if (st.Value != "ok") { keepHooksOk = false; break; }
        }
        ContainersPoolRuntime.EnableKeepAlive(keepHooksOk);
        HudKeepAliveRuntime.SetHooksOk(keepHooksOk);

#if TSB_PROFILING
        if (profilingOn)
        {
            Diag.Register(harmony, statuses);
            ProfilerRuntime.Initialize(Log, statuses);
        }
#endif
#if TSB_PROFILING || TSB_DIAG
        // Diagnostic-only hook: log the HUD state when the hideout shooting range toggles its HUD panels.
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
                "Diagnostic/dev builds only: semicolon-separated TSB target names (Type.Method, e.g. ComplexStashPanel.Show;GridView.Show) that a simulated unknown Harmony owner patches, to test automatic compatibility fallback. Release builds have no such option.");
            CompatGuard.InitDiagnosticSimulation(simulateCfg.Value);
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("compat", $"diag simulation init failed: {ex.GetType().Name}: {ex.Message}"); }
#endif

        AddComponent<ModRuntime>();
#if TSB_PROFILING
        if (profilingOn)
        {
            ProfilerRuntime.InstallPlayerLoopTiming();
            Log.LogInfo($"{PluginName} {PluginVersion} loaded. Event log: {(ProfilerRuntime.SessionFile.Length > 0 ? ProfilerRuntime.SessionFile : "<unavailable>")}");
        }
        else
        {
            Log.LogInfo($"{PluginName} {PluginVersion} loaded (profiling disabled via config).");
        }
        Log.LogInfo($"fix Enabled -> {(enabledCfg.Value ? "enabled" : "disabled")}; Prewarm -> {(prewarmCfg.Value ? "enabled" : "disabled")}; DeferredBudgetMs -> {deferredBudgetCfg.Value:F2}; Profiling -> {(profilingOn ? "enabled" : "disabled")}");
        foreach (var status in statuses)
        {
            if (status.Value == "ok")
            {
                if (profilingOn) Log.LogInfo($"hook {status.Key} -> ok");
            }
            else Log.LogWarning($"hook {status.Key} -> {status.Value}");
        }
#elif TSB_DIAG
        // Diagnostic build (logging only, no profiler/Diag instrumentation hooks): one loaded line, warnings
        // only for hooks that failed to apply, plus TSB's world/corpse/keep-alive/defer LogNote diagnostics.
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
#if TSB_PROFILING
        if (ContainersPoolRuntime.ProfilingActive) ProfilerRuntime.Shutdown();
#endif
        return true;
    }

    private static void TryPatch(Harmony harmony, Dictionary<string, string> statuses, string name, MethodBase? target, string? prefix = null, string? postfix = null, bool useDefaultFinalizer = true)
    {
        if (target == null)
        {
            statuses[name] = "target_not_found";
            return;
        }

        try
        {
            var prefixMethod = prefix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(Patches), prefix));
            var postfixMethod = postfix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(Patches), postfix));
#if TSB_PROFILING
            var finalizerMethod = prefix == null || !useDefaultFinalizer ? null : new HarmonyMethod(AccessTools.Method(typeof(Patches), nameof(Patches.Finalizer)));
            harmony.Patch(target, prefix: prefixMethod, postfix: postfixMethod, finalizer: finalizerMethod);
#else
            harmony.Patch(target, prefix: prefixMethod, postfix: postfixMethod);
#endif
            CompatGuard.RegisterTarget(target);
            statuses[name] = "ok";
        }
        catch (Exception ex)
        {
            statuses[name] = $"patch_failed: {ex.GetType().Name}: {ex.Message}";
        }
    }
}

public class ModRuntime : MonoBehaviour
{
    private void Update()
    {
        // Boundary guard: an exception escaping Update would abort the rest of TSB's per-frame work.
        try
        {
#if TSB_PROFILING
            if (ContainersPoolRuntime.ProfilingActive)
            {
                Diag.Tick();
                ProfilerRuntime.OnFrameTick();
            }
#endif
            HudKeepAliveRuntime.Tick();
            ContainersPoolRuntime.Tick();
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogError("mod-update", ex);
        }
    }

    private void OnApplicationQuit()
    {
#if TSB_PROFILING
        if (ContainersPoolRuntime.ProfilingActive) ProfilerRuntime.Shutdown();
#endif
    }
}
