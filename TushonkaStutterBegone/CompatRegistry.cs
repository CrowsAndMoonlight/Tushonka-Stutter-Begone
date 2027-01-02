namespace TushonkaStutterBegone;

/// <summary>
/// Central registry of TSB's version-gated compatibility shims. Owns the single EnsureAll() pass,
/// the per-patch allowlist lookup used by CompatGuard, and the union of shim-imposed feature folds.
/// Each shim's identity/version/patch verification stays in its own class; this registry only
/// connects them so adding a shim does not require editing CompatGuard's owner/assembly lists.
/// </summary>
internal static class CompatRegistry
{
    /// <summary>Runs every shim's one-time detection/apply pass. Safe to call repeatedly.</summary>
    internal static void EnsureAll()
    {
        DynamicMapsCompat.EnsureApplied();
        HealthyInventoryCompat.EnsureApplied();
        LiveGearPreviewCompat.EnsureApplied();
        KeycardPouchCompat.EnsureApplied();
        LootRadiusCompat.EnsureApplied();
        UIFixesCompat.EnsureApplied();
        QuestScreenOptimizationCompat.EnsureApplied();
        FieldTerminalCompat.EnsureApplied();
    }

    /// <summary>
    /// True when a foreign Harmony patch belongs to a known-compatible shim that reports itself
    /// supported and active. Unsupported versions or failed shims return false (strict fallback).
    /// </summary>
    internal static bool IsKnownPatch(string? owner, string? assemblyName)
    {
        if (DynamicMapsCompat.KnownActive && DynamicMapsCompat.MatchesPatch(owner, assemblyName)) return true;
        if (HealthyInventoryCompat.KnownActive && HealthyInventoryCompat.MatchesPatch(owner, assemblyName)) return true;
        if (LiveGearPreviewCompat.KnownActive && LiveGearPreviewCompat.MatchesPatch(owner, assemblyName)) return true;
        if (KeycardPouchCompat.KnownActive && KeycardPouchCompat.MatchesPatch(owner, assemblyName)) return true;
        if (LootRadiusCompat.KnownActive && LootRadiusCompat.MatchesPatch(owner, assemblyName)) return true;
        if (UIFixesCompat.KnownActive && UIFixesCompat.MatchesPatch(owner, assemblyName)) return true;
        if (QuestScreenOptimizationCompat.KnownActive && QuestScreenOptimizationCompat.MatchesPatch(owner, assemblyName)) return true;
        if (FieldTerminalCompat.KnownActive && FieldTerminalCompat.MatchesPatch(owner, assemblyName)) return true;
        return false;
    }

    /// <summary>Union of feature groups folded by active compatibility shims (in addition to CompatGuard's sticky mask).</summary>
    internal static TsbFeature FoldFeatures
    {
        get
        {
            var mask = TsbFeature.None;
            if (DynamicMapsCompat.KnownActive) mask |= DynamicMapsCompat.FoldFeatures;
            if (HealthyInventoryCompat.KnownActive) mask |= HealthyInventoryCompat.FoldFeatures;
            if (LiveGearPreviewCompat.KnownActive) mask |= LiveGearPreviewCompat.FoldFeatures;
            if (KeycardPouchCompat.KnownActive) mask |= KeycardPouchCompat.FoldFeatures;
            if (LootRadiusCompat.KnownActive) mask |= LootRadiusCompat.FoldFeatures;
            if (UIFixesCompat.KnownActive) mask |= UIFixesCompat.FoldFeatures;
            if (QuestScreenOptimizationCompat.KnownActive) mask |= QuestScreenOptimizationCompat.FoldFeatures;
            if (FieldTerminalCompat.KnownActive) mask |= FieldTerminalCompat.FoldFeatures;
            return mask;
        }
    }
}
