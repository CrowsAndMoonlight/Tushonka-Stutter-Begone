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
        public bool NeedsClose;
        public bool HasPocketsBaseSpacing;
        public float PocketsBaseSpacing;
    }

    // Keyed by SlotView native pointer.
    private static readonly Dictionary<IntPtr, PooledEntry> Pool = new();
    private static readonly Dictionary<IntPtr, Queue<EquipmentSlot>> PrewarmQueues = new();
    // Deferred teardown: slot views detached from a non-player ContainersPanel are closed one at a
    // time on quiet idle frames instead of synchronously inside the next panel Show (TryReuse).
    private static readonly Queue<IntPtr> PendingClose = new();
    private static int _pendingCloseDelayFrames;
    private const int PendingCloseDelayFrames = 2;
    private const float DeferredCloseQuietMs = 8.8f;
    // Heavy searchable slot views (rig/backpack full of items) are torn down by killing their grid item
    // views in small time-budgeted chunks across idle frames instead of closing 30+ item views at once.
    private const double DeferredKillBudgetMs = 1.25;
    // Pooled ContainedGridsView instances (the per-container grid layouts created by
    // SearchableItemView.Show): keyed by layout template name ("L:<LayoutName>") or fallback prefab pointer.
    private static readonly Dictionary<string, List<ContainedGridsView>> GridPool = new();
    private static readonly Dictionary<IntPtr, string> GridKeys = new();
    private const int GridPoolMaxPerKey = 8;
    private const int GridPoolMaxTotal = 128;
    private static bool _gridPoolOk;
    // Pooled GridView instances cloned from GeneratedGridsView._gridViewTemplate (pockets, backpacks...):
    // vanilla instantiates a fresh GridView clone per grid on every GeneratedGridsView.Show (~0.3 ms each)
    // and a pooled grids view accumulates stale clones under itself; recycle and hand them back instead.
    private static readonly Dictionary<IntPtr, List<GridView>> GridViewPool = new();
    private static readonly Dictionary<IntPtr, IntPtr> GridViewTemplates = new();
    private const int GridViewPoolMaxPerTemplate = 16;
    private const int GridViewPoolMaxTotal = 64;
    private static bool _gridViewPoolOk;
    // Deferred grid item-view creation: a heavy corpse grid (backpack full of items) creates only its first
    // few item views in the open frame; the rest are created via GridView.CreateItemView (the same path EFT
    // uses for items added to an open grid) in small time-budgeted batches on the following quiet frames.
    private static readonly List<DeferredItemView> DeferredItemViews = new();
    private static bool _gridDeferOk;
    // Deferred plain equipment-slot icon views (corpse/player EquipmentTab, container slot icons): inside
    // any in-raid loot/container Show, SlotView.CreateItemView calls are queued and run on following quiet
    // frames (always-on smoothing for every open, regardless of item count).
    private static readonly List<DeferredSlotItemView> DeferredSlotIcons = new();
    private static bool _slotDeferOk;
    private static bool _deferSlotCreating;
    private const int DeferredSlotIconMaxQueue = 64;
    // Item views detached from pooled slot grids during an urgent held-corpse teardown: instead of killing
    // every one synchronously before the next corpse opens, they are parked (deactivated, detached from the
    // grid) and killed on following quiet frames via ItemView.Kill.
    private static readonly List<ItemView> ParkedKills = new();
    private static GameObject? _parkRoot;
    private static int _parkedRequestFrame;
    private static int _parkedOpenFrame;
    // > 0 while inside an in-raid container Show (corpse rebuild, container loot, player ContainersPanel,
    // in-raid EquipmentTab.Show): grid/slot item-view creation inside it may be deferred across frames.
    private static int _lootDeferScope;
    private static int _lootDeferScopeFrame;
    private static int _lootDeferImmediateLeft;
    private static bool _simpleShowDeferArmed;
    private static bool _containersShowDeferArmed;
    private static bool _equipmentShowDeferArmed;
    private static IntPtr _deferWindowGridKey;
    private static int _deferWindowFrame;
    private static int _deferImmediateLeft;
    // Total grid item views allowed in-frame per in-raid loot/container Show; the rest of the open's
    // item views (across all grids) are spread over the following quiet frames.
    private const int DeferredImmediateViewsPerOpen = 4;
    private const int DeferredItemViewMaxQueue = 160;
    private const double DefaultDeferredItemViewBudgetMs = 1.0;
    private static double _deferredItemViewBudgetMs = DefaultDeferredItemViewBudgetMs;
    private const float DeferredItemViewQuietMs = 12.0f;

    private struct DeferredItemView
    {
        public IntPtr GridKey;
        public GridView Grid;
        public Item Item;
        public ItemUiContext ItemUiContext;
        public IItemOwner ItemOwner;
    }

    private struct DeferredSlotItemView
    {
        public SlotView SlotView;
        public Item Item;
        public IItemOwner ItemOwner;
    }
    private static readonly HashSet<string> Logged = new();
    private static readonly List<ContainersPanel> PrewarmPanels = new();

    private static ManualLogSource? _log;
    private static bool _enabled;
    // Fail-closed gate: true only when every keep-alive prerequisite hook applied cleanly.
    private static bool _keepHooksOk = true;
    // Circuit breaker: failures are counted per feature id in every build (silently in release, no
    // strings). A feature that keeps failing disables its optimization until the next raid start; too
    // many failures in one raid suspend all keep-alive optimizations so EFT's vanilla paths run unimpeded.
    private const int ErrorTripThreshold = 3;
    private const int KeepSuspendErrorThreshold = 20;
    internal enum GuardFeature
    {
        DecideKeep, ItemsFakeClose, PrebuildWarningSkip, PrebuildWarningClose, TabSelection, TrySwitchTab,
        QuickInputClose, QuickShowSkip, QuickShowPost, QuickHideKeep, QuickAnimHide,
        KeepHealthParamsClose, KeepHealthParamsShow, HealthParamsShowPost,
        KeepHealthPanelClose, KeepHealthPanelShow, HealthPanelShowPost,
        KeepScreenClose, FastShow, KeepScreenHide, KeepScreenShow,
        ItemsOpenRequest, KeepContainersShow, KeepContainersClose, CorpseContainersKeep,
        SimpleShowSkip, SimpleShowPost, SimpleCloseKeep,
        ComplexShowEnter, FastComplexShow, ComplexShowPost, ComplexUnconfigureSkip, KeepComplexClose,
        KeepEquipmentShow, KeepEquipmentHide, KeepEquipmentClose,
        HudKeepHide, HudKeepShow,
    }
    private const int GuardFeatureCount = (int)GuardFeature.HudKeepShow + 1;
    private static readonly int[] FeatureErrorCounts = new int[GuardFeatureCount];
    private static readonly bool[] FeatureTripped = new bool[GuardFeatureCount];
    private static int _errorTotalSinceReset;
    private static bool _keepSuspended;
    private static bool _suspendResetPending;
    // Sticky from GameWorld.Dispose cleanup until the next GameWorld.OnGameStarted (or Initialize):
    // while true every TSB keep/intercept hook bails so EFT's vanilla teardown/close paths run, and
    // Tick does not prewarm/track anything outside a raid world.
    private static bool _worldEnding;
    private static bool _prewarmEnabled;
    private static bool _prewarmScheduled;
    private static int _prewarmDelay;
    private static int _prewarmCursor;
    private static int _prewarmSearchFrames;
    private static int _prewarmCreated;
    private static int _forceNewInstantiate;

    // Idle prewarm of ContainedGridsView pool entries for the player's own container layouts (after world
    // start, one per frame): the first inventory open then avoids cold Object.Instantiate (~7.7 ms).
    private static GameWorld? _worldRef;
    private static bool _gridPrewarmPending;
    private static int _gridPrewarmDelay;
    private static int _gridPrewarmCursor;
    private static int _gridPrewarmCreated;
    private static int _gridPrewarmRetries;
    private static List<Item>? _gridPrewarmItems;
    private static List<string>? _gridPrewarmKeys;
    // Idle prewarm of every raid rig/backpack layout template (VestTemplate.RigLayoutName /
    // BackpackTemplate.GridLayoutName from ItemFactory.ItemTemplates): a corpse/container open with a layout
    // never seen before otherwise pays a cold ContainedGridsView.CreateGrids (~2-10 ms ResourcesCache.Pop +
    // Object.Instantiate).
    private static bool _layoutPrewarmBuilt;
    private static List<string>? _layoutPrewarmNames;
    private static int _layoutPrewarmCursor;
    private static int _layoutPrewarmCreated;
    private static int _layoutPrewarmRetries;
#if TSB_PROFILING
    private static double _layoutPrewarmTotalMs;
    private static double _layoutPrewarmMaxMs;
#endif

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
    private static IntPtr _screenGoKey;
    private static bool _hiSkipClosePostfix;

    // ItemsPanel keep-active state: Close is replaced by UI.Dispose() only, and Show is presented a
    // "not active" root via a scoped GameObject.get_activeSelf override so its vanilla body runs
    // without deactivating/reactivating the hierarchy (no OnDisable/OnEnable churn, no canvas re-dirty).
    private static IntPtr _fakeInactiveItemsPanel;
    private static int _fakeInactiveFrame;
    private static bool _fakeActiveSelfHookOk;
    // While closed (non-ItemsPanel top-level tabs, loot/corpse close, flush) the kept-active ItemsPanel
    // root is moved off-canvas so it can never draw over/under the newly shown tab screen; the position
    // is restored before the next ItemsPanel.Show body runs.
    private static bool _itemsPanelMoved;
    private static Vector3 _itemsPanelHomeLocalPos;

    // Top-level Gear <-> Health tab switch: both tabs reuse the same ItemsPanel (only the left-side
    // ItemsTab changes and the loot item/context stay identical). Remember the switch so ItemsPanel.Close
    // and the loot panels' Close can leave an already-open corpse/container loot panel untouched, and so
    // the ItemsPanel.Show that follows can skip re-showing it.
    private static bool _tabSwitchKeepLoot;
    private static int _tabSwitchKeepLootFrame;
    private static bool _inItemsPanelCloseDispose;
    private static bool _inItemsPanelDispose;

    // ItemsPanel's Quick Use bar (InventoryScreenQuickAccessPanel): kept shown across ItemsPanel.Close/
    // Show cycles (tab switches, loot/plain opens & closes) so QuickAccessPanel.Hide (~0.55 ms) and
    // QuickAccessPanel.Show(4) (~1.0 ms) are skipped; RefreshSelection still runs after its Show call.
    private static bool _quickShown;
    private static bool _quickKept;
    private static int _quickKeptFrame;

    // Player Health panels keep-alive across tab switches (raid ItemsPanel, Health tab).
    private static IntPtr _healthParamsKey;
    private static HealthParametersPanel? _healthParamsRef;
    private static bool _healthParamsAlive;
    private static bool _healthParamsMoved;
    private static Vector3 _healthParamsHome;
    private static IntPtr _healthPanelKey;
    private static InventoryScreenHealthPanel? _healthPanelRef;
    private static bool _healthPanelAlive;
    private static bool _healthPanelMoved;
    private static Vector3 _healthPanelHome;
    // Set when the loot panel's Close was skipped for a Gear <-> Health tab switch: the very next
    // Show of that panel is the same tab switch's re-Show and must be skipped too (keeps the panel
    // shown and untouched, regardless of how many frames the async tab switch spans).
    private static bool _complexKeptForTabSwitch;
    private static int _complexKeptFrame;
    private static bool _simpleKeptForTabSwitch;
    private static int _simpleKeptFrame;

    // Raid corpse ComplexStashPanel EquipmentTab clone keep-alive (one clone reused across corpses).
    private static IntPtr _complexPanelKey;
    private static ComplexStashPanel? _complexPanelRef;
    private static EquipmentTab? _corpseTab;
    private static bool _corpsePrewarmPending;
    private static int _corpsePrewarmNextFrame;
    // Staged corpse prewarm (one small step per quiet frame): 0 instantiate clone, 1 warm owner lookup,
    // 2 warm grid text, 3 warm name text, 4 warm AddDisposable.
    private static ComplexStashPanel? _corpsePrewarmPanel;
    private static int _corpsePrewarmStep;
    private static int _corpsePrewarmStartFrame;
    // Defer every grid item view of the first in-raid player ContainersPanel.Show build (its worst frame is
    // the first player rig/backpack/pockets grid build; the cold first GridItemView (~5 ms) moves to a
    // following quiet frame).
    private static bool _deferAllGridViewsOnce;
    // One off-canvas warm frame of the raid InventoryScreen root during deployment (warms the cold
    // SetActive[InventoryScreen, True] ~4.2 ms paid on the first inventory open).
    private static int _screenWarmState; // 0 not started, 1 active off-canvas, 2 done
    private static int _screenWarmDoneFrame;
    private static InventoryScreen? _screenPrewarmRef;
    private static Vector3 _screenWarmHome;
    private static bool _screenWarmMoved;
    private static IntPtr _screenWarmGoKey;
    // Player ItemsPanel prebuild during deployment: once the slot/layout/corpse/screen prewarms finish
    // and the raid screen is active off-canvas, run the ItemsPanel's UpdateEquipment once there so the
    // heavy first-open player builds (EquipmentTab.Show, HealthParametersPanel.Show, ContainersPanel.Show)
    // happen during deploy. The existing keep-alive hooks then skip those Shows on the real first open.
    private static int _playerPrebuildState; // 0 not started, 2 in-flight, 3 done, 4 skipped/failed
    private static int _playerPrebuildRetries;
#if TSB_PROFILING
    private static long _playerPrebuildStartTicks;
    private static double _playerPrebuildFirstFrameMs;
