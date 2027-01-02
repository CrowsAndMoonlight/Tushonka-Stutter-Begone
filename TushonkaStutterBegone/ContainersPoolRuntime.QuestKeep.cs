using EFT;
using EFT.InventoryLogic;
using EFT.Quests;
using EFT.UI;
using EFT.UI.Quests;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;

/// <summary>
/// Raid Tasks sub-tab keep-alive: the Story view (MainQuestTabView) and the Side/Daily quest panel
/// (TasksPanel) stay built off-canvas when the player switches Tasks sub-tabs, instead of EFT
/// closing and fully rebuilding the Story chapter/task/linked-item/note views or the quest list.
/// Their live quest subscriptions stay attached, so re-entering a sub-tab is a position restore and
/// a cheap ref refresh. Kept panels are flushed to vanilla Close on filter changes (Side <-> Daily),
/// surface teardown, compatibility fold and world reset. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private static bool _mainQuestHookOk;
    private static IntPtr _mqvKey;
    private static MainQuestTabView? _mqvRef;
    private static bool _mqvBuilt;
    private static bool _mqvKept;
    private static bool _mqvMoved;
    private static bool _mqvHidden;
    private static Vector3 _mqvHomeLocalPos;
    private static CanvasGroup? _mqvCanvasGroup;
    private static float _mqvSavedAlpha = 1f;
    private static bool _mqvSavedInteractable = true;
    private static bool _mqvSavedBlocksRaycasts = true;
    private static LayoutElement? _mqvLayoutElement;
    private static bool _mqvSavedIgnoreLayout;

    private static IntPtr _tpKey;
    private static TasksPanel? _tpRef;
    private static bool _tpBuilt;
    private static bool _tpKept;
    private static bool _tpMoved;
    private static bool _tpHidden;
    private static bool _tpDirtyOnShow;
    private static Vector3 _tpHomeLocalPos;
    private static CanvasGroup? _tpCanvasGroup;
    private static float _tpSavedAlpha = 1f;
    private static bool _tpSavedInteractable = true;
    private static bool _tpSavedBlocksRaycasts = true;
    private static LayoutElement? _tpLayoutElement;
    private static bool _tpSavedIgnoreLayout;
    private static IntPtr _tpFilterPtr;
#if TSB_DIAG
    private static int _diagMqvVanillaShows;
    private static int _diagMqvFastShows;
    private static int _diagMqvKeptCloses;
    private static int _diagTpVanillaShows;
    private static int _diagTpFastShows;
    private static int _diagTpKeptCloses;
