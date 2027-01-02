using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using EFT;
using EFT.InventoryLogic;
using EFT.Notes;
using EFT.Quests;
using EFT.UI;
using EFT.UI.Quests;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Raid InventoryScreen Tasks tab keep-alive: TasksScreen.Close (UIElement.Close) is replaced by an
/// off-canvas move on tab switches while the raid inventory screen stays open, and the next
/// TasksScreen.Show is fast-shown by restoring the kept hierarchy and refreshing only the transient
/// selection/blocked state plus TasksPanel.FilterSort (the NotesTask views keep updating through their
/// live quest subscriptions). Vanilla full Show still runs for the first open, non-raid screens,
/// inventory close/flush and world/reset teardown. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private static IntPtr _tasksScreenKey;
    private static TasksScreen? _tasksScreenRef;
    private static bool _tasksKeepHookOk;
    private static bool _tasksBuilt;
    private static bool _tasksKept;
    private static bool _tasksMoved;
    private static Vector3 _tasksHomeLocalPos;
#if TSB_DIAG
    private static long _diagTasksShowStartTs;
    private static int _diagTasksVanillaShows;
    private static int _diagTasksFastShows;
    private static int _diagTasksKeptCloses;
#endif

    internal static void EnableTasksKeep(bool enabled, bool mainQuestHookOk)
    {
        _tasksKeepHookOk = enabled;
        _mainQuestHookOk = mainQuestHookOk;
    }

    private static bool TasksKeepAllowed => FeatureAllowed(TsbFeature.KeepTasks) && _tasksKeepHookOk;

    private static bool IsTasksAlive(TasksScreen? tasks)
        => tasks != null && tasks.Pointer != IntPtr.Zero && tasks.m_CachedPtr != IntPtr.Zero;

    private static void RestoreTasksPositionIfNeeded()
    {
        if (!_tasksMoved) return;
        var tasks = _tasksScreenRef;
        try
        {
            if (IsTasksAlive(tasks)) tasks!.transform.localPosition = _tasksHomeLocalPos;
        }
        catch { }
        _tasksMoved = false;
    }

    private static void ClearTasksTracking()
    {
        ClearQuestTabTracking();
        _tasksScreenKey = IntPtr.Zero;
        _tasksScreenRef = null;
        _tasksBuilt = false;
        _tasksKept = false;
        _tasksMoved = false;
        _tasksHomeLocalPos = default;
    }

    private static void ClearTasksTrackingRestorePos()
    {
        RestoreTasksPositionIfNeeded();
        ClearTasksTracking();
    }

    /// <summary>
    /// Vanilla-close the tracked TasksScreen (disposes its UI/views and deactivates the root) and clear
    /// tracking. Used on kept-screen flush, screen retrack and world/compat/circuit-breaker reset.
    /// </summary>
    private static void TearDownTasksScreen(string reason)
    {
        var tasks = _tasksScreenRef;
        bool had = _tasksScreenKey != IntPtr.Zero || _tasksBuilt || _tasksKept || _tasksMoved;
        if (!had) return;
        RestoreTasksPositionIfNeeded();
        ClearTasksTracking();
        try { DisposeVirtualTasksList("tasks-teardown"); } catch (Exception ex) { LogError("tasks-teardown-vt", ex); }
        if (IsTasksAlive(tasks))
        {
            try { tasks!.Close(); }
            catch (Exception ex) { LogError("tasks-teardown-" + reason, ex); }
            try { if (tasks!.gameObject != null && tasks.gameObject.activeSelf) tasks.gameObject.SetActive(false); }
            catch { }
        }
        // Views belonging to the torn-down TasksScreen are closed now: release prewarm/pool state so a
        // later tracked TasksScreen instance starts clean.
        try { VirtualTasksList.ClearQuestPoolsForTeardown(); } catch (Exception ex) { LogError("tasks-teardown-pools", ex); }
        LogNote("keep-tasks", $"TasksScreen torn down ({reason})");
    }

    internal static bool TasksShowPrefix(
        TasksScreen __instance,
        InventoryController? inventoryController,
        QuestController? questController,
        IEftSession session,
        NotesManager? notesManager,
        InventoryScreen.InventoryScreenController? screenController,
        ItemContext? sourceContext,
        out bool __state)
    {
        __state = false;
        if (_worldEnding || __instance == null || __instance.Pointer == IntPtr.Zero) return true;
#if TSB_DIAG
        long startTs = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            IntPtr key = __instance.Pointer;
            bool inRaid = false;
            InventoryScreen? screen = null;
            try
            {
                if (screenController != null)
                {
                    inRaid = screenController.InRaid;
                    screen = screenController.Screen;
                }
            }
            catch { }

            bool trackedRaid = inRaid && screen != null && _screenKey != IntPtr.Zero
                && screen.Pointer == _screenKey && IsTrackedRaidScreenAlive();
            if (!trackedRaid)
            {
                if (key == _tasksScreenKey) ClearTasksTrackingRestorePos();
                return true;
            }

            if (!TasksKeepAllowed || ErrorsTripped(GuardFeature.TasksShow))
            {
                if (key == _tasksScreenKey) ClearTasksTrackingRestorePos();
                return true;
            }

            if (_tasksScreenKey != key)
            {
                TearDownTasksScreen("new-instance");
                _tasksScreenKey = key;
                _tasksScreenRef = __instance;
                _tasksBuilt = false;
                _tasksKept = false;
                _tasksMoved = false;
                _tasksHomeLocalPos = default;
#if TSB_DIAG
                _diagTasksShowStartTs = startTs;
#endif
                return true;
            }

            _tasksScreenRef = __instance;
            if (!IsTasksAlive(__instance) || !_tasksBuilt || !_tasksKept)
            {
#if TSB_DIAG
                _diagTasksShowStartTs = startTs;
#endif
                return true;
            }

            if (!__instance.gameObject.activeSelf)
            {
                ClearTasksTrackingRestorePos();
#if TSB_DIAG
                _diagTasksShowStartTs = startTs;
#endif
                return true;
            }

            // Fast-show: restore the kept hierarchy on-canvas and refresh only transient state.
            if (_tasksMoved)
            {
                try { __instance.transform.localPosition = _tasksHomeLocalPos; }
                catch (Exception ex) { LogError("tasks-show-move", ex); }
                _tasksMoved = false;
            }
            _tasksKept = false;

            if (inventoryController != null) __instance._inventoryController = inventoryController;
            if (questController != null) __instance._questController = questController;
            if (notesManager != null) __instance._notesManager = notesManager;
            if (screenController != null) __instance._screenController = screenController;
            if (sourceContext != null) __instance._sourceContext = sourceContext;
            try { __instance._session = session; } catch { }

            // Vanilla Show clears the selected quest-item transfer selection first.
            try { __instance.QuestItemSelectedHandler(null); }
            catch (Exception ex) { LogError("tasks-show-select", ex); }

            try
            {
                bool blocked = false;
                try { blocked = screenController != null && screenController.IsInventoryBlocked; } catch { }
                __instance._isInventoryBlocked = blocked;
                var blocker = __instance._inventoryBlocker;
                if (blocker != null && blocker.Pointer != IntPtr.Zero && blocker.activeSelf != blocked) blocker.SetActive(blocked);
            }
            catch (Exception ex) { LogError("tasks-show-blocked", ex); }

            // Quest rows stay subscribed to live quest updates; refresh filtering/sorting/visibility.
            try
            {
                var panel = __instance._tasksPanel;
                if (panel != null && panel.Pointer != IntPtr.Zero)
                {
                    if (inventoryController != null) panel._inventoryController = inventoryController;
                    if (questController != null) panel._questController = questController;
                    if (session != null) panel._session = session;
                    // A kept-off-canvas panel (Story/Daily active while Tasks was closed) is refreshed
                    // lazily on its next fast-show so reopening the inventory on Story stays cheap.
                    if (_tpKept && _tpKey == panel.Pointer) _tpDirtyOnShow = true;
                    else panel.FilterSort();
                }
            }
            catch (Exception ex) { LogError("tasks-show-refresh", ex); }

            try
            {
                var mainView = __instance._mainQuestView;
                if (mainView != null && mainView.Pointer != IntPtr.Zero)
                {
                    if (inventoryController != null) mainView._inventoryController = inventoryController;
                    if (questController != null) mainView._questController = questController;
                    if (screenController != null) mainView._screenController = screenController;
                    if (sourceContext != null) mainView._sourceContext = sourceContext;
                }
            }
            catch (Exception ex) { LogError("tasks-show-mainview", ex); }

#if TSB_DIAG
            _diagTasksFastShows++;
            double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - startTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogOnce("keep-tasks-show", $"keep-alive: TasksScreen.Show skipped (tab restored on-canvas, fast-show {elapsed:F2} ms)");
#else
            LogOnce("keep-tasks-show", "keep-alive: TasksScreen.Show skipped (tab restored on-canvas)");
#endif
            __state = true;
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.TasksShow, ex);
            __state = false;
            return true;
        }
    }

    internal static void OnTasksShowFinished(TasksScreen? tasks)
    {
        if (_worldEnding || tasks == null || tasks.Pointer == IntPtr.Zero) return;
        try
        {
            if (tasks.Pointer != _tasksScreenKey) return;
            if (!IsTrackedRaidScreenAlive()) return;
            _tasksBuilt = true;
            _tasksKept = false;
            _tasksMoved = false;
            try { ScheduleQuestPrewarm(tasks); } catch { }
#if TSB_DIAG
            _diagTasksVanillaShows++;
            double elapsed = _diagTasksShowStartTs != 0
                ? (System.Diagnostics.Stopwatch.GetTimestamp() - _diagTasksShowStartTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
                : 0.0;
            LogNote("keep-tasks", $"TasksScreen.Show built (vanilla) in {elapsed:F1} ms f={Time.frameCount}");
#endif
        }
        catch (Exception ex)
        {
            LogError("tasks-show-post", ex);
        }
    }

    /// <summary>UIElement.Close prefix hook. Keeps the raid TasksScreen alive off-canvas across tab switches.</summary>
    internal static bool TryKeepTasksOnClose(UIElement? element)
    {
        if (_worldEnding || element == null || element.Pointer == IntPtr.Zero) return false;
        if (_tasksScreenKey == IntPtr.Zero || element.Pointer != _tasksScreenKey) return false;
        try
        {
            var tasks = _tasksScreenRef;
            if (!TasksKeepAllowed || ErrorsTripped(GuardFeature.TasksClose) || !IsTasksAlive(tasks) || !_tasksBuilt)
            {
                ClearTasksTrackingRestorePos();
                return false;
            }
            // Keep the Tasks tab built across inventory close/reopen (the InventoryScreen root itself is
            // kept active off-canvas by TSB's screen-hide hook) as well as across tab switches.
            // Explicit teardown (kept-screen flush, retrack, reset, world end) clears the tracked key
            // before calling vanilla Close, so those paths still dispose the tab UI.
            if (_screenKept || !IsTrackedRaidScreenAlive())
            {
                ClearTasksTrackingRestorePos();
                return false;
            }
            if (_screenRef == null || !_screenRef.gameObject.activeSelf)
            {
                ClearTasksTrackingRestorePos();
                return false;
            }
            if (_tasksKept) return true; // duplicate close while hidden
            if (!tasks!.gameObject.activeSelf)
            {
                ClearTasksTrackingRestorePos();
                return false;
            }
            if (!_tasksMoved)
            {
                var tr = tasks.transform;
                _tasksHomeLocalPos = tr.localPosition;
                tr.localPosition = _tasksHomeLocalPos + new Vector3(100000f, 0f, 0f);
                _tasksMoved = true;
            }
            _tasksKept = true;
#if TSB_DIAG
            _diagTasksKeptCloses++;
#endif
            LogOnce("keep-tasks-close", "keep-alive: TasksScreen.Close skipped (tab hidden off-canvas, UI kept)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.TasksClose, ex);
            return false;
        }
    }
}
