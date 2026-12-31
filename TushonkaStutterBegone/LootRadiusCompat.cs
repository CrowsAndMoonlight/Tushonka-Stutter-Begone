using System.Reflection;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;

namespace TushonkaStutterBegone;

/// <summary>
/// Version-gated compatibility for DrakiaXYZ-LootRadius 1.6.x (GUID xyz.drakia.lootradius, assembly
/// DrakiaXYZ-LootRadius). LootRadius shows nearby ground items in the inventory's own SimpleStashPanel
/// by creating a LootRadiusPanel from an ItemsPanel.Show postfix, using a fake ReferenceGrid with ID
/// "lootRadiusGrid" and per-frame item-view updates for dropped/picked-up items. It also patches
/// GridView.CanDrag / GridView.HighlightItemViewPosition for that grid.
/// Compatibility rules while LootRadius 1.6.x is active (KnownActive true, which also makes
/// CompatGuard allow LootRadius's Harmony owners):
///  - TSB's SimpleStashPanel keep-across-Gear/Health-tab-switch shortcuts are disabled so LootRadius's
///    own _stashPanel.Show/Close calls always run vanilla (closes/clears normally on every tab switch).
///  - TSB's grid item-view deferral is bypassed for LootRadius's fake ReferenceGrid (grid ID
///    "lootRadiusGrid") so nearby-item views exist synchronously for LootRadius's live AddItemView /
///    RemoveItemView updates; deferral stays enabled for normal containers/corpses and slot icons.
/// TSB screen/panel/HUD keep-alive, prewarm, slot pool, layout/GridView pools and corpse tab-switch
/// keep remain active. Unsupported versions or missing expected patches leave KnownActive false so
/// CompatGuard's strict auto-fallback applies.
/// </summary>
internal static class LootRadiusCompat
{
    private const string AssemblyName = "DrakiaXYZ-LootRadius";
    private const string FakeGridId = "lootRadiusGrid";

    private static bool _checked;

    /// <summary>True when DrakiaXYZ-LootRadius 1.6.x is loaded.</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the supported LootRadius version and its expected patches were verified.</summary>
    internal static bool Applied { get; private set; }

    /// <summary>True only for a supported LootRadius version whose expected patches are present.</summary>
    internal static bool KnownActive => Detected && Applied;

    /// <summary>Feature groups folded while LootRadius compatibility is active (none so far).</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    /// <summary>True for Harmony patches applied from DrakiaXYZ-LootRadius (or its known owner ids).</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
        => string.Equals(assemblyName, AssemblyName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(owner, "xyz.drakia.lootradius", StringComparison.Ordinal)
            || string.Equals(owner, "LootPanelOpenPatch", StringComparison.Ordinal)
            || string.Equals(owner, "QuestItemDragPatch", StringComparison.Ordinal)
            || string.Equals(owner, "DropItemHighlightPatch", StringComparison.Ordinal);

    /// <summary>True while TSB must not keep SimpleStashPanel across Gear/Health tab switches.</summary>
    internal static bool DisableSimpleStashTabKeep => KnownActive;

    /// <summary>
    /// True while TSB must not use kept InventoryScreen close / fast-show. LootRadius builds its
    /// nearby-items panel per ItemsPanel.Show and refreshes it from the player's current position; TSB's
    /// kept close + fast-show would skip that Show and leave the previous position's items on screen.
    /// Vanilla Show(full)/Close run instead every open (HUD keep, screen hide/show position restore,
    /// panel keep-alive, corpse hold, prewarm, pools and deferral stay active).
    /// </summary>
    internal static bool DisableScreenKeep => KnownActive;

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
                ContainersPoolRuntime.LogNote("compat", "lootradius: not installed");
                return;
            }
            Detected = true;
            var ver = asm.GetName().Version;
            if (ver == null || ver.Major != 1 || ver.Minor != 6)
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }
            bool showPatch = HasPatchFromAssembly(typeof(ItemsPanel), "Show");
            bool dragPatch = HasPatchFromAssembly(typeof(GridView), "CanDrag");
            bool highlightPatch = HasPatchFromAssembly(typeof(GridView), "HighlightItemViewPosition");
            if (!showPatch || !dragPatch || !highlightPatch)
            {
                EnableFallback($"expected patches not found (ItemsPanel.Show={showPatch}, GridView.CanDrag={dragPatch}, GridView.HighlightItemViewPosition={highlightPatch})");
                return;
            }
            Applied = true;
            ContainersPoolRuntime.LogNote("compat", $"lootradius: version {ver}, compatibility active (screen kept-close/fast-show off so nearby panel refreshes every open; SimpleStash tab-switch keep off; nearby-items ReferenceGrid excluded from grid deferral)");
        }
        catch (Exception ex)
        {
            EnableFallback("exception: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>True for LootRadius's fake ReferenceGrid (grid ID "lootRadiusGrid") while compatibility is active.</summary>
    internal static bool IsFakeGrid(Grid? grid)
    {
        if (!KnownActive || grid == null || grid.Pointer == IntPtr.Zero) return false;
        try { return string.Equals(grid.ID, FakeGridId, StringComparison.Ordinal); }
        catch { return false; }
    }

    private static bool HasPatchFromAssembly(Type type, string methodName)
    {
        try
        {
            var target = AccessTools.Method(type, methodName);
            if (target == null) return false;
            var info = Harmony.GetPatchInfo(target);
            if (info == null) return false;
            return HasAssemblyPatch(info.Prefixes) || HasAssemblyPatch(info.Postfixes) || HasAssemblyPatch(info.Transpilers) || HasAssemblyPatch(info.Finalizers);
        }
        catch { return false; }
    }

    private static bool HasAssemblyPatch(System.Collections.Generic.IReadOnlyList<Patch>? patches)
    {
        if (patches == null) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            var p = patches[i];
            if (p == null) continue;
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
        ContainersPoolRuntime.LogNote("compat", $"lootradius: falling back to strict auto-fallback ({reason})");
    }
}
