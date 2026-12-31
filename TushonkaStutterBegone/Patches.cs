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
using UnityEngine;

namespace TushonkaStutterBegone;

internal static class Patches
{
    internal static void ShowControllerPrefix(
        InventoryScreen __instance,
        InventoryScreen.InventoryScreenController controller
#if TSB_PROFILING
        , out CallScope? __state
#endif
        )
    {
        try
        {
            ContainersPoolRuntime.EndRaidClose();
            ContainersPoolRuntime.NoteRaidController(controller);
            ContainersPoolRuntime.NoteRaidScreen(__instance, controller);
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("show-controller", ex); }

#if TSB_PROFILING
        __state = ProfilerRuntime.EnterCall("InventoryScreen.Show(controller)", "inventory_open", ctx =>
        {
            if (controller == null) return;
            ctx.ControllerType = controller.GetType().Name;
            try { ctx.InRaid = controller.InRaid; } catch { }
            try { ctx.Tab = controller.InventoryTab.ToString(); } catch { }
            try { ctx.ShowAsGrid = controller.ShowAsGridContent; } catch { }
            try
            {
                var loot = controller.LootItem;
                if (loot != null)
                {
                    ctx.HasLootItem = true;
                    ctx.LootItemType = loot.GetType().Name;
                }
            }
            catch { }
        });
#endif
    }

