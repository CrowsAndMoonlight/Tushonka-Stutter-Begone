using BepInEx.Logging;
using EFT;
using EFT.Achievements;
using EFT.CameraControl;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Insurance;
using EFT.UI.Screens;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;


/// <summary>
/// ContainersPanel (the right-side pockets/rig/backpack/slots panel) instantiates a SlotView for
/// every visible slot and runs heavy per-slot positioning code on every Show. Two optimizations:
///  1. A shared pool of SlotViews (per equipment slot) reused across panel instances, so loot and
///     corpse panels never have to Object.Instantiate (~6 ms each) new slot views.
///  2. In raid, the player's own ContainersPanel is kept alive across inventory closes: its Show
///     rebuild and Close teardown are skipped (panel is only re-activated / hidden). Lobby, trader
///     and hideout inventory screens are never affected.
/// </summary>
internal static class ContainersPoolRuntime
{
    private const int PrewarmDelayFrames = 3;
    private const int PrewarmSearchLimitFrames = 300;
    private const float PrewarmFrameBudgetMs = 12.0f;

    private sealed class PooledEntry
    {
        public SlotView View = null!;
        public int Slot;
        public IntPtr LastPanel;
        public bool Free = true;
        public bool HasPocketsBaseSpacing;
        public float PocketsBaseSpacing;
    }

    // Keyed by SlotView native pointer.
    private static readonly Dictionary<IntPtr, PooledEntry> Pool = new();
    private static readonly Dictionary<IntPtr, Queue<EquipmentSlot>> PrewarmQueues = new();
    private static readonly HashSet<string> Logged = new();
    private static readonly List<ContainersPanel> PrewarmPanels = new();

    private static ManualLogSource? _log;
    private static bool _enabled;
    private static bool _prewarmEnabled;
    private static bool _prewarmScheduled;
    private static int _prewarmDelay;
    private static int _prewarmCursor;
    private static int _prewarmSearchFrames;
    private static int _prewarmCreated;
    private static int _forceNewInstantiate;

    // Raid keep-alive state (player's own inventory only).
    private static IntPtr _playerInventoryControllerKey;
    private static IntPtr _playerEquipmentKey;
    private static InventoryEquipment? _playerEquipmentRef;
    private static IntPtr _playerPanelKey;
    private static IntPtr _playerEquipmentTabKey;
    private static EquipmentTab? _playerEquipmentTabRef;
    private static bool _playerEquipmentTabAlive;
    private static bool _raidClosing;
    private static bool _gearTabActive = true;
    private static bool _tabShowSkipped;
    private static bool _equipTabMoved;
    private static Vector3 _equipTabHomeLocalPos;

    // Raid inventory screen keep-alive (whole screen, plain Gear tab state only).
    private static IntPtr _screenKey;
    private static IntPtr _itemsPanelKey;
    private static InventoryScreen? _screenRef;
    private static ItemsPanel? _itemsPanelRef;
    private static CanvasGroup? _screenCanvasGroup;
    private static bool _screenKept;
    private static bool _keepThisClose;
    private static bool _lootShown;
    private static int _lastPlainItemsFrame = int.MinValue;
    private static Vector3 _screenHomeLocalPos;
    private static bool _screenMoved;

    // Raid corpse ComplexStashPanel EquipmentTab clone keep-alive (one clone reused across corpses).
    private static IntPtr _complexPanelKey;
    private static ComplexStashPanel? _complexPanelRef;
    private static EquipmentTab? _corpseTab;
    private static bool _corpsePrewarmPending;
    private static int _corpsePrewarmNextFrame;

    internal static void Initialize(ManualLogSource log, bool enabled, bool prewarmEnabled)
    {
        _log = log;
        _enabled = enabled;
        _prewarmEnabled = prewarmEnabled;
        _prewarmScheduled = false;
        Pool.Clear();
        PrewarmQueues.Clear();
        PrewarmPanels.Clear();
        ResetPlayerState();
    }

    private static void ResetPlayerState()
    {
        RestoreMovedScreenIfNeeded();
        RestoreMovedEquipmentTabIfNeeded();
        _playerInventoryControllerKey = IntPtr.Zero;
        _playerEquipmentKey = IntPtr.Zero;
        _playerEquipmentRef = null;
        _playerPanelKey = IntPtr.Zero;
        _playerEquipmentTabKey = IntPtr.Zero;
        _playerEquipmentTabRef = null;
        _playerEquipmentTabAlive = false;
        _raidClosing = false;
        _gearTabActive = true;
        _tabShowSkipped = false;

        _screenKey = IntPtr.Zero;
        _itemsPanelKey = IntPtr.Zero;
        _screenRef = null;
        _itemsPanelRef = null;
        _screenCanvasGroup = null;
        _screenKept = false;
        _keepThisClose = false;
        _lootShown = false;
        _lastPlainItemsFrame = int.MinValue;
        _screenHomeLocalPos = default;
        _screenMoved = false;

        _complexPanelKey = IntPtr.Zero;
        _complexPanelRef = null;
        _corpseTab = null;
        _corpsePrewarmPending = false;
        _corpsePrewarmNextFrame = 0;
    }

    /// <summary>Updates whether the ItemsPanel is currently showing its Gear tab.</summary>
    internal static void NoteItemsPanelState(ItemsPanel? panel)
    {
        try
        {
            if (panel == null) return;
            _gearTabActive = panel._currentTab == ItemsPanel.EItemsTab.Gear;
        }
        catch (Exception ex)
        {
            NoteError("note-items-panel", ex);
        }
    }

    internal static bool IsRaidClosing => _raidClosing;

