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
/// Player inventory panel keep-alive: ItemsPanel fake-inactive keep, Gear<->Health tab switch
/// loot-panel keep, InventoryScreen Quick Use bar keep and HealthParametersPanel/Health panel
/// keep. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    /// <summary>Called for every InventoryScreen.Show(controller). Captures the player's inventory identity for raid opens.</summary>
    internal static void NoteRaidController(InventoryScreen.InventoryScreenController? controller)
    {
        try
        {
            if (_worldEnding || controller == null) return;
            bool inRaid;
            try { inRaid = controller.InRaid; } catch { return; }
            if (!inRaid)
            {
                // Lobby/trader/hideout inventory screen: stop tracking raid-only UI instances and return any
                // leftover kept raid UI from a missed world transition to the vanilla closed state.
                if (HasTrackedRaidState()) ResetPlayerStateInternal("non-raid-screen");
                return;
            }
            if (_screenKey == IntPtr.Zero)
            {
                if (_playerPrebuildState == 3 && _playerPrebuildPanelsReady && !_playerPrebuildInterrupted)
                    LogOnce("prebuild-first-open", "prebuild: first open uses prebuilt player panels");
                else if (_playerPrebuildState != 4 && _playerPrebuildState != 3)
                {
                    _playerPrebuildInterrupted = true;
                    LogOnce("prebuild-interrupted", $"prebuild: first open arrived during prebuild state={_playerPrebuildState}");
                }
            }
            var invCtrl = controller.InventoryController;
            if (invCtrl == null) return;
            var inv = invCtrl.Inventory;
            if (inv == null) return;
            var eq = inv.Equipment;
            if (eq == null) return;
            _playerInventoryControllerKey = invCtrl.Pointer;
            _playerEquipmentKey = eq.Pointer;
            _playerEquipmentRef = eq;
        }
        catch (Exception ex)
        {
            LogError("note-controller", ex);
        }
    }

    /// <summary>Called for every InventoryScreen.Show(controller). Tracks the player's raid screen instance.</summary>
    internal static void NoteRaidScreen(InventoryScreen? screen, InventoryScreen.InventoryScreenController? controller)
    {
        try
        {
            if (_worldEnding || screen == null || screen.Pointer == IntPtr.Zero || controller == null) return;
            bool inRaid;
            try { inRaid = controller.InRaid; } catch { return; }
            if (!inRaid || _playerEquipmentKey == IntPtr.Zero) return;
            var invCtrl = controller.InventoryController;
            if (invCtrl == null) return;
            var inv = invCtrl.Inventory;
            if (inv == null) return;
            var eq = inv.Equipment;
            if (eq == null || eq.Pointer != _playerEquipmentKey) return;

            if (_screenKey != screen.Pointer)
            {
                CancelScreenWarmForOpen(screen);
                if (_screenKept) FlushKeptScreen(_screenRef, "retrack");
                try { TearDownTasksScreen("retrack"); } catch (Exception ex) { LogError("retrack-tasks", ex); }
                RestoreMovedScreenIfNeeded();
                RestoreItemsPanelIfNeeded();
                _screenKey = screen.Pointer;
                try { _screenGoKey = screen.gameObject.Pointer; } catch { _screenGoKey = IntPtr.Zero; }
                _screenKept = false;
                _keepThisClose = false;
                _lootShown = false;
                _lastPlainItemsFrame = int.MinValue;
                _screenCanvasGroup = null;
                _screenMoved = false;
                _tabSwitchKeepLoot = false;
                _complexKeptForTabSwitch = false;
                _simpleKeptForTabSwitch = false;
                if (!(_playerPrebuildState == 3 && _playerPrebuildPanelsReady && !_playerPrebuildInterrupted))
                {
                    _quickShown = false;
                    _healthParamsKey = IntPtr.Zero;
                    _healthParamsAlive = false;
                    _healthParamsMoved = false;
                }
                _quickKept = false;
                _healthPanelKey = IntPtr.Zero;
                _healthPanelAlive = false;
                _healthPanelMoved = false;
                _complexPanelShown = false;
                _simpleLootShown = false;
                _simpleLootIsFakeStash = false;
                _simpleLootPanelKey = IntPtr.Zero;
                _simpleLootItemKey = IntPtr.Zero;
            }
            _screenRef = screen;
            var ip = screen._itemsPanel;
            if (ip != null && ip.Pointer != IntPtr.Zero)
            {
                _itemsPanelRef = ip;
                _itemsPanelKey = ip.Pointer;
            }
        }
        catch (Exception ex)
        {
            LogError("note-screen", ex);
        }
    }

    private static bool IsScreenAlive(InventoryScreen? screen)
    {
        return screen != null && screen.Pointer != IntPtr.Zero && screen.m_CachedPtr != IntPtr.Zero;
    }

    private static bool IsPanelAlive(ItemsPanel? panel)
    {
        return panel != null && panel.Pointer != IntPtr.Zero && panel.m_CachedPtr != IntPtr.Zero;
    }

    private static bool IsGearSelected(InventoryScreen? screen)
    {
        try
        {
            return screen != null && screen.CurrentTab == EInventoryTab.Gear;
        }
        catch
        {
            return false;
        }
    }

    private static CanvasGroup? GetScreenCanvasGroup(InventoryScreen screen)
    {
        try
        {
            var cg = _screenCanvasGroup;
            if (IsAliveComp(cg)) return cg;
            cg = screen.gameObject.GetComponent<CanvasGroup>();
            _screenCanvasGroup = cg;
            return cg;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Called from InventoryScreenController.CloseAction. Decides whether this close can keep the screen alive.</summary>
    internal static void NoteCloseAction(InventoryScreen.InventoryScreenController? controller)
    {
        _keepThisClose = false;
        if (_worldEnding) return;
        if (!ScreenKeepAllowed || ErrorsTripped(GuardFeature.DecideKeep) || DynamicMapsCompat.NoRootKeepAlive || HealthyInventoryCompat.ScreenKeepDisabled || LiveGearPreviewCompat.ScreenKeepDisabled || LootRadiusCompat.DisableScreenKeep || controller == null || _screenKept || _screenKey == IntPtr.Zero) return;
        try
        {
            var screen = controller.Screen;
            if (!IsScreenAlive(screen) || screen!.Pointer != _screenKey) return;
            if (screen._lootItem != null || _lootShown) return;
            if (!IsGearSelected(screen)) return;
            if (!_gearTabActive) return;
            if (_lastPlainItemsFrame != int.MinValue && Time.frameCount - _lastPlainItemsFrame < 5) return;
            var tab = _playerEquipmentTabRef;
            if (_playerEquipmentTabKey == IntPtr.Zero || !_playerEquipmentTabAlive || tab == null || !IsOpenEquipmentTab(tab)) return;
            if (!IsPanelAlive(_itemsPanelRef)) return;
            if (_itemsPanelKey != IntPtr.Zero && _itemsPanelRef!.Pointer != _itemsPanelKey) return;
            _keepThisClose = true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.DecideKeep, ex);
        }
    }

    /// <summary>True when the tracked ItemsPanel.Close call belongs to a kept-alive screen close.</summary>
    internal static bool TrySkipTrackedItemsPanelClose(UIElement? element)
    {
        if (_worldEnding) return false;
        if (!ScreenKeepAllowed || ErrorsTripped(GuardFeature.KeepScreenClose) || !_keepThisClose || element == null || element.Pointer == IntPtr.Zero) return false;
        if (_itemsPanelKey == IntPtr.Zero || element.Pointer != _itemsPanelKey) return false;
        LogOnce("keep-screen-items-close", "keep-alive: raid ItemsPanel.Close skipped (screen closing, kept alive)");
        return true;
    }

    /// <summary>Plugin calls this after registering hooks; if the get_activeSelf override could not be
    /// installed, the ItemsPanel keep-active paths stay off so Close/Show run vanilla.</summary>
    internal static void EnableItemsPanelKeepActive(bool enabled)
    {
        _fakeActiveSelfHookOk = enabled;
    }

    /// <summary>
    /// UIElement.Close prefix for the tracked raid ItemsPanel in every other close flow (tab switch,
    /// loot/corpse close, FlushKeptScreen). Replicates UI.Dispose() (which also closes SimpleStashPanel /
    /// ComplexStashPanel registered on ItemsPanel.UI) but keeps the root active so the next ItemsPanel.Show
    /// does not pay SetActive(false/true) and the full OnDisable/OnEnable canvas re-dirty.
    /// </summary>
    internal static bool TryFakeCloseItemsPanel(UIElement? element)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.ItemsFakeClose) || element == null || element.Pointer == IntPtr.Zero) return false;
        try
        {
            if (!_fakeActiveSelfHookOk) return false;
            if (_itemsPanelKey == IntPtr.Zero || element.Pointer != _itemsPanelKey) return false;
            if (!IsTrackedRaidScreenAlive()) return false;
            if (!element.gameObject.activeSelf) return false; // genuinely inactive: let vanilla Close run
            bool keepLoot = IsTabSwitchKeepLoot();
            bool prevDispose = _inItemsPanelCloseDispose;
            bool prevAny = _inItemsPanelDispose;
            _inItemsPanelCloseDispose = keepLoot;
            _inItemsPanelDispose = true;
            try
            {
                // During a Gear <-> Health tab switch the loot panel's Close hook sees this scope and leaves
                // an already shown corpse/container loot panel untouched (kept visible, nothing rebuilt).
                element.UI.Dispose();
            }
            finally
            {
                _inItemsPanelCloseDispose = prevDispose;
                _inItemsPanelDispose = prevAny;
            }
            MoveItemsPanelOffCanvas(element);
            LogOnce("items-panel-fake-close", "keep-alive: ItemsPanel.Close deactivation skipped (root kept active + off-canvas, UI disposed)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.ItemsFakeClose, ex);
            return false;
        }
    }

    private static void MoveItemsPanelOffCanvas(UIElement panel)
    {
        if (_itemsPanelMoved) return;
        try
        {
            var tr = panel.transform;
            _itemsPanelHomeLocalPos = tr.localPosition;
            tr.localPosition = _itemsPanelHomeLocalPos + new Vector3(100000f, 0f, 0f);
            _itemsPanelMoved = true;
        }
        catch (Exception ex)
        {
            LogError("items-offcanvas", ex);
        }
    }

    private static void RestoreItemsPanelIfNeeded()
    {
        if (!_itemsPanelMoved) return;
        var ip = _itemsPanelRef;
        try
        {
            if (ip != null && ip.Pointer != IntPtr.Zero && ip.m_CachedPtr != IntPtr.Zero)
                ip.transform.localPosition = _itemsPanelHomeLocalPos;
        }
        catch { }
        _itemsPanelMoved = false;
    }

    /// <summary>Called from the ItemsPanel.Show prefix: present an active tracked panel as inactive to Show's guard.</summary>
    internal static void BeginItemsPanelShow(ItemsPanel? panel)
    {
        try
        {
            if (!FeatureAllowed(TsbFeature.KeepPanels) || panel == null || panel.Pointer == IntPtr.Zero) return;
            if (_itemsPanelKey == IntPtr.Zero || panel.Pointer != _itemsPanelKey) return;
            // Bring the kept-active ItemsPanel back on-canvas (it was moved off-canvas by TryFakeCloseItemsPanel
            // when another top-level tab took over). Works for both the fake-inactive path and vanilla Show.
            if (_itemsPanelMoved)
            {
                try { panel.transform.localPosition = _itemsPanelHomeLocalPos; }
                catch (Exception ex) { LogError("items-show-restore", ex); }
                _itemsPanelMoved = false;
            }
            if (!_fakeActiveSelfHookOk) return;
            if (!IsTrackedRaidScreenAlive()) return;
            if (!panel.gameObject.activeSelf) return; // genuinely inactive (first open): vanilla guard runs normally
            // Must be the GameObject pointer (get_activeSelf is called on panel.gameObject), not the component pointer.
            _fakeInactiveItemsPanel = panel.gameObject.Pointer;
            _fakeInactiveFrame = Time.frameCount;
            LogOnce("items-panel-fake-inactive", "keep-alive: ItemsPanel root kept active; presenting inactive to Show");
        }
        catch (Exception ex)
        {
            LogError("items-show-begin", ex);
        }
    }

    internal static void EndItemsPanelShow()
    {
        _fakeInactiveItemsPanel = IntPtr.Zero;
    }

    internal static bool ShouldFakeInactiveActiveSelf(GameObject? obj)
    {
        if (_worldEnding || _fakeInactiveItemsPanel == IntPtr.Zero) return false;
        try
        {
            if (obj != null && obj.Pointer == _fakeInactiveItemsPanel)
            {
                LogOnce("items-panel-fake-hit", "keep-alive: ItemsPanel.Show guard presented inactive (get_activeSelf override hit)");
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    // ---- Top-level Gear <-> Health tab switch (shared ItemsPanel, keep loot panel visible) ----

    private static bool TryGetInventoryTabKind(InventoryScreen screen, Tab? tab, out EInventoryTab kind)
    {
        kind = EInventoryTab.Unchanged;
        if (tab == null || tab.Pointer == IntPtr.Zero) return false;
        var dict = screen._tabDictionary;
        if (dict == null) return false;
        IntPtr ptr = tab.Pointer;
        foreach (var pair in dict)
        {
            var t = pair.Value;
            if (t != null && t.Pointer == ptr)
            {
                kind = pair.Key;
                return true;
            }
        }
        return false;
    }

    private static void ArmTabSwitchKeepLoot(string source)
    {
        _tabSwitchKeepLoot = true;
        _tabSwitchKeepLootFrame = Time.frameCount;
        LogOnce("tab-switch-keep-" + source, $"keep-alive: Gear/Health tab switch ({source}) - loot panel kept visible");
    }

    private static bool IsTabSwitchKeepLoot()
    {
        return _tabSwitchKeepLoot && Time.frameCount - _tabSwitchKeepLootFrame <= 5;
    }

    /// <summary>TabGroup.SelectionChangedHandler prefix: a click on the Health/Gear top-level tab while the other
    /// one is selected switches the same ItemsPanel between the Gear and Health views.</summary>
    internal static void OnTabGroupSelectionChanged(TabGroup? group, Tab? tab, bool isSelected)
    {
        if (_worldEnding || !TabSwitchKeepAllowed || ErrorsTripped(GuardFeature.TabSelection) || !isSelected || group == null || tab == null || tab.Pointer == IntPtr.Zero) return;
        try
        {
            if (!IsTrackedRaidScreenAlive()) return;
            var screen = _screenRef;
            if (screen == null || screen._tabs == null || screen._tabs.Pointer != group.Pointer) return;
            var old = group._selectedTab;
            if (old == null || old.Pointer == IntPtr.Zero) return;
            if (old.Pointer == tab.Pointer) return;
            if (!TryGetInventoryTabKind(screen, old, out var oldKind)) return;
            if (!TryGetInventoryTabKind(screen, tab, out var newKind)) return;
            if ((oldKind == EInventoryTab.Gear && newKind == EInventoryTab.Health) ||
                (oldKind == EInventoryTab.Health && newKind == EInventoryTab.Gear))
                ArmTabSwitchKeepLoot("selection");
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.TabSelection, ex);
        }
    }

    /// <summary>InventoryScreen.TrySwitchTab prefix: programmatic Gear <-> Health switch (e.g. ShowTab).</summary>
    internal static void OnTrySwitchTab(InventoryScreen? screen, EInventoryTab tab)
    {
        if (_worldEnding || !TabSwitchKeepAllowed || ErrorsTripped(GuardFeature.TrySwitchTab) || screen == null || screen.Pointer == IntPtr.Zero) return;
        try
        {
            if (!IsTrackedRaidScreenAlive() || screen.Pointer != _screenKey) return;
            var cur = screen.CurrentTab;
            if ((cur == EInventoryTab.Gear && tab == EInventoryTab.Health) ||
                (cur == EInventoryTab.Health && tab == EInventoryTab.Gear))
                ArmTabSwitchKeepLoot("switch-tab");
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.TrySwitchTab, ex);
        }
    }

    // ---- ItemsPanel Quick Use bar keep-alive (raid only) ----

    private static InventoryScreenQuickAccessPanel? GetTrackedQuickPanel()
    {
        var ip = _itemsPanelRef;
        if (ip == null || ip.Pointer == IntPtr.Zero || ip.m_CachedPtr == IntPtr.Zero) return null;
        var q = ip._quickUse;
        if (q == null || q.Pointer == IntPtr.Zero || q.m_CachedPtr == IntPtr.Zero) return null;
        return q;
    }

    private static bool IsTrackedQuickPanel(InventoryScreenQuickAccessPanel? qp)
    {
        if (qp == null || qp.Pointer == IntPtr.Zero || qp.m_CachedPtr == IntPtr.Zero) return false;
        if (!IsTrackedRaidScreenAlive()) return false;
        var t = GetTrackedQuickPanel();
        if (t == null) return false;
        return t.Pointer == qp.Pointer;
    }

    /// <summary>UIInputNode.Close prefix. UpdateEquipment closes the ItemsPanel's Quick Use bar before
    /// re-showing it; skip that Close (which would dispose its UI and hide it) when the bar is kept shown.</summary>
    internal static bool TrySkipQuickAccessInputClose(UIInputNode? node)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepQuickAccess) || ErrorsTripped(GuardFeature.QuickInputClose) || node is not InventoryScreenQuickAccessPanel qp) return false;
        try
        {
            if (!_quickKept || !_quickShown) return false;
            if (!IsTrackedQuickPanel(qp) || !qp.gameObject.activeSelf) return false;
            LogOnce("quick-keep-inputclose", "keep-alive: QuickAccessPanel.Close skipped (panel kept shown)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.QuickInputClose, ex);
            return false;
        }
    }

    /// <summary>InventoryScreenQuickAccessPanel.Show(4) prefix: skip the rebuild when the ItemsPanel Quick Use
    /// bar was kept shown. The HUD's own QuickAccessPanel is never intercepted (vanilla Show does the
    /// ShowGameObject + bound view/selector setup it needs to stay visible after closing the inventory).</summary>
    internal static bool TrySkipQuickAccessShow(InventoryScreenQuickAccessPanel? qp)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepQuickAccess) || ErrorsTripped(GuardFeature.QuickShowSkip) || qp == null || qp.Pointer == IntPtr.Zero) return false;
        try
        {
            if (IsTrackedQuickPanel(qp))
            {
                if (!_quickKept || !_quickShown) return false;
                if (!qp.gameObject.activeSelf) return false;
                _quickKept = false;
                LogOnce("quick-keep-show", "keep-alive: QuickAccessPanel.Show skipped (panel already shown & kept)");
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.QuickShowSkip, ex);
            return false;
        }
    }

    internal static void OnQuickAccessShowFinished(InventoryScreenQuickAccessPanel? qp)
    {
        if (_worldEnding) return;
        if (!FeatureAllowed(TsbFeature.KeepQuickAccess) || ErrorsTripped(GuardFeature.QuickShowPost) || qp == null || qp.Pointer == IntPtr.Zero) return;
        try
        {
            if (IsTrackedQuickPanel(qp))
            {
                _quickShown = true;
                _quickKept = false;
            }
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.QuickShowPost, ex);
        }
    }

    /// <summary>InventoryScreenQuickAccessPanel.Hide prefix. For the ItemsPanel Quick Use bar: Hide is invoked
    /// by the registered ItemsPanel.UI disposable while our fake ItemsPanel.Close disposes its UI; skip it so
    /// the bar stays shown/active inside the kept ItemsPanel and its UI/subscriptions stay alive. The HUD's
    /// QuickAccessPanel always runs vanilla Hide.</summary>
    internal static bool TrySkipQuickAccessHide(InventoryScreenQuickAccessPanel? qp)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepQuickAccess) || ErrorsTripped(GuardFeature.QuickHideKeep) || qp == null || qp.Pointer == IntPtr.Zero) return false;
        try
        {
            if (IsTrackedQuickPanel(qp))
            {
                if ((_inItemsPanelDispose || _inItemsPanelShow) && _quickShown && qp.gameObject.activeSelf)
                {
                    _quickKept = true;
                    _quickKeptFrame = Time.frameCount;
                    LogOnce("quick-keep-hide", "keep-alive: QuickAccessPanel.Hide skipped (panel kept shown, ItemsPanel disposed)");
                    return true;
                }
                _quickShown = false;
                _quickKept = false;
                return false;
            }
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.QuickHideKeep, ex);
            return false;
        }
    }

    internal static bool TrySkipQuickAccessAnimatedHide(InventoryScreenQuickAccessPanel? qp)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepQuickAccess) || ErrorsTripped(GuardFeature.QuickAnimHide) || qp == null || qp.Pointer == IntPtr.Zero) return false;
        try
        {
            if (IsTrackedQuickPanel(qp))
            {
                _quickShown = false;
                _quickKept = false;
            }
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.QuickAnimHide, ex);
            return false;
        }
    }

    // ---- Player Health panels keep-alive across tab switches (raid ItemsPanel Health tab) ----

    private static bool IsAliveComp(Component? c)
    {
        return c != null && c.Pointer != IntPtr.Zero && c.m_CachedPtr != IntPtr.Zero;
    }

    private static void RestoreAuxPanelsIfNeeded()
    {
        if (_healthParamsMoved)
        {
            try { if (IsAliveComp(_healthParamsRef)) _healthParamsRef!.transform.localPosition = _healthParamsHome; } catch { }
            _healthParamsMoved = false;
        }
        if (_healthPanelMoved)
        {
            try { if (IsAliveComp(_healthPanelRef)) _healthPanelRef!.transform.localPosition = _healthPanelHome; } catch { }
            _healthPanelMoved = false;
        }
    }

    internal static bool TrySkipPlayerHealthParamsClose(UIElement? element)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepHealth) || ErrorsTripped(GuardFeature.KeepHealthParamsClose) || element is not HealthParametersPanel hp) return false;
        try
        {
            if (!IsTrackedRaidScreenAlive()) return false;
            var ip = _itemsPanelRef;
            if (ip == null || ip._healthParametersPanel == null || ip._healthParametersPanel.Pointer != hp.Pointer) return false;
            if (!_healthParamsAlive || !IsAliveComp(hp)) { _healthParamsAlive = false; return false; }
            if (!_healthParamsMoved)
            {
                if (!hp.gameObject.activeSelf)
                {
                    _healthParamsAlive = false;
                    return false;
                }
                var tr = hp.transform;
                _healthParamsHome = tr.localPosition;
                tr.localPosition = _healthParamsHome + new Vector3(100000f, 0f, 0f);
                _healthParamsMoved = true;
                _healthParamsKey = hp.Pointer;
                _healthParamsRef = hp;
                LogOnce("keep-healthparams-offcanvas", "keep-alive: player HealthParametersPanel hidden off-canvas instead of Close");
            }
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepHealthParamsClose, ex);
            return false;
        }
    }

    internal static bool TrySkipPlayerHealthParamsShow(HealthParametersPanel? hp)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepHealth) || ErrorsTripped(GuardFeature.KeepHealthParamsShow) || hp == null || hp.Pointer == IntPtr.Zero) return false;
        try
        {
            if (hp.Pointer != _healthParamsKey || !_healthParamsAlive || !_healthParamsMoved) return false;
            if (!IsTrackedRaidScreenAlive() || !IsAliveComp(hp)) return false;
            try { hp.transform.localPosition = _healthParamsHome; } catch (Exception ex) { LogError("keep-healthparams-show-move", ex); }
            try { if (!hp.gameObject.activeSelf) hp.gameObject.SetActive(true); } catch { }
            _healthParamsMoved = false;
            LogOnce("keep-healthparams-show", "keep-alive: player HealthParametersPanel.Show skipped (restored on-canvas)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepHealthParamsShow, ex);
            return false;
        }
    }

    internal static void OnHealthParamsShowFinished(HealthParametersPanel? hp)
    {
        if (_worldEnding) return;
        if (!FeatureAllowed(TsbFeature.KeepHealth) || ErrorsTripped(GuardFeature.HealthParamsShowPost) || hp == null || hp.Pointer == IntPtr.Zero) return;
        try
        {
            var ip = _itemsPanelRef;
            if (ip == null || ip._healthParametersPanel == null || ip._healthParametersPanel.Pointer != hp.Pointer) return;
            _healthParamsKey = hp.Pointer;
            _healthParamsRef = hp;
            _healthParamsAlive = true;
            _healthParamsMoved = false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.HealthParamsShowPost, ex);
        }
    }

    internal static bool TrySkipPlayerHealthPanelClose(UIElement? element)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepHealth) || ErrorsTripped(GuardFeature.KeepHealthPanelClose) || HealthyInventoryCompat.Detected || element is not InventoryScreenHealthPanel hp) return false;
        try
        {
            if (!IsTrackedRaidScreenAlive()) return false;
            var ip = _itemsPanelRef;
            if (ip == null || ip._healthPanel == null || ip._healthPanel.Pointer != hp.Pointer) return false;
            if (!_healthPanelAlive || !IsAliveComp(hp)) { _healthPanelAlive = false; return false; }
            if (!_healthPanelMoved)
            {
                if (!hp.gameObject.activeSelf)
                {
                    _healthPanelAlive = false;
                    return false;
                }
                var tr = hp.transform;
                _healthPanelHome = tr.localPosition;
                tr.localPosition = _healthPanelHome + new Vector3(100000f, 0f, 0f);
                _healthPanelMoved = true;
                _healthPanelKey = hp.Pointer;
                _healthPanelRef = hp;
                LogOnce("keep-healthpanel-offcanvas", "keep-alive: player InventoryScreenHealthPanel hidden off-canvas instead of Close");
            }
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepHealthPanelClose, ex);
            return false;
        }
    }

    internal static bool TrySkipPlayerHealthPanelShow(InventoryScreenHealthPanel? hp)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepHealth) || ErrorsTripped(GuardFeature.KeepHealthPanelShow) || HealthyInventoryCompat.Detected || hp == null || hp.Pointer == IntPtr.Zero) return false;
        try
        {
            if (hp.Pointer != _healthPanelKey || !_healthPanelAlive || !_healthPanelMoved) return false;
            if (!IsTrackedRaidScreenAlive() || !IsAliveComp(hp)) return false;
            try { hp.transform.localPosition = _healthPanelHome; } catch (Exception ex) { LogError("keep-healthpanel-show-move", ex); }
            try { if (!hp.gameObject.activeSelf) hp.gameObject.SetActive(true); } catch { }
            _healthPanelMoved = false;
            LogOnce("keep-healthpanel-show", "keep-alive: player InventoryScreenHealthPanel.Show skipped (restored on-canvas)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepHealthPanelShow, ex);
            return false;
        }
    }

    internal static void OnHealthPanelShowFinished(InventoryScreenHealthPanel? hp)
    {
        if (_worldEnding) return;
        if (!FeatureAllowed(TsbFeature.KeepHealth) || ErrorsTripped(GuardFeature.HealthPanelShowPost) || HealthyInventoryCompat.Detected || hp == null || hp.Pointer == IntPtr.Zero) return;
        try
        {
            var ip = _itemsPanelRef;
            if (ip == null || ip._healthPanel == null || ip._healthPanel.Pointer != hp.Pointer) return;
            _healthPanelKey = hp.Pointer;
            _healthPanelRef = hp;
            _healthPanelAlive = true;
            _healthPanelMoved = false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.HealthPanelShowPost, ex);
        }
    }

}
