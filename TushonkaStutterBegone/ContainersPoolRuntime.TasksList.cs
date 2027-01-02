using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using EFT;
using EFT.InventoryLogic;
using EFT.Quests;
using EFT.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UI.Tabs;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;

/// <summary>
/// Raid TasksPanel quest-list virtualization (the Side/Daily Tasks sub-tab list). EFT's
/// TasksPanel.Show instantiates one NotesTask row per visible quest synchronously (hundreds of
/// rows for a progressed profile -> multi-second freeze) and keeps every row active. While the
/// raid inventory Tasks screen is tracked and the list has at least 32 quests, TSB swaps the
/// native ViewList contents for a virtual list: only the rows in the scroll viewport (plus a
/// small overscan and the expanded row) exist, offscreen space is filled by LayoutElement gaps,
/// and scrolling reuses/drops rows. Filtering, sorting and favorites recompute the virtual order
/// through the same TasksPanel.FilterSort / Sort entry points. Non-raid screens (QSO's domain)
/// and small lists run EFT's vanilla path untouched. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private const int VirtualTasksMinQuests = 32;
    private const int VirtualTasksOverscan = 2;
    private static bool _tasksVirtualHookOk;
    private static bool _virtualTasksBroken;
    private static VirtualTasksList? _virtualTasksList;
    private static bool _vtOpeningActive;
    private static bool _vtOpeningCaptured;
    private static int _vtOpeningFrame;
    private static IntPtr _vtOpeningPanelKey;
    private static TasksPanel? _vtOpeningPanel;
    private static VirtualTasksList? _vtCapturedList;
    private static Il2CppSystem.Func<Quest, bool>? _vtOpeningFilter;
    private static bool _vtRestorePending;
    private static TasksPanel? _vtRestorePanel;
    private static Il2CppSystem.Func<Quest, bool>? _vtRestoreFilter;
    private static bool _vtSuppressNextShow;
#if TSB_DIAG
    private static int _diagVtStarts;
    private static int _diagVtErrors;
    private static int _diagVtRestores;
    private static int _diagVtRowsCreated;
    private static int _diagVtRowsReused;
    private static int _diagVtLastVisible;
    private static int _diagVtLastTotal;
    private static double _diagVtLastStartMs;
#endif

    internal static void EnableTasksListVirtualization(bool enabled)
    {
        _tasksVirtualHookOk = enabled;
    }

    private static bool VirtualTasksAllowed
        => FeatureAllowed(TsbFeature.VirtualTasksList) && _tasksVirtualHookOk && !_virtualTasksBroken;

    private static bool VirtualTasksRaidScope()
        => !_worldEnding && _screenKey != IntPtr.Zero && IsTrackedRaidScreenAlive();

    private static bool IsTasksPanelAlive(TasksPanel? panel)
        => panel != null && panel.Pointer != IntPtr.Zero && panel.m_CachedPtr != IntPtr.Zero;

    private sealed class VirtualTasksList
    {
        internal readonly struct Layout
        {
            public readonly NotesTask Template;
            public readonly RectTransform Content;
            public readonly RectTransform Viewport;
            public readonly VerticalLayoutGroup Group;
            public readonly RectTransform Separator;
            public readonly float RowHeight;
            public readonly float SeparatorHeight;

            public Layout(NotesTask template, RectTransform content, RectTransform viewport,
                VerticalLayoutGroup group, RectTransform separator, float rowHeight, float separatorHeight)
            {
                Template = template;
                Content = content;
                Viewport = viewport;
                Group = group;
                Separator = separator;
                RowHeight = rowHeight;
                SeparatorHeight = separatorHeight;
            }
        }

        private readonly struct QuestEntry
        {
            public readonly Quest Quest;
            public readonly string Id;
            public readonly bool Favorite;
            public readonly bool Available;

            public QuestEntry(Quest quest, string id, bool favorite, bool available)
            {
                Quest = quest;
                Id = id;
                Favorite = favorite;
                Available = available;
            }
        }

        private sealed class RowSlot
        {
            public NotesTask View = null!;
            public Toggle? Toggle;
        }

        private readonly struct Row
        {
            public readonly Quest Quest;
            public readonly RowSlot Slot;

            public Row(Quest quest, RowSlot slot)
            {
                Quest = quest;
                Slot = slot;
            }

            public NotesTask View => Slot.View;
        }

        private readonly struct RowGeometry
        {
            private readonly int _count;
            private readonly float _padding;
            private readonly float _height;
            private readonly float _spacing;
            private readonly int _separator;
            private readonly float _separatorHeight;
            private readonly int _expanded;
            private readonly float _extraHeight;

            public RowGeometry(int count, float padding, float height, float spacing, int separator,
                float separatorHeight, int expanded, float extraHeight)
            {
                _count = count;
                _padding = padding;
                _height = height;
                _spacing = spacing;
                _separator = separator;
                _separatorHeight = separatorHeight;
                _expanded = expanded;
                _extraHeight = extraHeight;
            }

            public (int First, int End) VisibleRange(float top, float bottom, int overscan)
            {
                int first = LowerBound(top, true);
                int end = LowerBound(bottom, false);
                return (System.Math.Max(0, first - overscan), System.Math.Min(_count, end + overscan));
            }

            public float GapHeight(int rows)
                => (float)rows * (_height + _spacing) - _spacing;

            private int LowerBound(float edge, bool useBottom)
            {
                int lo = 0;
                int hi = _count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    float pos = _padding + (float)mid * (_height + _spacing);
                    if (_separator >= 0 && mid >= _separator) pos += _separatorHeight + _spacing;
                    if (_expanded >= 0 && mid > _expanded) pos += _extraHeight;
                    if (useBottom) pos += _height + (mid == _expanded ? _extraHeight : 0f);
                    if (pos < edge) lo = mid + 1;
                    else hi = mid;
                }
                return lo;
            }
        }

        private const int RowPoolMax = 24;
        private static readonly Stack<RowSlot> RowPool = new();
        private static readonly Dictionary<IntPtr, string> QuestIdCache = new();
        private static readonly Stack<LayoutElement> GapPool = new();
        private static readonly HashSet<string> EmptyFavorites = new(StringComparer.Ordinal);
        private const int GapPoolMax = 32;
        private static IntPtr _gapPoolContentKey;
        private static IntPtr _rowPoolContentKey;
        private static IntPtr _rowPoolTemplateKey;
        private static IntPtr _sortedCachePanel;
        private static IntPtr _sortedCacheFilter;
        private static EQuestsSortType _sortedCacheSortType;
        private static bool _sortedCacheSortAscend;
        private static IntPtr _sortedCacheComparer;
        private static IntPtr[]? _sortedCacheQuestPtrs;
        private static Quest[]? _sortedCacheSorted;
        private readonly TasksPanel _panel;
        private readonly List<Quest> _quests;
        private readonly NotesTask _template;
        private readonly RectTransform _content;
        private readonly RectTransform _viewport;
        private readonly VerticalLayoutGroup _group;
        private readonly RectTransform _separator;
        private readonly List<LayoutElement> _gaps = new();
        private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
        private readonly Stack<RowSlot> _idleRows = new();
        private readonly HashSet<string> _keep = new(StringComparer.Ordinal);
        private readonly List<string> _obsolete = new();
        private readonly List<int> _visible = new();
        private readonly List<QuestEntry> _order = new();
        private ViewList<Quest, NotesTask>? _nativeViews;
        private NotesTaskDescriptionShort? _description;
        private Transform? _descriptionParent;
        private System.Action<RectTransform>? _selected;
        private float _rowHeight;
        private float _separatorHeight;
        private int _favoriteCount;
        private int _first = -1;
        private int _end = -1;
        private int _pinned = -1;
        private int _verifyAtFrame;
        private int _lastRefreshFrame = -1;
        private bool _hasViewportState;
        private float _lastTop;
        private float _lastBottom;
        private int _scrollUpdates;
        private int _scrollCreated;
        private int _scrollReused;
        private double _slowestScrollMs;
        private bool _dirty = true;
        private bool _disposed;
