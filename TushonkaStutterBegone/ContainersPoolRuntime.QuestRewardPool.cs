using EFT;
using EFT.Quests;
using EFT.UI;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Side quest reward-list pooling and staged fill: every task expansion builds a fresh
/// QuestRewardList whose AddRewardView instantiates one reward prefab view per reward and whose
/// ClearRewardContainer destroys the whole list on the next expansion. TSB harvests active reward
/// views and the reward-list root before the container is cleared (Close + detach into a hidden
/// pool root) and reuses them from ShowRewardList/AddRewardView. Reward views are pooled by prefab
/// key (the prefab templates are per-QuestRewardList child instances, so object pointers differ
/// per list instance). Heavy reward lists are filled with a bounded per-frame budget after the
/// first two rows; remaining rows append over the following frames. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private const int MaxRewardPoolPerKey = 64;
    private const int MaxRewardListPool = 8;
    private const int DeferredRewardThreshold = 2;
    private const int ImmediateRewardRows = 2;
    private const int MaxRewardFillJobs = 8;

    private const int RewardKindNone = 0;
    private const int RewardKindStat = 1;
    private const int RewardKindItemWide = 2;
    private const int RewardKindTrader = 3;
    private const int RewardKindCommonHorizontal = 4;
    private const int RewardKindStashRows = 5;
    private const int RewardKindQuest = 6;
    private const int RewardKindCustomizationOffer = 7;
    private const int RewardKindUnknown = 8;

    private static bool _rewardPoolHookOk;
    private static GameObject? _rewardPoolRoot;
    private static readonly Dictionary<string, Stack<GameObject>> RewardViewPools = new(StringComparer.Ordinal);
    private static readonly Stack<QuestRewardList> RewardListPool = new();
    private static readonly List<RewardFillJob> RewardFillJobs = new();
    private static int _rewardFillSerial;

    private sealed class RewardFillJob
    {
        public QuestRewardList? List;
        public List<QuestReward> Rewards = new();
        public bool ShowUnknown;
        public int Index;
        public int Serial;
        public int EarliestFrame;
    }

    internal static void EnableRewardViewPool(bool hookOk)
    {
        _rewardPoolHookOk = hookOk;
        if (!hookOk) ClearRewardViewPools();
    }

    private static void ClearRewardViewPools()
    {
        RewardFillJobs.Clear();
        foreach (var pair in RewardViewPools)
        {
            var stack = pair.Value;
            while (stack.Count > 0) DestroyRewardGo(stack.Pop());
        }
        RewardViewPools.Clear();
        while (RewardListPool.Count > 0)
        {
            var list = RewardListPool.Pop();
            try
            {
                if (list != null && list.Pointer != IntPtr.Zero && list.m_CachedPtr != IntPtr.Zero && list.gameObject != null)
                    UnityEngine.Object.Destroy(list.gameObject);
            }
            catch { }
        }
        try
        {
            if (_rewardPoolRoot != null && _rewardPoolRoot.Pointer != IntPtr.Zero && _rewardPoolRoot.m_CachedPtr != IntPtr.Zero)
                UnityEngine.Object.Destroy(_rewardPoolRoot);
        }
        catch { }
        _rewardPoolRoot = null;
    }

    private static bool IsAliveUnity(UnityEngine.Object? obj)
        => obj != null && obj.Pointer != IntPtr.Zero && obj.m_CachedPtr != IntPtr.Zero;

    private static void DestroyRewardGo(GameObject? go)
    {
        try
        {
            if (go != null && go.Pointer != IntPtr.Zero && go.m_CachedPtr != IntPtr.Zero)
                UnityEngine.Object.Destroy(go);
        }
        catch { }
    }

    private static string PrefabKeyFromName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        const string cloneSuffix = "(Clone)";
        if (name!.EndsWith(cloneSuffix, StringComparison.Ordinal))
            return name.Substring(0, name.Length - cloneSuffix.Length);
        return name;
    }

    private static string PrefabKey(UnityEngine.Object? prefab)
    {
        if (prefab == null || prefab.Pointer == IntPtr.Zero || prefab.m_CachedPtr == IntPtr.Zero) return "";
        try { return PrefabKeyFromName(prefab.name); }
        catch { return ""; }
    }

    private static GameObject? EnsureRewardPoolRoot()
    {
        if (_rewardPoolRoot != null && _rewardPoolRoot.Pointer != IntPtr.Zero && _rewardPoolRoot.m_CachedPtr != IntPtr.Zero)
            return _rewardPoolRoot;
        try
        {
            var go = new GameObject("TSB_RewardViewPool");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.SetActive(false);
            _rewardPoolRoot = go;
            return go;
        }
        catch (Exception ex)
        {
            LogError("reward-pool-root", ex);
            return null;
        }
    }

    private static int ClassifyRewardType(QuestReward reward)
    {
        switch ((int)reward.type)
        {
            // StatView: Experience, Skill, TraderStanding, TraderStandingRestore, Pockets, Tarcoin.
            case 0:
            case 1:
            case 3:
            case 10:
            case 13:
            case 25:
                return RewardKindStat;
            // ItemWideView: Item, AssortmentUnlock, ProductionScheme.
            case 2:
            case 7:
            case 8:
                return RewardKindItemWide;
            // TraderRewardView: TraderUnlock.
            case 4:
                return RewardKindTrader;
            // CommonHorizontalRewardView: LocationUnlock, WebPromoCode.
            case 5:
            case 19:
                return RewardKindCommonHorizontal;
            // StashRowsRewardView: StashRows.
            case 11:
                return RewardKindStashRows;
            // QuestRewardView: Quest.
            case 14:
                return RewardKindQuest;
            // CustomizationOfferRewardView: CustomizationOffer, CustomizationDirect.
            case 15:
            case 17:
                return RewardKindCustomizationOffer;
            default:
                // Types 6/9/12/20/22/23/24 produce no row and 16/18/21 fall to vanilla's switch.
                return RewardKindNone;
        }
    }

    private static QuestRewardList? PopRewardList()
    {
        while (RewardListPool.Count > 0)
        {
            var list = RewardListPool.Pop();
            if (list == null || list.Pointer == IntPtr.Zero || list.m_CachedPtr == IntPtr.Zero) continue;
            try { if (list.gameObject == null) continue; return list; }
            catch { }
        }
        return null;
    }

    private static void PoolRewardList(QuestRewardList list, Transform root)
    {
        if (list == null || list.Pointer == IntPtr.Zero || list.m_CachedPtr == IntPtr.Zero) return;
        if (RewardListPool.Count >= MaxRewardListPool) return;
        CancelRewardFillForList(list.Pointer);
        try
        {
            list.Close();
            list.transform.SetParent(root, false);
            if (list.gameObject.activeSelf) list.gameObject.SetActive(false);
            RewardListPool.Push(list);
        }
        catch (Exception ex) { LogError("reward-list-pool", ex); }
    }

    private static void CancelRewardFillForList(IntPtr listPtr)
    {
        if (RewardFillJobs.Count == 0 || listPtr == IntPtr.Zero) return;
        for (int i = RewardFillJobs.Count - 1; i >= 0; i--)
        {
            var job = RewardFillJobs[i];
            var list = job.List;
            if (list == null || list.Pointer == listPtr) RewardFillJobs.RemoveAt(i);
        }
    }

    private static void FlushRewardFillJob(RewardFillJob? job)
    {
        if (job == null) return;
        var list = job.List;
        if (list == null || list.Pointer == IntPtr.Zero || list.m_CachedPtr == IntPtr.Zero) return;
        try
        {
            int total = job.Rewards.Count;
            while (job.Index < total)
            {
                var reward = job.Rewards[job.Index++];
                if (reward != null) list.AddRewardView(reward, job.ShowUnknown, false);
            }
        }
        catch (Exception ex) { LogError("reward-fill-flush", ex); }
    }

    private static void ResetRewardViewPoolState()
    {
        RewardFillJobs.Clear();
        RewardViewPools.Clear();
        RewardListPool.Clear();
    }

    /// <summary>
    /// Replacement for NotesTaskDescriptionShort.ShowInitialBlock&lt;Quest&gt;: the vanilla block
    /// clears the initials container with DestroyAllChildren (not ClearRewardContainer) and
    /// instantiates a fresh QuestRewardList on every quest. Harvest the previous pooled list/views,
    /// then reuse a pooled list + pooled views for the starting-equipment reward list.
    /// Returns false when the vanilla method should run instead.
    /// </summary>
    internal static bool TryShowInitialBlock(NotesTaskDescriptionShort? desc, Quest? conditional, bool show)
    {
        if (!_rewardPoolHookOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepTasks)) return false;
        if (desc == null || desc.Pointer == IntPtr.Zero || desc.m_CachedPtr == IntPtr.Zero) return false;
        if (conditional == null || conditional.Pointer == IntPtr.Zero) return false;
        GameObject? initials = null;
        GameObject? prefab = null;
        try { initials = desc._initialsContainer; } catch { }
        try { prefab = desc._rewardListPrefab; } catch { }
        if (initials == null || initials.Pointer == IntPtr.Zero || initials.m_CachedPtr == IntPtr.Zero) return false;
        if (prefab == null || prefab.Pointer == IntPtr.Zero || prefab.m_CachedPtr == IntPtr.Zero) return false;
        try
        {
            // Recycle the list/views left in the initials container (vanilla destroys them here).
            HarvestRewardContainer(initials);
            initials.SetActive(show);
            if (!show) return true;

            Il2CppSystem.Collections.Generic.IReadOnlyList<QuestReward>? rewards = null;
            try
            {
                var dict = conditional.Rewards;
                if (dict == null) return false;
                rewards = dict[EQuestStatus.Started];
            }
            catch { return false; }
            if (rewards == null) return false;

            var list = PopRewardList();
            if (list == null) return false;
            bool handedOff = false;
            try
            {
                string title = "QuestInitialsEquipment";
                try { title = LocalizationManager.Instance.LocalizedValue("QuestInitialsEquipment"); } catch { }
                bool showUnknown = conditional.QuestStatus >= EQuestStatus.Started;
                var t = list.transform;
                t.SetParent(initials.transform, false);
                try { ResetRewardTransform(t, prefab.transform); } catch { }
                if (!list.gameObject.activeSelf) list.gameObject.SetActive(true);
                t.SetAsLastSibling();
                int count = 0;
                try { count = rewards.Count; } catch { }
                list.Init(title, rewards, showUnknown, true, null);
                handedOff = true;
#if TSB_DIAG
                LogNote("qpool", $"reward initials reuse count={count} listPool={RewardListPool.Count} f={Time.frameCount}");
#endif
                return true;
            }
            catch (Exception ex)
            {
                LogError("reward-initials-show", ex);
                if (!handedOff) DestroyRewardGo(list.gameObject);
                return false;
            }
        }
        catch (Exception ex)
        {
            LogError("reward-initials", ex);
            return false;
        }
    }

    internal static bool TryShowRewardList(
        NotesTaskDescriptionShort? desc,
        GameObject? container,
        string? title,
        Il2CppSystem.Collections.Generic.IReadOnlyList<QuestReward>? rewards,
        bool showUnknown)
    {
        if (!_rewardPoolHookOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepTasks)) return true;
        if (desc == null || desc.Pointer == IntPtr.Zero || desc.m_CachedPtr == IntPtr.Zero) return true;
        if (container == null || container.Pointer == IntPtr.Zero || container.m_CachedPtr == IntPtr.Zero
            || rewards == null || rewards.Pointer == IntPtr.Zero) return true;
        var prefab = desc._rewardListPrefab;
        if (!IsAliveUnity(prefab)) return true;
        int count = 0;
        try { count = rewards.Count; } catch { count = 0; }
        // Vanilla ShowRewardList returns without touching the container when there are no rewards.
        if (count <= 0) return true;
        int poolBefore = RewardListPool.Count;
        var list = PopRewardList();
        if (list == null) return true;
        bool handedOff = false;
        string mode = "?";
