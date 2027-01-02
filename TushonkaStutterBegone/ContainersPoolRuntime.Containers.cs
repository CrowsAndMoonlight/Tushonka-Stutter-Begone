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
/// Loot container/player ContainersPanel Show/Close keep logic (player ContainersPanel keep,
/// non-player reclaim, corpse ContainersPanel keep, SimpleStashPanel loot-tab keep) and
/// ItemsPanel open-request handling. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    internal static ItemsPanel? GetLiveGearPreviewPrebuildPanel(EquipmentTab? tab)
    {
        if (_worldEnding || !_enabled || !_prebuildActive || _playerPrebuildState != 2 || tab == null || tab.Pointer == IntPtr.Zero) return null;
        if (_playerEquipmentTabKey == IntPtr.Zero || tab.Pointer != _playerEquipmentTabKey) return null;
        var ip = _itemsPanelRef;
        return IsPanelAlive(ip) ? ip : null;
    }

    /// <summary>
    /// Harmony prefix target for Healthy Inventory's HealthColumn.End / InPlaceHealth.Untrack: true while
    /// TSB's kept screen close is skipping InventoryScreen.Close, so Healthy Inventory keeps its combined
    /// health column (or in-place health view) alive for the next fast-show open. Consumes the one-shot flag.
    /// </summary>
    internal static bool ConsumeHealthyInventoryCloseSkip()
    {
        if (_worldEnding) { _hiSkipClosePostfix = false; return false; }
        if (!_enabled || !_hiSkipClosePostfix) return false;
        _hiSkipClosePostfix = false;
        LogOnce("compat-hi-close-skip", "compat: HealthyInventory cleanup skipped for TSB kept close (layout stays alive)");
        return true;
    }

    /// <summary>Called from ItemsPanel.Show prefix to track plain vs loot state on the raid screen.</summary>
    internal static void NoteItemsPanelShow(ItemsPanel? panel, CompoundItem? lootItem, bool inRaid)
    {
        if (_worldEnding) return;
        try
        {
            if (!inRaid) return;
            if (_deployWindowActive) EndDeployWindow("first-open");
            if (lootItem != null) _lootShown = true;
            else _lootShown = false;
            _lastPlainItemsFrame = Time.frameCount;
        }
        catch (Exception ex)
        {
            LogError("note-items-show", ex);
        }
    }

    /// <summary>
    /// Called from ItemsPanel.Show prefix when a new inventory/loot open is requested. While a corpse loot
    /// UI is held off-canvas: a request for the same corpse equipment is left for TryFastComplexStashShow
    /// to verify and reuse; any other request (plain inventory, container loot, another corpse) tears the
    /// held UI down now. Another corpse needs the pooled slot views within a couple of frames, so its
    /// teardown is flushed urgently; plain inventory / container loot reuse normal deferred chunking.
    /// </summary>
    internal static void OnItemsPanelOpenRequest(CompoundItem? lootItem, bool inRaid)
    {
        if (_worldEnding || !FeatureAllowed(TsbFeature.KeepCorpse) || ErrorsTripped(GuardFeature.ItemsOpenRequest) || !inRaid || !_corpseHeld) return;
        try
        {
            if (!IsTrackedRaidScreenAlive())
            {
                _corpseHeld = false;
                _corpseHeldItemIds = null;
                return;
            }
            var eq = lootItem as InventoryEquipment;
            if (eq == null) return; // plain inventory / container loot: keep the held corpse UI intact off-canvas so a later reopen of the same corpse is still instant
            if (eq.Pointer != IntPtr.Zero && eq.Pointer == _corpseHeldEquipmentKey) return;
            // A different corpse will reuse the tracked ComplexStashPanel, clone tab and pooled slot views
            // within a couple of frames: tear the held loot UI down urgently, then immediately use part of
            // this request frame for one kill/close chunk (Tick on the later pre-open frames drains the rest).
            TeardownHeldCorpseLoot("other-corpse", true);
            DrainPendingCloseUrgent(DeferredKillBudgetUrgentInlineMs);
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.ItemsOpenRequest, ex);
        }
    }

    /// <summary>
    /// ContainersPanel.Show prefix hook. Returns true when the original Show was skipped for the
    /// player's in-raid panel (views already built and kept alive).
    /// </summary>
    internal static bool TrySkipPlayerContainersShow(ContainersPanel? panel, ItemContext? parentContext, InventoryEquipment? equipment, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.KeepContainersShow) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            IntPtr panelKey = panel.Pointer;
            bool oldDead = _playerPanelKey != IntPtr.Zero && !IsAliveComp(_playerPanelRef);
            if ((_playerPanelKey == IntPtr.Zero || oldDead) && _playerEquipmentKey != IntPtr.Zero && equipment != null && equipment.Pointer == _playerEquipmentKey)
            {
                if (oldDead)
                {
                    _playerPanelKey = IntPtr.Zero;
                    _playerPanelRef = null;
                }
                _playerPanelKey = panelKey;
                _playerPanelRef = panel;
                LogNote("keep-alive", $"tracking player ContainersPanel panel=0x{panelKey.ToInt64() & 0xFFFFFF:X} built={IsOpenContainersPanel(panel)}");
            }
            if (panelKey != _playerPanelKey) return false;

            if (!IsOpenContainersPanel(panel))
            {
                // Views were closed by someone else; return them to the pool and let the normal Show rebuild.
                DetachBeforeClose(panel, "player-pre-rebuild", true);
                var staleDict = panel._slotViews;
                if ((staleDict != null && staleDict.Count > 0) || panel._dogtagSlotView != null)
                {
                    // SlotPool folded/failed to detach: let vanilla Close clear/destroy the stale entries so
                    // the upcoming Show does not hit the duplicate-key dictionary exception.
                    try { panel.Close(); }
                    catch (Exception ex) { LogError("player-pre-rebuild-close", ex); }
                }
                _deferAllGridViewsOnce = true; // first player build: defer every grid item view to quiet frames
                return false;
            }

            bool prebuildCtx = _playerPrebuildInterrupted && parentContext != null && parentContext.Pointer != IntPtr.Zero
                && parentContext.Pointer == _prebuildEquipmentCtxKey;
            if (!prebuildCtx) ApplyContainersRefs(panel, parentContext, inventoryController, skills, insurance);
            if (!panel.gameObject.activeSelf) panel.gameObject.SetActive(true);
            if (_prewarmEnabled && _complexPanelKey == IntPtr.Zero && !_corpsePrewarmPending)
            {
                // Schedule the corpse-tab prewarm for an idle frame after this inventory closes.
                _corpsePrewarmPending = FeatureAllowed(TsbFeature.KeepCorpse);
                _corpsePrewarmNextFrame = Time.frameCount + 20;
            }
            LogOnce("keep-containers-show", "keep-alive: player ContainersPanel.Show skipped (panel re-activated)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepContainersShow, ex);
            return false;
        }
    }

    /// <summary>ContainersPanel.Close prefix hook. Returns true when the original Close was skipped.</summary>
    internal static bool TryKeepPlayerContainersOnClose(ContainersPanel? panel)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.KeepContainersClose) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (panel.Pointer != _playerPanelKey) return false;
            if (!IsOpenContainersPanel(panel)) return false;
            // Keep the panel active: the inventory/HUD roots are hidden off-canvas as a whole, and
            // keeping this panel active avoids SetActive(false) on close (~1.0 ms) plus
            // SetActive(true) on the next Show (~1.8-2.6 ms) and the canvas rebuild.
            LogOnce("keep-containers-close", "keep-alive: player ContainersPanel.Close skipped (kept active)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepContainersClose, ex);
            return false;
        }
    }

    /// <summary>Returns pooled views of a non-player (loot/corpse) ContainersPanel that is about to close.</summary>
    internal static void ReclaimNonPlayerContainers(ContainersPanel? panel, string reason)
    {
        if (_worldEnding) return;
        if (!_enabled || !CompatGuard.Allows(TsbFeature.SlotPool) || panel == null || panel.Pointer == IntPtr.Zero) return;
        if (_playerPanelKey != IntPtr.Zero && panel.Pointer == _playerPanelKey) return;
        try
        {
            var dict = panel._slotViews;
            bool hasAny = (dict != null && dict.Count > 0) || panel._dogtagSlotView != null;
            if (hasAny) DetachBeforeClose(panel, reason);
        }
        catch (Exception ex)
        {
            LogError("reclaim-" + reason, ex);
        }
    }

    /// <summary>
    /// Keeps the corpse ComplexStashPanel's own ContainersPanel active across corpse opens: Close only
    /// disposes its UI (slot views are already reclaimed to the pool by ReclaimNonPlayerContainers) and
    /// skips SetActive(false), so the next ContainersPanel.Show hits the cheaper active-root path.
    /// </summary>
    internal static bool TryKeepCorpseContainersActive(ContainersPanel? panel)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepCorpse) || ErrorsTripped(GuardFeature.CorpseContainersKeep) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        // Skipping ContainersPanel.Close is only valid when ReclaimNonPlayerContainers/DetachBeforeClose
        // actually emptied _slotViews (SlotPool allowed). When SlotPool is folded (e.g. unknown mod patched
        // SlotView.HighlightItemViewPosition), the dictionary/dogtag must be cleared and the slot views
        // destroyed by vanilla Close; otherwise the next ContainersPanel.Show throws
        // "An item with the same key has already been added. Key: TacticalVest" and leaves stale body rigs visible.
        if (!CompatGuard.Allows(TsbFeature.SlotPool)) return false;
        try
        {
            var cp = _complexPanelRef;
            if (_complexPanelKey == IntPtr.Zero || cp == null || cp.Pointer != _complexPanelKey || !IsTrackedRaidScreenAlive()) return false;
            if (cp._containersPanel == null || cp._containersPanel.Pointer != panel.Pointer) return false;
            if (!panel.gameObject.activeSelf) return false;
            var dict = panel._slotViews;
            if ((dict != null && dict.Count > 0) || panel._dogtagSlotView != null) return false;
            panel.UI.Dispose();
            LogOnce("corpse-containers-keep-active", "keep-alive: corpse ContainersPanel.Close deactivation skipped (root kept active, UI disposed)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.CorpseContainersKeep, ex);
            return false;
        }
    }

    // ---- Container loot (SimpleStashPanel) keep across Gear <-> Health tab switch ----

    /// <summary>SimpleStashPanel.Show prefix hook. Skipped when this is the raid ItemsPanel's container loot
    /// panel kept visible across a Gear <-> Health top-level tab switch.</summary>
    internal static bool TrySkipSimpleStashShow(SimpleStashPanel? panel, CompoundItem? item)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.SimpleShowSkip) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (!_simpleKeptForTabSwitch || !_simpleLootShown || !IsTrackedRaidScreenAlive()) return false;
            if (_simpleLootPanelKey == IntPtr.Zero || panel.Pointer != _simpleLootPanelKey) return false;
            _simpleKeptForTabSwitch = false;
            if (!panel.gameObject.activeSelf) return false;
            if (item == null || item.Pointer == IntPtr.Zero || item.Pointer != _simpleLootItemKey) return false;
            // LootRadius's nearby-items fake stash reuses the SimpleStashPanel; its own Show/Close must
            // always run vanilla so its nearby grid refreshes. Real container loot can be kept.
            if (_simpleLootIsFakeStash || LootRadiusCompat.IsFakeStashItem(item)) return false;
            var ip = _itemsPanelRef;
            if (ip == null || ip._simpleStashPanel == null || ip._simpleStashPanel.Pointer != panel.Pointer) return false;
            if (panel._item == null || panel._item.Pointer != item.Pointer) return false;
            LogOnce("simple-tabswitch-show-skip", "loot: kept container loot panel across Gear/Health tab switch (SimpleStashPanel.Show skipped)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.SimpleShowSkip, ex);
            return false;
        }
    }

    internal static void OnSimpleStashShowFinished(SimpleStashPanel? panel, CompoundItem? item)
    {
        if (_worldEnding) return;
        try
        {
            if (!(FeatureAllowed(TsbFeature.KeepPanels) || FeatureAllowed(TsbFeature.PrepareRepair)) || ErrorsTripped(GuardFeature.SimpleShowPost) || panel == null || panel.Pointer == IntPtr.Zero) return;
            if (!IsTrackedRaidScreenAlive()) return;
            var ip = _itemsPanelRef;
            if (ip == null || ip._simpleStashPanel == null || ip._simpleStashPanel.Pointer != panel.Pointer) return;
            _simpleLootShown = true;
            _simpleLootIsFakeStash = LootRadiusCompat.IsFakeStashItem(item);
            _simpleLootPanelKey = panel.Pointer;
            _simpleLootItemKey = item != null ? item.Pointer : IntPtr.Zero;
            _simpleKeptForTabSwitch = false;
            if (_tabSwitchKeepLoot) _tabSwitchKeepLoot = false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.SimpleShowPost, ex);
        }
    }

    /// <summary>SimpleStashPanel.Close prefix hook. Skipped inside the kept ItemsPanel close when the loot
    /// container panel is already shown and a Gear <-> Health tab switch is in progress.</summary>
    internal static bool TryKeepSimpleStashOnClose(SimpleStashPanel? panel)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.SimpleCloseKeep) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (_simpleLootPanelKey != IntPtr.Zero && panel.Pointer == _simpleLootPanelKey)
            {
                if (!_simpleLootIsFakeStash && _inItemsPanelCloseDispose && IsTabSwitchKeepLoot() && _simpleLootShown && IsTrackedRaidScreenAlive()
                    && panel.gameObject.activeSelf)
                {
                    _simpleKeptForTabSwitch = true;
                    _simpleKeptFrame = Time.frameCount;
                    LogOnce("simple-tabswitch-keep", "loot: SimpleStashPanel.Close skipped across Gear/Health tab switch (kept visible)");
                    return true;
                }
                _simpleLootShown = false;
                _simpleLootIsFakeStash = false;
                _simpleLootItemKey = IntPtr.Zero;
                _simpleKeptForTabSwitch = false;
            }
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.SimpleCloseKeep, ex);
            return false;
        }
    }
}
