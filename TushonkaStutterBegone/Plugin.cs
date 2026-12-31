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
    // (obj/.../PluginVersion.g.cs), which is the single source for release/-diag/-dev versions.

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

        // Fail-closed gate for the keep-alive/fast-show/prewarm machinery: if any of its hooks failed to
        // apply, none of the keep logic runs and the vanilla Show/Close paths handle everything.
        // GridView.PrepareItems repair is an independent finalizer safety net and GameObject.get_activeSelf
        // has its own gate (EnableItemsPanelKeepActive).
        bool keepHooksOk = HookRegistry.AllOkExcept(statuses, HookRegistry.PrepareRepairHook, HookRegistry.GetActiveSelfHook);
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

}

public class ModRuntime : MonoBehaviour
{
    public ModRuntime(IntPtr ptr) : base(ptr) { }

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
