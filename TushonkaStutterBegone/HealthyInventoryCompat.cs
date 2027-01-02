using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Soft compatibility shim for Healthy Inventory 2.1.x.
/// Healthy Inventory borrows the player's InventoryScreenHealthPanel into its own health column on
/// the raid Gear tab, calling Show/Close on it and reparenting it. TSB's health-panel keep-alive
/// intercepts those Show/Close calls and moves the panel off-canvas, so when Healthy Inventory is
/// loaded TSB leaves that panel's Close/Show completely vanilla (reported through Detected).
/// Healthy Inventory also decides whether a loot panel is covering its column by checking
/// <c>_simpleStashPanel.gameObject.activeSelf</c> / <c>_complexStashPanel.gameObject.activeSelf</c> in
/// HealthColumn.Refresh. TSB keeps the ComplexStashPanel root active off-canvas while a closed corpse
/// UI is held for an instant same-corpse reopen, so Healthy Inventory would think loot is still open
/// and hide its column after any corpse was looted. A Harmony transpiler on HealthColumn.Refresh
/// redirects its get_activeSelf calls through ContainersPoolRuntime.IsActiveSelfForHealthyInventory,
/// which reports TSB's held corpse root as inactive and returns the real value for everything else.
/// If an unknown Healthy Inventory version is loaded, or the call site is not found, TSB falls back
/// to deactivating the held ComplexStashPanel root so Healthy Inventory's own check still works.
/// Finally, TSB's kept screen close skips InventoryScreen.Close but Harmony still runs Healthy
/// Inventory's close postfix, which would dismantle its combined column before TSB's fast-show open
/// (which skips UpdateEquipment). A prefix on the large, non-inlined HealthColumn.End and
/// InPlaceHealth.Untrack methods skips that cleanup once during a TSB kept close so the column stays
/// alive; if those guards cannot be applied, or Healthy Inventory's side-by-side column is disabled
/// (health-key in-place mode), TSB disables its kept-close/fast-show path so vanilla Show/Close and
/// UpdateEquipment run every open.
/// </summary>
internal static class HealthyInventoryCompat
{
    private const string HarmonyId = "com.crowsandmoonlight.tushonkastutterbegone.healthyinventory";
    private const string HealthColumnTypeName = "HealthyInventory.HealthColumn";

    private static bool _checked;
    private static int _replacements;
    private static Assembly? _hiAssembly;
    private static bool _enabledEntryResolved;
    private static object? _enabledEntry;
    private static PropertyInfo? _enabledValueProp;

    /// <summary>True when Healthy Inventory is loaded (TSB disables its InventoryScreenHealthPanel keep-alive).</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the HealthColumn.Refresh shim is active.</summary>
    internal static bool RefreshShimActive { get; private set; }

    /// <summary>Fallback: deactivate the held ComplexStashPanel root so Healthy Inventory sees it inactive.</summary>
    internal static bool DeactivateHeldCorpseRoot { get; private set; }

    /// <summary>Fallback: disable TSB kept-close/fast-show so vanilla Show/Close runs and Healthy Inventory re-combines each open.</summary>
    internal static bool NoScreenKeep { get; private set; }

    /// <summary>
    /// True when TSB's kept-close/fast-show must be disabled for Healthy Inventory: either the cleanup
    /// guard could not be applied, or Healthy Inventory's "health beside gear" column is switched off
    /// (health-key in-place mode calls Show/Close on the health panel without the column, so vanilla
    /// Show/UpdateEquipment should run on every open).
    /// </summary>
    internal static bool ScreenKeepDisabled => NoScreenKeep || (Detected && !IsColumnEnabled());

    /// <summary>
    /// True while the supported HealthyInventory version and TSB's shims are active. CompatGuard allows
    /// HealthyInventory's Harmony owners only while this is true; unsupported/broken installs are folded
    /// strictly like any other unknown owner.
    /// </summary>
    internal static bool KnownActive => Detected && RefreshShimActive && !NoScreenKeep && !DeactivateHeldCorpseRoot;

    /// <summary>True for Harmony patches applied from the HealthyInventory assembly (namespace only when the patch assembly is unavailable).</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
    {
        if (!string.IsNullOrEmpty(assemblyName))
            return string.Equals(assemblyName, "HealthyInventory", StringComparison.OrdinalIgnoreCase);
        return string.Equals(owner, "com.mybutthasarash.healthyinventory", StringComparison.Ordinal);
    }

    /// <summary>Feature groups folded while HealthyInventory compatibility is active (none: fallbacks are behavior flags).</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    private static bool IsColumnEnabled()
    {
        try
        {
            if (!_enabledEntryResolved)
            {
                _enabledEntryResolved = true;
                var pluginType = _hiAssembly?.GetType("HealthyInventory.Plugin", throwOnError: false);
                var field = pluginType?.GetField("Enabled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null)
                {
                    _enabledEntry = field.GetValue(null);
                    _enabledValueProp = field.FieldType.GetProperty("Value");
                }
            }
            if (_enabledEntry != null && _enabledValueProp != null)
            {
                var v = _enabledValueProp.GetValue(_enabledEntry);
                if (v is bool b) return b;
            }
        }
        catch { }
        return true;
    }

    internal static void EnsureApplied()
    {
        if (_checked) return;
        _checked = true;
        try
        {
            Assembly? hiAssembly = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "HealthyInventory", StringComparison.OrdinalIgnoreCase))
                {
                    hiAssembly = asm;
                    break;
                }
            }
            if (hiAssembly == null)
            {
                ContainersPoolRuntime.LogNote("compat", "healthyinventory: not installed");
                return;
            }
            Detected = true;
            _hiAssembly = hiAssembly;

