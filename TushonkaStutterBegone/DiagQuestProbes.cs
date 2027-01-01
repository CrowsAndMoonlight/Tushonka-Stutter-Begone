#if TSB_DIAG
using System.Diagnostics;
using System.Reflection;
using System.Text;
using EFT.Quests;
using EFT.UI;
using EFT.UI.Quests;
using HarmonyLib;

namespace TushonkaStutterBegone;

/// <summary>
/// Diagnostic-only per-frame timing probes for the raid Tasks quest surfaces (Side task expansion
/// and Story chapter/task rebuilds). Installed only in diagnostic builds; writes one aggregated
/// "qprobe" log line per frame with any probe activity. Release builds compile this file out.
/// </summary>
internal static class DiagQuestProbes
{
    private struct Acc
    {
        public double TotalMs;
        public int Count;
        public double MaxMs;
    }

    private static readonly Dictionary<string, Acc> FrameAcc = new(StringComparer.Ordinal);
    private static readonly List<string> FrameOrder = new();
    private static int _openTaskDepth;
    private static int _notesListShowDepth;
    private static int _chapterDescDepth;
    private static int _watchUntilFrame;
    internal static bool ForceGate;

    private static void ProbeStart(out long __state)
    {
        __state = Stopwatch.GetTimestamp();
    }

    private static void OpenTaskStart(out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        _openTaskDepth++;
        _watchUntilFrame = UnityEngine.Time.frameCount + 14;
    }

    private static void ChapterDescStart(out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        _chapterDescDepth++;
        _watchUntilFrame = UnityEngine.Time.frameCount + 14;
    }

    private static void GatedStart(out long __state)
    {
        __state = (_openTaskDepth > 0 || _chapterDescDepth > 0 || ForceGate) ? Stopwatch.GetTimestamp() : 0;
    }

    private static void CanvasStart(out long __state)
    {
        __state = (ForceGate || UnityEngine.Time.frameCount <= _watchUntilFrame) ? Stopwatch.GetTimestamp() : 0;
    }

    private static void WatchStart(out long __state)
    {
        __state = (ForceGate || UnityEngine.Time.frameCount <= _watchUntilFrame) ? Stopwatch.GetTimestamp() : 0;
    }

    private static void WatchActionStart(out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        _watchUntilFrame = UnityEngine.Time.frameCount + 14;
    }

    private static void StatsCloseStart(UIElement __instance, out long __state)
    {
        __state = 0;
        try
        {
            if (__instance != null && __instance.Pointer != IntPtr.Zero && __instance.TryCast<StatisticsSpawn>() != null)
                __state = Stopwatch.GetTimestamp();
        }
        catch { }
    }

    private static void ChapterDescGatedStart(out long __state)
    {
        __state = _chapterDescDepth > 0 ? Stopwatch.GetTimestamp() : 0;
    }

    private static void NotesListStart(out long __state)
    {
        __state = Stopwatch.GetTimestamp();
        _notesListShowDepth++;
    }

    private static void NotesListGatedStart(out long __state)
    {
        __state = _notesListShowDepth > 0 ? Stopwatch.GetTimestamp() : 0;
    }

    private static void End(string label, long start)
    {
        try
        {
            if (start <= 0) return;
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            if (ms < 0.005 || ms > 10000.0) return;
            if (!FrameAcc.TryGetValue(label, out var acc))
            {
                acc = default;
                FrameOrder.Add(label);
            }
            acc.TotalMs += ms;
            acc.Count++;
            if (ms > acc.MaxMs) acc.MaxMs = ms;
            FrameAcc[label] = acc;
        }
        catch { }
    }

