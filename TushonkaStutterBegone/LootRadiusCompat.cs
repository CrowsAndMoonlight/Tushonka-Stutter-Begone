using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;

namespace TushonkaStutterBegone;

/// <summary>
/// Version-gated compatibility for DrakiaXYZ-LootRadius 1.6.x (GUID xyz.drakia.lootradius, assembly
/// DrakiaXYZ-LootRadius). LootRadius shows nearby ground items in the inventory's own SimpleStashPanel
/// by creating a LootRadiusPanel from an async ItemsPanel.Show postfix, using a fake ReferenceGrid with
/// ID "lootRadiusGrid" and per-frame item-view updates for dropped/picked-up items. It also patches
/// GridView.CanDrag / GridView.HighlightItemViewPosition for that grid.
/// Compatibility rules while LootRadius 1.6.x is active (KnownActive true, which also makes
/// CompatGuard allow LootRadius's Harmony owners):
///  - Kept screen close/fast-show stays enabled while the verified 1.6.x bridge is available.
///    LootRadius builds LootRadiusPanel from its ItemsPanel.Show postfix (plain raid open only) and
///    closes it through the ItemsPanel.UI disposable on a vanilla inventory close. TSB's kept close
///    skips that Close/UI dispose and fast-show skips Show(full)/ItemsPanel.Show, so the bridge:
///      * OnKeptScreenClose calls LootRadiusPanel.Current.Close() and nulls its _stashPanel field, so
///        the still-registered ItemsPanel.UI disposable becomes a harmless no-op later.
///      * OnFastShow bumps LootPanelOpenPatch._showCount (invalidating in-flight async postfixes),
///        creates a new LootRadiusPanel and calls its Show(...) with the fresh itemContext /
///        inventoryController and the kept ItemsPanel's _sortingTable/_searchAvailability/_currentTab.
///        This gives a fresh nearby-items scan at the player's current position on every plain open.
///    Every bridge member is resolved and verified at compat init; if one is missing the shim stays
///    allowlisted but DisableScreenKeep stays true (vanilla Show/Close, safe fallback).
///  - TSB's grid item-view deferral is bypassed for LootRadius's fake ReferenceGrid (grid ID
///    "lootRadiusGrid") so nearby-item views exist synchronously for LootRadius's live AddItemView /
///    RemoveItemView updates; deferral stays enabled for normal containers/corpses and slot icons.
///  - TSB's SimpleStashPanel keep-across-Gear/Health-tab-switch shortcuts skip only the fake nearby
///    stash; real container loot keeps its tab-switch keep.
/// Unsupported versions or missing expected patches leave KnownActive false so CompatGuard's strict
/// auto-fallback applies.
/// </summary>
internal static class LootRadiusCompat
{
    private const string AssemblyName = "DrakiaXYZ-LootRadius";
    private const string FakeGridId = "lootRadiusGrid";
    private const string PanelTypeName = "DrakiaXYZ.LootRadius.Helpers.LootRadiusPanel";
    private const string PatchTypeName = "DrakiaXYZ.LootRadius.Patches.LootPanelOpenPatch";

    private static bool _checked;
    private static bool _bridgeResolved;
    private static string _bridgeError = "";
    private static Type? _panelType;
    private static ConstructorInfo? _panelCtor;
    private static MethodInfo? _panelShow;
    private static MethodInfo? _panelClose;
    private static PropertyInfo? _panelCurrent;
    private static FieldInfo? _stashPanelField;
    private static FieldInfo? _showCountField;

    // Last plain raid ItemsPanel.Show arguments, captured by TSB's existing prefix hook. Fast-show
    // skips Show(full)/ItemsPanel.Show, so the LootRadius bridge reuses these values to rebuild the
    // nearby-items panel exactly like LootRadius's own postfix would have done.
    private static bool _hasPlainCapture;
    private static ItemContext? _plainSourceContext;
    private static InventoryController? _plainInventoryController;
    private static SortingTable? _plainSortingTable;
    private static SimpleStashPanel.EStashSearchAvailability _plainSearchAvailability;
    private static ItemsPanel.EItemsTab _plainCurrentTab;

    /// <summary>True when DrakiaXYZ-LootRadius 1.6.x is loaded.</summary>
    internal static bool Detected { get; private set; }

    /// <summary>True when the supported LootRadius version and its expected patches were verified.</summary>
    internal static bool Applied { get; private set; }

    /// <summary>True only for a supported LootRadius version whose expected patches are present.</summary>
    internal static bool KnownActive => Detected && Applied;

    /// <summary>True when the supported version's LootRadiusPanel members needed for the kept-screen
    /// bridge were verified (close on kept close, fresh nearby panel on fast-show).</summary>
    internal static bool ScreenKeepBridgeAvailable => KnownActive && _bridgeResolved;

