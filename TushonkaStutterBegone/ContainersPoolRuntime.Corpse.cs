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
/// Corpse loot keep-alive: ComplexStashPanel EquipmentTab clone reuse, fast Show, held-corpse
/// loot UI reuse and Close/UnConfigure interception. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    // ---- Corpse ComplexStashPanel EquipmentTab clone keep-alive (raid only) ----

    private static bool IsTrackedRaidScreenAlive()
    {
        if (_worldEnding) return false;
        return _screenKey != IntPtr.Zero && _screenRef != null && IsScreenAlive(_screenRef);
    }

    private static bool IsAliveTab(EquipmentTab? tab)
    {
        return tab != null && tab.Pointer != IntPtr.Zero && tab.m_CachedPtr != IntPtr.Zero;
    }

    /// <summary>Native identity comparison for IL2CPP component wrappers (managed reference equality is not reliable).</summary>
    private static bool SameNative(Component? a, Component? b)
    {
        if (a == null || b == null) return a == null && b == null;
        try { return a.Pointer == b.Pointer; } catch { return false; }
    }

    private static void RestoreComplexPanelIfNeeded()
    {
        if (!_complexPanelMoved) return;
        var p = _complexPanelRef;
        try
        {
            if (p != null && p.Pointer != IntPtr.Zero && p.m_CachedPtr != IntPtr.Zero && p._complexPanel != null)
                p._complexPanel.transform.localPosition = _complexPanelHomeLocalPos;
        }
        catch { }
        _complexPanelMoved = false;
    }

    // ---- Held corpse loot UI (unchanged same-corpse reopen skips the rebuild) ----

    /// <summary>
    /// True when one of the corpse's searchable container views (rig/pockets/backpack/secure container)
    /// has a search operation in progress. Vanilla close cancels it through SearchableView.Close ->
    /// StopSearching; the held-intact close keeps views open, so those closes must not be held.
    /// </summary>
    private static bool IsAnyCorpseSearchActive(ComplexStashPanel panel)
    {
        try
        {
            var dict = panel._containersPanel?._slotViews;
            if (dict == null) return false;
            foreach (var pair in dict)
            {
                if (pair.Value is not SearchableSlotView ssv) continue;
                var siv = ssv._searchableItemView;
                if (siv == null || siv.Pointer == IntPtr.Zero) continue;
                var sv = siv._searchableView;
                if (sv == null || sv.Pointer == IntPtr.Zero) continue;
                var sc = sv._searchController;
                var item = sv._item;
                if (sc == null || item == null || item.Pointer == IntPtr.Zero) continue;
                var ops = sc.SearchOperations;
                if (ops == null) continue;
                foreach (var op in ops)
                {
                    if (op == null) continue;
                    var opItem = op.Item;
                    if (opItem != null && opItem.Pointer == item.Pointer) return true;
                }
            }
        }
        catch (Exception ex)
        {
            LogError("search-active", ex);
        }
        return false;
    }

    private static List<string>? CaptureCorpseItemIds(InventoryEquipment? equipment)
    {
        if (equipment == null || equipment.Pointer == IntPtr.Zero) return null;
        try
        {
            var ids = new List<string>();
            var visited = new HashSet<IntPtr>();
            var stack = new Stack<Item>();
            stack.Push(equipment);
            while (stack.Count > 0)
            {
                var it = stack.Pop();
                if (it == null || it.Pointer == IntPtr.Zero || !visited.Add(it.Pointer)) continue;
                try
                {
                    string id = it.Id;
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
                catch { }
                if (it is CompoundItem compound)
                {
                    try
                    {
                        var slots = compound.Slots;
                        if (slots != null)
                        {
                            for (int i = 0; i < slots.Length; i++)
                            {
                                var si = slots[i]?.ContainedItem;
                                if (si != null && si.Pointer != IntPtr.Zero) stack.Push(si);
                            }
                        }
                    }
                    catch (Exception ex) { LogError("corpse-snapshot-slots", ex); }
                    try
                    {
                        var containers = compound.Containers;
                        if (containers != null)
                        {
                            foreach (var c in containers)
                            {
                                if (c == null) continue;
                                var cItems = c.Items;
                                if (cItems == null) continue;
                                foreach (var ci in cItems)
                                    if (ci != null && ci.Pointer != IntPtr.Zero) stack.Push(ci);
                            }
                        }
                    }
                    catch (Exception ex) { LogError("corpse-snapshot-containers", ex); }
                }
            }
            ids.Sort(StringComparer.Ordinal);
            return ids;
        }
        catch (Exception ex)
        {
            LogError("corpse-snapshot", ex);
            return null;
        }
    }

    private static bool CanReuseHeldCorpse(ComplexStashPanel panel, InventoryController? inventoryController, InventoryEquipment? equipment, ItemUiContext? itemUiContext)
    {
        try
        {
            if (!_corpseHeld || panel.Pointer != _complexPanelKey) return false;
            if (equipment == null || equipment.Pointer == IntPtr.Zero || equipment.Pointer != _corpseHeldEquipmentKey) return false;
            if (inventoryController == null || panel._inventoryController == null || inventoryController.Pointer != panel._inventoryController.Pointer) return false;
            if (itemUiContext == null || panel._itemUiContext == null || itemUiContext.Pointer != panel._itemUiContext.Pointer) return false;
            if (!IsAliveTab(_corpseTab) || panel._equipmentPanel == null || panel._equipmentPanel.Pointer != _corpseTab!.Pointer) return false;
            if (panel._equipment == null || panel._equipment.Pointer != _corpseHeldEquipmentKey) return false;
            if (panel._equipmentContext == null || panel._containersPanel == null || panel._complexPanel == null || panel.UI == null) return false;
            if (!IsTrackedRaidScreenAlive()) return false;
            var snapshot = _corpseHeldItemIds;
            if (snapshot == null) return false;
            var now = CaptureCorpseItemIds(equipment);
            if (now == null || now.Count != snapshot.Count) return false;
            for (int i = 0; i < snapshot.Count; i++)
                if (!string.Equals(snapshot[i], now[i], StringComparison.Ordinal)) return false;
            return true;
        }
        catch (Exception ex)
        {
            LogError("held-reuse-check", ex);
            return false;
        }
    }

    private static void RestoreHeldCorpseForReuse(ComplexStashPanel panel, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance, ItemUiContext? itemUiContext)
    {
        try
        {
            try
            {
                if (_complexPanelMoved && panel._complexPanel != null)
                {
                    panel._complexPanel.transform.localPosition = _complexPanelHomeLocalPos;
                    _complexPanelMoved = false;
                }
            }
            catch (Exception ex) { LogError("held-reuse-move", ex); }
            if (inventoryController != null) panel._inventoryController = inventoryController;
            if (skills != null) panel._skills = skills;
            if (insurance != null) panel._insurance = insurance;
            try
            {
                if (!panel.gameObject.activeSelf) panel.gameObject.SetActive(true);
                if (panel._complexPanel != null && !panel._complexPanel.activeSelf) panel._complexPanel.SetActive(true);
            }
            catch (Exception ex) { LogError("held-reuse-active", ex); }
            // panel.UI was disposed at close (which unregistered the loot ItemContext); re-register the
            // original context the kept views are bound to (the new open's context is a fresh object).
            try
            {
                panel._itemUiContext?.RegisterView(panel._equipmentContext);
                var captured = panel;
                panel.UI.AddDisposable(new Action(() =>
                {
                    try { captured._itemUiContext?.UnregisterView(captured._equipmentContext); } catch { }
                }));
            }
            catch (Exception ex) { LogError("held-reuse-register", ex); }
            _corpseHeld = false;
            _corpseHeldItemIds = null;
            _complexPanelShown = true;
            _complexKeptForTabSwitch = false;
            if (_tabSwitchKeepLoot) _tabSwitchKeepLoot = false;
            LogNote("corpse", $"unchanged corpse reopened; held loot UI reused (full rebuild skipped, f={Time.frameCount})");
        }
        catch (Exception ex)
        {
            LogError("held-reuse", ex);
        }
    }

    /// <summary>
    /// Tears down the held corpse loot UI (called when another inventory/loot panel opens, or when a
    /// different/changed corpse is shown on the tracked panel). Detaches the pooled slot views, hides the
    /// clone tab, disposes the containers panel UI and restores the vanilla null refs (UnConfigure). When
    /// <paramref name="urgent"/> is true (another corpse is about to rebuild in a couple of frames), the
    /// tab hide runs immediately and pending slot-view closes use a larger per-frame budget for a few
    /// frames so the pooled views are released before that corpse's ContainersPanel.Show reuses them.
    /// </summary>
    private static void TeardownHeldCorpseLoot(string reason, bool urgent)
    {
        if (!_corpseHeld) return;
        _corpseHeld = false;
        _corpseHeldItemIds = null;
        _complexPanelShown = false;
        _complexKeptForTabSwitch = false;
        ClearDeferredItemViews(); // pending item views belong to the held UI being torn down
        var panel = _complexPanelRef;
        try
        {
            if (panel != null && panel.Pointer != IntPtr.Zero && panel.m_CachedPtr != IntPtr.Zero && panel.Pointer == _complexPanelKey)
            {
                _corpseTabHidePending = true;
                _corpseTabHideDelay = urgent ? 0 : PendingCloseDelayFrames;
                if (urgent)
                {
                    FlushCorpseTabHide(reason);
                    _urgentCloseUntilFrame = Time.frameCount + 8;
                    _pendingCloseDelayFrames = 0;
                    // Do not drain parked item-view kills on the request/teardown frame or on the open frame
                    // itself (the ItemsPanel rebuild happens 2 frames after the request). They may drain on the
                    // quiet pre-open frame in between (returning item views to EFT's asset pool before the open)
                    // and on following quiet frames.
                    _parkedRequestFrame = Time.frameCount;
                    _parkedOpenFrame = Time.frameCount + 2;
                }
                try { panel._containersPanel?.Close(); }
                catch (Exception ex) { LogError("held-close-containers-" + reason, ex); }
                try { panel.UI.Dispose(); }
                catch (Exception ex) { LogError("held-close-ui-" + reason, ex); }
                try { panel.UnConfigure(); }
                catch (Exception ex) { LogError("held-unconfigure-" + reason, ex); }
                LogNote("corpse", $"held corpse loot torn down ({reason}, urgent={urgent}, f={Time.frameCount})");
            }
            else
            {
                _corpseTabHidePending = false;
                _corpseTabHideDelay = 0;
                _complexPanelKey = IntPtr.Zero;
                _complexPanelRef = null;
                _corpseTab = null;
                LogNote("corpse", $"held corpse loot state cleared ({reason}, panel not alive)");
            }
        }
        catch (Exception ex) { LogError("held-teardown-" + reason, ex); }
    }

    /// <summary>Called before ComplexStashPanel.Show (both fast path and native fallback): if our custom
    /// Close hid the complex panel off-canvas, restore it first.</summary>
    internal static void OnComplexStashShowEnter(ComplexStashPanel? panel)
    {
        if (_worldEnding) return;
        try
        {
            if (!FeatureAllowed(TsbFeature.KeepCorpse) || ErrorsTripped(GuardFeature.ComplexShowEnter) || panel == null || panel.Pointer == IntPtr.Zero) return;
            if (_complexPanelKey == IntPtr.Zero || panel.Pointer != _complexPanelKey) return;
            if (!_complexPanelMoved) return;
            if (panel._complexPanel == null) { _complexPanelMoved = false; return; }
            panel._complexPanel.transform.localPosition = _complexPanelHomeLocalPos;
            _complexPanelMoved = false;
        }
        catch (Exception ex) { NoteError(GuardFeature.ComplexShowEnter, ex); }
    }

    /// <summary>
    /// ComplexStashPanel.Show prefix hook. Corpse loot panels normally Object.Instantiate a full copy of
    /// the Gear Panel Template on every open (~10-12 ms). Reuse the clone kept alive from the previous
    /// corpse instead (the kept clone is still referenced by panel._equipmentPanel).
    /// </summary>
    internal static bool TryFastComplexStashShow(
        ComplexStashPanel? panel, InventoryController? inventoryController, ItemContext? equipmentContext,
        InventoryEquipment? equipment, SkillManager? skills, InsuranceCompany? insurance, ItemUiContext? itemUiContext)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepCorpse) || ErrorsTripped(GuardFeature.FastComplexShow) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (!IsTrackedRaidScreenAlive())
            {
                if (_corpseHeld) { _corpseHeld = false; _corpseHeldItemIds = null; }
                LogOnce("corpse-miss-screen", "corpse: reuse miss (raid screen not alive)");
                return false;
            }
            if (_complexPanelKey != panel.Pointer)
            {
                if (_corpseHeld) { _corpseHeld = false; _corpseHeldItemIds = null; }
                LogOnce("corpse-miss-key", $"corpse: reuse miss (panel key changed 0x{_complexPanelKey.ToInt64() & 0xFFFFFF:X} -> 0x{panel.Pointer.ToInt64() & 0xFFFFFF:X})");
                return false;
            }

            // A deferred clone-tab Hide from the previous corpse close must finish before the tab is re-shown.
            FlushCorpseTabHide("show");

            // Held loot UI from the previous close: if this is the same unchanged corpse, reuse everything
            // untouched (the rebuild is skipped entirely). Otherwise tear the held UI down first and fall
            // through to the normal rebuild path below.
            if (_corpseHeld && _complexPanelKey == panel.Pointer)
            {
                if (CanReuseHeldCorpse(panel, inventoryController, equipment, itemUiContext))
                {
                    FlushDeferredItemViews(); // normally empty; guarantees the kept UI is complete before reuse
                    RestoreHeldCorpseForReuse(panel, inventoryController, skills, insurance, itemUiContext);
                    return true;
                }
                TeardownHeldCorpseLoot("corpse-switch", true);
            }

            // Gear <-> Health top-level tab switch: the same corpse loot panel stayed displayed because the
            // preceding ComplexStashPanel.Close (and UnConfigure) was skipped; skip this Show as well so the
            // panel is neither rebuilt nor shown twice (which duplicated container slot views).
            if (_complexKeptForTabSwitch && _complexPanelKey == panel.Pointer && IsTrackedRaidScreenAlive())
            {
                _complexKeptForTabSwitch = false;
                if (panel.gameObject.activeSelf && _complexPanelShown && !_complexPanelMoved
                    && panel._complexPanel != null && panel._complexPanel.activeSelf
                    && panel._equipment != null && panel._equipmentContext != null
                    && panel._inventoryController != null && panel._itemUiContext != null
                    && panel._containersPanel != null && IsAliveTab(_corpseTab))
                {
                    LogOnce("corpse-tabswitch-show-skip", "corpse: kept loot panel across Gear/Health tab switch (ComplexStashPanel.Show skipped)");
                    return true;
                }
            }

            var tab = _corpseTab;
            if (!IsAliveTab(tab)) { LogOnce("corpse-miss-tab", "corpse: reuse miss (kept tab not alive)"); return false; }
            var fieldTab = panel._equipmentPanel;
            if (IsAliveTab(fieldTab) && fieldTab!.Pointer != tab!.Pointer) { LogOnce("corpse-miss-field", "corpse: reuse miss (panel._equipmentPanel points to another tab)"); return false; }
            if (panel._containersPanel == null || panel._complexPanel == null || panel._containerName == null
                || panel._containerNamePanel == null || panel._complexGridName == null || panel.UI == null)
            {
                LogOnce("corpse-miss-fields", "corpse: reuse miss (null panel field)");
                return false;
            }
            if (inventoryController == null || equipmentContext == null || equipment == null || itemUiContext == null) { LogOnce("corpse-miss-args", "corpse: reuse miss (null argument)"); return false; }

            if (_complexPanelMoved)
            {
                panel._complexPanel.transform.localPosition = _complexPanelHomeLocalPos;
                _complexPanelMoved = false;
            }
            panel._equipmentPanel = tab;
            panel._inventoryController = inventoryController;
            panel._equipmentContext = equipmentContext;
            panel._equipment = equipment;
            panel._skills = skills!;
            panel._insurance = insurance!;
            panel._itemUiContext = itemUiContext;

            panel.gameObject.SetActive(true);
            var owner = ContainerExtensions.GetOwner(equipment.Parent);
            panel._containerName.text = owner.ContainerName;
            panel._containerNamePanel.SetActive(owner.Pointer != inventoryController.Pointer);
            panel._complexPanel.SetActive(true);
            EnterLootDeferScope();
