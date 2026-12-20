"""Read-only comparison of two live beta peers in the same main biome."""
import argparse
from collections import Counter
import json
from pathlib import Path
import time

from playtest import Peer


def compare(host, guest):
    if host.get("inRoom") or guest.get("inRoom"):
        raise ValueError("Leave side rooms before comparing main biomes")
    a, b = host["local"], guest["local"]
    if not a or not b or not host["generation"] or host["generation"] != guest["generation"]:
        raise ValueError("World snapshots are unavailable or belong to different generations")
    if host["initial"] is None or guest["initial"] is None:
        raise ValueError("Enable the beta test harness on both peers")
    if guest["host"] != a or guest["sequence"] <= 0:
        raise ValueError("Client has not received the current host snapshot")
    result = {"generation": host["generation"], "sequence": guest["sequence"],
              "different": [key for key in a if a[key] != b[key]],
              "missing": guest["missing"], "retired": guest["retired"]}
    for field in ("initial", "live"):
        left, right = Counter(host[field]), Counter(guest[field])
        result[field] = {"hostCount": left.total(), "guestCount": right.total(),
                         "hostOnly": sorted((left - right).elements()),
                         "guestOnly": sorted((right - left).elements())}
    # Keep profile-specific shops and starting equipment out of the placement
    # check, while preserving all differences in the raw initial report.
    landmarks = {"UpgradeShrine", "RunicShrine", "LegendaryAltar", "WallEgg"}
    result["landmarks"] = {
        side: [row for row in result["initial"][side]
               if row.startswith("object ") and row.split()[-1] in landmarks]
        for side in ("hostOnly", "guestOnly")
    }
    # Peers are sampled sequentially. A single moving enemy may legitimately be
    # in a different cell, so report offsets separately from a roster mismatch.
    if "actors" in host and "actors" in guest:
        left, right = ({m["id"]: m for m in peer["actors"]} for peer in (host, guest))
        result["offsets"] = {}
        result["health"] = {}
        result["motion"] = {}
        for net_id in sorted(left.keys() & right.keys()):
            x, y = left[net_id], right[net_id]
            delta = [y["x"] - x["x"], y["y"] - x["y"]]
            if any(delta):
                result["offsets"][net_id] = delta
                if "px" in x and "px" in y:
                    target = y.get("motion")
                    result["motion"][net_id] = {
                        "host": [x["px"], x["py"]], "guest": [y["px"], y["py"]],
                        "guestAsleep": y["asleep"], "guestVisible": y["visible"],
                        "interest": x["interested"], "target": target,
                        "ageFrames": y["frame"] - target["ReceivedFrame"] if target else None,
                    }
            if (x["hp"], x["maxHp"]) != (y["hp"], y["maxHp"]):
                result["health"][net_id] = [x["hp"], x["maxHp"], y["hp"], y["maxHp"]]
    live = result["live"]
    result["aligned"] = not (guest["missing"] or live["hostOnly"] or live["guestOnly"]
                             or any(key not in ("Objects", "Enemies") for key in result["different"]))
    return result


def sample(peers):
    probes = [p.request("probe", 5) for p in peers]
    if [s["role"] for s in probes] != ["Host", "Client"]:
        raise ValueError("Specify the host port first and the client port second")
    if not all(s["connected"] and s["inRun"] and s["level"] for s in probes) or probes[0]["level"] != probes[1]["level"]:
        raise ValueError("Both peers must be playing in the same biome")
    worlds = [p.request("worldprobe", 5) for p in peers]
    return dict(level=probes[0]["level"], **compare(*worlds))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=int)
    parser.add_argument("client", type=int)
    parser.add_argument("--timeout", type=float, default=20)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--check-landmarks", action="store_true",
                        help="also fail on shrine, legendary altar or wall egg differences")
    args = parser.parse_args()
    peers = [Peer(args.host), Peer(args.client)]
    deadline = time.monotonic() + args.timeout
    previous = None
    while True:
        try:
            report = sample(peers)
        except ValueError as error:
            parser.error(str(error))
        if (previous and previous["generation"] == report["generation"]
                and previous["sequence"] < report["sequence"] and report["aligned"]):
            break
        if time.monotonic() >= deadline:
            report["aligned"] = False
            report["timeout"] = True
            break
        previous = report
        time.sleep(.5)
    keys = ("runs", "ownedCells", "effectiveCells", "unlockedCount")
    report["progress"] = [{k: stats[k] for k in keys} for stats in (p.request("progress", 5) for p in peers)]
    data = json.dumps(report, ensure_ascii=False, indent=2)
    if args.output:
        args.output.write_text(data + "\n", encoding="utf8")
    print(data)
    if args.check_landmarks and any(report["landmarks"].values()):
        return 1
    return 0 if report["aligned"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
