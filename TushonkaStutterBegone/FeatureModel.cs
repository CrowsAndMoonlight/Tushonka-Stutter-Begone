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
        TsbFeature.KeepQuickAccess | TsbFeature.KeepHealth | TsbFeature.KeepQuestWarning;

    internal const TsbFeature DeferralMask = TsbFeature.GridDeferral | TsbFeature.SlotDeferral;

    internal const TsbFeature PoolMask =
        TsbFeature.SlotPool | TsbFeature.GridPool | TsbFeature.GridViewPool | TsbFeature.PrepareRepair;

    /// <summary>Fallback for an unknown method on a sensitive lifecycle class.</summary>
    internal const TsbFeature LifecycleFallback = KeepMask | TsbFeature.Prewarm | DeferralMask;

    /// <summary>Fallback for an unknown method on UIElement or grid/slot classes.</summary>
    internal const TsbFeature AllFold = LifecycleFallback | PoolMask;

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
                    default: return TsbFeature.KeepPanels;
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
                // UIElement.Close is where TSB skips closes of the kept ItemsPanel, EquipmentTab and health
                // panels; unknown UIElement methods stay on the conservative all-fold fallback.
                if (method == "Close") return TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepHealth;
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

            default:
                return TsbFeature.None;
        }
    }
}