#if TSB_DIAG
            _diagScopeComplex++;
#endif
            try
            {
                // Safety: ContainersPanel.Show adds every equipment slot to _slotViews and throws on a
                // duplicate key if stale entries survived a skipped Close (e.g. SlotPool folded by
                // compatibility). Let Close clear/destroy them before re-showing the panel.
                var cp = panel._containersPanel;
                if (cp != null && ((cp._slotViews != null && cp._slotViews.Count > 0) || cp._dogtagSlotView != null))
                {
                    try { cp.Close(); }
                    catch (Exception ex) { LogError("corpse-stale-containers-close", ex); }
                }
                panel._containersPanel.Show(panel._equipmentContext, panel._equipment, inventoryController, skills!, insurance!, true);
                // Destroy any orphan EquipmentTab clone left under _lootPanel (not the source, player tab or
                // this tracked tab) before the tracked clone is moved first; an orphan would intercept clicks.
                DestroyStaleCorpseTabs(panel, tab, "fast-show");
                tab!.transform.SetAsFirstSibling();
                tab.Show(panel._equipmentContext, panel._equipment, inventoryController, skills!, insurance!, true);
            }
            finally { ExitLootDeferScope(); }
            itemUiContext.RegisterView(panel._equipmentContext);
            var captured = panel;
            panel.UI.AddDisposable(new Action(() =>
            {
                try { captured._itemUiContext?.UnregisterView(captured._equipmentContext); } catch { }
            }));
            panel._complexGridName.text = LocalizationManager.Instance.LocalizedValue("LOOT");
            LogOnce("corpse-tab-reuse", "corpse: reused kept EquipmentTab clone (Instantiate skipped)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.FastComplexShow, ex);
            return false;
        }
    }

    internal static void OnComplexStashShowFinished(ComplexStashPanel? panel)
    {
        if (_worldEnding) return;
        try
        {
            if (!FeatureAllowed(TsbFeature.KeepCorpse) || ErrorsTripped(GuardFeature.ComplexShowPost) || panel == null || panel.Pointer == IntPtr.Zero) return;
            if (!IsTrackedRaidScreenAlive()) return;
            var tab = panel._equipmentPanel;
            if (!IsAliveTab(tab)) return;
            if (tab == panel._equipmentPanelSource) return;
            if (_playerEquipmentTabKey != IntPtr.Zero && tab!.Pointer == _playerEquipmentTabKey) return;
            var prevTab = _corpseTab;
            _complexPanelKey = panel.Pointer;
            _complexPanelRef = panel;
            _corpseTab = tab;
            _corpsePrewarmPending = false;
            _complexPanelMoved = false;
            _complexPanelShown = true;
            _complexKeptForTabSwitch = false;
            _corpseTabHidePending = false;
            _corpseHeld = false;
            _corpseHeldItemIds = null;
            if (_tabSwitchKeepLoot) _tabSwitchKeepLoot = false;
            // A previously tracked clone that is not this tab (panel instance changed) is orphaned now.
            if (IsAliveTab(prevTab) && prevTab!.Pointer != tab!.Pointer) DestroyTrackedCorpseTab(prevTab, panel, "show-finished-prev");
            // Defensive: no other EquipmentTab clone may stay active next to the tracked one.
            DestroyStaleCorpseTabs(panel, tab, "show-finished");
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.ComplexShowPost, ex);
        }
    }

    /// <summary>
    /// ComplexStashPanel.UnConfigure prefix hook. ItemsPanel.Show registers ComplexStashPanel.UnConfigure
    /// as a separate disposable on ItemsPanel.UI; ItemsPanel.UI.Dispose therefore nulls the panel's refs
    /// even when ComplexStashPanel.Close is skipped. Keep the refs intact during a Gear <-> Health tab
    /// switch so the kept loot panel stays fully configured and its re-Show can be skipped.
    /// </summary>
    internal static bool TrySkipComplexUnConfigure(ComplexStashPanel? panel)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepCorpse) || ErrorsTripped(GuardFeature.ComplexUnconfigureSkip) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (_complexPanelKey != IntPtr.Zero && panel.Pointer == _complexPanelKey && IsTrackedRaidScreenAlive()
                && (_corpseHeld || (!_inItemsPanelCloseDispose && _complexPanelShown && !_complexPanelMoved
                    && _corpseTab != null && panel._equipmentPanel == _corpseTab
                    && panel._equipment != null && panel._equipmentContext != null
                    && panel._inventoryController != null && panel._itemUiContext != null
                    && panel._complexPanel != null && panel._containersPanel != null && panel.UI != null)))
            {
                // Normal corpse close / held state: ItemsPanel.UI.Dispose calls UnConfigure just before (or
                // after) ComplexStashPanel.Close; keep the refs so the held loot UI stays fully configured.
                LogOnce("corpse-held-unconfigure-skip", "corpse: ComplexStashPanel.UnConfigure skipped (loot UI held intact)");
                return true;
            }
            if (!_inItemsPanelCloseDispose) return false;
            if (!_complexKeptForTabSwitch && !IsTabSwitchKeepLoot()) return false;
            if (_complexPanelKey == IntPtr.Zero || panel.Pointer != _complexPanelKey) return false;
            if (!_complexPanelShown || _complexPanelMoved || !IsTrackedRaidScreenAlive()) return false;
            if (panel._equipment == null || panel._equipmentContext == null || panel._inventoryController == null || panel._itemUiContext == null) return false;
            LogOnce("corpse-tabswitch-unconfigure-skip", "corpse: ComplexStashPanel.UnConfigure skipped across Gear/Health tab switch (refs kept)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.ComplexUnconfigureSkip, ex);
            return false;
        }
    }

    /// <summary>
    /// ComplexStashPanel.Close prefix hook. Performs the vanilla teardown except DestroyImmediate of the
    /// EquipmentTab clone and the _equipmentPanel reset, so the clone can be reused on the next corpse.
    /// Returns true when the close was handled (original Close must be skipped).
    /// </summary>
    internal static bool TryKeepComplexStashOnClose(ComplexStashPanel? panel)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepCorpse) || ErrorsTripped(GuardFeature.KeepComplexClose) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (_complexPanelKey != panel.Pointer) return false;
            var tab = _corpseTab;
            if (!IsAliveTab(tab) || panel._equipmentPanel != tab || !IsTrackedRaidScreenAlive())
            {
                if (_complexPanelMoved && panel._complexPanel != null)
                {
                    try { panel._complexPanel.transform.localPosition = _complexPanelHomeLocalPos; } catch { }
                }
                _complexPanelMoved = false;
                _complexPanelKey = IntPtr.Zero;
                _complexPanelRef = null;
                _corpseTab = null;
                _corpseTabHidePending = false;
                _corpseTabHideDelay = 0;
                _corpsePrewarmPending = false;
                _complexPanelShown = false;
                _complexKeptForTabSwitch = false;
                return false;
            }

            // Already closed by us (held intact or torn down): a second Close from ItemsPanel.UI.Dispose
            // during FlushKeptScreen must not re-run the close handling.
            if (_corpseHeld || (!_complexPanelShown && !_complexKeptForTabSwitch))
            {
                return true;
            }

            // Gear <-> Health top-level tab switch: the loot panel stays on screen inside the same
            // ItemsPanel, so leave it fully intact (no off-canvas move, no tab.Hide, no ContainersPanel
            // close/reclaim, no UI.Dispose). The UnConfigure disposable is skipped too, and the
            // ItemsPanel.Show for the other tab skips its re-Show.
            if (_inItemsPanelCloseDispose && IsTabSwitchKeepLoot() && _complexPanelShown && !_complexPanelMoved
                && panel.gameObject.activeSelf && panel._complexPanel != null && panel._complexPanel.activeSelf)
            {
                _complexKeptForTabSwitch = true;
                _complexKeptFrame = Time.frameCount;
                LogOnce("corpse-tabswitch-keep", "corpse: ComplexStashPanel.Close skipped across Gear/Health tab switch (kept visible)");
                return true;
            }

            // Normal close: hold the entire loot UI intact off-canvas (clone tab, ContainersPanel, pooled
            // slot views and their item/grid views all stay shown; refs stay configured because the
            // matching UnConfigure call is skipped). Only ComplexStashPanel.UI is disposed: its disposable
            // unregisters the loot ItemContext from ItemUiContext. An unchanged reopen of the same corpse
            // then skips the whole rebuild; another corpse tears it down (see TeardownHeldCorpseLoot).
            // Exception: while a container search is in progress the views must close so vanilla
            // SearchableView.Close -> StopSearching actually cancels the search.
            bool searchActive = IsAnyCorpseSearchActive(panel);
            if (!searchActive && tab != null && panel._equipmentPanel == tab
                && panel._equipment != null && panel._equipmentContext != null
                && panel._inventoryController != null && panel._itemUiContext != null
                && panel._complexPanel != null && panel._containersPanel != null && panel.UI != null)
            {
                try
                {
                    if (!_complexPanelMoved && panel._complexPanel != null)
                    {
                        var tr = panel._complexPanel.transform;
                        _complexPanelHomeLocalPos = tr.localPosition;
                        tr.localPosition = _complexPanelHomeLocalPos + new Vector3(100000f, 0f, 0f);
                        _complexPanelMoved = true;
                    }
                }
                catch (Exception ex) { LogError("corpse-close-complex", ex); }
                _corpseHeld = true;
                _corpseHeldEquipmentKey = panel._equipment.Pointer;
                FlushDeferredItemViews(); // make sure the kept-until-reopen UI has every item view
                _corpseHeldItemIds = CaptureCorpseItemIds(panel._equipment);
                _corpseTabHidePending = false;
                _corpseTabHideDelay = 0;
                try { panel.UI.Dispose(); } // <Show>b__14_0: ItemUiContext.UnregisterView(equipmentContext)
                catch (Exception ex) { LogError("corpse-close-ui", ex); }
                if (HealthyInventoryCompat.DeactivateHeldCorpseRoot)
                {
                    try { panel.gameObject.SetActive(false); } catch (Exception ex) { LogError("corpse-hi-hide", ex); }
                }
                _complexPanelShown = false;
                _complexKeptForTabSwitch = false;
                LogOnce("corpse-held-close", "corpse: ComplexStashPanel.Close replaced (loot UI held intact off-canvas for instant reopen)");
                return true;
            }

            try
            {
                // Fallback teardown (fields missing): hide the whole complex loot panel off-canvas instead
                // of deactivating it, and keep the root active.
                if (!_complexPanelMoved && panel._complexPanel != null)
                {
                    var tr = panel._complexPanel.transform;
                    _complexPanelHomeLocalPos = tr.localPosition;
                    tr.localPosition = _complexPanelHomeLocalPos + new Vector3(100000f, 0f, 0f);
                    _complexPanelMoved = true;
                }
            }
            catch (Exception ex) { LogError("corpse-close-complex", ex); }
            // The clone tab's Hide (~2-2.4 ms: closes its slot views) is deferred to an idle frame; the
            // next corpse open flushes it synchronously if it has not run yet.
            _corpseTabHidePending = true;
            _corpseTabHideDelay = PendingCloseDelayFrames;
            try { panel._containersPanel?.Close(); }
            catch (Exception ex) { LogError("corpse-close-containers", ex); }
            try { panel.UI?.Dispose(); }
            catch (Exception ex) { LogError("corpse-close-ui", ex); }
            if (HealthyInventoryCompat.DeactivateHeldCorpseRoot)
            {
                try { panel.gameObject.SetActive(false); } catch (Exception ex) { LogError("corpse-hi-hide-fallback", ex); }
            }
            if (searchActive)
            {
                // Tear the pooled slot views down promptly (no idle delay) so the searchable views close
                // and StopSearching cancels the in-progress search within a couple of frames, like vanilla.
                _pendingCloseDelayFrames = 0;
                _urgentCloseUntilFrame = Time.frameCount + 4;
                LogNote("corpse", $"search in progress at close; held-intact mode skipped so the search stops like vanilla (f={Time.frameCount})");
            }
            _complexPanelShown = false;
            _complexKeptForTabSwitch = false;
            LogOnce("corpse-tab-keep-close", "corpse: ComplexStashPanel.Close replaced (EquipmentTab clone kept alive, tab hide deferred)");
            return true; // handled: skip vanilla Close (which would DestroyImmediate the clone and null the field)
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepComplexClose, ex);
            return false;
        }
    }
}