#if TSB_DIAG
        private double _diagFilterMs;
        private double _diagSortMs;
        private double _diagFavMs;
        private double _diagRenderMs;
        private bool _diagCacheHit;
        private double _diagOrderTotalMs;
#endif

        public Il2CppSystem.Func<Quest, bool>? ShowFilter { get; set; }
        public TasksPanel Panel => _panel;

        public VirtualTasksList(TasksPanel panel, List<Quest> quests, Layout layout, Il2CppSystem.Func<Quest, bool>? showFilter)
        {
            _panel = panel;
            _quests = quests;
            _template = layout.Template;
            _content = layout.Content;
            _viewport = layout.Viewport;
            _group = layout.Group;
            _separator = layout.Separator;
            _rowHeight = layout.RowHeight;
            _separatorHeight = layout.SeparatorHeight;
            ShowFilter = showFilter;
        }

        public static bool TryGetLayout(TasksPanel panel, out Layout layout)
        {
            layout = default;
            try
            {
                var content = panel._notesTaskContent;
                var scroll = panel._scrollRect;
                var template = panel._notesTaskTemplate;
                var separatorTransform = panel._favoriteQuestSeparator;
                if (!IsAliveComp(content) || !IsAliveComp(scroll) || !IsAliveComp(template) || !IsAliveComp(separatorTransform))
                    return false;
                var separator = separatorTransform!.TryCast<RectTransform>();
                if (!IsAliveComp(separator)) return false;
                if (separator!.parent == null || separator.parent.Pointer != content!.Pointer) return false;
                var scrollContent = scroll!.content;
                if (!IsAliveComp(scrollContent)) return false;
                if (scrollContent!.Pointer != content.Pointer && !content.IsChildOf(scrollContent)) return false;
                if (!scroll.vertical) return false;
                var group = content.GetComponent<VerticalLayoutGroup>();
                if (!IsAliveComp(group) || !group!.isActiveAndEnabled) return false;
                if (group.reverseArrangement || group.spacing < 0f) return false;
                if (group.childScaleHeight && !Mathf.Approximately(template!.transform.localScale.y, 1f)) return false;
                RectTransform? viewport = scroll.viewport;
                if (!IsAliveComp(viewport)) viewport = scroll.transform.TryCast<RectTransform>();
                if (!IsAliveComp(viewport)) return false;
                var templateRect = template!.RectTransform;
                if (!IsAliveComp(templateRect)) return false;
                float rowHeight = Measure(templateRect!, group);
                if (rowHeight <= 0f) return false;
                float separatorHeight = Measure(separator, group);
                layout = new Layout(template, content, viewport!, group, separator, rowHeight, separatorHeight);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool Start()
        {
            _nativeViews = _panel._questsViewList;
            _description = _panel._description;
            if (_nativeViews == null || !_nativeViews.IsAlive || _nativeViews.Views == null
                || _nativeViews.SortedItemsList == null || _nativeViews.Views.Count != 0 || _description == null)
                return false;
            _descriptionParent = _description.transform.parent;
            EnsureRowPoolContent();
            _selected = rect =>
            {
                try { _panel.TaskSelectedHandler(rect); }
                catch (Exception ex) { LogError("vt-select", ex); }
            };
#if TSB_DIAG
            long startTs = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            ApplyFilter();
#if TSB_DIAG
            double totalMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("vtasks", $"start breakdown: total {totalMs:F2} ms, order {_diagOrderTotalMs:F2} (filter {_diagFilterMs:F2}, sort {_diagSortMs:F2}, fav {_diagFavMs:F2}, cache {( _diagCacheHit ? 1 : 0 )}), render {_diagRenderMs:F2}");
#endif
            _verifyAtFrame = Time.frameCount + 4;
            return true;
        }

        private void EnsureRowPoolContent()
        {
            if (_rowPoolContentKey == _content.Pointer && _rowPoolTemplateKey == _template.Pointer) return;
            ClearRowPool();
            _rowPoolContentKey = _content.Pointer;
            _rowPoolTemplateKey = _template.Pointer;
        }

        public static void ClearRowPool()
        {
            while (RowPool.Count > 0)
            {
                var slot = RowPool.Pop();
                DestroyRowSlot(slot);
            }
            while (GapPool.Count > 0)
            {
                var gap = GapPool.Pop();
                DestroyGapSlot(gap);
            }
            _gapPoolContentKey = IntPtr.Zero;
            _rowPoolContentKey = IntPtr.Zero;
            _rowPoolTemplateKey = IntPtr.Zero;
            QuestIdCache.Clear();
            _sortedCachePanel = IntPtr.Zero;
            _sortedCacheFilter = IntPtr.Zero;
            _sortedCacheComparer = IntPtr.Zero;
            _sortedCacheQuestPtrs = null;
            _sortedCacheSorted = null;
        }

        /// <summary>
        /// Clears all quest-surface pools after the Tasks screen (and its kept Story/Side views) has
        /// actually been closed/torn down. Row-pool content changes must not call this because linked,
        /// objective and reward pools can hold views belonging to a still-kept Story/Side view.
        /// </summary>
        internal static void ClearQuestPoolsForTeardown()
        {
            try { ClearRowPool(); } catch { }
            try { ResetQuestPrewarm(); } catch { }
            try { ClearLinkedItemPools(); } catch { }
            try { ClearObjectiveViewPools(); } catch { }
            try { ClearRewardViewPools(); } catch { }
        }

        private static void DestroyGapSlot(LayoutElement? gap)
        {
            try
            {
                if (gap != null && IsAliveComp(gap) && gap!.gameObject != null)
                {
                    gap.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(gap.gameObject);
                }
            }
            catch { }
        }

        private LayoutElement GetGapSlot()
        {
            if (_gapPoolContentKey != _content.Pointer)
            {
                while (GapPool.Count > 0) DestroyGapSlot(GapPool.Pop());
                _gapPoolContentKey = _content.Pointer;
            }
            while (GapPool.Count > 0)
            {
                var pooled = GapPool.Pop();
                if (IsAliveComp(pooled))
                {
                    try
                    {
                        var parent = pooled!.transform.parent;
                        if (parent == null || parent.Pointer != _content.Pointer) pooled.transform.SetParent(_content, false);
                        return pooled;
                    }
                    catch { }
                }
                DestroyGapSlot(pooled);
            }
            var go = new GameObject("TSB offscreen task rows",
                new Il2CppReferenceArray<Il2CppSystem.Type>(new[] { Il2CppType.Of<RectTransform>(), Il2CppType.Of<LayoutElement>() }));
            go.transform.SetParent(_content, false);
            var layoutElement = go.GetComponent<LayoutElement>();
            if (layoutElement == null) throw new InvalidOperationException("LayoutElement missing on gap object.");
            return layoutElement;
        }

        private void ReleaseGapSlot(LayoutElement gap)
        {
            if (gap == null || !IsAliveComp(gap)) return;
            try
            {
                if (gap.gameObject != null && gap.gameObject.activeSelf) gap.gameObject.SetActive(false);
                var parent = gap.transform.parent;
                if (parent == null || parent.Pointer != _content.Pointer) gap.transform.SetParent(_content, false);
            }
            catch
            {
                DestroyGapSlot(gap);
                return;
            }
            if (_gapPoolContentKey == _content.Pointer && GapPool.Count < GapPoolMax) GapPool.Push(gap);
            else DestroyGapSlot(gap);
        }

        private bool TryGetSortedCache(IntPtr panelKey, IntPtr filterKey, EQuestsSortType sortType, bool sortAscend, IntPtr comparerKey, out Quest[] sorted)
        {
            sorted = null!;
            var cached = _sortedCacheSorted;
            var ptrs = _sortedCacheQuestPtrs;
            if (cached == null || ptrs == null || _sortedCachePanel != panelKey || _sortedCacheFilter != filterKey
                || _sortedCacheSortType != sortType || _sortedCacheSortAscend != sortAscend
                || _sortedCacheComparer != comparerKey || ptrs.Length != _quests.Count)
                return false;
            for (int i = 0; i < ptrs.Length; i++)
            {
                var q = _quests[i];
                IntPtr p = q != null ? q.Pointer : IntPtr.Zero;
                if (ptrs[i] != p) return false;
            }
            sorted = cached;
            return true;
        }

        private static string GetQuestId(Quest quest)
        {
            IntPtr ptr = quest.Pointer;
            if (ptr != IntPtr.Zero && QuestIdCache.TryGetValue(ptr, out var cached)) return cached;
            string id = string.Empty;
            try { id = quest.Id ?? string.Empty; } catch { }
            if (ptr != IntPtr.Zero) QuestIdCache[ptr] = id;
            return id;
        }

        private static void DestroyRowSlot(RowSlot? slot)
        {
            if (slot?.View == null) return;
            try
            {
                if (slot.View.Pointer != IntPtr.Zero && slot.View.m_CachedPtr != IntPtr.Zero && slot.View.gameObject != null)
                {
                    slot.View.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(slot.View.gameObject);
                }
            }
            catch { }
        }

        private void ReleaseRowSlot(RowSlot? slot)
        {
            if (slot == null) return;
            try
            {
                if (slot.View == null || slot.View.Pointer == IntPtr.Zero || slot.View.m_CachedPtr == IntPtr.Zero)
                {
                    DestroyRowSlot(slot);
                    return;
                }
                if (slot.View.gameObject != null && slot.View.gameObject.activeSelf) slot.View.gameObject.SetActive(false);
                var parent = slot.View.transform.parent;
                if (parent == null || parent.Pointer != _content.Pointer)
                    slot.View.transform.SetParent(_content, false);
            }
            catch
            {
                DestroyRowSlot(slot);
                return;
            }
            if (RowPool.Count < RowPoolMax && _rowPoolContentKey == _content.Pointer && _rowPoolTemplateKey == _template.Pointer)
                RowPool.Push(slot);
            else
                DestroyRowSlot(slot);
        }

        public void ApplyFilter()
        {
            if (_disposed) return;
            var filterManager = _panel._filterManager;
            if (filterManager == null) return;
            var mask = filterManager.FilterMask;
            if (mask != null && mask.Count > 0)
            {
                ApplyOrder(filterManager.Comparer, true);
                return;
            }
            EQuestsSortType sortType = _panel._sortType;
            Il2CppSystem.Collections.Generic.IComparer<Quest> comparer;
            switch (sortType)
            {
                case EQuestsSortType.Trader:
                case EQuestsSortType.Type:
                case EQuestsSortType.Task:
                    comparer = new QuestStringFieldComparer(sortType, false);
                    break;
                case EQuestsSortType.Location:
                    comparer = _panel._questLocationComparer;
                    break;
                case EQuestsSortType.Status:
                    comparer = _panel._questStatusComparer;
                    break;
                case EQuestsSortType.Progress:
                    comparer = _panel._questProgressComparer;
                    break;
                case EQuestsSortType.TierAccessory:
                    comparer = _panel._questTierAccessoryComparer;
                    break;
                default:
                    throw new InvalidOperationException("Unsupported quest sort column " + sortType);
            }
            ApplyOrder(comparer, _panel._sortAscend);
        }

        public void ApplyOrder(Il2CppSystem.Collections.Generic.IComparer<Quest> comparer, bool sortAscend)
        {
            if (_disposed) return;
#if TSB_DIAG
            long orderStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _diagCacheHit = false;
#endif
            var filterManager = _panel._filterManager;
            if (filterManager == null) return;
            var filterMask = filterManager.FilterMask;
            bool hasMask = filterMask != null && filterMask.Count > 0;
            Quest[] sortedQuests;
            EQuestsSortType sortType = _panel._sortType;
            bool cacheableSort = !hasMask && (sortType == EQuestsSortType.Trader || sortType == EQuestsSortType.Type
                || sortType == EQuestsSortType.Task || sortType == EQuestsSortType.Location);
            IntPtr panelKey = _panel.Pointer;
            IntPtr filterKey = ShowFilter != null ? ShowFilter.Pointer : IntPtr.Zero;
            IntPtr comparerKey = sortType == EQuestsSortType.Location ? comparer.Pointer : IntPtr.Zero;
            if (cacheableSort && TryGetSortedCache(panelKey, filterKey, sortType, sortAscend, comparerKey, out var cachedSorted))
            {
                sortedQuests = cachedSorted;
#if TSB_DIAG
                _diagCacheHit = true;
                _diagFilterMs = 0;
                _diagSortMs = 0;
#endif
            }
            else
            {
#if TSB_DIAG
                long filterStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                List<Quest> filtered;
                if (hasMask)
                {
                    filtered = new List<Quest>(_quests.Count);
                    for (int i = 0; i < _quests.Count; i++)
                    {
                        var quest = _quests[i];
                        if (quest != null && filterManager.Filter(quest)) filtered.Add(quest);
                    }
                }
                else
                {
                    filtered = _quests;
                }
#if TSB_DIAG
                long sortStart = System.Diagnostics.Stopwatch.GetTimestamp();
                _diagFilterMs = (sortStart - filterStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
                // Sort through EFT's native comparer/list (direct il2cpp Compare calls) instead of a
                // managed Comparison that crosses the interop boundary thousands of times.
                var sortable = new Il2CppSystem.Collections.Generic.List<Quest>(filtered.Count);
                for (int i = 0; i < filtered.Count; i++) sortable.Add(filtered[i]);
                sortable.Sort(comparer);
                if (sortAscend) sortable.Reverse();
#if TSB_DIAG
                _diagSortMs = (System.Diagnostics.Stopwatch.GetTimestamp() - sortStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
                sortedQuests = new Quest[sortable.Count];
                for (int i = 0; i < sortable.Count; i++) sortedQuests[i] = sortable[i];
                if (cacheableSort)
                {
                    // The native sort compares static quest fields (trader/type/name) for these sort
                    // modes; reuse it while the exact quest list and sort settings are unchanged.
                    var ptrs = new IntPtr[_quests.Count];
                    for (int i = 0; i < ptrs.Length; i++) ptrs[i] = _quests[i] != null ? _quests[i].Pointer : IntPtr.Zero;
                    _sortedCachePanel = panelKey;
                    _sortedCacheFilter = filterKey;
                    _sortedCacheSortType = sortType;
                    _sortedCacheSortAscend = sortAscend;
                    _sortedCacheComparer = comparerKey;
                    _sortedCacheQuestPtrs = ptrs;
                    _sortedCacheSorted = sortedQuests;
                }
            }

            var favoriteQuests = _panel._favoriteQuests;
            var availability = _panel._questsAvailability;
#if TSB_DIAG
            long favStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            // Resolve favorites from the underlying set once instead of 465 interop IsFavorite calls.
            HashSet<string>? favoriteSet = null;
            if (favoriteQuests != null)
            {
                try
                {
                    var nativeSet = favoriteQuests._favoriteQuests;
                    if (nativeSet == null || nativeSet.Count == 0)
                    {
                        favoriteSet = EmptyFavorites;
                    }
                    else if (nativeSet.Count <= 128)
                    {
                        favoriteSet = new HashSet<string>(StringComparer.Ordinal);
                        var e = nativeSet.GetEnumerator();
                        while (e.MoveNext())
                        {
                            var cur = e.Current;
                            if (cur != null) favoriteSet.Add(cur);
                        }
                    }
                }
                catch { favoriteSet = null; }
            }
            // Stable bucketed equivalent of OrderByDescending(Favorite).ThenByDescending(Available).
            var favAvail = new List<QuestEntry>(sortedQuests.Length);
            var favUnavail = new List<QuestEntry>();
            var normalAvail = new List<QuestEntry>();
            var normalUnavail = new List<QuestEntry>();
            int favoriteCount = 0;
            for (int i = 0; i < sortedQuests.Length; i++)
            {
                var quest = sortedQuests[i];
                if (quest == null) continue;
                string id = GetQuestId(quest);
                bool favorite = false;
                if (favoriteSet != null) favorite = favoriteSet.Contains(id);
                else
                {
                    try { favorite = favoriteQuests != null && favoriteQuests.IsFavorite(id); } catch { }
                }
                bool available = false;
                if (availability != null)
                {
                    try { availability.TryGetValue(quest, out available); } catch { }
                }
                var entry = new QuestEntry(quest, id, favorite, available);
                if (favorite)
                {
                    favoriteCount++;
                    if (available) favAvail.Add(entry); else favUnavail.Add(entry);
                }
                else if (available) normalAvail.Add(entry);
                else normalUnavail.Add(entry);
            }
            _order.Clear();
            _order.AddRange(favAvail);
            _order.AddRange(favUnavail);
            _order.AddRange(normalAvail);
            _order.AddRange(normalUnavail);
            _favoriteCount = favoriteCount;
#if TSB_DIAG
            _diagFavMs = (System.Diagnostics.Stopwatch.GetTimestamp() - favStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
            var emptyResult = _panel._emptyFilterResultObject;
            if (emptyResult != null && emptyResult.Pointer != IntPtr.Zero) emptyResult.SetActive(_order.Count == 0);
            var mask = filterManager.FilterMask;
            if (_description != null)
            {
                try { _description.SetMask(mask); } catch { }
            }
            foreach (var row in _rows.Values)
            {
                try { row.View.SetMarkMask(mask); } catch { }
            }
            _dirty = true;
#if TSB_DIAG
            _diagOrderTotalMs = (System.Diagnostics.Stopwatch.GetTimestamp() - orderStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long renderStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            RefreshViewport();
#if TSB_DIAG
            _diagRenderMs = (System.Diagnostics.Stopwatch.GetTimestamp() - renderStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
        }

        public void RefreshViewport()
        {
            if (_disposed) return;
            _lastRefreshFrame = Time.frameCount;
            var description = _description;
            if (description == null) return;
#if TSB_DIAG
            long refreshStart = System.Diagnostics.Stopwatch.GetTimestamp();
            double measureMs = 0.0;
            double renderMs = 0.0;
#endif
            string? expandedId = null;
            float expandedHeight = 0f;
            RectTransform? sampleRow = null;
            Transform? descriptionParent = description.gameObject.activeSelf ? description.transform.parent : null;
            foreach (var pair in _rows)
            {
                var view = pair.Value.View;
                if (descriptionParent != null && IsAliveComp(descriptionParent) && view.transform.Pointer == descriptionParent!.Pointer)
                {
                    expandedId = pair.Key;
#if TSB_DIAG
                    long mStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                    expandedHeight = Measure(view.RectTransform, _group);
#if TSB_DIAG
                    measureMs += (System.Diagnostics.Stopwatch.GetTimestamp() - mStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
                }
                else if (sampleRow == null)
                {
                    sampleRow = view.RectTransform;
                }
            }
            if (_dirty && sampleRow != null)
            {
                float measured = Measure(sampleRow, _group);
                if (measured > 0f && Mathf.Abs(measured - _rowHeight) > 0.25f)
                {
                    _rowHeight = measured;
                }
            }
            int expandedIndex = expandedId == null ? -1 : _order.FindIndex(e => string.Equals(e.Id, expandedId, StringComparison.Ordinal));
            int separatorIndex = (_favoriteCount > 0 && _favoriteCount < _order.Count) ? _favoriteCount : -1;
            if (separatorIndex >= 0)
            {
                var sepGo = _separator.gameObject;
                if (!sepGo.activeSelf) sepGo.SetActive(true);
            }
            float separatorHeight = Measure(_separator, _group);
            if (separatorHeight > 0f && Mathf.Abs(separatorHeight - _separatorHeight) > 0.25f)
            {
                _separatorHeight = separatorHeight;
                _dirty = true;
            }
            var geometry = new RowGeometry(_order.Count, _group.padding.top, _rowHeight, _group.spacing, separatorIndex,
                _separatorHeight, expandedIndex, Mathf.Max(0f, expandedHeight - _rowHeight));
            Rect viewportRect = _viewport.rect;
            Rect contentRect = _content.rect;
            float yMax = contentRect.yMax;
            float top = yMax - _content.InverseTransformPoint(_viewport.TransformPoint(new Vector3(0f, viewportRect.yMax, 0f))).y;
            float bottom = yMax - _content.InverseTransformPoint(_viewport.TransformPoint(new Vector3(0f, viewportRect.yMin, 0f))).y;
            if (bottom <= top || (_rows.Count == 0 && _order.Count > 0 && top >= _order.Count * _rowHeight))
            {
                top = 0f;
                bottom = viewportRect.height > 0f ? viewportRect.height : _rowHeight * 10f;
            }
            if (!_dirty && expandedIndex == _pinned && _hasViewportState
                && Mathf.Abs(top - _lastTop) < 0.05f && Mathf.Abs(bottom - _lastBottom) < 0.05f)
            {
#if TSB_DIAG
                double fastTotal = (System.Diagnostics.Stopwatch.GetTimestamp() - refreshStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (fastTotal >= 1.0)
                    LogNote("vtasks", $"refresh {fastTotal:F1} ms [measure={measureMs:F1} render=0.0] unchanged pinned={expandedIndex} f={Time.frameCount}");
#endif
                if (_verifyAtFrame == 0 || Time.frameCount < _verifyAtFrame) return;
                _verifyAtFrame = 0;
                if (_order.Count >= VirtualTasksMinQuests)
                {
                    Rect rect = _content.rect;
                    if (rect.height < geometry.GapHeight(_order.Count - 2))
                        throw new InvalidOperationException("The quest scroll content did not expand to the virtual list height.");
                }
                return;
            }
            var range = geometry.VisibleRange(top, bottom, VirtualTasksOverscan);
            if (_dirty || range.First != _first || range.End != _end || expandedIndex != _pinned)
            {
                bool scrolling = !_dirty && expandedIndex == _pinned && _verifyAtFrame == 0;
                long started = scrolling ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                _first = range.First;
                _end = range.End;
                _pinned = expandedIndex;
                _dirty = false;
#if TSB_DIAG
                long rStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                Render(geometry, separatorIndex, scrolling);
#if TSB_DIAG
                renderMs += (System.Diagnostics.Stopwatch.GetTimestamp() - rStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
                if (scrolling)
                {
                    _scrollUpdates++;
                    double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (ms > _slowestScrollMs) _slowestScrollMs = ms;
                }
            }
#if TSB_DIAG
            double totalMs = (System.Diagnostics.Stopwatch.GetTimestamp() - refreshStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (totalMs >= 1.0)
                LogNote("vtasks", $"refresh {totalMs:F1} ms [measure={measureMs:F1} render={renderMs:F1}] pinned={expandedIndex} first={_first} end={_end} f={Time.frameCount}");
#endif
            _hasViewportState = true;
            _lastTop = top;
            _lastBottom = bottom;
        }

        public bool RefreshedThisFrame(int frame) => _lastRefreshFrame == frame;

        private void Render(RowGeometry geometry, int separator, bool scrolling)
        {
            _visible.Clear();
            if (_pinned >= 0 && _pinned < _first) _visible.Add(_pinned);
            for (int i = _first; i < _end; i++) _visible.Add(i);
            if (_pinned >= _end && _pinned >= 0) _visible.Add(_pinned);
            _keep.Clear();
            for (int i = 0; i < _visible.Count; i++)
            {
                int idx = _visible[i];
                if (idx >= 0 && idx < _order.Count) _keep.Add(_order[idx].Id);
            }
            _obsolete.Clear();
            foreach (string key in _rows.Keys)
            {
                if (!_keep.Contains(key)) _obsolete.Add(key);
            }
            for (int i = 0; i < _obsolete.Count; i++) DropRow(_obsolete[i]);

            var native = _nativeViews!;
            var sorted = native.SortedItemsList;
            sorted.Clear();
            int gapIndex = 0;
            int position = 0;
            int pendingSeparator = separator;
            _separator.gameObject.SetActive(separator >= 0);
            for (int i = 0; i < _visible.Count; i++)
            {
                int idx = _visible[i];
                PlaceGapUntil(geometry, idx, ref position, ref pendingSeparator, ref gapIndex);
                var row = GetRow(_order[idx], scrolling);
                sorted.Add(row.Quest);
                row.View.transform.SetAsLastSibling();
                position = idx + 1;
            }
            PlaceGapUntil(geometry, _order.Count, ref position, ref pendingSeparator, ref gapIndex);
            for (int i = gapIndex; i < _gaps.Count; i++)
            {
                var gap = _gaps[i];
                if (IsAliveComp(gap) && gap!.gameObject.activeSelf) gap.gameObject.SetActive(false);
            }
            LayoutRebuilder.MarkLayoutForRebuild(_content);
        }

        private void PlaceGapUntil(RowGeometry geometry, int target, ref int position, ref int pendingSeparator, ref int gapIndex)
        {
            if (pendingSeparator >= position && pendingSeparator <= target)
            {
                PlaceGap(pendingSeparator - position, geometry, ref gapIndex);
                _separator.SetAsLastSibling();
                position = pendingSeparator;
                pendingSeparator = -1;
            }
            PlaceGap(target - position, geometry, ref gapIndex);
        }

        private void PlaceGap(int count, RowGeometry geometry, ref int gapIndex)
        {
            if (count <= 0) return;
            if (gapIndex == _gaps.Count)
            {
                var layoutElement = GetGapSlot();
                _gaps.Add(layoutElement);
            }
            var gap = _gaps[gapIndex++];
            float height = geometry.GapHeight(count);
            gap.preferredHeight = height;
            gap.minHeight = height;
            gap.flexibleHeight = 0f;
            var rect = gap.transform.TryCast<RectTransform>();
            if (rect != null) rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height);
            if (!gap.gameObject.activeSelf) gap.gameObject.SetActive(true);
            gap.transform.SetAsLastSibling();
        }

        private Row GetRow(QuestEntry entry, bool scrolling)
        {
            if (_rows.TryGetValue(entry.Id, out var existing)) return existing;
            RowSlot? slot = null;
            bool reused = false;
            if (HasNecessaryConditions(entry.Quest))
            {
                if (_idleRows.Count > 0 && _idleRows.TryPop(out var local))
                {
                    slot = local;
                    reused = true;
                }
                else if (_rowPoolContentKey == _content.Pointer && _rowPoolTemplateKey == _template.Pointer)
                {
                    while (RowPool.Count > 0)
                    {
                        var pooled = RowPool.Pop();
                        if (pooled?.View != null && pooled.View.Pointer != IntPtr.Zero && pooled.View.m_CachedPtr != IntPtr.Zero)
                        {
                            slot = pooled;
                            reused = true;
                            break;
                        }
                        DestroyRowSlot(pooled);
                    }
                }
            }
            NotesTask view;
            if (reused)
            {
                view = slot!.View;
            }
            else
            {
                view = UnityEngine.Object.Instantiate<NotesTask>(_template, _content, false);
                if (view == null) throw new InvalidOperationException("NotesTask template instantiate failed.");
                slot = new RowSlot { View = view, Toggle = view.GetComponent<Toggle>() };
            }
            try
            {
                if (reused && view._traderAvatar != null && _template._traderAvatar != null)
                    view._traderAvatar.sprite = _template._traderAvatar.sprite;
                if (reused && view.gameObject != null && !view.gameObject.activeSelf) view.gameObject.SetActive(true);
                view.Show(entry.Quest, _panel._session, _panel._inventoryController, _panel._questController,
                    _description, _panel._favoriteQuests, entry.Available);
                if (_selected != null) view.OnSelected += _selected;
                var mask = _panel._filterManager?.FilterMask;
                view.SetMarkMask(mask);
                var row = new Row(entry.Quest, slot!);
                _nativeViews!.Views.Add(entry.Quest, view);
                _rows.Add(entry.Id, row);
#if TSB_DIAG
                if (reused) _diagVtRowsReused++;
                else _diagVtRowsCreated++;
#endif
                if (scrolling)
                {
                    if (reused) _scrollReused++;
                    else _scrollCreated++;
                }
                return row;
            }
            catch
            {
                try
                {
                    if (view.gameObject != null)
                    {
                        view.gameObject.SetActive(false);
                        UnityEngine.Object.Destroy(view.gameObject);
                    }
                }
                catch { }
                throw;
            }
        }

        private void DropRow(string id)
        {
            if (!_rows.TryGetValue(id, out var row)) return;
            _rows.Remove(id);
            var view = row.View;
            if (_selected != null)
            {
                try { view.OnSelected -= _selected; } catch { }
            }
            if (_description != null)
            {
                try
                {
                    var parent = _description.transform.parent;
                    if (parent != null && IsAliveComp(view) && parent.Pointer == view.transform.Pointer)
                    {
                        view.HideTask();
                        _description.transform.SetParent(_descriptionParent, false);
                    }
                }
                catch { }
            }
            try { if (IsAliveComp(view)) view.Close(); } catch { }
            try
            {
                if (row.Slot.Toggle != null && row.Slot.Toggle.isOn) row.Slot.Toggle.SetIsOnWithoutNotify(false);
            }
            catch { }
            try { _nativeViews?.Views.Remove(row.Quest); } catch { }
            bool reusable = false;
            try { reusable = view._quest != null && view._quest.Pointer == row.Quest.Pointer; } catch { }
            if (reusable)
            {
                _idleRows.Push(row.Slot);
            }
            else
            {
                try
                {
                    if (view.gameObject != null)
                    {
                        view.gameObject.SetActive(false);
                        UnityEngine.Object.Destroy(view.gameObject);
                    }
                }
                catch { }
            }
        }

        private static bool HasNecessaryConditions(Quest quest)
        {
            try
            {
                var conditions = quest.NecessaryConditions;
                if (conditions == null) return false;
                foreach (var _ in conditions) return true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static float Measure(RectTransform rect, VerticalLayoutGroup group)
        {
            float height = group.childControlHeight ? LayoutUtility.GetPreferredHeight(rect) : 0f;
            if (height > 0f) return height;
            return rect.rect.height;
        }

        public bool BelongsTo(TasksPanel panel)
            => !_disposed && panel != null && panel.Pointer != IntPtr.Zero && panel.Pointer == _panel.Pointer;

        public bool IsOpen()
        {
            if (_disposed) return false;
            var panel = _panel;
            if (!IsTasksPanelAlive(panel)) return false;
            if (_nativeViews == null || !_nativeViews.IsAlive) return false;
            var current = panel._questsViewList;
            if (current == null || current.Pointer == IntPtr.Zero || current.Pointer != _nativeViews.Pointer) return false;
            var go = panel.gameObject;
            return go != null && go.Pointer != IntPtr.Zero && go.activeInHierarchy;
        }

        public int RowCount => _rows.Count;
        public int TotalCount => _order.Count;
        public static int PooledRowCount => RowPool.Count;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_rows.Count > 0)
                {
                    var activeRows = new List<Row>(_rows.Values);
                    _rows.Clear();
                    for (int i = 0; i < activeRows.Count; i++)
                    {
                        var row = activeRows[i];
                        var view = row.View;
                        if (_selected != null)
                        {
                            try { view.OnSelected -= _selected; } catch { }
                        }
                        if (_description != null && IsAliveComp(_description))
                        {
                            try
                            {
                                var parent = _description.transform.parent;
                                if (parent != null && IsAliveComp(view) && parent.Pointer == view.transform.Pointer)
                                {
                                    view.HideTask();
                                    if (IsAliveComp(_descriptionParent)) _description.transform.SetParent(_descriptionParent, false);
                                }
                            }
                            catch { }
                        }
                        try { _nativeViews?.Views.Remove(row.Quest); } catch { }
                        try { view.Close(); } catch { }
                        try
                        {
                            if (row.Slot.Toggle != null && row.Slot.Toggle.isOn) row.Slot.Toggle.SetIsOnWithoutNotify(false);
                        }
                        catch { }
                        bool reusable = false;
                        try { reusable = view != null && view._quest != null && view._quest.Pointer == row.Quest.Pointer; } catch { }
                        if (reusable)
                        {
                            ReleaseRowSlot(row.Slot);
                        }
                        else
                        {
                            try
                            {
                                if (view != null && IsAliveComp(view) && view.gameObject != null)
                                {
                                    view.gameObject.SetActive(false);
                                    UnityEngine.Object.Destroy(view.gameObject);
                                }
                            }
                            catch { }
                        }
                    }
                }
                try { _nativeViews?.SortedItemsList?.Clear(); } catch { }
                for (int i = 0; i < _gaps.Count; i++)
                {
                    var gap = _gaps[i];
                    if (!IsAliveComp(gap)) continue;
                    try { ReleaseGapSlot(gap); }
                    catch { }
                }
                _gaps.Clear();
                // Pooled row slots stay parented to this content, so keep the gap-pool key matched.
                while (_idleRows.Count > 0)
                {
                    var slot = _idleRows.Pop();
                    ReleaseRowSlot(slot);
                }
                if (IsAliveComp(_separator))
                {
                    try { _separator.gameObject.SetActive(false); } catch { }
                }
#if TSB_DIAG
                if (_scrollUpdates > 0)
                    LogNote("vtasks", $"scroll updates={_scrollUpdates} created={_scrollCreated} reused={_scrollReused} slowest={_slowestScrollMs:F2} ms");
#endif
            }
            catch (Exception ex)
            {
                LogError("vt-dispose", ex);
            }
        }
    }

    internal static bool TasksPanelShowVirtualPrefix(
        TasksPanel? panel, Il2CppSystem.Func<Quest, bool>? questsAdditionalFilter, out bool __state)
    {
        __state = false;
        if (_worldEnding || panel == null || panel.Pointer == IntPtr.Zero) return true;
        try
        {
            if (_vtSuppressNextShow)
            {
                _vtSuppressNextShow = false;
                _vtRestorePending = false;
                _vtRestorePanel = null;
                _vtRestoreFilter = null;
                ClearVirtualTasksOpening(true);
                DisposeVirtualTasksList("suppressed-show");
                return true;
            }
            if (TryFastShowKeptTasksPanel(panel, questsAdditionalFilter)) return false;
            ClearVirtualTasksOpening(true);
            DisposeVirtualTasksList("show-prefix");
            if (!VirtualTasksAllowed || !VirtualTasksRaidScope()) return true;
            _vtOpeningActive = true;
            _vtOpeningCaptured = false;
            _vtOpeningFrame = Time.frameCount;
            _vtOpeningPanel = panel;
            _vtOpeningPanelKey = panel.Pointer;
            _vtOpeningFilter = questsAdditionalFilter;
            _vtCapturedList = null;
#if TSB_DIAG
            _vtShowStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            __state = true;
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.TasksListVirtual, ex);
            __state = false;
            return true;
        }
    }

    internal static void TasksPanelShowVirtualPostfix(
        TasksPanel? panel, Il2CppSystem.Func<Quest, bool>? questsAdditionalFilter, bool __runOriginal, bool __state)
    {
        if (__runOriginal) TrackTasksPanelShowFinished(panel, questsAdditionalFilter);
        if (!__state) return;
        try
        {
            var captured = _vtCapturedList;
            var openingPanel = _vtOpeningPanel;
            var openingFilter = _vtOpeningFilter;
            bool capturedFlag = _vtOpeningCaptured;
            ClearVirtualTasksOpeningFields();
            if (_worldEnding || !__runOriginal || !capturedFlag || captured == null || panel == null
                || openingPanel == null || panel.Pointer != openingPanel.Pointer)
            {
                try { captured?.Dispose(); } catch { }
                return;
            }
            captured.ShowFilter = questsAdditionalFilter ?? openingFilter;
            bool started;
#if TSB_DIAG
            long beforeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            started = IsTasksPanelAlive(panel) && captured.Start();
            long afterStart = System.Diagnostics.Stopwatch.GetTimestamp();
#else
            started = IsTasksPanelAlive(panel) && captured.Start();
#endif
            if (!started)
            {
                try { captured.Dispose(); } catch { }
                throw new InvalidOperationException("Virtual task list start failed.");
            }
            _virtualTasksList = captured;
#if TSB_DIAG
            _diagVtStarts++;
            _diagVtLastVisible = captured.RowCount;
            _diagVtLastTotal = captured.TotalCount;
            double freq = System.Diagnostics.Stopwatch.Frequency;
            double totalMs = _vtShowStartTs != 0 ? (afterStart - _vtShowStartTs) * 1000.0 / freq : 0.0;
            double virtualMs = (afterStart - beforeStart) * 1000.0 / freq;
            double nativeMs = _vtShowStartTs != 0 ? (beforeStart - _vtShowStartTs) * 1000.0 / freq : 0.0;
            _diagVtLastStartMs = totalMs;
            LogNote("vtasks", $"TasksPanel.Show virtualized: {captured.RowCount}/{captured.TotalCount} rows, total {totalMs:F1} ms (native {nativeMs:F1} + virtual {virtualMs:F1}) f={Time.frameCount}");
#endif
        }
        catch (Exception ex)
        {
            _virtualTasksBroken = true;
            NoteError(GuardFeature.TasksListVirtual, ex);
            ScheduleVirtualTasksStockRestore(panel, questsAdditionalFilter);
            ClearVirtualTasksOpening(true);
        }
    }

#if TSB_DIAG
    private static long _vtShowStartTs;
#endif

    internal static void OnTasksFilterValidate(TasksFilterManager? manager)
    {
        if (!_vtOpeningActive || _vtOpeningCaptured || manager == null || manager.Pointer == IntPtr.Zero) return;
        if (_worldEnding || !VirtualTasksAllowed || !VirtualTasksRaidScope()) return;
        var panel = _vtOpeningPanel;
        if (panel == null || !IsTasksPanelAlive(panel)) return;
        try
        {
            var filterManager = panel._filterManager;
            if (filterManager == null || filterManager.Pointer != manager.Pointer) return;
            var questsObj = manager._quests;
            var original = questsObj?.TryCast<Il2CppSystem.Collections.Generic.List<Quest>>();
            if (original == null || original.Count < VirtualTasksMinQuests) return;
            if (!VirtualTasksList.TryGetLayout(panel, out var layout)) return;
            var copy = new List<Quest>(original.Count);
            var preserved = new Il2CppSystem.Collections.Generic.List<Quest>(original.Count);
            for (int i = 0; i < original.Count; i++)
            {
                var quest = original[i];
                copy.Add(quest);
                preserved.Add(quest);
            }
            var list = new VirtualTasksList(panel, copy, layout, _vtOpeningFilter);
            manager._quests = preserved;
            original.Clear();
            _vtCapturedList = list;
            _vtOpeningCaptured = true;
        }
        catch (Exception ex)
        {
            _virtualTasksBroken = true;
            NoteError(GuardFeature.TasksListVirtual, ex);
            ClearVirtualTasksOpening(true);
        }
    }

    internal static bool TasksPanelFilterSortPrefix(TasksPanel? panel)
    {
        if (panel == null || _virtualTasksList == null) return true;
        try
        {
            if (!_virtualTasksList.BelongsTo(panel)) return true;
            _virtualTasksList.ApplyFilter();
            return false;
        }
        catch (Exception ex)
        {
            HandleVirtualTasksError(panel, ex);
            return false;
        }
    }

    internal static bool TasksPanelSortPrefix(
        TasksPanel? panel, Il2CppSystem.Collections.Generic.IComparer<Quest>? comparer, bool sortAscend)
    {
        if (panel == null || _virtualTasksList == null || comparer == null) return true;
        try
        {
            if (!_virtualTasksList.BelongsTo(panel)) return true;
            _virtualTasksList.ApplyOrder(comparer, sortAscend);
            return false;
        }
        catch (Exception ex)
        {
            HandleVirtualTasksError(panel, ex);
            return false;
        }
    }

    internal static void OnTasksPanelClosing(UIElement? element)
    {
        if (element == null || element.Pointer == IntPtr.Zero) return;
        try
        {
            if (_tpKey != IntPtr.Zero && element.Pointer == _tpKey)
                ClearTasksPanelTracking(true);
            if (_virtualTasksList == null) return;
            if (element.Pointer == _virtualTasksList.Panel.Pointer)
                DisposeVirtualTasksList("panel-close");
        }
        catch (Exception ex)
        {
            LogError("vt-panel-close", ex);
        }
    }

    private static void HandleVirtualTasksError(TasksPanel? panel, Exception ex)
    {
        _virtualTasksBroken = true;
#if TSB_DIAG
        _diagVtErrors++;
#endif
        NoteError(GuardFeature.TasksListVirtual, ex);
        var list = _virtualTasksList;
        var target = list?.Panel ?? panel;
        var filter = list?.ShowFilter;
        DisposeVirtualTasksList("error");
        ScheduleVirtualTasksStockRestore(target, filter);
    }

    private static void ScheduleVirtualTasksStockRestore(TasksPanel? panel, Il2CppSystem.Func<Quest, bool>? filter)
    {
        if (panel == null || panel.Pointer == IntPtr.Zero) return;
        _vtRestorePending = true;
        _vtRestorePanel = panel;
        _vtRestoreFilter = filter;
        _vtSuppressNextShow = true;
    }

    private static void ClearVirtualTasksOpeningFields()
    {
        _vtOpeningActive = false;
        _vtOpeningCaptured = false;
        _vtOpeningPanel = null;
        _vtOpeningPanelKey = IntPtr.Zero;
        _vtOpeningFilter = null;
        _vtCapturedList = null;
    }

    private static void ClearVirtualTasksOpening(bool disposeCaptured)
    {
        if (disposeCaptured)
        {
            var captured = _vtCapturedList;
            _vtCapturedList = null;
            if (captured != null && !ReferenceEquals(captured, _virtualTasksList))
            {
                try { captured.Dispose(); } catch { }
            }
        }
        ClearVirtualTasksOpeningFields();
    }

    private static void DisposeVirtualTasksList(string reason)
    {
        var list = _virtualTasksList;
        if (list == null) return;
        _virtualTasksList = null;
        try { list.Dispose(); }
        catch (Exception ex) { LogError("vt-dispose-" + reason, ex); }
    }

    private static void RestoreVirtualTasksToStock(string reason)
    {
        var list = _virtualTasksList;
        var panel = list?.Panel;
        var filter = list?.ShowFilter;
        ClearVirtualTasksOpening(true);
        DisposeVirtualTasksList(reason);
        if (panel != null && !_worldEnding && IsTasksPanelAlive(panel) && panel.gameObject.activeInHierarchy && VirtualTasksRaidScope())
            ScheduleVirtualTasksStockRestore(panel, filter);
    }

    private static void ResetVirtualTasksRuntime(string reason)
    {
        try { ResetQuestPrewarm(); } catch { }
        ClearVirtualTasksOpening(true);
        _vtRestorePending = false;
        _vtRestorePanel = null;
        _vtRestoreFilter = null;
        _vtSuppressNextShow = false;
        DisposeVirtualTasksList(reason);
        try
        {
            if (_worldEnding) ClearTasksPanelTracking(true);
            else FlushKeptTasksPanel("reset-" + reason);
        }
        catch { }
        try { VirtualTasksList.ClearRowPool(); } catch { }
        _virtualTasksBroken = false;
    }

    private static void ClearVirtualTasksTracking()
    {
        try { ResetQuestPrewarm(); } catch { }
        _virtualTasksList = null;
        ClearVirtualTasksOpeningFields();
        _vtRestorePending = false;
        _vtRestorePanel = null;
        _vtRestoreFilter = null;
        _vtSuppressNextShow = false;
        try
        {
            if (_worldEnding) ClearTasksPanelTracking(true);
            else FlushKeptTasksPanel("clear-tracking");
        }
        catch { }
        try { VirtualTasksList.ClearRowPool(); } catch { }
        _virtualTasksBroken = false;
    }

    internal static void LateTick()
    {
#if TSB_DIAG
        long lateStart = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try { TickVirtualTasksList(); }
        catch (Exception ex) { NoteError(GuardFeature.TasksListVirtual, ex); }
#if TSB_DIAG
        double lateMs = (System.Diagnostics.Stopwatch.GetTimestamp() - lateStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (lateMs >= 1.0) LogNote("vtasks", $"late tick {lateMs:F1} ms f={Time.frameCount}");
#endif
    }

    private static void TickVirtualTasksList()
    {
        if (_worldEnding)
        {
            if (_virtualTasksList != null || _vtOpeningActive || _vtCapturedList != null || _vtRestorePending)
                ResetVirtualTasksRuntime("world-ending");
            return;
        }
        if (_vtOpeningActive && Time.frameCount > _vtOpeningFrame)
            ClearVirtualTasksOpening(true);
        if (_vtRestorePending)
        {
            var panel = _vtRestorePanel;
            var filter = _vtRestoreFilter;
            _vtRestorePending = false;
            _vtRestorePanel = null;
            _vtRestoreFilter = null;
#if TSB_DIAG
            _diagVtRestores++;
#endif
            if (panel != null && IsTasksPanelAlive(panel) && panel.gameObject.activeInHierarchy)
            {
                try
                {
                    _vtSuppressNextShow = true;
                    panel.Show(filter!);
                }
                catch (Exception ex)
                {
                    _vtSuppressNextShow = false;
                    LogError("vt-restore", ex);
                }
            }
            else
            {
                _vtSuppressNextShow = false;
            }
            return;
        }
        if (_virtualTasksList == null) return;
        if (!VirtualTasksAllowed)
        {
            RestoreVirtualTasksToStock("feature-off");
            return;
        }
        if (_tasksKept || _tpKept) return; // TasksScreen / TasksPanel kept hidden: refreshed on fast-show
        if (!_virtualTasksList.IsOpen())
        {
            DisposeVirtualTasksList("not-open");
            return;
        }
        if (_virtualTasksList.RefreshedThisFrame(Time.frameCount)) return;
        _virtualTasksList.RefreshViewport();
    }
}
