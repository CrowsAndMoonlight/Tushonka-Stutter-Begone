using System.Reflection;
using BepInEx.Logging;
using EFT;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Health;
using EFT.UI.Quests;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;
#if TSB_PROFILING || TSB_DIAG
using BepInEx.Unity.IL2CPP;
#endif

namespace TushonkaStutterBegone;

/// <summary>
/// Global compatibility guard. TSB's optimizations intercept EFT inventory UI lifecycle methods
/// (skipping Show/Close, keeping roots active off-canvas, pooling/recycling views and deferring
/// item-view creation). Another mod whose Harmony patches touch the same code paths can break in
/// ways TSB cannot predict (missing gear/loot, stuck overlays, heavy UI). This guard scans Harmony
/// patch ownership at runtime and, whenever an unknown mod's Harmony patches touch TSB's UI targets
/// or any method of the sensitive EFT inventory UI classes, folds the affected TSB feature groups
/// back to vanilla behavior. Known-compatible mods (SPTushonka core, HealthyInventory 2.1.x,
/// LiveGearPreview 1.5.x, DynamicMaps 1.4.x) are allowlisted only while their version-gated compat
/// shim is active; if an unsupported version is installed the owner is treated as unknown and the
/// strict fold applies.
/// </summary>
internal static class CompatGuard
{
    [Flags]
    internal enum Feature
    {
        None = 0,
        KeepAlive = 1,      // keep-alive/fast-show/corpse hold/HUD keep/ItemsPanel keep-active + all prewarm/prebuild
        GridDeferral = 2,   // deferred GridView item-view creation
        SlotDeferral = 4,   // deferred SlotView icon creation
        SlotPool = 8,       // pooled SlotViews (ContainersPanel.InstantiateSlotView + Close reclaim)
        GridPool = 16,      // pooled ContainedGridsView layouts + SearchableItemView cleanup interception
        GridViewPool = 32,  // pooled GridView clones (GeneratedGridsView.Show)
        PrepareRepair = 64, // GridView.PrepareItems "Collection was modified" recovery finalizer
    }

    private const Feature DeferralMask = Feature.GridDeferral | Feature.SlotDeferral;
    private const Feature PoolMask = Feature.SlotPool | Feature.GridPool | Feature.GridViewPool | Feature.PrepareRepair;
    private const Feature LifecycleFold = Feature.KeepAlive | DeferralMask;
    private const Feature AllFold = Feature.KeepAlive | DeferralMask | PoolMask;
    private const int ReleaseLogTriggerCap = 8;
    private const int RescanIntervalFrames = 600;

    private readonly struct Trigger
    {
        public readonly MethodBase Method;
        public readonly string Owner;
        public readonly string? Assembly;
        public readonly Feature Fold;

        public Trigger(MethodBase method, string owner, string? assembly, Feature fold)
        {
            Method = method;
            Owner = owner;
            Assembly = assembly;
            Fold = fold;
        }
    }

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _autoFallback = true;
    private static Feature _blocked;
    private static bool _scanning;
    private static bool _scannedOnce;
    private static int _lastScanFrame = -1000000;
    private static readonly List<MethodBase> Targets = new();
    private static readonly HashSet<MethodBase> TargetSet = new();
    private static readonly HashSet<(MethodBase Method, string Owner)> SeenTriggers = new();
#if !TSB_PROFILING && !TSB_DIAG
    private static int _releaseLinesLogged;
    private static bool _releaseCapLogged;
#endif
#if TSB_PROFILING || TSB_DIAG
    private static bool _diagReportLogged;
    private static Harmony? _simulationHarmony;
#endif

    internal static void Initialize(ManualLogSource log, bool autoFallback)
    {
        _log = log;
        _autoFallback = autoFallback;
        _initialized = true;
        _blocked = Feature.None;
        _scanning = false;
        _scannedOnce = false;
        _lastScanFrame = -1000000;
        Targets.Clear();
        TargetSet.Clear();
        SeenTriggers.Clear();
#if !TSB_PROFILING && !TSB_DIAG
        _releaseLinesLogged = 0;
        _releaseCapLogged = false;
#endif
#if TSB_PROFILING || TSB_DIAG
        _diagReportLogged = false;
        _simulationHarmony = null;
#endif
    }

    /// <summary>Records a TSB-patched Harmony target so the guard can inspect it directly.</summary>
    internal static void RegisterTarget(MethodBase? target)
    {
        if (target == null) return;
        if (TargetSet.Add(target)) Targets.Add(target);
    }

