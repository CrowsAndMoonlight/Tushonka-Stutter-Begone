using Diz.Binding;
using EFT.Quests;
using EFT.UI;
using EFT.UI.Quests;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;

/// <summary>
/// Idle prewarm for the raid Tasks tab: after TasksScreen is first built, quietly clones and
/// activates/hides a batch of QuestObjectiveView rows, a couple of QuestRewardList instances and a
/// small set of each reward prefab view into the pools, within a small per-frame budget. This moves
/// the one-time cold cost (clone + first Awake/OnEnable) of the first Side task expansion off the
/// click frame. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private const int QuestPrewarmObjectiveTarget = MaxObjectivePool;
    private const int QuestPrewarmRewardListTarget = 2;

    private static bool _questPrewarmScheduled;
    private static int _questPrewarmStep;
    private static int _questPrewarmRetries;
    private static int _questPrewarmStartFrame;
    private static int _questPrewarmObjectiveLeft;
    private static int _questPrewarmListLeft;
    private static int _questPrewarmItemLeft;
    private static int _questPrewarmStatLeft;
    private static int _questPrewarmTraderLeft;
    private static int _questPrewarmCommonLeft;
    private static int _questPrewarmStashLeft;
    private static int _questPrewarmQuestLeft;
    private static int _questPrewarmCustomLeft;
    private static int _questPrewarmUnknownLeft;
    private static GameObject? _questPrewarmRoot;
    private static QuestObjectiveView? _questPrewarmObjectiveTemplate;
    private static GameObject? _questPrewarmRewardListPrefab;
    private static QuestRewardList? _questPrewarmTemplateList;

    private static void ScheduleQuestPrewarm(TasksScreen? tasks)
    {
        if (tasks == null || tasks.Pointer == IntPtr.Zero) return;
        if (!_prewarmEnabled || !FeatureAllowed(TsbFeature.Prewarm) || !FeatureAllowed(TsbFeature.KeepTasks)) return;
        if (_questPrewarmScheduled) return;
        _questPrewarmScheduled = true;
        _questPrewarmStep = 0;
        _questPrewarmRetries = 0;
        _questPrewarmStartFrame = Time.frameCount;
        _questPrewarmObjectiveLeft = QuestPrewarmObjectiveTarget;
        _questPrewarmListLeft = QuestPrewarmRewardListTarget;
        _questPrewarmItemLeft = 10;
        _questPrewarmStatLeft = 8;
        _questPrewarmTraderLeft = 2;
        _questPrewarmCommonLeft = 3;
        _questPrewarmStashLeft = 2;
        _questPrewarmQuestLeft = 2;
        _questPrewarmCustomLeft = 2;
        _questPrewarmUnknownLeft = 2;
        _questPrewarmObjectiveTemplate = null;
        _questPrewarmRewardListPrefab = null;
        _questPrewarmTemplateList = null;
#if TSB_DIAG
        LogNote("quest-prewarm", $"scheduled f={Time.frameCount}");
#endif
    }

    private static void ResetQuestPrewarm()
    {
        _questPrewarmScheduled = false;
        _questPrewarmStep = 0;
        _questPrewarmObjectiveTemplate = null;
        _questPrewarmRewardListPrefab = null;
        _questPrewarmTemplateList = null;
        try
        {
            if (_questPrewarmRoot != null && _questPrewarmRoot.Pointer != IntPtr.Zero && _questPrewarmRoot.m_CachedPtr != IntPtr.Zero)
                UnityEngine.Object.Destroy(_questPrewarmRoot);
        }
        catch { }
        _questPrewarmRoot = null;
    }

    private static GameObject? EnsureQuestPrewarmRoot()
    {
        if (_questPrewarmRoot != null && _questPrewarmRoot.Pointer != IntPtr.Zero && _questPrewarmRoot.m_CachedPtr != IntPtr.Zero)
            return _questPrewarmRoot;
        var tasks = _tasksScreenRef;
        if (tasks == null || tasks.Pointer == IntPtr.Zero || tasks.m_CachedPtr == IntPtr.Zero) return null;
        try
        {
            // Active, invisible, off-screen root under the Tasks screen so first-time Awake/OnEnable
            // (TMP/material setup) can run during prewarm while staying off-canvas.
            var go = new GameObject("TSB_QuestPrewarmPool",
                new Il2CppReferenceArray<Il2CppSystem.Type>(new[]
                {
                    Il2CppType.Of<RectTransform>(),
                    Il2CppType.Of<CanvasGroup>(),
                    Il2CppType.Of<LayoutElement>(),
                }));
            go.transform.SetParent(tasks.transform, false);
            var rect = go.transform.TryCast<RectTransform>();
            if (rect != null)
            {
                rect.anchoredPosition = new Vector2(-100000f, -100000f);
                rect.sizeDelta = new Vector2(1f, 1f);
            }
            var cg = go.GetComponent<CanvasGroup>();
            if (cg != null)
            {
                cg.alpha = 0f;
                cg.interactable = false;
                cg.blocksRaycasts = false;
            }
            var le = go.GetComponent<LayoutElement>();
            if (le != null) le.ignoreLayout = true;
            go.SetActive(true);
            _questPrewarmRoot = go;
            return go;
        }
        catch (Exception ex)
        {
            LogError("quest-prewarm-root", ex);
            return null;
        }
    }

    private static bool WarmActivateThenDeactivate(GameObject? go)
    {
        if (!IsAliveUnity(go)) return false;
        try
        {
            if (!go!.activeSelf) go.SetActive(true);
            if (go.activeSelf) go.SetActive(false);
            return true;
        }
        catch (Exception ex)
        {
            LogError("quest-prewarm-activate", ex);
            try { if (go != null && go.Pointer != IntPtr.Zero && go.m_CachedPtr != IntPtr.Zero && go.activeSelf) go.SetActive(false); } catch { }
            return false;
        }
    }

    private static bool _questRuntimeWarmDone;

    private static int _questRuntimeWarmFailures;

    private static bool WarmPredicate(Condition x) => false;
    private static void WarmShow(Condition condition, QuestObjectiveView view) { }
    private static QuestObjectiveView WarmFactory(Condition item) => null!;
    private static GameObject? _questWarmTempView;
    private static int _questPrewarmWarmStage;
    private static QuestObjectiveView WarmPrewarmFactory(Condition item)
    {
        try
        {
            var go = _questWarmTempView;
            if (go == null || go.Pointer == IntPtr.Zero || go.m_CachedPtr == IntPtr.Zero) return null!;
            return go.GetComponent<QuestObjectiveView>();
        }
        catch { return null!; }
    }

    /// <summary>
    /// Prewarm one item through a real ViewList&lt;Condition,QuestObjectiveView&gt; and call the
    /// generic NotesTaskDescriptionShort helpers on a hidden NotesTask row so first-time generic
    /// metadata/TMP setup does not land on the first expansion click.
    /// </summary>
    private static bool QuestPrewarmWarmStage(GameObject root)
    {
        int stage = _questPrewarmWarmStage++;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (stage == 0)
            {
                var template = _questPrewarmObjectiveTemplate;
                if (IsAliveUnity(template))
                {
                    var temp = UnityEngine.Object.Instantiate<QuestObjectiveView>(template!, root.transform, false);
                    if (temp != null && temp.Pointer != IntPtr.Zero && temp.m_CachedPtr != IntPtr.Zero)
                    {
                        if (!temp.gameObject.activeSelf) temp.gameObject.SetActive(true);
                        _questWarmTempView = temp.gameObject;
                        var factoryManaged = new System.Func<Condition, QuestObjectiveView>(WarmPrewarmFactory);
                        var factoryNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Func<Condition, QuestObjectiveView>>(factoryManaged);
                        var showManaged = new System.Action<Condition, QuestObjectiveView>(WarmShow);
                        var showNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<Condition, QuestObjectiveView>>(showManaged);
                        if (factoryNative != null && showNative != null)
                        {
                            var items = new Il2CppSystem.Collections.Generic.List<Condition>();
                            items.Add(new Condition());
                            var list = new ViewList<Condition, QuestObjectiveView>(items, factoryNative, root.transform, showNative);
                            if (list != null && list.Pointer != IntPtr.Zero)
                            {
                                try { list._destroyOnKill = true; list.Dispose(); } catch { }
                            }
                        }
                        if (temp != null && temp.Pointer != IntPtr.Zero && temp.m_CachedPtr != IntPtr.Zero)
                        {
                            try { UnityEngine.Object.Destroy(temp.gameObject); } catch { }
                        }
                        _questWarmTempView = null;
                    }
                }
            }
            else
            {
                var tasks = _tasksScreenRef;
                TasksPanel? panel = null;
                try { panel = tasks != null ? tasks._tasksPanel : null; } catch { }
                NotesTask? row = null;
                NotesTaskDescriptionShort? desc = null;
                Quest? quest = null;
                if (panel != null && panel.Pointer != IntPtr.Zero && panel.m_CachedPtr != IntPtr.Zero)
                {
                    try
                    {
                        var content = panel._notesTaskContent;
                        if (content != null)
                        {
                            int cc = content.childCount;
                            int bestScore = int.MaxValue;
                            for (int i = 0; i < cc; i++)
                            {
                                var ch = content.GetChild(i);
                                if (ch == null) continue;
                                var nt = ch.GetComponent<NotesTask>();
                                if (nt == null) continue;
                                var q = nt._quest;
                                var d = nt._taskDescription;
                                if (q == null || d == null) continue;
                                bool active = false;
                                try { active = d.gameObject != null && d.gameObject.activeInHierarchy; } catch { }
                                if (active) continue;
                                int score = 500;
                                try
                                {
                                    int s = 0;
                                    var conds = q.Conditions;
                                    if (conds != null)
                                    {
                                        foreach (var pair in conds)
                                        {
                                            var col = pair.Value;
                                            if (col != null) s += col.Count;
                                        }
                                    }
                                    var rewards = q.Rewards;
                                    if (rewards != null)
                                    {
                                        foreach (var pair in rewards)
                                        {
                                            var list = pair.Value;
                                            if (list != null) s += list.Count * 2;
                                        }
                                    }
                                    score = s;
                                }
                                catch { }
                                if (score < bestScore)
                                {
                                    bestScore = score;
                                    row = nt; desc = d; quest = q;
                                    if (bestScore == 0) break;
                                }
                            }
                        }
                    }
                    catch { }
                }
                if (desc != null && quest != null)
                {
                    try
                    {
                        switch (stage)
                        {
                            case 1: desc.HasRewardsContent<Quest>(quest); break;
                            case 2: desc.HasRewards<Quest>(quest, (EQuestStatus)0); break;
                            case 3: NotesTaskDescriptionShort.GetRewardsInfo<Quest>(quest); break;
                            case 4: desc.ShowInitialBlock<Quest>(quest, false); break;
                            case 5: desc.ShowRewardsBlock<Quest>(quest, false); break;
                            case 6:
                                try
                                {
                                    var qc = row!._questController;
                                    var sess = row._session;
                                    if (qc != null && sess != null)
                                    {
                                        _questPrewarmWarmSubset = true;
#if TSB_DIAG
                                        DiagQuestProbes.ForceGate = true;
#endif
                                        try { desc.ShowDescription<Quest>(quest, qc, sess); }
                                        catch { throw; }
                                        finally
                                        {
                                            _questPrewarmWarmSubset = false;
#if TSB_DIAG
                                            DiagQuestProbes.ForceGate = false;
#endif
                                        }
                                        // Return the warmed rows/list to the pools so the first real open reuses them.
                                        try
                                        {
                                            var ov = desc._objectivesView;
                                            if (ov != null) DisposeObjectiveListStateFor(ov.TryCast<QuestObjectivesView>());
                                        }
                                        catch { }
                                        try { if (desc._rewardsContainer != null) HarvestRewardContainer(desc._rewardsContainer); } catch { }
                                        try { if (desc._rewardsInfoContainer != null) HarvestRewardContainer(desc._rewardsInfoContainer); } catch { }
                                        try { if (desc._initialsContainer != null) HarvestRewardContainer(desc._initialsContainer); } catch { }
                                    }
                                }
                                catch (Exception ex) { LogError("quest-warm-desc", ex); }
                                break;
                        }
                    }
                    catch (Exception ex) { LogError("quest-warm-stage-call", ex); }
                }
            }
        }
        catch (Exception ex) { LogError("quest-warm-stage", ex); }
