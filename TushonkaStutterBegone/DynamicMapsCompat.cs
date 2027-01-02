using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Soft compatibility shim for DynamicMaps 1.4.x.
/// TSB keeps the raid InventoryScreen root active off-canvas while the inventory is logically closed,
/// so its prebuilt hierarchy keeps its canvas and layout warm. DynamicMaps' MapPeekComponent.Update
/// checks InventoryScreen.gameObject.activeInHierarchy to hide the minimap/peek overlay while the
/// inventory is open; an active off-canvas screen would keep the minimap/peek suppressed for the
/// whole raid.
/// When DynamicMaps 1.4.x is loaded, a transpiler redirects the activeInHierarchy calls in
/// MapPeekComponent.Update through a helper that reports only TSB's off-canvas kept screen as
/// inactive. If DynamicMaps is absent nothing is patched. If another DynamicMaps version is loaded,
/// or the call site is not where expected, TSB falls back to not keeping the screen root active
/// off-canvas (vanilla inactive root), so DynamicMaps always sees the real inventory state.
/// </summary>
internal static class DynamicMapsCompat
{
    private const string HarmonyId = "com.crowsandmoonlight.tushonkastutterbegone.dynamicmaps";
    private const string PeekComponentTypeName = "DynamicMaps.UI.Components.MapPeekComponent";

    private static bool _checked;
    private static int _replacements;

    /// <summary>True when TSB must not keep the InventoryScreen root active off-canvas (fallback).</summary>
    internal static bool NoRootKeepAlive { get; private set; }

    /// <summary>True while the supported DynamicMaps version and TSB's activeInHierarchy shim are active.</summary>
    internal static bool KnownActive { get; private set; }

    /// <summary>True for Harmony patches applied from the DynamicMaps assembly.</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
        => string.Equals(assemblyName, "DynamicMaps", StringComparison.OrdinalIgnoreCase);

    /// <summary>Feature groups folded while DynamicMaps compatibility is active (none: fallbacks are behavior flags).</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    internal static void EnsureApplied()
    {
        if (_checked) return;
        _checked = true;
        try
        {
            Assembly? dmAssembly = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "DynamicMaps", StringComparison.OrdinalIgnoreCase))
                {
                    dmAssembly = asm;
                    break;
                }
            }
            if (dmAssembly == null)
            {
                ContainersPoolRuntime.LogNote("compat", "dynamicmaps: not installed");
                return;
            }

            var ver = dmAssembly.GetName().Version;
            if (ver == null || ver.Major != 1 || ver.Minor != 4)
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }

            Type? peekType = dmAssembly.GetType(PeekComponentTypeName, throwOnError: false);
            if (peekType == null)
            {
                try
                {
                    foreach (var t in dmAssembly.GetTypes())
                    {
                        if (t != null && t.Name == "MapPeekComponent")
                        {
                            peekType = t;
                            break;
                        }
                    }
                }
                catch { }
            }
            if (peekType == null)
            {
                EnableFallback("MapPeekComponent type not found");
                return;
            }

            var update = peekType.GetMethod(
                "Update",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, Type.EmptyTypes, null);
            if (update == null || update.ReturnType != typeof(void) || update.IsAbstract)
            {
                EnableFallback("MapPeekComponent.Update not found");
                return;
            }

            var replacement = AccessTools.Method(typeof(ContainersPoolRuntime), nameof(ContainersPoolRuntime.IsActiveInHierarchyForDynamicMaps));
            var transpilerMethod = AccessTools.Method(typeof(DynamicMapsCompat), nameof(Transpiler));
            if (replacement == null || transpilerMethod == null)
            {
                EnableFallback("helper method not found");
                return;
            }

            var harmony = new Harmony(HarmonyId);
            _replacements = 0;
            harmony.Patch(update, transpiler: new HarmonyMethod(transpilerMethod));
            if (_replacements != 2)
            {
                try { harmony.UnpatchSelf(); } catch { }
                EnableFallback($"expected 2 get_activeInHierarchy calls in MapPeekComponent.Update, found {_replacements}");
                return;
            }
            KnownActive = true;
            ContainersPoolRuntime.LogNote("compat", $"dynamicmaps: version {ver}, activeInHierarchy shim applied to MapPeekComponent.Update ({_replacements} call(s))");
        }
        catch (Exception ex)
        {
            EnableFallback("exception: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void EnableFallback(string reason)
    {
        KnownActive = false;
        NoRootKeepAlive = true;
        ContainersPoolRuntime.LogNote("compat", $"dynamicmaps: falling back to inactive InventoryScreen root ({reason})");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var replacement = AccessTools.Method(typeof(ContainersPoolRuntime), nameof(ContainersPoolRuntime.IsActiveInHierarchyForDynamicMaps));
        if (replacement == null)
        {
            foreach (var ins in instructions) yield return ins;
            yield break;
        }
        foreach (var ins in instructions)
        {
            if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                && ins.operand is MethodInfo mi
                && mi.DeclaringType == typeof(GameObject)
                && mi.Name == "get_activeInHierarchy")
            {
                _replacements++;
                yield return new CodeInstruction(ins) { opcode = OpCodes.Call, operand = replacement };
                continue;
            }
            yield return ins;
        }
    }
}