    internal static bool Allows(Feature feature)
    {
        if ((_blocked & feature) != 0) return false;
        if ((KeycardPouchCompat.FoldFeatures & feature) != 0) return false;
        if ((LootRadiusCompat.FoldFeatures & feature) != 0) return false;
        return true;
    }

    internal static bool KeepAliveAllowed => Allows(Feature.KeepAlive);

    internal static string DescribeBlocked()
    {
        var mask = _blocked | KeycardPouchCompat.FoldFeatures | LootRadiusCompat.FoldFeatures;
        return mask == Feature.None ? "none" : FoldNames(mask);
    }

    /// <summary>Called once per frame from ContainersPoolRuntime.Tick after the compat shims were applied.</summary>
    internal static void Tick()
    {
#if !TSB_PROFILING && !TSB_DIAG
        if (!_initialized || !_autoFallback) return;
#else
        if (!_initialized) return;
#endif
        int frame = Time.frameCount;
        if (!_scannedOnce)
        {
            _scannedOnce = true;
            Evaluate("first-frame");
            return;
        }
        if (frame >= _lastScanFrame && frame - _lastScanFrame >= RescanIntervalFrames)
            Evaluate("rescan");
    }

    /// <summary>
    /// Scans Harmony ownership, updates the sticky fold mask and applies any new fallback. Evaluated
    /// at the first frame (all plugins loaded, in the menu), at each raid start before prewarm is
    /// scheduled, and by a low-frequency rescan while running to catch mods that patch lazily.
    /// </summary>
    internal static void Evaluate(string reason)
    {
        if (!_initialized || _scanning) return;
        _scanning = true;
        _lastScanFrame = Time.frameCount;
        _scannedOnce = true;
        try
        {
#if TSB_PROFILING || TSB_DIAG
            bool firstDiagReport = !_diagReportLogged;
            if (!_autoFallback)
            {
                // Diagnostic builds still report Harmony ownership/classification when fallback is off.
                LogDiagReportOnce();
                return;
            }
#endif
#if !TSB_PROFILING && !TSB_DIAG
            if (!_autoFallback) return;
#endif
            Feature found = Feature.None;
            var fresh = new List<Trigger>();

            // 1. Exact TSB Harmony targets registered while loading.
            for (int i = 0; i < Targets.Count; i++)
            {
                var target = Targets[i];
                ScanMethod(target, FoldForMethod(target), ref found, fresh);
            }

            // 2. Neighborhood: every Harmony-patched method of a sensitive EFT inventory UI class
            //    (including compiler-generated closures mapped to their outer type).
            try
            {
                foreach (var method in Harmony.GetAllPatchedMethods())
                {
                    if (TargetSet.Contains(method)) continue;
                    var mask = FoldForMethod(method);
                    if (mask == Feature.None) continue;
                    ScanMethod(method, mask, ref found, fresh);
                }
            }
            catch (Exception ex)
            {
                LogCompatNote("compat", $"auto-fallback: neighborhood scan failed: {ex.GetType().Name}: {ex.Message}");
            }

            Feature added = found & ~_blocked;
            if (added != Feature.None)
            {
                _blocked |= added;
#if TSB_PROFILING || TSB_DIAG
                if (firstDiagReport) LogDiagReportOnce();
                else LogDiagTriggers(fresh);
                ContainersPoolRuntime.OnCompatFallback(added);
#else
                LogReleaseTriggers(fresh);
                ContainersPoolRuntime.OnCompatFallback(added);
#endif
            }
            else
            {
#if TSB_PROFILING || TSB_DIAG
                if (firstDiagReport) LogDiagReportOnce();
                else if (fresh.Count > 0) LogDiagTriggers(fresh);
#else
                if (fresh.Count > 0) LogReleaseTriggers(fresh);
#endif
            }
        }
        catch (Exception ex)
        {
            LogCompatNote("compat", $"auto-fallback: evaluation failed ({reason}): {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _scanning = false;
        }
    }

    // ---- Classification ----

    /// <summary>
    /// Feature groups folded when an unknown Harmony owner touches this method. Walks the declaring
    /// type chain so compiler-generated nested classes (closures/display classes) map to their outer
    /// sensitive UI class. GameObject.get_activeSelf folds keep-alive directly; GameWorld.OnGameStarted
    /// and any other non-sensitive target fold nothing (the postfix __runOriginal guard covers skipped
    /// originals).
    /// </summary>
    private static Feature FoldForMethod(MethodBase? method)
    {
        if (method == null) return Feature.None;
        try
        {
            Type? t = method.DeclaringType;
            for (int depth = 0; t != null && depth < 8; depth++, t = t.DeclaringType)
            {
                var mask = SensitiveMask(t);
                if (mask != Feature.None) return mask;
            }
            if (method.DeclaringType == typeof(GameObject) && method.Name == "get_activeSelf")
                return Feature.KeepAlive;
        }
        catch { }
        return Feature.None;
    }

    private static Feature SensitiveMask(Type t)
    {
        // Lifecycle classes: fold keep-alive/prewarm + deferral (the deferral windows are armed from
        // these Show/Update lifecycle hooks and foreign postfixes may expect complete item views).
        if (t == typeof(InventoryScreen)) return LifecycleFold;
        if (t == typeof(ItemsPanel)) return LifecycleFold;
        if (t == typeof(UIScreen)) return LifecycleFold;
        if (t == typeof(EquipmentTab)) return LifecycleFold;
        if (t == typeof(ComplexStashPanel)) return LifecycleFold;
        if (t == typeof(SimpleStashPanel)) return LifecycleFold;
        if (t == typeof(InventoryScreenQuickAccessPanel)) return LifecycleFold;
        if (t == typeof(UIInputNode)) return LifecycleFold;
        if (t == typeof(HealthParametersPanel)) return LifecycleFold;
        if (t == typeof(InventoryScreenHealthPanel)) return LifecycleFold;
        if (t == typeof(MainQuestUnreadWarning)) return LifecycleFold;
        if (t == typeof(TabGroup)) return LifecycleFold;

        // ContainersPanel hosts the slot-view pool as well.
        if (t == typeof(ContainersPanel)) return LifecycleFold | Feature.SlotPool;

        // UIElement.Close is the shared chokepoint used by the layout pool cleanup interception:
        // fold everything for an unknown owner here.
        if (t == typeof(UIElement)) return AllFold;

        // Grid / slot classes feed prewarm, deferral, pooling and the PrepareItems repair finalizer.
        if (t == typeof(GridView)) return AllFold;
        if (t == typeof(SlotView)) return AllFold;
        if (t == typeof(SearchableSlotView)) return AllFold;
        if (t == typeof(ContainedGridsView)) return AllFold;
        if (t == typeof(GeneratedGridsView)) return AllFold;
        if (t == typeof(SearchableItemView)) return AllFold;

        return Feature.None;
    }

    private static bool IsTsbOwner(string? owner)
    {
        return owner == Plugin.PluginGuid
            || owner == Plugin.PluginGuid + ".dynamicmaps"
            || owner == Plugin.PluginGuid + ".healthyinventory"
            || owner == Plugin.PluginGuid + ".livegearpreview"
            || owner == Plugin.PluginGuid + ".keycardpouch";
    }

    private static string? PatchAssembly(Patch patch)
    {
        try
        {
            var mi = patch.PatchMethod;
            var dt = mi?.DeclaringType;
            return dt?.Assembly.GetName().Name;
        }
        catch { return null; }
    }

    /// <summary>
    /// Known-compatible owner check. Trusts SPTushonka's own assemblies/owners; allows
    /// HealthyInventory / LiveGearPreview / DynamicMaps only while their version-gated compat shim
    /// reports itself supported and active. Everything else is unknown and triggers the strict fold.
    /// </summary>
    private static bool IsKnownCompatiblePatch(Patch patch, MethodBase method)
    {
        string? owner = patch.owner;
        if (IsTsbOwner(owner)) return true;
        string? asm = PatchAssembly(patch);
        if (!string.IsNullOrEmpty(asm))
        {
            if (asm!.StartsWith("SPTushonka", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(asm, "HealthyInventory", StringComparison.OrdinalIgnoreCase)) return HealthyInventoryCompat.KnownActive;
            if (string.Equals(asm, "LiveGearPreview", StringComparison.OrdinalIgnoreCase)) return LiveGearPreviewCompat.KnownActive;
            if (string.Equals(asm, "DynamicMaps", StringComparison.OrdinalIgnoreCase)) return DynamicMapsCompat.KnownActive;
            if (string.Equals(asm, "KeycardPouch.Client", StringComparison.OrdinalIgnoreCase)) return KeycardPouchCompat.KnownActive;
            if (string.Equals(asm, "DrakiaXYZ-LootRadius", StringComparison.OrdinalIgnoreCase)) return LootRadiusCompat.KnownActive;
        }
        if (!string.IsNullOrEmpty(owner))
        {
            if (owner!.StartsWith("com.sptushonka", StringComparison.OrdinalIgnoreCase)) return true;
            if (owner == "GameStartedPatch" && method.DeclaringType == typeof(GameWorld) && method.Name == "OnGameStarted") return true;
            if (owner == "com.mybutthasarash.healthyinventory") return HealthyInventoryCompat.KnownActive;
            if (owner == "com.mio.spt.livegearpreview") return LiveGearPreviewCompat.KnownActive;
            if (owner == "local.spt.keycardpouch") return KeycardPouchCompat.KnownActive;
            if (owner == "xyz.drakia.lootradius" || owner == "LootPanelOpenPatch" || owner == "QuestItemDragPatch" || owner == "DropItemHighlightPatch")
                return LootRadiusCompat.KnownActive;
        }
        return false;
    }

    // ---- Scanning ----

    private static void ScanMethod(MethodBase method, Feature foldMask, ref Feature found, List<Trigger> fresh)
    {
        if (foldMask == Feature.None) return;
        HarmonyLib.Patches? info;
        try { info = Harmony.GetPatchInfo(method); }
        catch { return; }
        if (info == null) return;
        ScanPatches(method, foldMask, info.Prefixes, ref found, fresh);
        ScanPatches(method, foldMask, info.Postfixes, ref found, fresh);
        ScanPatches(method, foldMask, info.Transpilers, ref found, fresh);
        ScanPatches(method, foldMask, info.Finalizers, ref found, fresh);
        ScanPatches(method, foldMask, info.ILManipulators, ref found, fresh);
    }

    private static void ScanPatches(MethodBase method, Feature foldMask, System.Collections.Generic.IReadOnlyList<Patch>? patches, ref Feature found, List<Trigger> fresh)
    {
        if (patches == null) return;
        for (int i = 0; i < patches.Count; i++)
        {
            var patch = patches[i];
            if (patch == null) continue;
            if (IsTsbOwner(patch.owner)) continue;
            if (IsKnownCompatiblePatch(patch, method)) continue;
            found |= foldMask;
            string owner = patch.owner ?? "?";
            if (SeenTriggers.Add((method, owner)))
                fresh.Add(new Trigger(method, owner, PatchAssembly(patch), foldMask));
        }
    }

    // ---- Shared label helpers (release + diagnostic) ----

    private static string MethodLabel(MethodBase method)
    {
        var t = method.DeclaringType;
        string typeName = t != null ? t.Name : "?";
        if (t != null && (t.Name.StartsWith("<", StringComparison.Ordinal) || t.Name.Contains("__c") || t.Name.Contains("DisplayClass")))
        {
            for (var outer = t.DeclaringType; outer != null; outer = outer.DeclaringType)
            {
                if (SensitiveMask(outer) != Feature.None) { typeName = outer.Name; break; }
            }
        }
        return typeName + "." + method.Name;
    }

    private static string FoldNames(Feature mask)
    {
        var parts = new List<string>(6);
        if ((mask & Feature.KeepAlive) != 0) parts.Add("keep-alive+prewarm");
        if ((mask & DeferralMask) != 0) parts.Add("deferral");
        if ((mask & Feature.SlotPool) != 0) parts.Add("slot-pool");
        if ((mask & Feature.GridPool) != 0) parts.Add("layout-pool");
        if ((mask & Feature.GridViewPool) != 0) parts.Add("gridview-pool");
        if ((mask & Feature.PrepareRepair) != 0) parts.Add("prepare-repair");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    // ---- Release logging (silent unless an unknown owner folds something; bounded, deduplicated) ----

#if !TSB_PROFILING && !TSB_DIAG
    private static void LogReleaseTriggers(List<Trigger> fresh)
    {
        try
        {
            for (int i = 0; i < fresh.Count; i++)
            {
                var t = fresh[i];
                if (t.Fold == Feature.None) continue;
                string? msg = null;
                if (_releaseLinesLogged >= ReleaseLogTriggerCap)
                {
                    if (!_releaseCapLogged)
                    {
                        _releaseCapLogged = true;
                        msg = "compatibility fallback: additional unknown Harmony patch triggers suppressed (log cap " + ReleaseLogTriggerCap + " reached)";
                    }
                    else return;
                }
                else
                {
                    _releaseLinesLogged++;
                    msg = "compatibility fallback: unknown Harmony owner '" + t.Owner + "' (assembly '" + (t.Assembly ?? "?") + "') patched " + MethodLabel(t.Method) + " -> folded " + FoldNames(t.Fold);
                }
                _log?.LogWarning(msg);
            }
        }
        catch { }
    }
#endif


    // ---- Diagnostic logging / simulation (diag + profiling builds only) ----

#if TSB_PROFILING || TSB_DIAG
    internal static void InitDiagnosticSimulation(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        try
        {
            var prefix = AccessTools.Method(typeof(CompatGuard), nameof(SimulatedOwnerPrefix));
            if (prefix == null)
            {
                ContainersPoolRuntime.LogNote("compat", "diag simulation: prefix method not found");
                return;
            }
            _simulationHarmony ??= new Harmony("tsb.diag.simulation");
            var tokens = spec!.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i].Trim();
                if (token.Length == 0) continue;
                int matched = 0;
                for (int t = 0; t < Targets.Count; t++)
                {
                    var target = Targets[t];
                    if (!MatchesSimulationToken(target, token)) continue;
                    try
                    {
                        _simulationHarmony.Patch(target, prefix: new HarmonyMethod(prefix));
                        matched++;
                        ContainersPoolRuntime.LogNote("compat", $"diag simulation: unknown owner 'tsb.diag.simulation' attached to {MethodLabel(target)}");
                    }
                    catch (Exception ex)
                    {
                        ContainersPoolRuntime.LogNote("compat", $"diag simulation: patch failed on {MethodLabel(target)}: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                if (matched == 0) ContainersPoolRuntime.LogNote("compat", $"diag simulation: target '{token}' not found among TSB targets");
            }
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogNote("compat", $"diag simulation failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool SimulatedOwnerPrefix() => true;

    private static bool MatchesSimulationToken(MethodBase target, string token)
    {
        var dt = target.DeclaringType;
        if (dt == null) return false;
        string simple = dt.Name + "." + target.Name;
        if (string.Equals(simple, token, StringComparison.OrdinalIgnoreCase)) return true;
        if (dt.FullName != null && string.Equals(dt.FullName + "." + target.Name, token, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(MethodLabel(target), token, StringComparison.OrdinalIgnoreCase);
    }

    private static void LogLoadedPlugins()
    {
        var loader = IL2CPPChainloader.Instance;
        var plugins = loader?.Plugins;
        if (plugins == null)
        {
            ContainersPoolRuntime.LogNote("compat", "loaded plugins: unavailable");
            return;
        }
        var lines = new List<string>(plugins.Count);
        foreach (var kv in plugins)
        {
            var meta = kv.Value?.Metadata;
            if (meta == null) continue;
            lines.Add($"{meta.Name} {meta.Version} [{meta.GUID}]");
        }
        lines.Sort(StringComparer.OrdinalIgnoreCase);
        ContainersPoolRuntime.LogNote("compat", $"loaded plugins ({lines.Count}): {string.Join("; ", lines)}");
    }

    private sealed class OwnerAcc
    {
        public string? Assembly;
        public int Pre;
        public int Post;
        public int Transpiler;
        public int Finalizer;
        public int IlManip;
        public bool Unknown;
    }

    private static void AccumulatePatches(System.Collections.Generic.IReadOnlyList<Patch>? patches, int kind, MethodBase method, Dictionary<string, OwnerAcc> acc)
    {
        if (patches == null) return;
        for (int i = 0; i < patches.Count; i++)
        {
            var p = patches[i];
            if (p == null) continue;
            string? owner = p.owner;
            if (IsTsbOwner(owner)) continue;
            string key = owner ?? "?";
            if (!acc.TryGetValue(key, out var a))
            {
                a = new OwnerAcc { Assembly = PatchAssembly(p) };
                acc[key] = a;
            }
            if (a.Assembly == null) a.Assembly = PatchAssembly(p);
            if (!IsKnownCompatiblePatch(p, method)) a.Unknown = true;
            switch (kind)
            {
                case 0: a.Pre++; break;
                case 1: a.Post++; break;
                case 2: a.Transpiler++; break;
                case 3: a.Finalizer++; break;
                default: a.IlManip++; break;
            }
        }
    }

    private static string? DescribeForeignPatches(MethodBase method, HarmonyLib.Patches info, out bool anyUnknown)
    {
        anyUnknown = false;
        var acc = new Dictionary<string, OwnerAcc>(StringComparer.Ordinal);
        AccumulatePatches(info.Prefixes, 0, method, acc);
        AccumulatePatches(info.Postfixes, 1, method, acc);
        AccumulatePatches(info.Transpilers, 2, method, acc);
        AccumulatePatches(info.Finalizers, 3, method, acc);
        AccumulatePatches(info.ILManipulators, 4, method, acc);
        if (acc.Count == 0) return null;
        var parts = new List<string>(acc.Count);
        foreach (var kv in acc)
        {
            var a = kv.Value;
            if (a.Unknown) anyUnknown = true;
            parts.Add($"{kv.Key}[asm={a.Assembly ?? "?"}, pre={a.Pre}, post={a.Post}, transpiler={a.Transpiler}, finalizer={a.Finalizer}, ilmanip={a.IlManip}, {(a.Unknown ? "UNKNOWN" : "known")}]");
        }
        return string.Join(", ", parts);
    }

    private static void LogDiagReportOnce()
    {
        if (_diagReportLogged) return;
        _diagReportLogged = true;
        if (!_autoFallback)
            ContainersPoolRuntime.LogNote("compat", "auto-fallback disabled by config (report only, nothing folded)");
        try { LogLoadedPlugins(); }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("compat", "loaded plugins failed: " + ex.GetType().Name + ": " + ex.Message); }
        try
        {
            int shared = 0, neighborhood = 0, unknownSources = 0;
            for (int i = 0; i < Targets.Count; i++)
            {
                var method = Targets[i];
                HarmonyLib.Patches? info;
                try { info = Harmony.GetPatchInfo(method); } catch { continue; }
                if (info == null) continue;
                string? detail = DescribeForeignPatches(method, info, out bool anyUnknown);
                if (detail == null) continue;
                shared++;
                // Non-folded targets (GameWorld.OnGameStarted) only have the __runOriginal postfix guard;
                // unknown owners there do not trigger fallback.
                if (anyUnknown && FoldForMethod(method) != Feature.None) unknownSources++;
                ContainersPoolRuntime.LogNote("compat", $"harmony shared target {MethodLabel(method)}: other owners = {detail}");
            }
            try
            {
                foreach (var method in Harmony.GetAllPatchedMethods())
                {
                    if (TargetSet.Contains(method)) continue;
                    var mask = FoldForMethod(method);
                    if (mask == Feature.None) continue;
                    HarmonyLib.Patches? info;
                    try { info = Harmony.GetPatchInfo(method); } catch { continue; }
                    if (info == null) continue;
                    string? detail = DescribeForeignPatches(method, info, out bool anyUnknown);
                    if (detail == null) continue;
                    neighborhood++;
                    if (anyUnknown)
                    {
                        unknownSources++;
                        ContainersPoolRuntime.LogNote("compat", $"harmony neighbor {MethodLabel(method)} (unknown owner -> fold {FoldNames(mask)}): other owners = {detail}");
                    }
                    else
                    {
                        ContainersPoolRuntime.LogNote("compat", $"harmony neighbor {MethodLabel(method)} (known owner): other owners = {detail}");
                    }
                }
            }
            catch (Exception ex)
            {
                ContainersPoolRuntime.LogNote("compat", "harmony neighbor report failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            ContainersPoolRuntime.LogNote("compat", $"harmony conflict report: {shared} TSB target(s) shared, {neighborhood} sensitive neighbor method(s), {unknownSources} unknown trigger source(s), autoFallback={_autoFallback}, blocked={DescribeBlocked()}");
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogNote("compat", "harmony report failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void LogDiagTriggers(List<Trigger> fresh)
    {
        for (int i = 0; i < fresh.Count; i++)
        {
            var t = fresh[i];
            if (t.Fold == Feature.None) continue;
            ContainersPoolRuntime.LogNote("compat", $"auto-fallback: unknown owner '{t.Owner}' (asm={t.Assembly ?? "?"}) on {MethodLabel(t.Method)} -> folded {FoldNames(t.Fold)}");
        }
    }
#endif

    [System.Diagnostics.Conditional("TSB_PROFILING")]
    [System.Diagnostics.Conditional("TSB_DIAG")]
    private static void LogCompatNote(string context, string message)
    {
#if TSB_PROFILING || TSB_DIAG
        ContainersPoolRuntime.LogNote(context, message);
#endif
    }
}
