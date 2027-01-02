using TushonkaStutterBegone;

namespace TsbLogicTests;

/// <summary>
/// Zero-dependency logic tests for the pure compatibility fold policy, feature masks and quiet-frame gate.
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
        QuietGateTests();

        Console.WriteLine($"TsbLogicTests: {_passed} passed, {_failed} failed");
        foreach (var f in Failures) Console.WriteLine("  FAIL: " + f);
        return _failed == 0 ? 0 : 1;
    }

    private static void FeatureMaskTests()
    {
        Test("KeepMask contains exactly the eight keep features", () =>
        {
            var keep = TsbFeature.KeepScreen | TsbFeature.KeepHud | TsbFeature.KeepCorpse | TsbFeature.KeepPanels |
                       TsbFeature.KeepQuickAccess | TsbFeature.KeepHealth | TsbFeature.KeepQuestWarning | TsbFeature.KeepTasks;
            Eq(FoldPolicy.KeepMask, keep, "KeepMask");
            foreach (var notKeep in new[]
                     {
                         TsbFeature.Prewarm, TsbFeature.GridDeferral, TsbFeature.SlotDeferral,
                         TsbFeature.SlotPool, TsbFeature.GridPool, TsbFeature.GridViewPool, TsbFeature.PrepareRepair,
                         TsbFeature.DisableUiBlur, TsbFeature.VirtualTasksList,
                     })
                True((FoldPolicy.KeepMask & notKeep) == TsbFeature.None, "KeepMask must not contain " + notKeep);
        });

        Test("Deferral / pool / composite masks", () =>
        {
            Eq(FoldPolicy.DeferralMask, TsbFeature.GridDeferral | TsbFeature.SlotDeferral, "DeferralMask");
            Eq(FoldPolicy.PoolMask, TsbFeature.SlotPool | TsbFeature.GridPool | TsbFeature.GridViewPool | TsbFeature.PrepareRepair, "PoolMask");
            Eq(FoldPolicy.LifecycleFallback, FoldPolicy.KeepMask | TsbFeature.Prewarm | FoldPolicy.DeferralMask, "LifecycleFallback");
            Eq(FoldPolicy.AllFold, FoldPolicy.LifecycleFallback | FoldPolicy.PoolMask | TsbFeature.DisableUiBlur | TsbFeature.VirtualTasksList, "AllFold");
        });

        Test("Feature flags are unique single bits", () =>
        {
            var all = new[]
            {
                TsbFeature.KeepScreen, TsbFeature.KeepHud, TsbFeature.KeepCorpse, TsbFeature.KeepPanels,
                TsbFeature.KeepQuickAccess, TsbFeature.KeepHealth, TsbFeature.KeepQuestWarning, TsbFeature.KeepTasks,
                TsbFeature.Prewarm, TsbFeature.GridDeferral, TsbFeature.SlotDeferral, TsbFeature.SlotPool, TsbFeature.GridPool,
                TsbFeature.GridViewPool, TsbFeature.PrepareRepair, TsbFeature.DisableUiBlur, TsbFeature.VirtualTasksList,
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
            True(union == (1 << all.Length) - 1, "all 17 feature bits must be covered");
            Eq((TsbFeature)union, FoldPolicy.AllFold, "union equals AllFold");
        });

        Test("RequiresRaidReset / BlocksDeferral", () =>
        {
            foreach (var keep in new[]
                     {
                         TsbFeature.KeepScreen, TsbFeature.KeepHud, TsbFeature.KeepCorpse, TsbFeature.KeepPanels,
                         TsbFeature.KeepQuickAccess, TsbFeature.KeepHealth, TsbFeature.KeepQuestWarning, TsbFeature.KeepTasks, TsbFeature.Prewarm,
                     })
            {
                True(FoldPolicy.RequiresRaidReset(keep), "keep/prewarm should reset: " + keep);
                True(!FoldPolicy.BlocksDeferral(keep), "keep/prewarm should not block deferral: " + keep);
            }
            foreach (var nonKeep in new[]
                     {
                         TsbFeature.GridDeferral, TsbFeature.SlotDeferral, TsbFeature.SlotPool, TsbFeature.GridPool,
                         TsbFeature.GridViewPool, TsbFeature.PrepareRepair, TsbFeature.DisableUiBlur,
                         TsbFeature.VirtualTasksList, TsbFeature.None,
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
            Eq(FoldPolicy.ForMethod(EquipmentTab, "Other"), FoldPolicy.LifecycleFallback, "fallback");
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
            Eq(FoldPolicy.ForMethod(UIElement, "Close"),
                TsbFeature.KeepScreen | TsbFeature.KeepPanels | TsbFeature.KeepHealth | TsbFeature.KeepTasks | TsbFeature.VirtualTasksList,
                "UIElement.Close");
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

        Test("TasksScreen / TasksPanel / TasksFilterManager fold policy", () =>
        {
            foreach (var type in new[] { "EFT.UI.TasksScreen", "EFT.UI.TasksScreen+TasksTabController" })
            {
                Eq(FoldPolicy.ForMethod(type, "Show"), TsbFeature.KeepTasks, type + ".Show");
                True(FoldPolicy.HasTypeRule(type), "HasTypeRule " + type);
            }
            Eq(FoldPolicy.ForMethod("EFT.UI.TasksPanel", "Show"), TsbFeature.KeepTasks | TsbFeature.VirtualTasksList, "TasksPanel.Show");
            Eq(FoldPolicy.ForMethod("EFT.UI.TasksPanel", "FilterSort"), TsbFeature.KeepTasks | TsbFeature.VirtualTasksList, "TasksPanel.FilterSort");
            Eq(FoldPolicy.ForMethod("UI.Tabs.TasksFilterManager", "Validate"), TsbFeature.VirtualTasksList, "TasksFilterManager.Validate");
            Eq(FoldPolicy.ForMethod("EFT.UI.Quests.MainQuestTabView", "Show"), TsbFeature.KeepTasks, "MainQuestTabView.Show");
            Eq(FoldPolicy.ForMethod("EFT.UI.ScrollRectNoDrag", "UpdateLayout"), TsbFeature.KeepTasks, "ScrollRectNoDrag.UpdateLayout");
            Eq(FoldPolicy.ForMethod("EFT.UI.ScrollRectNoDrag", "OnScroll"), TsbFeature.None, "ScrollRectNoDrag.OnScroll");
            Eq(FoldPolicy.ForMethod("EFT.UI.Quests.MainQuestLinkedItemsListView", "Show"), TsbFeature.KeepTasks, "MainQuestLinkedItemsListView.Show");
            Eq(FoldPolicy.ForMethod("EFT.UI.QuestObjectivesView", "StartCreateViewListOperation"), TsbFeature.KeepTasks, "QuestObjectivesView.StartCreateViewListOperation");
            Eq(FoldPolicy.ForMethod("EFT.UI.QuestObjectivesView", "Show"), TsbFeature.None, "QuestObjectivesView.Show");
            Eq(FoldPolicy.ForMethod("EFT.UI.NotesTaskDescriptionShort", "ClearRewardContainer"), TsbFeature.KeepTasks, "NotesTaskDescriptionShort.ClearRewardContainer");
            Eq(FoldPolicy.ForMethod("EFT.UI.NotesTaskDescriptionShort", "ShowRewardList"), TsbFeature.KeepTasks, "NotesTaskDescriptionShort.ShowRewardList");
    Eq(FoldPolicy.ForMethod("EFT.UI.NotesTaskDescriptionShort", "ShowInitialBlock"), TsbFeature.KeepTasks, "NotesTaskDescriptionShort.ShowInitialBlock");
            Eq(FoldPolicy.ForMethod("EFT.UI.QuestRewardList", "AddRewardView"), TsbFeature.KeepTasks, "QuestRewardList.AddRewardView");
            Eq(FoldPolicy.ForMethod("EFT.UI.QuestRewardList", "Init"), TsbFeature.None, "QuestRewardList.Init");
    Eq(FoldPolicy.ForMethod("EFT.UI.StatisticsSpawn", "SpawnStats"), TsbFeature.KeepPanels, "StatisticsSpawn.SpawnStats");
    Eq(FoldPolicy.ForMethod("EFT.UI.StatisticsSpawn", "CreateVerticalGroup"), TsbFeature.KeepPanels, "StatisticsSpawn.CreateVerticalGroup");
    Eq(FoldPolicy.ForMethod("EFT.UI.StatGroupView", "Show"), TsbFeature.KeepPanels, "StatGroupView.Show");
    Eq(FoldPolicy.ForMethod("EFT.UI.OverallScreen", "Show"), TsbFeature.KeepPanels, "OverallScreen.Show");
    Eq(FoldPolicy.ForMethod("EFT.UI.OverallScreen", "Close"), TsbFeature.KeepPanels, "OverallScreen.Close");
    True(FoldPolicy.HasTypeRule("EFT.UI.OverallScreen"), "HasTypeRule OverallScreen");
            True(FoldPolicy.HasTypeRule("EFT.UI.TasksPanel"), "HasTypeRule TasksPanel");
            True(FoldPolicy.HasTypeRule("UI.Tabs.TasksFilterManager"), "HasTypeRule TasksFilterManager");
            True(FoldPolicy.HasTypeRule("EFT.UI.Quests.MainQuestTabView"), "HasTypeRule MainQuestTabView");
            True(FoldPolicy.RequiresRaidReset(TsbFeature.KeepTasks), "Tasks keep fold should reset/tear down kept Tasks UI");
            True(!FoldPolicy.RequiresRaidReset(TsbFeature.VirtualTasksList), "Tasks virtualization fold must not reset raid UI");
            True(!FoldPolicy.BlocksDeferral(TsbFeature.KeepTasks), "Tasks keep must not block deferral");
            True(!FoldPolicy.BlocksDeferral(TsbFeature.VirtualTasksList), "Tasks virtualization must not block deferral");
        });

        Test("CameraManager.Blur folds only UI blur suppression", () =>
        {
            foreach (var mgr in new[] { "EFT.CameraControl.CameraManagerRs", "EFT.CameraControl.CameraManagerMono" })
            {
                Eq(FoldPolicy.ForMethod(mgr, "Blur"), TsbFeature.DisableUiBlur, mgr + ".Blur");
                Eq(FoldPolicy.ForMethod(mgr, "SetCamera"), TsbFeature.None, mgr + ".SetCamera");
                True(FoldPolicy.HasTypeRule(mgr), "HasTypeRule " + mgr);
            }
            const string blur = "RenderStackStructure.ImageEffects.InventoryBlurStructure.InventoryBlur";
            Eq(FoldPolicy.ForMethod(blur, "Enable"), TsbFeature.DisableUiBlur, "InventoryBlur.Enable");
            Eq(FoldPolicy.ForMethod(blur, "Disable"), TsbFeature.DisableUiBlur, "InventoryBlur.Disable");
            True(FoldPolicy.HasTypeRule(blur), "HasTypeRule InventoryBlur");
            True(!FoldPolicy.RequiresRaidReset(TsbFeature.DisableUiBlur), "UI blur fold must not reset raid UI");
            True(!FoldPolicy.BlocksDeferral(TsbFeature.DisableUiBlur), "UI blur fold must not block deferral");
        });
    }

    private static void QuietGateTests()
    {
        Test("Quiet gate: uncapped 150 fps frames pass under the 12 ms floor", () =>
        {
            var gate = new QuietFrameGate();
            bool quiet = false;
            for (int i = 0; i < 60; i++) quiet = gate.Sample(i, 6.7);
            True(quiet, "steady 6.7 ms frame should be quiet");
            True(Math.Abs(gate.BaselineMs - 6.7) < 0.001, "baseline 6.7, got " + gate.BaselineMs);
            True(Math.Abs(gate.ThresholdMs - 12.0) < 0.001, "threshold floor 12, got " + gate.ThresholdMs);
            True(gate.Sample(60, 13.0) == false, "13 ms frame exceeds the 12 ms floor");
        });

        Test("Quiet gate: 60 fps steady frames pass, missed-vsync frames skip with cooldown", () =>
        {
            var gate = new QuietFrameGate();
            bool quiet = false;
            for (int i = 0; i < 90; i++) quiet = gate.Sample(i, 16.667);
            True(quiet, "steady 60 fps frame should be quiet");
            True(Math.Abs(gate.ThresholdMs - 20.0) < 0.01, "60 fps threshold ~20 ms, got " + gate.ThresholdMs);
            True(!gate.Sample(90, 33.334), "missed vsync frame must not be quiet");
            True(!gate.Sample(91, 16.667), "first cooldown frame skipped");
            True(!gate.Sample(92, 16.667), "second cooldown frame skipped");
            True(gate.Sample(93, 16.667), "normal frame passes after cooldown");
        });

        Test("Quiet gate: 30 fps steady frames pass, missed-vsync frames skip", () =>
        {
            var gate = new QuietFrameGate();
            bool quiet = false;
            for (int i = 0; i < 40; i++) quiet = gate.Sample(i, 33.334);
            True(quiet, "steady 30 fps frame should be quiet");
            True(Math.Abs(gate.ThresholdMs - 40.0) < 0.01, "30 fps threshold ~40 ms, got " + gate.ThresholdMs);
            True(!gate.Sample(40, 66.668), "66 ms missed frame must not be quiet");
        });

        Test("Quiet gate: 120 fps steady frames pass under the floor", () =>
        {
            var gate = new QuietFrameGate();
            bool quiet = false;
            for (int i = 0; i < 60; i++) quiet = gate.Sample(i, 8.333);
            True(quiet, "8.33 ms frame should be quiet");
            True(Math.Abs(gate.ThresholdMs - 12.0) < 0.001, "120 fps threshold floor 12, got " + gate.ThresholdMs);
        });

        Test("Quiet gate: lone spikes do not raise the baseline", () =>
        {
            var gate = new QuietFrameGate();
            for (int i = 0; i < 120; i++) gate.Sample(i, 6.7);
            True(!gate.Sample(120, 45.0), "outlier frame is not quiet");
            for (int i = 121; i < 200; i++) gate.Sample(i, 6.7);
            True(Math.Abs(gate.BaselineMs - 6.7) < 0.001, "baseline stays ~6.7, got " + gate.BaselineMs);
            True(Math.Abs(gate.ThresholdMs - 12.0) < 0.001, "threshold stays 12, got " + gate.ThresholdMs);
        });

        Test("Quiet gate: baseline adapts to a sustained new frame regime", () =>
        {
            var gate = new QuietFrameGate();
            for (int i = 0; i < 300; i++) gate.Sample(i, 6.7);
            bool quiet = false;
            for (int i = 300; i < 700; i++) quiet = gate.Sample(i, 16.667);
            True(quiet, "sustained 60 fps frames should pass after the 2 s window adapts");
            True(Math.Abs(gate.BaselineMs - 16.667) < 0.01, "adapted baseline ~16.67, got " + gate.BaselineMs);
            True(gate.ThresholdMs > 19.9 && gate.ThresholdMs < 20.1, "adapted threshold ~20, got " + gate.ThresholdMs);
        });

        Test("Quiet gate: repeated sample calls for one frame are cached", () =>
        {
            var gate = new QuietFrameGate();
            bool first = gate.Sample(10, 6.7);
            long samples = gate.Samples;
            bool second = gate.Sample(10, 99.0);
            True(first == second, "same frame returns cached result");
            True(gate.Samples == samples, "same frame is not counted twice");
            True(Math.Abs(gate.FrameMs - 6.7) < 0.001, "same frame does not overwrite sample");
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