    internal static bool ShowFullPrefix(InventoryScreen __instance, IHealthController healthController, InventoryController controller, QuestController questController, AchievementsController achievementsController, PrestigeController prestigeController, CompoundItem lootItem, EInventoryTab tab, IEftSession session, ItemContext itemContext, bool showAsGridContent
#if TSB_PROFILING
        , out CallScope? __state
#endif
        )
    {
        bool fast = false;
        try
        {
            fast = ContainersPoolRuntime.TryFastShowScreen(__instance, healthController, controller, questController, achievementsController, prestigeController, lootItem, tab, session, itemContext, showAsGridContent);
            if (!fast)
            {
                ContainersPoolRuntime.NoteFirstOpenContext(itemContext);
                ContainersPoolRuntime.EndRaidClose();
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("show-full", ex); }

#if TSB_PROFILING
        __state = ProfilerRuntime.EnterCall("InventoryScreen.Show(full)", "inventory_open", ctx =>
        {
            if (lootItem != null)
            {
                ctx.HasLootItem = true;
                ctx.LootItemType = lootItem.GetType().Name;
            }
            try { ctx.Tab = tab.ToString(); } catch { }
            ctx.ShowAsGrid = showAsGridContent;
        });
#endif
        return !fast;
    }

    internal static bool ClosePrefix(InventoryScreen __instance
#if TSB_PROFILING
        , out CallScope? __state
#endif
        )
    {
        bool keep = false;
        try
        {
            ContainersPoolRuntime.BeginRaidClose();
            var itemsPanel = __instance != null ? __instance._itemsPanel : null;
            if (itemsPanel != null) ContainersPoolRuntime.DetachBeforeClose(itemsPanel._containers, "inventory-close");
            keep = ContainersPoolRuntime.TryKeepScreenOnClose(__instance);
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("close-prefix", ex); }

#if TSB_PROFILING
        __state = ProfilerRuntime.EnterCall("InventoryScreen.Close", "inventory_close", null);
#endif
        return !keep;
    }

    internal static void CloseActionPrefix(InventoryScreen.InventoryScreenController __instance
#if TSB_PROFILING
        , out CallScope? __state
#endif
        )
    {
        try
        {
            ContainersPoolRuntime.BeginRaidClose();
            var screen = __instance != null ? __instance.Screen : null;
            var itemsPanel = screen != null ? screen._itemsPanel : null;
            if (itemsPanel != null) ContainersPoolRuntime.DetachBeforeClose(itemsPanel._containers, "close-action");
            ContainersPoolRuntime.NoteCloseAction(__instance);
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("close-action-prefix", ex); }

#if TSB_PROFILING
        __state = ProfilerRuntime.EnterCall("InventoryScreenController.CloseAction", "inventory_close", null);
#endif
    }

    internal static void ItemsPanelShowPrefix(ItemsPanel __instance, CompoundItem lootItem, bool inRaid,
        ItemContext sourceContext, InventoryController inventoryController, ItemsPanel.EItemsTab currentTab,
        SortingTable sortingTable, SimpleStashPanel.EStashSearchAvailability searchAvailability
#if TSB_PROFILING
        , out CallScope? __state
#endif
        )
    {
        try
        {
            ContainersPoolRuntime.EndRaidClose();
            ContainersPoolRuntime.NoteItemsPanelState(__instance);
            ContainersPoolRuntime.NoteItemsPanelShow(__instance, lootItem, inRaid);
            ContainersPoolRuntime.OnItemsPanelOpenRequest(lootItem, inRaid);
            LootRadiusCompat.CapturePlainOpen(lootItem, inRaid, sourceContext, inventoryController, currentTab, sortingTable, searchAvailability);
            ContainersPoolRuntime.BeginItemsPanelShow(__instance);
            ContainersPoolRuntime.BeginItemsPanelShowScope();
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("items-show", ex); }

#if TSB_PROFILING
        __state = ProfilerRuntime.EnterCall("ItemsPanel.Show", "items_panel_open", ctx =>
        {
            if (lootItem != null)
            {
                ctx.HasLootItem = true;
                ctx.LootItemType = lootItem.GetType().Name;
            }
            ctx.InRaid = inRaid;
        });
#endif
    }

    internal static void ItemsPanelShowPostfix(ItemsPanel __instance)
    {
        try
        {
            ContainersPoolRuntime.EndItemsPanelShowScope();
            ContainersPoolRuntime.EndItemsPanelShow();
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("items-show-post", ex); }
    }

    internal static void UpdateEquipmentPrefix(ItemsPanel __instance
#if TSB_PROFILING
        , out CallScope? __state
#endif
        )
    {
        try
        {
            ContainersPoolRuntime.NoteItemsPanelState(__instance);
            if (__instance != null) ContainersPoolRuntime.DetachBeforeClose(__instance._containers, "update-equipment");
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("update-equipment-prefix", ex); }

#if TSB_PROFILING
        __state = ProfilerRuntime.EnterCall("ItemsPanel.UpdateEquipment", "update_equipment", null);
#endif
    }

    /// <summary>
    /// Scoped override for GameObject.get_activeSelf: only returns false for the tracked ItemsPanel root
    /// during the synchronous guard check of ItemsPanel.Show (flag set in ItemsPanelShowPrefix, cleared in
    /// ItemsPanelShowPostfix / Tick safety). Everything else runs the original getter.
    /// </summary>
    internal static bool GetActiveSelfPrefix(GameObject __instance, ref bool __result)
    {
        try
        {
            if (ContainersPoolRuntime.ShouldFakeInactiveActiveSelf(__instance))
            {
                __result = false;
                return false;
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("get-active-self", ex); }
        return true;
    }

    internal static bool ContainersInstantiatePrefix(ContainersPanel __instance, EquipmentSlot slotName, ref SlotView __result)
    {
        try
        {
            if (ContainersPoolRuntime.TryReuse(__instance, slotName, out var cached))
            {
                __result = cached;
                return false;
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("containers-instantiate", ex); }
        return true;
    }

    internal static void ContainersInstantiatePostfix(ContainersPanel __instance, EquipmentSlot slotName, SlotView __result)
    {
        try { ContainersPoolRuntime.StoreNew(__instance, slotName, __result); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("containers-instantiate-post", ex); }
    }

    internal static bool ContainersShowPrefix(ContainersPanel __instance, ItemContext parentContext, InventoryEquipment equipment, InventoryController inventoryController, SkillManager skills, InsuranceCompany insurance, bool inRaid, out bool __state)
    {
        __state = false;
        KeycardPouchCompat.ResetForContainersShow();
        try
        {
            if (inRaid && ContainersPoolRuntime.TrySkipPlayerContainersShow(__instance, parentContext, equipment, inventoryController, skills, insurance))
            {
                __state = true; // skipped by TSB's own keep-alive prefix
                KeycardPouchCompat.NoteContainersShowSkipped();
                return false;
            }
            if (inRaid) ContainersPoolRuntime.OnContainersShowEnter();
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("containers-show", ex); }
        return true;
    }

    internal static void ContainersShowPostfix(ContainersPanel __instance, bool __runOriginal, bool __state)
    {
        try { ContainersPoolRuntime.ExitContainersShowDefer(); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("containers-show-defer", ex); }
        // Foreign prefix skipped the original Show: exit our defer scope above, but don't run the
        // pockets layout fix on views that were never shown. TSB's own skip (__state) keeps prior behavior.
        if (!__runOriginal && !__state) return;
        try { ContainersPoolRuntime.FixPocketsAfterShow(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("containers-show-postfix", ex); }
    }

    internal static bool ContainersClosePrefix(ContainersPanel __instance)
    {
        KeycardPouchCompat.ResetForContainersClose();
        try
        {
            if (ContainersPoolRuntime.TryKeepPlayerContainersOnClose(__instance))
            {
                KeycardPouchCompat.NoteContainersCloseSkipped();
                return false;
            }
            ContainersPoolRuntime.ReclaimNonPlayerContainers(__instance, "panel-close");
            if (ContainersPoolRuntime.TryKeepCorpseContainersActive(__instance))
            {
                KeycardPouchCompat.NoteContainersCloseSkipped();
                return false;
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("containers-close", ex); }
        return true;
    }

    internal static bool EquipmentTabShowPrefix(EquipmentTab __instance, ItemContext equipmentContext, InventoryEquipment equipment, InventoryController inventoryController, SkillManager skills, InsuranceCompany insurance, bool inRaid, out bool __state)
    {
        __state = false;
        try
        {
            if (inRaid && ContainersPoolRuntime.TrySkipPlayerEquipmentShow(__instance, equipmentContext, equipment, inventoryController, skills, insurance))
            {
                __state = true; // skipped by TSB's own keep-alive prefix
                return false;
            }
            if (inRaid) ContainersPoolRuntime.OnEquipmentShowEnter();
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("equipment-show", ex); }
        return true;
    }

    internal static void EquipmentTabShowPostfix(EquipmentTab __instance, bool __runOriginal, bool __state)
    {
        try { ContainersPoolRuntime.ExitEquipmentShowDefer(); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("equipment-show-defer", ex); }
        if (!__runOriginal && !__state) return; // foreign prefix skipped Show
        try { ContainersPoolRuntime.OnEquipmentShowFinished(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("equipment-show-postfix", ex); }
    }

    internal static bool EquipmentTabHidePrefix(EquipmentTab __instance)
    {
        try { return !ContainersPoolRuntime.TrySkipPlayerEquipmentHide(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("equipment-hide", ex); return true; }
    }

    internal static bool QuestWarningShowPrefix(MainQuestUnreadWarning __instance)
    {
        try { return !ContainersPoolRuntime.TrySkipPrebuiltQuestWarningShow(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("quest-warning-show", ex); return true; }
    }

    internal static bool QuestWarningClosePrefix(MainQuestUnreadWarning __instance)
    {
        try { return !ContainersPoolRuntime.TryKeepPrebuiltQuestWarningOnClose(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("quest-warning-close", ex); return true; }
    }


    internal static bool UiElementClosePrefix(UIElement __instance)
    {
        try
        {
            if (ContainersPoolRuntime.TrySkipTrackedItemsPanelClose(__instance)) return false;
            if (ContainersPoolRuntime.TryFakeCloseItemsPanel(__instance)) return false;
            if (ContainersPoolRuntime.TrySkipPlayerHealthParamsClose(__instance)) return false;
            if (ContainersPoolRuntime.TrySkipPlayerHealthPanelClose(__instance)) return false;
            return !ContainersPoolRuntime.TrySkipPlayerEquipmentClose(__instance);
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("uielement-close", ex); return true; }
    }

    internal static bool UiScreenHideGameObjectPrefix(UIScreen __instance)
    {
        try
        {
            if (__instance != null && ContainersPoolRuntime.TrySuppressTrackedScreenHide(__instance.Pointer)) return false;
            if (__instance != null && ContainersPoolRuntime.TryKeepInventoryScreenOnHide(__instance)) return false;
            if (HudKeepAliveRuntime.TryKeepOnHide(__instance)) return false;
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("uiscreen-hide", ex); }
        return true;
    }

    internal static bool UiScreenShowGameObjectPrefix(UIScreen __instance)
    {
        try
        {
            if (__instance != null && ContainersPoolRuntime.TryKeepInventoryScreenOnShow(__instance)) return false;
            if (HudKeepAliveRuntime.TryKeepOnShow(__instance)) return false;
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("uiscreen-show", ex); }
        return true;
    }

    internal static bool ComplexStashShowPrefix(ComplexStashPanel __instance, InventoryController inventoryController, ItemContext equipmentContext, InventoryEquipment equipment, SkillManager skills, InsuranceCompany insurance, ItemUiContext itemUiContext, out bool __state)
    {
        __state = false;
        try
        {
            ContainersPoolRuntime.OnComplexStashShowEnter(__instance);
            if (ContainersPoolRuntime.TryFastComplexStashShow(__instance, inventoryController, equipmentContext, equipment, skills, insurance, itemUiContext))
            {
                __state = true; // skipped by TSB's own keep-alive prefix
                return false;
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("complex-show", ex); return true; }
        return true;
    }

    internal static void ComplexStashShowPostfix(ComplexStashPanel __instance, bool __runOriginal, bool __state)
    {
        if (!__runOriginal && !__state) return; // foreign prefix skipped Show
        try { ContainersPoolRuntime.OnComplexStashShowFinished(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.ComplexShowPost, ex); }
    }

    internal static bool ComplexStashClosePrefix(ComplexStashPanel __instance)
    {
        try { return !ContainersPoolRuntime.TryKeepComplexStashOnClose(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("complex-close", ex); return true; }
    }

    internal static bool ComplexStashUnconfigurePrefix(ComplexStashPanel __instance)
    {
        try { return !ContainersPoolRuntime.TrySkipComplexUnConfigure(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("complex-unconfigure", ex); return true; }
    }

    internal static bool CreateGridsPrefix(Item item, ContainedGridsView containedGridsTemplate, ref ContainedGridsView __result, out string? __state)
    {
        __state = null;
        try { return !ContainersPoolRuntime.TryTakePooledGridForCreateGrids(item, containedGridsTemplate, ref __result, out __state); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("create-grids", ex); return true; }
    }

    internal static void CreateGridsPostfix(ContainedGridsView __result, string? __state)
    {
        try { ContainersPoolRuntime.RememberCreatedGrids(__result, __state); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("create-grids-post", ex); }
    }

    internal static bool SearchableGridsCleanupPrefix(SearchableItemView.__c__DisplayClass12_0 __instance)
    {
        try { return !ContainersPoolRuntime.TryRecycleGridsForCleanup(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("grid-cleanup", ex); return true; }
    }

    internal static bool GeneratedGridViewCreatePrefix(GeneratedGridsView __instance, ref GridView __result)
    {
        try { return !ContainersPoolRuntime.TryTakePooledGridView(__instance, ref __result); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("gv-pool-create", ex); return true; }
    }

    internal static void GeneratedGridViewCreatePostfix(GeneratedGridsView __instance, GridView __result)
    {
        try { ContainersPoolRuntime.RememberGridViewTemplate(__instance, __result); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("gv-pool-remember", ex); }
    }

    internal static void GridViewShowPrefix(GridView __instance, Grid grid, bool magnify)
    {
        try { ContainersPoolRuntime.OnGridViewShowEnter(__instance, grid, magnify); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("gv-show-prefix", ex); }
    }

    internal static void GridViewShowPostfix(GridView __instance)
    {
        try { ContainersPoolRuntime.OnGridViewShowExit(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("gv-show-postfix", ex); }
    }

    /// <summary>
    /// Finalizer on GridView.PrepareItems: recovers from EFT's rare "Collection was modified" abort
    /// during searchable-container search completion by suppressing the exception and queueing the
    /// missing item views (see ContainersPoolRuntime.TryRepairPrepareItemsAfterException).
    /// </summary>
    internal static Exception? PrepareItemsFinalizer(GridView __instance, Exception? __exception)
    {
        try
        {
            if (__exception != null && ContainersPoolRuntime.TryRepairPrepareItemsAfterException(__instance, __exception))
                return null;
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("prepare-items-finalizer", ex); }
        return __exception;
    }

    internal static bool GridCreateItemViewPrefix(GridView __instance, Item item, LocationInGrid location, ItemUiContext itemUiContext, IItemOwner itemOwner, ref ItemView __result)
    {
        try
        {
            if (ContainersPoolRuntime.TryDeferGridItemView(__instance, item, itemUiContext, itemOwner))
            {
                __result = null!;
                return false;
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("gv-create-prefix", ex); }
        return true;
    }

    internal static void GridViewClosePrefix(GridView __instance)
    {
        try { ContainersPoolRuntime.CancelDeferredItemViewsForGrid(__instance != null ? __instance.Pointer : IntPtr.Zero); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("gv-close-prefix", ex); }
    }

    internal static bool SlotCreateItemViewPrefix(SlotView __instance, Item item, IItemOwner? itemOwner)
    {
        try { return !ContainersPoolRuntime.TryDeferSlotItemView(__instance, item, itemOwner); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("slot-create-prefix", ex); return true; }
    }

    internal static void SlotViewClosePrefix(SlotView __instance)
    {
        try { ContainersPoolRuntime.CancelDeferredSlotIconsForSlot(__instance != null ? __instance.Pointer : IntPtr.Zero); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("slot-close-prefix", ex); }
    }

    internal static bool SimpleStashShowPrefix(SimpleStashPanel __instance, CompoundItem item, out bool __state)
    {
        __state = false;
        try
        {
            if (ContainersPoolRuntime.TrySkipSimpleStashShow(__instance, item))
            {
                __state = true; // skipped by TSB's own keep-alive prefix
                return false;
            }
            ContainersPoolRuntime.OnSimpleStashShowEnter();
            return true;
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("simple-show", ex); return true; }
    }

    internal static void SimpleStashShowPostfix(SimpleStashPanel __instance, CompoundItem item, bool __runOriginal, bool __state)
    {
        try { ContainersPoolRuntime.ExitSimpleStashShowDefer(); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("simple-show-defer", ex); }
        if (!__runOriginal && !__state) return; // foreign prefix skipped Show
        try { ContainersPoolRuntime.OnSimpleStashShowFinished(__instance, item); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.SimpleShowPost, ex); }
    }

    internal static bool SimpleStashClosePrefix(SimpleStashPanel __instance)
    {
        try { return !ContainersPoolRuntime.TryKeepSimpleStashOnClose(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("simple-close", ex); return true; }
    }

    internal static void TabGroupSelectionHandlerPrefix(TabGroup __instance, Tab tab, bool isSelected)
    {
        try { ContainersPoolRuntime.OnTabGroupSelectionChanged(__instance, tab, isSelected); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.TabSelection, ex); }
    }

    internal static void TrySwitchTabPrefix(InventoryScreen __instance, EInventoryTab tab)
    {
        try { ContainersPoolRuntime.OnTrySwitchTab(__instance, tab); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.TrySwitchTab, ex); }
    }

    internal static bool UiInputNodeClosePrefix(UIInputNode __instance)
    {
        try { return !ContainersPoolRuntime.TrySkipQuickAccessInputClose(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("uiinput-close", ex); return true; }
    }

    internal static bool QuickAccessShowPrefix(InventoryScreenQuickAccessPanel __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (ContainersPoolRuntime.TrySkipQuickAccessShow(__instance))
            {
                __state = true; // skipped by TSB's own keep-alive prefix
                return false;
            }
            return true;
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("quick-show", ex); return true; }
    }

    internal static void QuickAccessShowPostfix(InventoryScreenQuickAccessPanel __instance, bool __runOriginal, bool __state)
    {
        if (!__runOriginal && !__state) return; // foreign prefix skipped Show
        try { ContainersPoolRuntime.OnQuickAccessShowFinished(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.QuickShowPost, ex); }
    }

    internal static bool QuickAccessHidePrefix(InventoryScreenQuickAccessPanel __instance)
    {
        try { return !ContainersPoolRuntime.TrySkipQuickAccessHide(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("quick-hide", ex); return true; }
    }

    internal static bool QuickAccessAnimatedHidePrefix(InventoryScreenQuickAccessPanel __instance)
    {
        try { return !ContainersPoolRuntime.TrySkipQuickAccessAnimatedHide(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.QuickAnimHide, ex); return true; }
    }

    internal static bool HealthParametersShowPrefix(HealthParametersPanel __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (ContainersPoolRuntime.TrySkipPlayerHealthParamsShow(__instance))
            {
                __state = true; // skipped by TSB's own keep-alive prefix
                return false;
            }
            return true;
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("healthparams-show", ex); return true; }
    }

    internal static void HealthParametersShowPostfix(HealthParametersPanel __instance, bool __runOriginal, bool __state)
    {
        if (!__runOriginal && !__state) return; // foreign prefix skipped Show
        try { ContainersPoolRuntime.OnHealthParamsShowFinished(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.HealthParamsShowPost, ex); }
    }

    internal static bool HealthPanelShowPrefix(InventoryScreenHealthPanel __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (ContainersPoolRuntime.TrySkipPlayerHealthPanelShow(__instance))
            {
                __state = true; // skipped by TSB's own keep-alive prefix
                return false;
            }
            return true;
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("healthpanel-show", ex); return true; }
    }

    internal static void HealthPanelShowPostfix(InventoryScreenHealthPanel __instance, bool __runOriginal, bool __state)
    {
        if (!__runOriginal && !__state) return; // foreign prefix skipped Show
        try { ContainersPoolRuntime.OnHealthPanelShowFinished(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.HealthPanelShowPost, ex); }
    }

#if TSB_PROFILING || TSB_DIAG
    internal static void HideoutShootingRangeStatusPostfix(bool status)
    {
        try { HudKeepAliveRuntime.LogState($"HideoutBattleUIScreenController.OnShootingRangeStatus({status})"); }
        catch (Exception ex) { ContainersPoolRuntime.LogError("diag-shootingrange", ex); }
    }
#endif

    internal static void WorldStartedPostfix(GameWorld __instance, bool __runOriginal)
    {
        try
        {
            if (!__runOriginal)
            {
                // A foreign prefix skipped GameWorld.OnGameStarted: do not arm world tracking/prewarm for
                // a world start that never ran. TSB stays in its previous (folded/vanilla) state.
                ContainersPoolRuntime.LogNote("world", "world start skipped by foreign prefix (__runOriginal=false) -> TSB stays folded");
                return;
            }
#if TSB_PROFILING
            ProfilerRuntime.OnWorldStarted();
#endif
            ContainersPoolRuntime.OnWorldStarted(__instance);
            HudKeepAliveRuntime.OnWorldStarted(__instance);
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("world-started", ex); }
    }

#if TSB_PROFILING
    internal static void Finalizer(CallScope? __state, Exception? __exception)
    {
        ProfilerRuntime.ExitCall(__state, __exception);
    }
#endif
}