#endif
    private static Il2CppSystem.Threading.Tasks.Task? _playerPrebuildTask;
    private static EmptyItemContext? _playerPrebuildContext;
    private static InsuranceCompany? _playerPrebuildInsurance;
    private static bool _prebuildActive;
    private static bool _playerPrebuildPanelsReady;
    private static bool _playerPrebuildInterrupted;
    private static IntPtr _prebuildEquipmentCtxKey;
    // MainQuestUnreadWarning is shown by InventoryScreen.ShowWithTab on every full screen Show and its
    // first Show costs ~8 ms (enumerating quests/notes/read data + handlers). Prebuild it during deploy
    // off-canvas and keep it alive/skip its Show on the raid screen.
    private static int _prebuildWarningState; // 0 not done, 1 built & kept alive, 2 skipped/failed
    private static int _prebuildWarningRetries;
    private static IntPtr _prebuiltQuestWarningKey;
    // First-open ItemsPanel.Show scope (Quick Use bar Hide keep-alive) and prebuilt Quick Use bar state.
    private static bool _inItemsPanelShow;
    private static int _inItemsPanelShowFrame;
    // Corpse ComplexStashPanel kept active off-canvas between corpses: _complexPanel is moved +100000 px
    // instead of SetActive(false), and its ContainersPanel.Close deactivation is skipped.
    private static bool _complexPanelMoved;
    private static Vector3 _complexPanelHomeLocalPos;
    private static bool _complexPanelShown;
    // The corpse clone EquipmentTab.Hide (~2-2.4 ms) is deferred to an idle frame after corpse close and
    // flushed synchronously if the next corpse opens before it ran.
    private static bool _corpseTabHidePending;
    private static int _corpseTabHideDelay;
    // Held corpse loot UI: on close the whole loot UI (clone tab, ContainersPanel, pooled slot views and
    // their grid/item views) stays built and shown off-canvas; only ComplexStashPanel.UI is disposed to
    // unregister the loot ItemContext. An unchanged reopen of the same corpse skips the entire rebuild
    // (see RestoreHeldCorpseForReuse); any other inventory/loot open tears the held UI down first.
    private static bool _corpseHeld;
    private static IntPtr _corpseHeldEquipmentKey;
    private static List<string>? _corpseHeldItemIds;
    private static int _urgentCloseUntilFrame;
    private const double DeferredKillBudgetUrgentMs = 5.5;
    private const double DeferredKillBudgetUrgentInlineMs = 2.0;

    // Container loot (SimpleStashPanel shown by the raid ItemsPanel) tracking, used to keep it open across
    // the Gear <-> Health top-level tab switch like the corpse loot panel.
    private static bool _simpleLootShown;
    private static IntPtr _simpleLootPanelKey;
    private static IntPtr _simpleLootItemKey;

    internal static void Initialize(ManualLogSource log, bool enabled, bool prewarmEnabled, double deferredBudgetMs = DefaultDeferredItemViewBudgetMs)
    {
        _log = log;
        _enabled = enabled;
        _worldEnding = false;
        _prewarmEnabled = prewarmEnabled;
        _deferredItemViewBudgetMs = double.IsFinite(deferredBudgetMs) ? Math.Clamp(deferredBudgetMs, 0.2, 5.0) : DefaultDeferredItemViewBudgetMs;
        _prewarmScheduled = false;
        _prewarmDelay = 0;
        _prewarmCursor = 0;
        _prewarmSearchFrames = 0;
        _prewarmCreated = 0;
        Pool.Clear();
        PrewarmQueues.Clear();
        PrewarmPanels.Clear();
        ResetErrorGuards();
        ResetPlayerStateInternal("initialize");
    }

    internal static void EnableKeepAlive(bool hooksOk)
    {
        _keepHooksOk = hooksOk;
        LogNote("hooks", $"keep-alive hook set -> {(hooksOk ? "ok" : "disabled (falling back to vanilla)")}");
    }

    private static bool KeepReady => _enabled && _keepHooksOk && !_keepSuspended && CompatGuard.KeepAliveAllowed;

    internal static bool KeepOptimizationsAllowed => KeepReady;

    internal static bool ErrorsTripped(GuardFeature feature) => FeatureTripped[(int)feature];

    private static void ResetErrorGuards()
    {
        Array.Clear(FeatureErrorCounts, 0, FeatureErrorCounts.Length);
        Array.Clear(FeatureTripped, 0, FeatureTripped.Length);
        _errorTotalSinceReset = 0;
        _keepSuspended = false;
        _suspendResetPending = false;
    }

    /// <summary>
    /// State-integrity sweep: if a persistent component TSB tracks was destroyed or replaced behind its
    /// back (another mod, an EFT teardown path), drop the stale keep/move flags now instead of holding
    /// them until the next world reset.
    /// </summary>
    private static void SweepDeadTrackedObjects()
    {
        try
        {
            if (_screenKept && !IsScreenAlive(_screenRef))
            {
                LogNote("keep-alive", "state sweep: kept raid screen is dead -> flush");
                FlushKeptScreen(_screenRef, "dead-sweep");
            }
            if (_screenMoved && !IsScreenAlive(_screenRef))
            {
                LogNote("keep-alive", "state sweep: moved raid screen is dead -> clear");
                _screenMoved = false;
                _screenHomeLocalPos = default;
            }
            if (_itemsPanelMoved && !IsPanelAlive(_itemsPanelRef))
            {
                LogNote("keep-alive", "state sweep: moved ItemsPanel is dead -> clear");
                _itemsPanelMoved = false;
                _itemsPanelHomeLocalPos = default;
            }
            if (_equipTabMoved && !IsAliveTab(_playerEquipmentTabRef))
            {
                LogNote("keep-alive", "state sweep: moved EquipmentTab is dead -> clear");
                _equipTabMoved = false;
                _equipTabHomeLocalPos = default;
            }
            if (_healthParamsMoved && !IsAliveComp(_healthParamsRef))
            {
                _healthParamsMoved = false;
                _healthParamsHome = default;
            }
            if (_healthPanelMoved && !IsAliveComp(_healthPanelRef))
            {
                _healthPanelMoved = false;
                _healthPanelHome = default;
            }
            if (_complexPanelMoved && !IsAliveComp(_complexPanelRef))
            {
                _complexPanelMoved = false;
                _complexPanelHomeLocalPos = default;
            }
            if (_screenWarmMoved && !IsScreenAlive(_screenPrewarmRef))
            {
                LogNote("keep-alive", "state sweep: prewarmed screen is dead -> clear");
                RestoreScreenWarmIfNeeded();
            }
            if ((_corpseHeld || _complexPanelKey != IntPtr.Zero) && !IsAliveComp(_complexPanelRef))
            {
                LogNote("corpse", "state sweep: tracked corpse panel is dead -> tear down corpse UI state");
                TearDownCorpseUiForReset("dead-sweep");
            }
            if (_playerEquipmentTabAlive && !IsAliveTab(_playerEquipmentTabRef))
            {
                LogNote("keep-alive", "state sweep: tracked player EquipmentTab is dead");
                _playerEquipmentTabAlive = false;
            }
        }
        catch (Exception ex) { LogError("state-sweep", ex); }
    }

    private static bool IsWorldAlive(GameWorld? world)
    {
        try
        {
            return world != null && world.Pointer != IntPtr.Zero && world.m_CachedPtr != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasTrackedRaidState()
    {
        return _screenKey != IntPtr.Zero || _itemsPanelKey != IntPtr.Zero || _playerPanelKey != IntPtr.Zero
            || _playerEquipmentTabKey != IntPtr.Zero || _playerEquipmentKey != IntPtr.Zero
            || _complexPanelKey != IntPtr.Zero || _corpseHeld || _corpsePrewarmPanel != null
            || _corpsePrewarmPending || _screenMoved || _screenKept || _itemsPanelMoved
            || _equipTabMoved || _healthParamsMoved || _healthPanelMoved || _complexPanelMoved
            || _screenWarmMoved || _screenWarmState != 0 || _playerPrebuildState != 0
            || _prewarmScheduled || _gridPrewarmPending || _corpsePrewarmPending || _worldRef != null;
    }

    /// <summary>
    /// Called from the GameWorld.Dispose prefix (raid world ending). TSB's keep-alive state is world-scoped:
    /// restore every root TSB moved off-canvas and return kept screens, panels and held/prewarmed corpse UI
    /// to EFT's vanilla closed state before the world and its persistent CommonUI screens are torn down or
    /// reused by the next raid / hideout / lobby.
    /// </summary>
    internal static void OnWorldEnding(GameWorld? world, string reason)
    {
        if (!_enabled || _worldEnding) return;
        var tracked = _worldRef;
        if (world != null && tracked != null)
        {
            bool same;
            try { same = tracked.Pointer == world.Pointer; } catch { same = false; }
            if (!same) return; // an old world being disposed after a new one already started
        }
        bool hadState = HasTrackedRaidState();
        _worldEnding = true;
        LogNote("world", $"world ending ({reason}): cleanup start (hadState={hadState}, screenKept={_screenKept}, screenMoved={_screenMoved}, itemsPanelMoved={_itemsPanelMoved}, equipTabMoved={_equipTabMoved}, corpseHeld={_corpseHeld}, complexKey=0x{_complexPanelKey.ToInt64():X}, prebuildState={_playerPrebuildState}, deferred={DeferredItemViews.Count}/{DeferredSlotIcons.Count}, parked={ParkedKills.Count}, pool={Pool.Count})");
        ResetPlayerStateInternal(reason);
        LogNote("world", $"world ending cleanup done ({reason})");
    }

    /// <summary>
    /// Called from HudKeepAliveRuntime when the persistent EftBattleUIScreen is driven by a non-raid controller
    /// (HideoutBattleUIScreenController in the hideout / shooting range). Restores/disarms the HUD keep-alive
    /// and, if any raid-scope state is still tracked (e.g. the player walked straight from a raid into the
    /// hideout and its shooting range without opening an inventory screen), runs the full raid-scope reset.
    /// </summary>
    internal static void OnNonRaidHudScreen(string reason)
    {
        if (!_enabled) return;
        try
        {
            if (HasTrackedRaidState())
            {
                LogNote("hud", $"non-raid battle HUD ({reason}): resetting leftover raid scope");
                ResetPlayerStateInternal(reason);
            }
            else
            {
                HudKeepAliveRuntime.OnRaidScopeReset(reason);
            }
        }
        catch (Exception ex) { LogError("non-raid-hud-" + reason, ex); }
    }

    /// <summary>
    /// Called by CompatGuard when a new unknown Harmony owner touches TSB's inventory UI code paths and
    /// feature groups are folded back to vanilla. Pending deferred views are created first so nothing is
    /// lost, then any live raid UI state is returned to the vanilla closed state (all off-canvas roots
    /// restored, kept UI vanilla-closed, HUD restored/deactivated, deferred queues cleared). The sticky
    /// CompatGuard fold mask keeps the affected features off for the rest of the session.
    /// </summary>
    internal static void OnCompatFallback(CompatGuard.Feature added)
    {
        try
        {
            bool deferralBlocked = (added & (CompatGuard.Feature.GridDeferral | CompatGuard.Feature.SlotDeferral)) != 0;
            bool willReset = _enabled && HasTrackedRaidState();
            // Never drop queued item/slot views: create them now before the gates or a raid-scope reset
            // clear the deferred queues (rare late-detection path only; normal detection happens in the menu).
            if ((deferralBlocked || willReset) && (DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0))
                FlushDeferredItemViews();
            if (!willReset) return;
            var trackedWorld = _worldRef;
            LogNote("world", "compat auto-fallback -> full raid-scope reset (falling back to vanilla paths)");
            ResetPlayerStateInternal("compat-fallback");
            // Still in the raid: keep the world reference so the liveness watchdog and any still-enabled
            // features stay raid-scope aware for the rest of this raid.
            if (IsWorldAlive(trackedWorld)) _worldRef = trackedWorld;
        }
        catch (Exception ex) { LogError("compat-fallback", ex); }
    }

    /// <summary>
    /// Full raid-UI cleanup + state reset for world transitions, non-raid (lobby/hideout) screen opens and
    /// Initialize. Every TSB keep hook bails while the cleanup runs, so the vanilla Close/Hide paths execute.
    /// </summary>
    private static void ResetPlayerStateInternal(string reason)
    {
        bool prevEnding = _worldEnding;
        _worldEnding = true;
        if (reason != "initialize") LogNote("world", $"raid UI reset ({reason}, enabled={_enabled}, hadState={HasTrackedRaidState()})");
        try
        {
            // HUD keep-alive is raid-world scoped too: restore/deactivate any off-canvas HUD and disarm
            // it while entering a non-raid (hideout/lobby/menu) world. Idempotent with OnWorldStarted.
            try { HudKeepAliveRuntime.OnRaidScopeReset(reason); } catch (Exception ex) { LogError("reset-hud-" + reason, ex); }
            if (_enabled) CleanupRaidUiForReset(reason);
        }
        catch (Exception ex) { LogError("reset-ui-" + reason, ex); }
        finally
        {
            try { ClearTrackedState(); } catch (Exception ex) { LogError("reset-state-" + reason, ex); }
            _worldEnding = prevEnding;
        }
    }

    private static void CleanupRaidUiForReset(string reason)
    {
        // Transient one-shot scopes must not make any vanilla close below look like a TSB-kept flow.
        _fakeInactiveItemsPanel = IntPtr.Zero;
        _fakeInactiveFrame = 0;
        _inItemsPanelShow = false;
        _inItemsPanelCloseDispose = false;
        _inItemsPanelDispose = false;
        _tabSwitchKeepLoot = false;
        _tabSwitchKeepLootFrame = 0;
        _complexKeptForTabSwitch = false;
        _simpleKeptForTabSwitch = false;
        _urgentCloseUntilFrame = 0;
        _corpseTabHidePending = false;
        _corpseTabHideDelay = 0;
        _hiSkipClosePostfix = false;

        // 1. Undo every off-canvas move first: a vanilla Close/Hide deactivates roots but never moves them.
        try { RestoreScreenWarmIfNeeded(); } catch (Exception ex) { LogError("reset-warm-" + reason, ex); }
        RestoreMovedScreenIfNeeded();
        RestoreItemsPanelIfNeeded();
        RestoreMovedEquipmentTabIfNeeded();
        RestoreAuxPanelsIfNeeded();
        RestoreComplexPanelIfNeeded();

        // 2. Corpse loot UI (held / prewarmed / tracked ComplexStashPanel + TSB EquipmentTab clone).
        try { TearDownCorpseUiForReset(reason); } catch (Exception ex) { LogError("reset-corpse-" + reason, ex); }

        // 3. Raid InventoryScreen, player ItemsPanel and every child panel TSB kept alive.
        try { ClosePlayerUiForReset(reason); } catch (Exception ex) { LogError("reset-player-" + reason, ex); }

        // 4. Pooled slot views still waiting for their deferred close: close them now so none stays active
        //    when the persistent panels are reused next raid.
        try { ClosePendingPoolViewsForReset(); } catch (Exception ex) { LogError("reset-pool-" + reason, ex); }
    }

    /// <summary>
    /// Returns a ContainersPanel's current slot views to the shared slot pool (closed and inactive) and clears
    /// the panel's dictionaries, so the vanilla ContainersPanel.Close that follows neither DestroyImmediate's
    /// them nor leaves pooled views active. World-transition cleanup closes synchronously (loading screen).
    /// </summary>
    private static void DetachViewsToPoolClosed(ContainersPanel? panel, string reason)
    {
        if (panel == null || panel.Pointer == IntPtr.Zero || panel.m_CachedPtr == IntPtr.Zero) return;
        try
        {
            IntPtr panelKey = panel.Pointer;
            var dict = panel._slotViews;
            if (dict != null && dict.Count > 0)
            {
                var keys = new List<EquipmentSlot>(dict.Count);
                foreach (var pair in dict) keys.Add(pair.Key);
                for (int i = 0; i < keys.Count; i++)
                {
                    var key = keys[i];
                    var view = dict[key];
                    if (!IsAlive(view)) continue;
                    MarkFree(view!, panelKey, key, false);
                    CloseQuietly(view!);
                }
                dict.Clear();
            }
            var dogtag = panel._dogtagSlotView;
            if (dogtag != null)
            {
                if (IsAlive(dogtag))
                {
                    MarkFree(dogtag!, panelKey, EquipmentSlot.Dogtag, false);
                    CloseQuietly(dogtag!);
                }
                panel._dogtagSlotView = null;
            }
        }
        catch (Exception ex) { LogError("detach-reset-" + reason, ex); }
    }

    private static void TearDownCorpseUiForReset(string reason)
    {
        var panel = _complexPanelRef;
        if (!IsAliveComp(panel)) panel = _corpsePrewarmPanel;
        var trackedTab = _corpseTab;
        bool hadTracking = _corpseHeld || _complexPanelKey != IntPtr.Zero || panel != null || trackedTab != null;
        if (!hadTracking) return;
        bool wasHeld = _corpseHeld;
        bool wasPrewarmed = panel != null && ReferenceEquals(panel, _corpsePrewarmPanel);
        try
        {
            if (IsAliveComp(panel))
            {
                var p = panel!;
                var curTab = p._equipmentPanel;
                // Return the clone's container slot views to the pool closed, then run vanilla
                // ComplexStashPanel.Close: hides _complexPanel, EquipmentTab.Hide + DestroyImmediate of the
                // clone (_equipmentPanel = null), ContainersPanel.Close, UI.Dispose, root SetActive(false).
                DetachViewsToPoolClosed(p._containersPanel, "corpse-" + reason);
                try { p.Close(); } catch (Exception ex) { LogError("reset-corpse-close-" + reason, ex); }
                // If Close threw before destroying the clone, destroy it explicitly; then make sure no clone
                // reference makes the orphan sweep below skip a leftover under _lootPanel.
                DestroyTrackedCorpseTab(curTab, p, "cur-" + reason);
                DestroyTrackedCorpseTab(trackedTab, p, reason);
                try { p._equipmentPanel = null!; } catch { }
                try { p.UnConfigure(); } catch (Exception ex) { LogError("reset-corpse-unconfig-" + reason, ex); }
                DestroyStaleCorpseTabs(p, null, reason);
                try { if (p.gameObject != null && p.gameObject.activeSelf) p.gameObject.SetActive(false); } catch { }
                LogNote("corpse", $"corpse UI reset for world change ({reason}): vanilla close + clone teardown (held={wasHeld}, prewarmed={wasPrewarmed})");
            }
            else
            {
                DestroyTrackedCorpseTab(trackedTab, null, reason);
            }
        }
        finally
        {
            _corpseHeld = false;
            _corpseHeldItemIds = null;
            _corpseHeldEquipmentKey = IntPtr.Zero;
            _corpsePrewarmPending = false;
            _corpsePrewarmPanel = null;
            _corpsePrewarmStep = 0;
            _corpsePrewarmStartFrame = 0;
            _corpsePrewarmNextFrame = 0;
            _complexPanelKey = IntPtr.Zero;
            _complexPanelRef = null;
            _corpseTab = null;
        }
    }

    private static void DestroyTrackedCorpseTab(EquipmentTab? tab, ComplexStashPanel? panel, string reason)
    {
        if (!IsAliveTab(tab)) return;
        try
        {
            var t = tab!;
            var src = panel != null ? panel._equipmentPanelSource : null;
            if (src != null && (ReferenceEquals(src, t) || src.Pointer == t.Pointer)) return;
            if (_playerEquipmentTabKey != IntPtr.Zero && t.Pointer == _playerEquipmentTabKey) return;
            try { if (t.gameObject != null && t.gameObject.activeSelf) t.Hide(); } catch { }
            try { UnityEngine.Object.DestroyImmediate(t.gameObject); } catch { }
        }
        catch (Exception ex) { LogError("destroy-corpse-tab-" + reason, ex); }
    }

    /// <summary>
    /// Destroys EquipmentTab clones under ComplexStashPanel._lootPanel that are not the template source, the
    /// current panel._equipmentPanel, keepTab or the player's own tab. TSB keeps its corpse clone alive across
    /// corpse opens/closes; a clone left behind (panel identity change, interrupted transition, older world)
    /// would stay active next to the next corpse's clone and intercept clicks (old corpse lootable, new corpse
    /// backpack unreachable). Called after corpse show/fast-show and during world-end cleanup.
    /// </summary>
    private static void DestroyStaleCorpseTabs(ComplexStashPanel? panel, EquipmentTab? keepTab, string reason)
    {
        if (panel == null || panel.Pointer == IntPtr.Zero) return;
        try
        {
            Transform? lootPanel = null;
            try { lootPanel = panel._lootPanel; } catch { }
            if (lootPanel == null || lootPanel.Pointer == IntPtr.Zero) return;
            var src = panel._equipmentPanelSource;
            var cur = panel._equipmentPanel;
            IntPtr srcPtr = IntPtr.Zero, curPtr = IntPtr.Zero, keepPtr = IntPtr.Zero;
            try { if (src != null) srcPtr = src.Pointer; } catch { }
            try { if (cur != null) curPtr = cur.Pointer; } catch { }
            try { if (keepTab != null) keepPtr = keepTab.Pointer; } catch { }
            int destroyed = 0;
            int count = lootPanel.childCount;
            for (int i = count - 1; i >= 0; i--)
            {
                Transform? child = null;
                try { child = lootPanel.GetChild(i); } catch { }
                if (child == null) continue;
                EquipmentTab? tab = null;
                try { tab = child.gameObject.GetComponent<EquipmentTab>(); } catch { }
                if (tab == null || tab.Pointer == IntPtr.Zero) continue;
                IntPtr ptr = tab.Pointer;
                if (ptr == srcPtr || ptr == curPtr || ptr == keepPtr || ptr == _playerEquipmentTabKey) continue;
                try { if (tab.gameObject != null && tab.gameObject.activeSelf) tab.Hide(); } catch { }
                try { UnityEngine.Object.DestroyImmediate(tab.gameObject); destroyed++; } catch { }
            }
            if (destroyed > 0)
            {
                LogNote("corpse", $"destroyed {destroyed} stale corpse EquipmentTab clone(s) under _lootPanel ({reason})");
                LogOnce("stale-corpse-tab", $"corpse: stale EquipmentTab clone(s) found and destroyed ({reason})");
            }
        }
        catch (Exception ex) { LogError("stale-corpse-tabs", ex); }
    }

    private static void StopScreenCoroutines(InventoryScreen? screen)
    {
        if (screen == null || !IsScreenAlive(screen)) return;
        try
        {
            var sm = StaticManager.Instance;
            if (sm == null) return;
            var sc = screen._showCoroutine;
            if (sc != null) { sm.StopCoroutine(sc); screen._showCoroutine = null; }
            var hc = screen._hideCoroutine;
            if (hc != null) { sm.StopCoroutine(hc); screen._hideCoroutine = null; }
        }
        catch (Exception ex) { LogError("stop-screen-coroutines", ex); }
    }

    private static void ClearScreenDataFields(InventoryScreen? screen)
    {
        if (screen == null) return;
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
        catch (Exception ex) { LogError("clear-screen-fields", ex); }
    }

    private static void ClosePlayerUiForReset(string reason)
    {
        var screen = _screenRef;
        InventoryScreen? trackedScreen = IsScreenAlive(screen) && _screenKey != IntPtr.Zero && screen!.Pointer == _screenKey ? screen : null;
        ItemsPanel? ip = _itemsPanelRef;
        if (!IsPanelAlive(ip) && trackedScreen != null)
        {
            try { var maybe = trackedScreen._itemsPanel; if (IsPanelAlive(maybe)) ip = maybe; } catch { }
        }
        bool ipTracked = IsPanelAlive(ip) && _itemsPanelKey != IntPtr.Zero && ip!.Pointer == _itemsPanelKey;

        ContainersPanel? playerContainers = null;
        EquipmentTab? playerTab = null;
        HealthParametersPanel? healthParams = null;
        InventoryScreenHealthPanel? healthPanel = null;
        InventoryScreenQuickAccessPanel? quick = null;
        SimpleStashPanel? simple = null;
        ComplexStashPanel? complex = null;
        MainQuestUnreadWarning? warning = null;
        if (ip != null)
        {
            try { playerContainers = ip._containers; } catch { }
            try { playerTab = ip._equipmentPanel; } catch { }
            try { healthParams = ip._healthParametersPanel; } catch { }
            try { healthPanel = ip._healthPanel; } catch { }
            try { quick = ip._quickUse; } catch { }
            try { simple = ip._simpleStashPanel; } catch { }
            try { complex = ip._complexStashPanel; } catch { }
        }
        if (trackedScreen != null)
        {
            try { warning = trackedScreen._unreadQuestWarning; } catch { }
        }

        // Deploy-prebuild quest warning: close it before its shown state could persist into the next raid.
        if (warning != null && IsAliveComp(warning) && _prebuildWarningState == 1 && _prebuiltQuestWarningKey != IntPtr.Zero && warning.Pointer == _prebuiltQuestWarningKey)
        {
            try { warning.Close(); } catch (Exception ex) { LogError("reset-warning-close-" + reason, ex); }
            try { if (warning.gameObject != null && warning.gameObject.activeSelf) warning.gameObject.SetActive(false); } catch { }
        }

        // Player ContainersPanel slot views go back to the shared pool (closed), then vanilla
        // ItemsPanel.Close (UIElement.Close) disposes ItemsPanel.UI - closing registered EquipmentTab,
        // ContainersPanel, health panels, Quick Use and SimpleStashPanel via their vanilla paths - and
        // deactivates the ItemsPanel root.
        if (ipTracked && IsAliveComp(playerContainers)) DetachViewsToPoolClosed(playerContainers, "player-" + reason);

        if (ipTracked)
        {
            try { ip!.Close(); } catch (Exception ex) { LogError("reset-items-close-" + reason, ex); }
            try { if (IsPanelAlive(ip) && ip!.gameObject.activeSelf) ip.gameObject.SetActive(false); } catch (Exception ex) { LogError("reset-items-off-" + reason, ex); }
        }

        // Defensive: if the registered disposables were already consumed by a fake close (or a Show was
        // skipped), kept children are still open inside the now inactive ItemsPanel; close them here.
        bool playerTabOwned = IsAliveTab(playerTab)
            && (_playerEquipmentTabKey == IntPtr.Zero || playerTab!.Pointer == _playerEquipmentTabKey)
            && !ReferenceEquals(playerTab, _corpseTab)
            && !(complex != null && (ReferenceEquals(playerTab, complex._equipmentPanel) || (complex._equipmentPanelSource != null && ReferenceEquals(playerTab, complex._equipmentPanelSource))));
        EquipmentTab? tabToClose = IsAliveTab(_playerEquipmentTabRef) && _playerEquipmentTabKey != IntPtr.Zero && _playerEquipmentTabRef!.Pointer == _playerEquipmentTabKey
            ? _playerEquipmentTabRef
            : (playerTabOwned ? playerTab : null);
        if (IsAliveTab(tabToClose))
        {
            var t = tabToClose!;
            try { if (IsOpenEquipmentTab(t) || t.gameObject.activeSelf) t.Hide(); } catch (Exception ex) { LogError("reset-tab-hide-" + reason, ex); }
            try { t.Close(); } catch (Exception ex) { LogError("reset-tab-close-" + reason, ex); }
            try { if (t.gameObject != null && t.gameObject.activeSelf) t.gameObject.SetActive(false); } catch { }
        }
        if (IsAliveComp(playerContainers) && playerContainers!.gameObject.activeSelf)
        {
            try { playerContainers.Close(); } catch (Exception ex) { LogError("reset-containers-close-" + reason, ex); }
            try { if (playerContainers.gameObject.activeSelf) playerContainers.gameObject.SetActive(false); } catch { }
        }
        if (healthParams != null && IsAliveComp(healthParams) && (_healthParamsKey != IntPtr.Zero || healthParams.gameObject.activeSelf))
        {
            try { healthParams.Close(); } catch (Exception ex) { LogError("reset-healthparams-close-" + reason, ex); }
        }
        if (healthPanel != null && IsAliveComp(healthPanel) && (_healthPanelKey != IntPtr.Zero || healthPanel.gameObject.activeSelf))
        {
            try { healthPanel.Close(); } catch (Exception ex) { LogError("reset-healthpanel-close-" + reason, ex); }
        }
        if (quick != null && IsAliveComp(quick) && quick.gameObject.activeSelf)
        {
            try { quick.Hide(); } catch (Exception ex) { LogError("reset-quick-hide-" + reason, ex); }
            try { if (quick.gameObject != null && quick.gameObject.activeSelf) quick.gameObject.SetActive(false); } catch { }
        }
        if (simple != null && IsAliveComp(simple) && (simple.gameObject.activeSelf || _simpleLootShown || (_simpleLootPanelKey != IntPtr.Zero && simple.Pointer == _simpleLootPanelKey)))
        {
            try { simple.Close(); } catch (Exception ex) { LogError("reset-simple-close-" + reason, ex); }
        }
        if (complex != null && IsAliveComp(complex) && complex.gameObject.activeSelf)
        {
            try { complex.Close(); } catch (Exception ex) { LogError("reset-complex-close-" + reason, ex); }
            try { complex.UnConfigure(); } catch { }
            try { DestroyStaleCorpseTabs(complex, null, reason); } catch { }
        }

        // Raid InventoryScreen root: stop fade coroutines, dispose its UI subscriptions, clear the data
        // fields a kept/abandoned screen still holds, restore the canvas position and deactivate the root.
        if (trackedScreen != null)
        {
            bool wasKept = _screenKept;
            bool wasMoved = _screenMoved;
            StopScreenCoroutines(trackedScreen);
            bool wasActive = false;
            try { wasActive = trackedScreen.gameObject.activeSelf; } catch { }
            if (wasKept || wasMoved || wasActive)
            {
                try { trackedScreen.UI?.Dispose(); } catch (Exception ex) { LogError("reset-screen-ui-" + reason, ex); }
                ClearScreenDataFields(trackedScreen);
                try { if (trackedScreen.gameObject.activeSelf) trackedScreen.gameObject.SetActive(false); } catch (Exception ex) { LogError("reset-screen-off-" + reason, ex); }
                LogNote("world", $"raid InventoryScreen reset ({reason}, kept={wasKept}, moved={wasMoved}, active={wasActive})");
            }
            _screenKept = false;
            _screenMoved = false;
        }
    }

    private static void ClosePendingPoolViewsForReset()
    {
        try
        {
            List<IntPtr>? dead = null;
            foreach (var pair in Pool)
            {
                var entry = pair.Value;
                var view = entry.View;
                if (view == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero)
                {
                    (dead ??= new List<IntPtr>()).Add(pair.Key);
                    continue;
                }
                if (entry.Free && (entry.NeedsClose || view._isOpen))
                {
                    entry.NeedsClose = false;
                    CloseQuietly(view);
                }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++) Pool.Remove(dead[i]);
            }
        }
        catch (Exception ex) { LogError("pool-reset-close", ex); }
    }

    /// <summary>Clears all raid-scoped tracking fields, queues and pools. Does not touch _worldEnding.</summary>
    private static void ClearTrackedState()
    {
        ClearGridPool(true);
        ClearGridViewPool(true);
        ClearDeferredItemViews();
        ClearParkedKills();
        PendingClose.Clear();
        _pendingCloseDelayFrames = 0;
        _prewarmScheduled = false;
        _prewarmDelay = 0;
        _prewarmCursor = 0;
        _prewarmSearchFrames = 0;
        _prewarmCreated = 0;
        _forceNewInstantiate = 0;
        PrewarmPanels.Clear();
        PrewarmQueues.Clear();
        _tabSwitchKeepLoot = false;
        _tabSwitchKeepLootFrame = 0;
        _inItemsPanelCloseDispose = false;
        _inItemsPanelDispose = false;
        _quickShown = false;
        _quickKept = false;
        _quickKeptFrame = 0;
        _healthParamsKey = IntPtr.Zero;
        _healthParamsRef = null;
        _healthParamsAlive = false;
        _healthParamsMoved = false;
        _healthParamsHome = default;
        _healthPanelKey = IntPtr.Zero;
        _healthPanelRef = null;
        _healthPanelAlive = false;
        _healthPanelMoved = false;
        _healthPanelHome = default;
        _complexKeptForTabSwitch = false;
        _complexKeptFrame = 0;
        _simpleKeptForTabSwitch = false;
        _simpleKeptFrame = 0;
        _complexPanelShown = false;
        _simpleLootShown = false;
        _simpleLootPanelKey = IntPtr.Zero;
        _simpleLootItemKey = IntPtr.Zero;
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
        _screenGoKey = IntPtr.Zero;
        _hiSkipClosePostfix = false;
        _fakeInactiveItemsPanel = IntPtr.Zero;
        _fakeInactiveFrame = 0;

        _complexPanelKey = IntPtr.Zero;
        _complexPanelRef = null;
        _corpseTab = null;
        _corpseTabHidePending = false;
        _corpseTabHideDelay = 0;
        _corpseHeld = false;
        _corpseHeldEquipmentKey = IntPtr.Zero;
        _corpseHeldItemIds = null;
        _urgentCloseUntilFrame = 0;
        _corpsePrewarmPending = false;
        _corpsePrewarmNextFrame = 0;
        _corpsePrewarmPanel = null;
        _corpsePrewarmStep = 0;
        _corpsePrewarmStartFrame = 0;
        _deferAllGridViewsOnce = false;
        _deferSlotCreating = false;
        _equipTabMoved = false;
        _equipTabHomeLocalPos = default;
        _complexPanelMoved = false;
        _complexPanelHomeLocalPos = default;
        _itemsPanelMoved = false;
        _itemsPanelHomeLocalPos = default;
        _screenWarmState = 0;
        _screenWarmDoneFrame = 0;
        _screenWarmHome = default;
        _screenPrewarmRef = null;
        _screenWarmMoved = false;
        _screenWarmGoKey = IntPtr.Zero;
        _playerPrebuildState = 0;
        _playerPrebuildRetries = 0;
#if TSB_PROFILING
        _playerPrebuildStartTicks = 0;
        _playerPrebuildFirstFrameMs = 0;
#endif
        _playerPrebuildTask = null;
        _playerPrebuildContext = null;
        _playerPrebuildInsurance = null;
        _prebuildActive = false;
        _playerPrebuildPanelsReady = false;
        _playerPrebuildInterrupted = false;
        _prebuildEquipmentCtxKey = IntPtr.Zero;
        _prebuildWarningState = 0;
        _prebuildWarningRetries = 0;
        _prebuiltQuestWarningKey = IntPtr.Zero;
        _inItemsPanelShow = false;
        _inItemsPanelShowFrame = 0;
        _worldRef = null;
        _gridPrewarmPending = false;
        _gridPrewarmDelay = 0;
        _gridPrewarmCursor = 0;
        _gridPrewarmCreated = 0;
        _gridPrewarmRetries = 0;
        _gridPrewarmItems = null;
        _gridPrewarmKeys = null;
        _layoutPrewarmBuilt = false;
        _layoutPrewarmNames = null;
        _layoutPrewarmCursor = 0;
        _layoutPrewarmCreated = 0;
        _layoutPrewarmRetries = 0;
#if TSB_PROFILING
        _layoutPrewarmTotalMs = 0;
        _layoutPrewarmMaxMs = 0;
#endif
    }

    /// <summary>Updates whether the ItemsPanel is currently showing its Gear tab.</summary>
    internal static void NoteItemsPanelState(ItemsPanel? panel)
    {
        if (_worldEnding) return;
        try
        {
            if (panel == null) return;
            _gearTabActive = panel._currentTab == ItemsPanel.EItemsTab.Gear;
        }
        catch (Exception ex)
        {
            LogError("note-items-panel", ex);
        }
    }

    internal static bool IsRaidClosing => _raidClosing;

    internal static void BeginRaidClose()
    {
        if (_worldEnding) return;
        _raidClosing = true;
    }

    internal static void EndRaidClose()
    {
        _raidClosing = false;
    }

    internal static void OnWorldStarted(GameWorld? world)
    {
        try { OnWorldStartedInternal(world); }
        catch (Exception ex) { LogError("world-start", ex); }
    }

    private static void OnWorldStartedInternal(GameWorld? world)
    {
        // Fallback + cleanup if a previous world's Dispose cleanup did not run: bring any TSB-kept UI from
        // the previous world back to the vanilla closed state before tracking the new world.
        ResetErrorGuards();
        ResetPlayerStateInternal("world-start");
        _worldEnding = false;
        if (_enabled)
        {
            DynamicMapsCompat.EnsureApplied();
            HealthyInventoryCompat.EnsureApplied();
            LiveGearPreviewCompat.EnsureApplied();
            KeycardPouchCompat.EnsureApplied();
            LootRadiusCompat.EnsureApplied();
            // Evaluate before the world reference is set: a newly detected conflict folds the gates
            // without scheduling prewarm and without needing a reset (raid state was just cleared).
            CompatGuard.Evaluate("world-start");
        }
        _worldRef = world;
        LogNote("world", $"world start (enabled={_enabled}, prewarm={_prewarmEnabled}, keepHooksOk={_keepHooksOk}, compatBlocked={CompatGuard.DescribeBlocked()}, ptr=0x{(world != null ? world.Pointer.ToInt64() : 0):X})");
        if (!KeepReady || !_prewarmEnabled) return;
        _prewarmScheduled = true;
        _prewarmDelay = PrewarmDelayFrames;
        _prewarmCursor = 0;
        _prewarmSearchFrames = 0;
        _prewarmCreated = 0;
        PrewarmPanels.Clear();
        PrewarmQueues.Clear();
        // Layout template prewarm fills the ContainedGridsView pool; skip the whole grid prewarm when
        // compatibility folds that pool (e.g. Keycard Pouch) so later prewarm stages are not blocked.
        _gridPrewarmPending = CompatGuard.Allows(CompatGuard.Feature.GridPool);
        _gridPrewarmDelay = PrewarmDelayFrames + 10;
        _gridPrewarmCursor = 0;
        _gridPrewarmCreated = 0;
        _gridPrewarmRetries = 0;
        _gridPrewarmItems = null;
        _gridPrewarmKeys = null;
        _layoutPrewarmBuilt = false;
        _layoutPrewarmNames = null;
        _layoutPrewarmCursor = 0;
        _layoutPrewarmCreated = 0;
        _layoutPrewarmRetries = 0;
#if TSB_PROFILING
        _layoutPrewarmTotalMs = 0;
        _layoutPrewarmMaxMs = 0;
#endif
        _corpsePrewarmPending = true;
        _corpsePrewarmNextFrame = Time.frameCount + PrewarmDelayFrames + 30;
        _corpsePrewarmStep = 0;
        _corpsePrewarmPanel = null;
        _corpsePrewarmStartFrame = Time.frameCount;
    }

    internal static void Tick()
    {
        if (!_enabled) return;
        // Apply soft-compat shims at the first runtime frame (all plugins loaded, before any inventory UI action).
        DynamicMapsCompat.EnsureApplied();
        HealthyInventoryCompat.EnsureApplied();
        LiveGearPreviewCompat.EnsureApplied();
        KeycardPouchCompat.EnsureApplied();
        LootRadiusCompat.EnsureApplied();
        CompatGuard.Tick();
        var world = _worldRef;
        if (!_worldEnding && world != null && !IsWorldAlive(world))
        {
            // World-end watchdog: the raid world object was destroyed (scene teardown) without a hook on
            // GameWorld.Dispose (which must not be re-patched when another mod already patches it).
            _worldRef = null;
            OnWorldEnding(null, "world-lost");
        }
        // Between raid-world teardown cleanup and the next world start (menus, hideout): no tracking, no
        // deferred work, no prewarms. State is re-armed by OnWorldStarted.
        if (_worldEnding) return;
        // Circuit breaker: once a feature trips (or too many failures pile up), run a full raid-scope
        // reset on the next frame so every off-canvas root / kept panel returns to the vanilla state.
        if (_suspendResetPending)
        {
            var trackedWorld = _worldRef;
            LogNote("world", "circuit breaker tripped -> full raid-scope reset (keep-alive falls back to vanilla)");
            ResetPlayerStateInternal("circuit-breaker");
            // Still in the raid: keep the world reference so the liveness watchdog and any still-enabled
            // keep features stay raid-scope aware for the rest of this raid.
            if (IsWorldAlive(trackedWorld)) _worldRef = trackedWorld;
        }
        // State-integrity sweep (throttled; recovery check, not a per-frame hot path): drop keep/move flags
        // whose tracked component is already dead.
        if ((Time.frameCount & 7) == 0
            && (_screenKept || _screenMoved || _itemsPanelMoved || _equipTabMoved || _healthParamsMoved
                || _healthPanelMoved || _complexPanelMoved || _corpseHeld || _complexPanelKey != IntPtr.Zero
                || _screenWarmMoved || _playerEquipmentTabAlive))
            SweepDeadTrackedObjects();
        // Safety: a fake-active window only spans one synchronous ItemsPanel.Show entry.
        if (_fakeInactiveItemsPanel != IntPtr.Zero && Time.frameCount > _fakeInactiveFrame + 1)
            _fakeInactiveItemsPanel = IntPtr.Zero;
        _hiSkipClosePostfix = false;
        if (_inItemsPanelShow && Time.frameCount > _inItemsPanelShowFrame + 1) _inItemsPanelShow = false;
        // Safety: a Gear <-> Health keep-loot window spans the synchronous tab switch (plus async
        // UpdateEquipment yields inside ItemsPanel.Show).
        if (_tabSwitchKeepLoot && Time.frameCount - _tabSwitchKeepLootFrame > 5)
            _tabSwitchKeepLoot = false;
        // Safety: a skipped loot-panel Close must be consumed by the next Show within a short window.
        if (_complexKeptForTabSwitch && Time.frameCount - _complexKeptFrame > 300) _complexKeptForTabSwitch = false;
        if (_simpleKeptForTabSwitch && Time.frameCount - _simpleKeptFrame > 300) _simpleKeptForTabSwitch = false;
        // _quickKept intentionally has no frame expiry: it bridges the whole closed period (can be minutes
        // in raid) until the next ItemsPanel.Show consumes it, or a normal Hide/Show/reset clears it.
        TickPendingClose();
        TickDeferredItemViews();
        TickCorpsePrewarm();
        TickGridPrewarm();
        TickScreenWarm();
        TickPlayerPrebuild();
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

    private static void FlushCorpseTabHide(string reason)
    {
        if (!_corpseTabHidePending) return;
        _corpseTabHidePending = false;
        _corpseTabHideDelay = 0;
        var tab = _corpseTab;
        if (!IsAliveTab(tab)) return;
        try { tab!.Hide(); }
        catch (Exception ex) { LogError("corpse-tabhide-" + reason, ex); }
    }

    private static void TickPendingClose()
    {
        bool urgent = Time.frameCount <= _urgentCloseUntilFrame;
        if (_corpseTabHidePending)
        {
            if (!urgent && _corpseTabHideDelay > 0) { _corpseTabHideDelay--; return; }
            try
            {
                if (urgent || Time.unscaledDeltaTime * 1000.0 <= DeferredCloseQuietMs) FlushCorpseTabHide("deferred");
            }
            catch (Exception ex) { LogError("pending-tabhide", ex); }
            return; // one unit of deferred work per frame
        }
        if (PendingClose.Count == 0)
        {
            _pendingCloseDelayFrames = 0;
            return;
        }
        if (urgent)
        {
            _pendingCloseDelayFrames = 0;
        }
        else if (_pendingCloseDelayFrames > 0)
        {
            _pendingCloseDelayFrames--;
            return;
        }
        try
        {
            // Normal mode: only tear down on a frame that was already at or below the normal frame time,
            // one view/chunk per frame, so deferred teardown never turns into its own recurring spike.
            if (urgent)
            {
                // Urgent mode (another corpse is about to rebuild in a couple of frames): keep draining
                // views and kill-chunks within the frame budget so the pooled slot views are released
                // before that corpse's ContainersPanel.Show reuses them.
                DrainPendingCloseUrgent(DeferredKillBudgetUrgentMs);
                return;
            }
            if (Time.unscaledDeltaTime * 1000.0 > DeferredCloseQuietMs) return;
            while (PendingClose.Count > 0)
            {
                IntPtr key = PendingClose.Dequeue();
                if (!Pool.TryGetValue(key, out var entry)) continue;
                if (!entry.NeedsClose) continue;
                entry.NeedsClose = false;
                if (!entry.Free) continue;
                if (!IsAlive(entry.View))
                {
                    Pool.Remove(key);
                    continue;
                }
                if (StagePendingViewClose(entry.View, DeferredKillBudgetMs))
                {
                    // Heavy view: item views were killed within this frame's budget; keep it queued for
                    // the next idle frame and close it once its grids are empty.
                    entry.NeedsClose = true;
                    PendingClose.Enqueue(key);
                    return;
                }
                CloseQuietly(entry.View);
                return; // one view per quiet idle frame
            }
        }
        catch (Exception ex)
        {
            LogError("pending-close", ex);
        }
    }

    /// <summary>
    /// Urgent drain used when another corpse is about to rebuild and needs the pooled slot views: keeps
    /// closing queued views and killing grid item views in chunks until the frame budget is used up.
    /// Called from Tick on the pre-open frames and inline from the ItemsPanel.Show request frame.
    /// </summary>
    private static void DrainPendingCloseUrgent(double frameBudget)
    {
        if (PendingClose.Count == 0) return;
        try
        {
            _pendingCloseDelayFrames = 0;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (PendingClose.Count > 0)
            {
                IntPtr key = PendingClose.Dequeue();
                if (!Pool.TryGetValue(key, out var entry)) continue;
                if (!entry.NeedsClose) continue;
                entry.NeedsClose = false;
                if (!entry.Free) continue;
                if (!IsAlive(entry.View))
                {
                    Pool.Remove(key);
                    continue;
                }
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double remainingBudget = frameBudget - elapsed;
                if (remainingBudget < 0.3)
                {
                    entry.NeedsClose = true;
                    PendingClose.Enqueue(key);
                    return; // budget used up: continue on the next frame
                }
                if (ParkPendingViewClose(entry.View, remainingBudget))
                {
                    entry.NeedsClose = true;
                    PendingClose.Enqueue(key);
                    return; // budget spent parking this view's item views
                }
                CloseQuietly(entry.View);
            }
        }
        catch (Exception ex)
        {
            LogError("drain-urgent", ex);
        }
    }

    /// <summary>
    /// Kills grid item views of a pending SearchableSlotView in a small time-budgeted chunk and removes
    /// them from GridView.ItemViews. Returns true while item views remain (the view stays queued for the
    /// next idle frame); returns false when the view can be closed normally on this frame.
    /// </summary>
    private static bool StagePendingViewClose(SlotView view, double budgetMs)
    {
        try
        {
            if (view is not SearchableSlotView ssv) return false;
            var siv = ssv._searchableItemView;
            if (siv == null || siv.Pointer == IntPtr.Zero) return false;
            var grids = siv._containedGridsView;
            if (grids == null || grids.Pointer == IntPtr.Zero) return false;
            var gvs = grids.GridViews;
            if (gvs == null) return false;

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            int remaining = 0;
            for (int i = 0; i < gvs.Length; i++)
            {
                var gv = gvs[i];
                if (gv == null || gv.Pointer == IntPtr.Zero) continue;
                var dict = gv.ItemViews;
                if (dict == null || dict.Count == 0) continue;

                var keys = new List<string>(dict.Count);
                foreach (var pair in dict) keys.Add(pair.Key);
                for (int k = 0; k < keys.Count; k++)
                {
                    string id = keys[k];
                    if (!dict.TryGetValue(id, out var iv)) continue;
                    dict.Remove(id);
                    if (iv != null && iv.Pointer != IntPtr.Zero && iv.m_CachedPtr != IntPtr.Zero)
                    {
                        try { iv.Kill(); }
                        catch (Exception ex) { LogError("stage-kill", ex); }
                    }
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= budgetMs)
                    {
                        for (int j = i; j < gvs.Length; j++)
                        {
                            var g2 = gvs[j];
                            if (g2 == null || g2.Pointer == IntPtr.Zero) continue;
                            var d2 = g2.ItemViews;
                            if (d2 != null) remaining += d2.Count;
                        }
                        return remaining > 0;
                    }
                }
            }
            return false; // all grids emptied within budget: close the view on this frame
        }
        catch (Exception ex)
        {
            LogError("stage-pending", ex);
            return false;
        }
    }

    private static void TickGridPrewarm()
    {
        if (!_gridPrewarmPending || !_prewarmEnabled || !_gridPoolOk) return;
        if (!CompatGuard.Allows(CompatGuard.Feature.GridPool))
        {
            // Compatibility folded the layout pool (e.g. Keycard Pouch): stop this prewarm stage so
            // screen warm / corpse prewarm / player prebuild can proceed without pooled layouts.
            _gridPrewarmPending = false;
            _gridPrewarmItems = null;
            _gridPrewarmKeys = null;
            LogInfo("prewarm: grid layout prewarm skipped (layout pool folded by compatibility)");
            return;
        }
        if (_gridPrewarmDelay > 0)
        {
            _gridPrewarmDelay--;
            return;
        }
        try
        {
            if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
            if (_gridPrewarmItems == null)
            {
                if (!TryBuildGridPrewarmQueue())
                {
                    _gridPrewarmRetries++;
                    if (_gridPrewarmRetries > 600) _gridPrewarmPending = false;
                    return;
                }
            }
            if (_gridPrewarmItems == null || _gridPrewarmKeys == null) { _gridPrewarmPending = false; return; }
            if (_gridPrewarmCursor >= _gridPrewarmItems.Count)
            {
                if (!_layoutPrewarmBuilt)
                {
                    if (!TryBuildLayoutPrewarmQueue())
                    {
                        _layoutPrewarmRetries++;
                        if (_layoutPrewarmRetries > 300)
                        {
                            _gridPrewarmPending = false;
                            LogInfo("prewarm: layout templates unavailable; template layout prewarm skipped");
                        }
                        return;
                    }
                    _layoutPrewarmBuilt = true;
                }
                if (_layoutPrewarmNames == null || _layoutPrewarmCursor >= _layoutPrewarmNames.Count)
                {
                    _gridPrewarmPending = false;
#if TSB_PROFILING
                    LogInfo($"prewarm: grid layouts complete, {_gridPrewarmCreated} player + {_layoutPrewarmCreated} template ContainedGridsView(s) built ({_layoutPrewarmTotalMs:F0} ms total, max {_layoutPrewarmMaxMs:F1} ms)");
#endif
                    return;
                }
                // Do not stack prewarm instantiations on top of deferred view work or an imminent open.
                if (PendingClose.Count > 0 || DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0 || ParkedKills.Count > 0) return;
                if (Time.frameCount <= _urgentCloseUntilFrame) return;
                string layoutName = _layoutPrewarmNames[_layoutPrewarmCursor++];
                PrewarmLayoutByName(layoutName);
                return;
            }
            int idx = _gridPrewarmCursor++;
            var item = _gridPrewarmItems[idx];
            string key = _gridPrewarmKeys[idx];
            if (item == null || item.Pointer == IntPtr.Zero) return;
            var view = ContainedGridsView.CreateGrids(item, null!);
            if (view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero)
            {
                try { if (view.gameObject.activeSelf) view.gameObject.SetActive(false); } catch { }
                try { view.transform.SetParent(null, false); } catch { }
                if (AddGridToPool(key, view))
                {
                    GridKeys[view.Pointer] = key;
                    _gridPrewarmCreated++;
                }
                else
                {
                    try { UnityEngine.Object.Destroy(view.gameObject); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            _gridPrewarmPending = false;
            LogOnce("grid-prewarm-tick", $"grid prewarm failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TryBuildGridPrewarmQueue()
    {
        var world = _worldRef;
        if (world == null || world.Pointer == IntPtr.Zero || world.m_CachedPtr == IntPtr.Zero) return false;
        var player = world.MainPlayer;
        if (player == null || player.Pointer == IntPtr.Zero || player.m_CachedPtr == IntPtr.Zero) return false;
        var equipment = player.Equipment;
        if (equipment == null)
        {
            var inv = player.Inventory;
            if (inv != null) equipment = inv.Equipment;
        }
        if (equipment == null || equipment.Pointer == IntPtr.Zero) return false;

        var items = new List<Item>();
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<IntPtr>();
        var stack = new Stack<Item>();
        stack.Push(equipment);
        while (stack.Count > 0)
        {
            var it = stack.Pop();
            if (it == null || it.Pointer == IntPtr.Zero || !visited.Add(it.Pointer)) continue;
            string? k = ComputeGridPoolKey(it, null);
            if (k != null && k.StartsWith("L:", StringComparison.Ordinal) && seen.Add(k))
            {
                items.Add(it);
                keys.Add(k);
            }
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
                catch (Exception ex) { LogError("grid-prewarm-slots", ex); }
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
                catch (Exception ex) { LogError("grid-prewarm-containers", ex); }
            }
        }
        _gridPrewarmItems = items;
        _gridPrewarmKeys = keys;
        if (items.Count == 0) LogInfo("prewarm: no player layout items found; template layout prewarm will still run");
        return true;
    }

    private static bool TryBuildLayoutPrewarmQueue()
    {
        try
        {
            var factory = Comfort.Common.Singleton<ItemFactory>.Instance;
            if (factory == null || factory.Pointer == IntPtr.Zero) return false;
            var templates = factory.ItemTemplates;
            if (templates == null) return false;
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in templates)
            {
                var tpl = pair.Value;
                if (tpl == null) continue;
                string? layout = null;
                if (tpl is VestTemplate vt) layout = vt.RigLayoutName;
                else if (tpl is BackpackTemplate bt) layout = bt.GridLayoutName;
                if (string.IsNullOrEmpty(layout)) continue;
                if (!seen.Add(layout!)) continue;
                // Build a copy for every template layout even if one is already pooled (the player's own
                // rig/backpack layout pooled by the player prewarm is consumed by the kept player panel and
                // would otherwise be missing when a corpse uses the same layout).
                names.Add(layout!);
            }
            _layoutPrewarmNames = names;
            _layoutPrewarmCursor = 0;
            _layoutPrewarmCreated = 0;
#if TSB_PROFILING
            _layoutPrewarmTotalMs = 0;
            _layoutPrewarmMaxMs = 0;
#endif
            LogInfo($"prewarm: {names.Count} rig/backpack layout(s) queued for template prewarm");
            return true;
        }
        catch (Exception ex)
        {
            LogOnce("layout-prewarm-build", $"layout prewarm queue failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void PrewarmLayoutByName(string layoutName)
    {
#if TSB_PROFILING
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            string key = "L:" + layoutName;
            var template = EFT.Utilities.ResourcesCache.Pop<ContainedGridsView>("UI/Rig Layouts/" + layoutName);
            if (template == null || template.Pointer == IntPtr.Zero) return;
            var view = UnityEngine.Object.Instantiate(template);
            if (view == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero) return;
            try { if (view.gameObject.activeSelf) view.gameObject.SetActive(false); } catch { }
            try { view.transform.SetParent(null, false); } catch { }
            if (AddGridToPool(key, view))
            {
                GridKeys[view.Pointer] = key;
                _layoutPrewarmCreated++;
#if TSB_PROFILING
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _layoutPrewarmTotalMs += ms;
                if (ms > _layoutPrewarmMaxMs) _layoutPrewarmMaxMs = ms;
                LogNote("timing", $"prewarm: layout {layoutName} instantiated in {ms:F1}ms");
#endif
            }
            else
            {
                try { UnityEngine.Object.Destroy(view.gameObject); } catch { }
            }
        }
        catch (Exception ex)
        {
            LogOnce("layout-prewarm-" + layoutName, $"layout prewarm {layoutName} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void RestoreScreenWarmIfNeeded()
    {
        if (!_screenWarmMoved) return;
        _screenWarmMoved = false;
        var s = _screenPrewarmRef;
        try
        {
            if (s != null && s.Pointer != IntPtr.Zero && s.m_CachedPtr != IntPtr.Zero)
            {
                s.transform.localPosition = _screenWarmHome;
                if (s.gameObject != null && s.gameObject.activeSelf) s.gameObject.SetActive(false);
            }
        }
        catch { }
        _screenPrewarmRef = null;
        _screenWarmGoKey = IntPtr.Zero;
        _screenWarmState = 2;
    }

    private static void TickScreenWarm()
    {
        if (_screenWarmState == 2 || !KeepReady || !_prewarmEnabled) return;
        if (_worldEnding || _worldRef == null) return; // raid worlds only
        if (DynamicMapsCompat.NoRootKeepAlive) { _screenWarmState = 2; return; }
        if (_screenKey != IntPtr.Zero || _screenRef != null) { _screenWarmState = 2; return; }
        if (_gridPrewarmPending || _prewarmScheduled || _corpsePrewarmPending) return;
        int frame = Time.frameCount;
        try
        {
            if (_screenWarmState == 0)
            {
                if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
                InventoryScreen? found = null;
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<InventoryScreen>();
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        var s = all[i];
                        if (s == null || s.Pointer == IntPtr.Zero || s.m_CachedPtr == IntPtr.Zero) continue;
                        try
                        {
                            if (s.gameObject == null || !s.gameObject.scene.IsValid()) continue;
                            if (s._itemsPanel == null || s._itemsPanel.Pointer == IntPtr.Zero) continue;
                            if (s.gameObject.activeInHierarchy) continue;
                            found = s;
                            break;
                        }
                        catch { }
                    }
                }
                if (found == null) { _screenWarmState = 2; return; }
#if TSB_PROFILING
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var tr = found.transform;
                _screenWarmHome = tr.localPosition;
                tr.localPosition = _screenWarmHome + new Vector3(100000f, 0f, 0f);
                _screenWarmMoved = true;
                _screenPrewarmRef = found;
                try { _screenWarmGoKey = found.gameObject.Pointer; } catch { _screenWarmGoKey = IntPtr.Zero; }
                found.gameObject.SetActive(true);
                _screenWarmState = 1;
                _screenWarmDoneFrame = frame;
                // Resolve+cache the screen CanvasGroup now: the first close's GetComponent<CanvasGroup>()
                // costs ~2 ms on the close frame.
                try { GetScreenCanvasGroup(found); } catch { }
#if TSB_PROFILING
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                LogNote("timing", $"prewarm: InventoryScreen off-canvas activation in {ms:F1}ms");
#endif
                return;
            }
            if (_screenWarmState == 1)
            {
                // Kept active off-canvas (not deactivated) until the first inventory open: this avoids paying
                // SetActive[InventoryScreen, True] (~4.4 ms) on the first open frame.
                return;
            }
        }
        catch (Exception ex)
        {
            LogError("screen-warm", ex);
            _screenWarmState = 2;
        }
    }

    private static void CancelScreenWarmForOpen(InventoryScreen? screen)
    {
        if (!_screenWarmMoved || screen == null || _screenPrewarmRef == null) return;
        if (screen.Pointer != _screenPrewarmRef.Pointer) return;
        try
        {
            screen.transform.localPosition = _screenWarmHome;
        }
        catch { }
        _screenWarmMoved = false;
        _screenPrewarmRef = null;
        _screenWarmGoKey = IntPtr.Zero;
        _screenWarmState = 2;
        LogNote("corpse", "prewarm: kept InventoryScreen restored on-canvas for first open");
    }

    private static void TickPlayerPrebuild()
    {
        if (_playerPrebuildState == 0)
        {
            if (!_prewarmEnabled || _worldRef == null) return;
            if (_prewarmScheduled || _gridPrewarmPending || _corpsePrewarmPending) return;
            if (_screenWarmState != 1 || _screenPrewarmRef == null || !IsScreenAlive(_screenPrewarmRef)) return;
            if (_screenWarmDoneFrame == 0 || Time.frameCount < _screenWarmDoneFrame + 2) return;
            if (_screenKey != IntPtr.Zero || _lastPlainItemsFrame != int.MinValue) { _playerPrebuildState = 4; return; }
            if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
            if (PendingClose.Count > 0 || DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0 || ParkedKills.Count > 0) return;
            if (Time.frameCount <= _urgentCloseUntilFrame) return;
            TryStartPlayerPrebuild();
            return;
        }
        if (_playerPrebuildState == 2)
        {
            bool completed = true;
            try { var t = _playerPrebuildTask; completed = t == null || t.IsCompleted; }
            catch { completed = true; }
            if (completed) FinishPlayerPrebuild();
            return;
        }
        if (_playerPrebuildState == 3 && _playerPrebuildPanelsReady && !_playerPrebuildInterrupted && _prebuildWarningState == 0)
            TickQuestWarningPrebuild();
    }

    private static void TickQuestWarningPrebuild()
    {
        if (!_prewarmEnabled || _worldRef == null) return;
        if (_screenWarmState != 1 || _screenPrewarmRef == null || !IsScreenAlive(_screenPrewarmRef)) return;
        if (_screenKey != IntPtr.Zero || _lastPlainItemsFrame != int.MinValue) { _prebuildWarningState = 2; return; }
        if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
        if (PendingClose.Count > 0 || DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0 || ParkedKills.Count > 0) return;
        if (Time.frameCount <= _urgentCloseUntilFrame) return;
        try
        {
            var screen = _screenPrewarmRef;
            MainQuestUnreadWarning? w = null;
            try { w = screen._unreadQuestWarning; } catch { }
            var player = _worldRef.MainPlayer;
            QuestController? quests = null;
            try { if (player != null) quests = player.QuestController; } catch { }
            if (w == null || w.Pointer == IntPtr.Zero || w.m_CachedPtr == IntPtr.Zero || quests == null || quests.Pointer == IntPtr.Zero)
            {
                _prebuildWarningRetries++;
                if (_prebuildWarningRetries > 300)
                {
                    _prebuildWarningState = 2;
                    LogOnce("prebuild-warn-skip", "prebuild: quest warning unavailable; leaving to first open");
                }
                return;
            }
#if TSB_PROFILING
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            w.Show(quests, MainQuestUnreadWarning.EUnreadWarningType.All, null!, "0");
            _prebuiltQuestWarningKey = w.Pointer;
            _prebuildWarningState = 1;
#if TSB_PROFILING
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("timing", $"prebuild: MainQuestUnreadWarning.Show in {ms:F1}ms");
#endif
        }
        catch (Exception ex)
        {
            LogError("prebuild-warning", ex);
            _prebuildWarningState = 2;
        }
    }

    internal static bool TrySkipPrebuiltQuestWarningShow(MainQuestUnreadWarning? warning)
    {
        if (_worldEnding) return false;
        if (!KeepReady || ErrorsTripped(GuardFeature.PrebuildWarningSkip) || _prebuildWarningState != 1 || warning == null || warning.Pointer == IntPtr.Zero) return false;
        try
        {
            if (warning.Pointer != _prebuiltQuestWarningKey) return false;
            if (!IsTrackedRaidScreenAlive()) return false;
            LogOnce("prebuild-warning-show-skip", "prebuild: MainQuestUnreadWarning.Show skipped (prebuilt during deploy)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.PrebuildWarningSkip, ex);
            return false;
        }
    }

    internal static bool TryKeepPrebuiltQuestWarningOnClose(MainQuestUnreadWarning? warning)
    {
        if (_worldEnding) return false;
        if (!KeepReady || ErrorsTripped(GuardFeature.PrebuildWarningClose) || _prebuildWarningState != 1 || warning == null || warning.Pointer == IntPtr.Zero) return false;
        try
        {
            if (warning.Pointer != _prebuiltQuestWarningKey) return false;
            if (IsRaidClosing || !IsTrackedRaidScreenAlive()) return false;
            LogOnce("prebuild-warning-close-skip", "prebuild: MainQuestUnreadWarning.Close skipped (kept prebuilt)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.PrebuildWarningClose, ex);
            return false;
        }
    }

    private static void TryStartPlayerPrebuild()
    {
        if (LiveGearPreviewCompat.NoPrebuild) { _playerPrebuildState = 4; return; }
        try
        {
            var screen = _screenPrewarmRef;
            var world = _worldRef;
            if (screen == null || world == null) { _playerPrebuildState = 4; return; }
            ItemsPanel? ip = null;
            try { ip = screen._itemsPanel; } catch { }
            if (ip == null || ip.Pointer == IntPtr.Zero || ip.m_CachedPtr == IntPtr.Zero) { _playerPrebuildState = 4; return; }
            var player = world.MainPlayer;
            if (player == null || player.Pointer == IntPtr.Zero) { RetryPlayerPrebuildRefs(); return; }
            InventoryEquipment? equipment = null;
            InventoryController? invCtrl = null;
            Inventory? inv = null;
            IHealthController? health = null;
            Profile? profile = null;
            SkillManager? skills = null;
            ItemUiContext? itemUi = null;
            try
            {
                equipment = player.Equipment;
                invCtrl = player.InventoryController;
                inv = player.Inventory;
                if (equipment == null && inv != null) equipment = inv.Equipment;
                try { health = player.ActiveHealthController; } catch { health = null; }
                if (health == null) health = player.HealthController;
                profile = player.Profile;
                skills = player.Skills;
                itemUi = ItemUiContext.Instance;
            }
            catch (Exception ex) { LogError("prebuild-refs", ex); }
            if (equipment == null || invCtrl == null || inv == null || health == null || profile == null || skills == null || itemUi == null)
            {
                RetryPlayerPrebuildRefs();
                return;
            }
            var insurance = new InsuranceCompany(null!, profile);
            _playerPrebuildInsurance = insurance;
            var sourceCtx = new EmptyItemContext(EItemViewType.Inventory);
            _playerPrebuildContext = sourceCtx;

            ip._inventoryController = invCtrl;
            ip._inventory = inv;
            ip._health = health;
            ip._itemUiContext = itemUi;
            ip._skills = skills;
            ip._profile = profile;
            ip._insurance = insurance;
            ip._currentTab = ItemsPanel.EItemsTab.Gear;
            ip._wasClosed = false;

            // Track the player identity/panel early so the prebuild's own Show hooks bind the panels as
            // the player's (the real first open re-sets the same keys in NoteRaidController/NoteRaidScreen).
            _playerInventoryControllerKey = invCtrl.Pointer;
            _playerEquipmentKey = equipment.Pointer;
            _playerEquipmentRef = equipment;
            _itemsPanelRef = ip;
            _itemsPanelKey = ip.Pointer;
            _gearTabActive = true;
            _prebuildEquipmentCtxKey = IntPtr.Zero;

            _prebuildActive = true;
            _playerPrebuildState = 2;
            // Activate the ItemsPanel root now, while the screen is still active off-canvas: otherwise the
            // first open's ItemsPanel.Show SetActive(true) enables the whole prebuilt hierarchy at once
            // (SetActive ~3 ms + Canvas/layout rebuild ~15 ms). Its OnEnable/canvas work then happens here.
            try
            {
                if (!ip.gameObject.activeSelf)
                {
#if TSB_PROFILING
                    long ta = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                    ip.gameObject.SetActive(true);
#if TSB_PROFILING
                    double ams = (System.Diagnostics.Stopwatch.GetTimestamp() - ta) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    LogNote("timing", $"prebuild: ItemsPanel root activated off-canvas in {ams:F1}ms");
#endif
                }
            }
            catch (Exception ex) { LogError("prebuild-activate", ex); }
            // First-call warm-ups for the close path: CameraManager.Blur(false) (~1.8 ms cold) and
            // PlayerInventoryController.SetNextProcessLocked (~0.6 ms cold; setting false is a no-op).
            try
            {
#if TSB_PROFILING
                long tw = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                CameraManager.Instance?.Blur(false, 0.5f);
#if TSB_PROFILING
                double wms = (System.Diagnostics.Stopwatch.GetTimestamp() - tw) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                LogNote("timing", $"prewarm: CameraManager.Blur(false) in {wms:F1}ms");
#endif
            }
            catch (Exception ex) { LogError("prebuild-blur-warm", ex); }
            try
            {
                if (invCtrl is EFT.Player.PlayerInventoryController pic)
                {
#if TSB_PROFILING
                    long tw = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                    pic.SetNextProcessLocked(false);
#if TSB_PROFILING
                    double wms = (System.Diagnostics.Stopwatch.GetTimestamp() - tw) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    LogNote("timing", $"prewarm: SetNextProcessLocked warm in {wms:F1}ms");
#endif
                }
            }
            catch (Exception ex) { LogError("prebuild-lock-warm", ex); }
#if TSB_PROFILING
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _playerPrebuildStartTicks = t0;
#endif
            Il2CppSystem.Threading.Tasks.Task? task = null;
            try
            {
                task = ip.UpdateEquipment(equipment, sourceCtx, true, true);
                _playerPrebuildTask = task;
            }
            catch (Exception ex)
            {
                LogError("prebuild-start", ex);
                _prebuildActive = false;
                _playerPrebuildState = 4;
                _playerPrebuildPanelsReady = false;
                return;
            }
#if TSB_PROFILING
            _playerPrebuildFirstFrameMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
            bool completed = task == null;
            try { completed = task == null || task.IsCompleted; } catch { completed = true; }
#if TSB_PROFILING
            LogNote("timing", $"prebuild: player ItemsPanel.UpdateEquipment started (sync {_playerPrebuildFirstFrameMs:F1}ms, completed={completed})");
#endif
            if (completed) FinishPlayerPrebuild();
        }
        catch (Exception ex)
        {
            LogError("prebuild-tick", ex);
            _prebuildActive = false;
            _playerPrebuildState = 4;
        }
    }

    private static void RetryPlayerPrebuildRefs()
    {
        _playerPrebuildRetries++;
        if (_playerPrebuildRetries > 600)
        {
            _playerPrebuildState = 4;
            LogOnce("prebuild-skip", "prebuild: player refs unavailable; first open builds normally");
        }
    }

    private static void FinishPlayerPrebuild()
    {
        _prebuildActive = false;
        var task = _playerPrebuildTask;
        bool faulted = false;
#if TSB_PROFILING
        string faultMsg = string.Empty;
#endif
        try
        {
            if (task != null && task.IsFaulted)
            {
                faulted = true;
#if TSB_PROFILING
                try { faultMsg = task.Exception?.InnerException?.Message ?? task.Exception?.Message ?? string.Empty; } catch { }
#endif
            }
        }
        catch { }
        if (faulted)
        {
            _playerPrebuildState = 4;
            _playerPrebuildPanelsReady = false;
#if TSB_PROFILING
            double faultMs = _playerPrebuildStartTicks != 0
                ? (System.Diagnostics.Stopwatch.GetTimestamp() - _playerPrebuildStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
                : 0;
            LogOnce("prebuild-fault", $"prebuild: UpdateEquipment faulted after {faultMs:F0}ms: {faultMsg}");
#endif
            return;
        }
        bool eqOpen = false, contOpen = false;
        try
        {
            var ip = _itemsPanelRef;
            eqOpen = ip != null && ip._equipmentPanel != null && IsOpenEquipmentTab(ip._equipmentPanel);
            contOpen = ip != null && ip._containers != null && IsOpenContainersPanel(ip._containers);
        }
        catch { }
        _playerPrebuildState = 3;
        _playerPrebuildPanelsReady = eqOpen || contOpen;
        try
        {
            var ip = _itemsPanelRef;
            var qp = ip != null ? ip._quickUse : null;
            if (qp != null && qp.Pointer != IntPtr.Zero && qp.m_CachedPtr != IntPtr.Zero && qp.gameObject != null && qp.gameObject.activeSelf)
            {
                _quickShown = true;
                _quickKept = false;
            }
        }
        catch { }
#if TSB_PROFILING
        double ms = _playerPrebuildStartTicks != 0
            ? (System.Diagnostics.Stopwatch.GetTimestamp() - _playerPrebuildStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
            : 0;
        LogNote("timing", $"prebuild: player ItemsPanel.UpdateEquipment finished in {ms:F0}ms (sync {_playerPrebuildFirstFrameMs:F1}ms; equipment={eqOpen} containers={contOpen} quick={_quickShown}; deferred={DeferredItemViews.Count}/{DeferredSlotIcons.Count})");
#endif
    }

    [System.Diagnostics.Conditional("TSB_PROFILING")]
    internal static void NoteFirstOpenContext(ItemContext? itemContext)
    {
        if (_worldEnding || !_enabled || itemContext == null || itemContext.Pointer == IntPtr.Zero) return;
        try
        {
            LogOnce("first-open-ctx", $"prebuild: first open context {itemContext.GetType().Name} viewType={(int)itemContext.ViewType} (prebuild used Inventory={(int)EItemViewType.Inventory}, panelsReady={_playerPrebuildPanelsReady}, state={_playerPrebuildState})");
        }
        catch { }
    }

    internal static void BeginItemsPanelShowScope()
    {
        if (_worldEnding) return;
        _inItemsPanelShow = true;
        _inItemsPanelShowFrame = Time.frameCount;
    }

    internal static void EndItemsPanelShowScope()
    {
        _inItemsPanelShow = false;
    }

    private static ComplexStashPanel? FindCorpsePrewarmPanel()
    {
        try
        {
            var ip = _itemsPanelRef;
            var p = ip != null && ip.Pointer != IntPtr.Zero && ip.m_CachedPtr != IntPtr.Zero ? ip._complexStashPanel : null;
            if (p != null && p.Pointer != IntPtr.Zero && p.m_CachedPtr != IntPtr.Zero) return p;
            var found = UnityEngine.Resources.FindObjectsOfTypeAll<ComplexStashPanel>();
            if (found != null)
            {
                for (int i = 0; i < found.Length; i++)
                {
                    var c = found[i];
                    if (c == null || c.Pointer == IntPtr.Zero || c.m_CachedPtr == IntPtr.Zero) continue;
                    try
                    {
                        if (c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                    }
                    catch { continue; }
                    if (c._equipmentPanelSource == null || c._lootPanel == null) continue;
                    return c;
                }
            }
        }
        catch (Exception ex) { LogError("corpse-prewarm-find", ex); }
        return null;
    }

    private static void TickCorpsePrewarm()
    {
        if (!_corpsePrewarmPending) return;
        // Let the slot-view and layout prewarms finish first so heavy prewarm instantiations never stack.
        if (_gridPrewarmPending || _prewarmScheduled) return;
        int frame = Time.frameCount;
        if (frame < _corpsePrewarmNextFrame) return;
        try
        {
            if (_corpsePrewarmStep == 0 && _complexPanelKey != IntPtr.Zero) { _corpsePrewarmPending = false; return; }
            var p = _corpsePrewarmPanel;
            if (p == null || p.Pointer == IntPtr.Zero || p.m_CachedPtr == IntPtr.Zero)
            {
                p = FindCorpsePrewarmPanel();
                if (p == null)
                {
                    if (frame - _corpsePrewarmStartFrame > 1800) _corpsePrewarmPending = false;
                    _corpsePrewarmNextFrame = frame + 30;
                    return;
                }
                _corpsePrewarmPanel = p;
            }
            // Build/warm only while the inventory is not on screen: either never opened yet in this raid
            // (its hierarchy is inactive) or the kept raid screen is hidden off-canvas.
            bool hidden = _screenRef == null || _screenMoved || _screenKept;
            if (!hidden) return;
            if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) { _corpsePrewarmNextFrame = frame + 1; return; }

#if TSB_PROFILING
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            int step = _corpsePrewarmStep;
            switch (step)
            {
                case 0:
                {
                    if (p._equipmentPanel != null) { _corpsePrewarmPending = false; return; }
                    var src = p._equipmentPanelSource;
                    if (src == null || p._lootPanel == null || p._containersPanel == null || p._complexPanel == null)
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
                    break;
                }
                case 1:
                    try
                    {
                        var eq = _playerEquipmentRef;
                        if (eq == null)
                        {
                            var world = _worldRef;
                            if (world != null && world.Pointer != IntPtr.Zero && world.m_CachedPtr != IntPtr.Zero)
                            {
                                var player = world.MainPlayer;
                                if (player != null && player.Pointer != IntPtr.Zero) eq = player.Equipment;
                            }
                        }
                        if (eq != null)
                        {
                            var owner = ContainerExtensions.GetOwner(eq.Parent);
                            if (owner != null) { var unused = owner.ContainerName; }
                        }
                    }
                    catch (Exception ex) { LogError("corpse-warm-owner", ex); }
                    break;
                case 2:
                    try
                    {
                        var gridText = p._complexGridName;
                        if (gridText != null) gridText.text = LocalizationManager.Instance.LocalizedValue("LOOT");
                    }
                    catch (Exception ex) { LogError("corpse-warm-gridtext", ex); }
                    break;
                case 3:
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
                    catch (Exception ex) { LogError("corpse-warm-nametext", ex); }
                    break;
                case 4:
                    try { p.UI?.AddDisposable(new Action(() => { })); }
                    catch (Exception ex) { LogError("corpse-warm-adddisp", ex); }
#if TSB_PROFILING
                    LogNote("timing", $"prewarm: corpse step {step} in {(System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1}ms");
#endif
                    _corpsePrewarmPending = false;
                    _corpsePrewarmStep = 0;
                    LogInfo("prewarm: corpse EquipmentTab clone built ahead of first corpse open");
                    return;
                default:
                    _corpsePrewarmPending = false;
                    _corpsePrewarmStep = 0;
                    return;
            }
#if TSB_PROFILING
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("timing", $"prewarm: corpse step {step} in {ms:F1}ms");
#endif
            _corpsePrewarmStep++;
            _corpsePrewarmNextFrame = frame + 2;
        }
        catch (Exception ex)
        {
            LogError("corpse-prewarm", ex);
            _corpsePrewarmPending = false;
        }
    }

    internal static void NoteError(GuardFeature feature, Exception ex)
    {
        int idx = (int)feature;
        int n = ++FeatureErrorCounts[idx];
        if (n == ErrorTripThreshold)
        {
            FeatureTripped[idx] = true;
            if (!_worldEnding) _suspendResetPending = true;
        }
        _errorTotalSinceReset++;
        if (_errorTotalSinceReset == KeepSuspendErrorThreshold)
        {
            _keepSuspended = true;
            if (!_worldEnding) _suspendResetPending = true;
        }
#if TSB_PROFILING || TSB_DIAG
        LogOnce("err-" + feature, $"{feature} failed: {ex.GetType().Name}: {ex.Message}");
#endif
    }

    [System.Diagnostics.Conditional("TSB_PROFILING")]
    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogError(string context, Exception ex)
    {
#if TSB_PROFILING || TSB_DIAG
        LogOnce("err-" + context, $"{context} failed: {ex.GetType().Name}: {ex.Message}");
#endif
    }

#if TSB_PROFILING
    private static long _kcStart;
    private static long _kcStepStart;

    private static void KcBegin()
    {
        _kcStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _kcStepStart = _kcStart;
    }

    private static void KcMark(string step)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double ms = (now - _kcStepStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _kcStepStart = now;
        if (ms >= 0.15) LogNote("timing", $"keep-close: {step} in {ms:F2}ms f={Time.frameCount}");
    }

    private static void KcEnd()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double ms = (now - _kcStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (ms >= 0.25) LogNote("timing", $"keep-close: total in {ms:F2}ms f={Time.frameCount}");
    }
#endif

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
        if (!KeepReady || ErrorsTripped(GuardFeature.DecideKeep) || DynamicMapsCompat.NoRootKeepAlive || HealthyInventoryCompat.ScreenKeepDisabled || LiveGearPreviewCompat.ScreenKeepDisabled || LootRadiusCompat.DisableScreenKeep || controller == null || _screenKept || _screenKey == IntPtr.Zero) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepScreenClose) || !_keepThisClose || element == null || element.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.ItemsFakeClose) || element == null || element.Pointer == IntPtr.Zero) return false;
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
            if (!KeepReady || panel == null || panel.Pointer == IntPtr.Zero) return;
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
        if (_worldEnding || !KeepReady || ErrorsTripped(GuardFeature.TabSelection) || !isSelected || group == null || tab == null || tab.Pointer == IntPtr.Zero) return;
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
        if (_worldEnding || !KeepReady || ErrorsTripped(GuardFeature.TrySwitchTab) || screen == null || screen.Pointer == IntPtr.Zero) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.QuickInputClose) || node is not InventoryScreenQuickAccessPanel qp) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.QuickShowSkip) || qp == null || qp.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.QuickShowPost) || qp == null || qp.Pointer == IntPtr.Zero) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.QuickHideKeep) || qp == null || qp.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.QuickAnimHide) || qp == null || qp.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepHealthParamsClose) || element is not HealthParametersPanel hp) return false;
        try
        {
            if (!IsTrackedRaidScreenAlive()) return false;
            var ip = _itemsPanelRef;
            if (ip == null || ip._healthParametersPanel == null || ip._healthParametersPanel.Pointer != hp.Pointer) return false;
            if (!_healthParamsAlive || !IsAliveComp(hp)) { _healthParamsAlive = false; return false; }
            if (!_healthParamsMoved)
            {
                if (hp.gameObject.activeSelf)
                {
                    var tr = hp.transform;
                    _healthParamsHome = tr.localPosition;
                    tr.localPosition = _healthParamsHome + new Vector3(100000f, 0f, 0f);
                }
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepHealthParamsShow) || hp == null || hp.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.HealthParamsShowPost) || hp == null || hp.Pointer == IntPtr.Zero) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepHealthPanelClose) || HealthyInventoryCompat.Detected || element is not InventoryScreenHealthPanel hp) return false;
        try
        {
            if (!IsTrackedRaidScreenAlive()) return false;
            var ip = _itemsPanelRef;
            if (ip == null || ip._healthPanel == null || ip._healthPanel.Pointer != hp.Pointer) return false;
            if (!_healthPanelAlive || !IsAliveComp(hp)) { _healthPanelAlive = false; return false; }
            if (!_healthPanelMoved)
            {
                if (hp.gameObject.activeSelf)
                {
                    var tr = hp.transform;
                    _healthPanelHome = tr.localPosition;
                    tr.localPosition = _healthPanelHome + new Vector3(100000f, 0f, 0f);
                }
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepHealthPanelShow) || HealthyInventoryCompat.Detected || hp == null || hp.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.HealthPanelShowPost) || HealthyInventoryCompat.Detected || hp == null || hp.Pointer == IntPtr.Zero) return;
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

    /// <summary>
    /// InventoryScreen.Close prefix hook. When the close was marked keepable (<see cref="_keepThisClose"/>),
    /// hides the screen without tearing it down and skips the original Close.
    /// </summary>
    internal static bool TryKeepScreenOnClose(InventoryScreen? screen)
    {
        bool keep = _keepThisClose;
        _keepThisClose = false;
        if (_worldEnding || !KeepReady || ErrorsTripped(GuardFeature.KeepScreenClose) || DynamicMapsCompat.NoRootKeepAlive || HealthyInventoryCompat.ScreenKeepDisabled || LiveGearPreviewCompat.ScreenKeepDisabled || LootRadiusCompat.DisableScreenKeep || !keep || screen == null || screen.Pointer == IntPtr.Zero) return false;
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
            if (!KeepReady || ErrorsTripped(GuardFeature.FastShow) || DynamicMapsCompat.NoRootKeepAlive || HealthyInventoryCompat.ScreenKeepDisabled || LiveGearPreviewCompat.ScreenKeepDisabled || LootRadiusCompat.DisableScreenKeep || screen == null || screen.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepScreenClose) || !_screenKept || pointer == IntPtr.Zero || pointer != _screenKey) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepScreenHide) || DynamicMapsCompat.NoRootKeepAlive || uiScreen is not InventoryScreen screen) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepScreenShow) || DynamicMapsCompat.NoRootKeepAlive || uiScreen is not InventoryScreen screen) return false;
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
        if (!_enabled || !CompatGuard.Allows(CompatGuard.Feature.PrepareRepair) || gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) return false;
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
            int queued = QueueMissingItemViews(gv);
            LogNote("diag", $"prepare-repair f={Time.frameCount} grid=0x{gv.Pointer.ToInt64():X} queued={queued} ex={ex!.GetType().Name}: {ex.Message}");
            return true;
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
            if (ex is InvalidOperationException) return true;
            if (LooksLikeCollectionModified(ex.Message)) return true;
            var inner = ex.InnerException;
            for (int depth = 0; inner != null && depth < 4; depth++, inner = inner.InnerException)
            {
                if (inner is InvalidOperationException) return true;
                if (LooksLikeCollectionModified(inner.Message)) return true;
            }
        }
        catch { }
        return false;
    }

    private static bool LooksLikeCollectionModified(string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        return message!.IndexOf("Collection was modified", StringComparison.OrdinalIgnoreCase) >= 0
            && message.IndexOf("InvalidOperationException", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static int QueueMissingItemViews(GridView gv)
    {
        int queued = 0;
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
                if (DeferredItemViews.Count >= DeferredItemViewMaxQueue) break;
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
            LogError("prepare-repair-queue", ex);
        }
        return queued;
    }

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
        if (_worldEnding || !KeepReady || ErrorsTripped(GuardFeature.ItemsOpenRequest) || !inRaid || !_corpseHeld) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepContainersShow) || panel == null || panel.Pointer == IntPtr.Zero) return false;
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
                _corpsePrewarmPending = true;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepContainersClose) || panel == null || panel.Pointer == IntPtr.Zero) return false;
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
        if (!_enabled || !CompatGuard.Allows(CompatGuard.Feature.SlotPool) || panel == null || panel.Pointer == IntPtr.Zero) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.CorpseContainersKeep) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            var cp = _complexPanelRef;
            if (_complexPanelKey == IntPtr.Zero || cp == null || cp.Pointer != _complexPanelKey || !IsTrackedRaidScreenAlive()) return false;
            if (cp._containersPanel == null || cp._containersPanel.Pointer != panel.Pointer) return false;
            if (!panel.gameObject.activeSelf) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.SimpleShowSkip) || LootRadiusCompat.DisableSimpleStashTabKeep || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (!_simpleKeptForTabSwitch || !_simpleLootShown || !IsTrackedRaidScreenAlive()) return false;
            if (_simpleLootPanelKey == IntPtr.Zero || panel.Pointer != _simpleLootPanelKey) return false;
            _simpleKeptForTabSwitch = false;
            if (!panel.gameObject.activeSelf) return false;
            if (item == null || item.Pointer == IntPtr.Zero || item.Pointer != _simpleLootItemKey) return false;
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
            if (!KeepReady || ErrorsTripped(GuardFeature.SimpleShowPost) || panel == null || panel.Pointer == IntPtr.Zero) return;
            if (!IsTrackedRaidScreenAlive()) return;
            var ip = _itemsPanelRef;
            if (ip == null || ip._simpleStashPanel == null || ip._simpleStashPanel.Pointer != panel.Pointer) return;
            _simpleLootShown = true;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.SimpleCloseKeep) || panel == null || panel.Pointer == IntPtr.Zero) return false;
        try
        {
            if (_simpleLootPanelKey != IntPtr.Zero && panel.Pointer == _simpleLootPanelKey)
            {
                if (!LootRadiusCompat.DisableSimpleStashTabKeep && _inItemsPanelCloseDispose && IsTabSwitchKeepLoot() && _simpleLootShown && IsTrackedRaidScreenAlive()
                    && panel.gameObject.activeSelf)
                {
                    _simpleKeptForTabSwitch = true;
                    _simpleKeptFrame = Time.frameCount;
                    LogOnce("simple-tabswitch-keep", "loot: SimpleStashPanel.Close skipped across Gear/Health tab switch (kept visible)");
                    return true;
                }
                _simpleLootShown = false;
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
            if (!IsAliveTab(_corpseTab) || !ReferenceEquals(panel._equipmentPanel, _corpseTab)) return false;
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
            if (!KeepReady || ErrorsTripped(GuardFeature.ComplexShowEnter) || panel == null || panel.Pointer == IntPtr.Zero) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.FastComplexShow) || panel == null || panel.Pointer == IntPtr.Zero) return false;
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
            if (IsAliveTab(fieldTab) && !ReferenceEquals(fieldTab, tab)) { LogOnce("corpse-miss-field", "corpse: reuse miss (panel._equipmentPanel points to another tab)"); return false; }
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
            panel._containerNamePanel.SetActive(!ReferenceEquals(owner, inventoryController));
            panel._complexPanel.SetActive(true);
            EnterLootDeferScope();
            try
            {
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
            if (!KeepReady || ErrorsTripped(GuardFeature.ComplexShowPost) || panel == null || panel.Pointer == IntPtr.Zero) return;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.ComplexUnconfigureSkip) || panel == null || panel.Pointer == IntPtr.Zero) return false;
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
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepComplexClose) || panel == null || panel.Pointer == IntPtr.Zero) return false;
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

    // ---- Player EquipmentTab keep-alive (raid only) ----

    /// <summary>EquipmentTab.Show prefix hook. Returns true when the original Show was skipped.</summary>
    internal static bool TrySkipPlayerEquipmentShow(EquipmentTab? tab, ItemContext? equipmentContext, InventoryEquipment? equipment, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        _tabShowSkipped = false;
        if (_worldEnding) return false;
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepEquipmentShow) || tab == null || tab.Pointer == IntPtr.Zero) return false;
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

            if (_prebuildActive && _playerPrebuildState == 2 && _prebuildEquipmentCtxKey == IntPtr.Zero
                && equipmentContext != null && equipmentContext.Pointer != IntPtr.Zero)
                _prebuildEquipmentCtxKey = equipmentContext.Pointer;
            bool prebuildCtx = _playerPrebuildInterrupted && equipmentContext != null && equipmentContext.Pointer != IntPtr.Zero
                && equipmentContext.Pointer == _prebuildEquipmentCtxKey;
            if (!prebuildCtx)
            {
                if (equipment != null) tab._equipment = equipment;
                if (inventoryController != null) tab._inventoryController = inventoryController;
                ApplyEquipmentRefs(tab, equipmentContext, inventoryController, skills, insurance);
            }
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
            NoteError(GuardFeature.KeepEquipmentShow, ex);
            return false;
        }
    }

    internal static void OnEquipmentShowFinished(EquipmentTab? tab)
    {
        if (_worldEnding) return;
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
            LogError("equipment-show-postfix", ex);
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
            LogError("equipment-offcanvas", ex);
            return false;
        }
    }

    /// <summary>EquipmentTab.Hide prefix hook. Keeps the player's tab alive across inventory closes and tab switches.</summary>
    internal static bool TrySkipPlayerEquipmentHide(EquipmentTab? tab)
    {
        if (_worldEnding) return false;
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepEquipmentHide) || tab == null || tab.Pointer == IntPtr.Zero) return false;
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
            NoteError(GuardFeature.KeepEquipmentHide, ex);
            return false;
        }
    }

    /// <summary>UIElement.Close prefix hook. Keeps the player's EquipmentTab alive across inventory closes and tab switches.</summary>
    internal static bool TrySkipPlayerEquipmentClose(UIElement? element)
    {
        if (_worldEnding) return false;
        if (!KeepReady || ErrorsTripped(GuardFeature.KeepEquipmentClose) || element == null || _playerEquipmentTabKey == IntPtr.Zero) return false;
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
            NoteError(GuardFeature.KeepEquipmentClose, ex);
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
        if (_worldEnding) return;
        if (!_enabled || !CompatGuard.Allows(CompatGuard.Feature.SlotPool) || panel == null) return;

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
                    if (IsAlive(view)) MarkFree(view, panelKey, key, true);
                }
                dict.Clear();
            }

            var dogtag = panel._dogtagSlotView;
            if (dogtag != null)
            {
                if (IsAlive(dogtag)) MarkFree(dogtag, panelKey, EquipmentSlot.Dogtag, true);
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
        if (_worldEnding) return false;
        if (!_enabled || !CompatGuard.Allows(CompatGuard.Feature.SlotPool) || panel == null || panel.Pointer == IntPtr.Zero || _forceNewInstantiate > 0) return false;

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

            // Show expects a freshly closed view. Detached views are normally closed on an idle frame
            // before they are reused (TickPendingClose); if reuse happens first, close it here instead.
            if (best.NeedsClose || cached._isOpen)
            {
                best.NeedsClose = false;
                CloseQuietly(cached);
            }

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
        if (_worldEnding) return;
        if (!_enabled || !CompatGuard.Allows(CompatGuard.Feature.SlotPool) || panel == null || panel.Pointer == IntPtr.Zero || view == null || !IsAlive(view)) return;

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
            entry.NeedsClose = false;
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
        if (_worldEnding) return;
        if (!_enabled || !CompatGuard.Allows(CompatGuard.Feature.SlotPool) || panel == null) return;
        try
        {
            var dict = panel._slotViews;
            if (dict == null || !dict.TryGetValue(EquipmentSlot.Pockets, out var view) || view == null) return;
            FixPocketsOrder(view);
        }
        catch (Exception ex)
        {
            LogError("fix-pockets-after-show", ex);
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
            LogError("fix-pockets-order", ex);
        }
    }

    private static bool MarkFree(SlotView view, IntPtr panelKey, EquipmentSlot slot, bool needsClose)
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
        entry.NeedsClose = needsClose;
        if (needsClose)
        {
            PendingClose.Enqueue(key);
            _pendingCloseDelayFrames = PendingCloseDelayFrames;
        }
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
                MarkFree(view, panel.Pointer, next, false);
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

    // ---- GeneratedGridsView GridView clone pooling ----

    private static void ClearGridViewPool(bool destroy)
    {
        if (destroy)
        {
            foreach (var list in GridViewPool.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var gv = list[i];
                    try { if (gv != null && gv.Pointer != IntPtr.Zero && gv.m_CachedPtr != IntPtr.Zero) UnityEngine.Object.Destroy(gv.gameObject); } catch { }
                }
            }
        }
        GridViewPool.Clear();
        GridViewTemplates.Clear();
    }

    internal static void EnableGridViewPool(bool enabled)
    {
        _gridViewPoolOk = enabled;
    }

    /// <summary>GeneratedGridsView.&lt;Show&gt;b__1_0 prefix hook: reuse a pooled GridView clone for the
    /// same _gridViewTemplate instead of Object.Instantiate on every container Show.</summary>
    internal static bool TryTakePooledGridView(GeneratedGridsView? owner, ref GridView result)
    {
        if (_worldEnding) return false;
        if (!_enabled || !_gridViewPoolOk || !CompatGuard.Allows(CompatGuard.Feature.GridViewPool) || owner == null || owner.Pointer == IntPtr.Zero) return false;
        try
        {
            var template = owner._gridViewTemplate;
            if (template == null || template.Pointer == IntPtr.Zero || template.m_CachedPtr == IntPtr.Zero) return false;
            IntPtr key = template.Pointer;
            if (!GridViewPool.TryGetValue(key, out var list)) return false;
            while (list.Count > 0)
            {
                int last = list.Count - 1;
                var gv = list[last];
                list.RemoveAt(last);
                if (gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) continue;
                try { gv.transform.SetParent(owner.transform, false); }
                catch (Exception ex) { LogError("gv-pool-parent", ex); continue; }
                if (GridViewTemplates.Count > 512) GridViewTemplates.Clear();
                GridViewTemplates[gv.Pointer] = key;
                result = gv;
                LogOnce("gv-pool-reuse", "grid-pool: reused pooled GridView clone instead of Instantiate");
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            LogError("gv-pool-take", ex);
            return false;
        }
    }

    /// <summary>GeneratedGridsView.&lt;Show&gt;b__1_0 postfix hook: remember which template a freshly
    /// instantiated GridView clone came from so it can be recycled once the grids view is parked.</summary>
    internal static void RememberGridViewTemplate(GeneratedGridsView? owner, GridView? created)
    {
        if (_worldEnding) return;
        if (!_enabled || !_gridViewPoolOk || !CompatGuard.Allows(CompatGuard.Feature.GridViewPool) || owner == null || created == null || created.Pointer == IntPtr.Zero) return;
        try
        {
            var template = owner._gridViewTemplate;
            if (template == null || template.Pointer == IntPtr.Zero) return;
            if (GridViewTemplates.Count > 512) GridViewTemplates.Clear();
            GridViewTemplates[created.Pointer] = template.Pointer;
        }
        catch (Exception ex)
        {
            LogError("gv-pool-remember", ex);
        }
    }

    private static bool TryPoolGridView(GridView? gv)
    {
        if (_worldEnding) return false;
        if (!_enabled || !_gridViewPoolOk || !CompatGuard.Allows(CompatGuard.Feature.GridViewPool) || gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) return false;
        if (!GridViewTemplates.TryGetValue(gv.Pointer, out var key)) return false;
        GridViewTemplates.Remove(gv.Pointer);
        int total = 0;
        foreach (var pair in GridViewPool) total += pair.Value.Count;
        if (total >= GridViewPoolMaxTotal) return false;
        if (!GridViewPool.TryGetValue(key, out var list))
        {
            list = new List<GridView>();
            GridViewPool[key] = list;
        }
        if (list.Count >= GridViewPoolMaxPerTemplate) return false;
        try { gv.transform.SetParent(null, false); }
        catch { return false; }
        list.Add(gv);
        LogOnce("gv-pool-recycle", "grid-pool: recycled GridView clone into pool");
        return true;
    }

    // ---- Deferred grid item-view creation (heavy corpse grids) ----

    internal static void EnableGridDeferral(bool enabled)
    {
        _gridDeferOk = enabled;
    }

    internal static void EnableSlotDeferral(bool enabled)
    {
        _slotDeferOk = enabled;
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
        bool deferAllowed = (_gridDeferOk && CompatGuard.Allows(CompatGuard.Feature.GridDeferral))
            || (_slotDeferOk && CompatGuard.Allows(CompatGuard.Feature.SlotDeferral));
        if (!_enabled || !deferAllowed || !IsTrackedRaidScreenAlive() || _simpleShowDeferArmed)
        {
            if (_enabled) LogOnce("simple-defer-skip", $"loot: defer scope not entered (grid={_gridDeferOk} slot={_slotDeferOk} compat={CompatGuard.DescribeBlocked()} screen={IsTrackedRaidScreenAlive()} armed={_simpleShowDeferArmed})");
            return;
        }
        _simpleShowDeferArmed = true;
        EnterLootDeferScope();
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
        bool deferAllowed = (_gridDeferOk && CompatGuard.Allows(CompatGuard.Feature.GridDeferral))
            || (_slotDeferOk && CompatGuard.Allows(CompatGuard.Feature.SlotDeferral));
        if (!_enabled || !deferAllowed || (!IsTrackedRaidScreenAlive() && !_prebuildActive) || _containersShowDeferArmed) return;
        _containersShowDeferArmed = true;
        EnterLootDeferScope();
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
        bool deferAllowed = (_gridDeferOk && CompatGuard.Allows(CompatGuard.Feature.GridDeferral))
            || (_slotDeferOk && CompatGuard.Allows(CompatGuard.Feature.SlotDeferral));
        if (!_enabled || !deferAllowed || (!IsTrackedRaidScreenAlive() && !_prebuildActive) || _equipmentShowDeferArmed) return;
        _equipmentShowDeferArmed = true;
        EnterLootDeferScope();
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
        if (!_enabled || !_gridDeferOk || !CompatGuard.Allows(CompatGuard.Feature.GridDeferral) || gv == null || gv.Pointer == IntPtr.Zero) return;
        try
        {
            CancelDeferredItemViewsForGrid(gv.Pointer);
            // LootRadius's fake ReferenceGrid builds its nearby-item views synchronously so the mod's
            // live AddItemView/RemoveItemView updates never race TSB's deferred queue; deferral stays
            // enabled for all normal grids.
            if (LootRadiusCompat.IsFakeGrid(grid)) return;
            if (_lootDeferScope <= 0) return;
            // Note: SimpleStashPanel container grids (crates/bags/medbags) report magnify=true (their
            // SearchableItemView has a GridViewMagnifier); deferral is safe there too — the deferred
            // GridView.CreateItemView call is the same path EFT uses for items added to an open grid.
            var coll = grid?.ItemCollection;
            int count = 0;
            try { if (coll != null) count = coll.Count; } catch { }
            if (count <= 0) return;
            int immediate = Math.Min(count, Math.Max(0, _lootDeferImmediateLeft));
            if (immediate >= count)
            {
                // Whole grid fits in the per-open in-frame budget: nothing deferred for this grid.
                _lootDeferImmediateLeft -= count;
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
        if (!_enabled || !_gridDeferOk || !CompatGuard.Allows(CompatGuard.Feature.GridDeferral) || gv == null || item == null) return false;
        try
        {
            if (_deferWindowGridKey == IntPtr.Zero || gv.Pointer != _deferWindowGridKey) return false;
            if (_deferImmediateLeft > 0)
            {
                _deferImmediateLeft--;
                return false;
            }
            if (DeferredItemViews.Count >= DeferredItemViewMaxQueue) return false;
            DeferredItemViews.Add(new DeferredItemView
            {
                GridKey = gv.Pointer,
                Grid = gv,
                Item = item,
                ItemUiContext = itemUiContext!,
                ItemOwner = itemOwner!,
            });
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
            for (int i = DeferredItemViews.Count - 1; i >= 0; i--)
                if (DeferredItemViews[i].GridKey == gridKey) DeferredItemViews.RemoveAt(i);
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
        if (!_enabled || !_slotDeferOk || !CompatGuard.Allows(CompatGuard.Feature.SlotDeferral) || _deferSlotCreating || slotView == null || item == null) return false;
        if (slotView.Pointer == IntPtr.Zero || item.Pointer == IntPtr.Zero) return false;
        try
        {
            if (_lootDeferScope <= 0) return false;
            var type = slotView.GetType();
            if (type != typeof(SlotView) && type != typeof(SearchableSlotView)) return false;
            if (DeferredSlotIcons.Count >= DeferredSlotIconMaxQueue) return false;
            DeferredSlotIcons.Add(new DeferredSlotItemView
            {
                SlotView = slotView,
                Item = item,
                ItemOwner = itemOwner!,
            });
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
            if (removed > 0) LogOnce("defer-slot-cancelled", $"defer: SlotView.Close cancelled {removed} pending slot icon(s) before creation");
        }
        catch (Exception ex) { LogError("defer-slot-cancel", ex); }
    }

    internal static void ClearDeferredItemViews()
    {
        if (DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0)
            LogOnce("defer-clear-dropped", $"defer: clear dropped pending views={DeferredItemViews.Count} slotIcons={DeferredSlotIcons.Count}");
        DeferredItemViews.Clear();
        DeferredSlotIcons.Clear();
        _deferWindowGridKey = IntPtr.Zero;
        _deferWindowFrame = 0;
        _deferImmediateLeft = 0;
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
        e.Grid.CreateItemView(e.Item, loc, e.ItemUiContext, e.ItemOwner);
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
            if (!preOpenParkedFrame && Time.unscaledDeltaTime * 1000.0 > DeferredItemViewQuietMs) return;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            // Slot icons first (equipment/container icons), then deferred grid item views (backpack first),
            // then kills of item views parked during an urgent held-corpse teardown.
            while (DeferredSlotIcons.Count > 0)
            {
                var e = DeferredSlotIcons[0];
                DeferredSlotIcons.RemoveAt(0);
                try { CreateDeferredSlotIcon(ref e); }
                catch (Exception ex) { LogError("deferred-slot-create", ex); }
                double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (elapsed >= _deferredItemViewBudgetMs) return;
            }
            while (DeferredItemViews.Count > 0)
            {
                int last = DeferredItemViews.Count - 1;
                var e = DeferredItemViews[last];
                DeferredItemViews.RemoveAt(last);
                try { CreateDeferredItemView(ref e); }
                catch (Exception ex) { LogError("deferred-create", ex); }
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

    // ---- Urgent teardown parking (cheap detach now, ItemView.Kill on following quiet frames) ----

    private static void ClearParkedKills()
    {
        for (int i = 0; i < ParkedKills.Count; i++)
        {
            var iv = ParkedKills[i];
            try { if (iv != null && iv.Pointer != IntPtr.Zero && iv.m_CachedPtr != IntPtr.Zero) iv.Kill(); } catch { }
        }
        ParkedKills.Clear();
        try
        {
            if (_parkRoot != null && _parkRoot.Pointer != IntPtr.Zero && _parkRoot.m_CachedPtr != IntPtr.Zero)
                UnityEngine.Object.Destroy(_parkRoot);
        }
        catch { }
        _parkRoot = null;
    }

    private static GameObject? EnsureParkRoot()
    {
        if (_parkRoot != null && _parkRoot.Pointer != IntPtr.Zero && _parkRoot.m_CachedPtr != IntPtr.Zero) return _parkRoot;
        try
        {
            var go = new GameObject("TSB_ParkedItemViews");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.SetActive(false);
            _parkRoot = go;
            return go;
        }
        catch (Exception ex)
        {
            LogError("park-root", ex);
            return null;
        }
    }

    private static bool ParkItemView(ItemView? iv)
    {
        if (iv == null || iv.Pointer == IntPtr.Zero || iv.m_CachedPtr == IntPtr.Zero) return false;
        try
        {
            var go = iv.gameObject;
            if (go == null || go.Pointer == IntPtr.Zero || go.m_CachedPtr == IntPtr.Zero) return false;
            if (go.activeSelf) go.SetActive(false);
            var root = EnsureParkRoot();
            if (root != null) iv.transform.SetParent(root.transform, false);
            ParkedKills.Add(iv);
            return true;
        }
        catch (Exception ex)
        {
            LogError("park-itemview", ex);
            return false;
        }
    }

    /// <summary>
    /// Urgent-mode variant of StagePendingViewClose: instead of killing grid item views within the frame
    /// budget, parks every item view (deactivate + detach from the grid, cheap) so the grid/slot view can be
    /// closed and reused by the next corpse immediately; ItemView.Kill runs later on quiet frames.
    /// Returns true while item views remain in the grids (budget used up before all could be parked).
    /// </summary>
    private static bool ParkPendingViewClose(SlotView view, double budgetMs)
    {
        try
        {
            if (view is not SearchableSlotView ssv) return false;
            var siv = ssv._searchableItemView;
            if (siv == null || siv.Pointer == IntPtr.Zero) return false;
            var grids = siv._containedGridsView;
            if (grids == null || grids.Pointer == IntPtr.Zero) return false;
            var gvs = grids.GridViews;
            if (gvs == null) return false;

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < gvs.Length; i++)
            {
                var gv = gvs[i];
                if (gv == null || gv.Pointer == IntPtr.Zero) continue;
                var dict = gv.ItemViews;
                if (dict == null || dict.Count == 0) continue;
                var keys = new List<string>(dict.Count);
                foreach (var pair in dict) keys.Add(pair.Key);
                for (int k = 0; k < keys.Count; k++)
                {
                    string id = keys[k];
                    if (!dict.TryGetValue(id, out var iv)) continue;
                    dict.Remove(id);
                    ParkItemView(iv);
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= budgetMs)
                    {
                        int remaining = 0;
                        for (int j = i; j < gvs.Length; j++)
                        {
                            var g2 = gvs[j];
                            if (g2 == null || g2.Pointer == IntPtr.Zero) continue;
                            var d2 = g2.ItemViews;
                            if (d2 != null) remaining += d2.Count;
                        }
                        if (remaining > 0) return true;
                        if (dict.Count > 0) return true;
                    }
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            LogError("park-pending", ex);
            return false;
        }
    }

    /// <summary>
    /// Creates every queued deferred item/slot view synchronously (used before the corpse is held closed or
    /// reused so the kept UI is complete; normally the queues are already empty by then).
    /// </summary>
    private static void FlushDeferredItemViews()
    {
        if (DeferredItemViews.Count == 0 && DeferredSlotIcons.Count == 0) return;
        try
        {
            while (DeferredItemViews.Count > 0)
            {
                int last = DeferredItemViews.Count - 1;
                var e = DeferredItemViews[last];
                DeferredItemViews.RemoveAt(last);
                try { CreateDeferredItemView(ref e); }
                catch (Exception ex) { LogError("deferred-flush", ex); }
            }
            while (DeferredSlotIcons.Count > 0)
            {
                var e = DeferredSlotIcons[0];
                DeferredSlotIcons.RemoveAt(0);
                try { CreateDeferredSlotIcon(ref e); }
                catch (Exception ex) { LogError("deferred-flush-slot", ex); }
            }
        }
        catch (Exception ex)
        {
            LogError("deferred-flush-outer", ex);
        }
    }

    // ---- ContainedGridsView pooling (SearchableItemView grid layouts) ----

    private static void ClearGridPool(bool destroy)
    {
        if (destroy)
        {
            foreach (var list in GridPool.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    try { if (v != null && v.Pointer != IntPtr.Zero && v.m_CachedPtr != IntPtr.Zero) UnityEngine.Object.Destroy(v.gameObject); } catch { }
                }
            }
        }
        GridPool.Clear();
        GridKeys.Clear();
    }

    private static string? ComputeGridPoolKey(Item? item, ContainedGridsView? template)
    {
        try
        {
            if (item != null)
            {
                // Same lookup as ContainedGridsView.CreateGrids: the prefab is chosen by the item's
                // GridLayoutComponent template layout name ("UI/Rig Layouts/<LayoutName>").
                GridLayoutComponent? glc = null;
                try { glc = item.GetItemComponent<GridLayoutComponent>(); } catch (Exception ex) { LogError("grid-key-comp", ex); return null; }
                if (glc != null && glc.Template != null)
                {
                    string name = glc.Template.LayoutName;
                    if (!string.IsNullOrEmpty(name)) return "L:" + name;
                }
            }
            if (template != null && template.Pointer != IntPtr.Zero)
                return "T:" + template.Pointer.ToInt64().ToString("X");
        }
        catch (Exception ex)
        {
            LogError("grid-key", ex);
        }
        return null;
    }

    private static bool AddGridToPool(string key, ContainedGridsView view)
    {
        int total = 0;
        foreach (var pair in GridPool) total += pair.Value.Count;
        if (total >= GridPoolMaxTotal) return false;
        if (!GridPool.TryGetValue(key, out var list))
        {
            list = new List<ContainedGridsView>();
            GridPool[key] = list;
        }
        if (list.Count >= GridPoolMaxPerKey) return false;
        list.Add(view);
        return true;
    }

    private static bool TryTakePooledGrid(string key, out ContainedGridsView view)
    {
        view = null!;
        if (!GridPool.TryGetValue(key, out var list)) return false;
        while (list.Count > 0)
        {
            int last = list.Count - 1;
            var candidate = list[last];
            list.RemoveAt(last);
            if (candidate == null || candidate.Pointer == IntPtr.Zero || candidate.m_CachedPtr == IntPtr.Zero) continue;
            view = candidate;
            return true;
        }
        return false;
    }

    /// <summary>ContainedGridsView.CreateGrids prefix hook: reuse a pooled layout instance for the same
    /// layout template instead of Object.Instantiate (~1.4 ms per call, ~7.6 ms first open).</summary>
    internal static void EnableGridPool(bool enabled)
    {
        _gridPoolOk = enabled;
    }

    internal static bool TryTakePooledGridForCreateGrids(Item? item, ContainedGridsView? template, ref ContainedGridsView result, out string? state)
    {
        state = null;
        if (_worldEnding) return false;
        if (!_enabled || !_gridPoolOk || !CompatGuard.Allows(CompatGuard.Feature.GridPool)) return false;
        try
        {
            string? key = ComputeGridPoolKey(item, template);
            if (key == null) return false;
            if (TryTakePooledGrid(key, out var pooled))
            {
                result = pooled;
                state = "P";
                GridKeys[pooled.Pointer] = key; // keep the view recyclable after this Show
                LogOnce("grid-pool-reuse", $"grid-pool: reused ContainedGridsView ({key}) instead of Instantiate");
                return true; // skip original
            }
            state = "K" + key;
        }
        catch (Exception ex)
        {
            LogError("grid-pool-take", ex);
            state = null;
        }
        return false;
    }

    internal static void RememberCreatedGrids(ContainedGridsView? result, string? state)
    {
        if (_worldEnding) return;
        if (!_enabled || !_gridPoolOk || !CompatGuard.Allows(CompatGuard.Feature.GridPool) || result == null || result.Pointer == IntPtr.Zero || state == null) return;
        if (state.Length < 2 || state[0] != 'K') return;
        try
        {
            if (GridKeys.Count > 256) GridKeys.Clear();
            GridKeys[result.Pointer] = state.Substring(1);
        }
        catch (Exception ex) { LogError("grid-pool-remember", ex); }
    }

    /// <summary>SearchableItemView Show cleanup lambda prefix: normally UIElement.Close(oldGrids) +
    /// Object.Destroy(oldGrids). Park the view in the pool instead and skip the destroy.</summary>
    internal static bool TryRecycleGridsForCleanup(SearchableItemView.__c__DisplayClass12_0? display)
    {
        if (_worldEnding) return false;
        if (!_enabled || !_gridPoolOk || !CompatGuard.Allows(CompatGuard.Feature.GridPool) || display == null) return false;
        try
        {
            var grids = display.containedGridsView;
            if (grids == null || grids.Pointer == IntPtr.Zero || grids.m_CachedPtr == IntPtr.Zero) return false;
            if (!GridKeys.TryGetValue(grids.Pointer, out var key)) return false;
            GridKeys.Remove(grids.Pointer);

            var owner = display.__4__this;
            // Make sure child grid/slot views are fully closed (releases their item views & subscriptions)
            // before parking the layout; both Close() implementations are idempotent.
            try
            {
                var gvs = grids.GridViews;
                if (gvs != null)
                {
                    bool generated = grids is GeneratedGridsView;
                    for (int i = 0; i < gvs.Length; i++)
                    {
                        var gv = gvs[i];
                        if (gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) continue;
                        if (gv.Grid != null) gv.Close();
                        // GeneratedGridsView.Show instantiates a fresh clone of _gridViewTemplate for every
                        // grid on each Show; park the closed clone in the GridView pool instead of leaving
                        // it under the pooled grids view.
                        if (generated) TryPoolGridView(gv);
                    }
                }
                var svs = grids.SlotViews;
                if (svs != null)
                {
                    for (int i = 0; i < svs.Length; i++)
                    {
                        var sv = svs[i];
                        if (sv != null && sv.Pointer != IntPtr.Zero && sv.m_CachedPtr != IntPtr.Zero && sv._isOpen) sv.Close();
                    }
                }
            }
            catch (Exception ex) { LogError("grid-pool-children", ex); }
            try { if (grids.UI != null) grids.UI.Dispose(); } catch (Exception ex) { LogError("grid-pool-ui", ex); }
            try { if (grids.gameObject.activeSelf) grids.gameObject.SetActive(false); } catch (Exception ex) { LogError("grid-pool-off", ex); }
            try { grids.transform.SetParent(null, false); } catch (Exception ex) { LogError("grid-pool-parent", ex); }
            if (owner != null)
            {
                try { owner._containedGridsView = null!; } catch { }
            }
            if (AddGridToPool(key, grids))
            {
                LogOnce("grid-pool-recycle", $"grid-pool: recycled ContainedGridsView (keys={GridKeys.Count})");
            }
            else
            {
                try { UnityEngine.Object.Destroy(grids.gameObject); } catch { }
            }
            return true; // skip vanilla Close + Destroy
        }
        catch (Exception ex)
        {
            LogError("grid-pool-cleanup", ex);
            return false;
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

#if TSB_PROFILING
    private static bool _profilingActive;

    internal static void SetProfilingActive(bool active)
    {
        _profilingActive = active;
    }

    internal static bool ProfilingActive => _profilingActive;
#endif

    [System.Diagnostics.Conditional("TSB_PROFILING")]
    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogNote(string context, string message)
    {
#if TSB_PROFILING || TSB_DIAG
#if TSB_PROFILING
        if (!_profilingActive) return;
#endif
        _log?.LogInfo($"[Tushonka-Stutter-Begone] {context}: {message}");
#endif
    }

    [System.Diagnostics.Conditional("TSB_PROFILING")]
    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogInfo(string message)
    {
#if TSB_PROFILING || TSB_DIAG
#if TSB_PROFILING
        if (!_profilingActive) return;
#endif
        _log?.LogInfo($"[Tushonka-Stutter-Begone] {message}");
#endif
    }

    [System.Diagnostics.Conditional("TSB_PROFILING")]
    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogOnce(string key, string message)
    {
#if TSB_PROFILING || TSB_DIAG
#if TSB_PROFILING
        if (!_profilingActive) return;
#endif
        if (Logged.Add(key)) _log?.LogWarning($"[Tushonka-Stutter-Begone] {message}");
#endif
    }
}
