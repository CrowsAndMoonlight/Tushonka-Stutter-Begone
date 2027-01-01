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
/// Deferred grid item-view / slot-icon creation within in-raid loot Show scopes (time-budgeted
/// creation, cancellation and flushing). Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    // ---- Deferred grid item-view creation (heavy corpse grids) ----

    internal static void EnableGridDeferral(bool enabled)
    {
        _gridDeferOk = enabled;
    }

    internal static void EnableSlotDeferral(bool enabled)
    {
        _slotDeferOk = enabled;
    }

    internal static void EnableUiBlurSuppression(bool enabled)
    {
        _uiBlurSuppressOk = enabled;
    }

    /// <summary>CameraManager.Blur(true) prefix: true skips the original call so the UI blur never turns on.</summary>
    internal static bool SuppressInventoryBlur()
    {
        if (!FeatureAllowed(TsbFeature.DisableUiBlur) || !_uiBlurSuppressOk) return false;
#if TSB_DIAG
        _diagBlurSuppressed++;
#endif
        return true;
    }

    internal static void EnterLootDeferScope()
    {
        if (_lootDeferScope == 0) _lootDeferImmediateLeft = DeferredImmediateViewsPerOpen;
        _lootDeferScope++;
        _lootDeferScopeFrame = Time.frameCount;
    }

    internal static void ExitLootDeferScope()
    {
        if (_lootDeferScope > 0) _lootDeferScope--;
    }

    /// <summary>Called from the SimpleStashPanel.Show prefix when the original Show will run in raid.</summary>
    internal static void OnSimpleStashShowEnter()
    {
        if (_worldEnding) return;
        bool deferAllowed = (_gridDeferOk && CompatGuard.Allows(TsbFeature.GridDeferral))
            || (_slotDeferOk && CompatGuard.Allows(TsbFeature.SlotDeferral));
        if (!_enabled || !deferAllowed || !IsTrackedRaidScreenAlive() || _simpleShowDeferArmed)
        {
            if (_enabled) LogOnce("simple-defer-skip", $"loot: defer scope not entered (grid={_gridDeferOk} slot={_slotDeferOk} compat={CompatGuard.DescribeBlocked()} screen={IsTrackedRaidScreenAlive()} armed={_simpleShowDeferArmed})");
            return;
        }
        _simpleShowDeferArmed = true;
        EnterLootDeferScope();
#if TSB_DIAG
        _diagScopeSimple++;
        if (_prebuildActive) _diagScopePrebuild++;
#endif
    }

    internal static void ExitSimpleStashShowDefer()
    {
        if (!_simpleShowDeferArmed) return;
        _simpleShowDeferArmed = false;
        ExitLootDeferScope();
    }

    /// <summary>Called from the ContainersPanel.Show prefix when the original Show will run in raid.</summary>
    internal static void OnContainersShowEnter()
    {
        if (_worldEnding) return;
        bool deferAllowed = (_gridDeferOk && CompatGuard.Allows(TsbFeature.GridDeferral))
            || (_slotDeferOk && CompatGuard.Allows(TsbFeature.SlotDeferral));
        if (!_enabled || !deferAllowed || (!IsTrackedRaidScreenAlive() && !_prebuildActive) || _containersShowDeferArmed) return;
        _containersShowDeferArmed = true;
        EnterLootDeferScope();
#if TSB_DIAG
        _diagScopeContainers++;
        if (_prebuildActive) _diagScopePrebuild++;
#endif
        if (_deferAllGridViewsOnce)
        {
            _deferAllGridViewsOnce = false;
            _lootDeferImmediateLeft = 0; // first player ContainersPanel rebuild: defer all grid item views
        }
    }

    internal static void ExitContainersShowDefer()
    {
        if (!_containersShowDeferArmed) return;
        _containersShowDeferArmed = false;
        ExitLootDeferScope();
    }

    /// <summary>Called from the EquipmentTab.Show prefix when the original Show will run in raid.</summary>
    internal static void OnEquipmentShowEnter()
    {
        if (_worldEnding) return;
        bool deferAllowed = (_gridDeferOk && CompatGuard.Allows(TsbFeature.GridDeferral))
            || (_slotDeferOk && CompatGuard.Allows(TsbFeature.SlotDeferral));
        if (!_enabled || !deferAllowed || (!IsTrackedRaidScreenAlive() && !_prebuildActive) || _equipmentShowDeferArmed) return;
        _equipmentShowDeferArmed = true;
        EnterLootDeferScope();
#if TSB_DIAG
        _diagScopeEquipment++;
        if (_prebuildActive) _diagScopePrebuild++;
#endif
    }

    internal static void ExitEquipmentShowDefer()
    {
        if (!_equipmentShowDeferArmed) return;
        _equipmentShowDeferArmed = false;
        ExitLootDeferScope();
    }

    internal static void OnGridViewShowEnter(GridView? gv, Grid? grid, bool magnify)
    {
        if (_worldEnding) return;
        if (!_enabled || !_gridDeferOk || !CompatGuard.Allows(TsbFeature.GridDeferral) || gv == null || gv.Pointer == IntPtr.Zero) return;
        try
        {
            CancelDeferredItemViewsForGrid(gv.Pointer);
#if TSB_DIAG
            _diagImmediateGridKey = IntPtr.Zero;
#endif
            // LootRadius's fake ReferenceGrid builds its nearby-item views synchronously so the mod's
            // live AddItemView/RemoveItemView updates never race TSB's deferred queue; deferral stays
            // enabled for all normal grids.
            if (LootRadiusCompat.IsFakeGrid(grid)) return;
            // Note: SimpleStashPanel container grids (crates/bags/medbags) report magnify=true (their
            // SearchableItemView has a GridViewMagnifier); deferral is safe there too — the deferred
            // GridView.CreateItemView call is the same path EFT uses for items added to an open grid.
            var coll = grid?.ItemCollection;
            int count = 0;
            try { if (coll != null) count = coll.Count; } catch { }
#if TSB_DIAG
            if (_lootDeferScope > 0)
            {
                _diagGridsInScope++;
                if (count > 0) _diagGridItemsInScope += count;
            }
            else if (_prebuildActive || IsTrackedRaidScreenAlive())
            {
                _diagGridsOutOfScope++;
                if (count > 0) _diagGridItemsOutOfScope += count;
            }
#endif
            if (_lootDeferScope <= 0) return;
            if (count <= 0) return;
            int immediate = Math.Min(count, Math.Max(0, _lootDeferImmediateLeft));
            if (immediate >= count)
            {
                // Whole grid fits in the per-open in-frame budget: nothing deferred for this grid.
                _lootDeferImmediateLeft -= count;
#if TSB_DIAG
                _diagImmediateGridKey = gv.Pointer;
#endif
                return;
            }
            _lootDeferImmediateLeft -= immediate;
            _deferWindowGridKey = gv.Pointer;
            _deferWindowFrame = Time.frameCount;
            _deferImmediateLeft = immediate;
            LogNote("timing", $"defer: grid 0x{gv.Pointer.ToInt64() & 0xFFFFFF:X} has {count} items; {immediate} created in-frame, {count - immediate} over following frames (open budget left {_lootDeferImmediateLeft})");
        }
        catch (Exception ex)
        {
            LogError("gv-show-enter", ex);
        }
    }

    internal static void OnGridViewShowExit(GridView? gv)
    {
        if (_worldEnding) return;
        try
        {
            if (gv != null && _deferWindowGridKey != IntPtr.Zero && gv.Pointer == _deferWindowGridKey)
                _deferWindowGridKey = IntPtr.Zero;
#if TSB_DIAG
            if (gv != null && _diagImmediateGridKey != IntPtr.Zero && gv.Pointer == _diagImmediateGridKey)
                _diagImmediateGridKey = IntPtr.Zero;
#endif
        }
        catch (Exception ex)
        {
            LogError("gv-show-exit", ex);
        }
    }

    /// <summary>
    /// GridView.CreateItemView prefix: inside an in-raid loot/container Show, item views beyond the
    /// per-open in-frame budget are queued and created on following quiet frames instead
    /// (PrepareItems discards the returned ItemView; the same path EFT uses for items added later).
    /// </summary>
    internal static bool TryDeferGridItemView(GridView? gv, Item? item, ItemUiContext? itemUiContext, IItemOwner? itemOwner)
    {
        if (_worldEnding) return false;
        if (_deferCreatingGridItemView) return false;
        if (!_enabled || !_gridDeferOk || !CompatGuard.Allows(TsbFeature.GridDeferral) || gv == null || item == null) return false;
        try
        {
            if (_deferWindowGridKey == IntPtr.Zero || gv.Pointer != _deferWindowGridKey)
            {
#if TSB_DIAG
                if (_diagImmediateGridKey != IntPtr.Zero && gv.Pointer == _diagImmediateGridKey)
                {
                    _diagGridItemsImmediate++;
                }
                else if (_prebuildActive || IsTrackedRaidScreenAlive())
                {
                    _diagGridItemViewsOutsideScope++;
                    LogOnce("diag-grid-outside-scope", $"defer-coverage: grid item view created outside defer scope (grid=0x{gv.Pointer.ToInt64() & 0xFFFFFF:X}, scope={_lootDeferScope}, prebuild={_prebuildActive}, screen={IsTrackedRaidScreenAlive()}, f={Time.frameCount})");
                }
#endif
                return false;
            }
            if (_deferImmediateLeft > 0)
            {
                _deferImmediateLeft--;
#if TSB_DIAG
                _diagGridItemsImmediate++;
#endif
                return false;
            }
            if (DeferredItemViews.Count >= DeferredItemViewMaxQueue)
            {
#if TSB_DIAG
                _diagGridQueueFull++;
                LogOnce("diag-grid-queue-full", $"defer-coverage: grid item view queue full, created in-frame (grid=0x{gv.Pointer.ToInt64() & 0xFFFFFF:X}, queued={DeferredItemViews.Count}, f={Time.frameCount})");
#endif
                return false;
            }
            DeferredItemViews.Add(new DeferredItemView
            {
                GridKey = gv.Pointer,
                Grid = gv,
                Item = item,
                ItemUiContext = itemUiContext!,
                ItemOwner = itemOwner!,
            });
#if TSB_DIAG
            _diagGridItemsQueued++;
#endif
            return true;
        }
        catch (Exception ex)
        {
            LogError("defer-itemview", ex);
            return false;
        }
    }

    internal static void CancelDeferredItemViewsForGrid(IntPtr gridKey)
    {
        if (DeferredItemViews.Count == 0 || gridKey == IntPtr.Zero) return;
        try
        {
            int removed = 0;
            for (int i = DeferredItemViews.Count - 1; i >= 0; i--)
            {
                if (DeferredItemViews[i].GridKey == gridKey)
                {
                    DeferredItemViews.RemoveAt(i);
                    removed++;
                }
            }
#if TSB_DIAG
            _diagDeferredCancelledGrid += removed;
#endif
        }
        catch (Exception ex) { LogError("defer-cancel", ex); }
    }

    /// <summary>
    /// SlotView.CreateItemView prefix: inside any in-raid loot/container Show (corpse rebuild, container
    /// loot, player ContainersPanel / EquipmentTab), slot icon views are queued and created on following
    /// quiet frames instead. SearchableSlotView icons re-apply their search-overlay state after deferred
    /// creation; unknown derived slot views stay in-frame.
    /// </summary>
    internal static bool TryDeferSlotItemView(SlotView? slotView, Item? item, IItemOwner? itemOwner)
    {
        if (_worldEnding) return false;
        if (!_enabled || !_slotDeferOk || !CompatGuard.Allows(TsbFeature.SlotDeferral) || _deferSlotCreating || slotView == null || item == null) return false;
        if (slotView.Pointer == IntPtr.Zero || item.Pointer == IntPtr.Zero) return false;
        try
        {
#if TSB_DIAG
            bool diagRaidUi = _prebuildActive || IsTrackedRaidScreenAlive();
#endif
            if (_lootDeferScope <= 0)
            {
#if TSB_DIAG
                if (diagRaidUi)
                {
                    _diagSlotIconsOutOfScope++;
                    LogOnce("diag-slot-outside-scope", $"defer-coverage: slot icon created outside defer scope (slot=0x{slotView.Pointer.ToInt64() & 0xFFFFFF:X}, prebuild={_prebuildActive}, screen={IsTrackedRaidScreenAlive()}, f={Time.frameCount})");
                }
#endif
                return false;
            }
            var type = slotView.GetType();
            if (type != typeof(SlotView) && type != typeof(SearchableSlotView))
            {
#if TSB_DIAG
                if (diagRaidUi) _diagSlotIconsUnknownType++;
#endif
                return false;
            }
            if (DeferredSlotIcons.Count >= DeferredSlotIconMaxQueue)
            {
#if TSB_DIAG
                if (diagRaidUi)
                {
                    _diagSlotIconQueueFull++;
                    LogOnce("diag-slot-queue-full", $"defer-coverage: slot icon queue full, created in-frame (slot=0x{slotView.Pointer.ToInt64() & 0xFFFFFF:X}, queued={DeferredSlotIcons.Count}, f={Time.frameCount})");
                }
#endif
                return false;
            }
            DeferredSlotIcons.Add(new DeferredSlotItemView
            {
                SlotView = slotView,
                Item = item,
                ItemOwner = itemOwner!,
            });
#if TSB_DIAG
            if (diagRaidUi) _diagSlotIconsQueued++;
#endif
            return true;
        }
        catch (Exception ex)
        {
            LogError("defer-slot", ex);
            return false;
        }
    }

    internal static void CancelDeferredSlotIconsForSlot(IntPtr slotKey)
    {
        if (DeferredSlotIcons.Count == 0 || slotKey == IntPtr.Zero) return;
        try
        {
            int removed = 0;
            for (int i = DeferredSlotIcons.Count - 1; i >= 0; i--)
            {
                if (DeferredSlotIcons[i].SlotView != null && DeferredSlotIcons[i].SlotView.Pointer == slotKey)
                {
                    DeferredSlotIcons.RemoveAt(i);
                    removed++;
                }
            }
            if (removed > 0)
            {
#if TSB_DIAG
                _diagDeferredCancelledSlot += removed;
#endif
                LogOnce("defer-slot-cancelled", $"defer: SlotView.Close cancelled {removed} pending slot icon(s) before creation");
            }
        }
        catch (Exception ex) { LogError("defer-slot-cancel", ex); }
    }

    internal static void ClearDeferredItemViews()
    {
#if TSB_DIAG
        _diagDeferredClearedGrid += DeferredItemViews.Count;
        _diagDeferredClearedSlot += DeferredSlotIcons.Count;
#endif
        if (DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0)
            LogOnce("defer-clear-dropped", $"defer: clear dropped pending views={DeferredItemViews.Count} slotIcons={DeferredSlotIcons.Count}");
        DeferredItemViews.Clear();
        DeferredSlotIcons.Clear();
        _deferWindowGridKey = IntPtr.Zero;
        _deferWindowFrame = 0;
        _deferImmediateLeft = 0;
        _deferCreatingGridItemView = false;
#if TSB_DIAG
        _diagImmediateGridKey = IntPtr.Zero;
#endif
        _lootDeferScope = 0;
        _lootDeferScopeFrame = 0;
        _lootDeferImmediateLeft = 0;
        _simpleShowDeferArmed = false;
        _containersShowDeferArmed = false;
        _equipmentShowDeferArmed = false;
        _parkedRequestFrame = 0;
        _parkedOpenFrame = 0;
        _deferAllGridViewsOnce = false;
    }

    private static bool CreateDeferredItemView(ref DeferredItemView e)
    {
        if (e.Grid == null || e.Grid.Pointer == IntPtr.Zero || e.Grid.m_CachedPtr == IntPtr.Zero) return false;
        if (e.Item == null || e.Item.Pointer == IntPtr.Zero) return false;
        var grid = e.Grid.Grid;
        if (grid == null || grid.Pointer == IntPtr.Zero) return false;
        var coll = grid.ItemCollection;
        if (coll == null) return false;
        LocationInGrid loc;
        if (!coll.Items.TryGetValue(e.Item, out loc)) return false; // item was moved out of this grid
        string id = e.Item.Id;
        ItemView? existing;
        if (!string.IsNullOrEmpty(id) && e.Grid.ItemViews != null && e.Grid.ItemViews.TryGetValue(id, out existing) && existing != null) return false; // view already exists
        _deferCreatingGridItemView = true;
        try { e.Grid.CreateItemView(e.Item, loc, e.ItemUiContext, e.ItemOwner); }
        finally { _deferCreatingGridItemView = false; }
        return true;
    }

    private static bool CreateDeferredSlotIcon(ref DeferredSlotItemView e)
    {
        var sv = e.SlotView;
        if (sv == null || sv.Pointer == IntPtr.Zero || sv.m_CachedPtr == IntPtr.Zero) return false;
        if (e.Item == null || e.Item.Pointer == IntPtr.Zero) return false;
        if (sv.ItemView != null) return false; // view already exists (e.g. slot add handler)
        var slot = sv.Slot;
        if (slot == null || slot.Pointer == IntPtr.Zero) return false;
        var contained = slot.ContainedItem;
        if (contained == null || contained.Pointer != e.Item.Pointer)
        {
            LogOnce("defer-slot-item-changed", "defer: queued slot icon dropped (slot item changed/removed before creation)");
            return false; // item gone/changed
        }
        if (!sv._isOpen)
        {
            LogOnce("defer-slot-closed", "defer: queued slot icon dropped (slot view closed before creation)");
            return false;
        }
        _deferSlotCreating = true;
        try
        {
            sv.CreateItemView(e.Item, e.ItemOwner);
            if (sv is SearchableSlotView ssv)
            {
                // The container icon was skipped during Show while this handler ran with a null ItemView;
                // re-apply the current search overlay/progress state now that the icon exists.
                try { ssv.SearchOperationsChangedHandler(); }
                catch (Exception ex) { LogError("deferred-slot-search", ex); }
            }
        }
        finally { _deferSlotCreating = false; }
        return true;
    }

    private static void TickDeferredItemViews()
    {
        try
        {
            // Safety: a deferral window only spans one synchronous GridView.Show call, and a defer scope
            // only spans one synchronous container Show call.
            if (_deferWindowGridKey != IntPtr.Zero && Time.frameCount > _deferWindowFrame + 1)
                _deferWindowGridKey = IntPtr.Zero;
            if (_lootDeferScope > 0 && Time.frameCount > _lootDeferScopeFrame + 1)
            {
                _lootDeferScope = 0;
                _lootDeferImmediateLeft = 0;
                _simpleShowDeferArmed = false;
                _containersShowDeferArmed = false;
                _equipmentShowDeferArmed = false;
            }
            if (!_enabled || (DeferredItemViews.Count == 0 && DeferredSlotIcons.Count == 0 && ParkedKills.Count == 0)) return;
            bool preOpenParkedFrame = _parkedRequestFrame > 0 && Time.frameCount == _parkedRequestFrame + 1;
            if (!preOpenParkedFrame && !BackgroundQuiet)
            {
#if TSB_DIAG
                _diagGateSkipDeferral++;
#endif
                return;
            }
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            // Slot icons first (equipment/container icons), then deferred grid item views (backpack first),
            // then kills of item views parked during an urgent held-corpse teardown.
            while (DeferredSlotIcons.Count > 0)
            {
                var e = DeferredSlotIcons[0];
                DeferredSlotIcons.RemoveAt(0);
                bool slotCreated = false;
                try { slotCreated = CreateDeferredSlotIcon(ref e); }
                catch (Exception ex) { LogError("deferred-slot-create", ex); }
#if TSB_DIAG
                if (slotCreated) _diagDeferredSlotCreated++;
                else _diagDeferredSlotDropped++;
#endif
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (elapsed >= _deferredItemViewBudgetMs) return;
            }
            while (DeferredItemViews.Count > 0)
            {
                int last = DeferredItemViews.Count - 1;
                var e = DeferredItemViews[last];
                DeferredItemViews.RemoveAt(last);
                bool gridCreated = false;
                try { gridCreated = CreateDeferredItemView(ref e); }
                catch (Exception ex) { LogError("deferred-create", ex); }
#if TSB_DIAG
                if (gridCreated) _diagDeferredGridCreated++;
                else _diagDeferredGridDropped++;
#endif
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (elapsed >= _deferredItemViewBudgetMs) return;
            }
            while (ParkedKills.Count > 0 && Time.frameCount != _parkedRequestFrame && Time.frameCount != _parkedOpenFrame)
            {
                var iv = ParkedKills[0];
                ParkedKills.RemoveAt(0);
                try
                {
                    if (iv != null && iv.Pointer != IntPtr.Zero && iv.m_CachedPtr != IntPtr.Zero) iv.Kill();
                }
                catch (Exception ex) { LogError("parked-kill", ex); }
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (elapsed >= _deferredItemViewBudgetMs) return;
            }
        }
        catch (Exception ex)
        {
            LogError("deferred-tick", ex);
        }
    }
}
