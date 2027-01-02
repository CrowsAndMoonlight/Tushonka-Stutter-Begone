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
    private static bool _hooksOk = true;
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

    /// <summary>Fail-closed gate: HUD keep only engages when all keep-alive hooks applied.</summary>
    internal static void SetHooksOk(bool ok)
    {
        _hooksOk = ok;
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
    /// True only while the battle UI screen is driven by RaidBattleUIScreenController. The same persistent
    /// EftBattleUIScreen is also driven by HideoutBattleUIScreenController in the hideout (and its shooting
    /// range); TSB must never keep the HUD off-canvas there. Any other/unknown controller bails to vanilla.
    /// </summary>
    private static bool IsRaidController(EftBattleUIScreen screen)
    {
        try
        {
            var c = screen._controller;
            if (c == null) return false;
            return c is EftBattleUIScreen.RaidBattleUIScreenController;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Diagnostic (TSB_DIAG builds only): log HUD keep-alive state at transition points.</summary>
    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogState(string context, UIScreen? screen = null)
    {
#if TSB_DIAG
        try
        {
            var refScreen = _hudRef;
            bool refAlive = IsAlive(refScreen);
            bool activeSelf = false, activeInHierarchy = false;
            float x = 0f, alpha = -1f;
            if (refAlive)
            {
                var go = refScreen!.gameObject;
                if (go != null)
                {
                    activeSelf = go.activeSelf;
                    activeInHierarchy = go.activeInHierarchy;
                }
                x = refScreen.transform.localPosition.x;
                var cg = _hudCanvasGroup;
                if (cg != null && cg.Pointer != IntPtr.Zero && cg.m_CachedPtr != IntPtr.Zero) alpha = cg.alpha;
            }
            string ctrl = "?";
            try
            {
                var s = screen as EftBattleUIScreen ?? (refAlive ? refScreen : null);
                if (s != null)
                {
                    var c = s._controller;
                    ctrl = c != null ? c.GetType().Name : "null";
                }
            }
            catch (Exception ex) { ctrl = "err:" + ex.GetType().Name; }
            bool screenAlive = screen != null ? IsAlive(screen) : false;
            ContainersPoolRuntime.LogNote("hud", $"{context} f={Time.frameCount} ending={_worldEnding} worldAlive={RaidWorldAlive()} moved={_hudMoved} keySet={_hudKey != IntPtr.Zero} refAlive={refAlive} activeSelf={activeSelf} activeInHierarchy={activeInHierarchy} localX={x:F0} alpha={alpha:F2} ctrl={ctrl} screenAlive={screenAlive}");
        }
        catch { }
#endif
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
                catch (Exception ex) { ContainersPoolRuntime.LogError("hud-world-end-deactivate", ex); }
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogError("hud-world-end", ex); }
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
        LogState("Tick: tracked raid world dead -> restore/reset");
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
        LogState($"OnRaidScopeReset({reason}) enter");
        _worldEnding = true;
        RestoreHudForWorldEnd(reason);
        Reset();
    }

    /// <summary>Called on GameWorld.OnGameStarted (raid world) and as a fallback.</summary>
    internal static void OnWorldStarted(GameWorld? world)
    {
        LogState("OnWorldStarted enter");
        _worldEnding = false;
        // Fallback if the player jumped worlds without a non-raid screen open: never start a new raid world
        // with a HUD left off-canvas.
        RestoreHudForWorldEnd("world-start");
        Reset();
        if (_enabled && world != null && world.Pointer != IntPtr.Zero) _worldRef = world;
        LogState("OnWorldStarted exit");
    }

    /// <summary>
    /// Re-arms raid HUD keep after an in-raid scope reset (circuit breaker or unrelated compat fold) when
    /// the raid world is still alive and HUD keep is still allowed. OnRaidScopeReset already restored any
    /// off-canvas HUD and disarmed tracking; this clears the world-ending latch and rebinds the world.
    /// </summary>
    internal static void RearmForRaid(GameWorld? world)
    {
        if (!_enabled || !_hooksOk) return;
        if (!ContainersPoolRuntime.HudKeepAllowed) return;
        if (world == null || world.Pointer == IntPtr.Zero || world.m_CachedPtr == IntPtr.Zero) return;
        _worldEnding = false;
        Reset();
        _worldRef = world;
        LogState("RearmForRaid");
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
        if (screen is not EftBattleUIScreen eb) return false;
        LogState("hide enter", eb);
        if (!_enabled || _worldEnding) return false;
        try
        {
            if (!IsRaidController(eb))
            {
                // HideoutBattleUIScreenController (hideout / shooting range) or unknown controller: TSB must
                // not keep the HUD off-canvas outside a raid. Run the raid-scope reset (restores/deactivates
                // any stale off-canvas HUD and cleans leftover raid UI) and let vanilla HideGameObject run.
                LogState("hide: non-raid controller -> raid-scope reset + vanilla hide", eb);
                ContainersPoolRuntime.OnNonRaidHudScreen("non-raid-hud-hide");
                return false;
            }
            if (!_hooksOk || !ContainersPoolRuntime.HudKeepAllowed || ContainersPoolRuntime.ErrorsTripped(ContainersPoolRuntime.GuardFeature.HudKeepHide))
            {
                // Keep-alive disabled (hook gate / circuit breaker): restore any off-canvas move first so the
                // vanilla hide runs on an on-canvas root, then let vanilla HideGameObject run.
                if (_hudMoved)
                {
                    eb.transform.localPosition = _hudHomeLocalPos;
                    _hudMoved = false;
                    LogState("hide: keep disabled -> restored on-canvas, vanilla hide", eb);
                }
                return false;
            }
            if (!RaidWorldAlive() || !IsAlive(eb)) { LogState("hide bail: world/screen dead", eb); return false; }
            if (_hudKey != IntPtr.Zero && eb.Pointer != _hudKey) { LogState("hide bail: key mismatch", eb); return false; }
            if (!eb.gameObject.activeSelf) { LogState("hide bail: already inactive", eb); return false; }
            if (_hudMoved) { LogState("hide: already off-canvas -> skip vanilla again", eb); return true; } // already hidden off-canvas

            if (_hudKey == IntPtr.Zero)
            {
                _hudKey = eb.Pointer;
                _hudRef = eb;
                _hudCanvasGroup = null;
            }

            var tr = eb.transform;
            _hudHomeLocalPos = tr.localPosition;
            tr.localPosition = _hudHomeLocalPos + new Vector3(OffCanvasOffset, 0f, 0f);
            _hudMoved = true;
            LogState("hide -> off-canvas (vanilla HideGameObject skipped)", eb);
            ContainersPoolRuntime.LogOnce("hud-keep-hide", "keep-alive: raid HUD hide replaced by off-canvas move");
            return true;
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.HudKeepHide, ex);
            return false;
        }
    }

    /// <summary>
    /// UIScreen.ShowGameObject prefix. Returns true when the show was replaced by restoring the
    /// kept HUD root (no SetActive, no soft-show fade).
    /// </summary>
    internal static bool TryKeepOnShow(UIScreen? screen)
    {
        if (screen is not EftBattleUIScreen eb) return false;
        LogState("show enter", eb);
        if (!_enabled || _worldEnding) return false;
        try
        {
            if (!IsRaidController(eb))
            {
                // Hideout / shooting-range HUD show: restore any stale off-canvas HUD + clean raid scope,
                // then let vanilla ShowGameObject run (SetActive(true) + SoftShow).
                LogState("show: non-raid controller -> raid-scope reset + vanilla show", eb);
                ContainersPoolRuntime.OnNonRaidHudScreen("non-raid-hud-show");
                return false;
            }
            if (!_hooksOk || !ContainersPoolRuntime.HudKeepAllowed || ContainersPoolRuntime.ErrorsTripped(ContainersPoolRuntime.GuardFeature.HudKeepShow))
            {
                // Keep-alive disabled (hook gate / circuit breaker): never let vanilla show run on an
                // off-canvas root; restore the position and let vanilla ShowGameObject run.
                if (_hudMoved)
                {
                    eb.transform.localPosition = _hudHomeLocalPos;
                    _hudMoved = false;
                    LogState("show: keep disabled -> restored on-canvas, vanilla show", eb);
                }
                return false;
            }
            if (!RaidWorldAlive() || !IsAlive(eb)) { LogState("show bail: world/screen dead", eb); return false; }

            if (_hudKey == IntPtr.Zero)
            {
                // First raid HUD show of the raid: remember the instance and let the normal show run.
                _hudKey = eb.Pointer;
                _hudRef = eb;
                _hudCanvasGroup = null;
                LogState("show: first raid HUD instance tracked -> vanilla show", eb);
                return false;
            }
            if (eb.Pointer != _hudKey) { LogState("show bail: key mismatch", eb); return false; }
            if (!_hudMoved) { LogState("show: not moved -> vanilla show", eb); return false; } // normal show after a non-kept hide

            var tr = eb.transform;
            if (!eb.gameObject.activeSelf)
            {
                // The root was deactivated behind our back: restore it and let the normal show run.
                tr.localPosition = _hudHomeLocalPos;
                _hudMoved = false;
                LogState("show: root inactive behind our back -> restored pos, vanilla show", eb);
                return false;
            }

            tr.localPosition = _hudHomeLocalPos;
            _hudMoved = false;

            try
            {
                var cg = _hudCanvasGroup;
                if (cg == null || cg.Pointer == IntPtr.Zero || cg.m_CachedPtr == IntPtr.Zero)
                {
                    cg = eb.gameObject.GetComponent<CanvasGroup>();
                    _hudCanvasGroup = cg;
                }
                if (cg != null && cg.Pointer != IntPtr.Zero && cg.m_CachedPtr != IntPtr.Zero)
                {
                    if (cg.alpha < 0.999f) cg.alpha = 1f;
                    if (!cg.blocksRaycasts) cg.blocksRaycasts = true;
                    if (!cg.interactable) cg.interactable = true;
                }
            }
            catch { }

            LogState("show -> restored on-canvas (vanilla ShowGameObject skipped)", eb);
            ContainersPoolRuntime.LogOnce("hud-keep-show", "keep-alive: raid HUD show replaced by position restore");
            return true;
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.NoteError(ContainersPoolRuntime.GuardFeature.HudKeepShow, ex);
            return false;
        }
    }
}
