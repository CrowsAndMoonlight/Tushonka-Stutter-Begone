using System.Reflection;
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

/// <summary>
/// Declarative table of every Harmony hook TSB installs. Each entry resolves its target, applies
/// TSB's prefix/postfix/finalizer and records its status under a stable name (also used by the
/// diagnostic/profiling builds and the feature gates).
/// </summary>
internal static class HookRegistry
{
    internal const string PrepareRepairHook = "GridView.PrepareItems repair";
    internal const string GetActiveSelfHook = "GameObject.get_activeSelf";

    internal sealed class HookSpec
    {
        public readonly string Name;
        public readonly Func<MethodBase?> Target;
        public readonly string? Prefix;
        public readonly string? Postfix;
        public readonly string? Finalizer;
        public readonly bool UseDefaultFinalizer;

        public HookSpec(
            string name,
            Func<MethodBase?> target,
            string? prefix = null,
            string? postfix = null,
            bool useDefaultFinalizer = true,
            string? finalizer = null)
        {
            Name = name;
            Target = target;
            Prefix = prefix;
            Postfix = postfix;
            UseDefaultFinalizer = useDefaultFinalizer;
            Finalizer = finalizer;
        }
    }

    internal static readonly HookSpec[] Hooks =
    {
        // Lifecycle / event hooks (recorded into events-*.jsonl by ProfilerRuntime in development builds;
        // in release builds these hooks only drive the fixes).
        new("InventoryScreen.Show(controller)",
            () => AccessTools.Method(typeof(InventoryScreen), "Show", new[] { typeof(InventoryScreen.InventoryScreenController) }),
            prefix: nameof(Patches.ShowControllerPrefix)),
        new("InventoryScreen.Show(full)",
            () => AccessTools.Method(typeof(InventoryScreen), "Show", new[]
            {
                typeof(IHealthController), typeof(InventoryController), typeof(QuestController), typeof(AchievementsController),
                typeof(PrestigeController), typeof(CompoundItem), typeof(EInventoryTab), typeof(IEftSession), typeof(ItemContext), typeof(bool),
            }),
            prefix: nameof(Patches.ShowFullPrefix)),
        new("InventoryScreen.Close",
            () => AccessTools.Method(typeof(InventoryScreen), "Close"),
            prefix: nameof(Patches.ClosePrefix)),
        new("InventoryScreenController.CloseAction",
            () => AccessTools.Method(typeof(InventoryScreen.InventoryScreenController), "CloseAction", new[] { typeof(bool) }),
            prefix: nameof(Patches.CloseActionPrefix)),
        new("ItemsPanel.Show",
            () => AccessTools.Method(typeof(ItemsPanel), "Show"),
            prefix: nameof(Patches.ItemsPanelShowPrefix),
            postfix: nameof(Patches.ItemsPanelShowPostfix)),
        new("ItemsPanel.UpdateEquipment",
            () => AccessTools.Method(typeof(ItemsPanel), "UpdateEquipment"),
            prefix: nameof(Patches.UpdateEquipmentPrefix)),
        new("GameWorld.OnGameStarted",
            () => AccessTools.Method(typeof(GameWorld), "OnGameStarted"),
            postfix: nameof(Patches.WorldStartedPostfix)),
        // World-end cleanup is driven without patching GameWorld.Dispose (already Harmony-patched by
        // LiveGearPreview; a second patch crashed at launch): a liveness watchdog in Tick plus
        // OnGameStarted cleanup handles world transitions.

        // Fix hooks: slot-view pool + raid player-inventory / HUD keep-alive.
        new("ContainersPanel.InstantiateSlotView",
            () => AccessTools.Method(typeof(ContainersPanel), "InstantiateSlotView"),
            prefix: nameof(Patches.ContainersInstantiatePrefix),
            postfix: nameof(Patches.ContainersInstantiatePostfix),
            useDefaultFinalizer: false),
        new("ContainersPanel.Show",
            () => AccessTools.Method(typeof(ContainersPanel), "Show"),
            prefix: nameof(Patches.ContainersShowPrefix),
            postfix: nameof(Patches.ContainersShowPostfix),
            useDefaultFinalizer: false),
        new("ContainersPanel.Close",
            () => AccessTools.Method(typeof(ContainersPanel), "Close"),
            prefix: nameof(Patches.ContainersClosePrefix),
            useDefaultFinalizer: false),
        new("EquipmentTab.Show",
            () => AccessTools.Method(typeof(EquipmentTab), "Show"),
            prefix: nameof(Patches.EquipmentTabShowPrefix),
            postfix: nameof(Patches.EquipmentTabShowPostfix),
            useDefaultFinalizer: false),
        new("EquipmentTab.Hide",
            () => AccessTools.Method(typeof(EquipmentTab), "Hide"),
            prefix: nameof(Patches.EquipmentTabHidePrefix),
            useDefaultFinalizer: false),
        new("UIElement.Close",
            () => AccessTools.Method(typeof(UIElement), "Close"),
            prefix: nameof(Patches.UiElementClosePrefix),
            useDefaultFinalizer: false),
        new("UIScreen.HideGameObject",
            () => AccessTools.Method(typeof(UIScreen), "HideGameObject"),
            prefix: nameof(Patches.UiScreenHideGameObjectPrefix),
            useDefaultFinalizer: false),
        new("UIScreen.ShowGameObject",
            () => AccessTools.Method(typeof(UIScreen), "ShowGameObject"),
            prefix: nameof(Patches.UiScreenShowGameObjectPrefix),
            useDefaultFinalizer: false),
        new("ComplexStashPanel.Show",
            () => AccessTools.Method(typeof(ComplexStashPanel), "Show"),
            prefix: nameof(Patches.ComplexStashShowPrefix),
            postfix: nameof(Patches.ComplexStashShowPostfix),
            useDefaultFinalizer: false),
        new("ComplexStashPanel.Close",
            () => AccessTools.Method(typeof(ComplexStashPanel), "Close"),
            prefix: nameof(Patches.ComplexStashClosePrefix),
            useDefaultFinalizer: false),
        new("ComplexStashPanel.UnConfigure",
            () => AccessTools.Method(typeof(ComplexStashPanel), "UnConfigure"),
            prefix: nameof(Patches.ComplexStashUnconfigurePrefix),
            useDefaultFinalizer: false),
        new("ContainedGridsView.CreateGrids",
            () => AccessTools.Method(typeof(ContainedGridsView), "CreateGrids"),
            prefix: nameof(Patches.CreateGridsPrefix),
            postfix: nameof(Patches.CreateGridsPostfix),
            useDefaultFinalizer: false),
        new("SearchableItemView.Show cleanup",
            () => AccessTools.Method(typeof(SearchableItemView.__c__DisplayClass12_0), "_Show_b__0"),
            prefix: nameof(Patches.SearchableGridsCleanupPrefix),
            useDefaultFinalizer: false),
        new("GeneratedGridsView.Show grid clone",
            () => AccessTools.Method(typeof(GeneratedGridsView), "_Show_b__1_0")
                ?? AccessTools.Method(typeof(GeneratedGridsView), "<Show>b__1_0"),
            prefix: nameof(Patches.GeneratedGridViewCreatePrefix),
            postfix: nameof(Patches.GeneratedGridViewCreatePostfix),
            useDefaultFinalizer: false),
        // Heavy corpse grid item-view deferral (smooths item-view creation over following frames).
        new("GridView.Show",
            () => AccessTools.Method(typeof(GridView), "Show"),
            prefix: nameof(Patches.GridViewShowPrefix),
            postfix: nameof(Patches.GridViewShowPostfix),
            useDefaultFinalizer: false),
        new("GridView.CreateItemView",
            () => AccessTools.Method(typeof(GridView), "CreateItemView", new[] { typeof(Item), typeof(LocationInGrid), typeof(ItemUiContext), typeof(IItemOwner) }),
            prefix: nameof(Patches.GridCreateItemViewPrefix),
            useDefaultFinalizer: false),
        new("GridView.Close",
            () => AccessTools.Method(typeof(GridView), "Close"),
            prefix: nameof(Patches.GridViewClosePrefix),
            useDefaultFinalizer: false),
        // Defensive recovery for EFT's rare GridView.PrepareItems "Collection was modified" abort on
        // searchable raid loot grids: suppress the exception and queue the missing item views through
        // TSB's deferred creation path so all items appear without reopening the container.
        new(PrepareRepairHook,
            () => AccessTools.Method(typeof(GridView), "PrepareItems"),
            useDefaultFinalizer: false,
            finalizer: nameof(Patches.PrepareItemsFinalizer)),
        new("SlotView.CreateItemView",
            () => AccessTools.Method(typeof(SlotView), "CreateItemView", new[] { typeof(Item), typeof(IItemOwner) }),
            prefix: nameof(Patches.SlotCreateItemViewPrefix),
            useDefaultFinalizer: false),
        new("SlotView.Close",
            () => AccessTools.Method(typeof(SlotView), "Close"),
            prefix: nameof(Patches.SlotViewClosePrefix),
            useDefaultFinalizer: false),
        new("SimpleStashPanel.Show",
            () => AccessTools.Method(typeof(SimpleStashPanel), "Show"),
            prefix: nameof(Patches.SimpleStashShowPrefix),
            postfix: nameof(Patches.SimpleStashShowPostfix),
            useDefaultFinalizer: false),
        new("SimpleStashPanel.Close",
            () => AccessTools.Method(typeof(SimpleStashPanel), "Close"),
            prefix: nameof(Patches.SimpleStashClosePrefix),
            useDefaultFinalizer: false),
        new("TabGroup.SelectionChangedHandler",
            () => AccessTools.Method(typeof(TabGroup), "SelectionChangedHandler"),
            prefix: nameof(Patches.TabGroupSelectionHandlerPrefix),
            useDefaultFinalizer: false),
        new("InventoryScreen.TrySwitchTab",
            () => AccessTools.Method(typeof(InventoryScreen), "TrySwitchTab"),
            prefix: nameof(Patches.TrySwitchTabPrefix),
            useDefaultFinalizer: false),
        new("UIInputNode.Close",
            () => AccessTools.Method(typeof(UIInputNode), "Close"),
            prefix: nameof(Patches.UiInputNodeClosePrefix),
            useDefaultFinalizer: false),
        new("InventoryScreenQuickAccessPanel.Show(4)",
            () => AccessTools.Method(typeof(InventoryScreenQuickAccessPanel), "Show", new[] { typeof(InventoryController), typeof(ItemUiContext), typeof(GamePlayerOwner), typeof(InsuranceCompany) }),
            prefix: nameof(Patches.QuickAccessShowPrefix),
            postfix: nameof(Patches.QuickAccessShowPostfix),
            useDefaultFinalizer: false),
        new("InventoryScreenQuickAccessPanel.Hide",
            () => AccessTools.Method(typeof(InventoryScreenQuickAccessPanel), "Hide"),
            prefix: nameof(Patches.QuickAccessHidePrefix),
            useDefaultFinalizer: false),
        new("InventoryScreenQuickAccessPanel.AnimatedHide",
            () => AccessTools.Method(typeof(InventoryScreenQuickAccessPanel), "AnimatedHide"),
            prefix: nameof(Patches.QuickAccessAnimatedHidePrefix),
            useDefaultFinalizer: false),
        new("HealthParametersPanel.Show",
            () => AccessTools.Method(typeof(HealthParametersPanel), "Show"),
            prefix: nameof(Patches.HealthParametersShowPrefix),
            postfix: nameof(Patches.HealthParametersShowPostfix),
            useDefaultFinalizer: false),
        new("InventoryScreenHealthPanel.Show",
            () => AccessTools.Method(typeof(InventoryScreenHealthPanel), "Show"),
            prefix: nameof(Patches.HealthPanelShowPrefix),
            postfix: nameof(Patches.HealthPanelShowPostfix),
            useDefaultFinalizer: false),
        new("MainQuestUnreadWarning.Show",
            () => AccessTools.Method(typeof(MainQuestUnreadWarning), "Show"),
            prefix: nameof(Patches.QuestWarningShowPrefix),
            useDefaultFinalizer: false),
        new("MainQuestUnreadWarning.Close",
            () => AccessTools.Method(typeof(MainQuestUnreadWarning), "Close"),
            prefix: nameof(Patches.QuestWarningClosePrefix),
            useDefaultFinalizer: false),
        new(GetActiveSelfHook,
            () => typeof(GameObject).GetMethod("get_activeSelf", Type.EmptyTypes),
            prefix: nameof(Patches.GetActiveSelfPrefix),
            useDefaultFinalizer: false),
    };

