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
/// ContainersPoolRuntime — shared state, feature gates, raid lifecycle/reset, error accounting and
/// logging for TSB's inventory/container/corpse runtime (partial class; feature modules live in
/// ContainersPoolRuntime.*.cs). Core optimizations:
///  1. A shared pool of SlotViews (per equipment slot) reused across panel instances, so loot and
///     corpse panels never have to Object.Instantiate (~6 ms each) new slot views.
///  2. In raid, the player's own ContainersPanel is kept alive across inventory closes: its Show
///     rebuild and Close teardown are skipped (panel is only re-activated / hidden). Lobby, trader
///     and hideout inventory screens are never affected.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private const int PrewarmDelayFrames = 3;
    private const int PrewarmSearchLimitFrames = 300;
    // Shared cap-agnostic quiet-frame gate (QuietFrameGate.cs). The raid deploy countdown is a hidden
    // window, so prewarm and deploy-generated background work may ignore the quiet check until it ends.
    private const double DeployWindowSeconds = 10.0;
    private static readonly QuietFrameGate QuietGate = new();
    private static bool _deployWindowActive;
    private static double _deployWindowElapsed;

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
    private static bool _deferCreatingGridItemView;
    private const int DeferredSlotIconMaxQueue = 64;
    // Independent optional hook gate for the RenderStack inventory/UI blur suppression.
    private static bool _uiBlurSuppressOk;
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
        TasksShow, TasksShowPost, TasksClose,
        TasksListVirtual,
    }
    private const int GuardFeatureCount = (int)GuardFeature.TasksListVirtual + 1;
    private static readonly int[] FeatureErrorCounts = new int[GuardFeatureCount];
    private static readonly bool[] FeatureTripped = new bool[GuardFeatureCount];
    private static int _errorTotalSinceReset;
    private static bool _keepSuspended;
    private static bool _suspendResetPending;
    // True during raid-world cleanup/teardown (OnWorldEnding, world-start reset, liveness watchdog,
    // circuit-breaker/compat reset) until the next world start (or Initialize): while true every TSB
    // keep/intercept hook bails so EFT's vanilla teardown/close paths run, and Tick does not
    // prewarm/track anything outside a raid world.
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

    // Raid keep-alive state (player's own inventory only).
    private static IntPtr _playerInventoryControllerKey;
    private static IntPtr _playerEquipmentKey;
    private static InventoryEquipment? _playerEquipmentRef;
    private static IntPtr _playerPanelKey;
    private static ContainersPanel? _playerPanelRef;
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
    private static bool _simpleLootIsFakeStash;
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

    // Independently gated feature groups (Tasks keep/virtual list, UI blur suppression) verify their own
    // hook sets in Plugin.cs; they stay available even if an unrelated core keep hook failed to apply.
    private const TsbFeature IndependentFeatureMask =
        TsbFeature.KeepTasks | TsbFeature.VirtualTasksList | TsbFeature.DisableUiBlur;

    // Per-feature readiness: master switch, fail-closed keep hook gate (core keep/prewarm features only),
    // circuit-breaker suspension and the compatibility fold mask (CompatGuard.Allows includes active
    // compat-shim fold features).
    private static bool FeatureAllowed(TsbFeature feature)
        => _enabled
            && (_keepHooksOk || (feature & ~IndependentFeatureMask) == 0)
            && !_keepSuspended
            && CompatGuard.Allows(feature);

    private static bool TabSwitchKeepAllowed
        => FeatureAllowed(TsbFeature.KeepPanels) || FeatureAllowed(TsbFeature.KeepHealth) || FeatureAllowed(TsbFeature.KeepCorpse);

    // Screen keep / fast-show skips InventoryScreen.Show(full)/UpdateEquipment and therefore relies on the
    // kept player panels and health panels being active too. Quick Use bar keep normally must also be
    // active, except when verified UIFixes handles the bar itself (KeepQuickAccess folded). Folding any
    // other required feature disables screen keep as well; HUD, corpse, quest-warning and pool/deferral
    // features stay independent.
    private static bool ScreenKeepAllowed
        => FeatureAllowed(TsbFeature.KeepScreen) && FeatureAllowed(TsbFeature.KeepPanels)
            && FeatureAllowed(TsbFeature.KeepHealth)
            && (FeatureAllowed(TsbFeature.KeepQuickAccess) || UIFixesCompat.HandlesQuickAccess);

    // Screen warm / player prebuild still work when only the Quick Use bar or health-panel keep is folded
    // (e.g. UIFixes folds quick-access keep): their Shows simply run vanilla during prebuild.
    private static bool PrewarmScreenAllowed
        => FeatureAllowed(TsbFeature.Prewarm) && FeatureAllowed(TsbFeature.KeepScreen) && FeatureAllowed(TsbFeature.KeepPanels);

    // Background work (deferred views, deferred teardown, prewarm) runs only on frames that are quiet
    // relative to the observed frame baseline, or anywhere inside the hidden deploy countdown window.
    private static bool BackgroundQuiet => _deployWindowActive || QuietGate.IsQuiet;

    private static void StartDeployWindow()
    {
        _deployWindowActive = true;
        _deployWindowElapsed = 0.0;
#if TSB_DIAG
        _diagDeployStartFrame = Time.frameCount;
        _diagDeployEndFrame = 0;
        _diagDeployEndReason = "";
        LogNote("deploy", $"window start f={Time.frameCount}");
#endif
    }

    private static void EndDeployWindow(string reason)
    {
        if (!_deployWindowActive) return;
        _deployWindowActive = false;
#if TSB_DIAG
        _diagDeployEndFrame = Time.frameCount;
        _diagDeployEndReason = reason;
        LogNote("deploy", $"window end f={Time.frameCount} reason={reason} elapsed={_deployWindowElapsed:F2}s slots={_diagSlotsDoneFrame} grid={_diagGridDoneFrame} layout={_diagLayoutDoneFrame} screen={_diagScreenWarmDoneFrame} prebuild={_diagPrebuildDoneFrame} warning={_diagWarningDoneFrame} corpse={_diagCorpseDoneFrame}");
#endif
    }

    internal static bool HudKeepAllowed => FeatureAllowed(TsbFeature.KeepHud);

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
            if (_playerEquipmentTabKey != IntPtr.Zero && !IsAliveTab(_playerEquipmentTabRef))
            {
                LogNote("keep-alive", "state sweep: tracked player EquipmentTab is dead");
                _playerEquipmentTabAlive = false;
                _playerEquipmentTabKey = IntPtr.Zero;
                _playerEquipmentTabRef = null;
                _equipTabMoved = false;
                _equipTabHomeLocalPos = default;
            }
            if (_playerPanelKey != IntPtr.Zero && !IsAliveComp(_playerPanelRef))
            {
                LogNote("keep-alive", "state sweep: tracked player ContainersPanel is dead -> clear");
                _playerPanelKey = IntPtr.Zero;
                _playerPanelRef = null;
            }
            if ((_tasksScreenKey != IntPtr.Zero || _tasksBuilt || _tasksKept || _tasksMoved) && !IsTasksAlive(_tasksScreenRef))
            {
                LogNote("keep-alive", "state sweep: tracked TasksScreen is dead -> clear");
                ClearTasksTracking();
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
            || _tasksScreenKey != IntPtr.Zero || _tasksBuilt || _tasksKept || _tasksMoved
            || _prewarmScheduled || _gridPrewarmPending || _corpsePrewarmPending || _worldRef != null;
    }

    /// <summary>
    /// Called from TSB's world-liveness watchdog when the tracked raid GameWorld object is destroyed
    /// (TSB does not patch GameWorld.Dispose; another mod already patches it). TSB's keep-alive state is
    /// world-scoped: restore every root TSB moved off-canvas and return kept screens, panels and
    /// held/prewarmed corpse UI to EFT's vanilla closed state before the world and its persistent
    /// CommonUI screens are torn down or reused by the next raid / hideout / lobby.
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
    internal static void OnCompatFallback(TsbFeature added)
    {
        try
        {
            bool deferralBlocked = FoldPolicy.BlocksDeferral(added);
            // Partial fallback: folding only pools/deferral/repair stops those use sites immediately without
            // touching kept/off-canvas raid UI. Only folding a keep system (or prewarm, which may have an
            // active off-canvas warmed screen / prebuild) requires restoring the raid UI to vanilla state.
            bool willReset = _enabled && FoldPolicy.RequiresRaidReset(added) && HasTrackedRaidState();
            // Never drop queued item/slot views: create them now before the gates or a raid-scope reset
            // clear the deferred queues (rare late-detection path only; normal detection happens in the menu).
            if ((deferralBlocked || willReset) && (DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0))
                FlushDeferredItemViews();
            if (!willReset)
            {
                if ((added & TsbFeature.VirtualTasksList) != 0)
                {
                    try { RestoreVirtualTasksToStock("compat-fallback"); }
                    catch (Exception ex) { LogError("compat-fallback-vtasks", ex); }
                }
                return;
            }
            var trackedWorld = _worldRef;
            LogNote("world", "compat auto-fallback -> full raid-scope reset (falling back to vanilla paths)");
            ResetPlayerStateInternal("compat-fallback");
            // Still in the raid: keep the world reference so the liveness watchdog and any still-enabled
            // features stay raid-scope aware for the rest of this raid. HUD keep re-arms if not folded.
            if (IsWorldAlive(trackedWorld))
            {
                _worldRef = trackedWorld;
                try { HudKeepAliveRuntime.RearmForRaid(trackedWorld); } catch (Exception ex) { LogError("rearm-hud-compat", ex); }
            }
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
        _suspendResetPending = false;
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
        _simpleLootIsFakeStash = false;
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
        try { ResetVirtualTasksRuntime("reset-" + reason); } catch (Exception ex) { LogError("reset-vtasks-" + reason, ex); }

        // 2. Corpse loot UI (held / prewarmed / tracked ComplexStashPanel + TSB EquipmentTab clone).
        try { TearDownCorpseUiForReset(reason); } catch (Exception ex) { LogError("reset-corpse-" + reason, ex); }

        // 3. Raid InventoryScreen, player ItemsPanel and every child panel TSB kept alive.
        try { ClearOverallStatsCache(); } catch (Exception ex) { LogError("reset-overall-" + reason, ex); }
        try { ResetOverallStatsPrewarm(); } catch (Exception ex) { LogError("reset-overall-prewarm-" + reason, ex); }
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
        bool wasPrewarmed = panel != null && _corpsePrewarmPanel != null && panel.Pointer == _corpsePrewarmPanel.Pointer;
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
            _complexPanelShown = false;
            _complexKeptForTabSwitch = false;
            _corpseTabHidePending = false;
            _corpseTabHideDelay = 0;
        }
    }

    private static void DestroyTrackedCorpseTab(EquipmentTab? tab, ComplexStashPanel? panel, string reason)
    {
        if (!IsAliveTab(tab)) return;
        try
        {
            var t = tab!;
            var src = panel != null ? panel._equipmentPanelSource : null;
            if (src != null && src.Pointer == t.Pointer) return;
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

        // Kept raid Tasks tab: restore its canvas position and let vanilla Close dispose its UI/views
        // before the screen's own UI is disposed below.
        try { TearDownTasksScreen("reset-" + reason); } catch (Exception ex) { LogError("reset-tasks-" + reason, ex); }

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
            && !SameNative(playerTab, _corpseTab)
            && !(complex != null && (SameNative(playerTab, complex._equipmentPanel) || SameNative(playerTab, complex._equipmentPanelSource)));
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
        QuietGate.Reset();
        _deployWindowActive = false;
        _deployWindowElapsed = 0.0;
#if TSB_DIAG
        ResetRuntimeDiagnostics();
#endif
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
        _simpleLootIsFakeStash = false;
        _simpleLootPanelKey = IntPtr.Zero;
        _simpleLootItemKey = IntPtr.Zero;
        _playerInventoryControllerKey = IntPtr.Zero;
        _playerEquipmentKey = IntPtr.Zero;
        _playerEquipmentRef = null;
        _playerPanelKey = IntPtr.Zero;
        _playerPanelRef = null;
        _playerEquipmentTabKey = IntPtr.Zero;
        _playerEquipmentTabRef = null;
        _playerEquipmentTabAlive = false;
        _raidClosing = false;
        _gearTabActive = true;
        _tabShowSkipped = false;
        ClearTasksTracking();
        ClearVirtualTasksTracking();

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
        _deferCreatingGridItemView = false;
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
            CompatRegistry.EnsureAll();
            // Evaluate before the world reference is set: a newly detected conflict folds the gates
            // without scheduling prewarm and without needing a reset (raid state was just cleared).
            CompatGuard.Evaluate("world-start");
        }
        _worldRef = world;
        LogNote("world", $"world start (enabled={_enabled}, prewarm={_prewarmEnabled}, keepHooksOk={_keepHooksOk}, compatBlocked={CompatGuard.DescribeBlocked()}, ptr=0x{(world != null ? world.Pointer.ToInt64() : 0):X})");
        if (!FeatureAllowed(TsbFeature.Prewarm) || !_prewarmEnabled) return;
        _prewarmScheduled = true;
        _prewarmDelay = PrewarmDelayFrames;
        _prewarmCursor = 0;
        _prewarmSearchFrames = 0;
        _prewarmCreated = 0;
        PrewarmPanels.Clear();
        PrewarmQueues.Clear();
        // Layout template prewarm fills the ContainedGridsView pool; skip the whole grid prewarm when
        // compatibility folds that pool (e.g. an unknown mod patching the layout/grid classes) so later
        // prewarm stages are not blocked.
        _gridPrewarmPending = CompatGuard.Allows(TsbFeature.GridPool);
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
        _corpsePrewarmPending = FeatureAllowed(TsbFeature.KeepCorpse);
        _corpsePrewarmNextFrame = Time.frameCount + PrewarmDelayFrames + 30;
        _corpsePrewarmStep = 0;
        _corpsePrewarmPanel = null;
        _corpsePrewarmStartFrame = Time.frameCount;
        StartDeployWindow();
    }

    internal static void Tick()
    {
        if (!_enabled) return;
        // Apply soft-compat shims at the first runtime frame (all plugins loaded, before any inventory UI action).
        CompatRegistry.EnsureAll();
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
        QuietGate.Sample(Time.frameCount, Time.unscaledDeltaTime * 1000.0);
        if (_deployWindowActive)
        {
            _deployWindowElapsed += Time.unscaledDeltaTime;
            if (_deployWindowElapsed >= DeployWindowSeconds) EndDeployWindow("timer");
        }
        // Circuit breaker: once a feature trips (or too many failures pile up), run a full raid-scope
        // reset on the next frame so every off-canvas root / kept panel returns to the vanilla state.
        if (_suspendResetPending)
        {
            _suspendResetPending = false; // one-shot: the reset below clears state; NoteError cannot re-arm while _worldEnding is true
            var trackedWorld = _worldRef;
            LogNote("world", "circuit breaker tripped -> full raid-scope reset (keep-alive falls back to vanilla)");
            ResetPlayerStateInternal("circuit-breaker");
            // Still in the raid: keep the world reference so the liveness watchdog and any still-enabled
            // keep features stay raid-scope aware for the rest of this raid. HUD keep is re-armed too when
            // its feature is still allowed (e.g. a single unrelated feature tripped the breaker).
            if (IsWorldAlive(trackedWorld))
            {
                _worldRef = trackedWorld;
                try { HudKeepAliveRuntime.RearmForRaid(trackedWorld); } catch (Exception ex) { LogError("rearm-hud-circuit", ex); }
            }
        }
        // State-integrity sweep (throttled; recovery check, not a per-frame hot path): drop keep/move flags
        // whose tracked component is already dead.
        if ((Time.frameCount & 7) == 0
            && (_screenKept || _screenMoved || _itemsPanelMoved || _equipTabMoved || _healthParamsMoved
                || _healthPanelMoved || _complexPanelMoved || _corpseHeld || _complexPanelKey != IntPtr.Zero
                || _screenWarmMoved || _playerEquipmentTabAlive || _playerEquipmentTabKey != IntPtr.Zero || _playerPanelKey != IntPtr.Zero || _tasksScreenKey != IntPtr.Zero
                || _tasksBuilt || _tasksKept || _tasksMoved))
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
        TickRewardFillJobs();
        TickObjectiveFillJobs();
        TickOverallStatsCache();
        TickStatRowFillJobs();
        TickCorpsePrewarm();
        TickGridPrewarm();
        TickQuestRuntimeWarm();
        TickQuestPrewarm();
        TickScreenWarm();
        TickOverallScreenPrewarm();
        TickPlayerPrebuild();
        if (!_prewarmEnabled || !_prewarmScheduled) return;
        if (!FeatureAllowed(TsbFeature.Prewarm) || !FeatureAllowed(TsbFeature.SlotPool)) { _prewarmScheduled = false; return; }
        if (_prewarmDelay > 0)
        {
            _prewarmDelay--;
            return;
        }

        try
        {
            if (!BackgroundQuiet)
            {
#if TSB_DIAG
                _diagGateSkipPrewarmSlots++;
#endif
                return;
            }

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
#if TSB_DIAG
        LogOnce("err-" + feature, $"{feature} failed: {ex.GetType().Name}: {ex.Message}");
#endif
    }

    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogError(string context, Exception ex)
    {
#if TSB_DIAG
        LogOnce("err-" + context, $"{context} failed: {ex.GetType().Name}: {ex.Message}");
#endif
    }



    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogNote(string context, string message)
    {
#if TSB_DIAG
        _log?.LogInfo($"[Tushonka-Stutter-Begone] {context}: {message}");
        TelemetryBridge.EmitLog(context, message);
#endif
    }

    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogInfo(string message)
    {
#if TSB_DIAG
        _log?.LogInfo($"[Tushonka-Stutter-Begone] {message}");
        TelemetryBridge.EmitLog("info", message);
#endif
    }

    [System.Diagnostics.Conditional("TSB_DIAG")]
    internal static void LogOnce(string key, string message)
    {
#if TSB_DIAG
        if (Logged.Add(key))
        {
            _log?.LogWarning($"[Tushonka-Stutter-Begone] {message}");
            TelemetryBridge.EmitLog("once", message);
        }
#endif
    }
}
