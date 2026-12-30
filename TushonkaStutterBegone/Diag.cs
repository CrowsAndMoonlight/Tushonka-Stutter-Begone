using System.Diagnostics;
using System.Reflection;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Development-only diagnostics (compiled only with -p:Profiling=true; excluded from release builds).
/// </summary>
internal static class Diag
{
    private static readonly Dictionary<string, double> MinMs = new();

    internal static void Register(Harmony harmony, Dictionary<string, string> statuses)
    {
        Timed(harmony, statuses, "ComplexStashPanel.Show", M(typeof(ComplexStashPanel), "Show", 6), nameof(PostComplexShow));
        Timed(harmony, statuses, "ComplexStashPanel.Close", M(typeof(ComplexStashPanel), "Close", 0), nameof(PostComplexClose));
        Timed(harmony, statuses, "SimpleStashPanel.Show", M(typeof(SimpleStashPanel), "Show", -1), nameof(PostSimpleShow));
        Timed(harmony, statuses, "SimpleStashPanel.Close", M(typeof(SimpleStashPanel), "Close", 0), nameof(PostSimpleClose));
        Timed(harmony, statuses, "EquipmentTab.Show", M(typeof(EquipmentTab), "Show", -1), nameof(PostEquipShow));
        Timed(harmony, statuses, "EquipmentTab.Hide", M(typeof(EquipmentTab), "Hide", 0), nameof(PostEquipHide));
        Timed(harmony, statuses, "ContainersPanel.Show", M(typeof(ContainersPanel), "Show", 6), nameof(PostContainersShow));
        Timed(harmony, statuses, "ContainersPanel.Close", M(typeof(ContainersPanel), "Close", 0), nameof(PostContainersClose));

        // Inner content pipeline (corpse containers / EquipmentTab / loot grid).
        Timed(harmony, statuses, "SearchableSlotView.Show", M(typeof(SearchableSlotView), "Show", 7), nameof(PostSearchableSlotShow), 0.2);
        Timed(harmony, statuses, "SearchableSlotView.ShowContent", M(typeof(SearchableSlotView), "ShowContent", 1), nameof(PostSearchableSlotContent), 0.2);
        Timed(harmony, statuses, "SearchableItemView.Show", M(typeof(SearchableItemView), "Show", 5), nameof(PostSearchableItemShow), 0.2);
        Timed(harmony, statuses, "SearchableItemView.ShowContents", M(typeof(SearchableItemView), "ShowContents", 0), nameof(PostSearchableShowContents), 0.2);
        Timed(harmony, statuses, "SearchableItemView.ShowGrids", M(typeof(SearchableItemView), "ShowGrids", 0), nameof(PostSearchableShowGrids), 0.2);
        Timed(harmony, statuses, "SearchableItemView.HideContents", M(typeof(SearchableItemView), "HideContents", 0), nameof(PostSearchableHideContents), 0.2);
        Timed(harmony, statuses, "SearchableItemView.Close", M(typeof(SearchableItemView), "Close", 0), nameof(PostSearchableClose), 0.2);
        Timed(harmony, statuses, "ContainedGridsView.CreateGrids", M(typeof(ContainedGridsView), "CreateGrids", 2), nameof(PostCreateGrids), 0.2);
        Timed(harmony, statuses, "ContainedGridsView.Show(6)", M(typeof(ContainedGridsView), "Show", 6), nameof(PostContainedGridsShow), 0.2);
        Timed(harmony, statuses, "ContainedGridsView.Show(8)", M(typeof(ContainedGridsView), "Show", 8), nameof(PostContainedGridsShow8), 0.2);
        Timed(harmony, statuses, "TemplatedGridsView.Show", M(typeof(TemplatedGridsView), "Show", 6), nameof(PostTemplatedGridsShow), 0.2);
        Timed(harmony, statuses, "GeneratedGridsView.Show", M(typeof(GeneratedGridsView), "Show", 6), nameof(PostGeneratedGridsShow), 0.2);
        Timed(harmony, statuses, "GridView.Show", M(typeof(GridView), "Show", 6), nameof(PostGridViewShow), 0.2);
        Timed(harmony, statuses, "GridView.PrepareItems", M(typeof(GridView), "PrepareItems", 0), nameof(PostGridPrepareItems), 0.15);
        Timed(harmony, statuses, "GridView.CreateItemView", M(typeof(GridView), "CreateItemView", 4), nameof(PostGridCreateItemView), 0.15);
        Timed(harmony, statuses, "GridView.Close", M(typeof(GridView), "Close", 0), nameof(PostGridClose), 0.2);
        Timed(harmony, statuses, "ItemView.Kill", M(typeof(ItemView), "Kill", 0), nameof(PostItemViewKill), 0.12);

        // Per-item view construction breakdown (heavy corpse opens).
        Timed(harmony, statuses, "GridItemView.NewGridItemView", M(typeof(GridItemView), "NewGridItemView", -1), nameof(PostGridItemViewNew), 0.15);
        Timed(harmony, statuses, "ItemView.Init", M(typeof(ItemView), "Init", 0), nameof(PostItemViewInit), 0.10);
        Timed(harmony, statuses, "ItemView.NewItemView", M(typeof(ItemView), "NewItemView", -1), nameof(PostItemViewNewItemView), 0.10);
        Timed(harmony, statuses, "ItemViewFactory.LoadItemIcon", M(typeof(ItemViewFactory), "LoadItemIcon", 3), nameof(PostLoadItemIcon), 0.10);
        Timed(harmony, statuses, "GridView.SetItemViewPosition", M(typeof(GridView), "SetItemViewPosition", 2), nameof(PostSetItemViewPosition), 0.10);
        Timed(harmony, statuses, "ItemUiContext.CreateSlotItemView", M(typeof(ItemUiContext), "CreateSlotItemView", 5), nameof(PostCreateSlotItemView), 0.15);
        Timed(harmony, statuses, "ItemView.RefreshIcon", M(typeof(ItemView), "RefreshIcon", 0), nameof(PostRefreshIcon), 0.08);
        Timed(harmony, statuses, "GridItemView.UpdateStaticInfo", M(typeof(GridItemView), "UpdateStaticInfo", 0), nameof(PostGridUpdateStaticInfo), 0.08);
        Timed(harmony, statuses, "GridItemView.UpdateInfo", M(typeof(GridItemView), "UpdateInfo", 0), nameof(PostGridUpdateInfo), 0.08);
        Timed(harmony, statuses, "ItemView.RegisterItemView", M(typeof(ItemView), "RegisterItemView", 0), nameof(PostRegisterItemView), 0.08);

        // Canvas rebuild breakdown (PlayerUpdateCanvases).
        Timed(harmony, statuses, "TextMeshProUGUI.Rebuild", M(typeof(TMPro.TextMeshProUGUI), "Rebuild", 1), nameof(PostTmpRebuild), 0.10);
        Timed(harmony, statuses, "TextMeshProUGUI.GenerateTextMesh", M(typeof(TMPro.TextMeshProUGUI), "GenerateTextMesh", 0), nameof(PostTmpGenerate), 0.10);
        Timed(harmony, statuses, "LayoutRebuilder.Rebuild", M(typeof(UnityEngine.UI.LayoutRebuilder), "Rebuild", 1), nameof(PostLayoutRebuild), 0.15);
        Timed(harmony, statuses, "SearchableView.Show", M(typeof(SearchableView), "Show", 2), nameof(PostSearchableViewShow), 0.2);
        Timed(harmony, statuses, "SearchableSlotView.CreateSlots", M(typeof(SearchableSlotView), "CreateSlots", 1), nameof(PostCreateSlots), 0.2);
        Timed(harmony, statuses, "SlotView.Show", M(typeof(SlotView), "Show", 7), nameof(PostSlotViewShow), 0.2);
        Timed(harmony, statuses, "SlotView.Close", M(typeof(SlotView), "Close", 0), nameof(PostSlotViewClose), 0.2);
        Timed(harmony, statuses, "SlotView.CreateItemViewKernel", M(typeof(SlotView), "CreateItemViewKernel", 2), nameof(PostSlotKernel), 0.15);
        Timed(harmony, statuses, "SlotView.CreateItemView", M(typeof(SlotView), "CreateItemView", 2), nameof(PostSlotCreateItemView), 0.15);
        Timed(harmony, statuses, "SlotView.SetSlotGraphics", M(typeof(SlotView), "SetSlotGraphics", 2), nameof(PostSlotGraphics), 0.10);
        Timed(harmony, statuses, "SlotViewHeader.Show", M(typeof(SlotViewHeader), "Show", 2), nameof(PostSlotHeaderShow), 0.10);

        // Canvas rebuild pass (PlayerUpdateCanvases / Canvas.ForceUpdateCanvases entry).
        Timed(harmony, statuses, "CanvasUpdateRegistry.PerformUpdate", M(typeof(UnityEngine.UI.CanvasUpdateRegistry), "PerformUpdate", 0), nameof(PostCanvasUpdate), 1.2);

        // Other per-frame / tab-switch suspects (dev diagnostics only; never auto-patched by the fix).
        Timed(harmony, statuses, "JobScheduler.LateUpdate", M(typeof(Diz.Jobs.JobScheduler), "LateUpdate", 0), nameof(PostJobSchedulerLate), 0.8);
        Timed(harmony, statuses, "RenderStack.LateUpdate", M(typeof(RenderStackStructure.Core.RenderStack), "LateUpdate", 0), nameof(PostRenderStackLate), 0.8);
        Timed(harmony, statuses, "RenderStackInstance.LateUpdate", M(typeof(RenderStackStructure.Core.RenderStackInstance), "LateUpdate", 0), nameof(PostRenderStackInstanceLate), 0.8);
        Timed(harmony, statuses, "RenderStackBehavior.LateUpdate", M(typeof(RenderStackStructure.Core.RenderStackBehavior), "LateUpdate", 0), nameof(PostRenderStackBehaviorLate), 0.8);
        Timed(harmony, statuses, "ScrollRect.LateUpdate", M(typeof(UnityEngine.UI.ScrollRect), "LateUpdate", 0), nameof(PostScrollRectLate), 0.6);
        Timed(harmony, statuses, "ObservedCorpse.LateUpdate", M(typeof(EFT.Interactive.ObservedCorpse), "LateUpdate", 0), nameof(PostObservedCorpseLate), 0.5);
        Timed(harmony, statuses, "QuickAccessPanel.Show(2)", M(typeof(InventoryScreenQuickAccessPanel), "Show", 2), nameof(PostQuickShow2), 0.25);
        Timed(harmony, statuses, "QuickAccessPanel.Show(4)", M(typeof(InventoryScreenQuickAccessPanel), "Show", 4), nameof(PostQuickShow4), 0.25);
        Timed(harmony, statuses, "QuickAccessPanel.Hide", M(typeof(InventoryScreenQuickAccessPanel), "Hide", 0), nameof(PostQuickHide), 0.25);
        Timed(harmony, statuses, "HealthParametersPanel.Show", M(typeof(EFT.UI.Health.HealthParametersPanel), "Show", 3), nameof(PostHealthParamsShow), 0.25);
        Timed(harmony, statuses, "InventoryScreenHealthPanel.Show", M(typeof(EFT.UI.Health.InventoryScreenHealthPanel), "Show", 4), nameof(PostHealthPanelShow), 0.25);
        Timed(harmony, statuses, "EquipmentBuildPanel.Show", M(typeof(EquipmentBuildPanel), "Show", 3), nameof(PostEquipBuildShow), 0.25);
        Timed(harmony, statuses, "ItemUiContext.CloseAllWindows", M(typeof(ItemUiContext), "CloseAllWindows", 0), nameof(PostCloseAllWindows), 0.25);

        // First inventory open Show(full) setup breakdown (dev diagnostics only).
        Timed(harmony, statuses, "InventoryScreen.InitTabs", M(typeof(InventoryScreen), "InitTabs", -1), nameof(PostInitTabs), 0.15);
        Timed(harmony, statuses, "InventoryScreen.ConfigureCustomizationTab", M(typeof(InventoryScreen), "ConfigureCustomizationTab", -1), nameof(PostConfigCustomTab), 0.15);
        Timed(harmony, statuses, "InventoryScreen.ConfigurePrestigeTab", M(typeof(InventoryScreen), "ConfigurePrestigeTab", -1), nameof(PostConfigPrestigeTab), 0.15);
        Timed(harmony, statuses, "InventoryScreen.ShowWithTab", M(typeof(InventoryScreen), "ShowWithTab", -1), nameof(PostShowWithTab), 0.15);
        Timed(harmony, statuses, "InventoryScreen.ShowTab", M(typeof(InventoryScreen), "ShowTab", -1), nameof(PostShowTab), 0.15);
        Timed(harmony, statuses, "InventoryScreen.TrySwitchTab", M(typeof(InventoryScreen), "TrySwitchTab", -1), nameof(PostTrySwitchTab), 0.15);
        Timed(harmony, statuses, "Tab.Deselect", M(typeof(Tab), "Deselect", -1), nameof(PostTabDeselect), 0.15);
        Timed(harmony, statuses, "TabGroup.SelectTabInternal", M(typeof(EFT.UI.TabGroup), "SelectTabInternal", -1), nameof(PostSelectTabInternal), 0.15);
        Timed(harmony, statuses, "MainQuestUnreadWarning.Show", M(typeof(EFT.UI.Quests.MainQuestUnreadWarning), "Show", -1), nameof(PostQuestWarningShow), 0.15);

        // PrepareItems reentrancy diagnostics (profiling only): catch grid mutations during the
        // item-view creation loop (searchable-container search completion).
        try
        {
            harmony.Patch(M(typeof(GridView), "PrepareItems", 0),
                prefix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(PreparePrefix))),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(PreparePostfix))),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(PrepareFinalizer))));
            PatchMutation(harmony, typeof(Grid), "PlaceItem", "Grid.PlaceItem", nameof(PreGridPlaceItem));
            PatchMutation(harmony, typeof(Grid), "RemoveItem", "Grid.RemoveItem", nameof(PreGridRemoveItem));
            PatchMutation(harmony, typeof(Grid), "RemoveAll", "Grid.RemoveAll", nameof(PreGridRemoveAll));
            PatchMutation(harmony, typeof(Grid), "AddInternal", "Grid.AddInternal", nameof(PreGridAddInternal));
            PatchMutation(harmony, typeof(Grid), "RemoveInternal", "Grid.RemoveInternal", nameof(PreGridRemoveInternal));
            PatchMutation(harmony, typeof(GridItemCollection), "Add", "GridItemCollection.Add", nameof(PreGicAdd));
            PatchMutation(harmony, typeof(GridItemCollection), "Remove", "GridItemCollection.Remove", nameof(PreGicRemove));
            var createItemView = M(typeof(GridView), "CreateItemView", 4);
            if (createItemView != null)
                harmony.Patch(createItemView, prefix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(PreGridCreateItemView))));
            statuses["diag prepare mutation guard"] = "ok";
        }
        catch (Exception ex) { statuses["diag prepare mutation guard"] = $"patch_failed: {ex.GetType().Name}: {ex.Message}"; }

        // Close-frame breakdown (dev diagnostics only).
        Timed(harmony, statuses, "PlayerInventoryController.SetNextProcessLocked", M(typeof(EFT.Player.PlayerInventoryController), "SetNextProcessLocked", -1), nameof(PostSetNextLocked), 0.12);
        Timed(harmony, statuses, "RaidBattleUIScreenController.ShowAction", M(typeof(EftBattleUIScreen.RaidBattleUIScreenController), "ShowAction", -1), nameof(PostRaidHudShowAction), 0.12);
        Timed(harmony, statuses, "RaidBattleUIScreenController.CloseAction", M(typeof(EftBattleUIScreen.RaidBattleUIScreenController), "CloseAction", -1), nameof(PostRaidHudCloseAction), 0.12);

        var setActive = typeof(GameObject).GetMethod("SetActive", new[] { typeof(bool) });
        if (setActive == null) statuses["diag GameObject.SetActive"] = "target_not_found";
        else
        {
            try
            {
                harmony.Patch(setActive,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(Pre))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(PostSetActive))));
                statuses["diag GameObject.SetActive"] = "ok";
            }
            catch (Exception ex) { statuses["diag GameObject.SetActive"] = $"patch_failed: {ex.GetType().Name}: {ex.Message}"; }
        }

        var getActive = typeof(GameObject).GetMethod("get_activeSelf", Type.EmptyTypes);
        if (getActive == null) statuses["diag get_activeSelf stats"] = "target_not_found";
        else
        {
            try
            {
                harmony.Patch(getActive,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(ActiveSelfPre))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(ActiveSelfPost))));
                statuses["diag get_activeSelf stats"] = "ok";
            }
            catch (Exception ex) { statuses["diag get_activeSelf stats"] = $"patch_failed: {ex.GetType().Name}: {ex.Message}"; }
        }
    }

    private static void PatchMutation(Harmony harmony, Type type, string name, string label, string prefix)
    {
        var target = M(type, name, -1);
        if (target == null) return;
        harmony.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(Diag), prefix)));
    }

    private static int _prepareDepth;

    public static void PreparePrefix(GridView __instance)
    {
        try
        {
            _prepareDepth++;
            if (_prepareDepth == 1 && __instance != null)
            {
                int count = -1;
                try { count = __instance.Grid?.ItemCollection?.Count ?? -1; } catch { }
                var g = __instance.Grid;
                ulong gp = 0;
                try { if (g != null) gp = (ulong)g.Pointer.ToInt64(); } catch { }
                ContainersPoolRuntime.LogNote("diag", $"prepare-enter f={Time.frameCount} grid=0x{gp:X} count={count}");
            }
        }
        catch { }
    }

    public static void PreparePostfix()
    {
        try { if (_prepareDepth > 0) _prepareDepth--; } catch { }
    }

    public static void PrepareFinalizer(Exception? __exception)
    {
        try
        {
            if (__exception != null)
                ContainersPoolRuntime.LogNote("diag", $"prepare-exception f={Time.frameCount} depth={_prepareDepth} {__exception.GetType().Name}: {__exception.Message}");
            _prepareDepth = 0;
        }
        catch { }
    }

    private static void LogGridMutation(string what, Item? item, IntPtr gridPtr)
    {
        try
        {
            if (_prepareDepth <= 0) return;
            string id = "?";
            try { if (item != null) id = item.StringTemplateId ?? "?"; } catch { }
            string stack = "";
            try { stack = Environment.StackTrace ?? ""; } catch { }
            if (stack.Length > 900) stack = stack.Substring(0, 900);
            ContainersPoolRuntime.LogNote("diag", $"prepare-mutation f={Time.frameCount} depth={_prepareDepth} {what} item={id} grid=0x{gridPtr.ToInt64():X} stack={stack.Replace('\n', '|').Replace('\r', ' ')}");
        }
        catch { }
    }

    public static void PreGridPlaceItem(Grid __instance, Item item, LocationInGrid location)
    {
        IntPtr p = IntPtr.Zero; try { if (__instance != null) p = __instance.Pointer; } catch { }
        LogGridMutation("Grid.PlaceItem", item, p);
    }

    public static void PreGridRemoveItem(Grid __instance, Item item, LocationInGrid location, bool updateSpaceBuffer)
    {
        IntPtr p = IntPtr.Zero; try { if (__instance != null) p = __instance.Pointer; } catch { }
        LogGridMutation("Grid.RemoveItem", item, p);
    }

    public static void PreGridRemoveAll(Grid __instance)
    {
        IntPtr p = IntPtr.Zero; try { if (__instance != null) p = __instance.Pointer; } catch { }
        LogGridMutation("Grid.RemoveAll", null, p);
    }

    public static void PreGridAddInternal(Grid __instance, Item item, LocationInGrid location, bool simulate, bool ignoreRestrictions)
    {
        IntPtr p = IntPtr.Zero; try { if (__instance != null) p = __instance.Pointer; } catch { }
        LogGridMutation($"Grid.AddInternal(sim={simulate})", item, p);
    }

    public static void PreGridRemoveInternal(Grid __instance, Item item, bool simulate, bool ignoreRestrictions)
    {
        IntPtr p = IntPtr.Zero; try { if (__instance != null) p = __instance.Pointer; } catch { }
        LogGridMutation($"Grid.RemoveInternal(sim={simulate})", item, p);
    }

    public static void PreGridCreateItemView(GridView __instance, Item item, LocationInGrid location, ItemUiContext itemUiContext, IItemOwner itemOwner)
    {
        try
        {
            if (_prepareDepth <= 0) return;
            string id = "?";
            try { if (item != null) id = item.StringTemplateId ?? "?"; } catch { }
            IntPtr g = IntPtr.Zero; try { if (__instance != null) g = __instance.Pointer; } catch { }
            ContainersPoolRuntime.LogNote("diag", $"prepare-create f={Time.frameCount} depth={_prepareDepth} item={id} view=0x{g.ToInt64():X}");
        }
        catch { }
    }

    public static void PreGicAdd(GridItemCollection __instance, Item item, Grid grid, LocationInGrid location)
    {
        IntPtr p = IntPtr.Zero; try { if (grid != null) p = grid.Pointer; } catch { }
        LogGridMutation("GridItemCollection.Add", item, p);
    }

    public static void PreGicRemove(GridItemCollection __instance, Item item, Grid grid)
    {
        IntPtr p = IntPtr.Zero; try { if (grid != null) p = grid.Pointer; } catch { }
        LogGridMutation("GridItemCollection.Remove", item, p);
    }

    private static MethodBase? M(Type t, string name, int argc)
    {
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            if (m.Name == name && (argc < 0 || m.GetParameters().Length == argc)) return m;
        return null;
    }

    private static void Timed(Harmony harmony, Dictionary<string, string> statuses, string name, MethodBase? target, string postfix, double minMs = 0.25)
    {
        if (target == null) { statuses["diag " + name] = "target_not_found"; return; }
        try
        {
            MinMs[postfix] = minMs;
            harmony.Patch(target,
                prefix: new HarmonyMethod(AccessTools.Method(typeof(Diag), nameof(Pre))),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(Diag), postfix)));
            statuses["diag " + name] = "ok";
        }
        catch (Exception ex) { statuses["diag " + name] = $"patch_failed: {ex.GetType().Name}: {ex.Message}"; }
    }

    public static void Pre(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Log(long start, string name, double minMs = 0.25)
    {
        try
        {
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            if (ms < minMs) return;
            ContainersPoolRuntime.LogNote("timing", $"{name}= {ms:F2}ms f={Time.frameCount}");
        }
        catch { }
    }

    private static void LogTimed(long start, string postfix, string name)
    {
        Log(start, name, MinMs.TryGetValue(postfix, out var m) ? m : 0.25);
    }

    public static void PostComplexShow(long __state) => Log(__state, "ComplexStashPanel.Show");
    public static void PostComplexClose(long __state) => Log(__state, "ComplexStashPanel.Close");
    public static void PostSimpleShow(long __state) => Log(__state, "SimpleStashPanel.Show");
    public static void PostSimpleClose(long __state) => Log(__state, "SimpleStashPanel.Close");
    public static void PostEquipShow(long __state) => Log(__state, "EquipmentTab.Show");
    public static void PostEquipHide(long __state) => Log(__state, "EquipmentTab.Hide");
    public static void PostContainersShow(long __state) => Log(__state, "ContainersPanel.Show");
    public static void PostContainersClose(long __state) => Log(__state, "ContainersPanel.Close");
    public static void PostInitTabs(long __state) => LogTimed(__state, nameof(PostInitTabs), "InventoryScreen.InitTabs");
    public static void PostConfigCustomTab(long __state) => LogTimed(__state, nameof(PostConfigCustomTab), "InventoryScreen.ConfigureCustomizationTab");
    public static void PostConfigPrestigeTab(long __state) => LogTimed(__state, nameof(PostConfigPrestigeTab), "InventoryScreen.ConfigurePrestigeTab");
    public static void PostShowWithTab(long __state) => LogTimed(__state, nameof(PostShowWithTab), "InventoryScreen.ShowWithTab");
    public static void PostShowTab(long __state) => LogTimed(__state, nameof(PostShowTab), "InventoryScreen.ShowTab");
    public static void PostTrySwitchTab(long __state) => LogTimed(__state, nameof(PostTrySwitchTab), "InventoryScreen.TrySwitchTab");
    public static void PostTabDeselect(long __state) => LogTimed(__state, nameof(PostTabDeselect), "Tab.Deselect");
    public static void PostSelectTabInternal(long __state) => LogTimed(__state, nameof(PostSelectTabInternal), "TabGroup.SelectTabInternal");
    public static void PostQuestWarningShow(long __state) => LogTimed(__state, nameof(PostQuestWarningShow), "MainQuestUnreadWarning.Show");
    public static void PostSetNextLocked(long __state) => LogTimed(__state, nameof(PostSetNextLocked), "PlayerInventoryController.SetNextProcessLocked");
    public static void PostRaidHudShowAction(long __state) => LogTimed(__state, nameof(PostRaidHudShowAction), "RaidBattleUIScreenController.ShowAction");
    public static void PostRaidHudCloseAction(long __state) => LogTimed(__state, nameof(PostRaidHudCloseAction), "RaidBattleUIScreenController.CloseAction");
    public static void PostSearchableItemShow(long __state, CompoundItem compoundItem)
    {
        try
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            if (ms < 0.2) return;
            string item = "?";
            try { if (compoundItem != null) item = compoundItem.StringTemplateId ?? "?"; } catch { }
            ContainersPoolRuntime.LogNote("timing", $"SearchableItemView.Show= {ms:F2}ms f={Time.frameCount} item={item}");
        }
        catch { }
    }
    public static void PostSearchableSlotShow(long __state, Slot slot)
    {
        try
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            if (ms < 0.2) return;
            string sid = "?";
            string item = "empty";
            try { if (slot != null) { sid = slot.ID ?? "?"; var it = slot.ContainedItem; if (it != null) item = it.StringTemplateId ?? "?"; } } catch { }
            ContainersPoolRuntime.LogNote("timing", $"SearchableSlotView.Show= {ms:F2}ms f={Time.frameCount} slot={sid} item={item}");
        }
        catch { }
    }
    public static void PostSearchableSlotContent(long __state, Item item)
    {
        try
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            if (ms < 0.2) return;
            string id = "?";
            try { if (item != null) id = item.StringTemplateId ?? "?"; } catch { }
            ContainersPoolRuntime.LogNote("timing", $"SearchableSlotView.ShowContent= {ms:F2}ms f={Time.frameCount} item={id}");
        }
        catch { }
    }
    public static void PostSearchableShowContents(long __state) => LogTimed(__state, nameof(PostSearchableShowContents), "SearchableItemView.ShowContents");
    public static void PostSearchableShowGrids(long __state) => LogTimed(__state, nameof(PostSearchableShowGrids), "SearchableItemView.ShowGrids");
    public static void PostSearchableHideContents(long __state) => LogTimed(__state, nameof(PostSearchableHideContents), "SearchableItemView.HideContents");
    public static void PostSearchableClose(long __state) => LogTimed(__state, nameof(PostSearchableClose), "SearchableItemView.Close");
    public static void PostCreateGrids(long __state) => LogTimed(__state, nameof(PostCreateGrids), "ContainedGridsView.CreateGrids");
    public static void PostContainedGridsShow(long __state) => LogTimed(__state, nameof(PostContainedGridsShow), "ContainedGridsView.Show(6)");
    public static void PostContainedGridsShow8(long __state) => LogTimed(__state, nameof(PostContainedGridsShow8), "ContainedGridsView.Show(8)");
    public static void PostTemplatedGridsShow(long __state) => LogTimed(__state, nameof(PostTemplatedGridsShow), "TemplatedGridsView.Show");
    public static void PostGeneratedGridsShow(long __state) => LogTimed(__state, nameof(PostGeneratedGridsShow), "GeneratedGridsView.Show");
    public static void PostGridViewShow(long __state) => LogTimed(__state, nameof(PostGridViewShow), "GridView.Show");
    public static void PostGridPrepareItems(long __state) => LogTimed(__state, nameof(PostGridPrepareItems), "GridView.PrepareItems");
    public static void PostGridCreateItemView(long __state) => LogTimed(__state, nameof(PostGridCreateItemView), "GridView.CreateItemView");
    public static void PostGridClose(long __state) => LogTimed(__state, nameof(PostGridClose), "GridView.Close");
    public static void PostItemViewKill(long __state) => LogTimed(__state, nameof(PostItemViewKill), "ItemView.Kill");
    public static void PostGridItemViewNew(long __state) => LogTimed(__state, nameof(PostGridItemViewNew), "GridItemView.NewGridItemView");
    public static void PostItemViewInit(long __state) => LogTimed(__state, nameof(PostItemViewInit), "ItemView.Init");
    public static void PostItemViewNewItemView(long __state) => LogTimed(__state, nameof(PostItemViewNewItemView), "ItemView.NewItemView");
    public static void PostLoadItemIcon(long __state) => LogTimed(__state, nameof(PostLoadItemIcon), "ItemViewFactory.LoadItemIcon");
    public static void PostSetItemViewPosition(long __state) => LogTimed(__state, nameof(PostSetItemViewPosition), "GridView.SetItemViewPosition");
    public static void PostCreateSlotItemView(long __state) => LogTimed(__state, nameof(PostCreateSlotItemView), "ItemUiContext.CreateSlotItemView");
    public static void PostRefreshIcon(long __state) => LogTimed(__state, nameof(PostRefreshIcon), "ItemView.RefreshIcon");
    public static void PostGridUpdateStaticInfo(long __state) => LogTimed(__state, nameof(PostGridUpdateStaticInfo), "GridItemView.UpdateStaticInfo");
    public static void PostGridUpdateInfo(long __state) => LogTimed(__state, nameof(PostGridUpdateInfo), "GridItemView.UpdateInfo");
    public static void PostRegisterItemView(long __state) => LogTimed(__state, nameof(PostRegisterItemView), "ItemView.RegisterItemView");
    public static void PostTmpRebuild(long __state) => LogTimed(__state, nameof(PostTmpRebuild), "TextMeshProUGUI.Rebuild");
    public static void PostTmpGenerate(long __state) => LogTimed(__state, nameof(PostTmpGenerate), "TextMeshProUGUI.GenerateTextMesh");
    public static void PostLayoutRebuild(long __state) => LogTimed(__state, nameof(PostLayoutRebuild), "LayoutRebuilder.Rebuild");
    public static void PostSearchableViewShow(long __state) => LogTimed(__state, nameof(PostSearchableViewShow), "SearchableView.Show");
    public static void PostCreateSlots(long __state) => LogTimed(__state, nameof(PostCreateSlots), "SearchableSlotView.CreateSlots");
    public static void PostSlotViewShow(long __state, Slot slot)
    {
        try
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            if (ms < 0.35) return;
            string sid = "?";
            string item = "empty";
            try { if (slot != null) { sid = slot.ID ?? "?"; var it = slot.ContainedItem; if (it != null) item = it.StringTemplateId ?? "?"; } } catch { }
            ContainersPoolRuntime.LogNote("timing", $"SlotView.Show= {ms:F2}ms f={Time.frameCount} slot={sid} item={item}");
        }
        catch { }
    }
    public static void PostSlotViewClose(long __state) => LogTimed(__state, nameof(PostSlotViewClose), "SlotView.Close");
    public static void PostCanvasUpdate(long __state) => LogTimed(__state, nameof(PostCanvasUpdate), "Canvas.PerformUpdate");
    public static void PostSlotKernel(long __state) => Log(__state, "SlotView.CreateItemViewKernel", 0.15);
    public static void PostSlotCreateItemView(long __state) => Log(__state, "SlotView.CreateItemView", 0.15);
    public static void PostSlotGraphics(long __state) => Log(__state, "SlotView.SetSlotGraphics", 0.10);
    public static void PostSlotHeaderShow(long __state, string header) => Log(__state, $"SlotViewHeader.Show[{header}]", 0.10);
    public static void PostJobSchedulerLate(long __state) => Log(__state, "JobScheduler.LateUpdate", 0.8);
    public static void PostRenderStackLate(long __state) => Log(__state, "RenderStack.LateUpdate", 0.8);
    public static void PostRenderStackInstanceLate(long __state) => Log(__state, "RenderStackInstance.LateUpdate", 0.8);
    public static void PostRenderStackBehaviorLate(long __state) => Log(__state, "RenderStackBehavior.LateUpdate", 0.8);
    public static void PostScrollRectLate(long __state) => Log(__state, "ScrollRect.LateUpdate", 0.6);
    public static void PostObservedCorpseLate(long __state) => Log(__state, "ObservedCorpse.LateUpdate", 0.5);
    public static void PostQuickShow2(long __state) => Log(__state, "QuickAccessPanel.Show(2)", 0.25);
    public static void PostQuickShow4(long __state) => Log(__state, "QuickAccessPanel.Show(4)", 0.25);
    public static void PostQuickHide(long __state) => Log(__state, "QuickAccessPanel.Hide", 0.25);
    public static void PostHealthParamsShow(long __state) => Log(__state, "HealthParametersPanel.Show", 0.25);
    public static void PostHealthPanelShow(long __state) => Log(__state, "InventoryScreenHealthPanel.Show", 0.25);
    public static void PostEquipBuildShow(long __state) => Log(__state, "EquipmentBuildPanel.Show", 0.25);
    public static void PostCloseAllWindows(long __state) => Log(__state, "ItemUiContext.CloseAllWindows", 0.25);

    private static int _saFrame = -1;
    private static int _saLoggedFrame = -1;
    private static double _saFrameMs;

    public static void PostSetActive(long __state, GameObject __instance, bool value)
    {
        try
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            int f = Time.frameCount;
            if (f != _saFrame) { _saFrame = f; _saFrameMs = 0; }
            _saFrameMs += ms;
            if (ms < 0.25) return;
            string nm = "?";
            try { nm = __instance != null ? __instance.name : "null"; } catch { }
            ContainersPoolRuntime.LogNote("timing", $"GameObject.SetActive[{nm}, {value}]= {ms:F2}ms f={f}");
        }
        catch { }
    }

    // ---- get_activeSelf call frequency / total time stats ----
    private static int _asFrame = -1;
    private static int _asFrameCalls;
    private static double _asFrameMs;
    private static int _asWindowFrames;
    private static long _asWindowCalls;
    private static double _asWindowMs;
    private static int _asMaxFrameCalls;

    public static void ActiveSelfPre(out long __state) => __state = Stopwatch.GetTimestamp();

    public static void ActiveSelfPost(long __state)
    {
        try
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            int f = Time.frameCount;
            if (f != _asFrame)
            {
                if (_asFrame >= 0)
                {
                    _asWindowFrames++;
                    _asWindowCalls += _asFrameCalls;
                    _asWindowMs += _asFrameMs;
                    if (_asFrameCalls > _asMaxFrameCalls) _asMaxFrameCalls = _asFrameCalls;
                }
                _asFrame = f;
                _asFrameCalls = 0;
                _asFrameMs = 0;
            }
            _asFrameCalls++;
            _asFrameMs += ms;
        }
        catch { }
    }

    internal static void Tick()
    {
        try
        {
            if (_saFrame > _saLoggedFrame && _saFrame != Time.frameCount)
            {
                _saLoggedFrame = _saFrame;
                if (_saFrameMs >= 1.0)
                    ContainersPoolRuntime.LogNote("timing", $"GameObject.SetActive total= {_saFrameMs:F2}ms f={_saFrame}");
            }
            if (_asWindowFrames >= 300)
            {
                ContainersPoolRuntime.LogNote("timing", $"get_activeSelf stats: calls/frame avg={_asWindowCalls / (double)_asWindowFrames:F1} max={_asMaxFrameCalls} time/frame avg={_asWindowMs / _asWindowFrames:F3}ms total={_asWindowMs:F2}ms over {_asWindowFrames} frames");
                _asWindowFrames = 0;
                _asWindowCalls = 0;
                _asWindowMs = 0;
                _asMaxFrameCalls = 0;
            }
        }
        catch { }
    }
}
