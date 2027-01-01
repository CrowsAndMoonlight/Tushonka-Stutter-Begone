using System.Reflection;
using EFT;
using EFT.Achievements;
using EFT.CameraControl;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Notes;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Health;
using EFT.UI.Insurance;
using EFT.UI.Quests;
using EFT.Counters;
using EFT.UI.Screens;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Declarative table of every Harmony hook TSB installs. Each entry resolves its target, applies
/// TSB's prefix/postfix/finalizer and records its status under a stable name (also used by the
/// diagnostic build and the feature gates).
/// </summary>
internal static class HookRegistry
{
    internal const string PrepareRepairHook = "GridView.PrepareItems repair";
    internal const string GetActiveSelfHook = "GameObject.get_activeSelf";
    internal const string DisableUiBlurRsHook = "CameraManagerRs.Blur";
    internal const string DisableUiBlurMonoHook = "CameraManagerMono.Blur";
    internal const string TasksShowHook = "TasksScreen.Show";
    internal const string MainQuestTabShowHook = "MainQuestTabView.Show";
    internal const string NotesScrollUpdateLayoutHook = "ScrollRectNoDrag.UpdateLayout";
    internal const string LinkedItemsShowHook = "MainQuestLinkedItemsListView.Show(links)";
    internal const string ObjectiveTemplateHook = "QuestObjectivesView.StartCreateViewListOperation";
    internal const string RewardClearHook = "NotesTaskDescriptionShort.ClearRewardContainer";
    internal const string RewardShowListHook = "NotesTaskDescriptionShort.ShowRewardList";
    internal const string RewardAddHook = "QuestRewardList.AddRewardView";
    internal const string RewardInitialBlockHook = "NotesTaskDescriptionShort.ShowInitialBlock<Quest>";
    internal const string StatisticsSpawnHook = "StatisticsSpawn.SpawnStats";
    internal const string StatisticsCreateVerticalGroupHook = "StatisticsSpawn.CreateVerticalGroup";
    internal const string StatGroupViewShowHook = "StatGroupView.Show";
    internal const string OverallScreenShowHook = "OverallScreen.Show";
    internal const string OverallScreenCloseHook = "OverallScreen.Close";
    internal const string TasksPanelShowHook = "TasksPanel.Show";
    internal const string TasksFilterValidateHook = "TasksFilterManager.Validate";
    internal const string TasksFilterSortHook = "TasksPanel.FilterSort";
    internal const string TasksSortHook = "TasksPanel.Sort";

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
        // Lifecycle / event hooks (drive the fixes and diagnostics).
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
        // Raid inventory Tasks tab keep-alive: first open builds vanilla; switching away is hidden
        // off-canvas (UI left alive) and the next Show is fast-shown (restored + FilterSort only).
        new(TasksShowHook,
            () => AccessTools.Method(typeof(TasksScreen), "Show", new[]
            {
                typeof(InventoryController), typeof(QuestController), typeof(IEftSession), typeof(NotesManager),
                typeof(InventoryScreen.InventoryScreenController), typeof(ItemContext),
            }),
            prefix: nameof(Patches.TasksShowPrefix),
            postfix: nameof(Patches.TasksShowPostfix),
            useDefaultFinalizer: false),
        // Raid Tasks Story sub-tab keep-alive: MainQuestTabView is moved off-canvas when switching to
        // Side/Daily and fast-shown (position restore + ref refresh) instead of rebuilding chapters.
        new(MainQuestTabShowHook,
            () => AccessTools.Method(typeof(MainQuestTabView), "Show", new[]
            {
                typeof(QuestController), typeof(InventoryController), typeof(EFT.IImageLoader), typeof(bool),
                typeof(InventoryScreen.InventoryScreenController), typeof(ItemContext),
            }),
            prefix: nameof(Patches.MainQuestTabShowPrefix),
            postfix: nameof(Patches.MainQuestTabShowPostfix),
            useDefaultFinalizer: false),
        // Story chapter history: MainQuestNotesListView.Show force-rebuilds layout right before
        // _scroll.UpdateLayout(); mark that layout rebuilt so ScrollRect skips a redundant
        // Canvas.ForceUpdateCanvases pass on the chapter click frame.
        new(NotesScrollUpdateLayoutHook,
            () => AccessTools.Method(typeof(ScrollRectNoDrag), "UpdateLayout"),
            prefix: nameof(Patches.NotesScrollUpdateLayoutPrefix),
            useDefaultFinalizer: false),
        // Story linked-items list: pool MainQuestLinkedItemView instances instead of destroying and
        // re-instantiating one per link on every chapter click (public Show subscriptions still run).
        new(LinkedItemsShowHook,
            () => AccessTools.Method(typeof(MainQuestLinkedItemsListView), "Show", new[]
            {
                typeof(Il2CppSystem.Collections.Generic.IEnumerable<QuestNoteLink>), typeof(IChaptersViewController),
            }),
            prefix: nameof(Patches.LinkedItemsShowPrefix),
            useDefaultFinalizer: false),
        // Side quest objectives: replace StartCreateViewListOperation with a plain ViewList built
        // from pooled QuestObjectiveView rows (vanilla predicate/show lambdas, same bindable filter).
        new(ObjectiveTemplateHook,
            () => AccessTools.Method(typeof(QuestObjectivesView), "StartCreateViewListOperation"),
            prefix: nameof(Patches.ObjectiveStartPrefix),
            useDefaultFinalizer: false),
        // Side quest rewards: harvest live reward views before ClearRewardContainer destroys the
        // reward list and reuse pooled reward views from QuestRewardList.AddRewardView.
        new(RewardClearHook,
            () => AccessTools.Method(typeof(NotesTaskDescriptionShort), "ClearRewardContainer"),
            prefix: nameof(Patches.RewardClearPrefix),
            useDefaultFinalizer: false),
        new(RewardShowListHook,
            () => AccessTools.Method(typeof(NotesTaskDescriptionShort), "ShowRewardList"),
            prefix: nameof(Patches.RewardShowListPrefix),
            useDefaultFinalizer: false),
        new(RewardAddHook,
            () => AccessTools.Method(typeof(QuestRewardList), "AddRewardView"),
            prefix: nameof(Patches.RewardAddPrefix),
            useDefaultFinalizer: false),
        // Vanilla initial-rewards list (ShowInitialBlock) is cleared with DestroyAllChildren instead
        // of ClearRewardContainer and instantiates a fresh QuestRewardList each time; replace it with
        // pooled list/views reuse (falls back to vanilla when no pooled list is available).
        new(RewardInitialBlockHook,
            () => ResolveQuestShowInitialBlock(),
            prefix: nameof(Patches.RewardInitialBlockPrefix),
            useDefaultFinalizer: false),
        // Inventory Overall tab: park/reuse the spawned stats layout across OverallScreen Show/toggles
        // instead of destroying and rebuilding it asynchronously on every switch.
        new(StatisticsSpawnHook,
            () => AccessTools.Method(typeof(StatisticsSpawn), "SpawnStats"),
            prefix: nameof(Patches.StatsSpawnPrefix),
            useDefaultFinalizer: false),
        new(StatisticsCreateVerticalGroupHook,
            () => AccessTools.Method(typeof(StatisticsSpawn), "CreateVerticalGroup"),
            postfix: nameof(Patches.StatsCreateVerticalGroupPostfix),
            useDefaultFinalizer: false),
        new(StatGroupViewShowHook,
            () => AccessTools.Method(typeof(StatGroupView), "Show"),
            prefix: nameof(Patches.StatGroupShowPrefix),
            useDefaultFinalizer: false),
        new(OverallScreenShowHook,
            () => AccessTools.Method(typeof(OverallScreen), "Show", new[]
            {
                typeof(Profile), typeof(IEftSession), typeof(Il2CppReferenceArray<Profile>),
                typeof(CountersCollection), typeof(InventoryController), typeof(bool), typeof(bool)
            }),
            prefix: nameof(Patches.OverallScreenShowPrefix),
            useDefaultFinalizer: false),
        new(OverallScreenCloseHook,
            () => AccessTools.Method(typeof(OverallScreen), "Close"),
            prefix: nameof(Patches.OverallScreenClosePrefix),
            useDefaultFinalizer: false),
        // Raid Tasks sub-tab quest list virtualization (Side/Daily): TasksPanel.Show captures its
        // quest list right after TasksFilterManager.Validate, builds an empty native ViewList, and
        // the virtual list creates/reuses only viewport rows; FilterSort/Sort drive the virtual order.
        new(TasksPanelShowHook,
            () => AccessTools.Method(typeof(TasksPanel), "Show", new[] { typeof(Il2CppSystem.Func<Quest, bool>) }),
            prefix: nameof(Patches.TasksPanelShowVirtualPrefix),
            postfix: nameof(Patches.TasksPanelShowVirtualPostfix),
            useDefaultFinalizer: false),
        new(TasksFilterValidateHook,
            () => AccessTools.Method(typeof(UI.Tabs.TasksFilterManager), "Validate"),
            postfix: nameof(Patches.TasksFilterValidatePostfix),
            useDefaultFinalizer: false),
        new(TasksFilterSortHook,
            () => AccessTools.Method(typeof(TasksPanel), "FilterSort"),
            prefix: nameof(Patches.TasksPanelFilterSortPrefix),
            useDefaultFinalizer: false),
        new(TasksSortHook,
            () => AccessTools.Method(typeof(TasksPanel), "Sort", new[] { typeof(Il2CppSystem.Collections.Generic.IComparer<Quest>), typeof(bool) }),
            prefix: nameof(Patches.TasksPanelSortPrefix),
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
        // Inventory/UI background blur: CameraManager.Blur(true, t) turns on RenderStack's InventoryBlur
        // image effect (CameraManagerRs inlines InventoryBlur.Enable, so patching Enable never runs).
        // Skip the enable call on both camera managers so the blur pass never turns on.
        new(DisableUiBlurRsHook,
            () => AccessTools.Method(typeof(CameraManagerRs), "Blur", new[] { typeof(bool), typeof(float) }),
            prefix: nameof(Patches.CameraManagerBlurPrefix),
            useDefaultFinalizer: false),
        new(DisableUiBlurMonoHook,
            () => AccessTools.Method(typeof(CameraManagerMono), "Blur", new[] { typeof(bool), typeof(float) }),
            prefix: nameof(Patches.CameraManagerBlurPrefix),
            useDefaultFinalizer: false),
        new(GetActiveSelfHook,
            () => typeof(GameObject).GetMethod("get_activeSelf", Type.EmptyTypes),
            prefix: nameof(Patches.GetActiveSelfPrefix),
            useDefaultFinalizer: false),
    };

    private static MethodBase? ResolveQuestShowInitialBlock()
    {
        var methods = typeof(NotesTaskDescriptionShort).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        for (int i = 0; i < methods.Length; i++)
        {
            var m = methods[i];
            if (m.Name == "ShowInitialBlock" && m.IsGenericMethodDefinition)
                return m.MakeGenericMethod(typeof(Quest));
        }
        return null;
    }

    /// <summary>
    /// Applies every hook in <see cref="Hooks"/> and returns the per-hook status map ("ok" or an error).
    /// A failed hook never aborts the others; the feature gates decide what stays enabled.
    /// </summary>
    internal static Dictionary<string, string> ApplyAll(Harmony harmony)    {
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
            if (spec.Finalizer != null)
                harmony.Patch(target, finalizer: new HarmonyMethod(AccessTools.Method(typeof(Patches), spec.Finalizer)));
            else
                harmony.Patch(target, prefix: prefixMethod, postfix: postfixMethod);
            CompatGuard.RegisterTarget(target);
            statuses[spec.Name] = "ok";
        }
        catch (Exception ex)
        {
            statuses[spec.Name] = $"patch_failed: {ex.GetType().Name}: {ex.Message}";
        }
    }
}
