using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using EFT;
using EFT.Achievements;
using EFT.CameraControl;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Health;
using EFT.UI.Insurance;
using EFT.UI.Quests;
using EFT.UI.Screens;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;

/// <summary>
/// Deferred teardown of pooled/kept views: pending non-player ContainersPanel closes, urgent
/// held-corpse teardown staging and parked ItemView.Kill flushing. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    private static void FlushCorpseTabHide(string reason)
    {
        if (!_corpseTabHidePending) return;
        _corpseTabHidePending = false;
        _corpseTabHideDelay = 0;
        var tab = _corpseTab;
        if (!IsAliveTab(tab)) return;
        try { tab!.Hide(); }
        catch (Exception ex) { LogError("corpse-tabhide-" + reason, ex); }
    }

    private static void TickPendingClose()
    {
        bool urgent = Time.frameCount <= _urgentCloseUntilFrame;
        if (_corpseTabHidePending)
        {
            if (!urgent && _corpseTabHideDelay > 0) { _corpseTabHideDelay--; return; }
            try
            {
                if (urgent || BackgroundQuiet) FlushCorpseTabHide("deferred");
#if TSB_DIAG
                else _diagGateSkipCorpseTabHide++;
#endif
            }
            catch (Exception ex) { LogError("pending-tabhide", ex); }
            return; // one unit of deferred work per frame
        }
        if (PendingClose.Count == 0)
        {
            _pendingCloseDelayFrames = 0;
            return;
        }
        if (urgent)
        {
            _pendingCloseDelayFrames = 0;
        }
        else if (_pendingCloseDelayFrames > 0)
        {
            _pendingCloseDelayFrames--;
            return;
        }
        try
        {
            // Normal mode: only tear down on a frame that was already at or below the normal frame time,
            // one view/chunk per frame, so deferred teardown never turns into its own recurring spike.
            if (urgent)
            {
                // Urgent mode (another corpse is about to rebuild in a couple of frames): keep draining
                // views and kill-chunks within the frame budget so the pooled slot views are released
                // before that corpse's ContainersPanel.Show reuses them.
                DrainPendingCloseUrgent(DeferredKillBudgetUrgentMs);
                return;
            }
            if (!BackgroundQuiet)
            {
#if TSB_DIAG
                _diagGateSkipPendingClose++;
#endif
                return;
            }
            while (PendingClose.Count > 0)
            {
                IntPtr key = PendingClose.Dequeue();
                if (!Pool.TryGetValue(key, out var entry)) continue;
                if (!entry.NeedsClose) continue;
                entry.NeedsClose = false;
                if (!entry.Free) continue;
                if (!IsAlive(entry.View))
                {
                    Pool.Remove(key);
                    continue;
                }
                if (StagePendingViewClose(entry.View, DeferredKillBudgetMs))
                {
                    // Heavy view: item views were killed within this frame's budget; keep it queued for
                    // the next idle frame and close it once its grids are empty.
                    entry.NeedsClose = true;
                    PendingClose.Enqueue(key);
                    return;
                }
                CloseQuietly(entry.View);
                return; // one view per quiet idle frame
            }
        }
        catch (Exception ex)
        {
            LogError("pending-close", ex);
        }
    }

    /// <summary>
    /// Urgent drain used when another corpse is about to rebuild and needs the pooled slot views: keeps
    /// closing queued views and killing grid item views in chunks until the frame budget is used up.
    /// Called from Tick on the pre-open frames and inline from the ItemsPanel.Show request frame.
    /// </summary>
    private static void DrainPendingCloseUrgent(double frameBudget)
    {
        if (PendingClose.Count == 0) return;
        try
        {
            _pendingCloseDelayFrames = 0;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (PendingClose.Count > 0)
            {
                IntPtr key = PendingClose.Dequeue();
                if (!Pool.TryGetValue(key, out var entry)) continue;
                if (!entry.NeedsClose) continue;
                entry.NeedsClose = false;
                if (!entry.Free) continue;
                if (!IsAlive(entry.View))
                {
                    Pool.Remove(key);
                    continue;
                }
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double remainingBudget = frameBudget - elapsed;
                if (remainingBudget < 0.3)
                {
                    entry.NeedsClose = true;
                    PendingClose.Enqueue(key);
                    return; // budget used up: continue on the next frame
                }
                if (ParkPendingViewClose(entry.View, remainingBudget))
                {
                    entry.NeedsClose = true;
                    PendingClose.Enqueue(key);
                    return; // budget spent parking this view's item views
                }
                CloseQuietly(entry.View);
            }
        }
        catch (Exception ex)
        {
            LogError("drain-urgent", ex);
        }
    }

    /// <summary>
    /// Kills grid item views of a pending SearchableSlotView in a small time-budgeted chunk and removes
    /// them from GridView.ItemViews. Returns true while item views remain (the view stays queued for the
    /// next idle frame); returns false when the view can be closed normally on this frame.
    /// </summary>
    private static bool StagePendingViewClose(SlotView view, double budgetMs)
    {
        try
        {
            if (view is not SearchableSlotView ssv) return false;
            var siv = ssv._searchableItemView;
            if (siv == null || siv.Pointer == IntPtr.Zero) return false;
            var grids = siv._containedGridsView;
            if (grids == null || grids.Pointer == IntPtr.Zero) return false;
            var gvs = grids.GridViews;
            if (gvs == null) return false;

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            int remaining = 0;
            for (int i = 0; i < gvs.Length; i++)
            {
                var gv = gvs[i];
                if (gv == null || gv.Pointer == IntPtr.Zero) continue;
                var dict = gv.ItemViews;
                if (dict == null || dict.Count == 0) continue;

                var keys = new List<string>(dict.Count);
                foreach (var pair in dict) keys.Add(pair.Key);
                for (int k = 0; k < keys.Count; k++)
                {
                    string id = keys[k];
                    if (!dict.TryGetValue(id, out var iv)) continue;
                    dict.Remove(id);
                    if (iv != null && iv.Pointer != IntPtr.Zero && iv.m_CachedPtr != IntPtr.Zero)
                    {
                        try { iv.Kill(); }
                        catch (Exception ex) { LogError("stage-kill", ex); }
                    }
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= budgetMs)
                    {
                        for (int j = i; j < gvs.Length; j++)
                        {
                            var g2 = gvs[j];
                            if (g2 == null || g2.Pointer == IntPtr.Zero) continue;
                            var d2 = g2.ItemViews;
                            if (d2 != null) remaining += d2.Count;
                        }
                        return remaining > 0;
                    }
                }
            }
            return false; // all grids emptied within budget: close the view on this frame
        }
        catch (Exception ex)
        {
            LogError("stage-pending", ex);
            return false;
        }
    }

    // ---- Urgent teardown parking (cheap detach now, ItemView.Kill on following quiet frames) ----

    private static void ClearParkedKills()
    {
        for (int i = 0; i < ParkedKills.Count; i++)
        {
            var iv = ParkedKills[i];
            try { if (iv != null && iv.Pointer != IntPtr.Zero && iv.m_CachedPtr != IntPtr.Zero) iv.Kill(); } catch { }
        }
        ParkedKills.Clear();
        try
        {
            if (_parkRoot != null && _parkRoot.Pointer != IntPtr.Zero && _parkRoot.m_CachedPtr != IntPtr.Zero)
                UnityEngine.Object.Destroy(_parkRoot);
        }
        catch { }
        _parkRoot = null;
    }

    private static GameObject? EnsureParkRoot()
    {
        if (_parkRoot != null && _parkRoot.Pointer != IntPtr.Zero && _parkRoot.m_CachedPtr != IntPtr.Zero) return _parkRoot;
        try
        {
            var go = new GameObject("TSB_ParkedItemViews");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.SetActive(false);
            _parkRoot = go;
            return go;
        }
        catch (Exception ex)
        {
            LogError("park-root", ex);
            return null;
        }
    }

    private static bool ParkItemView(ItemView? iv)
    {
        if (iv == null || iv.Pointer == IntPtr.Zero || iv.m_CachedPtr == IntPtr.Zero) return false;
        try
        {
            var go = iv.gameObject;
            if (go == null || go.Pointer == IntPtr.Zero || go.m_CachedPtr == IntPtr.Zero) return false;
            if (go.activeSelf) go.SetActive(false);
            var root = EnsureParkRoot();
            if (root != null) iv.transform.SetParent(root.transform, false);
            ParkedKills.Add(iv);
            return true;
        }
        catch (Exception ex)
        {
            LogError("park-itemview", ex);
            return false;
        }
    }

    /// <summary>
    /// Urgent-mode variant of StagePendingViewClose: instead of killing grid item views within the frame
    /// budget, parks every item view (deactivate + detach from the grid, cheap) so the grid/slot view can be
    /// closed and reused by the next corpse immediately; ItemView.Kill runs later on quiet frames.
    /// Returns true while item views remain in the grids (budget used up before all could be parked).
    /// </summary>
    private static bool ParkPendingViewClose(SlotView view, double budgetMs)
    {
        try
        {
            if (view is not SearchableSlotView ssv) return false;
            var siv = ssv._searchableItemView;
            if (siv == null || siv.Pointer == IntPtr.Zero) return false;
            var grids = siv._containedGridsView;
            if (grids == null || grids.Pointer == IntPtr.Zero) return false;
            var gvs = grids.GridViews;
            if (gvs == null) return false;

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < gvs.Length; i++)
            {
                var gv = gvs[i];
                if (gv == null || gv.Pointer == IntPtr.Zero) continue;
                var dict = gv.ItemViews;
                if (dict == null || dict.Count == 0) continue;
                var keys = new List<string>(dict.Count);
                foreach (var pair in dict) keys.Add(pair.Key);
                for (int k = 0; k < keys.Count; k++)
                {
                    string id = keys[k];
                    if (!dict.TryGetValue(id, out var iv)) continue;
                    dict.Remove(id);
                    ParkItemView(iv);
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= budgetMs)
                    {
                        int remaining = 0;
                        for (int j = i; j < gvs.Length; j++)
                        {
                            var g2 = gvs[j];
                            if (g2 == null || g2.Pointer == IntPtr.Zero) continue;
                            var d2 = g2.ItemViews;
                            if (d2 != null) remaining += d2.Count;
                        }
                        if (remaining > 0) return true;
                        if (dict.Count > 0) return true;
                    }
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LogError("park-pending", ex);
            return false;
        }
    }

    /// <summary>
    /// Creates every queued deferred item/slot view synchronously (used before the corpse is held closed or
    /// reused so the kept UI is complete; normally the queues are already empty by then).
    /// </summary>
    private static void FlushDeferredItemViews()
    {
        if (DeferredItemViews.Count == 0 && DeferredSlotIcons.Count == 0) return;
#if TSB_DIAG
        _diagDeferredFlushedGrid += DeferredItemViews.Count;
        _diagDeferredFlushedSlot += DeferredSlotIcons.Count;
#endif
        try
        {
            while (DeferredItemViews.Count > 0)
            {
                int last = DeferredItemViews.Count - 1;
                var e = DeferredItemViews[last];
                DeferredItemViews.RemoveAt(last);
                try { CreateDeferredItemView(ref e); }
                catch (Exception ex) { LogError("deferred-flush", ex); }
            }
            while (DeferredSlotIcons.Count > 0)
            {
                var e = DeferredSlotIcons[0];
                DeferredSlotIcons.RemoveAt(0);
                try { CreateDeferredSlotIcon(ref e); }
                catch (Exception ex) { LogError("deferred-flush-slot", ex); }
            }
        }
        catch (Exception ex)
        {
            LogError("deferred-flush-outer", ex);
        }
    }
}
