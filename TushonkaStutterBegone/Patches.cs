using EFT;
using EFT.Achievements;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Insurance;
using EFT.UI.Screens;

namespace TushonkaStutterBegone;

internal static class Patches
{
    internal static void ShowControllerPrefix(InventoryScreen __instance, InventoryScreen.InventoryScreenController controller, out CallScope? __state)
    {
        try
        {
            ContainersPoolRuntime.EndRaidClose();
            ContainersPoolRuntime.NoteRaidController(controller);
            ContainersPoolRuntime.NoteRaidScreen(__instance, controller);
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("show-controller", ex); }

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
    }

    internal static bool ShowFullPrefix(InventoryScreen __instance, IHealthController healthController, InventoryController controller, QuestController questController, AchievementsController achievementsController, PrestigeController prestigeController, CompoundItem lootItem, EInventoryTab tab, IEftSession session, ItemContext itemContext, bool showAsGridContent, out CallScope? __state)
    {
        bool fast = false;
        try
        {
            fast = ContainersPoolRuntime.TryFastShowScreen(__instance, healthController, controller, questController, achievementsController, prestigeController, lootItem, tab, session, itemContext, showAsGridContent);
            if (!fast) ContainersPoolRuntime.EndRaidClose();
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("show-full", ex); }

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
        return !fast;
    }

    internal static bool ClosePrefix(InventoryScreen __instance, out CallScope? __state)
    {
        bool keep = false;
        try
        {
            ContainersPoolRuntime.BeginRaidClose();
            var itemsPanel = __instance != null ? __instance._itemsPanel : null;
            if (itemsPanel != null) ContainersPoolRuntime.DetachBeforeClose(itemsPanel._containers, "inventory-close");
            keep = ContainersPoolRuntime.TryKeepScreenOnClose(__instance);
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("close-prefix", ex); }

        __state = ProfilerRuntime.EnterCall("InventoryScreen.Close", "inventory_close", null);
        return !keep;
    }

    internal static void CloseActionPrefix(InventoryScreen.InventoryScreenController __instance, out CallScope? __state)
    {
        try
        {
            ContainersPoolRuntime.BeginRaidClose();
            var screen = __instance != null ? __instance.Screen : null;
            var itemsPanel = screen != null ? screen._itemsPanel : null;
            if (itemsPanel != null) ContainersPoolRuntime.DetachBeforeClose(itemsPanel._containers, "close-action");
            ContainersPoolRuntime.NoteCloseAction(__instance);
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("close-action-prefix", ex); }

        __state = ProfilerRuntime.EnterCall("InventoryScreenController.CloseAction", "inventory_close", null);
    }

    internal static void ItemsPanelShowPrefix(ItemsPanel __instance, CompoundItem lootItem, bool inRaid, out CallScope? __state)
    {
        try
        {
            ContainersPoolRuntime.EndRaidClose();
            ContainersPoolRuntime.NoteItemsPanelState(__instance);
            ContainersPoolRuntime.NoteItemsPanelShow(__instance, lootItem, inRaid);
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("items-show", ex); }

        __state = ProfilerRuntime.EnterCall("ItemsPanel.Show", "items_panel_open", ctx =>
        {
            if (lootItem != null)
            {
                ctx.HasLootItem = true;
                ctx.LootItemType = lootItem.GetType().Name;
            }
            ctx.InRaid = inRaid;
        });
    }

    internal static void UpdateEquipmentPrefix(ItemsPanel __instance, out CallScope? __state)
    {
        try
        {
            ContainersPoolRuntime.NoteItemsPanelState(__instance);
            if (__instance != null) ContainersPoolRuntime.DetachBeforeClose(__instance._containers, "update-equipment");
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("update-equipment-prefix", ex); }

        __state = ProfilerRuntime.EnterCall("ItemsPanel.UpdateEquipment", "update_equipment", null);
    }

    internal static bool ContainersInstantiatePrefix(ContainersPanel __instance, EquipmentSlot slotName, ref SlotView __result)
    {
        if (ContainersPoolRuntime.TryReuse(__instance, slotName, out var cached))
        {
            __result = cached;
            return false;
        }
        return true;
    }

    internal static void ContainersInstantiatePostfix(ContainersPanel __instance, EquipmentSlot slotName, SlotView __result)
    {
        ContainersPoolRuntime.StoreNew(__instance, slotName, __result);
    }