#endif

    private static bool MainQuestKeepAllowed => TasksKeepAllowed && _mainQuestHookOk;

    internal static void NoteStoryNotesScrollUpdateLayout(ScrollRectNoDrag? scroll)
    {
        if (scroll == null || scroll.Pointer == IntPtr.Zero) return;
        if (!FeatureAllowed(TsbFeature.KeepTasks)) return;
        try
        {
            var view = _mqvRef;
            if (view == null || !IsMainQuestAlive(view)) return;
            var history = view._historyView;
            if (history == null || history.Pointer == IntPtr.Zero) return;
            var tracked = history._scroll;
            if (tracked == null || tracked.Pointer != scroll.Pointer) return;
            // MainQuestNotesListView.Show forces a full layout rebuild immediately before calling
            // _scroll.UpdateLayout(); ScrollRect.SetNormalizedPosition would otherwise call
            // Canvas.ForceUpdateCanvases again for no layout gain.
            if (!scroll.m_HasRebuiltLayout) scroll.m_HasRebuiltLayout = true;
        }
        catch { }
    }

    private static bool TasksPanelKeepAllowed
        => TasksKeepAllowed && _tasksVirtualHookOk && FeatureAllowed(TsbFeature.VirtualTasksList) && !_virtualTasksBroken;

    private static bool IsMainQuestAlive(MainQuestTabView? view)
        => view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero;

    private static bool TrackedTasksScreenAliveForTabs()
    {
        if (_worldEnding || _tasksScreenKey == IntPtr.Zero || !IsTrackedRaidScreenAlive()) return false;
        var tasks = _tasksScreenRef;
        return IsTasksAlive(tasks);
    }

    private static bool TrackedTasksScreenOpenForTabs()
    {
        if (_tasksKept || !TrackedTasksScreenAliveForTabs()) return false;
        try
        {
            var tasks = _tasksScreenRef;
            return tasks != null && tasks.gameObject != null && tasks.gameObject.activeSelf;
        }
        catch { return false; }
    }

    private static CanvasGroup? EnsureCanvasGroup(GameObject? go)
    {
        if (go == null) return null;
        try
        {
            var cg = go.GetComponent<CanvasGroup>();
            if (cg == null) cg = go.AddComponent<CanvasGroup>();
            return cg;
        }
        catch { return null; }
    }

    private static LayoutElement? EnsureLayoutElement(GameObject? go)
    {
        if (go == null) return null;
        try
        {
            var le = go.GetComponent<LayoutElement>();
            if (le == null) le = go.AddComponent<LayoutElement>();
            return le;
        }
        catch { return null; }
    }

    private static void HideMainQuestView(MainQuestTabView view)
    {
        if (view == null || view.gameObject == null) return;
        try
        {
            if (!_mqvMoved)
            {
                _mqvHomeLocalPos = view.transform.localPosition;
                view.transform.localPosition = _mqvHomeLocalPos + new Vector3(100000f, 0f, 0f);
                _mqvMoved = true;
            }
            if (!_mqvHidden)
            {
                var cg = _mqvCanvasGroup;
                if (!IsAliveComp(cg)) { cg = EnsureCanvasGroup(view.gameObject); _mqvCanvasGroup = cg; }
                if (IsAliveComp(cg))
                {
                    _mqvSavedAlpha = cg!.alpha;
                    _mqvSavedInteractable = cg.interactable;
                    _mqvSavedBlocksRaycasts = cg.blocksRaycasts;
                    cg.alpha = 0f;
                    cg.interactable = false;
                    cg.blocksRaycasts = false;
                }
                var le = _mqvLayoutElement;
                if (!IsAliveComp(le)) { le = EnsureLayoutElement(view.gameObject); _mqvLayoutElement = le; }
                if (IsAliveComp(le))
                {
                    _mqvSavedIgnoreLayout = le!.ignoreLayout;
                    le.ignoreLayout = true;
                }
                _mqvHidden = true;
            }
        }
        catch (Exception ex) { LogError("keep-mqv-hide", ex); }
    }

    private static void RestoreMainQuestView(MainQuestTabView? view)
    {
        try
        {
            if (view != null && IsMainQuestAlive(view))
            {
                if (_mqvMoved) view.transform.localPosition = _mqvHomeLocalPos;
                if (_mqvHidden)
                {
                    var cg = _mqvCanvasGroup;
                    if (IsAliveComp(cg))
                    {
                        cg!.alpha = _mqvSavedAlpha;
                        cg.interactable = _mqvSavedInteractable;
                        cg.blocksRaycasts = _mqvSavedBlocksRaycasts;
                    }
                    var le = _mqvLayoutElement;
                    if (IsAliveComp(le)) le!.ignoreLayout = _mqvSavedIgnoreLayout;
                }
            }
        }
        catch { }
        _mqvMoved = false;
        _mqvHidden = false;
    }

    private static void ClearMainQuestTracking(bool restore)
    {
        if (restore) RestoreMainQuestView(_mqvRef);
        _mqvKey = IntPtr.Zero;
        _mqvRef = null;
        _mqvBuilt = false;
        _mqvKept = false;
        _mqvMoved = false;
        _mqvHidden = false;
        _mqvHomeLocalPos = default;
        _mqvCanvasGroup = null;
        _mqvLayoutElement = null;
        _mqvSavedAlpha = 1f;
        _mqvSavedInteractable = true;
        _mqvSavedBlocksRaycasts = true;
        _mqvSavedIgnoreLayout = false;
    }

    private static void HideTasksPanel(TasksPanel panel)
    {
        if (panel == null || panel.gameObject == null) return;
        try
        {
            if (!_tpMoved)
            {
                _tpHomeLocalPos = panel.transform.localPosition;
                panel.transform.localPosition = _tpHomeLocalPos + new Vector3(100000f, 0f, 0f);
                _tpMoved = true;
            }
            if (!_tpHidden)
            {
                var cg = _tpCanvasGroup;
                if (!IsAliveComp(cg)) { cg = EnsureCanvasGroup(panel.gameObject); _tpCanvasGroup = cg; }
                if (IsAliveComp(cg))
                {
                    _tpSavedAlpha = cg!.alpha;
                    _tpSavedInteractable = cg.interactable;
                    _tpSavedBlocksRaycasts = cg.blocksRaycasts;
                    cg.alpha = 0f;
                    cg.interactable = false;
                    cg.blocksRaycasts = false;
                }
                var le = _tpLayoutElement;
                if (!IsAliveComp(le)) { le = EnsureLayoutElement(panel.gameObject); _tpLayoutElement = le; }
                if (IsAliveComp(le))
                {
                    _tpSavedIgnoreLayout = le!.ignoreLayout;
                    le.ignoreLayout = true;
                }
                _tpHidden = true;
            }
        }
        catch (Exception ex) { LogError("keep-tp-hide", ex); }
    }

    private static void RestoreTasksPanelView(TasksPanel? panel)
    {
        try
        {
            if (panel != null && IsTasksPanelAlive(panel))
            {
                if (_tpMoved) panel.transform.localPosition = _tpHomeLocalPos;
                if (_tpHidden)
                {
                    var cg = _tpCanvasGroup;
                    if (IsAliveComp(cg))
                    {
                        cg!.alpha = _tpSavedAlpha;
                        cg.interactable = _tpSavedInteractable;
                        cg.blocksRaycasts = _tpSavedBlocksRaycasts;
                    }
                    var le = _tpLayoutElement;
                    if (IsAliveComp(le)) le!.ignoreLayout = _tpSavedIgnoreLayout;
                }
            }
        }
        catch { }
        _tpMoved = false;
        _tpHidden = false;
    }

    private static void ClearTasksPanelTracking(bool restore)
    {
        if (restore) RestoreTasksPanelView(_tpRef);
        _tpKey = IntPtr.Zero;
        _tpRef = null;
        _tpBuilt = false;
        _tpKept = false;
        _tpMoved = false;
        _tpHidden = false;
        _tpDirtyOnShow = false;
        _tpHomeLocalPos = default;
        _tpCanvasGroup = null;
        _tpLayoutElement = null;
        _tpSavedAlpha = 1f;
        _tpSavedInteractable = true;
        _tpSavedBlocksRaycasts = true;
        _tpSavedIgnoreLayout = false;
        _tpFilterPtr = IntPtr.Zero;
    }

    internal static void ClearQuestTabTracking()
    {
        ClearMainQuestTracking(true);
        ClearTasksPanelTracking(true);
    }

    /// <summary>
    /// Vanilla-closes a kept quest sub-view (used on filter change, compatibility fold and reset) so
    /// the panel returns to the vanilla closed state before a fresh Show. Tracking is cleared first so
    /// TSB's own Close hook lets the vanilla close run.
    /// </summary>
    private static void FlushKeptTasksPanel(string reason)
    {
        var panel = _tpRef;
        bool wasKept = _tpKept;
        RestoreTasksPanelView(panel);
        ClearTasksPanelTracking(false);
        if (!wasKept || _worldEnding || panel == null || !IsTasksPanelAlive(panel)) return;
        try
        {
            if (panel.gameObject != null && panel.gameObject.activeSelf) panel.Close();
        }
        catch (Exception ex)
        {
            LogError("keep-tp-flush-" + reason, ex);
        }
    }

    private static bool TryKeepMainQuestViewOnClose(UIElement element)
    {
        if (_mqvKey == IntPtr.Zero || element.Pointer != _mqvKey) return false;
        try
        {
            var view = _mqvRef;
            if (!MainQuestKeepAllowed || !_mqvBuilt || !IsMainQuestAlive(view))
            {
                ClearMainQuestTracking(true);
                return false;
            }
            if (!TrackedTasksScreenOpenForTabs())
            {
                ClearMainQuestTracking(true);
                return false;
            }
            if (_mqvKept) return true;
            if (view!.gameObject == null || !view.gameObject.activeSelf)
            {
                ClearMainQuestTracking(true);
                return false;
            }
            HideMainQuestView(view);
            _mqvKept = true;
#if TSB_DIAG
            _diagMqvKeptCloses++;
#endif
            LogOnce("keep-tasks-mqv-close", "keep-alive: MainQuestTabView.Close skipped (sub-tab hidden off-canvas, UI kept)");
            return true;
        }
        catch (Exception ex)
        {
            LogError("keep-mqv-close", ex);
            ClearMainQuestTracking(true);
            return false;
        }
    }

    private static bool TryKeepTasksPanelOnClose(UIElement element)
    {
        if (_tpKey == IntPtr.Zero || element.Pointer != _tpKey) return false;
        try
        {
            var panel = _tpRef;
            if (!TasksPanelKeepAllowed || !_tpBuilt || !IsTasksPanelAlive(panel))
            {
                ClearTasksPanelTracking(true);
                return false;
            }
            if (!TrackedTasksScreenOpenForTabs())
            {
                ClearTasksPanelTracking(true);
                return false;
            }
            if (_tpKept) return true;
            if (panel!.gameObject == null || !panel.gameObject.activeSelf)
            {
                ClearTasksPanelTracking(true);
                return false;
            }
            HideTasksPanel(panel);
            _tpKept = true;
#if TSB_DIAG
            _diagTpKeptCloses++;
#endif
            LogOnce("keep-tasks-panel-close", "keep-alive: TasksPanel.Close skipped (sub-tab hidden off-canvas, UI kept)");
            return true;
        }
        catch (Exception ex)
        {
            LogError("keep-tp-close", ex);
            ClearTasksPanelTracking(true);
            return false;
        }
    }

    /// <summary>UIElement.Close prefix hook: keep the Tasks Story view and Side/Daily panel alive across sub-tab switches.</summary>
    internal static bool TryKeepQuestSubViewOnClose(UIElement? element)
    {
        if (_worldEnding || element == null || element.Pointer == IntPtr.Zero) return false;
        if (TryKeepMainQuestViewOnClose(element)) return true;
        if (TryKeepTasksPanelOnClose(element)) return true;
        return false;
    }

    internal static bool TryFastShowKeptTasksPanel(TasksPanel? panel, Il2CppSystem.Func<Quest, bool>? filter)
    {
        if (panel == null || panel.Pointer == IntPtr.Zero) return false;
        if (_tpKey == IntPtr.Zero || panel.Pointer != _tpKey || !_tpBuilt || !_tpKept) return false;
        try
        {
            if (!TasksPanelKeepAllowed || !TrackedTasksScreenOpenForTabs() || _tpRef == null || !IsTasksPanelAlive(_tpRef))
            {
                FlushKeptTasksPanel("fast-show-disallowed");
                return false;
            }
            IntPtr newFilter = filter != null ? filter.Pointer : IntPtr.Zero;
            if (newFilter != _tpFilterPtr)
            {
                FlushKeptTasksPanel("filter-changed");
                return false;
            }
            if (_tpMoved || _tpHidden) RestoreTasksPanelView(panel);
            _tpKept = false;
            if (panel.gameObject != null && !panel.gameObject.activeSelf) panel.gameObject.SetActive(true);
            _tpDirtyOnShow = true; // always refresh filter/sort/visibility on a kept fast-show
            if (_tpDirtyOnShow)
            {
                _tpDirtyOnShow = false;
                try { panel.FilterSort(); }
                catch (Exception ex) { LogError("keep-tp-sort", ex); }
            }
#if TSB_DIAG
            _diagTpFastShows++;
#endif
            LogOnce("keep-tasks-panel-show", "keep-alive: TasksPanel.Show skipped (sub-tab quest list restored on-canvas)");
            return true;
        }
        catch (Exception ex)
        {
            LogError("keep-tp-show", ex);
            FlushKeptTasksPanel("fast-show-error");
            return false;
        }
    }

    internal static void TrackTasksPanelShowFinished(TasksPanel? panel, Il2CppSystem.Func<Quest, bool>? filter)
    {
        if (_worldEnding || panel == null || panel.Pointer == IntPtr.Zero) return;
        if (!TrackedTasksScreenAliveForTabs()) return;
        try
        {
            var tasks = _tasksScreenRef;
            var owned = tasks != null ? tasks._tasksPanel : null;
            if (owned == null || owned.Pointer != panel.Pointer) return;
            if (!TasksPanelKeepAllowed)
            {
                if (_tpKey == panel.Pointer) ClearTasksPanelTracking(true);
                return;
            }
            if (_tpKey != panel.Pointer)
            {
                ClearTasksPanelTracking(true);
                _tpKey = panel.Pointer;
                _tpRef = panel;
            }
            if (_tpMoved || _tpHidden || _tpKept) RestoreTasksPanelView(panel);
            _tpBuilt = true;
            _tpKept = false;
            _tpMoved = false;
            _tpHidden = false;
            _tpDirtyOnShow = false;
            _tpFilterPtr = filter != null ? filter.Pointer : IntPtr.Zero;
#if TSB_DIAG
            _diagTpVanillaShows++;
#endif
        }
        catch (Exception ex) { LogError("keep-tp-track", ex); }
    }

    internal static bool MainQuestTabShowPrefix(
        MainQuestTabView __instance,
        QuestController questController,
        InventoryController? itemController,
        IImageLoader imageLoader,
        bool showUnread,
        InventoryScreen.InventoryScreenController screenController,
        ItemContext sourceContext)
    {
        if (_worldEnding || __instance == null || __instance.Pointer == IntPtr.Zero) return true;
        try
        {
            IntPtr key = __instance.Pointer;
            if (!MainQuestKeepAllowed || !TrackedTasksScreenAliveForTabs())
            {
                if (key == _mqvKey) ClearMainQuestTracking(true);
                return true;
            }
            bool owned = false;
            try
            {
                var tasks = _tasksScreenRef;
                var view = tasks != null ? tasks._mainQuestView : null;
                owned = tasks != null && tasks.Pointer == _tasksScreenKey && view != null && view.Pointer == key;
            }
            catch { }
            if (!owned)
            {
                if (key == _mqvKey) ClearMainQuestTracking(true);
                return true;
            }
            if (_mqvKey != key)
            {
                ClearMainQuestTracking(true);
                _mqvKey = key;
                _mqvRef = __instance;
                _mqvBuilt = false;
                _mqvKept = false;
                _mqvMoved = false;
                _mqvHomeLocalPos = default;
                return true;
            }
            _mqvRef = __instance;
            if (!_mqvBuilt || !_mqvKept) return true;
            if (__instance.gameObject == null)
            {
                ClearMainQuestTracking(true);
                return true;
            }
            if (_mqvMoved || _mqvHidden) RestoreMainQuestView(__instance);
            _mqvKept = false;
            __instance._questController = questController;
            if (itemController != null) __instance._inventoryController = itemController;
            try { __instance._imageLoader = imageLoader; } catch { }
            __instance._showUnread = showUnread;
            if (screenController != null) __instance._screenController = screenController;
            if (sourceContext != null) __instance._sourceContext = sourceContext;
#if TSB_DIAG
            _diagMqvFastShows++;
#endif
            LogOnce("keep-tasks-mqv-show", "keep-alive: MainQuestTabView.Show skipped (sub-tab restored on-canvas)");
            return false;
        }
        catch (Exception ex)
        {
            LogError("keep-mqv-show", ex);
            ClearMainQuestTracking(true);
            return true;
        }
    }

    internal static void MainQuestTabShowPostfix(MainQuestTabView? __instance, bool __runOriginal)
    {
        if (!__runOriginal || _worldEnding || __instance == null || __instance.Pointer == IntPtr.Zero) return;
        try
        {
            IntPtr key = __instance.Pointer;
            if (!MainQuestKeepAllowed || !TrackedTasksScreenAliveForTabs())
            {
                if (key == _mqvKey) ClearMainQuestTracking(true);
                return;
            }
            bool owned = false;
            try
            {
                var tasks = _tasksScreenRef;
                var view = tasks != null ? tasks._mainQuestView : null;
                owned = tasks != null && tasks.Pointer == _tasksScreenKey && view != null && view.Pointer == key;
            }
            catch { }
            if (!owned) return;
            try { if (__instance._selectedChapter == null) return; } catch { }
            if (_mqvKey != key)
            {
                ClearMainQuestTracking(true);
                _mqvKey = key;
                _mqvRef = __instance;
            }
            if (_mqvMoved || _mqvHidden || _mqvKept) RestoreMainQuestView(__instance);
            _mqvBuilt = true;
            _mqvKept = false;
            _mqvMoved = false;
            _mqvHidden = false;
#if TSB_DIAG
            _diagMqvVanillaShows++;
#endif
        }
        catch (Exception ex) { LogError("keep-mqv-track", ex); }
    }
}
