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
/// Raid InventoryScreen kept-close/fast-show: close prefix, fast-show, flush/heal and the
/// DynamicMaps / HealthyInventory active-state shims that keep the off-canvas screen consistent.
/// Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    /// <summary>
    /// InventoryScreen.Close prefix hook. When the close was marked keepable (<see cref="_keepThisClose"/>),
    /// hides the screen without tearing it down and skips the original Close.
    /// </summary>
    internal static bool TryKeepScreenOnClose(InventoryScreen? screen)
    {
        bool keep = _keepThisClose;
        _keepThisClose = false;
        if (_worldEnding || !ScreenKeepAllowed || ErrorsTripped(GuardFeature.KeepScreenClose) || DynamicMapsCompat.NoRootKeepAlive || HealthyInventoryCompat.ScreenKeepDisabled || LiveGearPreviewCompat.ScreenKeepDisabled || LootRadiusCompat.DisableScreenKeep || !keep || screen == null || screen.Pointer == IntPtr.Zero) return false;
        if (screen.Pointer != _screenKey || !IsScreenAlive(screen)) return false;
        try
        {
#if TSB_PROFILING
            KcBegin();
#endif
            // Side effects normally performed by InventoryScreen.Close.
            try { CameraManager.Instance?.Blur(false, 0.5f); } catch (Exception ex) { LogError("keep-close-blur", ex); }
#if TSB_PROFILING
            KcMark("Blur");
#endif
            try { screen._inventoryController?.StopProcesses(); } catch (Exception ex) { LogError("keep-close-stop", ex); }
#if TSB_PROFILING
            KcMark("StopProcesses");
#endif
            try
            {
                if (screen._inventoryController is EFT.Player.PlayerInventoryController pic) pic.SetNextProcessLocked(true);
            }
            catch (Exception ex) { LogError("keep-close-lock", ex); }
#if TSB_PROFILING
            KcMark("SetNextProcessLocked");
#endif

            // Ensure a still-running fade-in cannot leave the kept screen translucent.
            try
            {
                var cg = GetScreenCanvasGroup(screen);
                if (cg != null && cg.Pointer != IntPtr.Zero && cg.alpha < 0.999f) cg.alpha = 1f;
            }
            catch { }
#if TSB_PROFILING
            KcMark("CanvasGroup");
#endif

            try
            {
                var sm = StaticManager.Instance;
                if (sm != null)
                {
                    var sc = screen._showCoroutine;
                    if (sc != null) { sm.StopCoroutine(sc); screen._showCoroutine = null; }
                    var hc = screen._hideCoroutine;
                    if (hc != null) { sm.StopCoroutine(hc); screen._hideCoroutine = null; }
                }
            }
            catch (Exception ex) { LogError("keep-close-coroutine", ex); }
#if TSB_PROFILING
            KcMark("Coroutines");
#endif

            // Hide by moving the screen root off-canvas: no CanvasGroup writes, no SetActive, no
            // Selectable notifications, and the canvas keeps its built geometry.
            try
            {
                var tr = screen.transform;
                _screenHomeLocalPos = tr.localPosition;
                tr.localPosition = _screenHomeLocalPos + new Vector3(100000f, 0f, 0f);
                _screenMoved = true;
            }
            catch (Exception ex) { LogError("keep-close-move", ex); }
#if TSB_PROFILING
            KcMark("Move");
            KcEnd();
#endif

            _screenKept = true;
            if (HealthyInventoryCompat.Detected) _hiSkipClosePostfix = true;
            // LootRadius registers its nearby-items panel on ItemsPanel.Show and closes it through the
            // ItemsPanel.UI disposable on a vanilla inventory close. The kept close skips that Close/UI
            // dispose, so ask the verified bridge to close the panel now; the next fast-show rebuilds it
            // at the player's current position.
            try { LootRadiusCompat.OnKeptScreenClose(); } catch (Exception ex) { LogError("keep-close-lootradius", ex); }
            LogOnce("keep-screen-close", "keep-alive: raid InventoryScreen.Close skipped (screen hidden, kept alive)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepScreenClose, ex);
            return false;
        }
    }

    /// <summary>
    /// InventoryScreen.Show(full) prefix hook. Returns true when the original Show(full) was skipped for the
    /// kept-alive raid screen (plain Gear tab, no loot item). Non-eligible opens on a kept screen first restore
    /// it to a fully closed state so the normal Show(full) path can rebuild it.
    /// </summary>
    internal static bool TryFastShowScreen(
        InventoryScreen? screen, IHealthController? healthController, InventoryController? inventoryController,
        QuestController? questController, AchievementsController? achievementsController, PrestigeController? prestigeController,
        CompoundItem? lootItem, EInventoryTab tab, IEftSession? session, ItemContext? itemContext, bool showAsGridContent)
    {
        if (_worldEnding) return false;
            if (!ScreenKeepAllowed || ErrorsTripped(GuardFeature.FastShow) || DynamicMapsCompat.NoRootKeepAlive || HealthyInventoryCompat.ScreenKeepDisabled || LiveGearPreviewCompat.ScreenKeepDisabled || LootRadiusCompat.DisableScreenKeep || screen == null || screen.Pointer == IntPtr.Zero) return false;
        try
        {
            CancelScreenWarmForOpen(screen);
            if (!_screenKept) return false;
            if (screen.Pointer != _screenKey || !IsScreenAlive(screen))
            {
                FlushKeptScreen(_screenRef, "dead");
                return false;
            }
            if (_screenRef == null || _screenRef.Pointer != screen.Pointer) _screenRef = screen;

            bool tabOk = tab == EInventoryTab.Unchanged || tab == EInventoryTab.Gear;
            bool eligible = lootItem == null
                && tabOk
                && inventoryController != null && inventoryController.Pointer == _playerInventoryControllerKey
                && !_lootShown
                && screen._lootItem == null
                && IsPanelAlive(_itemsPanelRef)
                && _gearTabActive
                && IsGearSelected(screen)
                && (_lastPlainItemsFrame == int.MinValue || Time.frameCount - _lastPlainItemsFrame >= 5)
                && _playerEquipmentTabKey != IntPtr.Zero && _playerEquipmentTabAlive
                && _playerEquipmentTabRef != null && IsOpenEquipmentTab(_playerEquipmentTabRef);

            if (eligible)
            {
                if (healthController != null) screen._healthController = healthController;
                if (inventoryController != null) screen._inventoryController = inventoryController;
                if (questController != null) screen._questController = questController;
                if (achievementsController != null) screen._achievementsController = achievementsController;
                if (prestigeController != null) screen._prestigeController = prestigeController;
                if (session != null) screen._backEndSession = session;
                if (itemContext != null) screen._itemContext = itemContext;
                screen._lootItem = null;

                // Mirror InventoryScreen.Show(full)'s side effect that unlocks PlayerInventoryController
                // processes. The kept close mirrors InventoryScreen.Close's SetNextProcessLocked(true);
                // skipping Show(full) on fast-show would otherwise leave it locked, so LoadMagazine and
                // UnloadMagazine fail WaitForProcess with "Next process is locked."
                try
                {
                    if (inventoryController is EFT.Player.PlayerInventoryController pic)
                    {
                        pic.SetNextProcessLocked(false);
                        LogOnce("fast-show-unlock", "keep-alive: PlayerInventoryController.SetNextProcessLocked(false) mirrored on fast-show");
                    }
                }
                catch (Exception ex) { LogError("fast-show-unlock", ex); }

                _screenKept = false;
                _keepThisClose = false;
                _lastPlainItemsFrame = int.MinValue;
                // Bring the kept screen back on-canvas (no CanvasGroup / SetActive / layout work).
                try
                {
                    if (_screenMoved)
                    {
                        screen.transform.localPosition = _screenHomeLocalPos;
                        _screenMoved = false;
                    }
                }
                catch (Exception ex) { LogError("fast-show-move", ex); }

                try
                {
                    var cg = GetScreenCanvasGroup(screen);
                    if (cg != null && cg.Pointer != IntPtr.Zero && cg.alpha < 0.999f) cg.alpha = 1f;
                }
                catch { }

                try { CameraManager.Instance?.Blur(true, 0.5f); } catch (Exception ex) { LogError("fast-show-blur", ex); }
                try
                {
                    if (screen._playBackpackSounds) Comfort.Common.Singleton<GUISounds>.Instance?.PlayUISound(EUISoundType.BackpackOpen);
                }
                catch (Exception ex) { LogError("fast-show-sound", ex); }
                // TSB skipped Show(full)/EquipmentTab.Show, so LiveGearPreview's own postfix did not run;
                // ask it to re-show the preview it suspended on the kept close. Runs its normal checks
                // (enabled / show-in-raid / profile / cached model or rebuild).
                try { LiveGearPreviewCompat.OnFastShow(_itemsPanelRef, _playerEquipmentTabRef); }
                catch (Exception ex) { LogError("fast-show-lgp", ex); }
                // TSB skipped InventoryScreen.Show(full)/ItemsPanel.Show, so LootRadius's ItemsPanel.Show
                // postfix did not run. With the verified 1.6.x bridge, rebuild its nearby-items panel now
                // for the player's current position (same effect as a vanilla open, without Show(full)).
                try { LootRadiusCompat.OnFastShow(_itemsPanelRef, itemContext, inventoryController); }
                catch (Exception ex) { LogError("fast-show-lootradius", ex); }
                LogOnce("keep-screen-show", "keep-alive: raid InventoryScreen.Show(full) skipped (screen re-activated)");
                return true;
            }

            FlushKeptScreen(screen, lootItem != null ? "loot-open" : "not-eligible");
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.FastShow, ex);
            return false;
        }
    }

    private static void FlushKeptScreen(InventoryScreen? screen, string reason)
    {
        bool wasKept = _screenKept;
        _screenKept = false;
        _keepThisClose = false;
        _lootShown = false;
        _lastPlainItemsFrame = int.MinValue;
        if (!wasKept) return;
        LogNote("keep-alive", $"flush kept raid screen ({reason})");
        bool prevClosing = _raidClosing;
        _raidClosing = true;
        try
        {
            // Stop the fade coroutines (normally done by UIScreen.Close).
            try
            {
                var sm = StaticManager.Instance;
                if (sm != null && screen != null && IsScreenAlive(screen))
                {
                    var sc = screen._showCoroutine;
                    if (sc != null) { sm.StopCoroutine(sc); screen._showCoroutine = null; }
                    var hc = screen._hideCoroutine;
                    if (hc != null) { sm.StopCoroutine(hc); screen._hideCoroutine = null; }
                }
            }
            catch (Exception ex) { LogError("flush-coroutine", ex); }

            // Close the item panel for real (disposes its subscriptions, deactivates it).
            var ip = _itemsPanelRef;
            if (IsPanelAlive(ip))
            {
                try { ip!.Close(); } catch (Exception ex) { LogError("flush-items-close", ex); }
            }

            if (screen != null && IsScreenAlive(screen))
            {
                bool restoreAndDeactivate = reason == "retrack";
                if (restoreAndDeactivate)
                {
                    try
                    {
                        if (_screenMoved)
                        {
                            screen.transform.localPosition = _screenHomeLocalPos;
                            _screenMoved = false;
                        }
                    }
                    catch { }
                }
                // Normal flush: the root stays active (and off-canvas if our keep-close hid it).
                // The in-flight Show(full) calls UIScreen.ShowGameObject right after; our hook turns
                // that into a position restore instead of an expensive SetActive(true) + fade.
                // Equivalent of UIScreen.Close minus InventoryScreen.Close's field resets: dispose the
                // screen subscriptions and clear the data fields. ScreenController is intentionally NOT
                // nulled because Show(full) is about to run for the in-flight open and reads it.
                try { screen.UI.Dispose(); } catch (Exception ex) { LogError("flush-screen-ui", ex); }
                if (restoreAndDeactivate)
                {
                    try { screen.gameObject.SetActive(false); } catch (Exception ex) { LogError("flush-hide", ex); }
                }
                try
                {
                    screen._backEndSession = null;
                    screen._insurance = null;
                    screen._profile = null;
                    screen._inventoryController = null;
                    screen._healthController = null;
                    screen._questController = null;
                    screen._achievementsController = null;
                    screen._prestigeController = null;
                    screen._lootItem = null;
                }
                catch (Exception ex) { LogError("flush-fields", ex); }
            }
        }
        catch (Exception ex)
        {
            LogError("flush", ex);
        }
        finally
        {
            _raidClosing = prevClosing;
        }
    }

    internal static bool TrySuppressTrackedScreenHide(IntPtr pointer)
    {
        if (_worldEnding) return false;
        if (!ScreenKeepAllowed || ErrorsTripped(GuardFeature.KeepScreenClose) || !_screenKept || pointer == IntPtr.Zero || pointer != _screenKey) return false;
        LogOnce("keep-screen-hide-suppressed", "keep-alive: raid screen HideGameObject suppressed (kept active-hidden)");
        return true;
    }

    private static void RestoreMovedScreenIfNeeded()
    {
        if (!_screenMoved) return;
        var screen = _screenRef;
        try
        {
            if (IsScreenAlive(screen)) screen!.transform.localPosition = _screenHomeLocalPos;
        }
        catch { }
        _screenMoved = false;
    }

    /// <summary>
    /// UIScreen.HideGameObject prefix for the tracked raid InventoryScreen when its vanilla Close runs
    /// (loot/corpse closes). The root is hidden by moving it off-canvas instead of SetActive(false)
    /// (~3.6-4 ms). The vanilla Close body still runs and resets all screen fields.
    /// </summary>
    internal static bool TryKeepInventoryScreenOnHide(UIScreen? uiScreen)
    {
        if (_worldEnding) return false;
        if (!ScreenKeepAllowed || ErrorsTripped(GuardFeature.KeepScreenHide) || DynamicMapsCompat.NoRootKeepAlive || uiScreen is not InventoryScreen screen) return false;
        try
        {
            if (_screenKey == IntPtr.Zero || screen.Pointer != _screenKey || !IsScreenAlive(screen)) return false;
            if (!screen.gameObject.activeSelf) return false;
            if (_screenMoved) return true;
            var tr = screen.transform;
            _screenHomeLocalPos = tr.localPosition;
            tr.localPosition = _screenHomeLocalPos + new Vector3(100000f, 0f, 0f);
            _screenMoved = true;
            LogOnce("keep-screen-hide-move", "keep-alive: raid InventoryScreen hide replaced by off-canvas move");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepScreenHide, ex);
            return false;
        }
    }

    /// <summary>
    /// UIScreen.ShowGameObject prefix for the tracked raid InventoryScreen. When the root is still active
    /// (kept/flushed or hidden off-canvas by our Close hook), restore it in place instead of running
    /// SetActive(true) + soft-show fade (~4.5-6.5 ms).
    /// </summary>
    internal static bool TryKeepInventoryScreenOnShow(UIScreen? uiScreen)
    {
        if (_worldEnding) return false;
        if (!ScreenKeepAllowed || ErrorsTripped(GuardFeature.KeepScreenShow) || DynamicMapsCompat.NoRootKeepAlive || uiScreen is not InventoryScreen screen) return false;
        try
        {
            if (_screenKey == IntPtr.Zero || screen.Pointer != _screenKey || !IsScreenAlive(screen)) return false;
            if (!_screenMoved) return false;
            if (!screen.gameObject.activeSelf)
            {
                // The root was deactivated behind our back: restore its position and let vanilla show run.
                screen.transform.localPosition = _screenHomeLocalPos;
                _screenMoved = false;
                return false;
            }
            screen.transform.localPosition = _screenHomeLocalPos;
            _screenMoved = false;
            try
            {
                var cg = GetScreenCanvasGroup(screen);
                if (cg != null && cg.Pointer != IntPtr.Zero)
                {
                    if (cg.alpha < 0.999f) cg.alpha = 1f;
                    if (!cg.blocksRaycasts) cg.blocksRaycasts = true;
                    if (!cg.interactable) cg.interactable = true;
                }
            }
            catch { }
            LogOnce("keep-screen-show-restore", "keep-alive: raid InventoryScreen ShowGameObject replaced by position restore");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepScreenShow, ex);
            return false;
        }
    }

    /// <summary>
    /// Transpiler target for DynamicMaps' MapPeekComponent.Update (soft compatibility shim in
    /// <see cref="DynamicMapsCompat"/>): reports the raid InventoryScreen as inactive while our keep-alive
    /// holds it active off-canvas (deploy warm before first open, or kept closed), so DynamicMaps' minimap
    /// and peek overlay keep working. Every other GameObject returns its real activeInHierarchy value.
    /// </summary>
    internal static bool IsActiveInHierarchyForDynamicMaps(GameObject? go)
    {
        if (go == null) return false;
        try
        {
            if (_enabled)
            {
                IntPtr ptr = go.Pointer;
                if (ptr != IntPtr.Zero)
                {
                    if (_screenWarmMoved && ptr == _screenWarmGoKey)
                    {
                        LogOnce("compat-dm-peek-warm", "compat: DynamicMaps saw deploy-warmed off-canvas InventoryScreen as inactive");
                        return false;
                    }
                    if ((_screenMoved || _screenKept) && ptr == _screenGoKey)
                    {
                        LogOnce("compat-dm-peek-closed", "compat: DynamicMaps saw kept-closed off-canvas InventoryScreen as inactive");
                        return false;
                    }
                }
            }
            return go.activeInHierarchy;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Transpiler target for Healthy Inventory's HealthColumn.Refresh (soft compatibility shim in
    /// <see cref="HealthyInventoryCompat"/>): reports TSB's held off-canvas corpse loot root as inactive
    /// so Healthy Inventory's loot-panel check does not hide its health column after a corpse was closed.
    /// Every other GameObject returns its real activeSelf value.
    /// </summary>
    internal static bool IsActiveSelfForHealthyInventory(GameObject? go)
    {
        if (go == null) return false;
        try
        {
            if (_enabled)
            {
                IntPtr ptr = go.Pointer;
                var cp = _complexPanelRef;
                if (ptr != IntPtr.Zero && cp != null && cp.Pointer != IntPtr.Zero && cp.m_CachedPtr != IntPtr.Zero
                    && _complexPanelKey != IntPtr.Zero && cp.Pointer == _complexPanelKey
                    && (_corpseHeld || _complexPanelMoved || !_complexPanelShown))
                {
                    try
                    {
                        var rootGo = cp.gameObject;
                        if (rootGo != null && rootGo.Pointer == ptr)
                        {
                            LogOnce("compat-hi-held-corpse", "compat: HealthyInventory saw held off-canvas corpse loot root as inactive");
                            return false;
                        }
                    }
                    catch { }
                }
            }
            return go.activeSelf;
        }
        catch
        {
            return false;
        }
    }

}
