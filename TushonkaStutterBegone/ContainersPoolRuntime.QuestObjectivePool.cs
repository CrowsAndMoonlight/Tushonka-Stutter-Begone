using Diz.Binding;
using EFT.Quests;
using EFT.UI;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;

/// <summary>
/// Side quest description objective-list pooling: QuestObjectivesView rebuilds its objective rows
/// via BindableViewList on every quest expansion, destroying and re-instantiating one
/// QuestObjectiveView per condition. TSB replaces StartCreateViewListOperation with an equivalent
/// plain ViewList built from pooled QuestObjectiveView rows (re-running the vanilla predicate/show
/// lambdas), subscribes to the same filtered condition list, and releases rows back to the pool
/// instead of destroying them. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private const int MaxObjectivePool = 48;
    private const int ObjectiveProgressiveThreshold = 8;
    private const int ObjectiveFillRowsPerFrame = 4;
    private const int MaxObjectiveFillJobs = 4;

    private static bool _objectivePoolHookOk;
    private static bool _questPrewarmWarmSubset;
    private static readonly Stack<QuestObjectiveView> ObjectiveViewPool = new();
    private static readonly Dictionary<IntPtr, ObjectiveListViewState> ObjectiveListStates = new();
    private static readonly List<ObjectiveFillJob> ObjectiveFillJobs = new();
    private static int _objectiveFillSerial;
    private static System.Action<QuestObjectiveView>? _objectiveReleaseManaged;
    private static Il2CppSystem.Action<QuestObjectiveView>? _objectiveReleaseNative;

    private sealed class ObjectiveFillJob
    {
        public ObjectiveListViewState? State;
        public List<Condition> Pending = new();
        public int Index;
        public int Serial;
        public int Total;
        public int EarliestFrame;
    }

    internal static void EnableObjectiveViewPool(bool hookOk)
    {
        _objectivePoolHookOk = hookOk;
        if (!hookOk)
        {
            try { DisposeAllObjectiveListStates(); } catch { }
            ClearObjectiveViewPools();
        }
    }

    private static void ClearObjectiveViewPools()
    {
        try { DisposeAllObjectiveListStates(); } catch { }
        while (ObjectiveViewPool.Count > 0)
        {
            var view = ObjectiveViewPool.Pop();
            try
            {
                if (view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero && view.gameObject != null)
                {
                    view.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(view.gameObject);
                }
            }
            catch { }
        }
        ObjectiveListStates.Clear();
        for (int i = 0; i < ObjectiveFillJobs.Count; i++)
        {
            var st = ObjectiveFillJobs[i].State;
            if (st != null) st.FillJob = null;
        }
        ObjectiveFillJobs.Clear();
    }

    internal static void DisposeObjectiveListStateFor(QuestObjectivesView? view)
    {
        if (view == null || view.Pointer == IntPtr.Zero) return;
        try
        {
            if (ObjectiveListStates.TryGetValue(view.Pointer, out var state))
                state.DisposeState();
        }
        catch { }
    }

    private static void DisposeAllObjectiveListStates()
    {
        if (ObjectiveListStates.Count == 0) return;
        List<ObjectiveListViewState> states;
        try { states = new List<ObjectiveListViewState>(ObjectiveListStates.Values); }
        catch { ObjectiveListStates.Clear(); return; }
        for (int i = 0; i < states.Count; i++)
        {
            try { states[i].DisposeState(); } catch { }
        }
        ObjectiveListStates.Clear();
    }

    private static Il2CppSystem.Action<QuestObjectiveView>? GetObjectiveReleaseNative()
    {
        if (_objectiveReleaseNative != null) return _objectiveReleaseNative;
        try
        {
            _objectiveReleaseManaged ??= ReleaseObjectiveView;
            _objectiveReleaseNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<QuestObjectiveView>>(_objectiveReleaseManaged);
        }
        catch (Exception ex) { LogError("quest-obj-delegate", ex); }
        return _objectiveReleaseNative;
    }

    private static QuestObjectiveView? PopPooledObjectiveView()
    {
        while (ObjectiveViewPool.Count > 0)
        {
            var pooled = ObjectiveViewPool.Pop();
            if (pooled == null || pooled.Pointer == IntPtr.Zero || pooled.m_CachedPtr == IntPtr.Zero) continue;
            try
            {
                if (pooled.gameObject == null) continue;
                if (!pooled.gameObject.activeSelf) pooled.gameObject.SetActive(true);
                return pooled;
            }
            catch { }
        }
        return null;
    }

    private static void ReleaseObjectiveView(QuestObjectiveView? view)
    {
        if (view == null) return;
        IntPtr ptr;
        try { ptr = view.Pointer; } catch { return; }
        if (ptr == IntPtr.Zero) return;
        try { view.Close(); } catch (Exception ex) { LogError("quest-obj-close", ex); }
        try
        {
            if (view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero
                && view.gameObject != null && view.gameObject.activeSelf)
                view.gameObject.SetActive(false);
        }
        catch { }

        bool canPool = _objectivePoolHookOk && !_worldEnding && FeatureAllowed(TsbFeature.KeepTasks);
        if (canPool && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero)
        {
            if (ObjectiveViewPool.Count < MaxObjectivePool)
            {
                ObjectiveViewPool.Push(view);
                return;
            }
        }
        try
        {
            if (view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero && view.gameObject != null)
                UnityEngine.Object.Destroy(view.gameObject);
        }
        catch { }
    }

    internal static bool ObjectiveStartOperationPrefix(QuestObjectivesView view, ConditionCollection? conditions,
        ref Il2CppSystem.Threading.Tasks.Task<ViewList<Condition, QuestObjectiveView>>? __result)
    {
        if (!_objectivePoolHookOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepTasks)) return true;
        if (view == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero || conditions == null) return true;
        try
        {
            var prefab = view._objectivePrefab;
            var container = view._container;
            if (prefab == null || prefab.Pointer == IntPtr.Zero || prefab.m_CachedPtr == IntPtr.Zero) return true;
            if (container == null || container.Pointer == IntPtr.Zero || container.m_CachedPtr == IntPtr.Zero) return true;
            var release = GetObjectiveReleaseNative();
            if (release == null) return true;
#if TSB_DIAG
            long phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long phaseOld = 0, phaseDelegates = 0, phaseBind = 0, phaseCtor = 0;
#endif

            // Dispose the previous list (its release callback recycles the rows).
            IntPtr viewKey = view.Pointer;
            ViewList<Condition, QuestObjectiveView>? oldList = null;
            try { oldList = view.ViewList; } catch { }
            if (ObjectiveListStates.TryGetValue(viewKey, out var oldState))
            {
                try { oldState.DisposeState(); } catch (Exception ex) { LogError("quest-obj-old-state", ex); }
            }
            else if (oldList != null && oldList.Pointer != IntPtr.Zero)
            {
                try { oldList.Dispose(); } catch (Exception ex) { LogError("quest-obj-old-list", ex); }
            }
            try { if (view.ViewList != null) view.ViewList = null!; } catch { }
#if TSB_DIAG
            phaseOld = System.Diagnostics.Stopwatch.GetTimestamp();
#endif

            var state = new ObjectiveListViewState(view, conditions, prefab, container);
            var predicateManaged = new System.Predicate<Condition>(state.Predicate);
            state.PredicateManaged = predicateManaged;
            state.PredicateNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<Condition>>(predicateManaged);
            var showManaged = new System.Action<Condition, QuestObjectiveView>(state.Show);
            state.ShowManaged = showManaged;
            state.ShowNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<Condition, QuestObjectiveView>>(showManaged);
            var factoryManaged = new System.Func<Condition, QuestObjectiveView>(state.CreateView);
            state.FactoryManaged = factoryManaged;
            state.FactoryNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Func<Condition, QuestObjectiveView>>(factoryManaged);
            if (state.PredicateNative == null || state.ShowNative == null || state.FactoryNative == null)
            {
                state.DisposeState();
                return true;
            }
#if TSB_DIAG
            phaseDelegates = System.Diagnostics.Stopwatch.GetTimestamp();
#endif

            var filtered = BindableExtensions.BindWhere<Condition>(conditions, state.PredicateNative);
            if (filtered == null) { state.DisposeState(); return true; }
            state.Filtered = filtered;
#if TSB_DIAG
            phaseBind = System.Diagnostics.Stopwatch.GetTimestamp();
#endif

            Il2CppSystem.Collections.Generic.IEnumerable<Condition> initialItems = filtered;
            List<Condition>? pendingConditions = null;
            int initialCount = 0;
            try
            {
                // Snapshot the filtered list once: small lists build synchronously as before, large
                // lists show the first ObjectiveProgressiveThreshold rows now and append the rest
                // over following frames (one layout rebuild per frame instead of a single huge one).
                var all = new Il2CppSystem.Collections.Generic.List<Condition>();
                var en = filtered.GetEnumerator();
                try
                {
                    while (en.MoveNext())
                    {
                        var c = en.Current;
                        if (c != null) all.Add(c);
                    }
                }
                finally { try { en.Dispose(); } catch { } }
                int total = all.Count;
                int immediate = total;
                if (_questPrewarmWarmSubset && total > 1) immediate = 1;
                else if (total > ObjectiveProgressiveThreshold) immediate = ObjectiveProgressiveThreshold;
                if (immediate >= total)
                {
                    initialItems = all;
                    initialCount = total;
                }
                else
                {
                    var initial = new Il2CppSystem.Collections.Generic.List<Condition>();
                    pendingConditions = new List<Condition>(total - immediate);
                    for (int i = 0; i < total; i++)
                    {
                        var c = all[i];
                        if (i < immediate) initial.Add(c);
                        else pendingConditions.Add(c);
                    }
                    initialItems = initial;
                    initialCount = immediate;
                }
            }
            catch { initialItems = filtered; pendingConditions = null; initialCount = 0; }

            var list = new ViewList<Condition, QuestObjectiveView>(initialItems, state.FactoryNative, container, state.ShowNative);
            if (list == null || list.Pointer == IntPtr.Zero) { state.DisposeState(); return true; }
#if TSB_DIAG
            phaseCtor = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            state.ViewList = list;
            try
            {
                list._destroyOnKill = false;
                list._releaseView = release;
            }
            catch (Exception ex) { LogError("quest-obj-config", ex); }

            state.Subscribe();
            state.InitCleanup();
            try
            {
                var ui = view.UI;
                if (ui != null && ui.Pointer != IntPtr.Zero && state.CleanupNative != null)
                    ui.AddDisposable(state.CleanupNative);
            }
            catch (Exception ex) { LogError("quest-obj-ui-add", ex); }

            ObjectiveListStates[viewKey] = state;
            if (pendingConditions != null && pendingConditions.Count > 0)
                EnqueueObjectiveFillJob(state, pendingConditions, initialCount);
            __result = Il2CppSystem.Threading.Tasks.Task.FromResult<ViewList<Condition, QuestObjectiveView>>(list);
#if TSB_DIAG
            ObjectiveDiagCount++;
            if (ObjectiveDiagCount <= 40)
            {
                long phaseEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                double ToMs(long a, long b) => (b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                LogNote("qpool", $"obj list built: pooled={state.PooledCount} fresh={state.FreshCount} poolLeft={ObjectiveViewPool.Count} ms[old={ToMs(phaseStart, phaseOld):F1} del={ToMs(phaseOld, phaseDelegates):F1} bind={ToMs(phaseDelegates, phaseBind):F1} ctor={ToMs(phaseBind, phaseCtor):F1} factory={state.CreateViewMs:F1} rest={ToMs(phaseCtor, phaseEnd):F1}] f={Time.frameCount}");
            }
#endif
            return false;
        }
        catch (Exception ex)
        {
            LogError("quest-obj-start", ex);
            return true;
        }
    }

    private static void EnqueueObjectiveFillJob(ObjectiveListViewState state, List<Condition> pending, int initialCount)
    {
        if (ObjectiveFillJobs.Count >= MaxObjectiveFillJobs)
        {
            var old = ObjectiveFillJobs[0];
            ObjectiveFillJobs.RemoveAt(0);
            try { old.State?.FlushPendingFill(); } catch { }
        }
        var job = new ObjectiveFillJob
        {
            State = state,
            Pending = pending,
            Index = 0,
            Serial = ++_objectiveFillSerial,
            Total = initialCount + pending.Count,
            EarliestFrame = Time.frameCount + 2,
        };
        state.FillJob = job;
        ObjectiveFillJobs.Add(job);
#if TSB_DIAG
        LogNote("qpool", $"obj fill queued: serial={job.Serial} immediate={initialCount} remaining={pending.Count} f={Time.frameCount}");
#endif
    }

    internal static void TickObjectiveFillJobs()
    {
        if (ObjectiveFillJobs.Count == 0) return;
        if (_worldEnding || !_objectivePoolHookOk || !FeatureAllowed(TsbFeature.KeepTasks))
        {
            for (int i = 0; i < ObjectiveFillJobs.Count; i++)
            {
                var st = ObjectiveFillJobs[i].State;
                if (st != null) st.FillJob = null;
            }
            ObjectiveFillJobs.Clear();
            return;
        }
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        double budget = _deferredItemViewBudgetMs;
        for (int ji = 0; ji < ObjectiveFillJobs.Count; )
        {
            var job = ObjectiveFillJobs[ji];
            var state = job.State;
            var list = state != null && !state.Disposed ? state.ViewList : null;
            bool remove = false;
            if (state == null || state.Disposed || list == null || list.Pointer == IntPtr.Zero || job.Index >= job.Pending.Count)
            {
                remove = true;
                if (state != null && ReferenceEquals(state.FillJob, job)) state.FillJob = null;
            }
            else
            {
                try
                {
                    if (Time.frameCount < job.EarliestFrame) { ji++; continue; }
                    bool visible = false;
                    try
                    {
                        var go = state.View != null ? state.View.gameObject : null;
                        visible = go != null && go.activeInHierarchy;
                    }
                    catch { }
                    if (visible)
                    {
                        int added = 0;
                        while (job.Index < job.Pending.Count && added < ObjectiveFillRowsPerFrame)
                        {
                            if (added > 0)
                            {
                                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                                if (elapsed >= budget) break;
                            }
                            var cond = job.Pending[job.Index++];
                            if (cond == null) continue;
#if TSB_DIAG
                            long rowStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                            list.Add(cond);
                            added++;
#if TSB_DIAG
                            ObjectiveFillRowDiagCount++;
                            if (ObjectiveFillRowDiagCount <= 120)
                            {
                                double rowMs = (System.Diagnostics.Stopwatch.GetTimestamp() - rowStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                                LogNote("qpool", $"obj fill row: serial={job.Serial} {job.Index}/{job.Pending.Count} {rowMs:F1} ms f={Time.frameCount}");
                            }
#endif
                        }
                    }
                    if (job.Index >= job.Pending.Count)
                    {
                        remove = true;
                        if (ReferenceEquals(state.FillJob, job)) state.FillJob = null;
#if TSB_DIAG
                        LogNote("qpool", $"obj fill done: serial={job.Serial} total={job.Total} f={Time.frameCount}");
#endif
                    }
                }
                catch (Exception ex)
                {
                    LogError("quest-obj-fill-step", ex);
                    remove = true;
                    if (ReferenceEquals(state.FillJob, job)) state.FillJob = null;
                }
            }
            if (remove) ObjectiveFillJobs.RemoveAt(ji);
            else ji++;
        }
    }

#if TSB_DIAG
    private static int ObjectiveDiagCount;
    private static int ObjectiveFillRowDiagCount;
#endif

    private sealed class ObjectiveListViewState
    {
        public readonly IntPtr Key;
        public readonly QuestObjectivesView View;
        public readonly QuestObjectiveView Prefab;
        public readonly RectTransform Container;
        public bool Disposed;
        public int PooledCount;
        public int FreshCount;
#if TSB_DIAG
        public double CreateViewMs;
#endif

        public QuestObjectivesView.__c__DisplayClass12_0? Display;
        public IBindableList<Condition>? Filtered;
        public ViewList<Condition, QuestObjectiveView>? ViewList;
        public ObjectiveFillJob? FillJob;

        public System.Predicate<Condition>? PredicateManaged;
        public Il2CppSystem.Predicate<Condition>? PredicateNative;
        public System.Action<Condition, QuestObjectiveView>? ShowManaged;
        public Il2CppSystem.Action<Condition, QuestObjectiveView>? ShowNative;
        public System.Func<Condition, QuestObjectiveView>? FactoryManaged;
        public Il2CppSystem.Func<Condition, QuestObjectiveView>? FactoryNative;

        public System.Action<Condition>? AddedManaged;
        public System.Action<Condition>? RemovedManaged;
        public System.Action<Il2CppSystem.Collections.Generic.IEnumerable<Condition>>? ItemsAddedManaged;
        public System.Action<Il2CppSystem.Collections.Generic.IEnumerable<Condition>>? ItemsRemovedManaged;
        public System.Action? AllRemovedManaged;
        public System.Action? CleanupManaged;
        public Il2CppSystem.Action? CleanupNative;
        private bool _subscribed;

        public ObjectiveListViewState(QuestObjectivesView view, ConditionCollection conditions, QuestObjectiveView prefab, RectTransform container)
        {
            Key = view.Pointer;
            View = view;
            Prefab = prefab;
            Container = container;
            try
            {
                Display = new QuestObjectivesView.__c__DisplayClass12_0();
                Display.conditions = conditions;
                Display.__4__this = view;
            }
            catch (Exception ex) { LogError("quest-obj-display", ex); }
        }

        public bool Predicate(Condition x)
        {
            try { return Display != null && Display._StartCreateViewListOperation_b__0(x); }
            catch { return false; }
        }

        public void Show(Condition condition, QuestObjectiveView view)
        {
#if TSB_DIAG
            long showStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try { Display?._StartCreateViewListOperation_b__1(condition, view); }
            catch (Exception ex) { LogError("quest-obj-show", ex); }
            double showMs = (System.Diagnostics.Stopwatch.GetTimestamp() - showStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (showMs >= 1.2)
            {
                string ctype = "?";
                string cid = "?";
                int childConds = -1;
                bool firstLevel = false;
                int hintLen = -1;
                try { ctype = condition.GetType().Name; } catch { }
                try { cid = condition.id.ToString(); } catch { }
                try { var ch = condition.ChildConditions; if (ch != null) childConds = ch.Count; } catch { }
                try { firstLevel = condition.FirstLevel; } catch { }
                try { var h = condition.FormattedHint; if (h != null) hintLen = h.Length; } catch { }
                LogNote("qpool", $"slow obj show {showMs:F1} ms cond={ctype} id={cid} childs={childConds} first={firstLevel} hintLen={hintLen} f={Time.frameCount}");
            }
#else
            try { Display?._StartCreateViewListOperation_b__1(condition, view); }
            catch (Exception ex) { LogError("quest-obj-show", ex); }
#endif
        }

        public QuestObjectiveView CreateView(Condition item)
        {
#if TSB_DIAG
            long startTs = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
#endif
            if (Disposed) return null!;
            var pooled = PopPooledObjectiveView();
            if (pooled != null)
            {
                PooledCount++;
                return pooled;
            }
            FreshCount++;
            try
            {
                if (Prefab == null || Prefab.Pointer == IntPtr.Zero || Prefab.m_CachedPtr == IntPtr.Zero) return null!;
                var fresh = UnityEngine.Object.Instantiate<QuestObjectiveView>(Prefab, Container, false);
                return fresh;
            }
            catch (Exception ex)
            {
                LogError("quest-obj-create", ex);
                return null!;
            }
#if TSB_DIAG
            }
            finally
            {
                CreateViewMs += (System.Diagnostics.Stopwatch.GetTimestamp() - startTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
#endif
        }

        public void Subscribe()
        {
            if (_subscribed || Filtered == null) return;
            try
            {
                AddedManaged = OnItemAdded;
                RemovedManaged = OnItemRemoved;
                ItemsAddedManaged = OnItemsAdded;
                ItemsRemovedManaged = OnItemsRemoved;
                AllRemovedManaged = OnAllItemsRemoved;
                Filtered.ItemAdded += AddedManaged;
                Filtered.ItemRemoved += RemovedManaged;
                Filtered.ItemsAdded += ItemsAddedManaged;
                Filtered.ItemsRemoved += ItemsRemovedManaged;
                Filtered.AllItemsRemoved += AllRemovedManaged;
                _subscribed = true;
            }
            catch (Exception ex) { LogError("quest-obj-subscribe", ex); }
        }

        private void Unsubscribe()
        {
            if (!_subscribed || Filtered == null) return;
            _subscribed = false;
            try
            {
                if (AddedManaged != null) Filtered.ItemAdded -= AddedManaged;
                if (RemovedManaged != null) Filtered.ItemRemoved -= RemovedManaged;
                if (ItemsAddedManaged != null) Filtered.ItemsAdded -= ItemsAddedManaged;
                if (ItemsRemovedManaged != null) Filtered.ItemsRemoved -= ItemsRemovedManaged;
                if (AllRemovedManaged != null) Filtered.AllItemsRemoved -= AllRemovedManaged;
            }
            catch (Exception ex) { LogError("quest-obj-unsubscribe", ex); }
        }

        public void FlushPendingFill()
        {
            var job = FillJob;
            if (job == null) return;
            FillJob = null;
            try { ObjectiveFillJobs.Remove(job); } catch { }
            if (Disposed || ViewList == null) return;
            try
            {
                for (; job.Index < job.Pending.Count; job.Index++)
                {
                    var item = job.Pending[job.Index];
                    if (item != null) ViewList.Add(item);
                }
            }
            catch (Exception ex) { LogError("quest-obj-fill-flush", ex); }
        }

        private void OnItemAdded(Condition item)
        {
            if (Disposed || ViewList == null) return;
            FlushPendingFill();
            try { ViewList.Add(item); } catch (Exception ex) { LogError("quest-obj-add", ex); }
        }

        private void OnItemRemoved(Condition item)
        {
            if (Disposed || ViewList == null) return;
            FlushPendingFill();
            try { ViewList.Remove(item); } catch (Exception ex) { LogError("quest-obj-remove", ex); }
        }

        private void OnItemsAdded(Il2CppSystem.Collections.Generic.IEnumerable<Condition>? items)
        {
            if (Disposed || ViewList == null || items == null) return;
            FlushPendingFill();
            try
            {
                var en = items.GetEnumerator();
                try
                {
                    while (en.MoveNext())
                    {
                        var item = en.Current;
                        if (item != null) ViewList.Add(item);
                    }
                }
                finally { try { en.Dispose(); } catch { } }
            }
            catch (Exception ex) { LogError("quest-obj-add-many", ex); }
        }

        private void OnItemsRemoved(Il2CppSystem.Collections.Generic.IEnumerable<Condition>? items)
        {
            if (Disposed || ViewList == null || items == null) return;
            FlushPendingFill();
            try
            {
                var en = items.GetEnumerator();
                try
                {
                    while (en.MoveNext())
                    {
                        var item = en.Current;
                        if (item != null) ViewList.Remove(item);
                    }
                }
                finally { try { en.Dispose(); } catch { } }
            }
            catch (Exception ex) { LogError("quest-obj-remove-many", ex); }
        }

        private void OnAllItemsRemoved()
        {
            if (Disposed || ViewList == null) return;
            var job = FillJob;
            if (job != null)
            {
                FillJob = null;
                try { ObjectiveFillJobs.Remove(job); } catch { }
            }
            try { ViewList.Clear(); } catch (Exception ex) { LogError("quest-obj-clear", ex); }
        }

        public void InitCleanup()
        {
            try
            {
                CleanupManaged = OnCleanup;
                CleanupNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Action>(CleanupManaged);
            }
            catch (Exception ex) { LogError("quest-obj-cleanup-init", ex); }
        }

        private void OnCleanup() => DisposeState();

        public void DisposeState()
        {
            if (Disposed) return;
            Disposed = true;
            var job = FillJob;
            FillJob = null;
            if (job != null)
            {
                try { ObjectiveFillJobs.Remove(job); } catch { }
            }
            Unsubscribe();
            try
            {
                var list = ViewList;
                if (list != null && list.Pointer != IntPtr.Zero) list.Dispose();
            }
            catch (Exception ex) { LogError("quest-obj-dispose", ex); }
            try
            {
                if (ObjectiveListStates.TryGetValue(Key, out var current) && ReferenceEquals(current, this))
                {
                    ObjectiveListStates.Remove(Key);
                    if (View != null && View.Pointer != IntPtr.Zero && View.m_CachedPtr != IntPtr.Zero)
                    {
                        var vl = View.ViewList;
                        if (vl != null && ViewList != null && vl.Pointer == ViewList.Pointer)
                            View.ViewList = null!;
                    }
                }
            }
            catch { }
        }
    }

#if TSB_DIAG
    private static string DiagDescribeUi(GameObject go)
    {
        var sb = new System.Text.StringBuilder(96);
        try { sb.Append(go.name); } catch { sb.Append('?'); }
        try { if (!go.activeSelf) sb.Append("[off]"); } catch { }
        try
        {
            var rt = go.transform.TryCast<RectTransform>();
            if (rt != null)
                sb.Append($" rt({rt.rect.width:F0}x{rt.rect.height:F0}) sd({rt.sizeDelta.x:F0},{rt.sizeDelta.y:F0})");
        }
        catch { }
        try
        {
            var v = go.GetComponent<VerticalLayoutGroup>();
            if (v != null)
                sb.Append($" VLG(sp={v.spacing:F1},pad={v.padding.left:F0},ccw={v.childControlWidth},cch={v.childControlHeight},few={v.childForceExpandWidth},feh={v.childForceExpandHeight})");
        }
        catch { }
        try
        {
            var h = go.GetComponent<HorizontalLayoutGroup>();
            if (h != null)
                sb.Append($" HLG(sp={h.spacing:F1},ccw={h.childControlWidth},cch={h.childControlHeight},few={h.childForceExpandWidth},feh={h.childForceExpandHeight})");
        }
        catch { }
        try
        {
            var cf = go.GetComponent<ContentSizeFitter>();
            if (cf != null) sb.Append($" CSF(h={cf.horizontalFit},v={cf.verticalFit})");
        }
        catch { }
        try
        {
            var le = go.GetComponent<LayoutElement>();
            if (le != null) sb.Append($" LE(minH={le.minHeight:F0},prefH={le.preferredHeight:F0},flexH={le.flexibleHeight:F0},ign={le.ignoreLayout})");
        }
        catch { }
        try
        {
            var tmp = go.GetComponent<TMPro.TMP_Text>();
            if (tmp != null) sb.Append($" TMP(len={tmp.text?.Length ?? -1},fs={tmp.fontSize:F1},wrap={tmp.enableWordWrapping},rich={tmp.richText})");
        }
        catch { }
        try
        {
            var sr = go.GetComponent<ScrollRect>();
            if (sr != null) sb.Append(" ScrollRect");
        }
        catch { }
        return sb.ToString();
    }

    private static void DiagDumpQuestUiTree(Transform start, string label, int upLevels, int downDepth)
    {
        if (start == null || start.Pointer == IntPtr.Zero) return;
        int budget = 90;
        LogNote("qpool", $"ui dump '{label}' f={Time.frameCount}");
        try
        {
            var chain = new List<Transform>(upLevels + 1);
            var cur = start;
            for (int i = 0; i <= upLevels && cur != null && cur.Pointer != IntPtr.Zero; i++)
            {
                chain.Add(cur);
                try { cur = cur.parent; } catch { break; }
            }
            for (int i = chain.Count - 1; i >= 0 && budget > 0; i--)
            {
                budget--;
                string prefix = i == chain.Count - 1 ? "@ " : "^ ";
                LogNote("qpool", " ui " + prefix + DiagDescribeUi(chain[i].gameObject));
            }
            DiagDumpUiChildren(start, 0, downDepth, ref budget);
        }
        catch (Exception ex) { LogError("diag-dump-ui", ex); }
    }

    private static void DiagDumpUiChildren(Transform t, int depth, int maxDepth, ref int budget)
    {
        if (t == null || depth > maxDepth) return;
        int cc = 0;
        try { cc = t.childCount; } catch { return; }
        int limit = Math.Min(cc, depth == 0 ? 30 : 8);
        for (int i = 0; i < limit && budget > 0; i++)
        {
            Transform? ch = null;
            try { ch = t.GetChild(i); } catch { continue; }
            if (ch == null || ch.Pointer == IntPtr.Zero) continue;
            budget--;
            string indent = new string(' ', depth * 2 + 2);
            LogNote("qpool", " ui " + indent + "- " + DiagDescribeUi(ch.gameObject));
            DiagDumpUiChildren(ch, depth + 1, maxDepth, ref budget);
        }
        if (cc > limit && budget > 0)
        {
            budget--;
            LogNote("qpool", $" ui   ... ({cc - limit} more)");
        }
    }
#endif
}
