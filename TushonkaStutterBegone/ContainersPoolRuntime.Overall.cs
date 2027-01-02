using EFT;
using EFT.Counters;
using EFT.InventoryLogic;
using EFT.UI;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;

/// <summary>
/// Inventory Overall tab stats cache: OverallScreen / its PMC-Scav-Overall toggles call
/// StatisticsSpawn.Close() and SpawnStats(profile, counters, type) on every switch, which destroys
/// the spawned stat-group layout and rebuilds it asynchronously over several frames (the stat item
/// rows are instantiated and filled synchronously per group). TSB keeps the spawned vertical groups
/// per (profile, counters, type) key under the same stats container: Close is turned into parking
/// (deactivate roots) and repeated SpawnStats calls for a known key restore the parked layout
/// instantly instead of rebuilding it. New keys still build through vanilla (tracked per generation).
/// Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private const int MaxOverallStatsEntries = 6;

    private readonly struct OverallStatsKey : IEquatable<OverallStatsKey>
    {
        public readonly IntPtr Profile;
        public readonly IntPtr Counters;
        public readonly int Type;

        public OverallStatsKey(IntPtr profile, IntPtr counters, int type)
        {
            Profile = profile;
            Counters = counters;
            Type = type;
        }

        public bool Equals(OverallStatsKey other)
            => Profile == other.Profile && Counters == other.Counters && Type == other.Type;

        public override bool Equals(object? obj) => obj is OverallStatsKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = Profile.GetHashCode();
                h = (h * 397) ^ Counters.GetHashCode();
                h = (h * 397) ^ Type;
                return h;
            }
        }
    }

    private sealed class OverallStatsEntry
    {
        public readonly OverallStatsKey Key;
        public readonly IntPtr SpawnPtr;
        public readonly List<GameObject> Roots = new();
        public bool Active;

        public OverallStatsEntry(OverallStatsKey key, IntPtr spawnPtr)
        {
            Key = key;
            SpawnPtr = spawnPtr;
        }
    }

    // Parked vertical groups that were dropped from the cache while their owning StatisticsSpawn is still
    // alive. They stay inactive until vanilla StatisticsSpawn.Close disposes its UI composite and destroys
    // them through the original CreateVerticalGroup cleanup delegates; destroying them earlier would make
    // those delegates throw NullReferenceException later. Dead entries are pruned once Unity destroys them.
    private sealed class RetiredOverallRoot
    {
        public readonly IntPtr Ptr;
        public readonly GameObject Go;

        public RetiredOverallRoot(IntPtr ptr, GameObject go)
        {
            Ptr = ptr;
            Go = go;
        }
    }

    private static bool _overallStatsHooksOk;
    private static bool _overallScreenKeepHooksOk;
    private static readonly Dictionary<OverallStatsKey, OverallStatsEntry> OverallStatsEntries = new();
    private static readonly List<OverallStatsEntry> OverallStatsOrder = new();
    private static readonly HashSet<IntPtr> OverallStatsRootOwner = new();
    private static readonly List<RetiredOverallRoot> RetiredOverallStatsRoots = new();
    private static OverallStatsEntry? _overallStatsCurrent;
    private static OverallStatsEntry? _overallStatsBuilding;
    private static StatisticsSpawn? _overallStatsSpawnRef;
    private static int _overallStatsLastScanFrame;
    private static int _overallPrewarmStep; // 0 = waiting to start, 1 = hidden OverallScreen shown/warming, 2 = done/skipped
    private static OverallScreen? _overallPrewarmScreen;
    private static long _overallPrewarmStartTicks;
    private static int _overallPrewarmSettleFrames;
    private static int _overallPrewarmEmptyFrames;
    private static bool _overallPrewarmSawJobs;
    private static bool _overallPrewarmModelLogged;
    private static int _overallPrewarmNextVariant;
    private static int _overallPrewarmVariantSwitchFrame;
    private static OverallScreen? _overallKeptScreen;
    private static CanvasGroup? _overallKeepCanvasGroup;
    private static IntPtr _overallKeepCgGoKey;
    private static float _overallKeepOrigAlpha = 1f;
    private static bool _overallKeepOrigInteractable = true;
    private static bool _overallKeepOrigBlocksRaycasts = true;
    private static bool _overallKeepClosingScreen;
    private static bool _overallKeepBypass;
    private static OverallStatsEntry? _overallKeptVisibleEntry;

    internal static void ResetOverallStatsPrewarm()
    {
        CleanupOverallScreenPrewarm(true);
        _overallPrewarmStep = 0;
        _overallPrewarmSettleFrames = 0;
        _overallPrewarmEmptyFrames = 0;
        _overallPrewarmSawJobs = false;
        _overallPrewarmModelLogged = false;
        _overallPrewarmNextVariant = 0;
        _overallPrewarmVariantSwitchFrame = 0;
        _overallKeptVisibleEntry = null;
        _overallKeepCanvasGroup = null;
        _overallKeepCgGoKey = IntPtr.Zero;
        _overallKeepOrigAlpha = 1f;
        _overallKeepOrigInteractable = true;
        _overallKeepOrigBlocksRaycasts = true;
    }

    /// <summary>Terminates the hidden Overall prewarm (used on reset, timeout, or first inventory open).</summary>
    internal static void AbortOverallScreenPrewarm()
    {
        if (_overallPrewarmStep == 1)
        {
#if TSB_DIAG
            LogNote("overall", $"prewarm aborted f={Time.frameCount}");
#endif
            CleanupOverallScreenPrewarm(true);
        }
        else if (_overallPrewarmStep == 0)
        {
            _overallPrewarmStep = 2;
        }
    }

    private static void CleanupOverallScreenPrewarm(bool failed)
    {
        var overall = _overallPrewarmScreen;
        _overallPrewarmScreen = null;
        if (overall != null && overall.Pointer != IntPtr.Zero && overall.m_CachedPtr != IntPtr.Zero)
        {
            if (failed) _overallKeepBypass = true;
            try { overall.Close(); }
            catch (Exception ex) { LogError("overall-prewarm-close", ex); }
            finally { if (failed) _overallKeepBypass = false; }
        }
        if (failed)
        {
            try { ClearOverallStatsCache(); }
            catch (Exception ex) { LogError("overall-prewarm-clear", ex); }
        }
        _overallPrewarmStep = 2;
    }

    /// <summary>
    /// Deploy-window prewarm for the whole Overall tab: runs the real hidden OverallScreen.Show
    /// (bind profiles, show player model window/loader/camera, stats panel FillStats, Overall toggle
    /// Set + its UpdateStatistics callback, StatisticsSpawn full path) under the kept off-canvas
    /// InventoryScreen, then cycles the PMC / Scav / Overall toggles so every variant's stats layout
    /// and rows are built into the cache too. Once the model finished loading and all row fill jobs
    /// drained (+2 settle frames), OverallScreen.Close is intercepted by the keep-hidden hook: the tab
    /// stays active behind a CanvasGroup(alpha=0) with the active variant's roots still activeSelf
    /// (TMP stays warm) and the cache entries parked. Stopwatch-bounded so it always cleans up.
    /// </summary>
    internal static void TickOverallScreenPrewarm()
    {
        if (_overallPrewarmStep != 1) return;
        var overall = _overallPrewarmScreen;
        if (overall == null || overall.Pointer == IntPtr.Zero || overall.m_CachedPtr == IntPtr.Zero)
        {
            _overallPrewarmScreen = null;
            try { ClearOverallStatsCache(); } catch { }
            _overallPrewarmStep = 2;
            return;
        }
        StatisticsSpawn? statsSpawn = null;
        try { statsSpawn = overall._statsSpawn; } catch { }
        if (!OverallSpawnCanBuild(statsSpawn))
        {
#if TSB_DIAG
            LogNote("overall", $"prewarm aborted: stats spawn templates unavailable f={Time.frameCount}");
#endif
            CleanupOverallScreenPrewarm(true);
            return;
        }
        int frame = Time.frameCount;
        bool modelLoaded = false;
        try
        {
            var window = overall.PlayerModelWithStatsWindow;
            var view = window != null ? window._playerModelView : null;
            modelLoaded = view != null && view.LoadingComplete;
        }
        catch { }
        if (modelLoaded && !_overallPrewarmModelLogged)
        {
            _overallPrewarmModelLogged = true;
#if TSB_DIAG
            double loadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _overallPrewarmStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("overall", $"prewarm model loaded {loadMs:F0} ms f={frame}");
#endif
        }
        if (StatRowFillJobs.Count > 0)
        {
            _overallPrewarmSawJobs = true;
            _overallPrewarmEmptyFrames = 0;
        }
        else if (_overallPrewarmSawJobs)
        {
            _overallPrewarmEmptyFrames++;
        }
        bool statsDone;
        if (_overallPrewarmSawJobs)
            statsDone = _overallPrewarmEmptyFrames >= 2;
        else
            statsDone = frame >= _overallPrewarmVariantSwitchFrame + 4;
        if (statsDone)
        {
            if (_overallPrewarmNextVariant < 3)
            {
                int vi = _overallPrewarmNextVariant++;
                bool switched = TrySwitchOverallPrewarmVariant(overall, vi);
                _overallPrewarmVariantSwitchFrame = frame;
                _overallPrewarmSawJobs = false;
                _overallPrewarmEmptyFrames = 0;
                _overallPrewarmSettleFrames = 0;
#if TSB_DIAG
                LogNote("overall", $"prewarm variant {vi} {(switched ? "switched" : "skipped")} entries={OverallStatsOrder.Count} f={frame}");
#endif
                return;
            }
            if (modelLoaded)
            {
                _overallPrewarmSettleFrames++;
                if (_overallPrewarmSettleFrames >= 2)
                {
#if TSB_DIAG
                    double doneMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _overallPrewarmStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    LogNote("overall", $"prewarm done {doneMs:F0} ms roots={TotalOverallStatsRoots()} entries={OverallStatsOrder.Count} f={frame}");
#endif
                    CleanupOverallScreenPrewarm(false);
                    return;
                }
            }
            else
            {
                _overallPrewarmSettleFrames = 0;
            }
        }
        else
        {
            _overallPrewarmSettleFrames = 0;
        }
        double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _overallPrewarmStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (elapsedMs > 8000.0)
        {
#if TSB_DIAG
            LogNote("overall", $"prewarm timeout {elapsedMs:F0} ms model={modelLoaded} jobs={StatRowFillJobs.Count} sawJobs={_overallPrewarmSawJobs} variant={_overallPrewarmNextVariant} f={frame}");
#endif
            CleanupOverallScreenPrewarm(true);
        }
    }

    private static bool TrySwitchOverallPrewarmVariant(OverallScreen overall, int index)
    {
        try
        {
            UIAnimatedToggleSpawner? spawner = null;
            Profile? needed = null;
            if (index == 0)
            {
                try { spawner = overall._pmcToggle; needed = overall._pmcProfile; } catch { }
            }
            else if (index == 1)
            {
                try { spawner = overall._scavToggle; needed = overall._scavProfile; } catch { }
            }
            else
            {
                try { spawner = overall._overallToggle; needed = overall._pmcProfile; } catch { }
            }
            if (spawner == null || spawner.Pointer == IntPtr.Zero) return false;
            if (needed == null || needed.Pointer == IntPtr.Zero) return false;
            var spawnable = spawner.SpawnableToggle;
            if (spawnable == null) return false;
            var toggle = spawnable.Toggle;
            if (toggle == null) return false;
            toggle.Set(true, true);
            return true;
        }
        catch (Exception ex)
        {
            LogError("overall-prewarm-toggle", ex);
            return false;
        }
    }

    private static CanvasGroup? EnsureOverallKeepCanvasGroup(OverallScreen overall)
    {
        try
        {
            var go = overall.gameObject;
            if (go == null || go.Pointer == IntPtr.Zero) return null;
            CanvasGroup? cg = null;
            try { cg = go.GetComponent<CanvasGroup>(); } catch { }
            if (cg == null || cg.Pointer == IntPtr.Zero)
            {
                try { cg = go.AddComponent<CanvasGroup>(); } catch { }
            }
            if (cg == null || cg.Pointer == IntPtr.Zero) return null;
            if (_overallKeepCanvasGroup == null || _overallKeepCanvasGroup.Pointer != cg.Pointer || _overallKeepCgGoKey != go.Pointer)
            {
                _overallKeepCanvasGroup = cg;
                _overallKeepCgGoKey = go.Pointer;
                _overallKeepOrigAlpha = cg.alpha;
                _overallKeepOrigInteractable = cg.interactable;
                _overallKeepOrigBlocksRaycasts = cg.blocksRaycasts;
            }
            return cg;
        }
        catch { return null; }
    }

    /// <summary>
    /// OverallScreen.Close prefix: instead of deactivating the tab (which forces TMP to rebuild all
    /// cached stat rows on the next open), perform vanilla cleanup (model window, stats panel, UI
    /// composite disposal -> statsSpawn.Close parks the cache without deactivating roots) and hide
    /// the still-active tab behind a CanvasGroup(alpha=0, no raycasts). The next OverallScreen.Show
    /// restores the CanvasGroup; roots stay active so TMP does not rebuild.
    /// </summary>
    internal static bool TryKeepOverallScreenOnClose(OverallScreen? overall)
    {
        if (_overallKeepBypass) return false;
        if (!_overallScreenKeepHooksOk) return false;
        if (!_overallStatsHooksOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepPanels)) return false;
        if (overall == null || overall.Pointer == IntPtr.Zero || overall.m_CachedPtr == IntPtr.Zero) return false;
        if (OverallStatsOrder.Count == 0) return false;
        if (_overallKeptScreen != null && _overallKeptScreen.Pointer == overall.Pointer) return true;
        try
        {
            var tracked = _overallStatsSpawnRef;
            StatisticsSpawn? spawn = null;
            try { spawn = overall._statsSpawn; } catch { }
            if (tracked != null && spawn != null && tracked.Pointer != spawn.Pointer) return false;
            var window = overall.PlayerModelWithStatsWindow;
            if (window != null && window.Pointer != IntPtr.Zero && window.m_CachedPtr != IntPtr.Zero)
            {
                try { window.Close(); }
                catch (Exception ex) { LogError("overall-keep-model-close", ex); }
            }
            var panel = overall.OverallStatsPanel;
            if (panel != null && panel.Pointer != IntPtr.Zero && panel.m_CachedPtr != IntPtr.Zero)
            {
                try { panel.Close(); }
                catch (Exception ex) { LogError("overall-keep-panel-close", ex); }
            }
            _overallKeepClosingScreen = true;
            try
            {
                var ui = overall.UI;
                if (ui != null) ui.Dispose();
            }
            catch (Exception ex) { LogError("overall-keep-ui-dispose", ex); }
            finally { _overallKeepClosingScreen = false; }
            var cg = EnsureOverallKeepCanvasGroup(overall);
            if (cg == null) return false;
            cg.alpha = 0f;
            cg.interactable = false;
            cg.blocksRaycasts = false;
            _overallKeptScreen = overall;
#if TSB_DIAG
            LogNote("overall", $"close kept hidden entries={OverallStatsOrder.Count} roots={TotalOverallStatsRoots()} f={Time.frameCount}");
#endif
            return true;
        }
        catch (Exception ex)
        {
            _overallKeepClosingScreen = false;
            LogError("overall-close-keep", ex);
            return false;
        }
    }

    /// <summary>OverallScreen.Show prefix: restore the CanvasGroup values saved by the keep-hidden close.</summary>
    internal static void OnOverallScreenShowStarting(OverallScreen? overall)
    {
        try
        {
            if (overall == null || overall.Pointer == IntPtr.Zero || overall.m_CachedPtr == IntPtr.Zero) return;
            GameObject? go = null;
            try { go = overall.gameObject; } catch { }
            if (go == null || go.Pointer == IntPtr.Zero) return;
            if (_overallKeepCanvasGroup != null
                && _overallKeepCanvasGroup.Pointer != IntPtr.Zero
                && _overallKeepCanvasGroup.m_CachedPtr != IntPtr.Zero
                && _overallKeepCgGoKey == go.Pointer)
            {
                try
                {
                    _overallKeepCanvasGroup.alpha = _overallKeepOrigAlpha;
                    _overallKeepCanvasGroup.interactable = _overallKeepOrigInteractable;
                    _overallKeepCanvasGroup.blocksRaycasts = _overallKeepOrigBlocksRaycasts;
                }
                catch { }
            }
            if (_overallKeptScreen != null && _overallKeptScreen.Pointer == overall.Pointer)
            {
                _overallKeptScreen = null;
#if TSB_DIAG
                LogNote("overall", $"show restored kept tab entries={OverallStatsOrder.Count} f={Time.frameCount}");
#endif
            }
        }
        catch (Exception ex) { LogError("overall-show-prefix", ex); }
    }

    private static void ReleaseOverallKeptScreen()
    {
        var overall = _overallKeptScreen;
        _overallKeptScreen = null;
        if (overall != null && overall.Pointer != IntPtr.Zero && overall.m_CachedPtr != IntPtr.Zero)
        {
            _overallKeepBypass = true;
            try { overall.Close(); }
            catch (Exception ex) { LogError("overall-keep-release", ex); }
            finally { _overallKeepBypass = false; }
        }
        if (_overallKeepCanvasGroup != null
            && _overallKeepCanvasGroup.Pointer != IntPtr.Zero
            && _overallKeepCanvasGroup.m_CachedPtr != IntPtr.Zero)
        {
            try
            {
                _overallKeepCanvasGroup.alpha = _overallKeepOrigAlpha;
                _overallKeepCanvasGroup.interactable = _overallKeepOrigInteractable;
                _overallKeepCanvasGroup.blocksRaycasts = _overallKeepOrigBlocksRaycasts;
            }
            catch { }
        }
    }

    private static IEftSession? GetActiveEftSession()
    {
        try
        {
            if (TarkovApplication.Exist(out var app) && app != null && app.Pointer != IntPtr.Zero)
                return app.Session;
        }
        catch { }
        return null;
    }

    private static Profile? GetOverallPrewarmProfile(InventoryScreen? screen)
    {
        try
        {
            var world = _worldRef;
            var player = world != null ? world.MainPlayer : null;
            if (player != null && player.Pointer != IntPtr.Zero)
            {
                var p = player.Profile;
                if (p != null && p.Pointer != IntPtr.Zero) return p;
            }
        }
        catch { }
        try
        {
            if (screen != null)
            {
                var p = screen._profile;
                if (p != null && p.Pointer != IntPtr.Zero) return p;
            }
        }
        catch { }
        return null;
    }

    private static void TickOverallStatsPrewarm(InventoryScreen? screen)
    {
        if (_overallPrewarmStep != 0) return;
        if (!_prewarmEnabled || !FeatureAllowed(TsbFeature.Prewarm) || !FeatureAllowed(TsbFeature.KeepPanels))
        {
            _overallPrewarmStep = 2;
            return;
        }
        if (screen == null || screen.Pointer == IntPtr.Zero || screen.m_CachedPtr == IntPtr.Zero) return;
        try
        {
            OverallScreen? overall = null;
            try { overall = screen._overallScreen; } catch { }
            if (overall == null || overall.Pointer == IntPtr.Zero || overall.m_CachedPtr == IntPtr.Zero) return;
            var session = GetActiveEftSession();
            if (session == null || session.Pointer == IntPtr.Zero) return;
            var allProfiles = session.AllProfiles;
            if (allProfiles == null || allProfiles.Length == 0) return;
            var overallStats = session.OverallAccountStats;
            Profile? currentProfile = null;
            try { currentProfile = screen._profile; } catch { }
            if (currentProfile == null || currentProfile.Pointer == IntPtr.Zero) currentProfile = GetOverallPrewarmProfile(screen);
            if (currentProfile == null || currentProfile.Pointer == IntPtr.Zero)
            {
                try { currentProfile = session.Profile; } catch { }
            }
            InventoryController? invCtrl = null;
            try
            {
                var player = _worldRef != null ? _worldRef.MainPlayer : null;
                if (player != null) invCtrl = player.InventoryController;
            }
            catch { }
            if (invCtrl == null || invCtrl.Pointer == IntPtr.Zero)
            {
                try { invCtrl = screen._inventoryController; } catch { }
            }
            if (currentProfile == null || currentProfile.Pointer == IntPtr.Zero
                || overallStats == null || overallStats.Pointer == IntPtr.Zero
                || invCtrl == null || invCtrl.Pointer == IntPtr.Zero)
                return;
            StatisticsSpawn? statsSpawn = null;
            try { statsSpawn = overall._statsSpawn; } catch { }
            if (!OverallSpawnCanBuild(statsSpawn))
            {
#if TSB_DIAG
                LogNote("overall", $"prewarm skipped: stats spawn templates unavailable f={Time.frameCount}");
#endif
                _overallPrewarmStep = 2;
                return;
            }
            _overallPrewarmScreen = overall;
            try { if (overall.gameObject != null && !overall.gameObject.activeSelf) overall.gameObject.SetActive(true); } catch { }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                overall.Show(currentProfile, session, allProfiles, overallStats, invCtrl, false, false);
            }
            catch (Exception ex)
            {
                LogError("overall-prewarm-show", ex);
                CleanupOverallScreenPrewarm(true);
                return;
            }
            _overallPrewarmStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _overallPrewarmStep = 1;
            _overallPrewarmSettleFrames = 0;
            _overallPrewarmEmptyFrames = 0;
            _overallPrewarmSawJobs = false;
            _overallPrewarmModelLogged = false;
            _overallPrewarmNextVariant = 0;
            _overallPrewarmVariantSwitchFrame = Time.frameCount;
#if TSB_DIAG
            double showMs = (_overallPrewarmStartTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("overall", $"prewarm show {showMs:F1} ms profiles={allProfiles.Length} entries={OverallStatsOrder.Count} f={Time.frameCount}");
#endif
        }
        catch (Exception ex)
        {
            LogError("overall-prewarm", ex);
            CleanupOverallScreenPrewarm(true);
        }
    }

    internal static void EnableOverallStatsCache(bool hookOk)
    {
        _overallStatsHooksOk = hookOk;
        if (!hookOk) ClearOverallStatsCache();
    }

    internal static void EnableOverallScreenKeep(bool hookOk)
    {
        _overallScreenKeepHooksOk = hookOk;
    }

    private static void ClearOverallStatsCache()
    {
        _overallKeptVisibleEntry = null;
        ReleaseOverallKeptScreen();
        var spawn = _overallStatsSpawnRef;
        IntPtr spawnPtr = IntPtr.Zero;
        try { if (spawn != null) spawnPtr = spawn.Pointer; } catch { }
        bool spawnAlive = IsOverallSpawnAlive(spawnPtr);
        for (int i = 0; i < OverallStatsOrder.Count; i++)
        {
            var roots = OverallStatsOrder[i].Roots;
            for (int j = 0; j < roots.Count; j++)
                RetireOrDestroyOverallRoot(spawnPtr, spawnAlive, roots[j]);
        }
        OverallStatsEntries.Clear();
        OverallStatsOrder.Clear();
        _overallStatsCurrent = null;
        _overallStatsBuilding = null;
        _overallStatsSpawnRef = null;
        ClearStatRowFillJobs();
        PruneRetiredOverallStatsRoots();
        RebuildOverallRootOwnerSet();
    }

    private static bool IsAliveGo(GameObject? go)
        => go != null && go.Pointer != IntPtr.Zero && go.m_CachedPtr != IntPtr.Zero;

    /// <summary>True when the currently tracked StatisticsSpawn component is still alive and matches spawnPtr.</summary>
    private static bool IsOverallSpawnAlive(IntPtr spawnPtr)
    {
        if (spawnPtr == IntPtr.Zero) return false;
        var spawn = _overallStatsSpawnRef;
        try
        {
            return spawn != null && spawn.Pointer == spawnPtr && spawn.m_CachedPtr != IntPtr.Zero;
        }
        catch { return false; }
    }

    /// <summary>
    /// True when the StatisticsSpawn still has its vanilla build references (container, vertical-group
    /// template and StatGroupView template). If any of these were destroyed there is no safe way to run
    /// vanilla SpawnStats: it would throw on every group/column creation, so prewarm/build skips it instead.
    /// </summary>
    private static bool OverallSpawnCanBuild(StatisticsSpawn? spawn)
    {
        if (spawn == null || spawn.Pointer == IntPtr.Zero || spawn.m_CachedPtr == IntPtr.Zero) return false;
        try
        {
            var container = spawn._statsContainer;
            var horizontal = spawn._horizontalGroup;
            var template = spawn._statGroupViewTemplate;
            return container != null && container.Pointer != IntPtr.Zero && container.m_CachedPtr != IntPtr.Zero
                && horizontal != null && horizontal.Pointer != IntPtr.Zero && horizontal.m_CachedPtr != IntPtr.Zero
                && template != null && template.Pointer != IntPtr.Zero && template.m_CachedPtr != IntPtr.Zero;
        }
        catch { return false; }
    }

