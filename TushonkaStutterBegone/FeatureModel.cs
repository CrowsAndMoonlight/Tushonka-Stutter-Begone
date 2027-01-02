using System;

namespace TushonkaStutterBegone;

/// <summary>
/// Independently foldable TSB feature groups. Keep-alive is split into its individual systems so
/// compatibility can fold only the systems a conflicting mod can affect; deferral, pools and the
/// PrepareItems repair stay separate as before.
/// </summary>
[Flags]
internal enum TsbFeature
{
    None = 0,
    KeepScreen = 1 << 0,        // raid InventoryScreen kept close / fast-show / hide-show position restore
    KeepHud = 1 << 1,           // raid HUD (EftBattleUIScreen) off-canvas keep-alive
    KeepCorpse = 1 << 2,        // corpse ComplexStashPanel hold / fast reuse / clone tab + corpse ContainersPanel keep
    KeepPanels = 1 << 3,        // player ContainersPanel / EquipmentTab / ItemsPanel keep-active + Gear<->Health loot tab keep
    KeepQuickAccess = 1 << 4,   // ItemsPanel Quick Use bar keep-alive
    KeepHealth = 1 << 5,        // HealthParametersPanel + InventoryScreenHealthPanel keep-alive
    KeepQuestWarning = 1 << 6,  // prebuilt MainQuestUnreadWarning keep-alive
    Prewarm = 1 << 7,           // deploy prewarm / prebuild stages
    GridDeferral = 1 << 8,      // deferred GridView item-view creation
    SlotDeferral = 1 << 9,      // deferred SlotView icon creation
    SlotPool = 1 << 10,         // pooled SlotViews (ContainersPanel.InstantiateSlotView + Close reclaim)
    GridPool = 1 << 11,         // pooled ContainedGridsView layouts + SearchableItemView cleanup interception
    GridViewPool = 1 << 12,     // pooled GridView clones (GeneratedGridsView.Show)
    PrepareRepair = 1 << 13,    // GridView.PrepareItems "Collection was modified" recovery finalizer
    DisableUiBlur = 1 << 14,    // suppress the RenderStack inventory/UI background blur effect
    KeepTasks = 1 << 15,        // raid Tasks tab (TasksScreen) kept alive off-canvas across tab switches
    VirtualTasksList = 1 << 16, // raid TasksPanel quest list (Side/Daily) virtualized to viewport rows
}

/// <summary>
/// Pure, table-driven fold policy used by CompatGuard. For a foreign Harmony patch on a method it
/// returns the TSB feature groups that must be folded back to vanilla. Method-level rules cover
/// the TSB-hooked methods (so only the systems that depend on that method are folded); unknown
/// methods on sensitive classes fall back to a conservative per-class mask. No EFT/Unity types are
/// referenced here, so the policy is compiled into the standalone logic tests.
/// </summary>
internal static class FoldPolicy
{
    internal const TsbFeature KeepMask =
        TsbFeature.KeepScreen | TsbFeature.KeepHud | TsbFeature.KeepCorpse | TsbFeature.KeepPanels |
        TsbFeature.KeepQuickAccess | TsbFeature.KeepHealth | TsbFeature.KeepQuestWarning | TsbFeature.KeepTasks;

    internal const TsbFeature DeferralMask = TsbFeature.GridDeferral | TsbFeature.SlotDeferral;

    internal const TsbFeature PoolMask =
        TsbFeature.SlotPool | TsbFeature.GridPool | TsbFeature.GridViewPool | TsbFeature.PrepareRepair;

    /// <summary>Fallback for an unknown method on a sensitive lifecycle class.</summary>
    internal const TsbFeature LifecycleFallback = KeepMask | TsbFeature.Prewarm | DeferralMask;

    /// <summary>Fallback for an unknown method on UIElement or grid/slot classes.</summary>
    internal const TsbFeature AllFold = LifecycleFallback | PoolMask | TsbFeature.DisableUiBlur | TsbFeature.VirtualTasksList;

