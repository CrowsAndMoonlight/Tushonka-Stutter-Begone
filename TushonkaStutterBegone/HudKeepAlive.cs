using EFT;
using EFT.UI;
using EFT.UI.Screens;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Keeps the in-raid HUD screen (EftBattleUIScreen) alive across the inventory open/close swap.
/// EFT hides the HUD when the inventory opens (UIScreen.HideGameObject -> SetActive(false)) and
/// re-shows it when the inventory closes (UIScreen.ShowGameObject(false) -> SetActive(true) + fade).
/// Both SetActive calls cost ~0.8-1.5 ms and dirty the canvas. Instead the HUD root is hidden by
/// moving it off-canvas and restored on show without touching CanvasGroup or SetActive.
/// Only the non-generic UIScreen methods are hooked; BattleUIScreen&lt;,&gt; is never patched.
/// </summary>
internal static class HudKeepAliveRuntime
{
    private const float OffCanvasOffset = 100000f;

    private static bool _enabled;
    private static GameWorld? _worldRef;
    private static IntPtr _hudKey;
    private static EftBattleUIScreen? _hudRef;
    private static bool _hudMoved;
    private static Vector3 _hudHomeLocalPos;
    private static CanvasGroup? _hudCanvasGroup;
    private static int _prewarmAttempts;

    internal static bool Tracked => _hudKey != IntPtr.Zero;

    /// <summary>
    /// Finds the active raid HUD root during deploy so HUD children (QuickAccessPanel) are recognized
    /// from the very first inventory open (otherwise the first open/close miss the QuickAccess keep).
    /// </summary>
    internal static void PrewarmTrackHud()
    {
        if (!_enabled || _hudKey != IntPtr.Zero || !RaidWorldAlive()) return;
        try
        {
            if (_prewarmAttempts++ % 30 != 0) return;
            var all = Resources.FindObjectsOfTypeAll<EftBattleUIScreen>();
            if (all == null) return;
            for (int i = 0; i < all.Length; i++)
            {
                var s = all[i];
                if (s == null || s.Pointer == IntPtr.Zero || s.m_CachedPtr == IntPtr.Zero) continue;
                try
                {
                    if (s.gameObject == null || !s.gameObject.scene.IsValid()) continue;
                    if (!s.gameObject.activeInHierarchy) continue;
                }
                catch { continue; }
                _hudKey = s.Pointer;
                _hudRef = s;
                _hudCanvasGroup = null;
                ContainersPoolRuntime.LogOnce("hud-prewarm-track", "keep-alive: tracked raid HUD root from scene at deploy");
                return;
            }
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.NoteError("hud-prewarm", ex);
        }
    }

    internal static void Initialize(bool enabled)
    {
        _enabled = enabled;
        Reset();
    }

    private static void Reset()
    {
        _worldRef = null;
        _hudKey = IntPtr.Zero;
        _hudRef = null;
        _hudMoved = false;
        _hudHomeLocalPos = default;
        _hudCanvasGroup = null;
        _prewarmAttempts = 0;
    }

    /// <summary>True when the component belongs to the tracked raid HUD root hierarchy.</summary>
    internal static bool IsHudChild(Component? c)
    {
        try
        {
            var hud = _hudRef;
            if (c == null || hud == null || hud.Pointer == IntPtr.Zero || hud.m_CachedPtr == IntPtr.Zero) return false;
            return c.transform.IsChildOf(hud.transform);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsHudOffCanvas => _hudMoved;

    /// <summary>Called from the GameWorld.OnGameStarted postfix (raid world only).</summary>
    internal static void OnWorldStarted(GameWorld? world)
    {
        Reset();
        if (_enabled && world != null && world.Pointer != IntPtr.Zero) _worldRef = world;
    }

    private static bool RaidWorldAlive()
    {
        var world = _worldRef;
        try
        {
            return world != null && world.Pointer != IntPtr.Zero && world.m_CachedPtr != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAlive(UIScreen? screen)
    {
        return screen != null && screen.Pointer != IntPtr.Zero && screen.m_CachedPtr != IntPtr.Zero;
    }

    /// <summary>
    /// UIScreen.HideGameObject prefix. Returns true when the hide was replaced by an off-canvas move.
    /// </summary>
    internal static bool TryKeepOnHide(UIScreen? screen)
    {
        if (!_enabled || screen is not EftBattleUIScreen) return false;
        try
        {
            if (!RaidWorldAlive() || !IsAlive(screen)) return false;
            if (_hudKey != IntPtr.Zero && screen.Pointer != _hudKey) return false;
            if (!screen.gameObject.activeSelf) return false;
            if (_hudMoved) return true; // already hidden off-canvas

            if (_hudKey == IntPtr.Zero)
            {
                _hudKey = screen.Pointer;
                _hudRef = (EftBattleUIScreen)screen;
                _hudCanvasGroup = null;
            }

            var tr = screen.transform;
            _hudHomeLocalPos = tr.localPosition;
            tr.localPosition = _hudHomeLocalPos + new Vector3(OffCanvasOffset, 0f, 0f);
            _hudMoved = true;
            ContainersPoolRuntime.LogOnce("hud-keep-hide", "keep-alive: raid HUD hide replaced by off-canvas move");
            return true;
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.NoteError("hud-keep-hide", ex);
            return false;
        }
    }

    /// <summary>
    /// UIScreen.ShowGameObject prefix. Returns true when the show was replaced by restoring the
    /// kept HUD root (no SetActive, no soft-show fade).
    /// </summary>
    internal static bool TryKeepOnShow(UIScreen? screen)
    {
        if (!_enabled || screen is not EftBattleUIScreen) return false;
        try
        {
            if (!RaidWorldAlive() || !IsAlive(screen)) return false;

            if (_hudKey == IntPtr.Zero)
            {
                // First HUD show of the raid: remember the instance and let the normal show run.
                _hudKey = screen.Pointer;
                _hudRef = (EftBattleUIScreen)screen;
                _hudCanvasGroup = null;
                return false;
            }
            if (screen.Pointer != _hudKey) return false;
            if (!_hudMoved) return false; // normal show after a non-kept hide

            var tr = screen.transform;
            if (!screen.gameObject.activeSelf)
            {
                // The root was deactivated behind our back: restore it and let the normal show run.
                tr.localPosition = _hudHomeLocalPos;
                _hudMoved = false;
                return false;
            }

            tr.localPosition = _hudHomeLocalPos;
            _hudMoved = false;

            try
            {
                var cg = _hudCanvasGroup;
                if (cg == null || cg.Pointer == IntPtr.Zero)
                {
                    cg = screen.gameObject.GetComponent<CanvasGroup>();
                    _hudCanvasGroup = cg;
                }
                if (cg != null && cg.Pointer != IntPtr.Zero)
                {
                    if (cg.alpha < 0.999f) cg.alpha = 1f;
                    if (!cg.blocksRaycasts) cg.blocksRaycasts = true;
                    if (!cg.interactable) cg.interactable = true;
                }
            }
            catch { }

            ContainersPoolRuntime.LogOnce("hud-keep-show", "keep-alive: raid HUD show replaced by position restore");
            return true;
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.NoteError("hud-keep-show", ex);
            return false;
        }
    }
}