#if TSB_DIAG
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        LogNote("quest-prewarm", $"warm stage {stage} {ms:F1} ms f={Time.frameCount}");
#endif
        if (_questPrewarmWarmStage >= 7)
        {
            _questPrewarmWarmStage = 0;
            return false;
        }
        return true;
    }

    /// <summary>
    /// One-time warmup of the generic quest-objective plumbing (BindableExtensions.BindWhere,
    /// ViewList&lt;Condition,QuestObjectiveView&gt; ctor and delegate conversion). Runs during the
    /// deploy window so first-time IL2CPP class/metadata initialization never lands on the first
    /// task-expansion click.
    /// </summary>
    private static void TickQuestRuntimeWarm()
    {
        if (_questRuntimeWarmDone) return;
        if (_worldEnding || !_prewarmEnabled || !FeatureAllowed(TsbFeature.Prewarm) || !FeatureAllowed(TsbFeature.KeepTasks)) return;
        if (!_deployWindowActive && (_tasksBuilt || !BackgroundQuiet)) return;
        try
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            var conditions = new ConditionCollection();
            var predicateManaged = new System.Predicate<Condition>(WarmPredicate);
            var predicateNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<Condition>>(predicateManaged);
            if (predicateNative != null)
            {
                try { BindableExtensions.BindWhere<Condition>(conditions, predicateNative); } catch { }
            }
            var showManaged = new System.Action<Condition, QuestObjectiveView>(WarmShow);
            var showNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<Condition, QuestObjectiveView>>(showManaged);
            var factoryManaged = new System.Func<Condition, QuestObjectiveView>(WarmFactory);
            var factoryNative = DelegateSupport.ConvertDelegate<Il2CppSystem.Func<Condition, QuestObjectiveView>>(factoryManaged);
            GameObject? temp = null;
            try
            {
                temp = new GameObject("TSB_QuestWarm",
                    new Il2CppReferenceArray<Il2CppSystem.Type>(new[] { Il2CppType.Of<RectTransform>() }));
                UnityEngine.Object.DontDestroyOnLoad(temp);
                temp.SetActive(false);
                if (showNative != null && factoryNative != null)
                {
                    var empty = new Il2CppSystem.Collections.Generic.List<Condition>();
                    var list = new ViewList<Condition, QuestObjectiveView>(empty, factoryNative, temp.transform, showNative);
                    if (list != null && list.Pointer != IntPtr.Zero) list.Dispose();
                }
            }
            catch (Exception ex) { LogError("quest-warm-viewlist", ex); }
            finally
            {
                try { if (temp != null && temp.Pointer != IntPtr.Zero && temp.m_CachedPtr != IntPtr.Zero) UnityEngine.Object.Destroy(temp); } catch { }
            }
            _questRuntimeWarmDone = true;
#if TSB_DIAG
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("quest-prewarm", $"runtime warm done in {ms:F1} ms f={Time.frameCount}");
#endif
        }
        catch (Exception ex)
        {
            LogError("quest-warm", ex);
            _questRuntimeWarmFailures++;
            if (_questRuntimeWarmFailures >= 5) _questRuntimeWarmDone = true;
        }
    }

    private static void TickQuestPrewarm()
    {
        if (!_questPrewarmScheduled) return;
        if (_worldEnding || !_prewarmEnabled || !FeatureAllowed(TsbFeature.Prewarm) || !FeatureAllowed(TsbFeature.KeepTasks))
        {
            ResetQuestPrewarm();
            return;
        }
        if (!BackgroundQuiet) return;
        if (PendingClose.Count > 0 || DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0 || ParkedKills.Count > 0) return;
        if (Time.frameCount <= _urgentCloseUntilFrame) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        double budget = _deferredItemViewBudgetMs;
        try
        {
            bool progressed = QuestPrewarmStep();
            while (progressed && _questPrewarmScheduled)
            {
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (elapsed >= budget) break;
                progressed = QuestPrewarmStep();
            }
        }
        catch (Exception ex)
        {
            LogError("quest-prewarm", ex);
            _questPrewarmRetries++;
            if (_questPrewarmRetries > 120) ResetQuestPrewarm();
        }
    }

    private static bool QuestPrewarmRetry(string reason)
    {
        _questPrewarmRetries++;
#if TSB_DIAG
        if (_questPrewarmRetries <= 5)
            LogNote("quest-prewarm", $"retry {_questPrewarmRetries}: {reason} f={Time.frameCount}");
#endif
        if (_questPrewarmRetries > 600)
        {
#if TSB_DIAG
            LogNote("quest-prewarm", $"quest prewarm skipped ({reason})");
#endif
            _questPrewarmScheduled = false;
        }
        return false;
    }

    private static bool QuestPrewarmStep()
    {
        if (_questPrewarmStep == 0)
        {
            var tasks = _tasksScreenRef;
            if (!IsTasksAlive(tasks)) return QuestPrewarmRetry("tasks-not-alive");
            TasksPanel? panel = null;
            try { panel = tasks!._tasksPanel; } catch { }
            if (panel == null || panel.Pointer == IntPtr.Zero || panel.m_CachedPtr == IntPtr.Zero)
                return QuestPrewarmRetry("panel-missing");
            NotesTaskDescriptionShort? desc = null;
            try { desc = panel._description; } catch { }
            if (desc == null || desc.Pointer == IntPtr.Zero || desc.m_CachedPtr == IntPtr.Zero)
            {
                try
                {
                    var rowTemplate = panel._notesTaskTemplate;
                    if (rowTemplate != null) desc = rowTemplate._taskDescription;
                }
                catch { }
            }
            if (desc == null || desc.Pointer == IntPtr.Zero || desc.m_CachedPtr == IntPtr.Zero)
                return QuestPrewarmRetry("description-missing");
            QuestObjectivesView? objectivesView = null;
            try
            {
                var view = desc._objectivesView;
                if (view != null) objectivesView = view.TryCast<QuestObjectivesView>();
            }
            catch { }
            if (objectivesView == null || objectivesView.Pointer == IntPtr.Zero || objectivesView.m_CachedPtr == IntPtr.Zero)
                return QuestPrewarmRetry("objectives-view-missing");
            var objectiveTemplate = objectivesView._objectivePrefab;
            var rewardListPrefab = desc._rewardListPrefab;
            if (!IsAliveUnity(objectiveTemplate) || !IsAliveUnity(rewardListPrefab))
                return QuestPrewarmRetry("templates-missing");
            _questPrewarmObjectiveTemplate = objectiveTemplate;
            _questPrewarmRewardListPrefab = rewardListPrefab;
            _questPrewarmStep = 1;
            _questPrewarmWarmStage = 0;
            return true;
        }

        var root = EnsureQuestPrewarmRoot();
        if (root == null) return QuestPrewarmRetry("root");

        if (_questPrewarmStep == 1)
        {
            if (_questPrewarmObjectiveLeft <= 0) { _questPrewarmStep = 2; return true; }
            var template = _questPrewarmObjectiveTemplate;
            if (!IsAliveUnity(template))
            {
                _questPrewarmObjectiveLeft = 0;
                _questPrewarmStep = 2;
                return true;
            }
            try
            {
                if (ObjectiveViewPool.Count < MaxObjectivePool)
                {
                    var view = UnityEngine.Object.Instantiate<QuestObjectiveView>(template!, root.transform, false);
                    if (view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero)
                    {
                        WarmActivateThenDeactivate(view.gameObject);
                        ObjectiveViewPool.Push(view);
                    }
                }
            }
            catch (Exception ex) { LogError("quest-prewarm-obj", ex); }
            _questPrewarmObjectiveLeft--;
            if (_questPrewarmObjectiveLeft <= 0) _questPrewarmStep = 2;
            return true;
        }

        if (_questPrewarmStep == 2)
        {
            var prefab = _questPrewarmRewardListPrefab;
            if (!IsAliveUnity(prefab)) { _questPrewarmStep = 3; return true; }
            QuestRewardList? comp = null;
            try { comp = prefab!.GetComponent<QuestRewardList>(); } catch { }
            if (!IsAliveUnity(comp)) { _questPrewarmStep = 3; return true; }
            try
            {
                var list = UnityEngine.Object.Instantiate<QuestRewardList>(comp!, root.transform, false);
                if (list != null && list.Pointer != IntPtr.Zero && list.m_CachedPtr != IntPtr.Zero)
                {
                    WarmActivateThenDeactivate(list.gameObject);
                    _questPrewarmTemplateList = list;
                }
            }
            catch (Exception ex) { LogError("quest-prewarm-list", ex); }
            _questPrewarmStep = 3;
            return true;
        }

        if (_questPrewarmStep == 3)
        {
            if (!PrewarmNextRewardView(root)) { _questPrewarmStep = 4; return true; }
            return true;
        }

        if (_questPrewarmStep == 4)
        {
            var rewardRoot = EnsureRewardPoolRoot();
            if (rewardRoot == null) { _questPrewarmStep = 5; return true; }
            if (_questPrewarmTemplateList != null)
            {
                try { PoolRewardList(_questPrewarmTemplateList, rewardRoot.transform); } catch { }
                _questPrewarmTemplateList = null;
                _questPrewarmListLeft = Math.Max(0, _questPrewarmListLeft - 1);
                return true;
            }
            if (_questPrewarmListLeft > 0)
            {
                var prefab = _questPrewarmRewardListPrefab;
                QuestRewardList? comp = null;
                try { if (IsAliveUnity(prefab)) comp = prefab!.GetComponent<QuestRewardList>(); } catch { }
                if (IsAliveUnity(comp))
                {
                    try
                    {
                        var list = UnityEngine.Object.Instantiate<QuestRewardList>(comp!, root.transform, false);
                        if (list != null && list.Pointer != IntPtr.Zero && list.m_CachedPtr != IntPtr.Zero)
                        {
                            WarmActivateThenDeactivate(list.gameObject);
                            PoolRewardList(list, rewardRoot.transform);
                        }
                    }
                    catch (Exception ex) { LogError("quest-prewarm-list2", ex); }
                }
                _questPrewarmListLeft--;
                if (_questPrewarmListLeft > 0) return true;
            }
            _questPrewarmStep = 5;
            return true;
        }

        if (_questPrewarmStep == 5)
        {
            if (QuestPrewarmWarmStage(root)) return true;
            _questPrewarmStep = 6;
            return true;
        }

        // Done.
        _questPrewarmScheduled = false;
#if TSB_DIAG
        LogNote("quest-prewarm", $"complete: objectivePool={ObjectiveViewPool.Count} rewardLists={RewardListPool.Count} f={Time.frameCount} started={_questPrewarmStartFrame}");
#endif
        return false;
    }

    private static bool PrewarmNextRewardView(GameObject root)
    {
        var list = _questPrewarmTemplateList;
        if (!IsAliveUnity(list))
        {
            _questPrewarmItemLeft = _questPrewarmStatLeft = _questPrewarmTraderLeft = _questPrewarmCommonLeft = 0;
            _questPrewarmStashLeft = _questPrewarmQuestLeft = _questPrewarmCustomLeft = _questPrewarmUnknownLeft = 0;
            return false;
        }
        for (int guard = 0; guard < 8; guard++)
        {
            UnityEngine.Object? prefab = null;
            int which = -1;
            if (_questPrewarmItemLeft > 0) { which = 0; prefab = list!._itemPrefab; }
            else if (_questPrewarmStatLeft > 0) { which = 1; prefab = list!._statPrefab; }
            else if (_questPrewarmTraderLeft > 0) { which = 2; prefab = list!._traderRewardView; }
            else if (_questPrewarmCommonLeft > 0) { which = 3; prefab = list!._commonHorizontalRewardView; }
            else if (_questPrewarmStashLeft > 0) { which = 4; prefab = list!._stashRowsViewTemplate; }
            else if (_questPrewarmQuestLeft > 0) { which = 5; prefab = list!._questRewardView; }
            else if (_questPrewarmCustomLeft > 0) { which = 6; prefab = list!._customizationOfferRewardView; }
            else if (_questPrewarmUnknownLeft > 0) { which = 7; prefab = list!._unknownPrefab; }
            else return false;

            DecrementPrewarmLeft(which);
            GameObject? prefabGo = null;
            try
            {
                if (prefab is GameObject go) prefabGo = go;
                else if (prefab is Component comp) prefabGo = comp.gameObject;
            }
            catch { }
            if (!IsAliveUnity(prefabGo)) continue;
            string key = PrefabKey(prefabGo);
            if (string.IsNullOrEmpty(key)) continue;
            try
            {
                var clone = UnityEngine.Object.Instantiate<GameObject>(prefabGo!, root.transform, false);
                if (clone != null && clone.Pointer != IntPtr.Zero && clone.m_CachedPtr != IntPtr.Zero)
                {
                    WarmActivateThenDeactivate(clone);
                    ReturnOrDestroyRewardView(key, clone);
                }
            }
            catch (Exception ex) { LogError("quest-prewarm-view", ex); }
            return true;
        }
        return false;
    }

    private static void DecrementPrewarmLeft(int which)
    {
        switch (which)
        {
            case 0: _questPrewarmItemLeft--; break;
            case 1: _questPrewarmStatLeft--; break;
            case 2: _questPrewarmTraderLeft--; break;
            case 3: _questPrewarmCommonLeft--; break;
            case 4: _questPrewarmStashLeft--; break;
            case 5: _questPrewarmQuestLeft--; break;
            case 6: _questPrewarmCustomLeft--; break;
            case 7: _questPrewarmUnknownLeft--; break;
        }
    }
}