    // Full type names as reported by Type.FullName in the SPT 5.0.1 interop assemblies.
    internal const string TypeInventoryScreen = "EFT.UI.InventoryScreen";
    internal const string TypeItemsPanel = "EFT.UI.ItemsPanel";
    internal const string TypeUIScreen = "EFT.UI.Screens.UIScreen";
    internal const string TypeEquipmentTab = "EFT.UI.EquipmentTab";
    internal const string TypeContainersPanel = "EFT.UI.ContainersPanel";
    internal const string TypeComplexStashPanel = "EFT.UI.DragAndDrop.ComplexStashPanel";
    internal const string TypeSimpleStashPanel = "EFT.UI.SimpleStashPanel";
    internal const string TypeQuickAccessPanel = "EFT.UI.InventoryScreenQuickAccessPanel";
    internal const string TypeUIInputNode = "EFT.UI.UIInputNode";
    internal const string TypeHealthParametersPanel = "EFT.UI.Health.HealthParametersPanel";
    internal const string TypeInventoryScreenHealthPanel = "EFT.UI.Health.InventoryScreenHealthPanel";
    internal const string TypeMainQuestUnreadWarning = "EFT.UI.Quests.MainQuestUnreadWarning";
    internal const string TypeTabGroup = "EFT.UI.TabGroup";
    internal const string TypeUIElement = "EFT.UI.UIElement";
    internal const string TypeGridView = "EFT.UI.DragAndDrop.GridView";
    internal const string TypeSlotView = "EFT.UI.DragAndDrop.SlotView";
    internal const string TypeSearchableSlotView = "EFT.UI.DragAndDrop.SearchableSlotView";
    internal const string TypeContainedGridsView = "EFT.UI.DragAndDrop.ContainedGridsView";
    internal const string TypeGeneratedGridsView = "EFT.UI.DragAndDrop.GeneratedGridsView";
    internal const string TypeSearchableItemView = "EFT.UI.DragAndDrop.SearchableItemView";
    internal const string TypeGameObject = "UnityEngine.GameObject";
    internal const string TypeTasksScreen = "EFT.UI.TasksScreen";
    internal const string TypeMainQuestTabView = "EFT.UI.Quests.MainQuestTabView";
    internal const string TypeScrollRectNoDrag = "EFT.UI.ScrollRectNoDrag";
    internal const string TypeMainQuestLinkedItemsListView = "EFT.UI.Quests.MainQuestLinkedItemsListView";
    internal const string TypeQuestObjectivesView = "EFT.UI.QuestObjectivesView";
    internal const string TypeNotesTaskDescriptionShort = "EFT.UI.NotesTaskDescriptionShort";
    internal const string TypeQuestRewardList = "EFT.UI.QuestRewardList";
    internal const string TypeStatisticsSpawn = "EFT.UI.StatisticsSpawn";
    internal const string TypeStatGroupView = "EFT.UI.StatGroupView";
    internal const string TypeOverallScreen = "EFT.UI.OverallScreen";
    internal const string TypeTasksPanel = "EFT.UI.TasksPanel";
    internal const string TypeTasksFilterManager = "UI.Tabs.TasksFilterManager";
    internal const string TypeCameraManagerRs = "EFT.CameraControl.CameraManagerRs";
    internal const string TypeCameraManagerMono = "EFT.CameraControl.CameraManagerMono";
    internal const string TypeInventoryBlur = "RenderStackStructure.ImageEffects.InventoryBlurStructure.InventoryBlur";

    /// <summary>
    /// Feature groups folded when an unknown Harmony owner patches <paramref name="methodName"/> on
    /// <paramref name="declaringTypeFullName"/> (or a compiler-generated nested class of it).
    /// </summary>
    internal static TsbFeature ForMethod(string? declaringTypeFullName, string? methodName)
    {
        if (string.IsNullOrEmpty(declaringTypeFullName) || string.IsNullOrEmpty(methodName)) return TsbFeature.None;
        string full = declaringTypeFullName!;
        while (true)
        {
            var mask = ForTypeMethod(full, methodName!);
            if (mask != TsbFeature.None) return mask;
            int plus = full.LastIndexOf('+');
            if (plus <= 0) return TsbFeature.None;
            full = full.Substring(0, plus);
        }
    }

