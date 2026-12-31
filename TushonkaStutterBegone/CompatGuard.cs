using System.IO;
using System.Reflection;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Health;
using EFT.UI.Quests;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Global compatibility guard. TSB's optimizations intercept EFT inventory UI lifecycle methods
/// (skipping Show/Close, keeping roots active off-canvas, pooling/recycling views and deferring
/// item-view creation). Another mod whose Harmony patches touch the same code paths can break in
/// ways TSB cannot predict (missing gear/loot, stuck overlays, heavy UI). This guard scans Harmony
/// patch ownership at runtime and, whenever an unknown mod's Harmony patches touch TSB's UI targets
/// or any method of the sensitive EFT inventory UI classes, folds the affected TSB feature groups
/// back to vanilla behavior. Known-compatible mods (SPTushonka core, HealthyInventory 2.1.x,
/// LiveGearPreview 1.5.x, DynamicMaps 1.4.x, Keycard Pouch 1.5.x, LootRadius 1.6.x, UIFixes 7.0/7.1)
/// are allowlisted through CompatRegistry only while their version-gated compat shim is active; if
/// an unsupported version is installed the owner is treated as unknown and the strict fold applies.
/// </summary>
internal static class CompatGuard
{
    private const int ReleaseLogTriggerCap = 8;
    private const int RescanIntervalFrames = 600;

    private readonly struct Trigger
    {
        public readonly MethodBase Method;
        public readonly string Owner;
        public readonly string? Assembly;
        public readonly TsbFeature Fold;

        public Trigger(MethodBase method, string owner, string? assembly, TsbFeature fold)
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
    private static TsbFeature _blocked;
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
        _blocked = TsbFeature.None;
        _scanning = false;
        _scannedOnce = false;
        _lastScanFrame = -1000000;
        Targets.Clear();
        TargetSet.Clear();
        SeenTriggers.Clear();
        PluginByAssembly.Clear();
        _pluginsMapped = false;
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

    internal static bool Allows(TsbFeature feature)
    {
        if ((_blocked & feature) != 0) return false;
        if ((CompatRegistry.FoldFeatures & feature) != 0) return false;
        return true;
    }

    internal static string DescribeBlocked()
    {
        var mask = _blocked | CompatRegistry.FoldFeatures;
        return mask == TsbFeature.None ? "none" : FoldNames(mask);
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
            TsbFeature found = TsbFeature.None;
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
                    if (mask == TsbFeature.None) continue;
                    ScanMethod(method, mask, ref found, fresh);
                }
            }
            catch (Exception ex)
            {
                LogCompatNote("compat", $"auto-fallback: neighborhood scan failed: {ex.GetType().Name}: {ex.Message}");
            }

            TsbFeature added = found & ~_blocked;
            if (added != TsbFeature.None)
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
    /// TsbFeature groups folded when an unknown Harmony owner touches this method. The pure
    /// <see cref="FoldPolicy"/> table maps hooked methods to their affected feature groups (method-level)
    /// and falls back to a conservative per-class mask for other methods, walking the declaring-type
    /// chain so compiler-generated nested classes (closures/display classes) map to their outer class.
    /// </summary>
    private static TsbFeature FoldForMethod(MethodBase? method)
    {
        if (method == null) return TsbFeature.None;
        try
        {
            return FoldPolicy.ForMethod(method.DeclaringType?.FullName, method.Name);
        }
        catch { }
        return TsbFeature.None;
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
    /// Known-compatible owner check. Trusts SPTushonka's own assemblies/owners; version-gated compat
    /// mods are allowlisted by CompatRegistry only while their shim reports itself supported and active.
    /// Everything else is unknown and triggers the strict fold.
    /// </summary>
    private static bool IsKnownCompatiblePatch(Patch patch, MethodBase method)
    {
        string? owner = patch.owner;
        if (IsTsbOwner(owner)) return true;
        string? asm = PatchAssembly(patch);
        if (!string.IsNullOrEmpty(asm) && asm!.StartsWith("SPTushonka", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(owner))
        {
            if (owner!.StartsWith("com.sptushonka", StringComparison.OrdinalIgnoreCase)) return true;
            if (owner == "GameStartedPatch" && method.DeclaringType == typeof(GameWorld) && method.Name == "OnGameStarted") return true;
        }
        return CompatRegistry.IsKnownPatch(owner, asm);
    }

    // ---- Scanning ----

    private static void ScanMethod(MethodBase method, TsbFeature foldMask, ref TsbFeature found, List<Trigger> fresh)
    {
        if (foldMask == TsbFeature.None) return;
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

    private static void ScanPatches(MethodBase method, TsbFeature foldMask, System.Collections.Generic.IReadOnlyList<Patch>? patches, ref TsbFeature found, List<Trigger> fresh)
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
                if (FoldPolicy.HasTypeRule(outer.FullName)) { typeName = outer.Name; break; }
            }
        }
        return typeName + "." + method.Name;
    }

