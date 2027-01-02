using EFT.Quests;
using EFT.UI.Quests;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Story chapter linked-item list pooling: EFT's MainQuestLinkedItemsListView.Show(links) destroys
/// and re-instantiates one MainQuestLinkedItemView per link on every chapter click. TSB replaces
/// that private Show overload with a pooled version that keeps the instantiated views under the
/// list's own container and only re-runs MainQuestLinkedItemView.Show for the new links. The
/// public Show overload (subscriptions) still runs unchanged. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private static readonly Dictionary<IntPtr, List<MainQuestLinkedItemView>> LinkedItemViewPools = new();
    private static bool _linkedItemHookOk;

    internal static void EnableLinkedItemPool(bool hookOk)
    {
        _linkedItemHookOk = hookOk;
    }

    private static void ClearLinkedItemPools()
    {
        foreach (var pair in LinkedItemViewPools)
        {
            var list = pair.Value;
            if (list == null) continue;
            for (int i = 0; i < list.Count; i++)
            {
                var view = list[i];
                try
                {
                    if (view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero)
                    {
                        try { if (view.UI != null) view.UI.Dispose(); } catch { }
                        if (view.gameObject != null)
                        {
                            view.gameObject.SetActive(false);
                            UnityEngine.Object.Destroy(view.gameObject);
                        }
                    }
                }
                catch { }
            }
        }
        LinkedItemViewPools.Clear();
    }

    internal static bool LinkedItemsShowPrefix(
        MainQuestLinkedItemsListView __instance,
        Il2CppSystem.Collections.Generic.IEnumerable<QuestNoteLink>? linkedItems,
        IChaptersViewController? viewController)
    {
        if (!_linkedItemHookOk || !FeatureAllowed(TsbFeature.KeepTasks)) return true;
        if (__instance == null || __instance.Pointer == IntPtr.Zero) return true;
        try
        {
            var template = __instance._itemViewTemplate;
            var container = __instance._itemsContainer;
            var list = __instance._linkedItems;
            if (template == null || container == null || list == null) return true;
            if (template.Pointer == IntPtr.Zero || template.m_CachedPtr == IntPtr.Zero
                || container.Pointer == IntPtr.Zero || container.m_CachedPtr == IntPtr.Zero)
                return true;

            try { __instance.UI.Dispose(); } catch { }
            list.Clear();
            if (linkedItems != null)
            {
                try
                {
                    var en = linkedItems.GetEnumerator();
                    try
                    {
                        while (en.MoveNext())
                        {
                            var raw = en.Current;
                            if (raw == null) continue;
                            var link = raw.TryCast<QuestNoteLinkItemBase>();
                            if (link != null) list.Add(link);
                        }
                    }
                    finally { try { en.Dispose(); } catch { } }
                }
                catch (Exception ex) { LogError("quest-links-enum", ex); }
            }

            if (!LinkedItemViewPools.TryGetValue(container.Pointer, out var pool))
            {
                pool = new List<MainQuestLinkedItemView>();
                LinkedItemViewPools[container.Pointer] = pool;
            }

            int count = list.Count;
            int poolCount = pool.Count;
            for (int i = 0; i < count; i++)
            {
                MainQuestLinkedItemView? view = null;
                if (i < poolCount)
                {
                    var candidate = pool[i];
                    if (candidate != null && candidate.Pointer != IntPtr.Zero && candidate.m_CachedPtr != IntPtr.Zero)
                        view = candidate;
                }
                if (view == null)
                {
                    view = UnityEngine.Object.Instantiate<MainQuestLinkedItemView>(template, container, false);
                    if (view == null) continue;
                    if (i < pool.Count) pool[i] = view;
                    else
                    {
                        while (pool.Count < i) pool.Add(null!);
                        pool.Add(view);
                    }
                    poolCount = pool.Count;
                }
                try
                {
                    if (view.gameObject != null && !view.gameObject.activeSelf) view.gameObject.SetActive(true);
                    view.transform.SetAsLastSibling();
                    view.Show(list[i], viewController!);
                }
                catch (Exception ex) { LogError("quest-link-show", ex); }
            }
            for (int i = count; i < pool.Count; i++)
            {
                var view = pool[i];
                try
                {
                    if (view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero)
                    {
                        try { if (view.UI != null) view.UI.Dispose(); } catch { }
                        if (view.gameObject != null && view.gameObject.activeSelf)
                            view.gameObject.SetActive(false);
                    }
                }
                catch { }
            }

            bool any = count > 0;
            try
            {
                var parent = __instance._parentPanel;
                if (parent != null && parent.Pointer != IntPtr.Zero && parent.m_CachedPtr != IntPtr.Zero)
                    parent.SetActive(any);
            }
            catch { }
            if (!any)
            {
                try { __instance.Close(); } catch { }
                return false;
            }
            try
            {
                if (__instance.gameObject != null && !__instance.gameObject.activeSelf)
                    __instance.gameObject.SetActive(true);
            }
            catch { }
            return false;
        }
        catch (Exception ex)
        {
            LogError("quest-links-prefix", ex);
            return true;
        }
    }
}