    internal static void Flush()
    {
        if (FrameAcc.Count == 0) return;
        try
        {
            var sb = new StringBuilder();
            sb.Append("f=").Append(UnityEngine.Time.frameCount);
            for (int i = 0; i < FrameOrder.Count; i++)
            {
                string label = FrameOrder[i];
                if (!FrameAcc.TryGetValue(label, out var acc)) continue;
                sb.Append(' ').Append(label).Append('=').Append(acc.TotalMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                if (acc.Count > 1) sb.Append('x').Append(acc.Count).Append("(max ").Append(acc.MaxMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).Append(')');
            }
            ContainersPoolRuntime.LogNote("qprobe", sb.ToString());
        }
        catch { }
        FrameAcc.Clear();
        FrameOrder.Clear();
    }

    private static void EndOpenTask(long __state)
    {
        if (_openTaskDepth > 0) _openTaskDepth--;
        End("NotesTask.OpenTask", __state);
    }
    private static void EndNotesTaskShow(long __state) => End("NotesTask.Show", __state);
    private static void EndGatedTmpSetText(long __state) => End("TMP.set_text", __state);
    private static void EndGatedDestroyChildren(long __state) => End("DestroyAllChildren", __state);
    private static void EndGatedObjViewShow(long __state) => End("QuestObjectivesView.Show", __state);
    private static void EndGatedObjUpdateTimer(long __state) => End("QuestObjectivesView.UpdateTimer", __state);
    private static void EndGatedInnerObjCreate(long __state) => End("QuestObjectiveView.CreateViewList", __state);
    private static void EndGatedItemWideShow(long __state) => End("ItemWideView.Show", __state);
    private static void EndGatedItemDesc(long __state) => End("ItemWideView.SetDescription", __state);
    private static void EndGatedItemTooltip(long __state) => End("ItemWideView.SetupTooltip", __state);
    private static void EndGatedItemIconShow(long __state) => End("ItemIconView.Show", __state);
    private static void EndGatedLoadIcon(long __state) => End("ItemFactory.LoadItemIcon", __state);
    private static void EndGatedTooltipShow(long __state) => End("TradingTooltip.Show", __state);
    private static void EndGatedSetupHeader(long __state) => End("RewardList.SetupHeader", __state);
    private static void EndGatedStatShow(long __state) => End("StatView.Show", __state);
    private static void EndGatedTraderShow(long __state) => End("TraderRewardView.Show", __state);
    private static void EndGatedStashShow(long __state) => End("StashRowsRewardView.Show", __state);
    private static void EndGatedCommonShow(long __state) => End("CommonHorizontalRewardView.Show", __state);
    private static void EndGatedCustomShow(long __state) => End("CustomizationRewardView.Show", __state);
    private static void EndGatedRichSetMask(long __state) => End("RichText.SetMask", __state);
    private static void EndGatedTaskMarkMask(long __state) => End("NotesTask.SetMarkMask", __state);
    private static void EndGatedSubConditions(long __state) => End("CondObj.SubscribeConditions", __state);
    private static void EndGatedUpdConditions(long __state) => End("CondObj.UpdateConditions", __state);
    private static void EndGatedObjStartOp(long __state) => End("QuestObjectivesView.StartOp", __state);
    private static void EndGatedObjCreateList(long __state) => End("QuestObjectivesView.CreateList", __state);
    private static void EndGatedAddRewardView(long __state) => End("QuestRewardList.AddReward", __state);
    private static void EndGatedObjChildConditions(long __state) => End("QuestObjectivesView.GetChildConditions", __state);
    private static void EndGatedObjDisplay0(long __state) => End("QuestObjectivesView.b__0", __state);
    private static void EndGatedObjDisplay1(long __state) => End("QuestObjectivesView.b__1", __state);
    private static void EndGatedLayoutForce(long __state) => End("Layout.ForceRebuild", __state);
    private static void EndGatedScrollUpdate(long __state) => End("ScrollRectNoDrag.UpdateLayout", __state);
    private static void EndChapterDescShow(long __state)
    {
        if (_chapterDescDepth > 0) _chapterDescDepth--;
        End("ChapterDesc.Show", __state);
    }
    private static void EndChapterLoadAssign(long __state) => End("ChapterDesc.LoadAndAssign", __state);
    private static void EndChapterLoadIcon(long __state) => End("ChapterDesc.LoadIcon", __state);
    private static void EndChapterImageSprite(long __state) => End("ChapterDesc.ImageSetSprite", __state);
    private static void EndChapterUpdateStatus(long __state) => End("ChapterDesc.UpdateStatus", __state);
    private static void EndLinkedItemViewShow(long __state) => End("LinkedItemView.Show", __state);
    private static void EndDescRewardList(long __state) => End("Desc.ShowRewardList", __state);
    private static void EndDescClearRewards(long __state) => End("Desc.ClearRewards", __state);
    private static void EndDescClose(long __state) => End("Desc.Close", __state);
    private static void EndRewardListInit(long __state) => End("QuestRewardList.Init", __state);
    private static void EndRewardViewShow(long __state) => End("QuestRewardView.Show", __state);
    private static void EndObjectiveViewShow(long __state) => End("QuestObjectiveView.Show", __state);
    private static void EndTaskSelected(long __state) => End("TasksPanel.TaskSelected", __state);
    private static void EndMqtShow(long __state) => End("MQT.Show", __state);
    private static void EndMqtSelectFirst(long __state) => End("MQT.SelectFirstChapter", __state);
    private static void EndMqtSelectChapter(long __state) => End("MQT.SelectChapter", __state);
    private static void EndMqtShowHistory(long __state) => End("MQT.ShowHistory", __state);
    private static void EndChapterListShow(long __state) => End("ChapterList.Show", __state);
    private static void EndChapterIconShow(long __state) => End("ChapterIcon.Show", __state);
    private static void EndChapterTasksShow(long __state) => End("ChapterTasks.Show", __state);
    private static void EndChapterTasksUpdate(long __state) => End("ChapterTasks.UpdateConditions", __state);
    private static void EndTaskListShow(long __state) => End("TaskList.Show", __state);
    private static void EndTaskViewShow(long __state) => End("TaskView.Show", __state);
    private static void EndLinkedItemsShow(long __state) => End("LinkedItems.Show", __state);
    private static void EndNotesListShow(long __state)
    {
        if (_notesListShowDepth > 0) _notesListShowDepth--;
        End("NotesList.Show", __state);
    }
    private static void EndNoteViewShow(long __state) => End("NoteView.Show", __state);
    private static void EndUnreadWarningShow(long __state) => End("UnreadWarning.Show", __state);
    private static void EndUnreadWarningUpdate(long __state) => End("UnreadWarning.UpdateState", __state);
    private static void EndShowMainQuests(long __state) => End("TasksScreen.ShowMainQuests", __state);
    private static void EndShowSideQuests(long __state) => End("TasksScreen.ShowSideQuests", __state);
    private static void EndShowDailyQuests(long __state) => End("TasksScreen.ShowDailyQuests", __state);
    private static void EndTasksPanelShow(long __state) => End("TasksPanel.Show", __state);
    private static void EndCanvasUpdate(long __state)
    {
        if (__state <= 0) return;
        double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        if (ms < 0.5) return;
        End("Canvas.PerformUpdate", __state);
    }
    private static void EndDescShow(long __state) => End("Desc.Show", __state);
    private static void EndDescShowDescription(long __state) => End("Desc.ShowDescription", __state);
    private static void EndDescShowInitial(long __state) => End("Desc.ShowInitial", __state);
    private static void EndDescShowRewards(long __state) => End("Desc.ShowRewardsBlock", __state);
    private static void EndDescHasRewardsContent(long __state) => End("Desc.HasRewardsContent", __state);
    private static void EndDescHasRewards(long __state) => End("Desc.HasRewards", __state);
    private static void EndDescRewardsInfo(long __state) => End("Desc.GetRewardsInfo", __state);
    private static void EndDescGetStatusRewards(long __state) => End("Desc.GetStatusRewards", __state);
    private static void EndObjChildBuild(long __state) => End("ObjChild.Build", __state);
    private static void EndObjChildShow(long __state) => End("ObjChild.Show", __state);
    private static void EndLayoutRebuild(long __state) => End("Layout.Rebuild", __state);
    private static void EndTmpRebuild(long __state) => End("TMP.Rebuild", __state);
    private static void EndInstantiateRewardList(long __state) => End("Inst.RewardList", __state);
    private static void EndOverallShow(long __state) => End("Overall.Show", __state);
    private static void EndOverallClose(long __state) => End("Overall.Close", __state);
    private static void EndOverallStatsShow(long __state) => End("OverallStats.Show", __state);
    private static void EndOverallStatsFill(long __state) => End("OverallStats.FillStats", __state);
    private static void EndStatsSpawn(long __state) => End("StatsSpawn.SpawnStats", __state);
    private static void EndPlayerModelShow(long __state) => End("PlayerModel.Show", __state);
    private static void EndPlayerModelClose(long __state) => End("PlayerModel.Close", __state);
    private static void EndStatsClose(long __state) => End("StatsSpawn.Close", __state);
    private static void EndCloseAllWindows(long __state) => End("ItemUi.CloseAllWindows", __state);
    private static void EndSpawnableToggle(long __state) => End("ToggleSpawner.SpawnableToggle", __state);
    private static void EndTriggerAnimation(long __state) => End("AnimatedToggle.TriggerAnimation", __state);
    private static void EndToggleSet(long __state) => End("Toggle.Set", __state);
    private static void EndPlayerShortStats(long __state) => End("PlayerModel.SetShortStatsPanel", __state);
    private static void EndPlayerSetImages(long __state) => End("PlayerModel.SetImages", __state);

    private static readonly MethodInfo ProbeStartMethod =
        typeof(DiagQuestProbes).GetMethod(nameof(ProbeStart), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo GatedStartMethod =
        typeof(DiagQuestProbes).GetMethod(nameof(GatedStart), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo OpenTaskStartMethod =
        typeof(DiagQuestProbes).GetMethod(nameof(OpenTaskStart), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo NotesListStartMethod =
        typeof(DiagQuestProbes).GetMethod(nameof(NotesListStart), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo NotesListGatedStartMethod =
        typeof(DiagQuestProbes).GetMethod(nameof(NotesListGatedStart), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ChapterDescStartMethod =
        typeof(DiagQuestProbes).GetMethod(nameof(ChapterDescStart), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo ChapterDescGatedStartMethod =
        typeof(DiagQuestProbes).GetMethod(nameof(ChapterDescGatedStart), BindingFlags.Static | BindingFlags.NonPublic)!;

    private static void Add(Harmony harmony, string label, Func<MethodBase?> find, string postfixName, bool gated = false, bool openTask = false, bool notesList = false, bool notesListGated = false, bool chapterDesc = false, bool chapterDescGated = false)
    {
        try
        {
            var target = find();
            if (target == null)
            {
                ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> target_not_found");
                return;
            }
            var postfix = typeof(DiagQuestProbes).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            if (postfix == null)
            {
                ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> postfix_missing");
                return;
            }
            var prefix = openTask ? OpenTaskStartMethod
                : notesList ? NotesListStartMethod
                : notesListGated ? NotesListGatedStartMethod
                : chapterDesc ? ChapterDescStartMethod
                : chapterDescGated ? ChapterDescGatedStartMethod
                : gated ? GatedStartMethod
                : ProbeStartMethod;
            harmony.Patch(target,
                prefix: new HarmonyMethod(prefix),
                postfix: new HarmonyMethod(postfix));
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void AddMethod(Harmony harmony, string label, MethodBase target, string postfixName, bool gated = true)
    {
        try
        {
            var postfix = typeof(DiagQuestProbes).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            if (postfix == null) return;
            harmony.Patch(target,
                prefix: new HarmonyMethod(gated ? GatedStartMethod : ProbeStartMethod),
                postfix: new HarmonyMethod(postfix));
        }
        catch (Exception ex)
        {
            ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void TryQuestGenericProbe(Harmony harmony, string label, string methodName, string postfixName)
    {
        try
        {
            MethodInfo? gen = null;
            var methods = typeof(NotesTaskDescriptionShort).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name == methodName) { gen = methods[i]; break; }
            }
            if (gen == null) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> target_not_found"); return; }
            if (!gen.IsGenericMethodDefinition) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> not_generic"); return; }
            var inst = gen.MakeGenericMethod(typeof(Quest));
            var postfix = typeof(DiagQuestProbes).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            if (postfix == null) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> postfix_missing"); return; }
            harmony.Patch(inst, prefix: new HarmonyMethod(ProbeStartMethod), postfix: new HarmonyMethod(postfix));
            ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> ok");
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> {ex.GetType().Name}: {ex.Message}"); }
    }

    private static void TryInstantiateRewardListProbe(Harmony harmony)
    {
        try
        {
            MethodInfo? gen = null;
            var methods = typeof(GameObjectExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (m.Name != "InstantiatePrefab" || !m.IsGenericMethodDefinition) continue;
                var ps = m.GetParameters();
                if (ps.Length == 2 && ps[0].ParameterType == typeof(UnityEngine.Transform) && ps[1].ParameterType == typeof(UnityEngine.GameObject)) { gen = m; break; }
            }
            if (gen == null) { ContainersPoolRuntime.LogNote("qprobe", "probe install Inst.RewardList -> target_not_found"); return; }
            var inst = gen.MakeGenericMethod(typeof(QuestRewardList));
            var postfix = typeof(DiagQuestProbes).GetMethod(nameof(EndInstantiateRewardList), BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(inst, prefix: new HarmonyMethod(ProbeStartMethod), postfix: new HarmonyMethod(postfix!));
            ContainersPoolRuntime.LogNote("qprobe", "probe install Inst.RewardList -> ok");
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", "probe install Inst.RewardList -> " + ex.GetType().Name + ": " + ex.Message); }
    }

    private static void TryWatchMethodProbe(Harmony harmony, string label, Type type, string methodName, Type[] args, string postfixName)
    {
        try
        {
            var target = AccessTools.Method(type, methodName, args);
            if (target == null) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> target_not_found"); return; }
            var watchStart = typeof(DiagQuestProbes).GetMethod(nameof(WatchStart), BindingFlags.Static | BindingFlags.NonPublic);
            var postfix = typeof(DiagQuestProbes).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            if (watchStart == null || postfix == null) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> methods_missing"); return; }
            harmony.Patch(target, prefix: new HarmonyMethod(watchStart), postfix: new HarmonyMethod(postfix));
            ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> ok");
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> {ex.GetType().Name}: {ex.Message}"); }
    }

    private static void TrySignatureProbe(Harmony harmony, string label, Type type, string methodName, int paramCount, string postfixName, bool watchAction)
    {
        try
        {
            MethodInfo? target = null;
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (m.Name == methodName && m.GetParameters().Length == paramCount) { target = m; break; }
            }
            if (target == null) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> target_not_found"); return; }
            var postfix = typeof(DiagQuestProbes).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
            var start = typeof(DiagQuestProbes).GetMethod(watchAction ? nameof(WatchActionStart) : nameof(ProbeStart), BindingFlags.Static | BindingFlags.NonPublic);
            if (postfix == null || start == null) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> methods_missing"); return; }
            harmony.Patch(target, prefix: new HarmonyMethod(start), postfix: new HarmonyMethod(postfix));
            ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> ok");
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", $"probe install {label} -> {ex.GetType().Name}: {ex.Message}"); }
    }

    internal static void Install(Harmony harmony)
    {
        Add(harmony, "NotesTask.OpenTask", () => AccessTools.Method(typeof(NotesTask), "OpenTask"), nameof(EndOpenTask), false, true);
        Add(harmony, "TMP.set_text", () => AccessTools.Method(typeof(TMPro.TMP_Text), "set_text"), nameof(EndGatedTmpSetText), true);
        Add(harmony, "QuestObjectivesView.StartCreateViewListOperation", () => AccessTools.Method(typeof(EFT.UI.QuestObjectivesView), "StartCreateViewListOperation"), nameof(EndGatedObjStartOp), true);
        Add(harmony, "QuestObjectivesView.UpdateTimer", () => AccessTools.Method(typeof(EFT.UI.QuestObjectivesView), "UpdateTimer"), nameof(EndGatedObjUpdateTimer), true);
        Add(harmony, "QuestObjectiveView.CreateViewList", () => AccessTools.Method(typeof(EFT.UI.QuestObjectiveView), "CreateViewList"), nameof(EndGatedInnerObjCreate), true);
        Add(harmony, "ItemWideView.Show", () => AccessTools.Method(typeof(EFT.UI.ItemWideView), "Show", new[] { typeof(QuestReward), typeof(bool) }), nameof(EndGatedItemWideShow), true);
        Add(harmony, "ItemWideView.SetDescription", () => AccessTools.Method(typeof(EFT.UI.ItemWideView), "SetDescription", new[] { typeof(QuestReward), typeof(bool) }), nameof(EndGatedItemDesc), true);
        Add(harmony, "ItemWideView.SetupTradingOfferTooltip", () => AccessTools.Method(typeof(EFT.UI.ItemWideView), "SetupTradingOfferTooltip", new[] { typeof(QuestReward) }), nameof(EndGatedItemTooltip), true);
        Add(harmony, "ItemIconView.Show", () => AccessTools.Method(typeof(EFT.UI.ItemIconView), "Show", new[] { typeof(EFT.InventoryLogic.Item), typeof(Il2CppSystem.Action<bool, UnityEngine.EventSystems.PointerEventData>), typeof(UnityEngine.Sprite) }), nameof(EndGatedItemIconShow), true);
        Add(harmony, "ItemViewFactory.LoadItemIcon", () => AccessTools.Method(typeof(EFT.UI.DragAndDrop.ItemViewFactory), "LoadItemIcon"), nameof(EndGatedLoadIcon), true);
        Add(harmony, "TradingOfferTooltipArea.Show", () => AccessTools.Method(typeof(EFT.UI.TradingOfferTooltipArea), "Show"), nameof(EndGatedTooltipShow), true);
        Add(harmony, "QuestRewardList.SetupHeader", () => AccessTools.Method(typeof(EFT.UI.QuestRewardList), "SetupHeader"), nameof(EndGatedSetupHeader), true);
        Add(harmony, "StatView.Show", () => AccessTools.Method(typeof(EFT.UI.StatView), "Show", new[] { typeof(QuestReward) }), nameof(EndGatedStatShow), true);
        Add(harmony, "TraderRewardView.Show", () => AccessTools.Method(typeof(EFT.UI.TraderRewardView), "Show", new[] { typeof(QuestReward) }), nameof(EndGatedTraderShow), true);
        Add(harmony, "StashRowsRewardView.Show", () => AccessTools.Method(typeof(EFT.UI.StashRowsRewardView), "Show", new[] { typeof(QuestReward) }), nameof(EndGatedStashShow), true);
        Add(harmony, "CommonHorizontalRewardView.Show", () => AccessTools.Method(typeof(EFT.UI.CommonHorizontalRewardView), "Show", new[] { typeof(QuestReward) }), nameof(EndGatedCommonShow), true);
        Add(harmony, "CustomizationOfferRewardView.Show", () => AccessTools.Method(typeof(EFT.UI.CustomizationOfferRewardView), "Show", new[] { typeof(QuestReward) }), nameof(EndGatedCustomShow), true);
        Add(harmony, "RichTextMarkWrapper.SetMask", () => AccessTools.Method(typeof(EFT.UI.RichTextMarkWrapper), "SetMask"), nameof(EndGatedRichSetMask), true);
        Add(harmony, "NotesTask.SetMarkMask", () => AccessTools.Method(typeof(EFT.UI.NotesTask), "SetMarkMask", new[] { typeof(Il2CppSystem.Collections.Generic.HashSet<string>) }), nameof(EndGatedTaskMarkMask), true);
        Add(harmony, "CondObj.SubscribeConditions", () => AccessTools.Method(typeof(EFT.UI.ConditionalObjectivesView<EFT.UI.QuestObjectiveView>), "SubscribeConditions"), nameof(EndGatedSubConditions), true);
        Add(harmony, "CondObj.UpdateConditions", () => AccessTools.Method(typeof(EFT.UI.ConditionalObjectivesView<EFT.UI.QuestObjectiveView>), "UpdateConditions"), nameof(EndGatedUpdConditions), true);
        Add(harmony, "QuestObjectivesView.GetChildConditions", () => AccessTools.Method(typeof(EFT.UI.QuestObjectivesView), "GetChildConditions"), nameof(EndGatedObjChildConditions), true);
        try
        {
            var nested = typeof(EFT.UI.QuestObjectivesView).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < nested.Length; i++)
            {
                var methods = nested[i].GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                for (int j = 0; j < methods.Length; j++)
                {
                    string name = methods[j].Name;
                    if (name.EndsWith("b__0", StringComparison.Ordinal))
                        AddMethod(harmony, "QuestObjectivesView.b__0", methods[j], nameof(EndGatedObjDisplay0));
                    else if (name.EndsWith("b__1", StringComparison.Ordinal))
                        AddMethod(harmony, "QuestObjectivesView.b__1", methods[j], nameof(EndGatedObjDisplay1));
                }
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", "probe install ObjDisplay -> " + ex.GetType().Name); }
        try
        {
            var qovMethods = typeof(EFT.UI.QuestObjectiveView).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            for (int i = 0; i < qovMethods.Length; i++)
            {
                string nm = qovMethods[i].Name;
                if (nm.EndsWith("b__8_0", StringComparison.Ordinal))
                    AddMethod(harmony, "QuestObjectiveView.ChildBuild", qovMethods[i], nameof(EndObjChildBuild), false);
                else if (nm.EndsWith("b__8_1", StringComparison.Ordinal))
                    AddMethod(harmony, "QuestObjectiveView.ChildShow", qovMethods[i], nameof(EndObjChildShow), false);
            }
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", "probe install ObjChild -> " + ex.GetType().Name); }
        Add(harmony, "Desc.GetStatusRewards", () => AccessTools.Method(typeof(NotesTaskDescriptionShort), "GetStatusRewards"), nameof(EndDescGetStatusRewards), false);
        TryQuestGenericProbe(harmony, "Desc.ShowDescription", "ShowDescription", nameof(EndDescShowDescription));
        TryQuestGenericProbe(harmony, "Desc.ShowInitialBlock", "ShowInitialBlock", nameof(EndDescShowInitial));
        TryQuestGenericProbe(harmony, "Desc.ShowRewardsBlock", "ShowRewardsBlock", nameof(EndDescShowRewards));
        TryWatchMethodProbe(harmony, "LayoutRebuilder.Rebuild", typeof(UnityEngine.UI.LayoutRebuilder), "Rebuild", new[] { typeof(UnityEngine.UI.CanvasUpdate) }, nameof(EndLayoutRebuild));
        TryWatchMethodProbe(harmony, "TMP.Rebuild", typeof(TMPro.TextMeshProUGUI), "Rebuild", new[] { typeof(UnityEngine.UI.CanvasUpdate) }, nameof(EndTmpRebuild));
        // Overall tab (inventory OverallScreen) probes.
        TrySignatureProbe(harmony, "Overall.Show", typeof(OverallScreen), "Show", 7, nameof(EndOverallShow), true);
        TrySignatureProbe(harmony, "Overall.Close", typeof(OverallScreen), "Close", 0, nameof(EndOverallClose), true);
        TrySignatureProbe(harmony, "OverallStats.Show", typeof(OverallStatsPanel), "Show", 6, nameof(EndOverallStatsShow), false);
        TrySignatureProbe(harmony, "OverallStats.FillStats", typeof(OverallStatsPanel), "FillStats", 1, nameof(EndOverallStatsFill), false);
        TrySignatureProbe(harmony, "StatsSpawn.SpawnStats", typeof(StatisticsSpawn), "SpawnStats", 3, nameof(EndStatsSpawn), false);
        TrySignatureProbe(harmony, "PlayerModel.Show", typeof(InventoryPlayerModelWithStatsWindow), "Show", 5, nameof(EndPlayerModelShow), false);
        TrySignatureProbe(harmony, "PlayerModel.Close", typeof(InventoryPlayerModelWithStatsWindow), "Close", 0, nameof(EndPlayerModelClose), false);
        TrySignatureProbe(harmony, "ItemUi.CloseAllWindows", typeof(ItemUiContext), "CloseAllWindows", 0, nameof(EndCloseAllWindows), false);
        TrySignatureProbe(harmony, "ToggleSpawner.SpawnableToggle", typeof(UIAnimatedToggleSpawner), "get_SpawnableToggle", 0, nameof(EndSpawnableToggle), false);
        TrySignatureProbe(harmony, "AnimatedToggle.TriggerAnimation", typeof(AnimatedToggle), "TriggerAnimation", 1, nameof(EndTriggerAnimation), false);
        TrySignatureProbe(harmony, "Toggle.Set", typeof(UnityEngine.UI.Toggle), "Set", 2, nameof(EndToggleSet), false);
        TrySignatureProbe(harmony, "PlayerModel.SetShortStatsPanel", typeof(InventoryPlayerModelWithStatsWindow), "SetShortStatsPanel", 1, nameof(EndPlayerShortStats), false);
        TrySignatureProbe(harmony, "PlayerModel.SetImages", typeof(InventoryPlayerModelWithStatsWindow), "SetImages", 4, nameof(EndPlayerSetImages), false);
        try
        {
            var uiClose = AccessTools.Method(typeof(UIElement), "Close");
            var statsCloseStart = typeof(DiagQuestProbes).GetMethod(nameof(StatsCloseStart), BindingFlags.Static | BindingFlags.NonPublic);
            var statsCloseEnd = typeof(DiagQuestProbes).GetMethod(nameof(EndStatsClose), BindingFlags.Static | BindingFlags.NonPublic);
            if (uiClose != null && statsCloseStart != null && statsCloseEnd != null)
            {
                harmony.Patch(uiClose, prefix: new HarmonyMethod(statsCloseStart), postfix: new HarmonyMethod(statsCloseEnd));
                ContainersPoolRuntime.LogNote("qprobe", "probe install StatsSpawn.Close -> ok");
            }
            else ContainersPoolRuntime.LogNote("qprobe", "probe install StatsSpawn.Close -> target_not_found");
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", "probe install StatsSpawn.Close -> " + ex.GetType().Name + ": " + ex.Message); }
        try
        {
            var canvasUpdate = AccessTools.Method(typeof(UnityEngine.UI.CanvasUpdateRegistry), "PerformUpdate");
            if (canvasUpdate != null)
            {
                var canvasStart = typeof(DiagQuestProbes).GetMethod(nameof(CanvasStart), BindingFlags.Static | BindingFlags.NonPublic);
                var canvasEnd = typeof(DiagQuestProbes).GetMethod(nameof(EndCanvasUpdate), BindingFlags.Static | BindingFlags.NonPublic);
                if (canvasStart != null && canvasEnd != null)
                    harmony.Patch(canvasUpdate, prefix: new HarmonyMethod(canvasStart), postfix: new HarmonyMethod(canvasEnd));
                else
                    ContainersPoolRuntime.LogNote("qprobe", "probe install Canvas.PerformUpdate -> methods_missing");
            }
            else ContainersPoolRuntime.LogNote("qprobe", "probe install Canvas.PerformUpdate -> target_not_found");
        }
        catch (Exception ex) { ContainersPoolRuntime.LogNote("qprobe", "probe install Canvas.PerformUpdate -> " + ex.GetType().Name + ": " + ex.Message); }
        Add(harmony, "QuestObjectivesView.CreateViewList", () => AccessTools.Method(typeof(EFT.UI.QuestObjectivesView), "CreateViewList"), nameof(EndGatedObjCreateList), true);
        Add(harmony, "QuestRewardList.AddRewardView", () => AccessTools.Method(typeof(EFT.UI.QuestRewardList), "AddRewardView"), nameof(EndGatedAddRewardView), true);
        Add(harmony, "NotesTask.Show", () => AccessTools.Method(typeof(NotesTask), "Show"), nameof(EndNotesTaskShow));
        Add(harmony, "Desc.ShowRewardList", () => AccessTools.Method(typeof(NotesTaskDescriptionShort), "ShowRewardList"), nameof(EndDescRewardList));
        Add(harmony, "Desc.ClearRewardContainer", () => AccessTools.Method(typeof(NotesTaskDescriptionShort), "ClearRewardContainer"), nameof(EndDescClearRewards));
        Add(harmony, "Desc.Close", () => AccessTools.Method(typeof(NotesTaskDescriptionShort), "Close"), nameof(EndDescClose));
        Add(harmony, "QuestRewardList.Init", () => AccessTools.Method(typeof(EFT.UI.QuestRewardList), "Init"), nameof(EndRewardListInit));
        Add(harmony, "QuestRewardView.Show", () => AccessTools.Method(typeof(EFT.UI.QuestRewardView), "Show"), nameof(EndRewardViewShow));
        Add(harmony, "QuestObjectiveView.Show", () => AccessTools.Method(typeof(EFT.UI.QuestObjectiveView), "Show"), nameof(EndObjectiveViewShow));
        Add(harmony, "TasksPanel.TaskSelectedHandler", () => AccessTools.Method(typeof(TasksPanel), "TaskSelectedHandler"), nameof(EndTaskSelected));
        Add(harmony, "TasksPanel.Show", () => AccessTools.Method(typeof(TasksPanel), "Show", new[] { typeof(Il2CppSystem.Func<EFT.Quests.Quest, bool>) }), nameof(EndTasksPanelShow));
        Add(harmony, "MainQuestTabView.Show", () => AccessTools.Method(typeof(MainQuestTabView), "Show"), nameof(EndMqtShow));
        Add(harmony, "MainQuestTabView.SelectFirstChapter", () => AccessTools.Method(typeof(MainQuestTabView), "SelectFirstChapter"), nameof(EndMqtSelectFirst));
        Add(harmony, "MainQuestTabView.SelectChapter", () => AccessTools.Method(typeof(MainQuestTabView), "SelectChapter"), nameof(EndMqtSelectChapter));
        Add(harmony, "MainQuestTabView.ShowHistory", () => AccessTools.Method(typeof(MainQuestTabView), "ShowHistory"), nameof(EndMqtShowHistory));
        Add(harmony, "MainQuestChapterListView.Show", () => AccessTools.Method(typeof(MainQuestChapterListView), "Show"), nameof(EndChapterListShow));
        Add(harmony, "MainQuestChapterIconView.Show", () => AccessTools.Method(typeof(MainQuestChapterIconView), "Show"), nameof(EndChapterIconShow));
        Add(harmony, "MainQuestChapterDescriptionView.Show", () => AccessTools.Method(typeof(MainQuestChapterDescriptionView), "Show"), nameof(EndChapterDescShow), false, false, false, false, true);
        Add(harmony, "Utils.LoadAndAssignSprite", () => AccessTools.Method(typeof(Utils), "LoadAndAssignSprite"), nameof(EndChapterLoadAssign), false, false, false, false, false, true);
        Add(harmony, "Utils.LoadIconSprite", () => AccessTools.Method(typeof(Utils), "LoadIconSprite"), nameof(EndChapterLoadIcon), false, false, false, false, false, true);
        Add(harmony, "Image.set_sprite", () => AccessTools.Method(typeof(UnityEngine.UI.Image), "set_sprite"), nameof(EndChapterImageSprite), false, false, false, false, false, true);
        Add(harmony, "MainQuestChapterDescriptionView.UpdateStatus", () => AccessTools.Method(typeof(MainQuestChapterDescriptionView), "UpdateStatus"), nameof(EndChapterUpdateStatus), false, false, false, false, false, true);
        Add(harmony, "MainQuestChapterTasksView.Show", () => AccessTools.Method(typeof(MainQuestChapterTasksView), "Show"), nameof(EndChapterTasksShow));
        Add(harmony, "MainQuestChapterTasksView.UpdateConditions", () => AccessTools.Method(typeof(MainQuestChapterTasksView), "UpdateConditions"), nameof(EndChapterTasksUpdate));
        Add(harmony, "MainQuestTaskListView.Show", () => AccessTools.Method(typeof(MainQuestTaskListView), "Show"), nameof(EndTaskListShow));
        Add(harmony, "MainQuestTaskView.Show", () => AccessTools.Method(typeof(MainQuestTaskView), "Show"), nameof(EndTaskViewShow));
        Add(harmony, "MainQuestLinkedItemsListView.Show", () => AccessTools.Method(typeof(MainQuestLinkedItemsListView), "Show", new[] { typeof(IChaptersViewController) }), nameof(EndLinkedItemsShow));
        Add(harmony, "MainQuestLinkedItemView.Show", () => AccessTools.Method(typeof(MainQuestLinkedItemView), "Show"), nameof(EndLinkedItemViewShow));
        Add(harmony, "MainQuestNotesListView.Show", () => AccessTools.Method(typeof(MainQuestNotesListView), "Show", new[] { typeof(IChaptersViewController) }), nameof(EndNotesListShow), false, false, true);
        Add(harmony, "LayoutRebuilder.ForceRebuildLayoutImmediate", () => AccessTools.Method(typeof(UnityEngine.UI.LayoutRebuilder), "ForceRebuildLayoutImmediate"), nameof(EndGatedLayoutForce), false, false, false, true);
        Add(harmony, "ScrollRectNoDrag.UpdateLayout", () => AccessTools.Method(typeof(EFT.UI.ScrollRectNoDrag), "UpdateLayout"), nameof(EndGatedScrollUpdate), false, false, false, true);
        Add(harmony, "MainQuestNoteView.Show", () => AccessTools.Method(typeof(MainQuestNoteView), "Show"), nameof(EndNoteViewShow));
        Add(harmony, "MainQuestUnreadWarning.Show", () => AccessTools.Method(typeof(MainQuestUnreadWarning), "Show"), nameof(EndUnreadWarningShow));
        Add(harmony, "MainQuestUnreadWarning.UpdateStateImmediate", () => AccessTools.Method(typeof(MainQuestUnreadWarning), "UpdateStateImmediate"), nameof(EndUnreadWarningUpdate));
        Add(harmony, "TasksScreen.ShowMainQuests", () => AccessTools.Method(typeof(TasksScreen), "ShowMainQuests"), nameof(EndShowMainQuests));
        Add(harmony, "TasksScreen.ShowSideQuests", () => AccessTools.Method(typeof(TasksScreen), "ShowSideQuests"), nameof(EndShowSideQuests));
        Add(harmony, "TasksScreen.ShowDailyQuests", () => AccessTools.Method(typeof(TasksScreen), "ShowDailyQuests"), nameof(EndShowDailyQuests));
        ContainersPoolRuntime.LogNote("qprobe", "diag quest probes installed");
    }
}
#endif
