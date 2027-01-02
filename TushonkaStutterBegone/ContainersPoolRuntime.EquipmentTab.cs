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
/// Player EquipmentTab keep-alive (Show/Hide/Close skipped and off-canvas hide). Part of
/// ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{

    // ---- Player EquipmentTab keep-alive (raid only) ----

    /// <summary>EquipmentTab.Show prefix hook. Returns true when the original Show was skipped.</summary>
    internal static bool TrySkipPlayerEquipmentShow(EquipmentTab? tab, ItemContext? equipmentContext, InventoryEquipment? equipment, InventoryController? inventoryController, SkillManager? skills, InsuranceCompany? insurance)
    {
        _tabShowSkipped = false;
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.KeepEquipmentShow) || tab == null || tab.Pointer == IntPtr.Zero) return false;
        try
        {
            IntPtr tabKey = tab.Pointer;
            bool oldDead = _playerEquipmentTabKey != IntPtr.Zero && !IsAliveTab(_playerEquipmentTabRef);
            if ((_playerEquipmentTabKey == IntPtr.Zero || oldDead) && _playerEquipmentKey != IntPtr.Zero && equipment != null && equipment.Pointer == _playerEquipmentKey)
            {
                if (oldDead)
                {
                    _playerEquipmentTabKey = IntPtr.Zero;
                    _playerEquipmentTabRef = null;
                    _equipTabMoved = false;
                    _equipTabHomeLocalPos = default;
                }
                _playerEquipmentTabKey = tabKey;
                _playerEquipmentTabRef = tab;
                LogNote("keep-alive", $"tracking player EquipmentTab tab=0x{tabKey.ToInt64() & 0xFFFFFF:X} built={IsOpenEquipmentTab(tab)}");
            }
            if (tabKey != _playerEquipmentTabKey) return false;
            if (!_playerEquipmentTabAlive || !IsOpenEquipmentTab(tab))
            {
                if (_playerEquipmentTabAlive || IsOpenEquipmentTab(tab))
                    LogOnce("keep-equipment-miss", $"keep-alive miss: EquipmentTab.Show ran normally (alive={_playerEquipmentTabAlive})");
                _playerEquipmentTabAlive = false;
                if (_equipTabMoved)
                {
                    try { tab.transform.localPosition = _equipTabHomeLocalPos; } catch { }
                    _equipTabMoved = false;
                }
                return false; // let the normal Show rebuild it
            }

            if (_prebuildActive && _playerPrebuildState == 2 && _prebuildEquipmentCtxKey == IntPtr.Zero
                && equipmentContext != null && equipmentContext.Pointer != IntPtr.Zero)
                _prebuildEquipmentCtxKey = equipmentContext.Pointer;
            bool prebuildCtx = _playerPrebuildInterrupted && equipmentContext != null && equipmentContext.Pointer != IntPtr.Zero
                && equipmentContext.Pointer == _prebuildEquipmentCtxKey;
            if (!prebuildCtx)
            {
                if (equipment != null) tab._equipment = equipment;
                if (inventoryController != null) tab._inventoryController = inventoryController;
                ApplyEquipmentRefs(tab, equipmentContext, inventoryController, skills, insurance);
            }
            if (_equipTabMoved)
            {
                try { tab.transform.localPosition = _equipTabHomeLocalPos; } catch { }
                _equipTabMoved = false;
            }
            if (!tab.gameObject.activeSelf) tab.gameObject.SetActive(true);
            _tabShowSkipped = true;
            LogOnce("keep-equipment-show", "keep-alive: player EquipmentTab.Show skipped (tab re-activated)");
            return true;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepEquipmentShow, ex);
            return false;
        }
    }

    internal static void OnEquipmentShowFinished(EquipmentTab? tab)
    {
        if (_worldEnding) return;
        try
        {
            if (_tabShowSkipped)
            {
                _tabShowSkipped = false;
                return;
            }
            if (tab != null && tab.Pointer != IntPtr.Zero && tab.Pointer == _playerEquipmentTabKey)
            {
                _playerEquipmentTabAlive = IsOpenEquipmentTab(tab);
            }
        }
        catch (Exception ex)
        {
            LogError("equipment-show-postfix", ex);
        }
    }

    private static void RestoreMovedEquipmentTabIfNeeded()
    {
        if (!_equipTabMoved) return;
        var tab = _playerEquipmentTabRef;
        try
        {
            if (tab != null && tab.Pointer != IntPtr.Zero && tab.m_CachedPtr != IntPtr.Zero)
                tab.transform.localPosition = _equipTabHomeLocalPos;
        }
        catch { }
        _equipTabMoved = false;
    }

    private static bool HidePlayerEquipmentTabOffCanvas(EquipmentTab tab)
    {
        if (_equipTabMoved) return true;
        try
        {
            if (!tab.gameObject.activeSelf) return false;
            var tr = tab.transform;
            _equipTabHomeLocalPos = tr.localPosition;
            tr.localPosition = _equipTabHomeLocalPos + new Vector3(100000f, 0f, 0f);
            _equipTabMoved = true;
            LogOnce("keep-equipment-offcanvas", "keep-alive: player EquipmentTab hidden off-canvas across tab switch");
            return true;
        }
        catch (Exception ex)
        {
            LogError("equipment-offcanvas", ex);
            return false;
        }
    }

    /// <summary>EquipmentTab.Hide prefix hook. Keeps the player's tab alive across inventory closes and tab switches.</summary>
    internal static bool TrySkipPlayerEquipmentHide(EquipmentTab? tab)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.KeepEquipmentHide) || tab == null || tab.Pointer == IntPtr.Zero) return false;
        try
        {
            if (tab.Pointer != _playerEquipmentTabKey) return false;
            if (!_playerEquipmentTabAlive || !IsOpenEquipmentTab(tab))
            {
                _playerEquipmentTabAlive = false;
                RestoreMovedEquipmentTabIfNeeded();
                return false;
            }
            if (IsRaidClosing || _gearTabActive)
            {
                LogOnce("keep-equipment-hide", "keep-alive: player EquipmentTab.Hide skipped (inventory close / gear tab still active)");
                return true;
            }
            // Tab switch away from Gear: keep the tab alive, hide it off-canvas instead of closing it.
            if (HidePlayerEquipmentTabOffCanvas(tab)) return true;
            _playerEquipmentTabAlive = false;
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepEquipmentHide, ex);
            return false;
        }
    }

    /// <summary>UIElement.Close prefix hook. Keeps the player's EquipmentTab alive across inventory closes and tab switches.</summary>
    internal static bool TrySkipPlayerEquipmentClose(UIElement? element)
    {
        if (_worldEnding) return false;
        if (!FeatureAllowed(TsbFeature.KeepPanels) || ErrorsTripped(GuardFeature.KeepEquipmentClose) || element == null || _playerEquipmentTabKey == IntPtr.Zero) return false;
        try
        {
            if (element.Pointer != _playerEquipmentTabKey) return false;
            if (element is not EquipmentTab tab) return false;
            if (!_playerEquipmentTabAlive || !IsOpenEquipmentTab(tab))
            {
                _playerEquipmentTabAlive = false;
                RestoreMovedEquipmentTabIfNeeded();
                return false;
            }
            if (IsRaidClosing || _gearTabActive)
            {
                LogOnce("keep-equipment-close", "keep-alive: player EquipmentTab.Close skipped (inventory close / gear tab still active)");
                return true;
            }
            // Tab switch away from Gear: keep the tab alive, hide it off-canvas instead of closing it.
            if (HidePlayerEquipmentTabOffCanvas(tab)) return true;
            _playerEquipmentTabAlive = false;
            return false;
        }
        catch (Exception ex)
        {
            NoteError(GuardFeature.KeepEquipmentClose, ex);
            return false;
        }
    }

    private static bool IsOpenEquipmentTab(EquipmentTab tab)
    {
        if (tab == null || tab.Pointer == IntPtr.Zero) return false;
        var dict = tab._slotViews;
        if (dict == null || dict.Count == 0) return false;
        // SlotView.Show sets _isOpen = true; SlotView.Close sets it to false.
        int open = 0;
        foreach (var pair in dict)
        {
            var view = pair.Value;
            if (IsAlive(view) && view._isOpen) open++;
        }
        return open > 0;
    }
}
