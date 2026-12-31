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
///
/// The keep-alive state is raid-world scoped: a per-frame liveness watchdog (and the OnGameStarted fallback)
/// detects the torn-down raid world, undoes any off-canvas move and deactivates the root (mirroring the
/// HideGameObject that was skipped) so the persistent EftBattleUIScreen is reused on-canvas and visible by
/// the next raid or hideout (RaidBattleUIScreenController / HideoutBattleUIScreenController share the screen).
/// </summary>
internal static class HudKeepAliveRuntime
{
    private const float OffCanvasOffset = 100000f;

    private static bool _enabled;
    private static bool _worldEnding;
    private static GameWorld? _worldRef;
    private static IntPtr _hudKey;
    private static EftBattleUIScreen? _hudRef;
    private static bool _hudMoved;
    private static Vector3 _hudHomeLocalPos;
    private static CanvasGroup? _hudCanvasGroup;

    internal static void Initialize(bool enabled)
    {
        _enabled = enabled;
        _worldEnding = false;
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
    }

    /// <summary>
    /// Undo a TSB off-canvas HUD hide before the world/UI is reused: restore the canvas position and
    /// deactivate the root, which is exactly the state vanilla UIScreen.HideGameObject would have left.
    /// If the HUD was not moved there is nothing to do (it is either shown on-canvas or already hidden).
    /// </summary>
    private static void RestoreHudForWorldEnd(string reason)
    {
        if (!_hudMoved) return;
        var hud = _hudRef;
        try
        {
            if (IsAlive(hud))
            {
                hud!.transform.localPosition = _hudHomeLocalPos;
                try
                {
                    if (hud.gameObject != null && hud.gameObject.activeSelf) hud.gameObject.SetActive(false);
                }
                catch (Exception ex) { ContainersPoolRuntime.NoteError("hud-world-end-deactivate", ex); }
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.NoteError("hud-world-end", ex); }
        _hudMoved = false;
        ContainersPoolRuntime.LogNote("hud", $"raid HUD keep-alive state restored/deactivated ({reason})");
    }

    /// <summary>
    /// Called every frame (ModRuntime.Update). The raid world is a scene MonoBehaviour: when EFT tears the
    /// raid down, the object is destroyed and m_CachedPtr becomes zero. That is the world-end signal used
    /// instead of a GameWorld.Dispose Harmony patch (which is already patched by another mod).
    /// </summary>
    internal static void Tick()
    {
        if (!_enabled || _worldEnding) return;
        var world = _worldRef;
        if (world == null) return;
        if (RaidWorldAlive()) return;
        _worldEnding = true;
        RestoreHudForWorldEnd("world-lost");
        Reset();
    }

    /// <summary>
    /// Called by ContainersPoolRuntime whenever the raid scope is reset for a world transition
    /// (non-raid lobby/hideout screen open, world start, initialize): restore/deactivate any off-canvas
    /// HUD and disarm the HUD keep-alive until the next raid world starts.
    /// </summary>
    internal static void OnRaidScopeReset(string reason)
    {
        if (!_enabled) return;
        _worldEnding = true;
        RestoreHudForWorldEnd(reason);
        Reset();
    }

    /// <summary>Called on GameWorld.OnGameStarted (raid world) and as a fallback.</summary>
    internal static void OnWorldStarted(GameWorld? world)
    {
        _worldEnding = false;
        // Fallback if the player jumped worlds without a non-raid screen open: never start a new raid world
        // with a HUD left off-canvas.
        RestoreHudForWorldEnd("world-start");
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
        if (!_enabled || _worldEnding || screen is not EftBattleUIScreen) return false;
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
        if (!_enabled || _worldEnding || screen is not EftBattleUIScreen) return false;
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
