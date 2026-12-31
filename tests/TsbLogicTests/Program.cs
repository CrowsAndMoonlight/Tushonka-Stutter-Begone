using TushonkaStutterBegone;

namespace TsbLogicTests;

/// <summary>
/// Zero-dependency logic tests for the pure compatibility fold policy and feature masks.
/// Run with: dotnet run --project tests/TsbLogicTests/TsbLogicTests.csproj -c Release
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static readonly List<string> Failures = new();

    private static int Main()
    {
        FeatureMaskTests();
        PolicyTests();

        Console.WriteLine($"TsbLogicTests: {_passed} passed, {_failed} failed");
        foreach (var f in Failures) Console.WriteLine("  FAIL: " + f);
        return _failed == 0 ? 0 : 1;
    }

    private static void FeatureMaskTests()
    {
        Test("KeepMask contains exactly the seven keep features", () =>
        {
            var keep = TsbFeature.KeepScreen | TsbFeature.KeepHud | TsbFeature.KeepCorpse | TsbFeature.KeepPanels |
                       TsbFeature.KeepQuickAccess | TsbFeature.KeepHealth | TsbFeature.KeepQuestWarning;
            Eq(FoldPolicy.KeepMask, keep, "KeepMask");
            foreach (var notKeep in new[]
                     {
                         TsbFeature.Prewarm, TsbFeature.GridDeferral, TsbFeature.SlotDeferral,
                         TsbFeature.SlotPool, TsbFeature.GridPool, TsbFeature.GridViewPool, TsbFeature.PrepareRepair,
                     })
                True((FoldPolicy.KeepMask & notKeep) == TsbFeature.None, "KeepMask must not contain " + notKeep);
        });

        Test("Deferral / pool / composite masks", () =>
        {
            Eq(FoldPolicy.DeferralMask, TsbFeature.GridDeferral | TsbFeature.SlotDeferral, "DeferralMask");
            Eq(FoldPolicy.PoolMask, TsbFeature.SlotPool | TsbFeature.GridPool | TsbFeature.GridViewPool | TsbFeature.PrepareRepair, "PoolMask");
            Eq(FoldPolicy.LifecycleFallback, FoldPolicy.KeepMask | TsbFeature.Prewarm | FoldPolicy.DeferralMask, "LifecycleFallback");
            Eq(FoldPolicy.AllFold, FoldPolicy.LifecycleFallback | FoldPolicy.PoolMask, "AllFold");
        });

        Test("Feature flags are unique single bits", () =>
        {
            var all = new[]
            {
                TsbFeature.KeepScreen, TsbFeature.KeepHud, TsbFeature.KeepCorpse, TsbFeature.KeepPanels,
                TsbFeature.KeepQuickAccess, TsbFeature.KeepHealth, TsbFeature.KeepQuestWarning, TsbFeature.Prewarm,
                TsbFeature.GridDeferral, TsbFeature.SlotDeferral, TsbFeature.SlotPool, TsbFeature.GridPool,
                TsbFeature.GridViewPool, TsbFeature.PrepareRepair,
            };
            var seen = new HashSet<int>();
            int union = 0;
            foreach (var f in all)
            {
                int bits = (int)f;
                True(bits != 0 && (bits & (bits - 1)) == 0, "not a single bit: " + f);
                True(seen.Add(bits), "duplicate bit: " + f);
                union |= bits;
            }
            True(union == (1 << all.Length) - 1, "all 14 feature bits must be covered");
            Eq((TsbFeature)union, FoldPolicy.AllFold, "union equals AllFold");
        });

        Test("RequiresRaidReset / BlocksDeferral", () =>
        {
            foreach (var keep in new[]
                     {
                         TsbFeature.KeepScreen, TsbFeature.KeepHud, TsbFeature.KeepCorpse, TsbFeature.KeepPanels,
                         TsbFeature.KeepQuickAccess, TsbFeature.KeepHealth, TsbFeature.KeepQuestWarning, TsbFeature.Prewarm,
                     })
            {
                True(FoldPolicy.RequiresRaidReset(keep), "keep/prewarm should reset: " + keep);
                True(!FoldPolicy.BlocksDeferral(keep), "keep/prewarm should not block deferral: " + keep);
            }
            foreach (var nonKeep in new[]
                     {
                         TsbFeature.GridDeferral, TsbFeature.SlotDeferral, TsbFeature.SlotPool, TsbFeature.GridPool,
                         TsbFeature.GridViewPool, TsbFeature.PrepareRepair, TsbFeature.None,
                     })
            {
                True(!FoldPolicy.RequiresRaidReset(nonKeep), "non-keep should not reset: " + nonKeep);
            }
            True(FoldPolicy.RequiresRaidReset(TsbFeature.KeepQuickAccess | TsbFeature.GridPool), "mixed mask resets");
            True(FoldPolicy.BlocksDeferral(TsbFeature.GridDeferral), "GridDeferral blocks deferral");
            True(FoldPolicy.BlocksDeferral(TsbFeature.SlotDeferral | TsbFeature.GridPool), "SlotDeferral blocks deferral");
            True(!FoldPolicy.BlocksDeferral(TsbFeature.SlotPool | TsbFeature.GridPool | TsbFeature.GridViewPool | TsbFeature.PrepareRepair), "pools do not block deferral");
        });
    }

    private static void PolicyTests()
    {
        const string InventoryScreen = "EFT.UI.InventoryScreen";
        const string ItemsPanel = "EFT.UI.ItemsPanel";
        const string UIScreen = "EFT.UI.Screens.UIScreen";
        const string EquipmentTab = "EFT.UI.EquipmentTab";
        const string ContainersPanel = "EFT.UI.ContainersPanel";
        const string ComplexStashPanel = "EFT.UI.DragAndDrop.ComplexStashPanel";
        const string SimpleStashPanel = "EFT.UI.SimpleStashPanel";
        const string QuickAccess = "EFT.UI.InventoryScreenQuickAccessPanel";
        const string UIInputNode = "EFT.UI.UIInputNode";
        const string HealthParams = "EFT.UI.Health.HealthParametersPanel";
        const string HealthPanel = "EFT.UI.Health.InventoryScreenHealthPanel";
        const string QuestWarning = "EFT.UI.Quests.MainQuestUnreadWarning";
        const string TabGroup = "EFT.UI.TabGroup";
        const string UIElement = "EFT.UI.UIElement";
        const string GridView = "EFT.UI.DragAndDrop.GridView";
        const string SlotView = "EFT.UI.DragAndDrop.SlotView";
        const string SearchableSlotView = "EFT.UI.DragAndDrop.SearchableSlotView";
        const string ContainedGridsView = "EFT.UI.DragAndDrop.ContainedGridsView";
        const string GeneratedGridsView = "EFT.UI.DragAndDrop.GeneratedGridsView";
        const string SearchableItemView = "EFT.UI.DragAndDrop.SearchableItemView";

        Test("Unknown / empty inputs fold nothing", () =>
        {
            Eq(FoldPolicy.ForMethod(null, "Show"), TsbFeature.None, "null type");
            Eq(FoldPolicy.ForMethod("", "Show"), TsbFeature.None, "empty type");
            Eq(FoldPolicy.ForMethod(InventoryScreen, null), TsbFeature.None, "null method");
            Eq(FoldPolicy.ForMethod(InventoryScreen, ""), TsbFeature.None, "empty method");
            Eq(FoldPolicy.ForMethod("Some.Unknown.Type", "Show"), TsbFeature.None, "unknown type");
            Eq(FoldPolicy.ForMethod("EFT.GameWorld", "OnGameStarted"), TsbFeature.None, "GameWorld.OnGameStarted");
            Eq(FoldPolicy.ForMethod("EFT.GameWorld", "Dispose"), TsbFeature.None, "GameWorld.Dispose");
            True(!FoldPolicy.HasTypeRule("Some.Unknown.Type"), "unknown type has no rule");
        });

        Test("InventoryScreen method rules and fallback", () =>
        {
            Eq(FoldPolicy.ForMethod(InventoryScreen, "Show"), TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.Prewarm, "Show");
            Eq(FoldPolicy.ForMethod(InventoryScreen, "Close"), TsbFeature.KeepScreen, "Close");
            Eq(FoldPolicy.ForMethod(InventoryScreen, "CloseAction"), TsbFeature.KeepScreen, "CloseAction");
            Eq(FoldPolicy.ForMethod(InventoryScreen, "TrySwitchTab"), TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepCorpse, "TrySwitchTab");
            Eq(FoldPolicy.ForMethod(InventoryScreen, "Awake"), FoldPolicy.LifecycleFallback, "Awake fallback");
            Eq(FoldPolicy.ForMethod(InventoryScreen, "show"), FoldPolicy.LifecycleFallback, "case-sensitive method falls back");
            Eq(FoldPolicy.ForMethod(InventoryScreen + "+InventoryScreenController", "CloseAction"), TsbFeature.KeepScreen, "nested controller CloseAction");
            Eq(FoldPolicy.ForMethod(InventoryScreen + "+<Show>d__12", "MoveNext"), FoldPolicy.LifecycleFallback, "compiler-generated nested type");
            True(FoldPolicy.HasTypeRule(InventoryScreen), "HasTypeRule outer");
            True(FoldPolicy.HasTypeRule(InventoryScreen + "+InventoryScreenController"), "HasTypeRule nested");
        });

        Test("ItemsPanel method rules and fallback", () =>
        {
            Eq(FoldPolicy.ForMethod(ItemsPanel, "Show"), TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepQuickAccess, "Show");
            Eq(FoldPolicy.ForMethod(ItemsPanel, "UpdateEquipment"),
                TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepQuickAccess | TsbFeature.Prewarm, "UpdateEquipment");
            Eq(FoldPolicy.ForMethod(ItemsPanel, "OtherMethod"), FoldPolicy.LifecycleFallback, "fallback");
        });

        Test("UIScreen folds HUD + screen keep only", () =>
        {
            var expected = TsbFeature.KeepHud | TsbFeature.KeepScreen;
            Eq(FoldPolicy.ForMethod(UIScreen, "HideGameObject"), expected, "HideGameObject");
            Eq(FoldPolicy.ForMethod(UIScreen, "ShowGameObject"), expected, "ShowGameObject");
            Eq(FoldPolicy.ForMethod(UIScreen, "Other"), expected, "other UIScreen method");
        });

        Test("EquipmentTab method rules", () =>
        {
            Eq(FoldPolicy.ForMethod(EquipmentTab, "Show"), TsbFeature.KeepPanels | TsbFeature.KeepCorpse | TsbFeature.Prewarm, "Show");
            Eq(FoldPolicy.ForMethod(EquipmentTab, "Hide"), TsbFeature.KeepPanels | TsbFeature.KeepCorpse, "Hide");
            Eq(FoldPolicy.ForMethod(EquipmentTab, "Close"), TsbFeature.KeepPanels, "Close");
            Eq(FoldPolicy.ForMethod(EquipmentTab, "Other"), TsbFeature.KeepPanels, "fallback");
        });

        Test("ContainersPanel method rules", () =>
        {
            Eq(FoldPolicy.ForMethod(ContainersPanel, "InstantiateSlotView"), TsbFeature.SlotPool | TsbFeature.Prewarm, "InstantiateSlotView");
            Eq(FoldPolicy.ForMethod(ContainersPanel, "Show"),
                TsbFeature.KeepPanels | TsbFeature.KeepCorpse | TsbFeature.Prewarm | TsbFeature.GridDeferral | TsbFeature.SlotDeferral, "Show");
            Eq(FoldPolicy.ForMethod(ContainersPanel, "Close"), TsbFeature.KeepPanels | TsbFeature.KeepCorpse, "Close");
            Eq(FoldPolicy.ForMethod(ContainersPanel, "Other"), FoldPolicy.LifecycleFallback | TsbFeature.SlotPool, "fallback keeps slot pool");
        });

        Test("Stash panels method rules", () =>
        {
            Eq(FoldPolicy.ForMethod(ComplexStashPanel, "Show"), TsbFeature.KeepCorpse | TsbFeature.GridDeferral | TsbFeature.SlotDeferral, "Complex Show");
            Eq(FoldPolicy.ForMethod(ComplexStashPanel, "Close"), TsbFeature.KeepCorpse, "Complex Close");
            Eq(FoldPolicy.ForMethod(ComplexStashPanel, "UnConfigure"), TsbFeature.KeepCorpse, "Complex UnConfigure");
            Eq(FoldPolicy.ForMethod(ComplexStashPanel, "Other"), TsbFeature.KeepCorpse | FoldPolicy.DeferralMask, "Complex fallback");
            Eq(FoldPolicy.ForMethod(SimpleStashPanel, "Show"), TsbFeature.KeepPanels | FoldPolicy.DeferralMask, "Simple Show");
            Eq(FoldPolicy.ForMethod(SimpleStashPanel, "Close"), TsbFeature.KeepPanels, "Simple Close");
            Eq(FoldPolicy.ForMethod(SimpleStashPanel, "Other"), TsbFeature.KeepPanels | FoldPolicy.DeferralMask, "Simple fallback");
        });

        Test("Quick access, input node, health, quest warning, tab group", () =>
        {
            Eq(FoldPolicy.ForMethod(QuickAccess, "Show"), TsbFeature.KeepQuickAccess, "Quick Show");
            Eq(FoldPolicy.ForMethod(QuickAccess, "Hide"), TsbFeature.KeepQuickAccess, "Quick Hide");
            Eq(FoldPolicy.ForMethod(QuickAccess, "AnimatedHide"), TsbFeature.KeepQuickAccess, "Quick AnimatedHide");
            Eq(FoldPolicy.ForMethod(QuickAccess, "SetVisibility"), TsbFeature.KeepQuickAccess, "Quick SetVisibility");
            Eq(FoldPolicy.ForMethod(QuickAccess, "TranslateCommand"), TsbFeature.KeepQuickAccess, "Quick TranslateCommand");
            Eq(FoldPolicy.ForMethod(UIInputNode, "Close"), TsbFeature.KeepQuickAccess, "UIInputNode.Close");
            Eq(FoldPolicy.ForMethod(UIInputNode, "Other"), TsbFeature.KeepQuickAccess, "UIInputNode fallback");
            Eq(FoldPolicy.ForMethod(HealthParams, "Show"), TsbFeature.KeepHealth | TsbFeature.Prewarm, "HealthParams.Show");
            Eq(FoldPolicy.ForMethod(HealthParams, "Close"), TsbFeature.KeepHealth, "HealthParams.Close");
            Eq(FoldPolicy.ForMethod(HealthParams, "Other"), TsbFeature.KeepHealth, "HealthParams fallback");
            Eq(FoldPolicy.ForMethod(HealthPanel, "Show"), TsbFeature.KeepHealth | TsbFeature.Prewarm, "HealthPanel.Show");
            Eq(FoldPolicy.ForMethod(HealthPanel, "Close"), TsbFeature.KeepHealth, "HealthPanel.Close");
            Eq(FoldPolicy.ForMethod(HealthPanel, "Other"), TsbFeature.KeepHealth, "HealthPanel fallback");
            Eq(FoldPolicy.ForMethod(QuestWarning, "Show"), TsbFeature.KeepQuestWarning | TsbFeature.Prewarm, "QuestWarning.Show");
            Eq(FoldPolicy.ForMethod(QuestWarning, "Close"), TsbFeature.KeepQuestWarning, "QuestWarning.Close");
            Eq(FoldPolicy.ForMethod(QuestWarning, "Other"), TsbFeature.KeepQuestWarning, "QuestWarning fallback");
            Eq(FoldPolicy.ForMethod(TabGroup, "SelectionChangedHandler"), TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepCorpse, "TabGroup");
            Eq(FoldPolicy.ForMethod(TabGroup, "Other"), TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepCorpse, "TabGroup fallback");
        });

        Test("UIElement.Close is narrow; unknown UIElement methods fold all", () =>
        {
            Eq(FoldPolicy.ForMethod(UIElement, "Close"), TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepHealth, "UIElement.Close");
            Eq(FoldPolicy.ForMethod(UIElement, "OtherMethod"), FoldPolicy.AllFold, "UIElement fallback");
        });

        Test("GridView method rules (PrepareItems -> repair, interaction -> clone pool only)", () =>
        {
            Eq(FoldPolicy.ForMethod(GridView, "PrepareItems"), TsbFeature.PrepareRepair, "PrepareItems");
            Eq(FoldPolicy.ForMethod(GridView, "CreateItemView"), TsbFeature.GridDeferral, "CreateItemView");
            Eq(FoldPolicy.ForMethod(GridView, "Show"), TsbFeature.GridDeferral, "Show");
            Eq(FoldPolicy.ForMethod(GridView, "Close"), TsbFeature.GridDeferral, "Close");
            foreach (var interaction in new[]
                     {
                         "CanDrag", "HighlightItemViewPosition", "DisableHighlight", "MagnifyIfPossible",
                         "AcceptItem", "AcceptOnce", "CanAccept",
                     })
                Eq(FoldPolicy.ForMethod(GridView, interaction), TsbFeature.GridViewPool, "GridView." + interaction);
            Eq(FoldPolicy.ForMethod(GridView, "UnknownMethod"),
                TsbFeature.GridDeferral | TsbFeature.GridViewPool | TsbFeature.PrepareRepair, "GridView fallback");
        });

        Test("SlotView / SearchableSlotView method rules", () =>
        {
            Eq(FoldPolicy.ForMethod(SlotView, "CreateItemView"), TsbFeature.SlotDeferral, "CreateItemView");
            Eq(FoldPolicy.ForMethod(SlotView, "Close"), TsbFeature.SlotDeferral, "Close");
            Eq(FoldPolicy.ForMethod(SlotView, "CanAccept"), TsbFeature.None, "CanAccept");
            Eq(FoldPolicy.ForMethod(SlotView, "AcceptItem"), TsbFeature.None, "AcceptItem");
            Eq(FoldPolicy.ForMethod(SlotView, "CheckAcceptHandler"), TsbFeature.None, "CheckAcceptHandler");
            foreach (var visual in new[] { "SetSlotGraphics", "SetupItemView", "ScaleItem", "SetSlotBackImage" })
                Eq(FoldPolicy.ForMethod(SlotView, visual), TsbFeature.SlotPool, "SlotView." + visual);
            Eq(FoldPolicy.ForMethod(SlotView, "UnknownMethod"), TsbFeature.SlotDeferral | TsbFeature.SlotPool, "SlotView fallback");
            Eq(FoldPolicy.ForMethod(SearchableSlotView, "Anything"), TsbFeature.SlotDeferral | TsbFeature.SlotPool, "SearchableSlotView");
        });

        Test("Grid container classes and compiler-generated closures", () =>
        {
            Eq(FoldPolicy.ForMethod(ContainedGridsView, "CreateGrids"), TsbFeature.GridPool | TsbFeature.GridViewPool, "CreateGrids");
            Eq(FoldPolicy.ForMethod(ContainedGridsView, "Show"), TsbFeature.GridPool | TsbFeature.GridViewPool, "ContainedGridsView.Show");
            Eq(FoldPolicy.ForMethod(GeneratedGridsView, "_Show_b__1_0"), TsbFeature.GridViewPool, "Generated _Show_b__1_0");
            Eq(FoldPolicy.ForMethod(GeneratedGridsView, "<Show>b__1_0"), TsbFeature.GridViewPool, "Generated <Show>b__1_0");
            Eq(FoldPolicy.ForMethod(GeneratedGridsView, "Show"), TsbFeature.GridViewPool, "Generated Show");
            Eq(FoldPolicy.ForMethod(SearchableItemView, "Show"), TsbFeature.GridPool | TsbFeature.GridViewPool, "SearchableItemView.Show");
            Eq(FoldPolicy.ForMethod(SearchableItemView + "+__c__DisplayClass12_0", "_Show_b__0"), TsbFeature.GridPool | TsbFeature.GridViewPool, "cleanup closure");
            Eq(FoldPolicy.ForMethod(SearchableItemView + "+__c__DisplayClass12_0+<>c", "_Show_b__0"), TsbFeature.GridPool | TsbFeature.GridViewPool, "deep closure");
            True(FoldPolicy.HasTypeRule(SearchableItemView + "+__c__DisplayClass12_0"), "HasTypeRule closure");
        });

        Test("GameObject.get_activeSelf folds only panel keep", () =>
        {
            Eq(FoldPolicy.ForMethod("UnityEngine.GameObject", "get_activeSelf"), TsbFeature.KeepPanels, "get_activeSelf");
            Eq(FoldPolicy.ForMethod("UnityEngine.GameObject", "SetActive"), TsbFeature.None, "SetActive");
            Eq(FoldPolicy.ForMethod("UnityEngine.GameObject", "get_activeInHierarchy"), TsbFeature.None, "get_activeInHierarchy");
        });
    }

    private static void Test(string name, Action body)
    {
        try
        {
            body();
            _passed++;
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add(name + ": " + ex.Message);
        }
    }

    private static void Eq(TsbFeature actual, TsbFeature expected, string context)
    {
        if (actual != expected) throw new InvalidOperationException($"{context}: expected [{expected}], got [{actual}]");
    }

    private static void True(bool condition, string context)
    {
        if (!condition) throw new InvalidOperationException(context);
    }
}
