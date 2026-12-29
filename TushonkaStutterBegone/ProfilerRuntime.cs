using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using BepInEx.Logging;
using Il2CppInterop.Runtime;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.LowLevel;

namespace TushonkaStutterBegone;

internal static class ProfilerRuntime
{
    private const int TailFrameCount = 60;
    private const int RecentFrameCapacity = 30;
    private const int MaxWindowFrames = 600;
    private const int TopStageCount = 10;
    private const double StutterThresholdMs = 30.0;
    private const double StutterAbsoluteThresholdMs = 50.0;
    private const double StutterRatio = 2.5;
    private const int StutterCooldownFrames = 60;
    private static readonly double TickToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly double[] RecentFrames = new double[RecentFrameCapacity];
    private static readonly HashSet<string> LoggedErrors = new();

    private static ManualLogSource? _log;
    private static EventLogWriter? _writer;
    private static ActiveWindow? _active;
    private static ProfilerRecorder _mainThread;
    private static ProfilerRecorder _renderThread;
    private static ProfilerRecorder _gcAlloc;
    private static ProfilerRecorder _drawCalls;
    private static bool _initialized;
    private static bool _shuttingDown;
    private static int _callDepth;
    private static int _worldSession;
    private static int _openIndexInSession;
    private static int _nextEventId;
    private static int _nextStutterId;
    private static int _freeStutterCooldown;
    private static double _previousWallMs;
    private static int _recentCount;
    private static int _recentNext;
    private static long _lastTickTicks;
    private static bool _haveLastTick;
    private static int _tickCount;

    private static string[] _stageNames = Array.Empty<string>();
    private static long[] _stageTicks = Array.Empty<long>();
    private static int _stageCurrent = -1;
    private static long _stageStartTicks;
    private static bool _playerLoopInstalled;
    private static int _emptyStageTicks;
    private static string? _playerLoopError;
    private static long _stageEvents;
    private static long _stageEventsAtLastTick;
    private static Il2CppSystem.Type? _markerType;
    private static Il2CppSystem.Type MarkerType => _markerType ??= Il2CppType.Of<ProfilerRunner>();

    internal static string SessionFile { get; private set; } = "";

    internal static void Initialize(ManualLogSource log, IReadOnlyDictionary<string, string> hooks)
    {
        _log = log;
        try
        {
            string? pluginDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
            string gameRoot = Path.GetFullPath(Path.Combine(pluginDir ?? AppContext.BaseDirectory, "..", "..", ".."));
            var outputDir = Path.Combine(gameRoot, "Tushonka-Stutter-Begone");
            Directory.CreateDirectory(outputDir);
            SessionFile = Path.Combine(outputDir, $"events-{DateTime.Now:yyyyMMdd-HHmmss-fff}.jsonl");
        }
        catch (Exception ex)
        {
            SessionFile = "";
            LogErrorOnce("init-path", $"cannot create output folder: {ex.Message}");
        }

        var session = new SessionRecord
        {
            pluginVersion = Plugin.PluginVersion,
            localTime = DateTime.Now.ToString("O"),
            processId = Environment.ProcessId,
            qpcFrequency = Stopwatch.Frequency,
            tailFrames = TailFrameCount,
            logFile = SessionFile,
            hooks = new Dictionary<string, string>(hooks),
        };

        if (SessionFile.Length > 0)
        {
            try
            {
                _writer = new EventLogWriter(SessionFile, JsonOptions, log);
                _writer.Enqueue(session);
            }
            catch (Exception ex)
            {
                _writer = null;
                LogErrorOnce("init-writer", $"cannot start event writer: {ex.Message}");
            }
        }

        _initialized = true;
    }