    private static string FoldNames(TsbFeature mask)
    {
        var parts = new List<string>(8);
        if ((mask & TsbFeature.KeepScreen) != 0) parts.Add("screen-keep");
        if ((mask & TsbFeature.KeepHud) != 0) parts.Add("hud-keep");
        if ((mask & TsbFeature.KeepCorpse) != 0) parts.Add("corpse-keep");
        if ((mask & TsbFeature.KeepPanels) != 0) parts.Add("panel-keep");
        if ((mask & TsbFeature.KeepQuickAccess) != 0) parts.Add("quick-access-keep");
        if ((mask & TsbFeature.KeepHealth) != 0) parts.Add("health-keep");
        if ((mask & TsbFeature.KeepQuestWarning) != 0) parts.Add("quest-warning-keep");
        if ((mask & TsbFeature.Prewarm) != 0) parts.Add("prewarm");
        if ((mask & FoldPolicy.DeferralMask) != 0) parts.Add("deferral");
        if ((mask & TsbFeature.SlotPool) != 0) parts.Add("slot-pool");
        if ((mask & TsbFeature.GridPool) != 0) parts.Add("layout-pool");
        if ((mask & TsbFeature.GridViewPool) != 0) parts.Add("gridview-pool");
        if ((mask & TsbFeature.PrepareRepair) != 0) parts.Add("prepare-repair");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    // ---- Loaded-plugin resolution (release warnings + diagnostic reports) ----

    private static readonly Dictionary<string, string> PluginByAssembly = new(StringComparer.OrdinalIgnoreCase);
    private static bool _pluginsMapped;

    private static void EnsurePluginMap()
    {
        if (_pluginsMapped) return;
        _pluginsMapped = true;
        try
        {
            var plugins = IL2CPPChainloader.Instance?.Plugins;
            if (plugins == null) return;
            foreach (var kv in plugins)
            {
                var info = kv.Value;
                var meta = info?.Metadata;
                if (meta == null) continue;
                string label = meta.Name + " " + meta.Version + " [" + meta.GUID + "]";
                string? asm = null;
                try { if (info!.Instance != null) asm = info.Instance.GetType().Assembly.GetName().Name; } catch { }
                if (string.IsNullOrEmpty(asm))
                {
                    try { if (!string.IsNullOrEmpty(info!.Location)) asm = Path.GetFileNameWithoutExtension(info.Location); } catch { }
                }
                if (!string.IsNullOrEmpty(asm) && !PluginByAssembly.ContainsKey(asm!)) PluginByAssembly[asm!] = label;
            }
        }
        catch { }
    }

    private static string ResolvePluginLabel(string? assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName)) return "";
        EnsurePluginMap();
        return PluginByAssembly.TryGetValue(assemblyName!, out var label) ? label : "";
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
                if (t.Fold == TsbFeature.None) continue;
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
                    string plugin = ResolvePluginLabel(t.Assembly);
                    string origin = plugin.Length > 0
                        ? "plugin '" + plugin + "', assembly '" + (t.Assembly ?? "?") + "'"
                        : "assembly '" + (t.Assembly ?? "?") + "'";
                    msg = "compatibility fallback: unknown Harmony owner '" + t.Owner + "' (" + origin + ") patched " + MethodLabel(t.Method) + " -> folded " + FoldNames(t.Fold);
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
                if (matched == 0) matched = TryPatchSimulatedNeighbors(token, prefix);
                if (matched == 0) ContainersPoolRuntime.LogNote("compat", $"diag simulation: target '{token}' not found among TSB targets or sensitive classes");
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

