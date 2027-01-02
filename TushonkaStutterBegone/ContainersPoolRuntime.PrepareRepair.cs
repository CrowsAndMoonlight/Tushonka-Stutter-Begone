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
/// Defensive GridView.PrepareItems recovery for EFT's rare 'Collection was modified' abort
/// (queues missing item views through the deferred creation path). Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    /// <summary>
    /// Defensive recovery for EFT's rare "Collection was modified" exception from GridView.PrepareItems
    /// during a searchable-container search completion. The vanilla loop aborts after creating the first
    /// views, leaving later items without GridItemViews until the container is reopened. A Harmony
    /// finalizer on GridView.PrepareItems calls this for tracked raid loot grids: the exception is
    /// suppressed and missing item views are queued through the normal deferred creation path so they
    /// appear on the next quiet frames. Returns true when the exception was handled and can be suppressed.
    /// </summary>
    internal static bool TryRepairPrepareItemsAfterException(GridView? gv, Exception? ex)
    {
        if (_worldEnding) return false;
        if (!_enabled || !CompatGuard.Allows(TsbFeature.PrepareRepair) || gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) return false;
        if (!IsPrepareItemsCollectionModified(ex)) return false;
        try
        {
            if (!IsTrackedRaidScreenAlive()) return false;
            var grid = gv.Grid;
            if (grid == null || grid.Pointer == IntPtr.Zero) return false;
            // Tracked loot/corpse grids, plus LootRadius's nearby-items ReferenceGrid while its
            // compatibility is active: that grid is shown during a plain Gear open where none of the
            // loot flags are set yet (LootRadius's SimpleStashPanel.Show is still running).
            if (!(_simpleLootShown || _complexPanelShown || _lootShown || _corpseHeld) && !LootRadiusCompat.IsFakeGrid(grid)) return false;
            bool handledAll;
            int queued = QueueMissingItemViews(gv, out handledAll);
            LogNote("diag", $"prepare-repair f={Time.frameCount} grid=0x{gv.Pointer.ToInt64():X} queued={queued} handled={handledAll} ex={ex!.GetType().Name}: {ex.Message}");
            return handledAll;
        }
        catch (Exception e)
        {
            LogError("prepare-repair", e);
            return false;
        }
    }

    /// <summary>
    /// True for EFT's "Collection was modified" InvalidOperationException from GridView.PrepareItems.
    /// IL2CPP methods surface native exceptions as Il2CppException whose message embeds the original
    /// "System.InvalidOperationException: Collection was modified…" text (and stack), so check both the
    /// managed type and wrapped exception messages.
    /// </summary>
    private static bool IsPrepareItemsCollectionModified(Exception? ex)
    {
        if (ex == null) return false;
        try
        {
            var inner = ex;
            for (int depth = 0; inner != null && depth < 5; depth++, inner = inner.InnerException)
            {
                string? msg = inner.Message;
                if (inner is InvalidOperationException && LooksLikeCollectionModifiedMessage(msg)) return true;
                if (LooksLikeCollectionModifiedWrapped(msg)) return true;
            }
        }
        catch { }
        return false;
    }

    private static bool LooksLikeCollectionModifiedMessage(string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        return message!.IndexOf("Collection was modified", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool LooksLikeCollectionModifiedWrapped(string? message)
    {
        if (!LooksLikeCollectionModifiedMessage(message)) return false;
        return message!.IndexOf("InvalidOperationException", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static int QueueMissingItemViews(GridView gv, out bool handledAll)
    {
        int queued = 0;
        handledAll = true;
        try
        {
            var grid = gv.Grid;
            var coll = grid?.ItemCollection;
            var list = coll?.ItemsList;
            if (list == null) return 0;
            var views = gv.ItemViews;
            var itemUi = gv._itemUiContext;
            // GridView._itemOwner is the owner PrepareItems itself passes to CreateItemView; reuse it so
            // repaired item views are fully interactive instead of being created with a null owner.
            IItemOwner? itemOwner = null;
            try { itemOwner = gv._itemOwner; } catch { }
            int n = list.Count;
            if (n <= 0) return 0;
            var items = new Item[n];
            for (int i = 0; i < n; i++) items[i] = list[i];
            for (int i = 0; i < n; i++)
            {
                var item = items[i];
                if (item == null || item.Pointer == IntPtr.Zero) continue;
                string id = item.Id ?? string.Empty;
                if (!string.IsNullOrEmpty(id) && views != null && views.TryGetValue(id, out var existing) && existing != null) continue;
                bool alreadyQueued = false;
                for (int k = 0; k < DeferredItemViews.Count; k++)
                {
                    var q = DeferredItemViews[k];
                    if (q.GridKey == gv.Pointer && q.Item != null && q.Item.Pointer == item.Pointer) { alreadyQueued = true; break; }
                }
                if (alreadyQueued) continue;
                if (DeferredItemViews.Count >= DeferredItemViewMaxQueue)
                {
                    handledAll = false;
                    break;
                }
                DeferredItemViews.Add(new DeferredItemView
                {
                    GridKey = gv.Pointer,
                    Grid = gv,
                    Item = item,
                    ItemUiContext = itemUi!,
                    ItemOwner = itemOwner!,
                });
                queued++;
            }
        }
        catch (Exception ex)
        {
            handledAll = false;
            LogError("prepare-repair-queue", ex);
        }
        return queued;
    }
}
