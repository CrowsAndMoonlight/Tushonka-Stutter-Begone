using System;
using System.Reflection;
using EFT.UI;
using HarmonyLib;

namespace TushonkaStutterBegone;

/// <summary>
/// Soft compatibility shim for Live Gear Preview 1.5.x (SPT 5.0 IL2CPP build, GUID
/// com.mio.spt.livegearpreview).
/// Live Gear Preview hooks EquipmentTab.Show/Hide and InventoryScreen.Close to show/hide its 3D
/// gear preview and installs a per-EquipmentTab host controller. It suspends/hides the preview on
/// InventoryScreen.Close. Two lifecycle points conflict with TSB:
/// 1) TSB's deploy prebuild calls EquipmentTab.Show off-canvas while the raid screen has no
///    ScreenController yet, so Live Gear Preview's own EquipmentTab.Show postfix computes
///    inRaid=false and builds a menu-mode preview (and the real first open would reload it as raid
///    mode). A Harmony prefix on the large non-inlined GearModelController.ShowForGear detects
///    TSB's prebuild and forces inRaid=true (isScavScreen=false is already passed), so the
///    prebuilt preview is raid-mode and cached for the first real open.
/// 2) TSB's kept close skips InventoryScreen.Close, but Harmony still runs Live Gear Preview's
///    close postfix, which suspends/hides the preview (camera off, container hidden). The next
///    TSB fast-show open skips InventoryScreen.Show(full)/EquipmentTab.Show, so Live Gear Preview
///    would never be asked to show its preview again. TSB calls Plugin.ShowGearModel with
///    inRaid=true after a successful fast-show re-activation, mirroring Live Gear Preview's own
///    postfix. Normal opens, tab switches and loot/corpse panels still run Live Gear Preview's
///    vanilla hooks.
/// If an unknown Live Gear Preview version is loaded, or its hook methods cannot be resolved or
/// patched, TSB falls back to disabling its kept-close/fast-show path and off-canvas player
/// prebuild so Live Gear Preview always sees vanilla Show/Close.
/// </summary>
internal static class LiveGearPreviewCompat
{
    private const string HarmonyId = "com.crowsandmoonlight.tushonkastutterbegone.livegearpreview";

    private static bool _checked;
    private static MethodInfo? _showGearModel;

    /// <summary>True when Live Gear Preview is loaded.</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the prebuild/fast-show shims are active.</summary>
    internal static bool Applied { get; private set; }

    /// <summary>Fallback: disable TSB kept-close/fast-show so Live Gear Preview sees vanilla Show/Close.</summary>
    internal static bool NoScreenKeep { get; private set; }

    /// <summary>Fallback: skip TSB's off-canvas player prebuild (it calls EquipmentTab.Show outside vanilla lifecycle).</summary>
    internal static bool NoPrebuild { get; private set; }

    /// <summary>True when TSB must not use kept-close/fast-show for Live Gear Preview.</summary>
    internal static bool ScreenKeepDisabled => NoScreenKeep;

    /// <summary>True while the supported LiveGearPreview version and TSB's prebuild/fast-show shims are active.</summary>
    internal static bool KnownActive => Detected && Applied && !NoScreenKeep && !NoPrebuild;

    /// <summary>True for Harmony patches applied from the LiveGearPreview assembly (GUID owner only when the patch assembly is unavailable).</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
    {
        if (!string.IsNullOrEmpty(assemblyName))
            return string.Equals(assemblyName, "LiveGearPreview", StringComparison.OrdinalIgnoreCase);
        return string.Equals(owner, "com.mio.spt.livegearpreview", StringComparison.Ordinal);
    }

