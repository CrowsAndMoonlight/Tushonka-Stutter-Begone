using System.Reflection;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.Achievements;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;

namespace TushonkaStutterBegone;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class Plugin : BasePlugin
{
    public const string PluginGuid = "local.spt.tushonkastutterbegone";
    public const string PluginName = "Tushonka-Stutter-Begone";
    public const string PluginVersion = "1.7.0";

    public override void Load()
    {
        var harmony = new Harmony(PluginGuid);
        var statuses = new Dictionary<string, string>();

        var smoothInventory = Config.Bind(
            "Fix",
            "SmoothInventoryOpen",
            true,
            "Raid inventory fixes: pool/reuse ContainersPanel slot views, keep the player's ContainersPanel, EquipmentTab, InventoryScreen, raid HUD and corpse EquipmentTab clone alive across inventory opens/closes/tab switches, and keep looted Pockets slot views in the right layout order. Set false for an unmodified baseline.");
        var prewarmViews = Config.Bind(
            "Fix",
            "PrewarmSlotViews",
            true,
            "After a world starts, build pooled ContainersPanel slot views one per frame so the first open can reuse them.");
        ContainersPoolRuntime.Initialize(Log, smoothInventory.Value, prewarmViews.Value);
        HudKeepAliveRuntime.Initialize(smoothInventory.Value);

        // Event hooks (recorded into events-*.jsonl by ProfilerRuntime).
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
            prefix: nameof(Patches.ItemsPanelShowPrefix));

        TryPatch(harmony, statuses, "ItemsPanel.UpdateEquipment",
            AccessTools.Method(typeof(ItemsPanel), "UpdateEquipment"),
            prefix: nameof(Patches.UpdateEquipmentPrefix));

        TryPatch(harmony, statuses, "GameWorld.OnGameStarted",
            AccessTools.Method(typeof(GameWorld), "OnGameStarted"),
            postfix: nameof(Patches.WorldStartedPostfix));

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

        ProfilerRuntime.Initialize(Log, statuses);
        AddComponent<ProfilerRunner>();
        ProfilerRuntime.InstallPlayerLoopTiming();

        Log.LogInfo($"{PluginName} {PluginVersion} loaded. Event log: {(ProfilerRuntime.SessionFile.Length > 0 ? ProfilerRuntime.SessionFile : "<unavailable>")}");
        Log.LogInfo($"fix SmoothInventoryOpen -> {(smoothInventory.Value ? "enabled" : "disabled")}; PrewarmSlotViews -> {(prewarmViews.Value ? "enabled" : "disabled")}");
        foreach (var status in statuses)
        {
            if (status.Value == "ok") Log.LogInfo($"hook {status.Key} -> ok");
            else Log.LogWarning($"hook {status.Key} -> {status.Value}");
        }
    }

    public override bool Unload()
    {
        ProfilerRuntime.Shutdown();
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
            var finalizerMethod = prefix == null || !useDefaultFinalizer ? null : new HarmonyMethod(AccessTools.Method(typeof(Patches), nameof(Patches.Finalizer)));
            harmony.Patch(target, prefix: prefixMethod, postfix: postfixMethod, finalizer: finalizerMethod);
            statuses[name] = "ok";
        }
        catch (Exception ex)
        {
            statuses[name] = $"patch_failed: {ex.GetType().Name}: {ex.Message}";
        }
    }
}

public class ProfilerRunner : MonoBehaviour
{
    private void Update()
    {
        ProfilerRuntime.OnFrameTick();
        ContainersPoolRuntime.Tick();
    }

    private void OnApplicationQuit()
    {
        ProfilerRuntime.Shutdown();
    }
}