    /// <summary>Feature groups folded while LootRadius compatibility is active (none).</summary>
    internal static TsbFeature FoldFeatures => TsbFeature.None;

    /// <summary>True for Harmony patches applied from DrakiaXYZ-LootRadius (known owner ids only when the patch assembly is unavailable).</summary>
    internal static bool MatchesPatch(string? owner, string? assemblyName)
    {
        if (!string.IsNullOrEmpty(assemblyName))
            return string.Equals(assemblyName, AssemblyName, StringComparison.OrdinalIgnoreCase);
        return string.Equals(owner, "xyz.drakia.lootradius", StringComparison.Ordinal)
            || string.Equals(owner, "LootPanelOpenPatch", StringComparison.Ordinal)
            || string.Equals(owner, "QuestItemDragPatch", StringComparison.Ordinal)
            || string.Equals(owner, "DropItemHighlightPatch", StringComparison.Ordinal);
    }

    /// <summary>
    /// True while TSB must not use kept InventoryScreen close / fast-show: only when LootRadius 1.6.x
    /// is active and the nearby-panel bridge members could not be verified. With the bridge available
    /// kept screen runs alongside LootRadius (panel rebuilt at the current position on fast-show).
    /// </summary>
    internal static bool DisableScreenKeep => KnownActive && !_bridgeResolved;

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
            _bridgeResolved = ResolveBridge(asm);
            string screenMode = _bridgeResolved
                ? "kept screen enabled with nearby-panel fast-show bridge"
                : "kept screen off (nearby-panel bridge unavailable: " + _bridgeError + ")";
            ContainersPoolRuntime.LogNote("compat", $"lootradius: version {ver}, compatibility active ({screenMode}; fake-stash SimpleStash tab-switch keep off; nearby-items ReferenceGrid excluded from grid deferral)");
        }
        catch (Exception ex)
        {
            EnableFallback("exception: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Resolves the LootRadius 1.6.x bridge members; any missing member leaves the bridge
    /// unavailable so ScreenKeep stays off for this supported version.</summary>
    private static bool ResolveBridge(Assembly asm)
    {
        _bridgeError = "";
        try
        {
            _panelType = asm.GetType(PanelTypeName, false);
            if (_panelType == null)
            {
                _bridgeError = "LootRadiusPanel type missing";
                return false;
            }
            _panelCtor = _panelType.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            _panelShow = _panelType.GetMethod(
                "Show", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[]
                {
                    typeof(ItemsPanel), typeof(Player), typeof(ItemContext), typeof(InventoryController),
                    typeof(SortingTable), typeof(SimpleStashPanel.EStashSearchAvailability), typeof(ItemsPanel.EItemsTab),
                }, null);
            _panelClose = _panelType.GetMethod(
                "Close", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            _panelCurrent = _panelType.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (_panelCurrent != null && (_panelCurrent.GetMethod == null || _panelCurrent.PropertyType != _panelType)) _panelCurrent = null;
            _stashPanelField = _panelType.GetField("_stashPanel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (_stashPanelField != null && _stashPanelField.FieldType != typeof(SimpleStashPanel)) _stashPanelField = null;
            var patchType = asm.GetType(PatchTypeName, false);
            _showCountField = patchType?.GetField("_showCount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (_showCountField != null && _showCountField.FieldType != typeof(int)) _showCountField = null;
            if (_panelCtor == null || _panelShow == null || _panelClose == null || _panelCurrent == null
                || _stashPanelField == null || _showCountField == null)
            {
                _bridgeError = $"members missing (ctor={_panelCtor != null}, Show={_panelShow != null}, Close={_panelClose != null}, Current={_panelCurrent != null}, _stashPanel={_stashPanelField != null}, _showCount={_showCountField != null})";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            _bridgeError = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>Captures the arguments of a plain in-raid ItemsPanel.Show (lootItem == null), the only
    /// case LootRadius's LootPanelOpenPatch postfix builds a nearby-items panel for. Called from TSB's
    /// ItemsPanel.Show prefix hook.</summary>
    internal static void CapturePlainOpen(CompoundItem? lootItem, bool inRaid, ItemContext? sourceContext,
        InventoryController? inventoryController, ItemsPanel.EItemsTab currentTab, SortingTable? sortingTable,
        SimpleStashPanel.EStashSearchAvailability searchAvailability)
    {
        if (!KnownActive || !inRaid || lootItem != null) return;
        try
        {
            if (sourceContext == null || inventoryController == null) return;
            _plainSourceContext = sourceContext;
            _plainInventoryController = inventoryController;
            _plainCurrentTab = currentTab;
            _plainSortingTable = sortingTable;
            _plainSearchAvailability = searchAvailability;
            _hasPlainCapture = true;
        }
        catch { }
    }

    /// <summary>
    /// Called by TSB's kept InventoryScreen close after the screen has been hidden off-canvas.
    /// Mirrors vanilla LootRadius behavior (the LootRadiusPanel.Close registered on ItemsPanel.UI would
    /// have run when the inventory closed) so no panel stays Current while the inventory is closed.
    /// </summary>
    internal static void OnKeptScreenClose()
    {
        if (!ScreenKeepBridgeAvailable) return;
        try
        {
            object? current = _panelCurrent!.GetValue(null);
            if (current == null) return;
            ClosePanel(current, "kept-close");
            ContainersPoolRuntime.LogNote("compat", "lootradius: nearby panel closed on kept screen close");
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogNote("compat", $"lootradius: kept-close bridge failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Called by TSB's fast-show (plain Gear open on the kept raid screen, where Show(full) and
    /// ItemsPanel.Show were skipped). Rebuilds LootRadius's nearby-items panel for the player's current
    /// position exactly like its ItemsPanel.Show postfix would have done after a vanilla open.
    /// </summary>
    internal static void OnFastShow(ItemsPanel? itemsPanel, ItemContext? itemContext, InventoryController? inventoryController)
    {
        if (!ScreenKeepBridgeAvailable || itemsPanel == null || itemsPanel.Pointer == IntPtr.Zero || itemsPanel.m_CachedPtr == IntPtr.Zero
            || inventoryController == null) return;
        try
        {
            Player? player = null;
            try
            {
                if (Singleton<GameWorld>.Instantiated)
                {
                    var world = Singleton<GameWorld>.Instance;
                    if (world != null) player = world.MainPlayer;
                }
            }
            catch { }
            if (player == null || player.Pointer == IntPtr.Zero) return;

            ItemContext? sourceContext = itemContext ?? _plainSourceContext;
            if (sourceContext == null || sourceContext.Pointer == IntPtr.Zero || !_hasPlainCapture)
            {
                ContainersPoolRuntime.LogNote("compat", "lootradius: fast-show bridge skipped (no captured ItemsPanel.Show context)");
                return;
            }
            InventoryController? controller = inventoryController ?? _plainInventoryController;
            if (controller == null) return;

            object? current = null;
            try { current = _panelCurrent!.GetValue(null); } catch { }
            if (current != null) ClosePanel(current, "fast-show-replace");

            // Invalidate any earlier async LootPanelOpenPatch postfix still awaiting its Show task.
            try
            {
                int showCount = (int)(_showCountField!.GetValue(null) ?? 0);
                _showCountField.SetValue(null, showCount + 1);
            }
            catch { }

            object panel = _panelCtor!.Invoke(null);
            _panelShow!.Invoke(panel, new object?[]
            {
                itemsPanel, player, sourceContext, controller, _plainSortingTable, _plainSearchAvailability, _plainCurrentTab,
            });
            ContainersPoolRuntime.LogNote("compat", "lootradius: nearby panel rebuilt on fast-show (kept screen)");
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogNote("compat", $"lootradius: fast-show bridge failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void ClosePanel(object panel, string reason)
    {
        try { _panelClose!.Invoke(panel, null); }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("compat", $"lootradius: panel Close failed ({reason}): {ex.GetType().Name}: {ex.Message}"); }
        // LootRadiusPanel.Close closes _stashPanel but leaves the ItemsPanel.UI disposable registered.
        // Clearing the field makes that later Close a no-op instead of closing the panel a second time.
        try { _stashPanelField!.SetValue(panel, null); } catch { }
    }

    /// <summary>True for LootRadius's fake ReferenceGrid (grid ID "lootRadiusGrid") while compatibility is active.</summary>
    internal static bool IsFakeGrid(Grid? grid)
    {
        if (!KnownActive || grid == null || grid.Pointer == IntPtr.Zero) return false;
        try { return string.Equals(grid.ID, FakeGridId, StringComparison.Ordinal); }
        catch { return false; }
    }

    /// <summary>True for LootRadius's fake nearby-items stash item (its grid list contains the
    /// "lootRadiusGrid" ReferenceGrid). Used to keep TSB's SimpleStash tab-switch keep off only for the
    /// nearby panel while real container loot can still be kept across Gear/Health switches.</summary>
    internal static bool IsFakeStashItem(CompoundItem? item)
    {
        if (!KnownActive || item == null || item.Pointer == IntPtr.Zero) return false;
        try
        {
            var grids = item.Grids;
            if (grids == null) return false;
            for (int i = 0; i < grids.Length; i++)
            {
                var grid = grids[i];
                if (grid != null && IsFakeGrid(grid)) return true;
            }
        }
        catch { }
        return false;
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