    /// <summary>Feature groups folded while LiveGearPreview compatibility is active (none: fallbacks are behavior flags).</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    internal static void EnsureApplied()
    {
        if (_checked) return;
        _checked = true;
        try
        {
            Assembly? lgpAssembly = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "LiveGearPreview", StringComparison.OrdinalIgnoreCase))
                {
                    lgpAssembly = asm;
                    break;
                }
            }
            if (lgpAssembly == null)
            {
                ContainersPoolRuntime.LogNote("compat", "livegearpreview: not installed");
                return;
            }
            Detected = true;

            var ver = lgpAssembly.GetName().Version;
            if (ver == null || ver.Major != 1 || ver.Minor != 5)
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }

            Type? controllerType = lgpAssembly.GetType("LiveGearPreview.GearModelController", throwOnError: false);
            Type? pluginType = lgpAssembly.GetType("LiveGearPreview.Plugin", throwOnError: false);
            // Patch ShowForGear itself: Live Gear Preview's OnEquipmentTabShow postfix is small and
            // invoked through Harmony's wrapper/delegate, so patching that forwarding method can be
            // bypassed (observed: the prefix never ran). ShowForGear is large, non-inlined, and every
            // ShowGearModel path goes through it.
            MethodInfo? showForGear = controllerType?.GetMethod(
                "ShowForGear",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, new[] { typeof(ItemsPanel), typeof(EquipmentTab), typeof(bool), typeof(bool) }, null);
            _showGearModel = pluginType?.GetMethod(
                "ShowGearModel",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, new[] { typeof(ItemsPanel), typeof(EquipmentTab), typeof(bool), typeof(bool) }, null);
            if (showForGear == null || showForGear.ReturnType != typeof(void)
                || _showGearModel == null || _showGearModel.ReturnType != typeof(void))
            {
                EnableFallback($"hook methods missing (ShowForGear={showForGear != null}, ShowGearModel={_showGearModel != null})");
                return;
            }

            var prefix = AccessTools.Method(typeof(LiveGearPreviewCompat), nameof(PrebuildShowForGearPrefix));
            if (prefix == null)
            {
                EnableFallback("prebuild prefix missing");
                return;
            }

            var harmony = new Harmony(HarmonyId);
            harmony.Patch(showForGear, prefix: new HarmonyMethod(prefix));
            Applied = true;
            ContainersPoolRuntime.LogNote("compat", $"livegearpreview: version {ver}, prebuild inRaid shim on GearModelController.ShowForGear + fast-show re-show via Plugin.ShowGearModel");
        }
        catch (Exception ex)
        {
            EnableFallback("exception: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Prefix on LiveGearPreview.GearModelController.ShowForGear. During TSB's deploy prebuild,
    /// force inRaid=true so Live Gear Preview loads its raid-mode preview instead of computing
    /// inRaid from the not-yet-assigned ScreenController (menu-mode preview, then a reload at the
    /// real first open). No effect outside TSB prebuild or for scav transfer screens.
    /// </summary>
    private static void PrebuildShowForGearPrefix(ItemsPanel panel, EquipmentTab tab, ref bool inRaid, bool isScavScreen)
    {
        try
        {
            if (inRaid || isScavScreen) return;
            if (ContainersPoolRuntime.GetLiveGearPreviewPrebuildPanel(tab) == null) return;
            inRaid = true;
            ContainersPoolRuntime.LogOnce("compat-lgp-prebuild", "compat: LiveGearPreview prebuild ShowForGear forced inRaid=true (raid-mode preview, avoids first-open reload)");
        }
        catch { }
    }

    /// <summary>Re-show Live Gear Preview's (suspended) preview after a TSB fast-show re-activation.</summary>
    internal static void OnFastShow(ItemsPanel? panel, EquipmentTab? tab)
    {
        if (!Applied || !Detected || panel == null || tab == null) return;
        if (TryShowGearModel(panel, tab))
            ContainersPoolRuntime.LogOnce("compat-lgp-fastshow", "compat: LiveGearPreview preview re-shown after TSB fast-show (ShowGearModel invoked)");
    }

    private static bool TryShowGearModel(ItemsPanel panel, EquipmentTab tab)
    {
        var show = _showGearModel;
        if (show == null) return false;
        try
        {
            show.Invoke(null, new object?[] { panel, tab, true, false });
            return true;
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogOnce("compat-lgp-show-error", "compat: LiveGearPreview ShowGearModel call failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    private static void EnableFallback(string reason)
    {
        NoScreenKeep = true;
        NoPrebuild = true;
        ContainersPoolRuntime.LogNote("compat", $"livegearpreview: falling back to vanilla Show/Close + no off-canvas player prebuild ({reason})");
    }
}
