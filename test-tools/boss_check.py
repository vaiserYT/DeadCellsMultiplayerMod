"""Observe a LAN boss fight. Only explicit --ratios changes HP on isolated QA peers."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import time

from coop_check import boss_signature
from playtest import Peer, paired, require


def signatures(raw):
    result = [boss_signature(reply) for reply in raw]
    for rows in result:
        ids = [int(row[0]) for row in rows]
        require(all(i > 0 for i in ids) and len(ids) == len(set(ids)), "invalid boss IDs")
    return result


def same_stage(raw, expected_id, max_hp):
    host, client = signatures(raw)
    return host == client and any(
        i == expected_id and 0 < int(life.split("/")[0]) <= max_hp
        for i, _, life, _ in host)


def run(both, host, stream, ratios, requested, timeout):
    probes = both("probe")
    require(paired(*probes), "need two peers in one level")
    if ratios:
        require(all(p["channel"] == "beta" and p["slot"] == p["activeSlot"] and
                    str(p["slot"]) == p["pinnedSlot"] and 0 <= p["slot"] <= 5 for p in probes)
                and probes[0]["pinnedSlot"] != probes[1]["pinnedSlot"], "need separate QA slots")
    start = time.monotonic()
    if ratios:
        require(all("cine=-" in s.split() for s in both("state")), "wait for the encounter intro")

    def sample():
        raw = both("boss")
        print(json.dumps(dict(t=round(time.monotonic()-start, 2), boss=raw, state=both("state"))),
              file=stream, flush=True)
        return raw

    initial = signatures(sample())[0]
    targets = [row for row in initial if not requested or row[0] == requested]
    require(len(targets) == 1, "specify one live boss with --id")
    target, kind, life, _ = targets[0]
    hp, maximum = map(int, life.split("/"))
    for ratio in [None, *ratios]:
        if ratio is not None:
            require(all("cine=-" in s.split() for s in both("state")), "phase cinematic in progress")
            goal = max(1, int(maximum * ratio))
            require(0 < ratio < 1 and goal < hp, "use decreasing HP fractions")
            result = host.request(f"setlife {target} {ratio}", 5)
            require(result.startswith("OK life="), result)
            hp = goal
        deadline = time.monotonic() + timeout
        stable = 0
        last = None
        while time.monotonic() < deadline:
            raw = sample()
            current = signatures(raw)[0]
            if same_stage(raw, target, hp):
                stable = stable + 1 if current == last else 1
                if stable >= 4:
                    hp = next(int(life.split("/")[0]) for ident, _, life, _ in current if ident == target)
                    print(kind, current, flush=True)
                    break
            else:
                stable = 0
            last = current
            time.sleep(.35)
        else:
            raise TimeoutError(f"{kind} {ratio}: {raw}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--id")
    parser.add_argument("--ratios", nargs="+", type=float)
    parser.add_argument("--timeout", type=float, default=12)
    parser.add_argument("--report", required=True, type=Path)
    args = parser.parse_args()
    peers = [Peer(8790), Peer(8791)]
    args.report.parent.mkdir(exist_ok=True, parents=True)
    with args.report.open("x", encoding="utf-8") as stream, ThreadPoolExecutor(2) as pool:
        def both(cmd):
            return list(pool.map(lambda p: p.request(cmd, 6), peers))
        run(both, peers[0], stream, args.ratios or [], args.id, args.timeout)


if __name__ == "__main__":
    main()