            var ver = hiAssembly.GetName().Version;
            if (ver == null || ver.Major != 2 || ver.Minor != 1)
            {
                EnableFallback("unsupported version " + (ver?.ToString() ?? "unknown"));
                return;
            }

            Type? columnType = hiAssembly.GetType(HealthColumnTypeName, throwOnError: false);
            if (columnType == null)
            {
                try
                {
                    foreach (var t in hiAssembly.GetTypes())
                    {
                        if (t != null && t.Name == "HealthColumn")
                        {
                            columnType = t;
                            break;
                        }
                    }
                }
                catch { }
            }
            if (columnType == null)
            {
                EnableFallback("HealthColumn type not found");
                return;
            }

            var refresh = columnType.GetMethod(
                "Refresh",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, Type.EmptyTypes, null);
            if (refresh == null || refresh.ReturnType != typeof(void) || refresh.IsAbstract)
            {
                EnableFallback("HealthColumn.Refresh not found");
                return;
            }

            var replacement = AccessTools.Method(typeof(ContainersPoolRuntime), nameof(ContainersPoolRuntime.IsActiveSelfForHealthyInventory));
            var transpilerMethod = AccessTools.Method(typeof(HealthyInventoryCompat), nameof(Transpiler));
            if (replacement == null || transpilerMethod == null)
            {
                EnableFallback("helper method not found");
                return;
            }

            var harmony = new Harmony(HarmonyId);
            _replacements = 0;
            harmony.Patch(refresh, transpiler: new HarmonyMethod(transpilerMethod));
            if (_replacements != 3)
            {
                try { harmony.UnpatchSelf(); } catch { }
                EnableFallback($"expected 3 get_activeSelf calls in HealthColumn.Refresh, found {_replacements}");
                return;
            }
            RefreshShimActive = true;
            ContainersPoolRuntime.LogNote("compat", $"healthyinventory: version {ver}, activeSelf shim applied to HealthColumn.Refresh ({_replacements} call(s))");

            // TSB's kept screen close skips InventoryScreen.Close, but Harmony still runs Healthy Inventory's
            // close postfix (its tiny forwarding methods can be inlined into Harmony's wrapper, so patching
            // them is unreliable). The cleanup bottoms out in the large non-inlined HealthColumn.End() and
            // InPlaceHealth.Untrack(); skip those for the synchronous TSB kept close so the combined column
            // (or in-place health view) stays alive for the next fast-show open.
            try
            {
                Type? inPlaceType = hiAssembly.GetType("HealthyInventory.InPlaceHealth", throwOnError: false);
                MethodInfo? columnEnd = columnType?.GetMethod(
                    "End",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null, Type.EmptyTypes, null);
                MethodInfo? inPlaceUntrack = inPlaceType?.GetMethod(
                    "Untrack",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null, Type.EmptyTypes, null);
                var guard = AccessTools.Method(typeof(HealthyInventoryCompat), nameof(HealthyInventoryCleanupPrefix));
                if (columnEnd == null || inPlaceUntrack == null || guard == null)
                {
                    EnableNoScreenKeepFallback($"cleanup hooks missing (columnEnd={columnEnd != null}, untrack={inPlaceUntrack != null})");
                }
                else
                {
                    harmony.Patch(columnEnd, prefix: new HarmonyMethod(guard));
                    harmony.Patch(inPlaceUntrack, prefix: new HarmonyMethod(guard));
                    ContainersPoolRuntime.LogNote("compat", "healthyinventory: cleanup guard applied to HealthColumn.End + InPlaceHealth.Untrack (layout stays alive across TSB kept close/fast-show)");
                }
            }
            catch (Exception ex)
            {
                EnableNoScreenKeepFallback("cleanup guard exception: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            EnableFallback("exception: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool HealthyInventoryCleanupPrefix()
    {
        try
        {
            // Returning false skips Healthy Inventory's cleanup for this kept close only.
            return !ContainersPoolRuntime.ConsumeHealthyInventoryCloseSkip();
        }
        catch
        {
            return true;
        }
    }

    private static void EnableNoScreenKeepFallback(string reason)
    {
        NoScreenKeep = true;
        ContainersPoolRuntime.LogNote("compat", $"healthyinventory: falling back to vanilla Show/Close ({reason})");
    }

    private static void EnableFallback(string reason)
    {
        DeactivateHeldCorpseRoot = true;
        // Refresh shim and cleanup guard are both unavailable on this path, so let vanilla Show/Close
        // run every open (Healthy Inventory re-combines naturally) instead of TSB's kept close/fast-show.
        NoScreenKeep = true;
        ContainersPoolRuntime.LogNote("compat", $"healthyinventory: falling back to deactivating held corpse loot root + vanilla Show/Close ({reason})");
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var replacement = AccessTools.Method(typeof(ContainersPoolRuntime), nameof(ContainersPoolRuntime.IsActiveSelfForHealthyInventory));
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
                && mi.Name == "get_activeSelf")
            {
                _replacements++;
                yield return new CodeInstruction(ins) { opcode = OpCodes.Call, operand = replacement };
                continue;
            }
            yield return ins;
        }
    }
}
