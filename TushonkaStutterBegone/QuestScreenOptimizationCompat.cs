using System.Reflection;
using EFT.Quests;
using EFT.UI;
using HarmonyLib;

namespace TushonkaStutterBegone;

/// <summary>
/// Version-gated compatibility for Moxxaart-QuestScreenOptimization 1.0.x (assembly
/// QuestScreenOptimization, GUID com.moxxaart.questscreenoptimization). QSO virtualizes the main-menu
/// Character &gt; Tasks quest list: it patches TasksPanel.Show, TasksFilterManager.Validate,
/// TasksPanel.FilterSort and TasksPanel.Sort, but its prefixes are no-ops while TasksPanel._isInRaid is
/// true and its capture postfix only tracks non-raid openings. TSB's raid Tasks tab keep-alive uses the
/// same TasksScreen/TasksPanel lifecycle, so unknown owners touching those classes fold KeepTasks; QSO
/// 1.0.x is verified and allowlisted with no TSB feature folded. Unsupported versions or missing
/// expected patches leave KnownActive false so CompatGuard's strict auto-fallback applies.
/// </summary>
internal static class QuestScreenOptimizationCompat
{
    private const string AssemblyName = "QuestScreenOptimization";
    private const string OwnerId = "com.moxxaart.questscreenoptimization";

    private static bool _checked;

    /// <summary>True when Moxxaart-QuestScreenOptimization is loaded.</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the supported QSO version and its expected patches were verified.</summary>
    internal static bool Applied { get; private set; }

    /// <summary>True only for a supported QSO version whose expected patches are present.</summary>
    internal static bool KnownActive => Detected && Applied;

    /// <summary>Feature groups folded while QSO compatibility is active: none.</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    /// <summary>True for Harmony patches applied from the QuestScreenOptimization assembly (GUID owner only when the patch assembly is unavailable).</summary>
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
                ContainersPoolRuntime.LogNote("compat", "questscreenoptimization: not installed");
                return;
            }
            Detected = true;
            var ver = asm.GetName().Version;
            if (ver == null || ver.Major != 1 || ver.Minor != 0)
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }

            var show = AccessTools.Method(typeof(TasksPanel), "Show", new[] { typeof(Il2CppSystem.Func<Quest, bool>) });
            var filterSort = AccessTools.Method(typeof(TasksPanel), "FilterSort");
            var sort = AccessTools.Method(typeof(TasksPanel), "Sort",
                new[] { typeof(Il2CppSystem.Collections.Generic.IComparer<Quest>), typeof(bool) });
            var validate = AccessTools.Method(typeof(UI.Tabs.TasksFilterManager), "Validate");
            bool showPatch = HasForeignPatch(show);
            bool filterPatch = HasForeignPatch(filterSort);
            bool sortPatch = HasForeignPatch(sort);
            bool capturePatch = HasForeignPatch(validate);
            if (!showPatch || !filterPatch || !sortPatch || !capturePatch)
            {
                EnableFallback($"expected patches not found (Show={showPatch}, FilterSort={filterPatch}, Sort={sortPatch}, Validate={capturePatch})");
                return;
            }

            Applied = true;
            ContainersPoolRuntime.LogNote("compat", $"questscreenoptimization: v{ver} verified (main-menu quest list only; raid Tasks tab keep-compatible)");
        }
        catch (Exception ex)
        {
            EnableFallback($"detection failed ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static void EnableFallback(string reason)
    {
        Applied = false;
        ContainersPoolRuntime.LogNote("compat", $"questscreenoptimization: falling back to strict auto-fallback ({reason})");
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
                string? asm = p.PatchMethod?.DeclaringType?.Assembly.GetName().Name;
                if (string.Equals(asm, AssemblyName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
        }
        return false;
    }
}