    internal static bool ContainersShowPrefix(ContainersPanel __instance, ItemContext parentContext, InventoryEquipment equipment, InventoryController inventoryController, SkillManager skills, InsuranceCompany insurance, bool inRaid)
    {
        try
        {
            if (inRaid && ContainersPoolRuntime.TrySkipPlayerContainersShow(__instance, parentContext, equipment, inventoryController, skills, insurance))
                return false;
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("containers-show", ex); }
        return true;
    }

    internal static void ContainersShowPostfix(ContainersPanel __instance)
    {
        try { ContainersPoolRuntime.FixPocketsAfterShow(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("containers-show-postfix", ex); }
    }

    internal static bool ContainersClosePrefix(ContainersPanel __instance)
    {
        try
        {
            if (ContainersPoolRuntime.TryKeepPlayerContainersOnClose(__instance)) return false;
            ContainersPoolRuntime.ReclaimNonPlayerContainers(__instance, "panel-close");
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("containers-close", ex); }
        return true;
    }

    internal static bool EquipmentTabShowPrefix(EquipmentTab __instance, ItemContext equipmentContext, InventoryEquipment equipment, InventoryController inventoryController, SkillManager skills, InsuranceCompany insurance, bool inRaid)
    {
        try
        {
            if (inRaid && ContainersPoolRuntime.TrySkipPlayerEquipmentShow(__instance, equipmentContext, equipment, inventoryController, skills, insurance))
                return false;
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("equipment-show", ex); }
        return true;
    }

    internal static void EquipmentTabShowPostfix(EquipmentTab __instance)
    {
        ContainersPoolRuntime.OnEquipmentShowFinished(__instance);
    }

    internal static bool EquipmentTabHidePrefix(EquipmentTab __instance)
    {
        try { return !ContainersPoolRuntime.TrySkipPlayerEquipmentHide(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("equipment-hide", ex); return true; }
    }

    internal static bool UiElementClosePrefix(UIElement __instance)
    {
        try
        {
            if (ContainersPoolRuntime.TrySkipTrackedItemsPanelClose(__instance)) return false;
            return !ContainersPoolRuntime.TrySkipPlayerEquipmentClose(__instance);
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("uielement-close", ex); return true; }
    }

    internal static bool UiScreenHideGameObjectPrefix(UIScreen __instance)
    {
        try
        {
            if (__instance != null && ContainersPoolRuntime.TrySuppressTrackedScreenHide(__instance.Pointer)) return false;
            if (__instance != null && ContainersPoolRuntime.TryKeepInventoryScreenOnHide(__instance)) return false;
            if (HudKeepAliveRuntime.TryKeepOnHide(__instance)) return false;
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("uiscreen-hide", ex); }
        return true;
    }

    internal static bool UiScreenShowGameObjectPrefix(UIScreen __instance)
    {
        try
        {
            if (__instance != null && ContainersPoolRuntime.TryKeepInventoryScreenOnShow(__instance)) return false;
            if (HudKeepAliveRuntime.TryKeepOnShow(__instance)) return false;
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("uiscreen-show", ex); }
        return true;
    }

    internal static bool ComplexStashShowPrefix(ComplexStashPanel __instance, InventoryController inventoryController, ItemContext equipmentContext, InventoryEquipment equipment, SkillManager skills, InsuranceCompany insurance, ItemUiContext itemUiContext)
    {
        try { return !ContainersPoolRuntime.TryFastComplexStashShow(__instance, inventoryController, equipmentContext, equipment, skills, insurance, itemUiContext); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("complex-show", ex); return true; }
    }

    internal static void ComplexStashShowPostfix(ComplexStashPanel __instance)
    {
        try { ContainersPoolRuntime.OnComplexStashShowFinished(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("complex-show-post", ex); }
    }

    internal static bool ComplexStashClosePrefix(ComplexStashPanel __instance)
    {
        try { return !ContainersPoolRuntime.TryKeepComplexStashOnClose(__instance); }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("complex-close", ex); return true; }
    }

    internal static void WorldStartedPostfix(GameWorld __instance)
    {
        ProfilerRuntime.OnWorldStarted();
        ContainersPoolRuntime.OnWorldStarted();
        HudKeepAliveRuntime.OnWorldStarted(__instance);
    }

    internal static void Finalizer(CallScope? __state, Exception? __exception)
    {
        ProfilerRuntime.ExitCall(__state, __exception);
    }
}
