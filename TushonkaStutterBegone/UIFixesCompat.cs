using System.Reflection;
using EFT;
using EFT.Achievements;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Screens;
using HarmonyLib;

namespace TushonkaStutterBegone;

/// <summary>
/// Version-gated compatibility for Tyfon.UIFixes 7.0.x / 7.1.x (GUID com.tyfon.uifixes, assembly
/// Tyfon.UIFixes). UIFixes registers its patches through SPT ModulePatch, so each Harmony owner is
/// the patch class name and every patch method lives in the Tyfon.UIFixes assembly.
/// Overlapping patches on TSB-sensitive classes:
///  - InventoryShowPatch (postfix on InventoryScreen.Show(full): clears/restores its WindowManager
///    windows) and InventoryClosePatch (prefix on InventoryScreen.Close: saves windows). TSB's kept
///    screen close/fast-show would skip Show(full)/Close, so screen keep is disabled while UIFixes
///    is active and every open/close runs vanilla InventoryScreen.Show(full)/Close.
///  - FixVisibilityPatch (prefix on InventoryScreenQuickAccessPanel.SetVisibility, reimplementing
///    the quick-bar visibility setting via AnimatedShow/AnimatedHide) + TranslateCommandHackPatch.
///    TSB's Quick Use bar keep-alive skips Hide/AnimatedHide/Show(4)/UIInputNode.Close; while
///    UIFixes is active TSB folds only the quick-access keep feature so UIFixes's visibility logic
///    and vanilla hide/show always run.
///  - FixGridPrepareItemsPatch (prefix on GridView.PrepareItems that reimplements the method with
///    a copied collection to fix the same EFT "Collection was modified" race as TSB's repair
///    finalizer), plus GridView/SlotView interaction patches (CanAccept/AcceptItem/highlights/
///    tooltips/empty-slot menus). UIFixes's prefix replaces PrepareItems, so TSB's finalizer stays
///    inert; TSB's pools, prewarm, deferral, HUD keep, panel keep and corpse hold stay active and
///    are validated with UIFixes in the diagnostic build.
///  - OpenSearchPatch (postfix on SimpleStashPanel.Show; no-op in raid).
/// Unsupported versions or missing expected patches leave KnownActive false, so CompatGuard's
/// strict auto-fallback applies.
/// </summary>
internal static class UIFixesCompat
{
    private const string AssemblyName = "Tyfon.UIFixes";
    private const string ShowPatchOwner = "InventoryShowPatch";
    private const string ClosePatchOwner = "InventoryClosePatch";
    private const string VisibilityPatchOwner = "FixVisibilityPatch";
    private const string OpenSearchPatchOwner = "OpenSearchPatch";
    private const string PrepareItemsPatchOwner = "FixGridPrepareItemsPatch";

    private static bool _checked;

    /// <summary>True when Tyfon.UIFixes is loaded.</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the supported UIFixes version and its expected patches were verified.</summary>
    internal static bool Applied { get; private set; }

    /// <summary>True only for a supported UIFixes version whose expected patches are present.</summary>
    internal static bool KnownActive => Detected && Applied;

    /// <summary>Feature groups folded while UIFixes compatibility is active (only the Quick Use bar keep).</summary>
    internal static TsbFeature FoldFeatures => KnownActive ? TsbFeature.KeepQuickAccess : TsbFeature.None;

    /// <summary>True while TSB must not use kept InventoryScreen close / fast-show.</summary>
    internal static bool DisableScreenKeep => KnownActive;

    /// <summary>True for Harmony patches applied from the Tyfon.UIFixes assembly.</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
    {
        return string.Equals(assemblyName, AssemblyName, StringComparison.OrdinalIgnoreCase);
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
                ContainersPoolRuntime.LogNote("compat", "uifixes: not installed");
                return;
            }
            Detected = true;
            var ver = asm.GetName().Version;
            if (ver == null || ver.Major != 7 || (ver.Minor != 0 && ver.Minor != 1))
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }

            var inventoryShow = AccessTools.Method(typeof(InventoryScreen), "Show", new[]
            {
                typeof(IHealthController), typeof(InventoryController), typeof(QuestController), typeof(AchievementsController),
                typeof(PrestigeController), typeof(CompoundItem), typeof(EInventoryTab), typeof(IEftSession), typeof(ItemContext), typeof(bool),
            });
            var inventoryClose = AccessTools.Method(typeof(InventoryScreen), "Close");
            var quickVisibility = AccessTools.Method(typeof(InventoryScreenQuickAccessPanel), "SetVisibility");
            var simpleShow = AccessTools.Method(typeof(SimpleStashPanel), "Show");
            var prepareItems = AccessTools.Method(typeof(GridView), "PrepareItems");
            bool showPatch = HasPatch(inventoryShow, ShowPatchOwner);
            bool closePatch = HasPatch(inventoryClose, ClosePatchOwner);
            bool visibilityPatch = HasPatch(quickVisibility, VisibilityPatchOwner);
            bool openSearchPatch = HasPatch(simpleShow, OpenSearchPatchOwner);
            bool preparePatch = HasPatch(prepareItems, PrepareItemsPatchOwner);
            if (!showPatch || !closePatch || !visibilityPatch || !openSearchPatch || !preparePatch)
            {
                EnableFallback($"expected patches not found (InventoryScreen.Show={showPatch}, InventoryScreen.Close={closePatch}, InventoryScreenQuickAccessPanel.SetVisibility={visibilityPatch}, SimpleStashPanel.Show={openSearchPatch}, GridView.PrepareItems={preparePatch})");
                return;
            }

            Applied = true;
            ContainersPoolRuntime.LogNote("compat", $"uifixes: version {ver}, compatibility active (screen kept-close/fast-show off so its InventoryScreen patches run; quick-access keep folded so its SetVisibility override owns visibility; pools/deferral/panel/HUD/corpse keep stay active)");
        }
        catch (Exception ex)
        {
            EnableFallback("exception: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool HasPatch(MethodBase? target, string owner)
    {
        if (target == null) return false;
        try
        {
            var info = Harmony.GetPatchInfo(target);
            if (info == null) return false;
            return HasPatch(info.Prefixes, owner) || HasPatch(info.Postfixes, owner)
                || HasPatch(info.Transpilers, owner) || HasPatch(info.Finalizers, owner);
        }
        catch { return false; }
    }

    private static bool HasPatch(System.Collections.Generic.IReadOnlyList<Patch>? patches, string owner)
    {
        if (patches == null) return false;
        for (int i = 0; i < patches.Count; i++)
        {
            var p = patches[i];
            if (p == null) continue;
            if (!string.Equals(p.owner, owner, StringComparison.Ordinal)) continue;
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
        ContainersPoolRuntime.LogNote("compat", $"uifixes: falling back to strict auto-fallback ({reason})");
    }
}
