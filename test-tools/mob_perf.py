"""Sample the MobSync game-thread stages on an existing pair without moving players."""
import argparse
import json
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from statistics import median

from playtest import Peer, Suite, paired, require, same_registry


def measure(suite, frames):
    start = suite.check_world()
    require(start[0]["pid"] != start[1]["pid"], "two different games required")
    for peer, probe in zip(suite.peers, start):
        peer.pid = probe["pid"]
    health = suite.both("mobhealth")
    require(same_registry(*health), "different initial mob registries")
    require(all(x == "OK sampling" for x in suite.both(f"mobperf {frames}")),
            "could not start profiling on both peers")
    while True:
        time.sleep(1)
        reports = suite.both("mobperf")
        if "sampling" not in reports:
            break
    stats = [json.loads(x) if isinstance(x, str) else x for x in reports]
    require(all(x["frames"] == frames and "Total" in x["stages"] for x in stats),
            "incomplete measurements")
    end = suite.both("probe")
    require(paired(*end) and all(a[k] == b[k] for a, b in zip(start, end)
                                for k in ("level", "mapSeed", "session", "run", "pid")),
            "session changed while sampling")
    final = suite.both("mobhealth")
    require(same_registry(*final) and final[0]["generation"] == health[0]["generation"],
            "lost mob registry while sampling")
    return dict(start=start, probe=end, stats=stats, health=final)


def summary(records):
    result = {}
    for index, role in enumerate(("host", "client")):
        totals = [record["stats"][index]["stages"]["Total"] for record in records]
        result[role] = {k: round(median(r[k] for r in totals), 2)
                        for k in ("meanUs", "p95Us", "p99Us", "bytesPerFrame")}
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frames", type=int, default=600)
    parser.add_argument("--repeat", type=int, default=3)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if not 1 <= args.frames <= 3600 or not 1 <= args.repeat <= 20:
        parser.error("expected 1..3600 frames and 1..20 repeats")
    args.timeout = 30 + args.frames / 10
    args.report.parent.mkdir(parents=True, exist_ok=True)
    with args.report.open("x", encoding="utf-8") as stream, ThreadPoolExecutor(2) as pool:
        peers = [Peer(8790), Peer(8791)]
        records = []
        for _ in range(args.repeat):
            records.append(measure(Suite(peers, args, pool, []), args.frames))
        result = summary(records)
        json.dump(dict(records=records, median=result), stream, indent=2)
        print(json.dumps(result))


if __name__ == "__main__":
    main()
