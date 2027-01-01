using EFT.UI;
using UnityEngine;

namespace TushonkaStutterBegone;

/// <summary>
/// Progressive stat-row spawning for the Overall tab: vanilla StatGroupView.Show builds every
/// StatItemView of a group synchronously via UIParent.AddViewList, which is why the async
/// StatisticsSpawn group list still spikes (several groups per frame, all rows at once). TSB replaces
/// StatGroupView.Show with an equivalent light show (header/caption/icon) and queues the group's
/// stat items; rows are instantiated and shown over following frames within the deferred budget
/// (paused while the owning Overall stats layout is parked, dropped when it is evicted/cleared).
/// Part of ContainersPoolRuntime.
/// </summary>
internal static partial class ContainersPoolRuntime
{
    private sealed class StatRowFillJob
    {
        public StatGroupView? View;
        public EFT.UI.SessionEnd.SessionResultStatistics.StatGroup? Group;
        public Transform? Container;
        public StatItemView? Template;
        public Il2CppSystem.Collections.Generic.List<ProfileStats.StatInfo>? Items;
        public int Index;
        public OverallStatsEntry? Entry;
        public int Serial;
        public bool LightDone;
    }

    private static readonly List<StatRowFillJob> StatRowFillJobs = new();
    private static int _statRowFillSerial;
    private static int _overallStatsGroupShowUntilFrame;
#if TSB_DIAG
    private static int StatRowDiagFrames;
#endif

    private static void ClearStatRowFillJobs()
    {
        StatRowFillJobs.Clear();
        _overallStatsGroupShowUntilFrame = 0;
    }

    /// <summary>StatGroupView.Show replacement: queues the whole show (header/caption/icon + stat-item rows). Returns true when handled.</summary>
    internal static bool TryShowStatGroup(StatGroupView? view, EFT.UI.SessionEnd.SessionResultStatistics.StatGroup? statGroup)
    {
        if (!_overallStatsHooksOk || _worldEnding || !FeatureAllowed(TsbFeature.KeepPanels)) return false;
        if (view == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero) return false;
        var entry = _overallStatsBuilding;
        if (entry == null || !OverallStatsOrder.Contains(entry)) return false;
        if (Time.frameCount > _overallStatsGroupShowUntilFrame) return false;
        if (statGroup == null) return false;
        try
        {
            if (view._headerGameObject == null || view._caption == null || view.UI == null) return false;
            var template = view._statItemViewTemplate;
            var container = view._itemsContainer;
            var items = statGroup.StatItems;
            if (template == null || template.Pointer == IntPtr.Zero || container == null || container.Pointer == IntPtr.Zero || items == null)
                return false;
            var job = new StatRowFillJob
            {
                View = view,
                Group = statGroup,
                Container = container,
                Template = template,
                Items = items,
                Entry = entry,
                Serial = ++_statRowFillSerial,
            };
            StatRowFillJobs.Add(job);
#if TSB_DIAG
            if (_statRowFillSerial <= 120)
                LogNote("overall", $"stat group deferred: serial={job.Serial} items={items.Count} f={Time.frameCount}");
#endif
            return true;
        }
        catch (Exception ex)
        {
            LogError("overall-statgroup-show", ex);
            return false;
        }
    }

    private static bool RunStatGroupLightShow(StatRowFillJob job)
    {
        var view = job.View;
        var statGroup = job.Group;
        if (view == null || statGroup == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero) return false;
        try
        {
            var go = view.gameObject;
            if (go == null) return false;
            go.SetActive(true);
            var header = view._headerGameObject;
            if (header == null) return false;
            header.SetActive(true);
            var caption = view._caption;
            if (caption == null) return false;
            caption.text = statGroup.Caption;
            var icon = view._icon;
            if (icon != null)
            {
                var sprite = statGroup.Icon;
                if (sprite != null) icon.sprite = sprite;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogError("overall-statgroup-light", ex);
            return false;
        }
    }

    internal static void TickStatRowFillJobs()
    {
        if (StatRowFillJobs.Count == 0) return;
        if (_worldEnding || !_overallStatsHooksOk || !FeatureAllowed(TsbFeature.KeepPanels))
        {
            StatRowFillJobs.Clear();
            return;
        }
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        double budget = _deferredItemViewBudgetMs;
        bool didWork = false;
        int rowsThisFrame = 0;
        for (int ji = 0; ji < StatRowFillJobs.Count; )
        {
            var job = StatRowFillJobs[ji];
            var view = job.View;
            var entry = job.Entry;
            if (entry != null && !OverallStatsOrder.Contains(entry))
            {
                StatRowFillJobs.RemoveAt(ji);
                continue;
            }
            if (entry != null && !entry.Active)
            {
                ji++;
                continue;
            }
            if (view == null || view.Pointer == IntPtr.Zero || view.m_CachedPtr == IntPtr.Zero
                || job.Container == null || job.Container.Pointer == IntPtr.Zero || job.Container.m_CachedPtr == IntPtr.Zero
                || job.Template == null || job.Template.Pointer == IntPtr.Zero || job.Template.m_CachedPtr == IntPtr.Zero
                || job.Items == null)
            {
                StatRowFillJobs.RemoveAt(ji);
                continue;
            }
            if (!job.LightDone)
            {
                if (didWork)
                {
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= budget) break;
                }
                bool ok = RunStatGroupLightShow(job);
                job.LightDone = true;
                didWork = true;
                if (!ok)
                {
                    StatRowFillJobs.RemoveAt(ji);
                    continue;
                }
            }
            int total = 0;
            try { total = job.Items.Count; } catch { total = 0; }
            bool budgetHit = false;
            while (job.Index < total)
            {
                if (didWork)
                {
                    double elapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (elapsed >= budget) { budgetHit = true; break; }
                }
                ProfileStats.StatInfo? info = null;
                try { info = job.Items[job.Index]; } catch { }
                job.Index++;
                didWork = true;
                rowsThisFrame++;
                try
                {
                    var row = UnityEngine.Object.Instantiate<StatItemView>(job.Template!, job.Container!, false);
                    if (row != null) row.Show(info!);
                }
                catch (Exception ex) { LogError("overall-statrow", ex); }
            }
            if (job.Index >= total)
            {
                StatRowFillJobs.RemoveAt(ji);
                continue;
            }
            if (budgetHit) break;
            ji++;
        }
#if TSB_DIAG
        if (rowsThisFrame > 0)
        {
            StatRowDiagFrames++;
            if (StatRowDiagFrames <= 120)
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                LogNote("overall", $"stat rows +{rowsThisFrame} {ms:F1} ms queued={StatRowFillJobs.Count} f={Time.frameCount}");
            }
        }
#endif
    }
}