    internal static void BeginRaidClose()
    {
        _raidClosing = true;
    }

    internal static void EndRaidClose()
    {
        _raidClosing = false;
    }

    internal static void OnWorldStarted()
    {
        ResetPlayerState();
        if (!_enabled || !_prewarmEnabled) return;
        _prewarmScheduled = true;
        _prewarmDelay = PrewarmDelayFrames;
        _prewarmCursor = 0;
        _prewarmSearchFrames = 0;
        _prewarmCreated = 0;
        PrewarmPanels.Clear();
        PrewarmQueues.Clear();
    }

    internal static void Tick()
    {
        if (!_enabled) return;
        TickCorpsePrewarm();
        if (!_prewarmEnabled || !_prewarmScheduled) return;
        if (_prewarmDelay > 0)
        {
            _prewarmDelay--;
            return;
        }

        try
        {
            if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;

            if (PrewarmPanels.Count == 0)
            {
                bool searchNow = (_prewarmSearchFrames % 30) == 0;
                _prewarmSearchFrames++;
                if (searchNow && FindPanels()) { /* found */ }
                else if (_prewarmSearchFrames >= PrewarmSearchLimitFrames)
                {
                    _prewarmScheduled = false;
                    LogOnce("prewarm-not-found", "ContainersPanel not found before first open; first open will build it normally, later opens use the pool");
                    return;
                }
                else return;
            }

            PrewarmOneSlot();
        }
        catch (Exception ex)
        {
            _prewarmScheduled = false;
            LogOnce("prewarm-tick", $"prewarm tick failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void TickCorpsePrewarm()
    {
        if (!_corpsePrewarmPending) return;
        int frame = Time.frameCount;
        if (frame < _corpsePrewarmNextFrame) return;
        _corpsePrewarmNextFrame = frame + 30;
        try
        {
            if (_complexPanelKey != IntPtr.Zero) { _corpsePrewarmPending = false; return; }
            var ip = _itemsPanelRef;
            if (ip == null || ip.Pointer == IntPtr.Zero || ip.m_CachedPtr == IntPtr.Zero) return;
            var screen = _screenRef;
            if (screen == null || !IsScreenAlive(screen)) return;
            // Only build the clone while the inventory is hidden, so it never lands inside an open frame.
            if (!_screenMoved && !_screenKept) return;
            var p = ip._complexStashPanel;
            if (p == null || p.Pointer == IntPtr.Zero) return;
            var src = p._equipmentPanelSource;
            if (src == null || p._lootPanel == null || p._containersPanel == null || p._complexPanel == null)
            {
                _corpsePrewarmPending = false;
                return;
            }
            if (p._equipmentPanel != null)
            {
                _corpsePrewarmPending = false;
                return;
            }
            var clone = UnityEngine.Object.Instantiate(src, p._lootPanel, false);
            if (clone == null) return;
            try { if (clone.gameObject.activeSelf) clone.gameObject.SetActive(false); } catch { }
            p._equipmentPanel = clone;
            _complexPanelKey = p.Pointer;
            _complexPanelRef = p;
            _corpseTab = clone;
            _corpsePrewarmPending = false;

            // Warm the one-time costs that the corpse fast-show path would otherwise pay on the first corpse open
            // (TMP set_text init on the panel's texts, GetOwner/ContainerName interface dispatch,
            // LocalizedValue("LOOT"), CompositeDisposable.AddDisposable).
            try
            {
                var eq = _playerEquipmentRef;
                if (eq != null)
                {
                    var owner = ContainerExtensions.GetOwner(eq.Parent);
                    if (owner != null) { var unused = owner.ContainerName; }
                }
            }
            catch (Exception ex) { NoteError("corpse-warm-owner", ex); }
            try
            {
                var gridText = p._complexGridName;
                if (gridText != null) gridText.text = LocalizationManager.Instance.LocalizedValue("LOOT");
            }
            catch (Exception ex) { NoteError("corpse-warm-gridtext", ex); }
            try
            {
                var nameText = p._containerName;
                if (nameText != null)
                {
                    string orig = nameText.text ?? string.Empty;
                    nameText.text = orig.Length == 0 ? " " : orig + " ";
                    nameText.text = orig;
                }
            }
            catch (Exception ex) { NoteError("corpse-warm-nametext", ex); }
            try { p.UI?.AddDisposable(new Action(() => { })); }
            catch (Exception ex) { NoteError("corpse-warm-adddisp", ex); }
            LogInfo("prewarm: corpse EquipmentTab clone built ahead of first corpse open");
        }
        catch (Exception ex)
        {
            NoteError("corpse-prewarm", ex);
            _corpsePrewarmPending = false;
        }
    }

    internal static void NoteError(string context, Exception ex)
    {
        LogOnce("err-" + context, $"{context} failed: {ex.GetType().Name}: {ex.Message}");
    }

    /// <summary>Called for every InventoryScreen.Show(controller). Captures the player's inventory identity for raid opens.</summary>
    internal static void NoteRaidController(InventoryScreen.InventoryScreenController? controller)
    {
        try
        {
            if (controller == null) return;
            bool inRaid;
            try { inRaid = controller.InRaid; } catch { return; }
            if (!inRaid)
            {
                // Lobby/trader/hideout inventory screen: stop tracking raid-only UI instances.
                if (_playerPanelKey != IntPtr.Zero || _playerEquipmentTabKey != IntPtr.Zero || _playerEquipmentKey != IntPtr.Zero || _screenKey != IntPtr.Zero)
                    ResetPlayerState();
                return;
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
            NoteError("note-controller", ex);
        }
    }

    /// <summary>Called for every InventoryScreen.Show(controller). Tracks the player's raid screen instance.</summary>
    internal static void NoteRaidScreen(InventoryScreen? screen, InventoryScreen.InventoryScreenController? controller)
    {
        try
        {
            if (screen == null || screen.Pointer == IntPtr.Zero || controller == null) return;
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
                if (_screenKept) FlushKeptScreen(_screenRef, "retrack");
                RestoreMovedScreenIfNeeded();
                _screenKey = screen.Pointer;
                _screenKept = false;
                _keepThisClose = false;
                _lootShown = false;
                _lastPlainItemsFrame = int.MinValue;
                _screenCanvasGroup = null;
                _screenMoved = false;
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
            NoteError("note-screen", ex);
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
            if (cg != null && cg.Pointer != IntPtr.Zero) return cg;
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
        if (!_enabled || controller == null || _screenKept || _screenKey == IntPtr.Zero) return;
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
            NoteError("decide-keep", ex);
        }
    }

    /// <summary>True when the tracked ItemsPanel.Close call belongs to a kept-alive screen close.</summary>
    internal static bool TrySkipTrackedItemsPanelClose(UIElement? element)
    {
        if (!_enabled || !_keepThisClose || element == null || element.Pointer == IntPtr.Zero) return false;
        if (_itemsPanelKey == IntPtr.Zero || element.Pointer != _itemsPanelKey) return false;
        LogOnce("keep-screen-items-close", "keep-alive: raid ItemsPanel.Close skipped (screen closing, kept alive)");
        return true;
    }

    /// <summary>
    /// InventoryScreen.Close prefix hook. When the close was marked keepable (<see cref="_keepThisClose"/>),
    /// hides the screen without tearing it down and skips the original Close.
    /// </summary>
    internal static bool TryKeepScreenOnClose(InventoryScreen? screen)
    {
        bool keep = _keepThisClose;
        _keepThisClose = false;
        if (!_enabled || !keep || screen == null || screen.Pointer == IntPtr.Zero) return false;
        if (screen.Pointer != _screenKey || !IsScreenAlive(screen)) return false;
        try
        {
            // Side effects normally performed by InventoryScreen.Close.
            try { CameraManager.Instance?.Blur(false, 0.5f); } catch (Exception ex) { NoteError("keep-close-blur", ex); }
            try { screen._inventoryController?.StopProcesses(); } catch (Exception ex) { NoteError("keep-close-stop", ex); }
            try
            {
                if (screen._inventoryController is EFT.Player.PlayerInventoryController pic) pic.SetNextProcessLocked(true);
            }
            catch (Exception ex) { NoteError("keep-close-lock", ex); }

            // Ensure a still-running fade-in cannot leave the kept screen translucent.
            try
            {
                var cg = GetScreenCanvasGroup(screen);
                if (cg != null && cg.Pointer != IntPtr.Zero && cg.alpha < 0.999f) cg.alpha = 1f;
            }
            catch { }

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
            catch (Exception ex) { NoteError("keep-close-coroutine", ex); }

            // Hide by moving the screen root off-canvas: no CanvasGroup writes, no SetActive, no
            // Selectable notifications, and the canvas keeps its built geometry.
            try
            {
                var tr = screen.transform;
                _screenHomeLocalPos = tr.localPosition;
                tr.localPosition = _screenHomeLocalPos + new Vector3(100000f, 0f, 0f);
                _screenMoved = true;
            }
            catch (Exception ex) { NoteError("keep-close-move", ex); }

            _screenKept = true;
            LogOnce("keep-screen-close", "keep-alive: raid InventoryScreen.Close skipped (screen hidden, kept alive)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError("keep-screen-close", ex);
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
        if (!_enabled || screen == null || screen.Pointer == IntPtr.Zero) return false;
        try
        {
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
                catch (Exception ex) { NoteError("fast-show-move", ex); }

                try
                {
                    var cg = GetScreenCanvasGroup(screen);
                    if (cg != null && cg.Pointer != IntPtr.Zero && cg.alpha < 0.999f) cg.alpha = 1f;
                }
                catch { }

                try { CameraManager.Instance?.Blur(true, 0.5f); } catch (Exception ex) { NoteError("fast-show-blur", ex); }
                try
                {
                    if (screen._playBackpackSounds) Comfort.Common.Singleton<GUISounds>.Instance?.PlayUISound(EUISoundType.BackpackOpen);
                }
                catch (Exception ex) { NoteError("fast-show-sound", ex); }
                LogOnce("keep-screen-show", "keep-alive: raid InventoryScreen.Show(full) skipped (screen re-activated)");
                return true;
            }

            FlushKeptScreen(screen, lootItem != null ? "loot-open" : "not-eligible");
            return false;
        }
        catch (Exception ex)
        {
            NoteError("fast-show", ex);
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
            catch (Exception ex) { NoteError("flush-coroutine", ex); }

            // Close the item panel for real (disposes its subscriptions, deactivates it).
            var ip = _itemsPanelRef;
            if (IsPanelAlive(ip))
            {
                try { ip!.Close(); } catch (Exception ex) { NoteError("flush-items-close", ex); }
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
                try { screen.UI.Dispose(); } catch (Exception ex) { NoteError("flush-screen-ui", ex); }
                if (restoreAndDeactivate)
                {
                    try { screen.gameObject.SetActive(false); } catch (Exception ex) { NoteError("flush-hide", ex); }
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
                catch (Exception ex) { NoteError("flush-fields", ex); }
            }
        }
        catch (Exception ex)
        {
            NoteError("flush", ex);
        }
        finally
        {
            _raidClosing = prevClosing;
        }
    }

    internal static bool TrySuppressTrackedScreenHide(IntPtr pointer)
    {
        if (!_enabled || !_screenKept || pointer == IntPtr.Zero || pointer != _screenKey) return false;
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
        if (!_enabled || uiScreen is not InventoryScreen screen) return false;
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
            NoteError("keep-screen-hide", ex);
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
        if (!_enabled || uiScreen is not InventoryScreen screen) return false;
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
            NoteError("keep-screen-show", ex);
            return false;
        }
    }

    /// <summary>Called from ItemsPanel.Show prefix to track plain vs loot state on the raid screen.</summary>
    internal static void NoteItemsPanelShow(ItemsPanel? panel, CompoundItem? lootItem, bool inRaid)
    {
        try
        {
            if (!inRaid) return;
            if (lootItem != null) _lootShown = true;
            else _lootShown = false;
            _lastPlainItemsFrame = Time.frameCount;
        }
        catch (Exception ex)
        {
            NoteError("note-items-show", ex);
        }
    }

    /// <summary>
    /// ContainersPanel.Show prefix hook. Returns true when the original Show was skipped for the
    /// player's in-raid panel (views already built and kept alive).
    /// </summary>
    internal static bool TrySkipPlayerContainersShow(ContainersPanel? panel, ItemContext? parentContext, InventoryEquipment? equipment, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            IntPtr panelKey = panel.Pointer;
            if (_playerPanelKey == IntPtr.Zero && _playerEquipmentKey != IntPtr.Zero && equipment != null && equipment.Pointer == _playerEquipmentKey)
            {
                _playerPanelKey = panelKey;
                LogNote("keep-alive", $"tracking player ContainersPanel panel=0x{panelKey.ToInt64() & 0xFFFFFF:X} built={IsOpenContainersPanel(panel)}");
            }
            if (panelKey != _playerPanelKey) return false;

            if (!IsOpenContainersPanel(panel))
            {
                // Views were closed by someone else; return them to the pool and let the normal Show rebuild.
                DetachBeforeClose(panel, "player-pre-rebuild");
                return false;
            }

            ApplyContainersRefs(panel, parentContext, inventoryController, skills, insurance);
            if (!panel.gameObject.activeSelf) panel.gameObject.SetActive(true);
            if (_prewarmEnabled && _complexPanelKey == IntPtr.Zero && !_corpsePrewarmPending)
            {
                // Schedule the corpse-tab prewarm for an idle frame after this inventory closes.
                _corpsePrewarmPending = true;
                _corpsePrewarmNextFrame = Time.frameCount + 20;
            }
            LogOnce("keep-containers-show", "keep-alive: player ContainersPanel.Show skipped (panel re-activated)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError("keep-containers-show", ex);
            return false;
        }
    }

    /// <summary>ContainersPanel.Close prefix hook. Returns true when the original Close was skipped.</summary>
    internal static bool TryKeepPlayerContainersOnClose(ContainersPanel? panel)
    {
        if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero) return false;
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
            NoteError("keep-containers-close", ex);
            return false;
        }
    }

    /// <summary>Returns pooled views of a non-player (loot/corpse) ContainersPanel that is about to close.</summary>
    internal static void ReclaimNonPlayerContainers(ContainersPanel? panel, string reason)
    {
        if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero) return;
        if (_playerPanelKey != IntPtr.Zero && panel.Pointer == _playerPanelKey) return;
        try
        {
            var dict = panel._slotViews;
            bool hasAny = (dict != null && dict.Count > 0) || panel._dogtagSlotView != null;
            if (hasAny) DetachBeforeClose(panel, reason);
        }
        catch (Exception ex)
        {
            NoteError("reclaim-" + reason, ex);
        }
    }

    // ---- Corpse ComplexStashPanel EquipmentTab clone keep-alive (raid only) ----

    private static bool IsTrackedRaidScreenAlive()
    {
        return _screenKey != IntPtr.Zero && _screenRef != null && IsScreenAlive(_screenRef);
    }

    private static bool IsAliveTab(EquipmentTab? tab)
    {
        return tab != null && tab.Pointer != IntPtr.Zero && tab.m_CachedPtr != IntPtr.Zero;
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
        if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (!IsTrackedRaidScreenAlive()) { LogOnce("corpse-miss-screen", "corpse: reuse miss (raid screen not alive)"); return false; }
            if (_complexPanelKey != panel.Pointer) { LogOnce("corpse-miss-key", $"corpse: reuse miss (panel key changed 0x{_complexPanelKey.ToInt64() & 0xFFFFFF:X} -> 0x{panel.Pointer.ToInt64() & 0xFFFFFF:X})"); return false; }
            var tab = _corpseTab;
            if (!IsAliveTab(tab)) { LogOnce("corpse-miss-tab", "corpse: reuse miss (kept tab not alive)"); return false; }
            var fieldTab = panel._equipmentPanel;
            if (IsAliveTab(fieldTab) && !ReferenceEquals(fieldTab, tab)) { LogOnce("corpse-miss-field", "corpse: reuse miss (panel._equipmentPanel points to another tab)"); return false; }
            if (panel._containersPanel == null || panel._complexPanel == null || panel._containerName == null
                || panel._containerNamePanel == null || panel._complexGridName == null || panel.UI == null)
            {
                LogOnce("corpse-miss-fields", "corpse: reuse miss (null panel field)");
                return false;
            }
            if (inventoryController == null || equipmentContext == null || equipment == null || itemUiContext == null) { LogOnce("corpse-miss-args", "corpse: reuse miss (null argument)"); return false; }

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
            panel._containerNamePanel.SetActive(!ReferenceEquals(owner, inventoryController));
            panel._complexPanel.SetActive(true);
            panel._containersPanel.Show(panel._equipmentContext, panel._equipment, inventoryController, skills!, insurance!, true);
            tab!.transform.SetAsFirstSibling();
            tab.Show(panel._equipmentContext, panel._equipment, inventoryController, skills!, insurance!, true);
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
            NoteError("fast-complex-show", ex);
            return false;
        }
    }

    internal static void OnComplexStashShowFinished(ComplexStashPanel? panel)
    {
        try
        {
            if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero) return;
            if (!IsTrackedRaidScreenAlive()) return;
            var tab = panel._equipmentPanel;
            if (!IsAliveTab(tab)) return;
            if (tab == panel._equipmentPanelSource) return;
            if (_playerEquipmentTabKey != IntPtr.Zero && tab!.Pointer == _playerEquipmentTabKey) return;
            _complexPanelKey = panel.Pointer;
            _complexPanelRef = panel;
            _corpseTab = tab;
            _corpsePrewarmPending = false;
        }
        catch (Exception ex)
        {
            NoteError("complex-show-post", ex);
        }
    }