    /// <summary>True when the type (or one of its declaring outer types) is covered by a fold rule.</summary>
    internal static bool HasTypeRule(string? declaringTypeFullName)
    {
        if (string.IsNullOrEmpty(declaringTypeFullName)) return false;
        string full = declaringTypeFullName!;
        while (true)
        {
            if (IsKnownType(full)) return true;
            int plus = full.LastIndexOf('+');
            if (plus <= 0) return false;
            full = full.Substring(0, plus);
        }
    }

    /// <summary>True when a newly folded group requires restoring kept/off-canvas raid UI (or unwinding prewarm).</summary>
    internal static bool RequiresRaidReset(TsbFeature added)
    {
        return (added & (KeepMask | TsbFeature.Prewarm)) != 0;
    }

    /// <summary>True when pending deferred item/slot views must be flushed before the affected gates turn off.</summary>
    internal static bool BlocksDeferral(TsbFeature added)
    {
        return (added & DeferralMask) != 0;
    }

    private static bool IsKnownType(string fullName)
    {
        switch (fullName)
        {
            case TypeInventoryScreen:
            case TypeItemsPanel:
            case TypeUIScreen:
            case TypeEquipmentTab:
            case TypeContainersPanel:
            case TypeComplexStashPanel:
            case TypeSimpleStashPanel:
            case TypeQuickAccessPanel:
            case TypeUIInputNode:
            case TypeHealthParametersPanel:
            case TypeInventoryScreenHealthPanel:
            case TypeMainQuestUnreadWarning:
            case TypeTabGroup:
            case TypeUIElement:
            case TypeGridView:
            case TypeSlotView:
            case TypeSearchableSlotView:
            case TypeContainedGridsView:
            case TypeGeneratedGridsView:
            case TypeSearchableItemView:
            case TypeGameObject:
            case TypeTasksScreen:
            case TypeMainQuestTabView:
            case TypeScrollRectNoDrag:
            case TypeMainQuestLinkedItemsListView:
            case TypeQuestObjectivesView:
            case TypeNotesTaskDescriptionShort:
            case TypeQuestRewardList:
            case TypeStatisticsSpawn:
            case TypeStatGroupView:
            case TypeOverallScreen:
            case TypeTasksPanel:
            case TypeTasksFilterManager:
            case TypeCameraManagerRs:
            case TypeCameraManagerMono:
            case TypeInventoryBlur:
                return true;
            default:
                return false;
        }
    }

