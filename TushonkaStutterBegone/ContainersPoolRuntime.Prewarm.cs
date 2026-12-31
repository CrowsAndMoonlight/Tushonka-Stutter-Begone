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
/// Deploy/idle prewarm: slot-view pool and corpse EquipmentTab clone prewarm, ContainedGridsView
/// layout prewarm, InventoryScreen warm and off-canvas player panel prebuild (incl. quest warning
/// prebuild and LiveGearPreview/DynamicMaps hooks around the prebuild). Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    private static void TickGridPrewarm()
    {
        if (!_gridPrewarmPending || !_prewarmEnabled || !_gridPoolOk) return;
        if (!FeatureAllowed(TsbFeature.Prewarm))
        {
            _gridPrewarmPending = false;
            _gridPrewarmItems = null;
            _gridPrewarmKeys = null;
            return;
        }
        if (!CompatGuard.Allows(TsbFeature.GridPool))
        {
            // Compatibility folded the layout pool (e.g. an unknown mod patching the layout/grid
            // classes): stop this prewarm stage so screen warm / corpse prewarm / player prebuild can
            // proceed without pooled layouts.
            _gridPrewarmPending = false;
            _gridPrewarmItems = null;
            _gridPrewarmKeys = null;
            LogInfo("prewarm: grid layout prewarm skipped (layout pool folded by compatibility)");
            return;
        }
        if (_gridPrewarmDelay > 0)
        {
            _gridPrewarmDelay--;
            return;
        }
        try
        {
            if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
            if (_gridPrewarmItems == null)
            {
                if (!TryBuildGridPrewarmQueue())
                {
                    _gridPrewarmRetries++;
                    if (_gridPrewarmRetries > 600) _gridPrewarmPending = false;
                    return;
                }
            }
            if (_gridPrewarmItems == null || _gridPrewarmKeys == null) { _gridPrewarmPending = false; return; }
            if (_gridPrewarmCursor >= _gridPrewarmItems.Count)
            {
                if (!_layoutPrewarmBuilt)
                {
                    if (!TryBuildLayoutPrewarmQueue())
                    {
                        _layoutPrewarmRetries++;
                        if (_layoutPrewarmRetries > 300)
                        {
                            _gridPrewarmPending = false;
                            LogInfo("prewarm: layout templates unavailable; template layout prewarm skipped");
                        }
                        return;
                    }
                    _layoutPrewarmBuilt = true;
                }
                if (_layoutPrewarmNames == null || _layoutPrewarmCursor >= _layoutPrewarmNames.Count)
                {
                    _gridPrewarmPending = false;
#if TSB_PROFILING
                    LogInfo($"prewarm: grid layouts complete, {_gridPrewarmCreated} player + {_layoutPrewarmCreated} template ContainedGridsView(s) built ({_layoutPrewarmTotalMs:F0} ms total, max {_layoutPrewarmMaxMs:F1} ms)");
#endif
                    return;
                }
                // Do not stack prewarm instantiations on top of deferred view work or an imminent open.
                if (PendingClose.Count > 0 || DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0 || ParkedKills.Count > 0) return;
                if (Time.frameCount <= _urgentCloseUntilFrame) return;
                string layoutName = _layoutPrewarmNames[_layoutPrewarmCursor++];
                PrewarmLayoutByName(layoutName);
                return;
            }
            int idx = _gridPrewarmCursor++;
            var item = _gridPrewarmItems[idx];
            string key = _gridPrewarmKeys[idx];
            if (item == null || item.Pointer == IntPtr.Zero) return;
            var view = ContainedGridsView.CreateGrids(item, null!);
            if (view != null && view.Pointer != IntPtr.Zero && view.m_CachedPtr != IntPtr.Zero)
            {
                try { if (view.gameObject.activeSelf) view.gameObject.SetActive(false); } catch { }
                try { view.transform.SetParent(null, false); } catch { }
                if (AddGridToPool(key, view))
                {
                    GridKeys[view.Pointer] = key;
                    _gridPrewarmCreated++;
                }
                else
                {
                    try { UnityEngine.Object.Destroy(view.gameObject); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            _gridPrewarmPending = false;
            LogOnce("grid-prewarm-tick", $"grid prewarm failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool TryBuildGridPrewarmQueue()
    {
        var world = _worldRef;
        if (world == null || world.Pointer == IntPtr.Zero || world.m_CachedPtr == IntPtr.Zero) return false;
        var player = world.MainPlayer;
        if (player == null || player.Pointer == IntPtr.Zero || player.m_CachedPtr == IntPtr.Zero) return false;
        var equipment = player.Equipment;
        if (equipment == null)
        {
            var inv = player.Inventory;
            if (inv != null) equipment = inv.Equipment;
        }
        if (equipment == null || equipment.Pointer == IntPtr.Zero) return false;

        var items = new List<Item>();
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<IntPtr>();
        var stack = new Stack<Item>();
        stack.Push(equipment);
        while (stack.Count > 0)
        {
            var it = stack.Pop();
            if (it == null || it.Pointer == IntPtr.Zero || !visited.Add(it.Pointer)) continue;
            string? k = ComputeGridPoolKey(it, null);
            if (k != null && k.StartsWith("L:", StringComparison.Ordinal) && seen.Add(k))
            {
                items.Add(it);
                keys.Add(k);
            }
            if (it is CompoundItem compound)
            {
                try
                {
                    var slots = compound.Slots;
                    if (slots != null)
                    {
                        for (int i = 0; i < slots.Length; i++)
                        {
                            var si = slots[i]?.ContainedItem;
                            if (si != null && si.Pointer != IntPtr.Zero) stack.Push(si);
                        }
                    }
                }
                catch (Exception ex) { LogError("grid-prewarm-slots", ex); }
                try
                {
                    var containers = compound.Containers;
                    if (containers != null)
                    {
                        foreach (var c in containers)
                        {
                            if (c == null) continue;
                            var cItems = c.Items;
                            if (cItems == null) continue;
                            foreach (var ci in cItems)
                                if (ci != null && ci.Pointer != IntPtr.Zero) stack.Push(ci);
                        }
                    }
                }
                catch (Exception ex) { LogError("grid-prewarm-containers", ex); }
            }
        }
        _gridPrewarmItems = items;
        _gridPrewarmKeys = keys;
        if (items.Count == 0) LogInfo("prewarm: no player layout items found; template layout prewarm will still run");
        return true;
    }

    private static bool TryBuildLayoutPrewarmQueue()
    {
        try
        {
            var factory = Comfort.Common.Singleton<ItemFactory>.Instance;
            if (factory == null || factory.Pointer == IntPtr.Zero) return false;
            var templates = factory.ItemTemplates;
            if (templates == null) return false;
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in templates)
            {
                var tpl = pair.Value;
                if (tpl == null) continue;
                string? layout = null;
                if (tpl is VestTemplate vt) layout = vt.RigLayoutName;
                else if (tpl is BackpackTemplate bt) layout = bt.GridLayoutName;
                if (string.IsNullOrEmpty(layout)) continue;
                if (!seen.Add(layout!)) continue;
                // Build a copy for every template layout even if one is already pooled (the player's own
                // rig/backpack layout pooled by the player prewarm is consumed by the kept player panel and
                // would otherwise be missing when a corpse uses the same layout).
                names.Add(layout!);
            }
            _layoutPrewarmNames = names;
            _layoutPrewarmCursor = 0;
            _layoutPrewarmCreated = 0;
#if TSB_PROFILING
            _layoutPrewarmTotalMs = 0;
            _layoutPrewarmMaxMs = 0;
#endif
            LogInfo($"prewarm: {names.Count} rig/backpack layout(s) queued for template prewarm");
            return true;
        }
        catch (Exception ex)
        {
            LogOnce("layout-prewarm-build", $"layout prewarm queue failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void PrewarmLayoutByName(string layoutName)
    {
#if TSB_PROFILING
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            string key = "L:" + layoutName;
            var template = EFT.Utilities.ResourcesCache.Pop<ContainedGridsView>("UI/Rig Layouts/" + layoutName);
            if (template == null || template.Pointer == IntPtr.Zero) return;
            var view = UnityEngine.Object.Instantiate(template);
            if (view == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero) return;
            try { if (view.gameObject.activeSelf) view.gameObject.SetActive(false); } catch { }
            try { view.transform.SetParent(null, false); } catch { }
            if (AddGridToPool(key, view))
            {
                GridKeys[view.Pointer] = key;
                _layoutPrewarmCreated++;
#if TSB_PROFILING
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                _layoutPrewarmTotalMs += ms;
                if (ms > _layoutPrewarmMaxMs) _layoutPrewarmMaxMs = ms;
                LogNote("timing", $"prewarm: layout {layoutName} instantiated in {ms:F1}ms");
#endif
            }
            else
            {
                try { UnityEngine.Object.Destroy(view.gameObject); } catch { }
            }
        }
        catch (Exception ex)
        {
            LogOnce("layout-prewarm-" + layoutName, $"layout prewarm {layoutName} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void RestoreScreenWarmIfNeeded()
    {
        if (!_screenWarmMoved) return;
        _screenWarmMoved = false;
        var s = _screenPrewarmRef;
        try
        {
            if (s != null && s.Pointer != IntPtr.Zero && s.m_CachedPtr != IntPtr.Zero)
            {
                s.transform.localPosition = _screenWarmHome;
                if (s.gameObject != null && s.gameObject.activeSelf) s.gameObject.SetActive(false);
            }
        }
        catch { }
        _screenPrewarmRef = null;
        _screenWarmGoKey = IntPtr.Zero;
        _screenWarmState = 2;
    }

    private static void TickScreenWarm()
    {
        if (_screenWarmState == 2 || !_prewarmEnabled) return;
        if (!PrewarmScreenAllowed)
        {
            if (_screenWarmState == 0) _screenWarmState = 2;
            return;
        }
        if (_worldEnding || _worldRef == null) return; // raid worlds only
        if (DynamicMapsCompat.NoRootKeepAlive) { _screenWarmState = 2; return; }
        if (_screenKey != IntPtr.Zero || _screenRef != null) { _screenWarmState = 2; return; }
        if (_gridPrewarmPending || _prewarmScheduled || _corpsePrewarmPending) return;
        int frame = Time.frameCount;
        try
        {
            if (_screenWarmState == 0)
            {
                if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
                InventoryScreen? found = null;
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<InventoryScreen>();
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        var s = all[i];
                        if (s == null || s.Pointer == IntPtr.Zero || s.m_CachedPtr == IntPtr.Zero) continue;
                        try
                        {
                            if (s.gameObject == null || !s.gameObject.scene.IsValid()) continue;
                            if (s._itemsPanel == null || s._itemsPanel.Pointer == IntPtr.Zero) continue;
                            if (s.gameObject.activeInHierarchy) continue;
                            found = s;
                            break;
                        }
                        catch { }
                    }
                }
                if (found == null) { _screenWarmState = 2; return; }
#if TSB_PROFILING
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                var tr = found.transform;
                _screenWarmHome = tr.localPosition;
                tr.localPosition = _screenWarmHome + new Vector3(100000f, 0f, 0f);
                _screenWarmMoved = true;
                _screenPrewarmRef = found;
                try { _screenWarmGoKey = found.gameObject.Pointer; } catch { _screenWarmGoKey = IntPtr.Zero; }
                found.gameObject.SetActive(true);
                _screenWarmState = 1;
                _screenWarmDoneFrame = frame;
                // Resolve+cache the screen CanvasGroup now: the first close's GetComponent<CanvasGroup>()
                // costs ~2 ms on the close frame.
                try { GetScreenCanvasGroup(found); } catch { }
#if TSB_PROFILING
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                LogNote("timing", $"prewarm: InventoryScreen off-canvas activation in {ms:F1}ms");
#endif
                return;
            }
            if (_screenWarmState == 1)
            {
                // Kept active off-canvas (not deactivated) until the first inventory open: this avoids paying
                // SetActive[InventoryScreen, True] (~4.4 ms) on the first open frame.
                return;
            }
        }
        catch (Exception ex)
        {
            LogError("screen-warm", ex);
            _screenWarmState = 2;
        }
    }

    private static void CancelScreenWarmForOpen(InventoryScreen? screen)
    {
        if (!_screenWarmMoved || screen == null || _screenPrewarmRef == null) return;
        if (screen.Pointer != _screenPrewarmRef.Pointer) return;
        try
        {
            screen.transform.localPosition = _screenWarmHome;
        }
        catch { }
        _screenWarmMoved = false;
        _screenPrewarmRef = null;
        _screenWarmGoKey = IntPtr.Zero;
        _screenWarmState = 2;
        LogNote("corpse", "prewarm: kept InventoryScreen restored on-canvas for first open");
    }

    private static void TickPlayerPrebuild()
    {
        if (!PrewarmScreenAllowed)
        {
            if (_playerPrebuildState == 0) _playerPrebuildState = 4;
            return;
        }
        if (_playerPrebuildState == 0)
        {
            if (!_prewarmEnabled || _worldRef == null) return;
            if (_prewarmScheduled || _gridPrewarmPending || _corpsePrewarmPending) return;
            if (_screenWarmState != 1 || _screenPrewarmRef == null || !IsScreenAlive(_screenPrewarmRef)) return;
            if (_screenWarmDoneFrame == 0 || Time.frameCount < _screenWarmDoneFrame + 2) return;
            if (_screenKey != IntPtr.Zero || _lastPlainItemsFrame != int.MinValue) { _playerPrebuildState = 4; return; }
            if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
            if (PendingClose.Count > 0 || DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0 || ParkedKills.Count > 0) return;
            if (Time.frameCount <= _urgentCloseUntilFrame) return;
            TryStartPlayerPrebuild();
            return;
        }
        if (_playerPrebuildState == 2)
        {
            bool completed = true;
            try { var t = _playerPrebuildTask; completed = t == null || t.IsCompleted; }
            catch { completed = true; }
            if (completed) FinishPlayerPrebuild();
            return;
        }
        if (_playerPrebuildState == 3 && _playerPrebuildPanelsReady && !_playerPrebuildInterrupted && _prebuildWarningState == 0)
            TickQuestWarningPrebuild();
    }

    private static void TickQuestWarningPrebuild()
    {
        if (!_prewarmEnabled || _worldRef == null) return;
        if (!FeatureAllowed(TsbFeature.Prewarm) || !FeatureAllowed(TsbFeature.KeepQuestWarning))
        {
            _prebuildWarningState = 2;
            return;
        }
        if (_screenWarmState != 1 || _screenPrewarmRef == null || !IsScreenAlive(_screenPrewarmRef)) return;
        if (_screenKey != IntPtr.Zero || _lastPlainItemsFrame != int.MinValue) { _prebuildWarningState = 2; return; }
        if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) return;
        if (PendingClose.Count > 0 || DeferredItemViews.Count > 0 || DeferredSlotIcons.Count > 0 || ParkedKills.Count > 0) return;
        if (Time.frameCount <= _urgentCloseUntilFrame) return;
        try
        {
            var screen = _screenPrewarmRef;
            MainQuestUnreadWarning? w = null;
            try { w = screen._unreadQuestWarning; } catch { }
            var player = _worldRef.MainPlayer;
            QuestController? quests = null;
            try { if (player != null) quests = player.QuestController; } catch { }
            if (w == null || w.Pointer == IntPtr.Zero || w.m_CachedPtr == IntPtr.Zero || quests == null || quests.Pointer == IntPtr.Zero)
            {
                _prebuildWarningRetries++;
                if (_prebuildWarningRetries > 300)
                {
                    _prebuildWarningState = 2;
                    LogOnce("prebuild-warn-skip", "prebuild: quest warning unavailable; leaving to first open");
                }
                return;
            }
#if TSB_PROFILING
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            w.Show(quests, MainQuestUnreadWarning.EUnreadWarningType.All, null!, "0");
            _prebuiltQuestWarningKey = w.Pointer;
            _prebuildWarningState = 1;
#if TSB_PROFILING
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("timing", $"prebuild: MainQuestUnreadWarning.Show in {ms:F1}ms");
#endif
        }
        catch (Exception ex)
        {
            LogError("prebuild-warning", ex);
            _prebuildWarningState = 2;
        }
    }

    internal static bool TrySkipPrebuiltQuestWarningShow(MainQuestUnreadWarning? warning)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepQuestWarning) || ErrorsTripped(GuardFeature.PrebuildWarningSkip) || _prebuildWarningState != 1 || warning == null || warning.Pointer == IntPtr.Zero) return false;
        try
        {
            if (warning.Pointer != _prebuiltQuestWarningKey) return false;
            if (!IsTrackedRaidScreenAlive()) return false;
            LogOnce("prebuild-warning-show-skip", "prebuild: MainQuestUnreadWarning.Show skipped (prebuilt during deploy)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.PrebuildWarningSkip, ex);
            return false;
        }
    }

    internal static bool TryKeepPrebuiltQuestWarningOnClose(MainQuestUnreadWarning? warning)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepQuestWarning) || ErrorsTripped(GuardFeature.PrebuildWarningClose) || _prebuildWarningState != 1 || warning == null || warning.Pointer == IntPtr.Zero) return false;
        try
        {
            if (warning.Pointer != _prebuiltQuestWarningKey) return false;
            if (IsRaidClosing || !IsTrackedRaidScreenAlive()) return false;
            LogOnce("prebuild-warning-close-skip", "prebuild: MainQuestUnreadWarning.Close skipped (kept prebuilt)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.PrebuildWarningClose, ex);
            return false;
        }
    }

    private static void TryStartPlayerPrebuild()
    {
        if (!PrewarmScreenAllowed || LiveGearPreviewCompat.NoPrebuild) { _playerPrebuildState = 4; return; }
        try
        {
            var screen = _screenPrewarmRef;
            var world = _worldRef;
            if (screen == null || world == null) { _playerPrebuildState = 4; return; }
            ItemsPanel? ip = null;
            try { ip = screen._itemsPanel; } catch { }
            if (ip == null || ip.Pointer == IntPtr.Zero || ip.m_CachedPtr == IntPtr.Zero) { _playerPrebuildState = 4; return; }
            var player = world.MainPlayer;
            if (player == null || player.Pointer == IntPtr.Zero) { RetryPlayerPrebuildRefs(); return; }
            InventoryEquipment? equipment = null;
            InventoryController? invCtrl = null;
            Inventory? inv = null;
            IHealthController? health = null;
            Profile? profile = null;
            SkillManager? skills = null;
            ItemUiContext? itemUi = null;
            try
            {
                equipment = player.Equipment;
                invCtrl = player.InventoryController;
                inv = player.Inventory;
                if (equipment == null && inv != null) equipment = inv.Equipment;
                try { health = player.ActiveHealthController; } catch { health = null; }
                if (health == null) health = player.HealthController;
                profile = player.Profile;
                skills = player.Skills;
                itemUi = ItemUiContext.Instance;
            }
            catch (Exception ex) { LogError("prebuild-refs", ex); }
            if (equipment == null || invCtrl == null || inv == null || health == null || profile == null || skills == null || itemUi == null)
            {
                RetryPlayerPrebuildRefs();
                return;
            }
            var insurance = new InsuranceCompany(null!, profile);
            _playerPrebuildInsurance = insurance;
            var sourceCtx = new EmptyItemContext(EItemViewType.Inventory);
            _playerPrebuildContext = sourceCtx;

            ip._inventoryController = invCtrl;
            ip._inventory = inv;
            ip._health = health;
            ip._itemUiContext = itemUi;
            ip._skills = skills;
            ip._profile = profile;
            ip._insurance = insurance;
            ip._currentTab = ItemsPanel.EItemsTab.Gear;
            ip._wasClosed = false;

            // Track the player identity/panel early so the prebuild's own Show hooks bind the panels as
            // the player's (the real first open re-sets the same keys in NoteRaidController/NoteRaidScreen).
            _playerInventoryControllerKey = invCtrl.Pointer;
            _playerEquipmentKey = equipment.Pointer;
            _playerEquipmentRef = equipment;
            _itemsPanelRef = ip;
            _itemsPanelKey = ip.Pointer;
            _gearTabActive = true;
            _prebuildEquipmentCtxKey = IntPtr.Zero;

            _prebuildActive = true;
            _playerPrebuildState = 2;
            // Activate the ItemsPanel root now, while the screen is still active off-canvas: otherwise the
            // first open's ItemsPanel.Show SetActive(true) enables the whole prebuilt hierarchy at once
            // (SetActive ~3 ms + Canvas/layout rebuild ~15 ms). Its OnEnable/canvas work then happens here.
            try
            {
                if (!ip.gameObject.activeSelf)
                {
#if TSB_PROFILING
                    long ta = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                    ip.gameObject.SetActive(true);
#if TSB_PROFILING
                    double ams = (System.Diagnostics.Stopwatch.GetTimestamp() - ta) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    LogNote("timing", $"prebuild: ItemsPanel root activated off-canvas in {ams:F1}ms");
#endif
                }
            }
            catch (Exception ex) { LogError("prebuild-activate", ex); }
            // First-call warm-ups for the close path: CameraManager.Blur(false) (~1.8 ms cold) and
            // PlayerInventoryController.SetNextProcessLocked (~0.6 ms cold; setting false is a no-op).
            try
            {
#if TSB_PROFILING
                long tw = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                CameraManager.Instance?.Blur(false, 0.5f);
#if TSB_PROFILING
                double wms = (System.Diagnostics.Stopwatch.GetTimestamp() - tw) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                LogNote("timing", $"prewarm: CameraManager.Blur(false) in {wms:F1}ms");
#endif
            }
            catch (Exception ex) { LogError("prebuild-blur-warm", ex); }
            try
            {
                if (invCtrl is EFT.Player.PlayerInventoryController pic)
                {
#if TSB_PROFILING
                    long tw = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                    pic.SetNextProcessLocked(false);
#if TSB_PROFILING
                    double wms = (System.Diagnostics.Stopwatch.GetTimestamp() - tw) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    LogNote("timing", $"prewarm: SetNextProcessLocked warm in {wms:F1}ms");
#endif
                }
            }
            catch (Exception ex) { LogError("prebuild-lock-warm", ex); }
#if TSB_PROFILING
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            _playerPrebuildStartTicks = t0;
#endif
            Il2CppSystem.Threading.Tasks.Task? task = null;
            try
            {
                task = ip.UpdateEquipment(equipment, sourceCtx, true, true);
                _playerPrebuildTask = task;
            }
            catch (Exception ex)
            {
                LogError("prebuild-start", ex);
                _prebuildActive = false;
                _playerPrebuildState = 4;
                _playerPrebuildPanelsReady = false;
                return;
            }
#if TSB_PROFILING
            _playerPrebuildFirstFrameMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#endif
            bool completed = task == null;
            try { completed = task == null || task.IsCompleted; } catch { completed = true; }
#if TSB_PROFILING
            LogNote("timing", $"prebuild: player ItemsPanel.UpdateEquipment started (sync {_playerPrebuildFirstFrameMs:F1}ms, completed={completed})");
#endif
            if (completed) FinishPlayerPrebuild();
        }
        catch (Exception ex)
        {
            LogError("prebuild-tick", ex);
            _prebuildActive = false;
            _playerPrebuildState = 4;
        }
    }

    private static void RetryPlayerPrebuildRefs()
    {
        _playerPrebuildRetries++;
        if (_playerPrebuildRetries > 600)
        {
            _playerPrebuildState = 4;
            LogOnce("prebuild-skip", "prebuild: player refs unavailable; first open builds normally");
        }
    }

    private static void FinishPlayerPrebuild()
    {
        _prebuildActive = false;
        var task = _playerPrebuildTask;
        bool faulted = false;
#if TSB_PROFILING
        string faultMsg = string.Empty;
#endif
        try
        {
            if (task != null && task.IsFaulted)
            {
                faulted = true;
#if TSB_PROFILING
                try { faultMsg = task.Exception?.InnerException?.Message ?? task.Exception?.Message ?? string.Empty; } catch { }
#endif
            }
        }
        catch { }
        if (faulted)
        {
            _playerPrebuildState = 4;
            _playerPrebuildPanelsReady = false;
#if TSB_PROFILING
            double faultMs = _playerPrebuildStartTicks != 0
                ? (System.Diagnostics.Stopwatch.GetTimestamp() - _playerPrebuildStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
                : 0;
            LogOnce("prebuild-fault", $"prebuild: UpdateEquipment faulted after {faultMs:F0}ms: {faultMsg}");
#endif
            return;
        }
        bool eqOpen = false, contOpen = false;
        try
        {
            var ip = _itemsPanelRef;
            eqOpen = ip != null && ip._equipmentPanel != null && IsOpenEquipmentTab(ip._equipmentPanel);
            contOpen = ip != null && ip._containers != null && IsOpenContainersPanel(ip._containers);
        }
        catch { }
        _playerPrebuildState = 3;
        _playerPrebuildPanelsReady = eqOpen || contOpen;
        try
        {
            var ip = _itemsPanelRef;
            var qp = ip != null ? ip._quickUse : null;
            if (qp != null && qp.Pointer != IntPtr.Zero && qp.m_CachedPtr != IntPtr.Zero && qp.gameObject != null && qp.gameObject.activeSelf)
            {
                _quickShown = true;
                _quickKept = false;
            }
        }
        catch { }
#if TSB_PROFILING
        double ms = _playerPrebuildStartTicks != 0
            ? (System.Diagnostics.Stopwatch.GetTimestamp() - _playerPrebuildStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
            : 0;
        LogNote("timing", $"prebuild: player ItemsPanel.UpdateEquipment finished in {ms:F0}ms (sync {_playerPrebuildFirstFrameMs:F1}ms; equipment={eqOpen} containers={contOpen} quick={_quickShown}; deferred={DeferredItemViews.Count}/{DeferredSlotIcons.Count})");
#endif
    }

    [System.Diagnostics.Conditional("TSB_PROFILING")]
    internal static void NoteFirstOpenContext(ItemContext? itemContext)
    {
        if (_worldEnding || !_enabled || itemContext == null || itemContext.Pointer == IntPtr.Zero) return;
        try
        {
            LogOnce("first-open-ctx", $"prebuild: first open context {itemContext.GetType().Name} viewType={(int)itemContext.ViewType} (prebuild used Inventory={(int)EItemViewType.Inventory}, panelsReady={_playerPrebuildPanelsReady}, state={_playerPrebuildState})");
        }
        catch { }
    }

    internal static void BeginItemsPanelShowScope()
    {
        if (_worldEnding) return;
        _inItemsPanelShow = true;
        _inItemsPanelShowFrame = Time.frameCount;
    }

    internal static void EndItemsPanelShowScope()
    {
        _inItemsPanelShow = false;
    }

    private static ComplexStashPanel? FindCorpsePrewarmPanel()
    {
        try
        {
            var ip = _itemsPanelRef;
            var p = ip != null && ip.Pointer != IntPtr.Zero && ip.m_CachedPtr != IntPtr.Zero ? ip._complexStashPanel : null;
            if (p != null && p.Pointer != IntPtr.Zero && p.m_CachedPtr != IntPtr.Zero) return p;
            var found = UnityEngine.Resources.FindObjectsOfTypeAll<ComplexStashPanel>();
            if (found != null)
            {
                for (int i = 0; i < found.Length; i++)
                {
                    var c = found[i];
                    if (c == null || c.Pointer == IntPtr.Zero || c.m_CachedPtr == IntPtr.Zero) continue;
                    try
                    {
                        if (c.gameObject == null || !c.gameObject.scene.IsValid()) continue;
                    }
                    catch { continue; }
                    if (c._equipmentPanelSource == null || c._lootPanel == null) continue;
                    return c;
                }
            }
        }
        catch (Exception ex) { LogError("corpse-prewarm-find", ex); }
        return null;
    }

    private static void TickCorpsePrewarm()
    {
        if (!_corpsePrewarmPending) return;
        if (!FeatureAllowed(TsbFeature.Prewarm) || !FeatureAllowed(TsbFeature.KeepCorpse))
        {
            _corpsePrewarmPending = false;
            return;
        }
        // Let the slot-view and layout prewarms finish first so heavy prewarm instantiations never stack.
        if (_gridPrewarmPending || _prewarmScheduled) return;
        int frame = Time.frameCount;
        if (frame < _corpsePrewarmNextFrame) return;
        try
        {
            if (_corpsePrewarmStep == 0 && _complexPanelKey != IntPtr.Zero) { _corpsePrewarmPending = false; return; }
            var p = _corpsePrewarmPanel;
            if (p == null || p.Pointer == IntPtr.Zero || p.m_CachedPtr == IntPtr.Zero)
            {
                p = FindCorpsePrewarmPanel();
                if (p == null)
                {
                    if (frame - _corpsePrewarmStartFrame > 1800) _corpsePrewarmPending = false;
                    _corpsePrewarmNextFrame = frame + 30;
                    return;
                }
                _corpsePrewarmPanel = p;
            }
            // Build/warm only while the inventory is not on screen: either never opened yet in this raid
            // (its hierarchy is inactive) or the kept raid screen is hidden off-canvas.
            bool hidden = _screenRef == null || _screenMoved || _screenKept;
            if (!hidden) return;
            if (Time.unscaledDeltaTime * 1000.0 > PrewarmFrameBudgetMs) { _corpsePrewarmNextFrame = frame + 1; return; }

#if TSB_PROFILING
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            int step = _corpsePrewarmStep;
            switch (step)
            {
                case 0:
                {
                    if (p._equipmentPanel != null) { _corpsePrewarmPending = false; return; }
                    var src = p._equipmentPanelSource;
                    if (src == null || p._lootPanel == null || p._containersPanel == null || p._complexPanel == null)
                    {
                        _corpsePrewarmPending = false;
                        return;
                    }
                    var clone = UnityEngine.Object.Instantiate(src, p._lootPanel, false);
                    if (clone == null) return;
                    try { if (clone.gameObject.activeSelf) clone.gameObject.SetActive(false); } catch { }
                    p._equipmentPanel = clone;
                    _complexPanelKey = p.Pointer;
                    _complexPanelRef = p;
                    _corpseTab = clone;
                    break;
                }
                case 1:
                    try
                    {
                        var eq = _playerEquipmentRef;
                        if (eq == null)
                        {
                            var world = _worldRef;
                            if (world != null && world.Pointer != IntPtr.Zero && world.m_CachedPtr != IntPtr.Zero)
                            {
                                var player = world.MainPlayer;
                                if (player != null && player.Pointer != IntPtr.Zero) eq = player.Equipment;
                            }
                        }
                        if (eq != null)
                        {
                            var owner = ContainerExtensions.GetOwner(eq.Parent);
                            // Evaluate the container-name getter now to warm its localization/cache during deploy prewarm.
                            if (owner != null) _ = owner.ContainerName;
                        }
                    }
                    catch (Exception ex) { LogError("corpse-warm-owner", ex); }
                    break;
                case 2:
                    try
                    {
                        var gridText = p._complexGridName;
                        if (gridText != null) gridText.text = LocalizationManager.Instance.LocalizedValue("LOOT");
                    }
                    catch (Exception ex) { LogError("corpse-warm-gridtext", ex); }
                    break;
                case 3:
                    try
                    {
                        var nameText = p._containerName;
                        if (nameText != null)
                        {
                            string orig = nameText.text ?? string.Empty;
                            nameText.text = orig.Length == 0 ? " " : orig + " ";
                            nameText.text = orig;
                        }
                    }
                    catch (Exception ex) { LogError("corpse-warm-nametext", ex); }
                    break;
                case 4:
                    try { p.UI?.AddDisposable(new Action(() => { })); }
                    catch (Exception ex) { LogError("corpse-warm-adddisp", ex); }
#if TSB_PROFILING
                    LogNote("timing", $"prewarm: corpse step {step} in {(System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1}ms");
#endif
                    _corpsePrewarmPending = false;
                    _corpsePrewarmStep = 0;
                    LogInfo("prewarm: corpse EquipmentTab clone built ahead of first corpse open");
                    return;
                default:
                    _corpsePrewarmPending = false;
                    _corpsePrewarmStep = 0;
                    return;
            }
#if TSB_PROFILING
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LogNote("timing", $"prewarm: corpse step {step} in {ms:F1}ms");
#endif
            _corpsePrewarmStep++;
            _corpsePrewarmNextFrame = frame + 2;
        }
        catch (Exception ex)
        {
            LogError("corpse-prewarm", ex);
            _corpsePrewarmPending = false;
        }
    }

}