    internal static void InstallPlayerLoopTiming()
    {
        if (!_initialized || _shuttingDown) return;

        try
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var phases = loop.subSystemList;
            var names = new List<string>();

            if (phases != null)
            {
                for (int p = 0; p < phases.Length; p++)
                {
                    var phase = phases[p];
                    var steps = phase.subSystemList;
                    if (steps == null)
                    {
                        phases[p] = phase;
                        continue;
                    }

                    var timed = new List<PlayerLoopSystem>(steps.Length * 2 + 1);
                    string phaseName = phase.type?.Name ?? "?";
                    for (int s = 0; s < steps.Length; s++)
                    {
                        var step = steps[s];
                        if (step.type == MarkerType) continue;
                        int index = names.Count;
                        names.Add($"{phaseName}.{step.type?.Name ?? "?"}");
                        timed.Add(MakeMarker(index));
                        timed.Add(step);
                    }
                    timed.Add(MakeMarker(-1));
                    phase.subSystemList = timed.ToArray();
                    phases[p] = phase;
                }
                loop.subSystemList = phases;
            }

            PlayerLoop.SetPlayerLoop(loop);
            _stageNames = names.ToArray();
            _stageTicks = new long[_stageNames.Length];
            _stageCurrent = -1;
            _stageStartTicks = Stopwatch.GetTimestamp();
            _stageEventsAtLastTick = _stageEvents;
            _playerLoopInstalled = true;
            _emptyStageTicks = 0;
            _playerLoopError = null;
        }
        catch (Exception ex)
        {
            _playerLoopError = $"{ex.GetType().Name}: {ex.Message}";
            _playerLoopInstalled = false;
            LogErrorOnce("player-loop", $"player-loop stage timing unavailable: {_playerLoopError}");
        }
    }

    internal static void OnFrameTick()
    {
        if (!_initialized || _shuttingDown) return;

        try
        {
            long now = Stopwatch.GetTimestamp();
            double wallMs = _haveLastTick ? (now - _lastTickTicks) * TickToMs : 0.0;
            _lastTickTicks = now;
            _haveLastTick = true;
            _tickCount++;

            var window = _active;
            bool canDetect = false;
            if (_freeStutterCooldown > 0) _freeStutterCooldown--;
            else canDetect = true;

            double baselineBefore = canDetect && window == null && wallMs >= StutterThresholdMs ? ComputeBaselineMs() : -1.0;
            bool freeCandidate = canDetect
                                 && window == null
                                 && baselineBefore > 0.0
                                 && wallMs >= StutterThresholdMs
                                 && (wallMs >= StutterAbsoluteThresholdMs || wallMs >= baselineBefore * StutterRatio);

            if (wallMs > 0.0)
            {
                RecentFrames[_recentNext] = wallMs;
                _recentNext = (_recentNext + 1) % RecentFrameCapacity;
                if (_recentCount < RecentFrameCapacity) _recentCount++;
            }

            bool needStages = window != null || freeCandidate;
            double stagesTotalMs = -1.0;
            List<StageTiming>? topStages = null;

            if (_playerLoopInstalled && _stageTicks.Length > 0)
            {
                bool markersAlive = _stageEvents != _stageEventsAtLastTick;
                _stageEventsAtLastTick = _stageEvents;

                if (markersAlive)
                {
                    if (_stageCurrent >= 0 && _stageCurrent < _stageTicks.Length)
                    {
                        _stageTicks[_stageCurrent] += now - _stageStartTicks;
                        _stageStartTicks = now;
                    }

                    long totalTicks = 0;
                    if (needStages)
                    {
                        var activeStages = new List<(int Index, long Ticks)>();
                        for (int i = 0; i < _stageTicks.Length; i++)
                        {
                            long ticks = _stageTicks[i];
                            if (ticks <= 0) continue;
                            totalTicks += ticks;
                            activeStages.Add((i, ticks));
                        }

                        stagesTotalMs = RoundMs(totalTicks * TickToMs);
                        if (activeStages.Count > 0)
                        {
                            activeStages.Sort((a, b) => b.Ticks.CompareTo(a.Ticks));
                            int take = Math.Min(TopStageCount, activeStages.Count);
                            topStages = new List<StageTiming>(take);
                            for (int i = 0; i < take; i++)
                            {
                                topStages.Add(new StageTiming
                                {
                                    name = _stageNames[activeStages[i].Index],
                                    ms = RoundMs(activeStages[i].Ticks * TickToMs),
                                });
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < _stageTicks.Length; i++)
                        {
                            if (_stageTicks[i] > 0) totalTicks += _stageTicks[i];
                        }
                    }

                    Array.Clear(_stageTicks, 0, _stageTicks.Length);
                    if (totalTicks > 0) _emptyStageTicks = 0;
                    else _emptyStageTicks++;
                }
                else
                {
                    Array.Clear(_stageTicks, 0, _stageTicks.Length);
                    _emptyStageTicks++;
                }

                if (_emptyStageTicks >= 120)
                {
                    _emptyStageTicks = 0;
                    LogInfoOnce("player-loop-reinstall", "player-loop markers were replaced; reinstalling stage timing");
                    InstallPlayerLoopTiming();
                }
            }

            if (_tickCount <= 32 && (_tickCount & (_tickCount - 1)) == 0)
            {
                TryInitRecorders(Time.frameCount);
            }

            if (window == null)
            {
                if (freeCandidate)
                {
                    _freeStutterCooldown = StutterCooldownFrames;
                    long freeMainNs = _mainThread.Valid ? _mainThread.LastValue : -1L;
                    _writer?.Enqueue(new FreeStutterRecord
                    {
                        id = $"stut-{_nextStutterId++:D5}",
                        worldSession = _worldSession,
                        frame = Time.frameCount,
                        localTime = DateTime.Now.ToString("O"),
                        wallMs = RoundMs(wallMs),
                        dtMs = RoundMs(Time.unscaledDeltaTime * 1000.0),
                        previousWallMs = RoundMs(_previousWallMs),
                        baselineFrameMs = baselineBefore,
                        ratioToBaseline = Math.Round(wallMs / baselineBefore, 2),
                        gc = SafeGcCount(),
                        heapMB = SafeHeapUsedMB(),
                        mainMs = freeMainNs >= 0 ? RoundMs(freeMainNs / 1e6) : -1.0,
                        stagesTotalMs = stagesTotalMs,
                        stages = topStages,
                    });
                }
                _previousWallMs = wallMs;
                return;
            }

            int frame = Time.frameCount;
            double dtMs = Time.unscaledDeltaTime * 1000.0;
            int gc = SafeGcCount();
            long mainNs = _mainThread.Valid ? _mainThread.LastValue : -1L;
            long renderNs = _renderThread.Valid ? _renderThread.LastValue : -1L;
            long gcAlloc = _gcAlloc.Valid ? _gcAlloc.LastValue : -1L;
            long draws = _drawCalls.Valid ? _drawCalls.LastValue : -1L;

            if (window.Record.frames.Count < MaxWindowFrames)
            {
                window.Record.frames.Add(new FrameSample
                {
                    frame = frame,
                    tMs = RoundMs((now - window.StartTicks) * TickToMs),
                    dtMs = RoundMs(dtMs),
                    wallMs = RoundMs(wallMs),
                    gc = gc,
                    heapMB = SafeHeapUsedMB(),
                    gcAlloc = gcAlloc,
                    mainMs = mainNs >= 0 ? RoundMs(mainNs / 1e6) : -1.0,
                    renderMs = renderNs >= 0 ? RoundMs(renderNs / 1e6) : -1.0,
                    draws = draws,
                    stagesTotalMs = stagesTotalMs,
                    stages = topStages,
                });
            }

            _previousWallMs = wallMs;

            if (window.TopLevelEnded)
            {
                window.TailRemaining--;
                if (window.TailRemaining <= 0) FinalizeActive(tailComplete: true);
            }
        }
        catch (Exception ex)
        {
            LogErrorOnce("frame-tick", $"frame sampling failed: {ex.Message}");
        }
    }

    internal static CallScope? EnterCall(string hookName, string eventKind, Action<EventContext>? enrich)
    {
        if (!_initialized || _shuttingDown) return null;

        try
        {
            long now = Stopwatch.GetTimestamp();
            int frame = Time.frameCount;

            ActiveWindow window;
            CallTiming timing;
            CallScope scope;

            if (_callDepth > 0 && _active != null)
            {
                window = _active;
                timing = new CallTiming { name = hookName, topLevel = false, frameStart = frame };
                window.Record.calls.Add(timing);
                _callDepth++;
                scope = new CallScope
                {
                    HookName = hookName,
                    StartTicks = now,
                    IsTopLevel = false,
                    Timing = timing,
                    Window = window,
                };
            }
            else
            {
                if (_active != null) FinalizeActive(tailComplete: false);

                var record = new OpenEvent
                {
                    eventId = $"evt-{_nextEventId++:D5}",
                    worldSession = _worldSession,
                    openIndexInSession = _openIndexInSession + 1,
                    firstOpenInSession = _openIndexInSession == 0,
                    eventKind = eventKind,
                    trigger = hookName,
                    startLocal = DateTime.Now.ToString("O"),
                    frameStart = frame,
                    baselineFrameMs = ComputeBaselineMs(),
                    gcStart = SafeGcCount(),
                    heapStartMB = SafeHeapUsedMB(),
                };
                _openIndexInSession++;

                window = new ActiveWindow { Record = record, StartTicks = now };
                _active = window;
                timing = new CallTiming { name = hookName, topLevel = true, frameStart = frame };
                record.calls.Add(timing);
                _callDepth = 1;
                scope = new CallScope
                {
                    HookName = hookName,
                    StartTicks = now,
                    IsTopLevel = true,
                    Timing = timing,
                    Window = window,
                };
            }

            var context = new EventContext();
            try { enrich?.Invoke(context); }
            catch (Exception ex) { LogErrorOnce($"enrich/{hookName}", $"context read failed: {ex.Message}"); }
            ApplyContext(window.Record, context);
            return scope;
        }
        catch (Exception ex)
        {
            LogErrorOnce($"enter/{hookName}", $"enter failed: {ex.Message}");
            return null;
        }
    }

    internal static void ExitCall(CallScope? scope, Exception? exception)
    {
        if (scope == null || scope.Closed) return;
        scope.Closed = true;

        try
        {
            long now = Stopwatch.GetTimestamp();
            int frame = Time.frameCount;
            scope.Timing.ms = RoundMs((now - scope.StartTicks) * TickToMs);
            scope.Timing.frameEnd = frame;

            if (exception != null)
            {
                string message = FormatError(exception);
                scope.Timing.error = message;
                if (scope.Window != null) scope.Window.Record.error ??= message;
            }

            if (scope.IsTopLevel)
            {
                var window = scope.Window;
                if (window == null) return;
                _callDepth = 0;
                if (!ReferenceEquals(_active, window)) return;

                window.Record.frameCallEnd = frame;
                window.Record.callMs = scope.Timing.ms;
                window.TopLevelEnded = true;
                window.TailRemaining = TailFrameCount;
            }
            else if (_callDepth > 0)
            {
                _callDepth--;
            }
        }
        catch (Exception ex)
        {
            LogErrorOnce($"exit/{scope.HookName}", $"exit failed: {ex.Message}");
        }
    }

    internal static void OnWorldStarted()
    {
        if (!_initialized || _shuttingDown) return;

        try
        {
            if (_active != null) FinalizeActive(tailComplete: false);
            _callDepth = 0;
            _worldSession++;
            _openIndexInSession = 0;
            Array.Clear(RecentFrames, 0, RecentFrames.Length);
            _recentCount = 0;
            _recentNext = 0;
            _haveLastTick = false;
            _previousWallMs = 0.0;
            _freeStutterCooldown = 0;
            _writer?.Enqueue(new WorldRecord
            {
                worldSession = _worldSession,
                frame = Time.frameCount,
                localTime = DateTime.Now.ToString("O"),
            });
        }
        catch (Exception ex)
        {
            LogErrorOnce("world-start", $"world start handling failed: {ex.Message}");
        }
    }

    internal static void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;

        try
        {
            if (_active != null) FinalizeActive(tailComplete: false);
            _writer?.Complete();
            _writer?.Join(1500);
        }
        finally
        {
            _writer = null;
            DisposeRecorder(ref _mainThread);
            DisposeRecorder(ref _renderThread);
            DisposeRecorder(ref _gcAlloc);
            DisposeRecorder(ref _drawCalls);
            _initialized = false;
        }
    }

    private static PlayerLoopSystem MakeMarker(int stageIndex)
    {
        return new PlayerLoopSystem
        {
            type = MarkerType,
            updateDelegate = (Action)(() => EnterStage(stageIndex)),
        };
    }

    private static void EnterStage(int stageIndex)
    {
        long now = Stopwatch.GetTimestamp();
        if (_stageCurrent >= 0 && _stageCurrent < _stageTicks.Length)
        {
            _stageTicks[_stageCurrent] += now - _stageStartTicks;
        }
        _stageCurrent = stageIndex >= 0 && stageIndex < _stageTicks.Length ? stageIndex : -1;
        _stageStartTicks = now;
        _stageEvents++;
    }

    private static void TryInitRecorders(int frame)
    {
        if (!_mainThread.Valid) _mainThread = TryCreateRecorder(ProfilerCategory.Internal, "Main Thread");
        if (!_renderThread.Valid) _renderThread = TryCreateRecorder(ProfilerCategory.Internal, "Render Thread");
        if (!_gcAlloc.Valid) _gcAlloc = TryCreateRecorder(ProfilerCategory.Memory, "GC Allocated In Frame");
        if (!_drawCalls.Valid) _drawCalls = TryCreateRecorder(ProfilerCategory.Render, "Draw Calls Count");

        var status = new ProfileStatusRecord
        {
            frame = frame,
            tick = _tickCount,
            playerLoopTiming = _playerLoopInstalled,
            playerLoopError = _playerLoopError,
        };
        status.recorders["mainThread"] = _mainThread.Valid;
        status.recorders["renderThread"] = _renderThread.Valid;
        status.recorders["gcAlloc"] = _gcAlloc.Valid;
        status.recorders["drawCalls"] = _drawCalls.Valid;
        if (_playerLoopInstalled) status.stageNames = new List<string>(_stageNames);
        _writer?.Enqueue(status);
    }

    private static unsafe ProfilerRecorder TryCreateRecorder(ProfilerCategory category, string statName)
    {
        try
        {
            fixed (char* chars = statName)
            {
                return new ProfilerRecorder(category, chars, statName.Length, 15, ProfilerRecorderOptions.Default | ProfilerRecorderOptions.StartImmediately);
            }
        }
        catch
        {
            return default;
        }
    }

    private static void FinalizeActive(bool tailComplete)
    {
        var window = _active;
        if (window == null) return;
        _active = null;

        var record = window.Record;
        record.framesCaptured = record.frames.Count;
        record.tailComplete = tailComplete;

        double worstFrameMs = -1.0;
        double toWorstFrameMs = -1.0;
        foreach (var sample in record.frames)
        {
            if (sample.wallMs >= worstFrameMs)
            {
                worstFrameMs = sample.wallMs;
                toWorstFrameMs = sample.tMs;
            }
        }

        record.worstFrameMs = worstFrameMs;
        record.toWorstFrameMs = toWorstFrameMs;
        record.gcEnd = SafeGcCount();
        record.heapEndMB = SafeHeapUsedMB();
        record.openCategory = DeriveOpenCategory(record);
        window.Finalized = true;
        _writer?.Enqueue(record);
    }

    private static void ApplyContext(OpenEvent record, EventContext context)
    {
        if (context.ControllerType != null) record.controllerType = context.ControllerType;
        if (context.HasLootItem)
        {
            record.hasLootItem = true;
            if (context.LootItemType != null) record.lootItemType = context.LootItemType;
        }
        if (context.Tab != null) record.tab = context.Tab;
        if (context.InRaid.HasValue) record.inRaid = context.InRaid;
        if (context.ShowAsGrid.HasValue) record.showAsGrid = context.ShowAsGrid;
    }

    private static string DeriveOpenCategory(OpenEvent record)
    {
        if (record.hasLootItem) return "loot_open";
        if (record.inRaid == true) return "raid_inventory_open";
        if (record.controllerType != null && record.controllerType.Contains("Raid", StringComparison.Ordinal)) return "raid_inventory_open";
        return record.eventKind;
    }

    private static double ComputeBaselineMs()
    {
        if (_recentCount == 0) return -1.0;
        var values = new double[_recentCount];
        Array.Copy(RecentFrames, values, _recentCount);
        Array.Sort(values);
        int middle = values.Length / 2;
        double median = values.Length % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2.0;
        return RoundMs(median);
    }

    private static void DisposeRecorder(ref ProfilerRecorder recorder)
    {
        try
        {
            if (recorder.Valid) recorder.Dispose();
        }
        catch { }
        recorder = default;
    }

    private static int SafeGcCount()
    {
        try { return Il2CppSystem.GC.CollectionCount(0); }
        catch { return -1; }
    }

    private static double SafeHeapUsedMB()
    {
        try
        {
            long bytes = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
            return bytes >= 0 ? Math.Round(bytes / 1048576.0, 2) : -1.0;
        }
        catch
        {
            return -1.0;
        }
    }

    private static double RoundMs(double value)
    {
        return double.IsNaN(value) || double.IsInfinity(value) ? -1.0 : Math.Round(value, 3);
    }

    private static string FormatError(Exception exception)
    {
        string message = $"{exception.GetType().Name}: {exception.Message}";
        return message.Length <= 400 ? message : message[..400];
    }

    private static void LogErrorOnce(string key, string message)
    {
        if (LoggedErrors.Add(key)) _log?.LogWarning($"[Tushonka-Stutter-Begone] {message}");
    }

    private static void LogInfoOnce(string key, string message)
    {
        if (LoggedErrors.Add("info/" + key)) _log?.LogInfo($"[Tushonka-Stutter-Begone] {message}");
    }
}