    /// <summary>
    /// ComplexStashPanel.Close prefix hook. Performs the vanilla teardown except DestroyImmediate of the
    /// EquipmentTab clone and the _equipmentPanel reset, so the clone can be reused on the next corpse.
    /// Returns true when the close was handled (original Close must be skipped).
    /// </summary>
    internal static bool TryKeepComplexStashOnClose(ComplexStashPanel? panel)
    {
        if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (_complexPanelKey != panel.Pointer) return false;
            var tab = _corpseTab;
            if (!IsAliveTab(tab) || panel._equipmentPanel != tab || !IsTrackedRaidScreenAlive())
            {
                _complexPanelKey = IntPtr.Zero;
                _complexPanelRef = null;
                _corpseTab = null;
                _corpsePrewarmPending = false;
                return false;
            }

            try { if (panel._complexPanel != null && panel._complexPanel.activeSelf) panel._complexPanel.SetActive(false); }
            catch (Exception ex) { NoteError("corpse-close-complex", ex); }
            try { tab!.Hide(); }
            catch (Exception ex) { NoteError("corpse-close-tabhide", ex); }
            try { panel._containersPanel?.Close(); }
            catch (Exception ex) { NoteError("corpse-close-containers", ex); }
            try { panel.UI.Dispose(); }
            catch (Exception ex) { NoteError("corpse-close-ui", ex); }
            try { panel.gameObject.SetActive(false); }
            catch (Exception ex) { NoteError("corpse-close-root", ex); }
            LogOnce("corpse-tab-keep-close", "corpse: ComplexStashPanel.Close replaced (EquipmentTab clone kept alive)");
            return true; // handled: skip vanilla Close (which would DestroyImmediate the clone and null the field)
        }
        catch (Exception ex)
        {
            NoteError("keep-complex-close", ex);
            return false;
        }
    }

    // ---- Player EquipmentTab keep-alive (raid only) ----

    /// <summary>EquipmentTab.Show prefix hook. Returns true when the original Show was skipped.</summary>
    internal static bool TrySkipPlayerEquipmentShow(EquipmentTab? tab, ItemContext? equipmentContext, InventoryEquipment? equipment, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        _tabShowSkipped = false;
        if (!_enabled || tab == null || tab.Pointer == IntPtr.Zero) return false;
        try
        {
            IntPtr tabKey = tab.Pointer;
            if (_playerEquipmentTabKey == IntPtr.Zero && _playerEquipmentKey != IntPtr.Zero && equipment != null && equipment.Pointer == _playerEquipmentKey)
            {
                _playerEquipmentTabKey = tabKey;
                _playerEquipmentTabRef = tab;
                LogNote("keep-alive", $"tracking player EquipmentTab tab=0x{tabKey.ToInt64() & 0xFFFFFF:X} built={IsOpenEquipmentTab(tab)}");
            }
            if (tabKey != _playerEquipmentTabKey) return false;
            if (!_playerEquipmentTabAlive || !IsOpenEquipmentTab(tab))
            {
                if (_playerEquipmentTabAlive || IsOpenEquipmentTab(tab))
                    LogOnce("keep-equipment-miss", $"keep-alive miss: EquipmentTab.Show ran normally (alive={_playerEquipmentTabAlive})");
                _playerEquipmentTabAlive = false;
                if (_equipTabMoved)
                {
                    try { tab.transform.localPosition = _equipTabHomeLocalPos; } catch { }
                    _equipTabMoved = false;
                }
                return false; // let the normal Show rebuild it
            }

            if (equipment != null) tab._equipment = equipment;
            if (inventoryController != null) tab._inventoryController = inventoryController;
            ApplyEquipmentRefs(tab, equipmentContext, inventoryController, skills, insurance);
            if (_equipTabMoved)
            {
                try { tab.transform.localPosition = _equipTabHomeLocalPos; } catch { }
                _equipTabMoved = false;
            }
            if (!tab.gameObject.activeSelf) tab.gameObject.SetActive(true);
            _tabShowSkipped = true;
            LogOnce("keep-equipment-show", "keep-alive: player EquipmentTab.Show skipped (tab re-activated)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError("keep-equipment-show", ex);
            return false;
        }
    }

    internal static void OnEquipmentShowFinished(EquipmentTab? tab)
    {
        try
        {
            if (_tabShowSkipped)
            {
                _tabShowSkipped = false;
                return;
            }
            if (tab != null && tab.Pointer != IntPtr.Zero && tab.Pointer == _playerEquipmentTabKey)
            {
                _playerEquipmentTabAlive = IsOpenEquipmentTab(tab);
            }
        }
        catch (Exception ex)
        {
            NoteError("equipment-show-postfix", ex);
        }
    }

    private static void RestoreMovedEquipmentTabIfNeeded()
    {
        if (!_equipTabMoved) return;
        var tab = _playerEquipmentTabRef;
        try
        {
            if (tab != null && tab.Pointer != IntPtr.Zero && tab.m_CachedPtr != IntPtr.Zero)
                tab.transform.localPosition = _equipTabHomeLocalPos;
        }
        catch { }
        _equipTabMoved = false;
    }

    private static bool HidePlayerEquipmentTabOffCanvas(EquipmentTab tab)
    {
        if (_equipTabMoved) return true;
        try
        {
            if (!tab.gameObject.activeSelf) return false;
            var tr = tab.transform;
            _equipTabHomeLocalPos = tr.localPosition;
            tr.localPosition = _equipTabHomeLocalPos + new Vector3(100000f, 0f, 0f);
            _equipTabMoved = true;
            LogOnce("keep-equipment-offcanvas", "keep-alive: player EquipmentTab hidden off-canvas across tab switch");
            return true;
        }
        catch (Exception ex)
        {
            NoteError("equipment-offcanvas", ex);
            return false;
        }
    }

    /// <summary>EquipmentTab.Hide prefix hook. Keeps the player's tab alive across inventory closes and tab switches.</summary>
    internal static bool TrySkipPlayerEquipmentHide(EquipmentTab? tab)
    {
        if (!_enabled || tab == null || tab.Pointer == IntPtr.Zero) return false;
        try
        {
            if (tab.Pointer != _playerEquipmentTabKey) return false;
            if (!_playerEquipmentTabAlive || !IsOpenEquipmentTab(tab))
            {
                _playerEquipmentTabAlive = false;
                RestoreMovedEquipmentTabIfNeeded();
                return false;
            }
            if (IsRaidClosing || _gearTabActive)
            {
                LogOnce("keep-equipment-hide", "keep-alive: player EquipmentTab.Hide skipped (inventory close / gear tab still active)");
                return true;
            }
            // Tab switch away from Gear: keep the tab alive, hide it off-canvas instead of closing it.
            if (HidePlayerEquipmentTabOffCanvas(tab)) return true;
            _playerEquipmentTabAlive = false;
            return false;
        }
        catch (Exception ex)
        {
            NoteError("keep-equipment-hide", ex);
            return false;
        }
    }

    /// <summary>UIElement.Close prefix hook. Keeps the player's EquipmentTab alive across inventory closes and tab switches.</summary>
    internal static bool TrySkipPlayerEquipmentClose(UIElement? element)
    {
        if (!_enabled || element == null || _playerEquipmentTabKey == IntPtr.Zero) return false;
        try
        {
            if (element.Pointer != _playerEquipmentTabKey) return false;
            if (element is not EquipmentTab tab) return false;
            if (!_playerEquipmentTabAlive || !IsOpenEquipmentTab(tab))
            {
                _playerEquipmentTabAlive = false;
                RestoreMovedEquipmentTabIfNeeded();
                return false;
            }
            if (IsRaidClosing || _gearTabActive)
            {
                LogOnce("keep-equipment-close", "keep-alive: player EquipmentTab.Close skipped (inventory close / gear tab still active)");
                return true;
            }
            // Tab switch away from Gear: keep the tab alive, hide it off-canvas instead of closing it.
            if (HidePlayerEquipmentTabOffCanvas(tab)) return true;
            _playerEquipmentTabAlive = false;
            return false;
        }
        catch (Exception ex)
        {
            NoteError("keep-equipment-close", ex);
            return false;
        }
    }

    private static bool IsOpenEquipmentTab(EquipmentTab tab)
    {
        if (tab == null || tab.Pointer == IntPtr.Zero) return false;
        var dict = tab._slotViews;
        if (dict == null || dict.Count == 0) return false;
        // SlotView.Show sets _isOpen = true; SlotView.Close sets it to false.
        int open = 0;
        foreach (var pair in dict)
        {
            var view = pair.Value;
            if (IsAlive(view) && view._isOpen) open++;
        }
        return open > 0;
    }

    private static void ApplyEquipmentRefs(EquipmentTab tab, ItemContext? equipmentContext, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        var dict = tab._slotViews;
        if (dict == null) return;
        foreach (var pair in dict) ApplySlotRefs(pair.Value, equipmentContext, inventoryController, skills, insurance);
    }

    private static bool IsOpenContainersPanel(ContainersPanel panel)
    {
        if (panel == null || panel.Pointer == IntPtr.Zero) return false;
        var dict = panel._slotViews;
        if (dict == null || dict.Count == 0) return false;
        int open = 0;
        foreach (var pair in dict)
        {
            var view = pair.Value;
            if (IsAlive(view) && view._isOpen) open++;
        }
        return open > 0;
    }

    private static void ApplyContainersRefs(ContainersPanel panel, ItemContext? parentContext, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        var dict = panel._slotViews;
        if (dict != null)
        {
            foreach (var pair in dict) ApplySlotRefs(pair.Value, parentContext, inventoryController, skills, insurance);
        }
        if (panel._dogtagSlotView != null) ApplySlotRefs(panel._dogtagSlotView, parentContext, inventoryController, skills, insurance);
    }

    private static void ApplySlotRefs(SlotView? view, ItemContext? parentContext, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        if (!IsAlive(view)) return;
        try
        {
            if (parentContext != null) view!.ParentItemContext = parentContext;
            if (inventoryController != null) view!.ItemController = inventoryController;
            view!.ItemUiContext = ItemUiContext.Instance;
            if (skills != null) view.Skills = skills;
            if (insurance != null) view.InsuranceCompany = insurance;
        }
        catch (Exception ex)
        {
            LogOnce("apply-refs", $"refresh slot refs failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void DetachBeforeClose(ContainersPanel? panel, string reason)
    {
        if (!_enabled || panel == null) return;

        try
        {
            if (panel.Pointer == IntPtr.Zero) return;
            IntPtr panelKey = panel.Pointer;
            if (panelKey == _playerPanelKey) return; // player's raid panel is kept alive

            var dict = panel._slotViews;
            if (dict != null && dict.Count > 0)
            {
                var keys = new List<EquipmentSlot>(dict.Count);
                foreach (var pair in dict) keys.Add(pair.Key);

                foreach (var key in keys)
                {
                    var view = dict[key];
                    if (IsAlive(view)) MarkFree(view, panelKey, key);
                }
                dict.Clear();
            }

            var dogtag = panel._dogtagSlotView;
            if (dogtag != null)
            {
                if (IsAlive(dogtag)) MarkFree(dogtag, panelKey, EquipmentSlot.Dogtag);
                panel._dogtagSlotView = null;
            }
        }
        catch (Exception ex)
        {
            LogOnce("detach-" + reason, $"detach({reason}) failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static bool TryReuse(ContainersPanel? panel, EquipmentSlot slotName, out SlotView view)
    {
        view = null!;
        if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero || _forceNewInstantiate > 0) return false;

        try
        {
            IntPtr panelKey = panel.Pointer;
            int slot = (int)slotName;
            PooledEntry? best = null;
            List<IntPtr>? deadKeys = null;

            foreach (var pair in Pool)
            {
                var entry = pair.Value;
                if (!IsAlive(entry.View))
                {
                    (deadKeys ??= new List<IntPtr>()).Add(pair.Key);
                    continue;
                }
                if (!entry.Free || entry.Slot != slot) continue;
                if (entry.LastPanel == panelKey)
                {
                    best = entry;
                    break;
                }
                if (best == null) best = entry;
            }
            if (deadKeys != null)
            {
                for (int i = 0; i < deadKeys.Count; i++) Pool.Remove(deadKeys[i]);
            }
            if (best == null) return false;

            var cached = best.View;
            best.Free = false;
            best.LastPanel = panelKey;

            // Show expects a freshly closed view; make sure it is closed before re-showing.
            CloseQuietly(cached);

            if (slotName == EquipmentSlot.Pockets && best.HasPocketsBaseSpacing)
            {
                // ContainersPanel.Show adds +10 spacing every time it runs. Reused views need the
                // original value restored before Show applies its adjustment again.
                var layout = cached.gameObject.GetComponent<HorizontalLayoutGroup>();
                if (layout != null) layout.spacing = best.PocketsBaseSpacing;
            }

            view = cached;
            return true;
        }
        catch (Exception ex)
        {
            LogOnce("reuse", $"reuse failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static void StoreNew(ContainersPanel? panel, EquipmentSlot slotName, SlotView? view)
    {
        if (!_enabled || panel == null || panel.Pointer == IntPtr.Zero || view == null || !IsAlive(view)) return;

        try
        {
            IntPtr key = view.Pointer;
            if (!Pool.TryGetValue(key, out var entry))
            {
                entry = new PooledEntry { View = view };
                Pool[key] = entry;
            }
            entry.Slot = (int)slotName;
            entry.LastPanel = panel.Pointer;
            entry.Free = false;
            if (slotName == EquipmentSlot.Pockets && !entry.HasPocketsBaseSpacing)
            {
                var layout = view.gameObject.GetComponent<HorizontalLayoutGroup>();
                if (layout != null)
                {
                    entry.PocketsBaseSpacing = layout.spacing;
                    entry.HasPocketsBaseSpacing = true;
                }
            }
        }
        catch (Exception ex)
        {
            LogOnce("store", $"store failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void FixPocketsAfterShow(ContainersPanel? panel)
    {
        if (!_enabled || panel == null) return;
        try
        {
            var dict = panel._slotViews;
            if (dict == null || !dict.TryGetValue(EquipmentSlot.Pockets, out var view) || view == null) return;
            FixPocketsOrder(view);
        }
        catch (Exception ex)
        {
            NoteError("fix-pockets-after-show", ex);
        }
    }

    // EFT's SearchableItemView.Show parents the pockets grids view ("Default Grids Template(Clone)") as the
    // last child of the Pockets SlotView. On a fresh view the Dogtag Slot is added after it, but on a
    // reused view the previous Dogtag Slot survives while the grids view is recreated, so the grids view
    // ends up after the Dogtag Slot and the HorizontalLayoutGroup pushes the pocket cells 145 px right.
    private static void FixPocketsOrder(SlotView view)
    {
        if (view == null || view.Pointer == IntPtr.Zero) return;
        try
        {
            var root = view.transform;
            int count = root.childCount;
            Transform? grids = null;
            Transform? dogtag = null;
            for (int i = 0; i < count; i++)
            {
                var child = root.GetChild(i);
                if (child == null) continue;
                string name = child.name ?? "";
                if (grids == null && (child.gameObject.GetComponent<ContainedGridsView>() != null || name.StartsWith("Default Grids Template", StringComparison.Ordinal)))
                    grids = child;
                else if (dogtag == null && name == "Dogtag Slot")
                    dogtag = child;
            }
            if (grids == null || dogtag == null) return;
            int gi = grids.GetSiblingIndex();
            int di = dogtag.GetSiblingIndex();
            if (gi > di)
            {
                grids.SetSiblingIndex(di);
                LogOnce("pockets-order", $"pool: pockets order fixed (moved grids child {gi} -> {di}, before Dogtag Slot)");
            }
        }
        catch (Exception ex)
        {
            NoteError("fix-pockets-order", ex);
        }
    }

    private static bool MarkFree(SlotView view, IntPtr panelKey, EquipmentSlot slot)
    {
        IntPtr key = view.Pointer;
        if (key == IntPtr.Zero) return false;
        if (!Pool.TryGetValue(key, out var entry))
        {
            entry = new PooledEntry { View = view };
            Pool[key] = entry;
        }
        entry.Slot = (int)slot;
        entry.LastPanel = panelKey;
        entry.Free = true;
        return true;
    }

    private static bool HasFreeViewForPanel(IntPtr panelKey, EquipmentSlot slot)
    {
        int slotInt = (int)slot;
        foreach (var entry in Pool.Values)
        {
            if (entry.Free && entry.Slot == slotInt && entry.LastPanel == panelKey && IsAlive(entry.View)) return true;
        }
        return false;
    }

    private static bool FindPanels()
    {
        var found = Resources.FindObjectsOfTypeAll<ContainersPanel>();
        if (found == null) return false;

        int count = found.Length;
        for (int i = 0; i < count; i++)
        {
            var panel = found[i];
            if (panel == null || panel.Pointer == IntPtr.Zero) continue;
            try
            {
                if (panel.gameObject == null) continue;
                if (!panel.gameObject.scene.IsValid()) continue;
                var names = ContainersPanel._slotNames;
                if (names == null || names.Length == 0) continue;
                if (panel._defaultSlotTemplate == null || panel._slotViewsContainer == null) continue;
                if (!PrewarmPanels.Contains(panel)) PrewarmPanels.Add(panel);
            }
            catch { }
        }

        if (PrewarmPanels.Count > 0)
        {
            LogInfo($"prewarm: tracking {PrewarmPanels.Count} active ContainersPanel instance(s)");
            try
            {
                var names = ContainersPanel._slotNames;
                var vals = new List<string>(names.Length);
                for (int i = 0; i < names.Length; i++) vals.Add($"{(int)names[i]}:{names[i]}");
                LogInfo($"prewarm: slotNames=[{string.Join(",", vals)}]");
            }
            catch { }
            return true;
        }
        return false;
    }

    private static void PrewarmOneSlot()
    {
        for (int attempt = 0; attempt < PrewarmPanels.Count; attempt++)
        {
            if (PrewarmPanels.Count == 0) return;
            int index = _prewarmCursor % PrewarmPanels.Count;
            _prewarmCursor = (index + 1) % PrewarmPanels.Count;
            var panel = PrewarmPanels[index];

            if (panel == null || panel.Pointer == IntPtr.Zero || panel._slotViewsContainer == null || panel._defaultSlotTemplate == null)
            {
                PrewarmPanels.RemoveAt(index);
                if (_prewarmCursor > index) _prewarmCursor--;
                continue;
            }

            var openDict = panel._slotViews;
            if (openDict != null && openDict.Count > 0)
            {
                _prewarmScheduled = false;
                PrewarmPanels.Clear();
                LogInfo("prewarm: inventory opened before prewarm finished; leaving remaining slots to normal open");
                return;
            }

            if (!PrewarmQueues.TryGetValue(panel.Pointer, out var queue))
            {
                queue = new Queue<EquipmentSlot>();
                var names = ContainersPanel._slotNames;
                for (int i = 0; i < names.Length; i++) queue.Enqueue(names[i]);
                PrewarmQueues[panel.Pointer] = queue;
            }

            while (queue.Count > 0)
            {
                var next = queue.Dequeue();
                if (HasFreeViewForPanel(panel.Pointer, next)) continue;

                SlotView? view;
                _forceNewInstantiate++;
                try { view = panel.InstantiateSlotView(next); }
                finally { _forceNewInstantiate--; }
                if (view == null || !IsAlive(view)) continue;

                try
                {
                    view.gameObject.SetActive(false);
                    view.transform.SetParent(panel._slotViewsContainer, false);
                }
                catch { }
                MarkFree(view, panel.Pointer, next);
                _prewarmCreated++;
                return; // one Instantiate per frame
            }

            PrewarmQueues.Remove(panel.Pointer);
            PrewarmPanels.RemoveAt(index);
            if (_prewarmCursor > index) _prewarmCursor--;
            if (PrewarmPanels.Count == 0)
            {
                _prewarmScheduled = false;
                LogInfo($"prewarm: complete, {_prewarmCreated} ContainersPanel slot view(s) built across frames (pool={Pool.Count})");
                return;
            }
        }
    }

    private static bool IsAlive(SlotView? view)
    {
        return view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero;
    }

    private static void CloseQuietly(SlotView view)
    {
        try { view.Close(); }
        catch (Exception ex) { LogOnce("view-close", $"SlotView.Close failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    internal static void LogNote(string context, string message)
    {
        _log?.LogInfo($"[Tushonka-Stutter-Begone] {context}: {message}");
    }

    internal static void LogInfo(string message)
    {
        _log?.LogInfo($"[Tushonka-Stutter-Begone] {message}");
    }

    internal static void LogOnce(string key, string message)
    {
        if (Logged.Add(key)) _log?.LogWarning($"[Tushonka-Stutter-Begone] {message}");
    }
}
