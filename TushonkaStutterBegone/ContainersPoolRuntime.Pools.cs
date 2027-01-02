using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using EFT;
using EFT.Achievements;
using EFT.CameraControl;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Prestige;
using EFT.Quests;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Health;
using EFT.UI.Insurance;
using EFT.UI.Quests;
using EFT.UI.Screens;
using UnityEngine;
using UnityEngine.UI;

namespace TushonkaStutterBegone;

/// <summary>
/// SlotView pool (per equipment slot), GeneratedGridsView GridView clone pool and
/// ContainedGridsView layout pool helpers. Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    private static void ApplyEquipmentRefs(EquipmentTab tab, ItemContext? equipmentContext, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        var dict = tab._slotViews;
        if (dict == null) return;
        foreach (var pair in dict) ApplySlotRefs(pair.Value, equipmentContext, inventoryController, skills, insurance);
    }

    private static bool IsOpenContainersPanel(ContainersPanel panel)
    {
        if (panel == null || panel.Pointer == IntPtr.Zero) return false;
        var dict = panel._slotViews;
        if (dict == null || dict.Count == 0) return false;
        int open = 0;
        foreach (var pair in dict)
        {
            var view = pair.Value;
            if (IsAlive(view) && view._isOpen) open++;
        }
        return open > 0;
    }

    private static void ApplyContainersRefs(ContainersPanel panel, ItemContext? parentContext, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        var dict = panel._slotViews;
        if (dict != null)
        {
            foreach (var pair in dict) ApplySlotRefs(pair.Value, parentContext, inventoryController, skills, insurance);
        }
        if (panel._dogtagSlotView != null) ApplySlotRefs(panel._dogtagSlotView, parentContext, inventoryController, skills, insurance);
    }

    private static void ApplySlotRefs(SlotView? view, ItemContext? parentContext, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        if (!IsAlive(view)) return;
        try
        {
            if (parentContext != null) view!.ParentItemContext = parentContext;
            if (inventoryController != null) view!.ItemController = inventoryController;
            view!.ItemUiContext = ItemUiContext.Instance;
            if (skills != null) view.Skills = skills;
            if (insurance != null) view.InsuranceCompany = insurance;
        }
        catch (Exception ex)
        {
            LogOnce("apply-refs", $"refresh slot refs failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void DetachBeforeClose(ContainersPanel? panel, string reason, bool allowPlayer = false)
    {
        if (_worldEnding) return;
        if (!_enabled || !CompatGuard.Allows(TsbFeature.SlotPool) || panel == null) return;

        try
        {
            if (panel.Pointer == IntPtr.Zero) return;
            IntPtr panelKey = panel.Pointer;
            if (!allowPlayer && panelKey == _playerPanelKey) return; // player's raid panel is kept alive

            var dict = panel._slotViews;
            if (dict != null && dict.Count > 0)
            {
                var keys = new List<EquipmentSlot>(dict.Count);
                foreach (var pair in dict) keys.Add(pair.Key);

                foreach (var key in keys)
                {
                    var view = dict[key];
                    if (IsAlive(view)) MarkFree(view, panelKey, key, true);
                }
                dict.Clear();
            }

            var dogtag = panel._dogtagSlotView;
            if (dogtag != null)
            {
                if (IsAlive(dogtag)) MarkFree(dogtag, panelKey, EquipmentSlot.Dogtag, true);
                panel._dogtagSlotView = null;
            }
        }
        catch (Exception ex)
        {
            LogOnce("detach-" + reason, $"detach({reason}) failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static bool TryReuse(ContainersPanel? panel, EquipmentSlot slotName, out SlotView view)
    {
        view = null!;
        if (_worldEnding) return false;
        if (!_enabled || !CompatGuard.Allows(TsbFeature.SlotPool) || panel == null || panel.Pointer == IntPtr.Zero || _forceNewInstantiate > 0) return false;

        try
        {
            IntPtr panelKey = panel.Pointer;
            int slot = (int)slotName;
            PooledEntry? best = null;
            List<IntPtr>? deadKeys = null;

            foreach (var pair in Pool)
            {
                var entry = pair.Value;
                if (!IsAlive(entry.View))
                {
                    (deadKeys ??= new List<IntPtr>()).Add(pair.Key);
                    continue;
                }
                if (!entry.Free || entry.Slot != slot) continue;
                if (entry.LastPanel == panelKey)
                {
                    best = entry;
                    break;
                }
                if (best == null) best = entry;
            }
            if (deadKeys != null)
            {
                for (int i = 0; i < deadKeys.Count; i++) Pool.Remove(deadKeys[i]);
            }
            if (best == null) return false;

            var cached = best.View;
            best.Free = false;
            best.LastPanel = panelKey;

            // Show expects a freshly closed view. Detached views are normally closed on an idle frame
            // before they are reused (TickPendingClose); if reuse happens first, close it here instead.
            if (best.NeedsClose || cached._isOpen)
            {
                best.NeedsClose = false;
                CloseQuietly(cached);
            }

            if (slotName == EquipmentSlot.Pockets && best.HasPocketsBaseSpacing)
            {
                // ContainersPanel.Show adds +10 spacing every time it runs. Reused views need the
                // original value restored before Show applies its adjustment again.
                var layout = cached.gameObject.GetComponent<HorizontalLayoutGroup>();
                if (layout != null) layout.spacing = best.PocketsBaseSpacing;
            }

            view = cached;
            return true;
        }
        catch (Exception ex)
        {
            LogOnce("reuse", $"reuse failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    internal static void StoreNew(ContainersPanel? panel, EquipmentSlot slotName, SlotView? view)
    {
        if (_worldEnding) return;
        if (!_enabled || !CompatGuard.Allows(TsbFeature.SlotPool) || panel == null || panel.Pointer == IntPtr.Zero || view == null || !IsAlive(view)) return;

        try
        {
            IntPtr key = view.Pointer;
            if (!Pool.TryGetValue(key, out var entry))
            {
                entry = new PooledEntry { View = view };
                Pool[key] = entry;
            }
            entry.Slot = (int)slotName;
            entry.LastPanel = panel.Pointer;
            entry.Free = false;
            entry.NeedsClose = false;
            if (slotName == EquipmentSlot.Pockets && !entry.HasPocketsBaseSpacing)
            {
                var layout = view.gameObject.GetComponent<HorizontalLayoutGroup>();
                if (layout != null)
                {
                    entry.PocketsBaseSpacing = layout.spacing;
                    entry.HasPocketsBaseSpacing = true;
                }
            }
        }
        catch (Exception ex)
        {
            LogOnce("store", $"store failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static void FixPocketsAfterShow(ContainersPanel? panel)
    {
        if (_worldEnding) return;
        if (!_enabled || !CompatGuard.Allows(TsbFeature.SlotPool) || panel == null) return;
        try
        {
            var dict = panel._slotViews;
            if (dict == null || !dict.TryGetValue(EquipmentSlot.Pockets, out var view) || view == null) return;
            FixPocketsOrder(view);
        }
        catch (Exception ex)
        {
            LogError("fix-pockets-after-show", ex);
        }
    }

    // EFT's SearchableItemView.Show parents the pockets grids view ("Default Grids Template(Clone)") as the
    // last child of the Pockets SlotView. On a fresh view the Dogtag Slot is added after it, but on a
    // reused view the previous Dogtag Slot survives while the grids view is recreated, so the grids view
    // ends up after the Dogtag Slot and the HorizontalLayoutGroup pushes the pocket cells 145 px right.
    private static void FixPocketsOrder(SlotView view)
    {
        if (view == null || view.Pointer == IntPtr.Zero) return;
        try
        {
            var root = view.transform;
            int count = root.childCount;
            Transform? grids = null;
            Transform? dogtag = null;
            for (int i = 0; i < count; i++)
            {
                var child = root.GetChild(i);
                if (child == null) continue;
                string name = child.name ?? "";
                if (grids == null && (child.gameObject.GetComponent<ContainedGridsView>() != null || name.StartsWith("Default Grids Template", StringComparison.Ordinal)))
                    grids = child;
                else if (dogtag == null && name == "Dogtag Slot")
                    dogtag = child;
            }
            if (grids == null || dogtag == null) return;
            int gi = grids.GetSiblingIndex();
            int di = dogtag.GetSiblingIndex();
            if (gi > di)
            {
                grids.SetSiblingIndex(di);
                LogOnce("pockets-order", $"pool: pockets order fixed (moved grids child {gi} -> {di}, before Dogtag Slot)");
            }
        }
        catch (Exception ex)
        {
            LogError("fix-pockets-order", ex);
        }
    }

    private static bool MarkFree(SlotView view, IntPtr panelKey, EquipmentSlot slot, bool needsClose)
    {
        IntPtr key = view.Pointer;
        if (key == IntPtr.Zero) return false;
        if (!Pool.TryGetValue(key, out var entry))
        {
            entry = new PooledEntry { View = view };
            Pool[key] = entry;
        }
        entry.Slot = (int)slot;
        entry.LastPanel = panelKey;
        entry.Free = true;
        entry.NeedsClose = needsClose;
        if (needsClose)
        {
            PendingClose.Enqueue(key);
            _pendingCloseDelayFrames = PendingCloseDelayFrames;
        }
        return true;
    }

    private static bool HasFreeViewForPanel(IntPtr panelKey, EquipmentSlot slot)
    {
        int slotInt = (int)slot;
        foreach (var entry in Pool.Values)
        {
            if (entry.Free && entry.Slot == slotInt && entry.LastPanel == panelKey && IsAlive(entry.View)) return true;
        }
        return false;
    }

    private static bool FindPanels()
    {
        var found = Resources.FindObjectsOfTypeAll<ContainersPanel>();
        if (found == null) return false;

        int count = found.Length;
        for (int i = 0; i < count; i++)
        {
            var panel = found[i];
            if (panel == null || panel.Pointer == IntPtr.Zero) continue;
            try
            {
                if (panel.gameObject == null) continue;
                if (!panel.gameObject.scene.IsValid()) continue;
                var names = ContainersPanel._slotNames;
                if (names == null || names.Length == 0) continue;
                if (panel._defaultSlotTemplate == null || panel._slotViewsContainer == null) continue;
                if (!PrewarmPanels.Contains(panel)) PrewarmPanels.Add(panel);
            }
            catch { }
        }

        if (PrewarmPanels.Count > 0)
        {
            LogInfo($"prewarm: tracking {PrewarmPanels.Count} active ContainersPanel instance(s)");
            try
            {
                var names = ContainersPanel._slotNames;
                var vals = new List<string>(names.Length);
                for (int i = 0; i < names.Length; i++) vals.Add($"{(int)names[i]}:{names[i]}");
                LogInfo($"prewarm: slotNames=[{string.Join(",", vals)}]");
            }
            catch { }
            return true;
        }
        return false;
    }

    private static void PrewarmOneSlot()
    {
        for (int attempt = 0; attempt < PrewarmPanels.Count; attempt++)
        {
            if (PrewarmPanels.Count == 0) return;
            int index = _prewarmCursor % PrewarmPanels.Count;
            _prewarmCursor = (index + 1) % PrewarmPanels.Count;
            var panel = PrewarmPanels[index];

            if (panel == null || panel.Pointer == IntPtr.Zero || panel._slotViewsContainer == null || panel._defaultSlotTemplate == null)
            {
                PrewarmPanels.RemoveAt(index);
                if (_prewarmCursor > index) _prewarmCursor--;
                continue;
            }

            var openDict = panel._slotViews;
            if (openDict != null && openDict.Count > 0)
            {
                _prewarmScheduled = false;
                PrewarmPanels.Clear();
                LogInfo("prewarm: inventory opened before prewarm finished; leaving remaining slots to normal open");
                return;
            }

            if (!PrewarmQueues.TryGetValue(panel.Pointer, out var queue))
            {
                queue = new Queue<EquipmentSlot>();
                var names = ContainersPanel._slotNames;
                for (int i = 0; i < names.Length; i++) queue.Enqueue(names[i]);
                PrewarmQueues[panel.Pointer] = queue;
            }

            while (queue.Count > 0)
            {
                var next = queue.Dequeue();
                if (HasFreeViewForPanel(panel.Pointer, next)) continue;

                SlotView? view;
                _forceNewInstantiate++;
                try { view = panel.InstantiateSlotView(next); }
                finally { _forceNewInstantiate--; }
                if (view == null || !IsAlive(view)) continue;

                try
                {
                    view.gameObject.SetActive(false);
                    view.transform.SetParent(panel._slotViewsContainer, false);
                }
                catch { }
                MarkFree(view, panel.Pointer, next, false);
                _prewarmCreated++;
                return; // one Instantiate per frame
            }

            PrewarmQueues.Remove(panel.Pointer);
            PrewarmPanels.RemoveAt(index);
            if (_prewarmCursor > index) _prewarmCursor--;
            if (PrewarmPanels.Count == 0)
            {
                _prewarmScheduled = false;
#if TSB_DIAG
                _diagSlotsDoneFrame = Time.frameCount;
#endif
                LogInfo($"prewarm: complete, {_prewarmCreated} ContainersPanel slot view(s) built across frames (pool={Pool.Count}, f={Time.frameCount}, deploy={_deployWindowActive})");
                return;
            }
        }
    }

    // ---- GeneratedGridsView GridView clone pooling ----

    private static void ClearGridViewPool(bool destroy)
    {
        if (destroy)
        {
            foreach (var list in GridViewPool.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var gv = list[i];
                    try { if (gv != null && gv.Pointer != IntPtr.Zero && gv.m_CachedPtr != IntPtr.Zero) UnityEngine.Object.Destroy(gv.gameObject); } catch { }
                }
            }
        }
        GridViewPool.Clear();
        GridViewTemplates.Clear();
    }

    internal static void EnableGridViewPool(bool enabled)
    {
        _gridViewPoolOk = enabled;
    }

    /// <summary>GeneratedGridsView.&lt;Show&gt;b__1_0 prefix hook: reuse a pooled GridView clone for the
    /// same _gridViewTemplate instead of Object.Instantiate on every container Show.</summary>
    internal static bool TryTakePooledGridView(GeneratedGridsView? owner, ref GridView result)
    {
        if (_worldEnding) return false;
        if (!_enabled || !_gridViewPoolOk || !CompatGuard.Allows(TsbFeature.GridViewPool) || owner == null || owner.Pointer == IntPtr.Zero) return false;
        try
        {
            var template = owner._gridViewTemplate;
            if (template == null || template.Pointer == IntPtr.Zero || template.m_CachedPtr == IntPtr.Zero) return false;
            IntPtr key = template.Pointer;
            if (!GridViewPool.TryGetValue(key, out var list)) return false;
            while (list.Count > 0)
            {
                int last = list.Count - 1;
                var gv = list[last];
                list.RemoveAt(last);
                if (gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) continue;
                try { gv.transform.SetParent(owner.transform, false); }
                catch (Exception ex) { LogError("gv-pool-parent", ex); continue; }
                if (GridViewTemplates.Count > 512) GridViewTemplates.Clear();
                GridViewTemplates[gv.Pointer] = key;
                result = gv;
                LogOnce("gv-pool-reuse", "grid-pool: reused pooled GridView clone instead of Instantiate");
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            LogError("gv-pool-take", ex);
            return false;
        }
    }

    /// <summary>GeneratedGridsView.&lt;Show&gt;b__1_0 postfix hook: remember which template a freshly
    /// instantiated GridView clone came from so it can be recycled once the grids view is parked.</summary>
    internal static void RememberGridViewTemplate(GeneratedGridsView? owner, GridView? created)
    {
        if (_worldEnding) return;
        if (!_enabled || !_gridViewPoolOk || !CompatGuard.Allows(TsbFeature.GridViewPool) || owner == null || created == null || created.Pointer == IntPtr.Zero) return;
        try
        {
            var template = owner._gridViewTemplate;
            if (template == null || template.Pointer == IntPtr.Zero) return;
            if (GridViewTemplates.Count > 512) GridViewTemplates.Clear();
            GridViewTemplates[created.Pointer] = template.Pointer;
        }
        catch (Exception ex)
        {
            LogError("gv-pool-remember", ex);
        }
    }

    private static bool TryPoolGridView(GridView? gv)
    {
        if (_worldEnding) return false;
        if (!_enabled || !_gridViewPoolOk || !CompatGuard.Allows(TsbFeature.GridViewPool) || gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) return false;
        if (!GridViewTemplates.TryGetValue(gv.Pointer, out var key)) return false;
        int total = 0;
        foreach (var pair in GridViewPool) total += pair.Value.Count;
        if (total >= GridViewPoolMaxTotal) return false;
        if (!GridViewPool.TryGetValue(key, out var list))
        {
            list = new List<GridView>();
            GridViewPool[key] = list;
        }
        if (list.Count >= GridViewPoolMaxPerTemplate) return false;
        try { gv.transform.SetParent(null, false); }
        catch { return false; }
        GridViewTemplates.Remove(gv.Pointer);
        list.Add(gv);
        LogOnce("gv-pool-recycle", "grid-pool: recycled GridView clone into pool");
        return true;
    }

    // ---- ContainedGridsView pooling (SearchableItemView grid layouts) ----

    private static void ClearGridPool(bool destroy)
    {
        if (destroy)
        {
            foreach (var list in GridPool.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    try { if (v != null && v.Pointer != IntPtr.Zero && v.m_CachedPtr != IntPtr.Zero) UnityEngine.Object.Destroy(v.gameObject); } catch { }
                }
            }
        }
        GridPool.Clear();
        GridKeys.Clear();
    }

    private static string? ComputeGridPoolKey(Item? item, ContainedGridsView? template)
    {
        try
        {
            if (item != null)
            {
                // Same lookup as ContainedGridsView.CreateGrids: the prefab is chosen by the item's
                // GridLayoutComponent template layout name ("UI/Rig Layouts/<LayoutName>").
                GridLayoutComponent? glc = null;
                try { glc = item.GetItemComponent<GridLayoutComponent>(); } catch (Exception ex) { LogError("grid-key-comp", ex); return null; }
                if (glc != null && glc.Template != null)
                {
                    string name = glc.Template.LayoutName;
                    if (!string.IsNullOrEmpty(name)) return "L:" + name;
                }
            }
            if (template != null && template.Pointer != IntPtr.Zero)
                return "T:" + template.Pointer.ToInt64().ToString("X");
        }
        catch (Exception ex)
        {
            LogError("grid-key", ex);
        }
        return null;
    }

    private static bool AddGridToPool(string key, ContainedGridsView view)
    {
        int total = 0;
        foreach (var pair in GridPool) total += pair.Value.Count;
        if (total >= GridPoolMaxTotal) return false;
        if (!GridPool.TryGetValue(key, out var list))
        {
            list = new List<ContainedGridsView>();
            GridPool[key] = list;
        }
        if (list.Count >= GridPoolMaxPerKey) return false;
        list.Add(view);
        return true;
    }

    private static bool TryTakePooledGrid(string key, out ContainedGridsView view)
    {
        view = null!;
        if (!GridPool.TryGetValue(key, out var list)) return false;
        while (list.Count > 0)
        {
            int last = list.Count - 1;
            var candidate = list[last];
            list.RemoveAt(last);
            if (candidate == null || candidate.Pointer == IntPtr.Zero || candidate.m_CachedPtr == IntPtr.Zero) continue;
            view = candidate;
            return true;
        }
        return false;
    }

    /// <summary>ContainedGridsView.CreateGrids prefix hook: reuse a pooled layout instance for the same
    /// layout template instead of Object.Instantiate (~1.4 ms per call, ~7.6 ms first open).</summary>
    internal static void EnableGridPool(bool enabled)
    {
        _gridPoolOk = enabled;
    }

    internal static bool TryTakePooledGridForCreateGrids(Item? item, ContainedGridsView? template, ref ContainedGridsView result, out string? state)
    {
        state = null;
        if (_worldEnding) return false;
        if (!_enabled || !_gridPoolOk || !CompatGuard.Allows(TsbFeature.GridPool)) return false;
        // Keycard Pouch's pouch layout gets a PouchMapsView attached to its ContainedGridsView that
        // reparents the GridViews; never hand it a recycled layout (and never record a pool key for it).
        if (KeycardPouchCompat.IsPouchItem(item)) return false;
        try
        {
            string? key = ComputeGridPoolKey(item, template);
            if (key == null) return false;
            if (TryTakePooledGrid(key, out var pooled))
            {
                result = pooled;
                state = "P";
                GridKeys[pooled.Pointer] = key; // keep the view recyclable after this Show
                LogOnce("grid-pool-reuse", $"grid-pool: reused ContainedGridsView ({key}) instead of Instantiate");
                return true; // skip original
            }
            state = "K" + key;
        }
        catch (Exception ex)
        {
            LogError("grid-pool-take", ex);
            state = null;
        }
        return false;
    }

    internal static void RememberCreatedGrids(ContainedGridsView? result, string? state)
    {
        if (_worldEnding) return;
        if (!_enabled || !_gridPoolOk || !CompatGuard.Allows(TsbFeature.GridPool) || result == null || result.Pointer == IntPtr.Zero || state == null) return;
        if (state.Length < 2 || state[0] != 'K') return;
        try
        {
            if (GridKeys.Count > 256) GridKeys.Clear();
            GridKeys[result.Pointer] = state.Substring(1);
        }
        catch (Exception ex) { LogError("grid-pool-remember", ex); }
    }

    /// <summary>SearchableItemView Show cleanup lambda prefix: normally UIElement.Close(oldGrids) +
    /// Object.Destroy(oldGrids). Park the view in the pool instead and skip the destroy.</summary>
    internal static bool TryRecycleGridsForCleanup(SearchableItemView.__c__DisplayClass12_0? display)
    {
        if (_worldEnding) return false;
        if (!_enabled || !_gridPoolOk || !CompatGuard.Allows(TsbFeature.GridPool) || display == null) return false;
        try
        {
            var grids = display.containedGridsView;
            if (grids == null || grids.Pointer == IntPtr.Zero || grids.m_CachedPtr == IntPtr.Zero) return false;
            if (KeycardPouchCompat.ContainsPouchGrids(grids))
            {
                // Keycard Pouch's PouchMapsView owns/reparents these GridViews; never pool the layout or
                // its grid clones. Forget stale tracking entries and let vanilla Close + Destroy run so
                // PouchMapsView.OnDestroy performs its normal cleanup.
                GridKeys.Remove(grids.Pointer);
                try
                {
                    var pouchGvs = grids.GridViews;
                    if (pouchGvs != null)
                    {
                        for (int i = 0; i < pouchGvs.Length; i++)
                        {
                            var pgv = pouchGvs[i];
                            if (pgv != null && pgv.Pointer != IntPtr.Zero) GridViewTemplates.Remove(pgv.Pointer);
                        }
                    }
                }
                catch { }
                return false;
            }
            if (!GridKeys.TryGetValue(grids.Pointer, out var key)) return false;
            GridKeys.Remove(grids.Pointer);

            var owner = display.__4__this;
            // Make sure child grid/slot views are fully closed (releases their item views & subscriptions)
            // before parking the layout; both Close() implementations are idempotent.
            try
            {
                var gvs = grids.GridViews;
                if (gvs != null)
                {
                    bool generated = grids is GeneratedGridsView;
                    for (int i = 0; i < gvs.Length; i++)
                    {
                        var gv = gvs[i];
                        if (gv == null || gv.Pointer == IntPtr.Zero || gv.m_CachedPtr == IntPtr.Zero) continue;
                        if (gv.Grid != null) gv.Close();
                        // GeneratedGridsView.Show instantiates a fresh clone of _gridViewTemplate for every
                        // grid on each Show; park the closed clone in the GridView pool instead of leaving
                        // it under the pooled grids view.
                        if (generated)
                        {
                            if (!TryPoolGridView(gv))
                            {
                                // Could not pool the per-Show GridView clone (pool folded, no template
                                // mapping or cap reached): destroy it so the recycled layout does not
                                // keep stale child GridViews under a fresh Show.
                                try { GridViewTemplates.Remove(gv.Pointer); } catch { }
                                try { UnityEngine.Object.Destroy(gv.gameObject); } catch { }
                            }
                        }
                    }
                }
                var svs = grids.SlotViews;
                if (svs != null)
                {
                    for (int i = 0; i < svs.Length; i++)
                    {
                        var sv = svs[i];
                        if (sv != null && sv.Pointer != IntPtr.Zero && sv.m_CachedPtr != IntPtr.Zero && sv._isOpen) sv.Close();
                    }
                }
            }
            catch (Exception ex) { LogError("grid-pool-children", ex); }
            try { if (grids.UI != null) grids.UI.Dispose(); } catch (Exception ex) { LogError("grid-pool-ui", ex); }
            try { if (grids.gameObject.activeSelf) grids.gameObject.SetActive(false); } catch (Exception ex) { LogError("grid-pool-off", ex); }
            try { grids.transform.SetParent(null, false); } catch (Exception ex) { LogError("grid-pool-parent", ex); }
            if (owner != null)
            {
                try { owner._containedGridsView = null!; } catch { }
            }
            if (AddGridToPool(key, grids))
            {
                LogOnce("grid-pool-recycle", $"grid-pool: recycled ContainedGridsView (keys={GridKeys.Count})");
            }
            else
            {
                try { UnityEngine.Object.Destroy(grids.gameObject); } catch { }
            }
            return true; // skip vanilla Close + Destroy
        }
        catch (Exception ex)
        {
            LogError("grid-pool-cleanup", ex);
            return false;
        }
    }

    private static bool IsAlive(SlotView? view)
    {
        return view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero;
    }

    private static void CloseQuietly(SlotView view)
    {
        try { view.Close(); }
        catch (Exception ex) { LogOnce("view-close", $"SlotView.Close failed: {ex.GetType().Name}: {ex.Message}"); }
    }
}