    private static TsbFeature ForTypeMethod(string fullName, string method)
    {
        switch (fullName)
        {
            case TypeInventoryScreen:
                switch (method)
                {
                    // Show(full) is skipped by fast-show; Show(controller) also tracks the screen/panels.
                    case "Show": return TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.Prewarm;
                    case "Close": return TsbFeature.KeepScreen;
                    // Nested InventoryScreenController.CloseAction drives the kept-close decision.
                    case "CloseAction": return TsbFeature.KeepScreen;
                    // Tab-switch keep arms the loot/panel keep across Gear <-> Health.
                    case "TrySwitchTab": return TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepCorpse;
                    default: return LifecycleFallback;
                }

            case TypeItemsPanel:
                switch (method)
                {
                    case "Show": return TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepQuickAccess;
                    // Prebuild calls UpdateEquipment off-canvas; the kept panels/health/quick-use are skipped inside it.
                    case "UpdateEquipment": return TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepQuickAccess | TsbFeature.Prewarm;
                    default: return LifecycleFallback;
                }

            case TypeUIScreen:
                // HideGameObject / ShowGameObject carry both the HUD keep and the kept-screen position restore.
                return TsbFeature.KeepHud | TsbFeature.KeepScreen;

            case TypeEquipmentTab:
                switch (method)
                {
                    case "Show": return TsbFeature.KeepPanels | TsbFeature.KeepCorpse | TsbFeature.Prewarm;
                    case "Hide": return TsbFeature.KeepPanels | TsbFeature.KeepCorpse;
                    case "Close": return TsbFeature.KeepPanels;
                    default: return LifecycleFallback;
                }

            case TypeContainersPanel:
                switch (method)
                {
                    case "InstantiateSlotView": return TsbFeature.SlotPool | TsbFeature.Prewarm;
                    case "Show": return TsbFeature.KeepPanels | TsbFeature.KeepCorpse | TsbFeature.Prewarm | DeferralMask;
                    case "Close": return TsbFeature.KeepPanels | TsbFeature.KeepCorpse;
                    default: return LifecycleFallback | TsbFeature.SlotPool;
                }

            case TypeComplexStashPanel:
                switch (method)
                {
                    case "Show": return TsbFeature.KeepCorpse | DeferralMask;
                    case "Close": return TsbFeature.KeepCorpse;
                    case "UnConfigure": return TsbFeature.KeepCorpse;
                    default: return TsbFeature.KeepCorpse | DeferralMask;
                }

            case TypeSimpleStashPanel:
                switch (method)
                {
                    // Show arms the deferred-creation window; the kept-tab shortcuts run inside it.
                    case "Show": return TsbFeature.KeepPanels | DeferralMask;
                    case "Close": return TsbFeature.KeepPanels;
                    default: return TsbFeature.KeepPanels | DeferralMask;
                }

            case TypeQuickAccessPanel:
                // Show(4)/Hide/AnimatedHide keep the bar alive; SetVisibility/TranslateCommand are outside
                // TSB's hooks but belong to the same quick-use system that keep would bypass.
                return TsbFeature.KeepQuickAccess;

            case TypeUIInputNode:
                return TsbFeature.KeepQuickAccess;

            case TypeHealthParametersPanel:
                switch (method)
                {
                    case "Show": return TsbFeature.KeepHealth | TsbFeature.Prewarm;
                    case "Close": return TsbFeature.KeepHealth;
                    default: return TsbFeature.KeepHealth;
                }

            case TypeInventoryScreenHealthPanel:
                switch (method)
                {
                    case "Show": return TsbFeature.KeepHealth | TsbFeature.Prewarm;
                    case "Close": return TsbFeature.KeepHealth;
                    default: return TsbFeature.KeepHealth;
                }

            case TypeMainQuestUnreadWarning:
                switch (method)
                {
                    case "Show": return TsbFeature.KeepQuestWarning | TsbFeature.Prewarm;
                    case "Close": return TsbFeature.KeepQuestWarning;
                    default: return TsbFeature.KeepQuestWarning;
                }

            case TypeTabGroup:
                return TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepCorpse;

            case TypeUIElement:
                // UIElement.Close is where TSB skips closes of the kept ItemsPanel, EquipmentTab, health
                // panels and Tasks tab/sub-tabs; unknown UIElement methods stay on the conservative all-fold fallback.
                if (method == "Close") return TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepTasks | TsbFeature.VirtualTasksList;
                return AllFold;

            case TypeGridView:
                switch (method)
                {
                    case "PrepareItems": return TsbFeature.PrepareRepair;
                    case "CreateItemView": return TsbFeature.GridDeferral;
                    case "Show": return TsbFeature.GridDeferral;
                    case "Close": return TsbFeature.GridDeferral;
                    // Interaction/highlight hooks only; pooled clones can still carry mod visual state, so
                    // keep the GridView clone pool folded while the rest of TSB stays active.
                    case "CanDrag":
                    case "HighlightItemViewPosition":
                    case "DisableHighlight":
                    case "MagnifyIfPossible":
                    case "AcceptItem":
                    case "AcceptOnce":
                    case "CanAccept":
                        return TsbFeature.GridViewPool;
                    default: return TsbFeature.GridDeferral | TsbFeature.GridViewPool | TsbFeature.PrepareRepair;
                }

            case TypeSlotView:
                switch (method)
                {
                    case "CreateItemView": return TsbFeature.SlotDeferral;
                    case "Close": return TsbFeature.SlotDeferral;
                    // Pure drag/drop guards do not conflict with any TSB feature.
                    case "CanAccept":
                    case "AcceptItem":
                    case "CheckAcceptHandler":
                        return TsbFeature.None;
                    // Visual setup on pooled SlotViews: keep concurrent pooling safe without touching keep-alive.
                    case "SetSlotGraphics":
                    case "SetupItemView":
                    case "ScaleItem":
                    case "SetSlotBackImage":
                        return TsbFeature.SlotPool;
                    default: return TsbFeature.SlotDeferral | TsbFeature.SlotPool;
                }

            case TypeSearchableSlotView:
                return TsbFeature.SlotDeferral | TsbFeature.SlotPool;

            case TypeContainedGridsView:
                // CreateGrids fills/reads the layout pool; other methods (Show) can reparent pooled grids.
                return TsbFeature.GridPool | TsbFeature.GridViewPool;

            case TypeGeneratedGridsView:
                return TsbFeature.GridViewPool;

            case TypeSearchableItemView:
                return TsbFeature.GridPool | TsbFeature.GridViewPool;

            case TypeGameObject:
                // Only TSB's own get_activeSelf override (ItemsPanel keep-active) depends on this getter.
                return method == "get_activeSelf" ? TsbFeature.KeepPanels : TsbFeature.None;

            case TypeTasksScreen:
                // TSB keeps the raid TasksScreen alive off-canvas and fast-shows it.
                return TsbFeature.KeepTasks;

            case TypeMainQuestTabView:
                // TSB keeps the raid Tasks Story sub-tab alive off-canvas across sub-tab switches.
                return TsbFeature.KeepTasks;

            case TypeScrollRectNoDrag:
                // Story history layout skip is part of the kept Story view path.
                return method == "UpdateLayout" ? TsbFeature.KeepTasks : TsbFeature.None;

            case TypeMainQuestLinkedItemsListView:
                // Story linked-item view pooling replaces the private Show(links) overload.
                return TsbFeature.KeepTasks;

            case TypeQuestObjectivesView:
                // Side quest objective view pooling hooks StartCreateViewListOperation.
                return method == "StartCreateViewListOperation" ? TsbFeature.KeepTasks : TsbFeature.None;

            case TypeNotesTaskDescriptionShort:
                // Side quest reward pooling harvests reward lists/views before ClearRewardContainer
                // clears them, reuses a pooled QuestRewardList in ShowRewardList and recycles the
                // initial-equipment reward list ShowInitialBlock builds.
                return method == "ClearRewardContainer" || method == "ShowRewardList" || method == "ShowInitialBlock" ? TsbFeature.KeepTasks : TsbFeature.None;

            case TypeQuestRewardList:
                // Side quest reward pooling replaces AddRewardView's per-reward prefab instantiation.
                return method == "AddRewardView" ? TsbFeature.KeepTasks : TsbFeature.None;

            case TypeStatisticsSpawn:
                // Inventory Overall tab stats cache parks StatisticsSpawn's layout across Close/SpawnStats.
                return TsbFeature.KeepPanels;

            case TypeStatGroupView:
                // Overall stats cache replaces StatGroupView.Show with deferred stat-item row spawning.
                return method == "Show" ? TsbFeature.KeepPanels : TsbFeature.None;

            case TypeOverallScreen:
                // Overall tab keep-hidden close/show restore preserves cached stats TMP text and visibility.
                return method == "Show" || method == "Close" ? TsbFeature.KeepPanels : TsbFeature.None;

            case TypeTasksPanel:
                // TSB fast-shows TasksScreen and virtualizes the raid TasksPanel quest list.
                return TsbFeature.KeepTasks | TsbFeature.VirtualTasksList;

            case TypeTasksFilterManager:
                // Virtual list capture intercepts TasksFilterManager.Validate during TasksPanel.Show.
                return TsbFeature.VirtualTasksList;

            case TypeCameraManagerRs:
            case TypeCameraManagerMono:
                // TSB suppresses the inventory/UI blur by blocking CameraManager.Blur(true, t).
                return method == "Blur" ? TsbFeature.DisableUiBlur : TsbFeature.None;

            case TypeInventoryBlur:
                // Unknown mods touching the RenderStack inventory blur effect itself also fold suppression.
                return TsbFeature.DisableUiBlur;

            default:
                return TsbFeature.None;
        }
    }
}