#if !TSB_DIAG
        _ = mode;
#endif
#if TSB_DIAG
        long diagStart = System.Diagnostics.Stopwatch.GetTimestamp();
        string diagTitle = "";
        try { diagTitle = title ?? ""; } catch { }
        string diagContainer = "";
        try { diagContainer = container.name ?? ""; } catch { }
#endif
        try
        {
            container.SetActive(true);
            var t = list.transform;
            t.SetParent(container.transform, false);
            try { ResetRewardTransform(t, prefab!.transform); } catch { }
            if (!list.gameObject.activeSelf) list.gameObject.SetActive(true);
            t.SetAsLastSibling();

            if (count <= DeferredRewardThreshold)
            {
                mode = "init";
                list.Init(title!, rewards, showUnknown, false, null);
                handedOff = true;
#if TSB_DIAG
                DiagRewardShowList(diagTitle, diagContainer, count, mode, poolBefore, diagStart);
#endif
                return false;
            }

            // Staged fill: header + first rows now, remaining rows over following frames.
            mode = "defer";
            list.SetupHeader(title!, null!);
            var items = new List<QuestReward>(count);
            for (int i = 0; i < count; i++)
            {
                QuestReward? r = null;
                try { r = rewards[i]; } catch { }
                if (r != null) items.Add(r);
            }
            int immediate = Math.Min(ImmediateRewardRows, items.Count);
            for (int i = 0; i < immediate; i++)
                list.AddRewardView(items[i], showUnknown, false);

            int remaining = items.Count - immediate;
            if (remaining > 0)
            {
                if (RewardFillJobs.Count >= MaxRewardFillJobs)
                {
                    // Flush the oldest staged list synchronously instead of silently dropping its rows.
                    var oldest = RewardFillJobs[0];
                    RewardFillJobs.RemoveAt(0);
                    FlushRewardFillJob(oldest);
                }
                var job = new RewardFillJob
                {
                    List = list,
                    Rewards = items,
                    ShowUnknown = showUnknown,
                    Index = immediate,
                    Serial = ++_rewardFillSerial,
                    EarliestFrame = Time.frameCount + 1,
                };
                RewardFillJobs.Add(job);
#if TSB_DIAG
                LogNote("qpool", $"reward fill queued: serial={job.Serial} total={items.Count} immediate={immediate} remaining={remaining} f={Time.frameCount}");
#endif
            }
            handedOff = true;
#if TSB_DIAG
            DiagRewardShowList(diagTitle, diagContainer, count, mode, poolBefore, diagStart);
#endif
            return false;
        }
        catch (Exception ex)
        {
            LogError("reward-list-reuse", ex);
            if (!handedOff)
            {
                try { if (list != null && list.Pointer != IntPtr.Zero && list.m_CachedPtr != IntPtr.Zero && list.gameObject != null) UnityEngine.Object.Destroy(list.gameObject); } catch { }
            }
            return true;
        }
    }

    internal static void TickRewardFillJobs()
    {
        if (RewardFillJobs.Count == 0) return;
        if (_worldEnding || !_rewardPoolHookOk || !FeatureAllowed(TsbFeature.KeepTasks))
        {
            if (!_worldEnding)
            {
                for (int i = 0; i < RewardFillJobs.Count; i++) FlushRewardFillJob(RewardFillJobs[i]);
            }
            RewardFillJobs.Clear();
            return;
        }
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        double budget = _deferredItemViewBudgetMs;
        for (int ji = 0; ji < RewardFillJobs.Count; )
        {
            var job = RewardFillJobs[ji];
            var list = job.List;
            bool remove = false;
            if (list == null || list.Pointer == IntPtr.Zero || list.m_CachedPtr == IntPtr.Zero || job.Index >= job.Rewards.Count)
            {
                remove = true;
            }
            else
            {
                try
                {
                    if (Time.frameCount < job.EarliestFrame)
                    {
                        ji++;
                        continue;
                    }
                    bool visible = false;
                    try { visible = list.gameObject != null && list.gameObject.activeInHierarchy; } catch { }
                    if (visible)
                    {
                        bool didRow = false;
                        while (job.Index < job.Rewards.Count)
                        {
                            if (didRow)
                            {
                                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                                if (elapsed >= budget) break;
                            }
                            var reward = job.Rewards[job.Index++];
                            didRow = true;
#if TSB_DIAG
                            long rowStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                            if (reward != null) list.AddRewardView(reward, job.ShowUnknown, false);
#if TSB_DIAG
                            double rowMs = (System.Diagnostics.Stopwatch.GetTimestamp() - rowStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                            RewardFillRowDiagCount++;
                            if (RewardFillRowDiagCount <= 160)
                                LogNote("qpool", $"reward fill row: serial={job.Serial} {job.Index}/{job.Rewards.Count} {rowMs:F1} ms f={Time.frameCount}");
#endif
                        }
                    }
                    if (job.Index >= job.Rewards.Count)
                    {
                        remove = true;
#if TSB_DIAG
                        LogNote("qpool", $"reward fill done: serial={job.Serial} total={job.Rewards.Count} f={Time.frameCount}");
#endif
                    }
                }
                catch (Exception ex)
                {
                    LogError("reward-fill-step", ex);
                    remove = true;
                }
            }
            if (remove) RewardFillJobs.RemoveAt(ji);
            else ji++;
        }
    }

    private static GameObject? PopRewardView(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (!RewardViewPools.TryGetValue(key, out var stack)) return null;
        while (stack.Count > 0)
        {
            var go = stack.Pop();
            if (go != null && go.Pointer != IntPtr.Zero && go.m_CachedPtr != IntPtr.Zero) return go;
        }
        return null;
    }

    private static int PoolCount(string key)
    {
        if (string.IsNullOrEmpty(key)) return 0;
        return RewardViewPools.TryGetValue(key, out var stack) ? stack.Count : 0;
    }

    private static void ReturnOrDestroyRewardView(string key, GameObject? go)
    {
        if (go == null || go.Pointer == IntPtr.Zero) return;
        if (go.m_CachedPtr == IntPtr.Zero) return;
        bool canPool = _rewardPoolHookOk && !_worldEnding && FeatureAllowed(TsbFeature.KeepTasks) && !string.IsNullOrEmpty(key);
        if (canPool)
        {
            try
            {
                if (!RewardViewPools.TryGetValue(key, out var stack))
                {
                    stack = new Stack<GameObject>();
                    RewardViewPools[key] = stack;
                }
                if (stack.Count < MaxRewardPoolPerKey)
                {
                    stack.Push(go);
                    return;
                }
            }
            catch { }
        }
        DestroyRewardGo(go);
    }

    private static void ResetRewardTransform(Transform target, Transform? source)
    {
        if (source == null) return;
        target.localPosition = source.localPosition;
        target.localRotation = source.localRotation;
        target.localScale = source.localScale;
        var tr = target.TryCast<RectTransform>();
        var sr = source.TryCast<RectTransform>();
        if (tr != null && sr != null)
        {
            tr.anchorMin = sr.anchorMin;
            tr.anchorMax = sr.anchorMax;
            tr.anchoredPosition = sr.anchoredPosition;
            tr.sizeDelta = sr.sizeDelta;
            tr.pivot = sr.pivot;
        }
    }

    private static bool PreparePooledRewardView(GameObject go, RectTransform container, Transform? prefabTransform)
    {
        var t = go.transform;
        t.SetParent(container, false);
        try { ResetRewardTransform(t, prefabTransform); } catch { }
        if (!go.activeSelf) go.SetActive(true);
        t.SetAsLastSibling();
        return true;
    }

    internal static void HarvestRewardContainer(GameObject? container)
    {
        if (!_rewardPoolHookOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepTasks)) return;
        if (container == null || container.Pointer == IntPtr.Zero || container.m_CachedPtr == IntPtr.Zero) return;
        try
        {
            var ctransform = container.transform;
            if (ctransform == null || ctransform.Pointer == IntPtr.Zero) return;
            int childCount = ctransform.childCount;
            if (childCount <= 0) return;
            var lists = new List<QuestRewardList>(childCount);
            for (int i = 0; i < childCount; i++)
            {
                Transform? ch;
                try { ch = ctransform.GetChild(i); } catch { continue; }
                if (ch == null || ch.Pointer == IntPtr.Zero) continue;
                QuestRewardList? candidate = null;
                try { candidate = ch.GetComponent<QuestRewardList>(); } catch { }
                if (candidate != null && candidate.Pointer != IntPtr.Zero && candidate.m_CachedPtr != IntPtr.Zero)
                    lists.Add(candidate);
            }
            if (lists.Count == 0) return;
            for (int li = 0; li < lists.Count; li++)
            {
                var list = lists[li];
                CancelRewardFillForList(list.Pointer);
                var rewardContainer = list._container;
                int harvested = 0;
                int count = 0;
                if (rewardContainer != null && rewardContainer.Pointer != IntPtr.Zero && rewardContainer.m_CachedPtr != IntPtr.Zero)
                {
                    count = rewardContainer.childCount;
                    if (count > 0)
                    {
                        var children = new Transform?[count];
                        for (int i = 0; i < count; i++)
                        {
                            try { children[i] = rewardContainer.GetChild(i); } catch { children[i] = null; }
                        }
                        for (int i = 0; i < count; i++)
                        {
                            var child = children[i];
                            if (child == null || child.Pointer == IntPtr.Zero || child.m_CachedPtr == IntPtr.Zero) continue;
                            if (HarvestOneRewardView(child)) harvested++;
                        }
                    }
                }
                var root = EnsureRewardPoolRoot();
                bool pooled = false;
                if (root != null && RewardListPool.Count < MaxRewardListPool)
                {
                    int before = RewardListPool.Count;
                    try { PoolRewardList(list, root.transform); } catch { }
                    pooled = RewardListPool.Count > before;
                }
                if (!pooled)
                {
                    // Cannot pool: still remove the list from the container (vanilla clears the container)
                    // so ShowInitialBlock/ClearRewardContainer never leave a stale duplicate list behind.
                    try
                    {
                        if (list.gameObject != null)
                        {
                            list.gameObject.SetActive(false);
                            UnityEngine.Object.Destroy(list.gameObject);
                        }
                    }
                    catch { }
                }
#if TSB_DIAG
                RewardHarvestDiagCount++;
                if (RewardHarvestDiagCount <= 120)
                {
                    string cname = "";
                    try { cname = container.name ?? ""; } catch { }
                    LogNote("qpool", $"reward harvest list container='{cname}' visible={count} harvested={harvested} lists={RewardListPool.Count} f={Time.frameCount}");
                }
#endif
            }
        }
        catch (Exception ex) { LogError("reward-harvest", ex); }
    }

