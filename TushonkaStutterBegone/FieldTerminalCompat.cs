using System.Reflection;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;

namespace TushonkaStutterBegone;

/// <summary>
/// Version-gated compatibility for Maximozev-FieldTerminal 1.2.x (assembly FieldTerminal, GUID
/// com.maximozev.fieldterminal). FieldTerminal's PDA-in-inventory patches on TSB-sensitive classes are:
///  - SearchableItemView.Show prefix: keeps the PDA item's battery view active in a SearchableSlotView
///    and returns false for that one PDA item (otherwise runs vanilla Show);
///  - GridView.HighlightItemViewPosition postfix: colors the highlight panel green when a USB/PDA is
///    dragged over a valid target;
///  - SlotView.HighlightItemViewPosition postfix: colors slot borders green for the same drag target.
/// None of them touches TSB's pooled views, deferred item/slot creation or animation state; the class-level
/// fallback only folded GridPool/GridViewPool/Deferral/SlotPool conservatively. 1.2.x is verified and
/// allowlisted with no TSB feature folded, so corpse/loot slot pooling + deferral stay active with the
/// terminal installed. Unsupported versions or missing expected patches leave KnownActive false so
/// CompatGuard's strict auto-fallback applies.
/// </summary>
internal static class FieldTerminalCompat
{
    private const string AssemblyName = "FieldTerminal";
    private const string OwnerId = "com.maximozev.fieldterminal";

    private static bool _checked;

    /// <summary>True when Maximozev-FieldTerminal is loaded.</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the supported FieldTerminal version and its expected patches were verified.</summary>
    internal static bool Applied { get; private set; }

    /// <summary>True only for a supported FieldTerminal version whose expected patches are present.</summary>
    internal static bool KnownActive => Detected && Applied;

    /// <summary>Feature groups folded while FieldTerminal compatibility is active: none.</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    /// <summary>True for Harmony patches applied from the FieldTerminal assembly (GUID owner only when the patch assembly is unavailable).</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
    {
        if (!string.IsNullOrEmpty(assemblyName))
            return string.Equals(assemblyName, AssemblyName, StringComparison.OrdinalIgnoreCase);
        return string.Equals(owner, OwnerId, StringComparison.OrdinalIgnoreCase);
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
                ContainersPoolRuntime.LogNote("compat", "fieldterminal: not installed");
                return;
            }
            Detected = true;
            var ver = asm.GetName().Version;
            if (ver == null || ver.Major != 1 || ver.Minor != 2)
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }

            var searchableShow = AccessTools.Method(typeof(SearchableItemView), "Show", new[]
            {
                typeof(CompoundItem), typeof(ItemContext), typeof(ItemController),
                typeof(FilterPanel), typeof(ItemUiContext)
            });
            var gridHighlight = AccessTools.Method(typeof(GridView), "HighlightItemViewPosition", new[]
            {
                typeof(DragItemContext), typeof(ItemContext), typeof(bool)
            });
            var slotHighlight = AccessTools.Method(typeof(SlotView), "HighlightItemViewPosition", new[]
            {
                typeof(DragItemContext), typeof(ItemContext), typeof(bool)
            });
            bool searchablePatch = HasForeignPatch(searchableShow);
            bool gridPatch = HasForeignPatch(gridHighlight);
            bool slotPatch = HasForeignPatch(slotHighlight);
            if (!searchablePatch || !gridPatch || !slotPatch)
            {
                EnableFallback($"expected patches not found (SearchableItemView.Show={searchablePatch}, GridView.HighlightItemViewPosition={gridPatch}, SlotView.HighlightItemViewPosition={slotPatch})");
                return;
            }

            Applied = true;
            ContainersPoolRuntime.LogNote("compat", $"fieldterminal: v{ver} verified (PDA item/highlight patches only; slot/grid pools + deferral + corpse/container keep stay active)");
        }
        catch (Exception ex)
        {
            EnableFallback($"detection failed ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static void EnableFallback(string reason)
    {
        Applied = false;
        ContainersPoolRuntime.LogNote("compat", $"fieldterminal: falling back to strict auto-fallback ({reason})");
    }

    private static bool HasForeignPatch(MethodBase? target)
    {
        if (target == null) return false;
        try
        {
            var info = Harmony.GetPatchInfo(target);
            if (info == null) return false;
            return HasPatch(info.Prefixes) || HasPatch(info.Postfixes)
                || HasPatch(info.Transpilers) || HasPatch(info.Finalizers);
        }
        catch { return false; }
    }

    private static bool HasPatch(System.Collections.Generic.IReadOnlyList<Patch>? patches)
    {
        if (patches == null) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            var p = patches[i];
            if (p == null) continue;
            try
            {
                string? owner = p.owner;
                string? asm = p.PatchMethod?.DeclaringType?.Assembly.GetName().Name;
                if (string.Equals(asm, AssemblyName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(owner, OwnerId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        return false;
    }
}
