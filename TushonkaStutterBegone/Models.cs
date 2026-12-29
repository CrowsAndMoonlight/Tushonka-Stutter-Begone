namespace TushonkaStutterBegone;

internal sealed class EventContext
{
    public string? ControllerType;
    public string? LootItemType;
    public bool HasLootItem;
    public string? Tab;
    public bool? InRaid;
    public bool? ShowAsGrid;
}

internal sealed class CallScope
{
    public required string HookName;
    public required long StartTicks;
    public required bool IsTopLevel;
    public required CallTiming Timing;
    public ActiveWindow? Window;
    public bool Closed;
}

internal sealed class CallTiming
{
    public string name = "";
    public bool topLevel;
    public double ms;
    public int frameStart;
    public int frameEnd;
    public string? error;
}

internal sealed class ActiveWindow
{
    public required OpenEvent Record;
    public long StartTicks;
    public int TailRemaining;
    public bool TopLevelEnded;
    public bool Finalized;
}

internal sealed class StageTiming
{
    public string name = "";
    public double ms;
}

internal sealed class FrameSample
{
    public int frame;
    public double tMs;
    public double dtMs;
    public double wallMs;
    public int gc;
    public double heapMB;
    public long gcAlloc;
    public double mainMs;
    public double renderMs;
    public long draws;
    public double stagesTotalMs;
    public List<StageTiming>? stages;
}

internal sealed class OpenEvent
{
    public string type = "inventory_event";
    public int schemaVersion = 1;
    public string eventId = "";
    public int worldSession;
    public int openIndexInSession;
    public bool firstOpenInSession;
    public string eventKind = "";
    public string trigger = "";
    public string? openCategory;
    public string? controllerType;
    public string? lootItemType;
    public bool hasLootItem;
    public string? tab;
    public bool? inRaid;
    public bool? showAsGrid;
    public string startLocal = "";
    public int frameStart;
    public int? frameCallEnd;
    public double callMs;
    public double worstFrameMs;
    public double toWorstFrameMs;
    public double baselineFrameMs;
    public int framesCaptured;
    public bool tailComplete;
    public int gcStart;
    public int gcEnd;
    public double heapStartMB;
    public double heapEndMB;
    public string? error;
    public List<CallTiming> calls = new();
    public List<FrameSample> frames = new();
}

internal sealed class WorldRecord
{
    public string type = "world_start";
    public int schemaVersion = 1;
    public int worldSession;
    public int frame;
    public string localTime = "";
}

internal sealed class FreeStutterRecord
{
    public string type = "frame_stutter";
    public int schemaVersion = 1;
    public string id = "";
    public int worldSession;
    public int frame;
    public string localTime = "";
    public double wallMs;
    public double dtMs;
    public double previousWallMs;
    public double baselineFrameMs;
    public double ratioToBaseline;
    public int gc;
    public double heapMB;
    public double mainMs;
    public double stagesTotalMs;
    public List<StageTiming>? stages;
}

internal sealed class ProfileStatusRecord
{
    public string type = "profile_status";
    public int schemaVersion = 1;
    public int frame;
    public int tick;
    public bool playerLoopTiming;
    public string? playerLoopError;
    public Dictionary<string, bool> recorders = new();
    public List<string>? stageNames;
}

internal sealed class SessionRecord
{
    public string type = "session_start";
    public int schemaVersion = 1;
    public string pluginVersion = "";
    public string localTime = "";
    public int processId;
    public long qpcFrequency;
    public int tailFrames;
    public string logFile = "";
    public Dictionary<string, string> hooks = new();
}