#if TSB_DIAG
    private static int RewardHarvestDiagCount;
    private static int RewardReuseDiagCount;
    private static int RewardChildDiagCount;
    private static int RewardShowListDiagCount;
    private static int RewardFillRowDiagCount;
    private static bool _diagRewardLayoutDumped;

    private static void DiagRewardShowList(string title, string container, int count, string mode, int poolBefore, long startTs)
    {
        RewardShowListDiagCount++;
        if (RewardShowListDiagCount > 120) return;
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - startTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        LogNote("qpool", $"reward showlist title='{title}' container='{container}' count={count} mode={mode} listPool={poolBefore}->{RewardListPool.Count} {ms:F1} ms f={Time.frameCount}");
    }

    private static void DiagDumpRewardListLayoutOnce(QuestRewardList list)
    {
        if (_diagRewardLayoutDumped) return;
        _diagRewardLayoutDumped = true;
        try { DiagDumpQuestUiTree(list.transform, "rewardlist", 4, 3); } catch (Exception ex) { LogError("diag-dump-reward", ex); }
    }
#endif

    private static bool HarvestOneRewardView(Transform child)
    {
        GameObject? go = null;
        try { go = child.gameObject; } catch { }
        if (go == null || go.Pointer == IntPtr.Zero || go.m_CachedPtr == IntPtr.Zero) return false;
        // The QuestRewardList prefab keeps its template children under _container (inactive);
        // only active children are displayed reward rows.
        bool active = false;
        try { active = go.activeSelf; } catch { }
        if (!active)
        {
#if TSB_DIAG
            RewardChildDiagCount++;
            if (RewardChildDiagCount <= 30)
            {
                string tn = "";
                try { tn = go.name; } catch { }
                LogNote("qpool", $"harvest skip inactive child '{tn}'");
            }
#endif
            return false;
        }
        string key = "";
        string nm = "";
        try { nm = go.name; key = PrefabKeyFromName(nm); } catch { }
        if (string.IsNullOrEmpty(key)) return false;
#if TSB_DIAG
        RewardChildDiagCount++;
        if (RewardChildDiagCount <= 30)
            LogNote("qpool", $"harvest child '{nm}' key='{key}'");
#endif
        try
        {
            var ui = go.GetComponent<UIElement>();
            if (ui != null && ui.Pointer != IntPtr.Zero && ui.m_CachedPtr != IntPtr.Zero)
                ui.Close();
        }
        catch { }
        try { if (go.activeSelf) go.SetActive(false); } catch { }

        var root = EnsureRewardPoolRoot();
        if (root == null)
        {
            DestroyRewardGo(go);
            return false;
        }
        try
        {
            child.SetParent(root.transform, false);
            ReturnOrDestroyRewardView(key, go);
            return true;
        }
        catch
        {
            DestroyRewardGo(go);
            return false;
        }
    }

    private static bool TryPrepareTyped<TView>(GameObject go, RectTransform container, TView? prefab, out TView? view)
        where TView : Component
    {
        view = null;
        if (prefab == null || prefab.Pointer == IntPtr.Zero || prefab.m_CachedPtr == IntPtr.Zero) return false;
        if (container == null || container.Pointer == IntPtr.Zero || container.m_CachedPtr == IntPtr.Zero) return false;
        view = go.GetComponent<TView>();
        if (view == null || view.Pointer == IntPtr.Zero) return false;
        return PreparePooledRewardView(go, container, prefab.transform);
    }

    internal static bool TryReuseRewardView(QuestRewardList? list, QuestReward? reward, bool showUnknown, bool isStartRewards)
    {
        if (!_rewardPoolHookOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepTasks)) return false;
        if (list == null || list.Pointer == IntPtr.Zero || list.m_CachedPtr == IntPtr.Zero) return false;
        if (reward == null) return false;
        try
        {
            var container = list._container;
            if (container == null || container.Pointer == IntPtr.Zero || container.m_CachedPtr == IntPtr.Zero) return false;

            if (reward.unknown && !showUnknown)
            {
                var unknownPrefab = list._unknownPrefab;
                string ukey = PrefabKey(unknownPrefab);
                int poolBefore = PoolCount(ukey);
                var pooledUnknown = PopRewardView(ukey);
#if TSB_DIAG
                DiagRewardReuse(RewardKindUnknown, ukey, pooledUnknown != null, poolBefore);
#endif
                if (pooledUnknown == null) return false;
                try
                {
                    bool ok = IsAliveUnity(unknownPrefab) && PreparePooledRewardView(pooledUnknown, container, unknownPrefab!.transform);
                    if (!ok)
                    {
                        DestroyRewardGo(pooledUnknown);
                        return false;
                    }
                    return true;
                }
                catch
                {
                    DestroyRewardGo(pooledUnknown);
                    return false;
                }
            }

            int kind = ClassifyRewardType(reward);
            if (kind == RewardKindNone) return false;

            string? key = null;
            UnityEngine.Object? prefabObj = null;
            switch (kind)
            {
                case RewardKindStat: prefabObj = list._statPrefab; break;
                case RewardKindItemWide: prefabObj = list._itemPrefab; break;
                case RewardKindTrader: prefabObj = list._traderRewardView; break;
                case RewardKindCommonHorizontal: prefabObj = list._commonHorizontalRewardView; break;
                case RewardKindStashRows: prefabObj = list._stashRowsViewTemplate; break;
                case RewardKindQuest: prefabObj = list._questRewardView; break;
                case RewardKindCustomizationOffer: prefabObj = list._customizationOfferRewardView; break;
            }
            key = PrefabKey(prefabObj);
            int before = PoolCount(key);
            var go = PopRewardView(key);
#if TSB_DIAG
            DiagRewardReuse(kind, key, go != null, before);
#endif
            if (go == null) return false;

            switch (kind)
            {
                case RewardKindStat:
                    try
                    {
                        if (!TryPrepareTyped(go, container, list._statPrefab, out StatView? view) || view == null) { DestroyRewardGo(go); return false; }
                        view.Show(reward);
                        return true;
                    }
                    catch (Exception ex) { LogError("reward-reuse-stat", ex); DestroyRewardGo(go); return false; }
                case RewardKindItemWide:
                    try
                    {
                        if (!TryPrepareTyped(go, container, list._itemPrefab, out ItemWideView? view) || view == null) { DestroyRewardGo(go); return false; }
                        view.Show(reward, isStartRewards);
                        return true;
                    }
                    catch (Exception ex) { LogError("reward-reuse-item", ex); DestroyRewardGo(go); return false; }
                case RewardKindTrader:
                    try
                    {
                        if (!TryPrepareTyped(go, container, list._traderRewardView, out TraderRewardView? view) || view == null) { DestroyRewardGo(go); return false; }
                        view.Show(reward);
                        return true;
                    }
                    catch (Exception ex) { LogError("reward-reuse-trader", ex); DestroyRewardGo(go); return false; }
                case RewardKindCommonHorizontal:
                    try
                    {
                        if (!TryPrepareTyped(go, container, list._commonHorizontalRewardView, out CommonHorizontalRewardView? view) || view == null) { DestroyRewardGo(go); return false; }
                        view.Show(reward);
                        return true;
                    }
                    catch (Exception ex) { LogError("reward-reuse-common", ex); DestroyRewardGo(go); return false; }
                case RewardKindStashRows:
                    try
                    {
                        if (!TryPrepareTyped(go, container, list._stashRowsViewTemplate, out StashRowsRewardView? view) || view == null) { DestroyRewardGo(go); return false; }
                        view.Show(reward);
                        return true;
                    }
                    catch (Exception ex) { LogError("reward-reuse-stash", ex); DestroyRewardGo(go); return false; }
                case RewardKindQuest:
                    try
                    {
                        if (!TryPrepareTyped(go, container, list._questRewardView, out QuestRewardView? view) || view == null) { DestroyRewardGo(go); return false; }
                        view.Show(reward);
                        return true;
                    }
                    catch (Exception ex) { LogError("reward-reuse-quest", ex); DestroyRewardGo(go); return false; }
                case RewardKindCustomizationOffer:
                    try
                    {
                        if (!TryPrepareTyped(go, container, list._customizationOfferRewardView, out CustomizationOfferRewardView? view) || view == null) { DestroyRewardGo(go); return false; }
                        view.Show(reward);
                        return true;
                    }
                    catch (Exception ex) { LogError("reward-reuse-custom", ex); DestroyRewardGo(go); return false; }
                default:
                    DestroyRewardGo(go);
                    return false;
            }
        }
        catch (Exception ex)
        {
            LogError("reward-reuse", ex);
            return false;
        }
    }

#if TSB_DIAG
    private static void DiagRewardReuse(int kind, string key, bool hit, int poolBefore)
    {
        RewardReuseDiagCount++;
        if (RewardReuseDiagCount <= 160)
            LogNote("qpool", $"reward reuse kind={kind} key='{key}' hit={hit} poolBefore={poolBefore} f={Time.frameCount}");
    }
#endif
}
