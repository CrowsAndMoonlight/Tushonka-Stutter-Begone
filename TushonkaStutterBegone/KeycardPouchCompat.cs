using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Version-gated compatibility for Keycard Pouch 1.5.x (GUID local.spt.keycardpouch, assembly
/// KeycardPouch.Client). The mod inserts a synthetic key-pouch SlotView after the secure container in
/// ContainersPanel.Show (postfix) and removes it again in ContainersPanel.Close (postfix). TSB's
/// keep-alive skips the original ContainersPanel.Show/Close on its fast paths, but Harmony postfixes
/// still run: Keycard Pouch would remove the pouch slot on a TSB-skipped close and re-instantiate it
/// (with layout rebuilds) on every kept open, so the slot disappears after a kept-close + fast-show.
/// Shim: when TSB skipped its ContainersPanel.Show, PouchSlot.Place is skipped (the pouch slot is
/// already present in the kept panel); when TSB skipped ContainersPanel.Close, the first
/// PouchSlot.RemoveExisting call (Keycard Pouch's close postfix) is skipped so the pouch slot stays
/// in the kept panel. PouchSlot.Place's internal RemoveExisting call during a normal Show is never
/// skipped (flags reset on every Show/Close and the close-skip flag is consumed once).
/// PouchMapsView attaches to the pouch's ContainedGridsView and reparents its GridViews into its own
/// map-selector layout, which is incompatible with TSB's layout-pool recycling / GridView-clone pool
/// for those grids. TSB's layout/GridView pools stay active and exclude only pouch-owned layouts and
/// grids (template ID 6a1f0c0e0a11a00000000001 / grid IDs 6a1f0c0e0a11a000000000xx). Keep-alive,
/// prewarm, slot pooling and item-view deferral stay enabled. Unsupported versions or missing
/// methods/patches leave KnownActive false so CompatGuard's strict auto-fallback applies.
/// </summary>
internal static class KeycardPouchCompat
{
    private const string HarmonyId = Plugin.PluginGuid + ".keycardpouch";
    private const string AssemblyName = "KeycardPouch.Client";
    private const string OwnerId = "local.spt.keycardpouch";
    private const string PouchSlotTypeName = "KeycardPouch.PouchSlot";
    private const string PouchTemplateId = "6a1f0c0e0a11a00000000001";
    private const string PouchGridIdPrefix = "6a1f0c0e0a11a000000000";

    private static bool _checked;
    private static bool _skipPlace;
    private static bool _skipRemoveOnce;

    /// <summary>True when Keycard Pouch 1.5.x is loaded.</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the shim hooks are applied to Keycard Pouch's PouchSlot methods.</summary>
    internal static bool Applied { get; private set; }

    /// <summary>
    /// True only for a supported Keycard Pouch version whose patches are present and whose PouchSlot
    /// shim was applied. CompatGuard allows Keycard Pouch's Harmony owners only while this is true.
    /// </summary>
    internal static bool KnownActive => Detected && Applied;

    /// <summary>Feature groups folded while Keycard Pouch compatibility is active: none. The layout
    /// and GridView pools stay enabled and exclude pouch-owned views/grids at runtime.</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    /// <summary>True for Harmony patches applied from KeycardPouch.Client (GUID owner only when the patch assembly is unavailable).</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
    {
        if (!string.IsNullOrEmpty(assemblyName))
            return string.Equals(assemblyName, AssemblyName, StringComparison.OrdinalIgnoreCase);
        return string.Equals(owner, OwnerId, StringComparison.Ordinal);
    }

    internal static void EnsureApplied()
    {
        if (_checked) return;
        _checked = true;
        try
        {
            Assembly? asm = null;
            foreach (var candidate in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(candidate.GetName().Name, AssemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    asm = candidate;
                    break;
                }
            }
            if (asm == null)
            {
                ContainersPoolRuntime.LogNote("compat", "keycardpouch: not installed");
                return;
            }
            Detected = true;
            var ver = asm.GetName().Version;
            if (ver == null || ver.Major != 1 || ver.Minor != 5)
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }
            if (!HasModPatch(typeof(ContainersPanel), "Show") || !HasModPatch(typeof(ContainersPanel), "Close"))
            {
                EnableFallback("expected ContainersPanel.Show/Close patches not found");
                return;
            }

            Type? pouchSlot = asm.GetType(PouchSlotTypeName, throwOnError: false);
            MethodInfo? place = null;
            MethodInfo? removeExisting = null;
            if (pouchSlot != null)
            {
                foreach (var m in pouchSlot.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name == "Place")
                    {
                        var ps = m.GetParameters();
                        if (ps.Length == 3 && ps[0].ParameterType == typeof(ContainersPanel))
                        {
                            place = m;
                            break;
                        }
                    }
                }
                try
                {
                    removeExisting = pouchSlot.GetMethod(
                        "RemoveExisting",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null, new[] { typeof(Transform) }, null);
                }
                catch { removeExisting = null; }
            }
            if (place == null || removeExisting == null)
            {
                EnableFallback($"PouchSlot methods missing (Place={place != null}, RemoveExisting={removeExisting != null})");
                return;
            }

            var placePrefix = AccessTools.Method(typeof(KeycardPouchCompat), nameof(PlacePrefix));
            var removePrefix = AccessTools.Method(typeof(KeycardPouchCompat), nameof(RemovePrefix));
            if (placePrefix == null || removePrefix == null)
            {
                EnableFallback("shim prefix methods missing");
                return;
            }

            var harmony = new Harmony(HarmonyId);
            harmony.Patch(place, prefix: new HarmonyMethod(placePrefix));
            harmony.Patch(removeExisting, prefix: new HarmonyMethod(removePrefix));
            Applied = true;
            ContainersPoolRuntime.LogNote("compat", $"keycardpouch: version {ver}, shim applied to PouchSlot.Place/RemoveExisting (skip on TSB-skipped ContainersPanel Show/Close); layout + GridView pools active, pouch grids excluded from pooling");
        }
        catch (Exception ex)
        {
            EnableFallback("exception: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>True for the Keycard Pouch item (KeycardPouch's PouchMapsUi attaches PouchMapsView to
    /// its ContainedGridsView and reparents its GridViews). Such layouts must never be pooled/reused.</summary>
    internal static bool IsPouchItem(Item? item)
    {
        if (!KnownActive || item == null) return false;
        try { return string.Equals(item.StringTemplateId, PouchTemplateId, StringComparison.Ordinal); }
        catch { return false; }
    }

    /// <summary>True when the ContainedGridsView displays pouch map grids (grid IDs start with
    /// 6a1f0c0e0a11a000000000). Used as a belt-and-suspenders check on the recycle path.</summary>
    internal static bool ContainsPouchGrids(ContainedGridsView? view)
    {
        if (!KnownActive || view == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero) return false;
        try
        {
            var gvs = view.GridViews;
            if (gvs == null) return false;
            for (int i = 0; i < gvs.Length; i++)
            {
                var gv = gvs[i];
                if (gv == null || gv.Pointer == IntPtr.Zero) continue;
                var grid = gv.Grid;
                if (grid == null) continue;
                string id = grid.ID;
                if (!string.IsNullOrEmpty(id) && id.StartsWith(PouchGridIdPrefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch { }
        return false;
    }

    internal static void ResetForContainersShow()
    {
        _skipPlace = false;
        _skipRemoveOnce = false;
    }

    internal static void ResetForContainersClose()
    {
        _skipPlace = false;
        _skipRemoveOnce = false;
    }

    /// <summary>TSB's ContainersPanel.Show prefix skipped the original (kept player panel re-show).</summary>
    internal static void NoteContainersShowSkipped()
    {
        if (KnownActive) _skipPlace = true;
    }

    /// <summary>TSB's ContainersPanel.Close prefix skipped the original (kept player/corpse panel).</summary>
    internal static void NoteContainersCloseSkipped()
    {
        if (KnownActive) _skipRemoveOnce = true;
    }

    private static bool ConsumeSkipPlace()
    {
        if (!_skipPlace) return false;
        _skipPlace = false;
        return true;
    }

    private static bool ConsumeSkipRemove()
    {
        if (!_skipRemoveOnce) return false;
        _skipRemoveOnce = false;
        return true;
    }

    /// <summary>Prefix on KeycardPouch.PouchSlot.Place: skip when TSB kept the ContainersPanel.Show.</summary>
    private static bool PlacePrefix()
    {
        try { return !ConsumeSkipPlace(); }
        catch { return true; }
    }

    /// <summary>Prefix on KeycardPouch.PouchSlot.RemoveExisting: skip once when TSB kept the ContainersPanel.Close.</summary>
    private static bool RemovePrefix()
    {
        try { return !ConsumeSkipRemove(); }
        catch { return true; }
    }

    private static bool HasModPatch(Type type, string methodName)
    {
        try
        {
            var target = AccessTools.Method(type, methodName);
            if (target == null) return false;
            var info = Harmony.GetPatchInfo(target);
            if (info == null) return false;
            return HasOurPatch(info.Prefixes) || HasOurPatch(info.Postfixes) || HasOurPatch(info.Transpilers) || HasOurPatch(info.Finalizers);
        }
        catch { return false; }
    }

    private static bool HasOurPatch(System.Collections.Generic.IReadOnlyList<Patch>? patches)
    {
        if (patches == null) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            var p = patches[i];
            if (p == null) continue;
            if (string.Equals(p.owner, OwnerId, StringComparison.Ordinal)) return true;
            try
            {
                string? asm = p.PatchMethod?.DeclaringType?.Assembly.GetName().Name;
                if (string.Equals(asm, AssemblyName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
        }
        return false;
    }

    private static void EnableFallback(string reason)
    {
        Applied = false;
        ContainersPoolRuntime.LogNote("compat", $"keycardpouch: falling back to strict auto-fallback ({reason})");
    }
}