#if TSB_DIAG
    private static string OverallSpawnBuildIssue(StatisticsSpawn? spawn)
    {
        if (spawn == null || spawn.Pointer == IntPtr.Zero || spawn.m_CachedPtr == IntPtr.Zero) return "spawn dead";
        try
        {
            var container = spawn._statsContainer;
            var horizontal = spawn._horizontalGroup;
            var template = spawn._statGroupViewTemplate;
            bool c = container != null && container.Pointer != IntPtr.Zero && container.m_CachedPtr != IntPtr.Zero;
            bool h = horizontal != null && horizontal.Pointer != IntPtr.Zero && horizontal.m_CachedPtr != IntPtr.Zero;
            bool t = template != null && template.Pointer != IntPtr.Zero && template.m_CachedPtr != IntPtr.Zero;
            return $"container={c} horizontal={h} template={t}";
        }
        catch (Exception ex) { return ex.GetType().Name; }
    }
#endif

    /// <summary>
    /// Deactivates a cached vertical group and either retires it (spawn alive: vanilla CreateVerticalGroup
    /// cleanup delegates still reference it and destroy it cleanly on StatisticsSpawn.Close) or destroys it
    /// outright when the owning spawn is already dead.
    /// </summary>
    private static void RetireOrDestroyOverallRoot(IntPtr spawnPtr, bool spawnAlive, GameObject? go)
    {
        if (go == null) return;
        IntPtr ptr = IntPtr.Zero;
        try { ptr = go.Pointer; } catch { }
        if (!IsAliveGo(go))
        {
            if (ptr != IntPtr.Zero) OverallStatsRootOwner.Remove(ptr);
            return;
        }
        try { if (go.activeSelf) go.SetActive(false); } catch { }
        if (spawnAlive)
        {
            if (ptr != IntPtr.Zero) OverallStatsRootOwner.Add(ptr);
            RetiredOverallStatsRoots.Add(new RetiredOverallRoot(ptr, go));
            return;
        }
        try { UnityEngine.Object.Destroy(go); } catch { }
        if (ptr != IntPtr.Zero) OverallStatsRootOwner.Remove(ptr);
    }

    private static void PruneRetiredOverallStatsRoots()
    {
        for (int i = RetiredOverallStatsRoots.Count - 1; i >= 0; i--)
        {
            var retired = RetiredOverallStatsRoots[i];
            if (IsAliveGo(retired.Go)) continue;
            RetiredOverallStatsRoots.RemoveAt(i);
            if (retired.Ptr != IntPtr.Zero) OverallStatsRootOwner.Remove(retired.Ptr);
        }
    }

    private static void RebuildOverallRootOwnerSet()
    {
        OverallStatsRootOwner.Clear();
        for (int i = 0; i < RetiredOverallStatsRoots.Count; i++)
        {
            var retired = RetiredOverallStatsRoots[i];
            if (IsAliveGo(retired.Go) && retired.Ptr != IntPtr.Zero) OverallStatsRootOwner.Add(retired.Ptr);
        }
    }

    private static void SetEntryActive(OverallStatsEntry entry, bool active)
    {
        entry.Active = active;
        for (int i = 0; i < entry.Roots.Count; i++)
        {
            var go = entry.Roots[i];
            if (!IsAliveGo(go)) continue;
            try { if (go!.activeSelf != active) go.SetActive(active); } catch { }
        }
    }

    private static int TotalOverallStatsRoots()
    {
        int n = 0;
        for (int i = 0; i < OverallStatsOrder.Count; i++) n += OverallStatsOrder[i].Roots.Count;
        return n;
    }

    private static bool OverallStatsEntryAlive(OverallStatsEntry entry)
    {
        if (entry.Roots.Count == 0) return false;
        for (int i = 0; i < entry.Roots.Count; i++)
        {
            if (!IsAliveGo(entry.Roots[i])) return false;
        }
        return true;
    }

    private static void RemoveOverallStatsEntry(OverallStatsEntry entry, bool destroyRoots)
    {
        if (destroyRoots)
        {
            bool spawnAlive = IsOverallSpawnAlive(entry.SpawnPtr);
            for (int i = 0; i < entry.Roots.Count; i++)
                RetireOrDestroyOverallRoot(entry.SpawnPtr, spawnAlive, entry.Roots[i]);
            PruneRetiredOverallStatsRoots();
        }
        else
        {
            for (int i = 0; i < entry.Roots.Count; i++)
            {
                var go = entry.Roots[i];
                if (go != null) { try { OverallStatsRootOwner.Remove(go.Pointer); } catch { } }
            }
        }
        try
        {
            if (OverallStatsEntries.TryGetValue(entry.Key, out var cur) && ReferenceEquals(cur, entry))
                OverallStatsEntries.Remove(entry.Key);
        }
        catch { }
        OverallStatsOrder.Remove(entry);
        if (ReferenceEquals(_overallStatsCurrent, entry)) _overallStatsCurrent = null;
        if (ReferenceEquals(_overallStatsBuilding, entry)) _overallStatsBuilding = null;
    }

    private static void EvictOldestOverallStatsEntry()
    {
        for (int i = 0; i < OverallStatsOrder.Count; i++)
        {
            var e = OverallStatsOrder[i];
            if (!e.Active && !ReferenceEquals(e, _overallStatsBuilding))
            {
                RemoveOverallStatsEntry(e, true);
                return;
            }
        }
        // All entries still active/building: drop the oldest non-current one.
        for (int i = 0; i < OverallStatsOrder.Count; i++)
        {
            var e = OverallStatsOrder[i];
            if (!ReferenceEquals(e, _overallStatsCurrent) && !ReferenceEquals(e, _overallStatsBuilding))
            {
                RemoveOverallStatsEntry(e, true);
                return;
            }
        }
    }

    /// <summary>Per-frame liveness check for the Overall stats cache and retired-root pruning.</summary>
    internal static void TickOverallStatsCache()
    {
        if (RetiredOverallStatsRoots.Count > 0) PruneRetiredOverallStatsRoots();
        if (OverallStatsOrder.Count == 0) return;
        if (_worldEnding || !_overallStatsHooksOk || !FeatureAllowed(TsbFeature.KeepPanels))
        {
            ClearOverallStatsCache();
            return;
        }
        if (Time.frameCount == _overallStatsLastScanFrame) return;
        _overallStatsLastScanFrame = Time.frameCount;
        try
        {
            var spawn = _overallStatsSpawnRef;
            if (spawn == null || spawn.Pointer == IntPtr.Zero || spawn.m_CachedPtr == IntPtr.Zero)
                ClearOverallStatsCache();
        }
        catch (Exception ex) { LogError("overall-scan", ex); }
    }

    /// <summary>
    /// Postfix for StatisticsSpawn.CreateVerticalGroup: tag the newly created vertical group to the
    /// building entry. Only groups returned by this method are tracked; children of _statsContainer are
    /// never scanned, so template objects placed under it are not mistaken for cached groups and destroyed.
    /// </summary>
    internal static void OnOverallStatsVerticalGroupCreated(StatisticsSpawn? spawn, GameObject? result)
    {
        if (!_overallStatsHooksOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepPanels)) return;
        if (spawn == null || spawn.Pointer == IntPtr.Zero || spawn.m_CachedPtr == IntPtr.Zero) return;
        if (result == null || result.Pointer == IntPtr.Zero || result.m_CachedPtr == IntPtr.Zero) return;
        try
        {
            var building = _overallStatsBuilding;
            if (building == null || !OverallStatsOrder.Contains(building)) return;
            if (building.SpawnPtr != spawn.Pointer) return;
            if (!OverallStatsRootOwner.Add(result.Pointer)) return;
            building.Roots.Add(result);
            try { if (result.activeSelf != building.Active) result.SetActive(building.Active); } catch { }
        }
        catch (Exception ex) { LogError("overall-vgroup", ex); }
    }

    internal static bool StatsSpawnPrefix(StatisticsSpawn? __instance, Profile? profile, CountersCollection? counters, StatisticsSpawn.EStatisticsType type)
    {
        // Only the Overall tab uses the cached layout (type Overall). The post-raid SessionResultStatistics
        // screen calls SpawnStats with type Session on its own StatisticsSpawn; leave it completely vanilla.
        if ((int)type != (int)StatisticsSpawn.EStatisticsType.Overall) return true;
        if (!_overallStatsHooksOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepPanels)) return true;
        if (__instance == null || __instance.Pointer == IntPtr.Zero || __instance.m_CachedPtr == IntPtr.Zero) return true;
        try
        {
            var prevSpawn = _overallStatsSpawnRef;
            if (prevSpawn != null && prevSpawn.Pointer != IntPtr.Zero && prevSpawn.Pointer != __instance.Pointer)
                ClearOverallStatsCache();
            _overallStatsSpawnRef = __instance;
            TickOverallStatsCache();
            var key = new OverallStatsKey(
                profile != null ? profile.Pointer : IntPtr.Zero,
                counters != null ? counters.Pointer : IntPtr.Zero,
                (int)type);

            if (OverallStatsEntries.TryGetValue(key, out var entry) && OverallStatsEntryAlive(entry))
            {
                var kept = _overallKeptVisibleEntry;
                _overallKeptVisibleEntry = null;
                if (kept != null && !ReferenceEquals(kept, entry) && OverallStatsOrder.Contains(kept))
                    SetEntryActive(kept, false);
                for (int i = 0; i < OverallStatsOrder.Count; i++)
                {
                    var e = OverallStatsOrder[i];
                    if (!ReferenceEquals(e, entry) && e.Active) SetEntryActive(e, false);
                }
                SetEntryActive(entry, true);
                _overallStatsCurrent = entry;
                _overallStatsBuilding = entry;
                try { if (__instance.gameObject != null && !__instance.gameObject.activeSelf) __instance.gameObject.SetActive(true); } catch { }
#if TSB_DIAG
                LogNote("overall", $"stats restore roots={entry.Roots.Count} entries={OverallStatsOrder.Count} f={Time.frameCount}");
#endif
                return false;
            }

            // Do not let vanilla SpawnStats run on a StatisticsSpawn whose layout/view templates were
            // destroyed (it would throw on every CreateVerticalGroup and async CreateView call). The cache
            // lookup above can still restore already-parked roots without the templates.
            if (!OverallSpawnCanBuild(__instance))
            {
#if TSB_DIAG
                LogOnce("overall-spawn-skip", $"overall: stats spawn templates unavailable; stats build skipped ({OverallSpawnBuildIssue(__instance)})");
#else
                LogOnce("overall-spawn-skip", "overall: stats spawn templates unavailable; stats build skipped");
#endif
                return false;
            }

            // Hide every parked/visible variant (including the kept-visible one left active under the
            // CanvasGroup-hidden tab) before the vanilla build appends new roots.
            var keptVisible = _overallKeptVisibleEntry;
            _overallKeptVisibleEntry = null;
            if (keptVisible != null && OverallStatsOrder.Contains(keptVisible))
                SetEntryActive(keptVisible, false);
            for (int i = 0; i < OverallStatsOrder.Count; i++)
            {
                var e = OverallStatsOrder[i];
                if (e.Active) SetEntryActive(e, false);
            }
            if (entry != null && OverallStatsOrder.Contains(entry))
                RemoveOverallStatsEntry(entry, true);
            if (OverallStatsOrder.Count >= MaxOverallStatsEntries)
                EvictOldestOverallStatsEntry();

            entry = new OverallStatsEntry(key, __instance.Pointer) { Active = true };
            OverallStatsEntries[key] = entry;
            OverallStatsOrder.Add(entry);
            _overallStatsCurrent = entry;
            _overallStatsBuilding = entry;
            _overallStatsGroupShowUntilFrame = Time.frameCount + 90;
#if TSB_DIAG
            LogNote("overall", $"stats build new entries={OverallStatsOrder.Count} f={Time.frameCount}");
#endif
            return true;
        }
        catch (Exception ex)
        {
            LogError("overall-spawn-prefix", ex);
            return true;
        }
    }

    /// <summary>UIElement.Close prefix branch: park the Overall stats layout instead of disposing/destroying it.</summary>
    internal static bool TryKeepStatisticsSpawnOnClose(UIElement? element)
    {
        if (_overallKeepBypass) return false;
        if (!_overallStatsHooksOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepPanels)) return false;
        if (element == null || element.Pointer == IntPtr.Zero) return false;
        if (OverallStatsOrder.Count == 0) return false;
        StatisticsSpawn? spawn = null;
        try { spawn = element.TryCast<StatisticsSpawn>(); } catch { }
        if (spawn == null || spawn.Pointer == IntPtr.Zero) return false;
        try
        {
            var tracked = _overallStatsSpawnRef;
            if (tracked == null || tracked.Pointer != spawn.Pointer) return false;
            TickOverallStatsCache();
            if (_overallKeepClosingScreen)
            {
                // OverallScreen stays active hidden behind a CanvasGroup: park the entry flag only and
                // leave roots activeSelf so their TMP text/meshes stay warm for the next Show. Remember
                // which entry is still visibly active so the next Show deactivates it if a different
                // variant (or a fresh build) is requested.
                OverallStatsEntry? visible = null;
                for (int i = 0; i < OverallStatsOrder.Count; i++)
                {
                    var e = OverallStatsOrder[i];
                    if (e.Active) visible = e;
                    e.Active = false;
                }
                _overallKeptVisibleEntry = visible;
            }
            else
            {
                for (int i = 0; i < OverallStatsOrder.Count; i++)
                {
                    var e = OverallStatsOrder[i];
                    if (e.Active) SetEntryActive(e, false);
                }
            }
#if TSB_DIAG
            LogNote("overall", $"stats close parked entries={OverallStatsOrder.Count} roots={TotalOverallStatsRoots()} f={Time.frameCount}");
#endif
            return true;
        }
        catch (Exception ex)
        {
            LogError("overall-close-keep", ex);
            return false;
        }
    }
}
