import glob
import json
import os
import sys

DEFAULT_DIR = r"C:\SPT\Tushonka-Stutter-Begone"
LEGACY_DIR = r"C:\SPT\InventoryProfiler"


def load(path):
    records = []
    with open(path, "r", encoding="utf-8-sig") as f:
        for line in f:
            line = line.strip()
            if line:
                records.append(json.loads(line))
    return records


def pick_file():
    files = sorted(
        glob.glob(os.path.join(DEFAULT_DIR, "events-*.jsonl")) + glob.glob(os.path.join(LEGACY_DIR, "inventory-events-*.jsonl")),
        key=os.path.getmtime,
        reverse=True,
    )
    return files[0] if files else None


def main():
    path = sys.argv[1] if len(sys.argv) > 1 and os.path.exists(sys.argv[1]) else pick_file()
    if path is None:
        print("no event files")
        return
    wanted = set(sys.argv[2:]) if len(sys.argv) > 2 else None
    records = load(path)
    events = [r for r in records if r.get("type") == "inventory_event"]
    for i, r in enumerate(records):
        if r.get("type") in ("session_start", "world_start"):
            print(f"{r.get('type')}: session={r.get('worldSession')} time={r.get('localTime', '')} hooks={r.get('hooks', '')}")
        elif r.get("type") == "profile_status":
            print(f"profile_status: tick={r.get('tick')} frame={r.get('frame')} playerLoopTiming={r.get('playerLoopTiming')} stageCount={len(r.get('stageNames') or [])} recorders={r.get('recorders')} playerLoopError={r.get('playerLoopError')}")
        elif r.get("type") == "frame_stutter":
            stage_text = "; ".join(f"{s.get('name')}={s.get('ms', 0):.2f}" for s in (r.get("stages") or [])[:6])
            print(f"\n=== {r.get('id')} free stutter ws={r.get('worldSession')} frame={r.get('frame')} wall={r.get('wallMs')}ms baseline={r.get('baselineFrameMs')}ms x{r.get('ratioToBaseline')} prev={r.get('previousWallMs')}ms gc={r.get('gc')} heap={r.get('heapMB')}MB main={r.get('mainMs')}ms stagesTot={r.get('stagesTotalMs')}ms ===\n  {stage_text}")

    prev_start = None
    for ev in events:
        eid = ev.get("eventId", "")
        gap = ""
        if prev_start is not None and ev.get("startLocal"):
            from datetime import datetime
            try:
                cur = datetime.fromisoformat(ev["startLocal"])
                tprev = datetime.fromisoformat(prev_start)
                gap = f" gapSincePrevStart={(cur - tprev).total_seconds() * 1000:.1f}ms"
            except Exception:
                gap = ""
        prev_start = ev.get("startLocal")
        if wanted and eid not in wanted:
            continue
        print(f"\n=== {eid} ws={ev.get('worldSession')} idx={ev.get('openIndexInSession')} {ev.get('openCategory')} trigger={ev.get('trigger')} first={ev.get('firstOpenInSession')}{gap} ===")
        print(f"  startLocal={ev.get('startLocal')} frame={ev.get('frameStart')}->{ev.get('frameCallEnd')} tailComplete={ev.get('tailComplete')} frames={ev.get('framesCaptured')}")
        print(f"  callMs={ev.get('callMs')} worst={ev.get('worstFrameMs')} toWorst={ev.get('toWorstFrameMs')} baseline={ev.get('baselineFrameMs')} gc={ev.get('gcStart')}->{ev.get('gcEnd')} heap={ev.get('heapStartMB')}->{ev.get('heapEndMB')} err={ev.get('error')}")
        for c in ev.get("calls", []):
            print(f"  call {c.get('name')} top={c.get('topLevel')} ms={c.get('ms')} frames={c.get('frameStart')}->{c.get('frameEnd')} err={c.get('error')}")
        print(f"  {'frame':>6} {'tMs':>9} {'dtMs':>8} {'wallMs':>8} {'mainMs':>8} {'gc':>4} {'heapMB':>9} {'stagesTot':>9} {'outside':>7}  topStages")
        for fr in ev.get("frames", []):
            h = fr.get("heapMB", 0)
            stages = fr.get("stages") or []
            total = fr.get("stagesTotalMs", -1)
            outside = fr.get("wallMs", 0) - total if total is not None and total >= 0 else None
            stage_text = "; ".join(f"{s.get('name')}={s.get('ms', 0):.2f}" for s in stages[:5])
            print(
                f"  {fr.get('frame', 0):>6} {fr.get('tMs', 0):>9.2f} {fr.get('dtMs', 0):>8.2f} {fr.get('wallMs', 0):>8.2f} {fr.get('mainMs', 0):>8.2f} "
                f"{fr.get('gc', 0):>4} {h:>9.2f} {(total if total is not None else -1):>9.2f} {(outside if outside is not None else -1):>7.2f}  {stage_text}"
            )


if __name__ == "__main__":
    main()