    /// <summary>
    /// Applies every hook in <see cref="Hooks"/> and returns the per-hook status map ("ok" or an error).
    /// A failed hook never aborts the others; the feature gates decide what stays enabled.
    /// </summary>
    internal static Dictionary<string, string> ApplyAll(Harmony harmony)
    {
        var statuses = new Dictionary<string, string>();
        for (int i = 0; i < Hooks.Length; i++) ApplyOne(harmony, statuses, Hooks[i]);
        return statuses;
    }

    internal static bool IsOk(Dictionary<string, string> statuses, string name)
    {
        return statuses.TryGetValue(name, out var status) && status == "ok";
    }

    internal static bool AllOkExcept(Dictionary<string, string> statuses, params string[] excluded)
    {
        foreach (var st in statuses)
        {
            if (st.Value == "ok") continue;
            bool skip = false;
            for (int i = 0; i < excluded.Length; i++)
            {
                if (excluded[i] == st.Key) { skip = true; break; }
            }
            if (!skip) return false;
        }
        return true;
    }

    private static void ApplyOne(Harmony harmony, Dictionary<string, string> statuses, HookSpec spec)
    {
        MethodBase? target;
        try { target = spec.Target(); }
        catch (Exception ex)
        {
            statuses[spec.Name] = $"target_resolve_failed: {ex.GetType().Name}: {ex.Message}";
            return;
        }
        if (target == null)
        {
            statuses[spec.Name] = "target_not_found";
            return;
        }

        try
        {
            var prefixMethod = spec.Prefix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(Patches), spec.Prefix));
            var postfixMethod = spec.Postfix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(Patches), spec.Postfix));
#if TSB_PROFILING
            HarmonyMethod? finalizerMethod = null;
            if (spec.Finalizer != null)
                finalizerMethod = new HarmonyMethod(AccessTools.Method(typeof(Patches), spec.Finalizer));
            else if (spec.Prefix != null && spec.UseDefaultFinalizer)
                finalizerMethod = new HarmonyMethod(AccessTools.Method(typeof(Patches), nameof(Patches.Finalizer)));
            harmony.Patch(target, prefix: prefixMethod, postfix: postfixMethod, finalizer: finalizerMethod);
#else
            if (spec.Finalizer != null)
                harmony.Patch(target, finalizer: new HarmonyMethod(AccessTools.Method(typeof(Patches), spec.Finalizer)));
            else
                harmony.Patch(target, prefix: prefixMethod, postfix: postfixMethod);
#endif
            CompatGuard.RegisterTarget(target);
            statuses[spec.Name] = "ok";
        }
        catch (Exception ex)
        {
            statuses[spec.Name] = $"patch_failed: {ex.GetType().Name}: {ex.Message}";
        }
    }
}