    private static readonly (string Name, Type Type)[] DiagSensitiveTypes =
    {
        ("InventoryScreen", typeof(InventoryScreen)),
        ("ItemsPanel", typeof(ItemsPanel)),
        ("UIScreen", typeof(UIScreen)),
        ("EquipmentTab", typeof(EquipmentTab)),
        ("ContainersPanel", typeof(ContainersPanel)),
        ("ComplexStashPanel", typeof(ComplexStashPanel)),
        ("SimpleStashPanel", typeof(SimpleStashPanel)),
        ("InventoryScreenQuickAccessPanel", typeof(InventoryScreenQuickAccessPanel)),
        ("UIInputNode", typeof(UIInputNode)),
        ("HealthParametersPanel", typeof(HealthParametersPanel)),
        ("InventoryScreenHealthPanel", typeof(InventoryScreenHealthPanel)),
        ("MainQuestUnreadWarning", typeof(MainQuestUnreadWarning)),
        ("TabGroup", typeof(TabGroup)),
        ("UIElement", typeof(UIElement)),
        ("GridView", typeof(GridView)),
        ("SlotView", typeof(SlotView)),
        ("SearchableSlotView", typeof(SearchableSlotView)),
        ("ContainedGridsView", typeof(ContainedGridsView)),
        ("GeneratedGridsView", typeof(GeneratedGridsView)),
        ("SearchableItemView", typeof(SearchableItemView)),
        ("GameObject", typeof(GameObject)),
    };

    /// <summary>Diagnostic-only: resolves a Type.Method token on sensitive EFT UI classes (not just TSB targets)
    /// so the method-level fold policy can be exercised for neighbor methods.</summary>
    private static int TryPatchSimulatedNeighbors(string token, MethodInfo prefix)
    {
        int dot = token.LastIndexOf('.');
        if (dot <= 0 || dot >= token.Length - 1) return 0;
        string typePart = token.Substring(0, dot);
        string methodName = token.Substring(dot + 1);
        int simpleDot = typePart.LastIndexOf('.');
        string simpleType = simpleDot >= 0 ? typePart.Substring(simpleDot + 1) : typePart;
        Type? type = null;
        for (int i = 0; i < DiagSensitiveTypes.Length; i++)
        {
            var entry = DiagSensitiveTypes[i];
            if (string.Equals(entry.Name, simpleType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Type.FullName, typePart, StringComparison.OrdinalIgnoreCase))
            {
                type = entry.Type;
                break;
            }
        }
        if (type == null) return 0;
        int matched = 0;
        MethodInfo[] methods;
        try
        {
            methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        }
        catch { return 0; }
        for (int i = 0; i < methods.Length; i++)
        {
            var m = methods[i];
            if (m == null || !string.Equals(m.Name, methodName, StringComparison.OrdinalIgnoreCase)) continue;
            if (m.IsAbstract || m.IsGenericMethodDefinition || m.ContainsGenericParameters) continue;
            try
            {
                _simulationHarmony!.Patch(m, prefix: new HarmonyMethod(prefix));
                matched++;
                ContainersPoolRuntime.LogNote("compat", $"diag simulation: unknown owner 'tsb.diag.simulation' attached to {MethodLabel(m)}");
            }
            catch (Exception ex)
            {
                ContainersPoolRuntime.LogNote("compat", $"diag simulation: patch failed on {MethodLabel(m)}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        return matched;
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
            string? plugin = ResolvePluginLabel(a.Assembly);
            string pluginPart = plugin.Length > 0 ? "plugin=" + plugin + ", " : "";
            parts.Add($"{kv.Key}[{pluginPart}asm={a.Assembly ?? "?"}, pre={a.Pre}, post={a.Post}, transpiler={a.Transpiler}, finalizer={a.Finalizer}, ilmanip={a.IlManip}, {(a.Unknown ? "UNKNOWN" : "known")}]");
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
                if (anyUnknown && FoldForMethod(method) != TsbFeature.None) unknownSources++;
                ContainersPoolRuntime.LogNote("compat", $"harmony shared target {MethodLabel(method)}: other owners = {detail}");
            }
            try
            {
                foreach (var method in Harmony.GetAllPatchedMethods())
                {
                    if (TargetSet.Contains(method)) continue;
                    var mask = FoldForMethod(method);
                    if (mask == TsbFeature.None) continue;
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
            if (t.Fold == TsbFeature.None) continue;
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
