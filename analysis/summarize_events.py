import glob
import json
import os
import statistics
import sys

DEFAULT_DIR = r"C:\SPT\Tushonka-Stutter-Begone"
LEGACY_DIR = r"C:\SPT\InventoryProfiler"


def load(path):
    records = []
    with open(path, "r", encoding="utf-8-sig") as f:
        for line_no, line in enumerate(f, 1):
            line = line.strip()
            if not line:
                continue
            try:
                records.append(json.loads(line))
            except json.JSONDecodeError as exc:
                print(f"bad json line {line_no}: {exc}")
    return records


def main():
    if len(sys.argv) > 1:
        path = sys.argv[1]
    else:
        files = sorted(
            glob.glob(os.path.join(DEFAULT_DIR, "events-*.jsonl")) + glob.glob(os.path.join(LEGACY_DIR, "inventory-events-*.jsonl")),
            key=os.path.getmtime,
            reverse=True,
        )
        if not files:
            print("no event files")
            return
        path = files[0]

    records = load(path)
    print(f"file: {path}")
    print(f"records: {len(records)}")

    for r in records:
        if r.get("type") == "session_start":
            print("session:", r.get("localTime"), "hooks:", r.get("hooks"))
        elif r.get("type") == "profile_status":
            stages = r.get("stageNames") or []
            print(f"profile_status: tick={r.get('tick')} frame={r.get('frame')} playerLoopTiming={r.get('playerLoopTiming')} stageCount={len(stages)} recorders={r.get('recorders')} playerLoopError={r.get('playerLoopError')}")
        elif r.get("type") == "world_start":
            print(f"world_start: session={r.get('worldSession')} frame={r.get('frame')} time={r.get('localTime')}")

    stutters = [r for r in records if r.get("type") == "frame_stutter"]
    print(f"\nalways-on frame stutters: {len(stutters)}")
    for st in stutters:
        stage_text = ", ".join(f"{s.get('name')}={s.get('ms', 0):.1f}" for s in (st.get("stages") or [])[:4])
        print(
            f"  {st.get('id',''):>8} ws={st.get('worldSession',-1):>2} frame={st.get('frame',0):>7} "
            f"wall={st.get('wallMs',0):>7.2f}ms dt={st.get('dtMs',0):>7.2f}ms prev={st.get('previousWallMs',0):>7.2f}ms "
            f"baseline={st.get('baselineFrameMs',0):>6.2f}ms x{st.get('ratioToBaseline',0):>4.2f} "
            f"gc={st.get('gc',0)} heap={st.get('heapMB',0):.1f}MB main={st.get('mainMs',0):.2f}ms "
            f"stagesTot={st.get('stagesTotalMs',-1):.2f}ms | {stage_text}"
        )

    events = [r for r in records if r.get("type") == "inventory_event"]
    print(f"\ninventory events: {len(events)}")
    by_key = {}
    for ev in events:
        key = (ev.get("worldSession"), ev.get("openCategory"), ev.get("lootItemType"), ev.get("controllerType"), ev.get("firstOpenInSession"))
        by_key[key] = by_key.get(key, 0) + 1
    print("\ncounts by (worldSession, category, lootType, controllerType, first):")
    for k, v in sorted(by_key.items(), key=lambda x: str(x[0])):
        print(f"  {v:3d}  {k}")

    print("\nper-event table:")
    header = f"{'id':>8} {'ws':>2} {'idx':>3} {'first':>5} {'category':<19} {'lootType':<16} {'trigger':<30} {'callMs':>7} {'worstMs':>8} {'toWorst':>8} {'baseMs':>6} {'gc':>8} {'heapMB':>15} {'nF':>3} {'tail':>5}  worstFrameStages"
    print(header)
    for ev in events:
        frames = ev.get("frames", [])
        worst = max(frames, key=lambda f: f.get("wallMs", 0)) if frames else None
        stage_text = ""
        if worst is not None:
            st = worst.get("stages") or []
            total = worst.get("stagesTotalMs", -1)
            if st:
                top = ", ".join(f"{s.get('name')}={s.get('ms', 0):.1f}" for s in st[:4])
                outside = worst.get("wallMs", 0) - total if total >= 0 else -1
                stage_text = f"outsideLoop={outside:.1f}ms | {top}"
        print(
            f"{ev.get('eventId',''):>8} {ev.get('worldSession',-1):>2} {ev.get('openIndexInSession',0):>3} "
            f"{str(ev.get('firstOpenInSession',False)):>5} {str(ev.get('openCategory','')):<19} {str(ev.get('lootItemType') or ''):<16} "
            f"{str(ev.get('trigger',''))[:30]:<30} {ev.get('callMs',0):>7.2f} {ev.get('worstFrameMs',0):>8.2f} "
            f"{ev.get('toWorstFrameMs',0):>8.2f} {ev.get('baselineFrameMs',0):>6.2f} "
            f"{ev.get('gcStart',0):>3}->{ev.get('gcEnd',0):<3} {ev.get('heapStartMB',0):>7.1f}->{ev.get('heapEndMB',0):<7.1f} "
            f"{ev.get('framesCaptured',0):>3} {str(ev.get('tailComplete',False)):>5}  {stage_text}"
        )


if __name__ == "__main__":
    main()
