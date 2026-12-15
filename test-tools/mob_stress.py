"""Two-process MobSync combat soak. See PLAYTEST_ru.md for requirements."""
import argparse
import json
import math
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from playtest import Failure, Peer, Suite, paired, require, same_registry


def registry(state):
    return {m["syncId"]: m for m in state["mobs"] if m["syncId"] > 0}


def living(mob):
    return mob and not mob["destroyed"] and mob["life"] > 0


def destination(mob):
    return int(mob["x"] // 24), math.ceil(mob["y"] / 24) - 1


def run(suite, seconds, stream):
    initial = suite.both("probe")
    for peer, p in zip(suite.peers, initial):
        peer.pid = p["pid"]
    require(paired(*initial) and initial[0]["pid"] != initial[1]["pid"] and
            all(initial[0][key] == initial[1][key] for key in ("version", "protocol")) and
            initial[0]["slot"] != initial[1]["slot"] and
            all(p["channel"] == "beta" and p["slot"] == p["activeSlot"] and
                str(p["slot"]) == p["pinnedSlot"] and 0 <= p["slot"] <= 5 for p in initial),
            "need a connected pair with different pinned beta slots")
    start = time.monotonic()

    def record(**event):
        print(json.dumps(dict(t=round(time.monotonic()-start, 3), **event),
                         separators=(",", ":")), file=stream, flush=True)
        suite.log.clear()

    record(initial=initial)
    first = suite.both("mobhealth")
    require(same_registry(*first), "mismatched starting registry")
    generation = first[0]["generation"]
    home = [(p["cx"], p["cy"]) for p in initial]
    seen = set()
    try:
        suite.both("immortal on")
        for _ in range(seconds // 20):
            actors = suite.both("probe")
            require(paired(*actors) and all(p["immortal"] and not p["downed"] for p in actors),
                    "lost pairing or test immortality")
            health = suite.both("mobhealth")
            require(same_level(health, generation), "level changed")
            a, b = map(registry, health)
            candidates = [i for i, m in a.items() if i not in seen and not m["boss"] and
                          living(m) and living(b.get(i)) and m["type"] == b[i]["type"]]
            require(candidates, "ran out of common living non-boss enemies")
            mode = len(seen) % 3  # client only, host only, both
            anchor = home[mode][0] if mode < 2 else actors[0]["cx"]
            ident = max(candidates, key=lambda i: abs(a[i]["x"]/24 - anchor))
            seen.add(ident)
            x, y = destination(a[ident])
            for side in (0, 1):
                tx, ty = home[side] if mode == side else (x, y)
                require(suite.call(side, f"tp {tx} {ty}").startswith("OK"), "teleport failed")
            record(target=ident, kind=a[ident]["type"], mode=mode, at=[x, y], health=health)
            round_start = time.monotonic()
            for step in range(20):
                time.sleep(max(0, round_start + step - time.monotonic()))
                health = suite.both("mobhealth")
                require(same_level(health, generation), "level changed during combat")
                current = [registry(p).get(ident) for p in health]
                record(step=step, health=health)
                if step in (2, 5, 8, 11, 14) and all(map(living, current)):
                    damage = max(1, int(a[ident]["life"] * (2 if step == 14 else .12)))
                    cmd = f"realhit {ident} {damage}"
                    result = suite.both(cmd) if mode == 2 else [suite.call(1-mode, cmd)]
                    record(hit=cmd, result=result)
                if step in (1, 10, 19):
                    record(players=suite.both("probe"), death=suite.both(f"deathcheck {ident}"))
            time.sleep(max(0, round_start + 20 - time.monotonic()))
        record(finished=True, targets=len(seen))
    finally:
        failures = []
        for side, p in enumerate(initial):
            peer = suite.peers[side]
            try:
                try:
                    if peer.request("probe", 5)["level"] == p["level"]:
                        peer.request(f"tp {p['cx']} {p['cy']}", 5)
                finally:
                    peer.request("immortal " + ("on" if p["immortal"] else "off"), 5)
            except Exception as exc:
                failures.append(str(exc))
        if failures:
            raise Failure("failed to restore test state: " + ", ".join(failures))


def same_level(health, generation):
    return all(p["generation"] == generation and not p["quiesced"] for p in health)


def analyze(rows):
    """Compare live replicas. Keep deferred deaths separate from living orphans."""
    rounds = []
    issues = []
    active = {}
    longest = {}
    near = []
    samples = calls = 0
    divergences = {}
    completed = False
    now = 0.0
    for row in rows:
        now = row["t"]
        if "target" in row:
            current = dict(id=row["target"], kind=row["kind"], mode=row["mode"],
                           at=row["at"], hits=0, status="unfinished")
            rounds.append(current)
            players = None
        if "players" in row:
            players = row["players"]
            current["death"] = row["death"]
        if "hit" in row:
            calls += len(row["result"])
            current["hits"] += len(row["result"])
            if not all(response.startswith("OK life ") for response in row["result"]):
                issues.append([now, "hit failed", row["result"]])
        if row.get("finished"):
            completed = True
        if "step" not in row:
            continue
        samples += 1
        host, client = row["health"]
        a, b = map(registry, (host, client))
        delta = set()
        for peer, reg in ((host, a), (client, b)):
            if len(reg) != peer["trackedCount"] or len(reg) != len(peer["mobs"]):
                delta.add(("incomplete registry", peer["role"]))
        for ident in a.keys() | b.keys():
            m, n = a.get(ident), b.get(ident)
            if bool(living(m)) != bool(living(n)):
                delta.add(("missing live replica", ident))
            elif living(m) and living(n):
                if m["type"] != n["type"]:
                    delta.add(("wrong type", ident))
                if (m["life"], m["maxLife"]) != (n["life"], n["maxLife"]):
                    delta.add(("HP mismatch", ident))
                if players and row["step"] >= 2:
                    cx, cy = players[1]["cx"], players[1]["cy"]
                    if cx is not None and cy is not None and any(
                            abs(z["x"] - (cx + .5)*24) < 380 and abs(z["y"] - (cy+1)*24) < 220
                            for z in (m, n)):
                        distance = math.hypot(m["x"]-n["x"], m["y"]-n["y"])
                        near.append(distance)
                        # A single late update is expected. Flag four tiles of
                        # separation only if it persists for the same replica.
                        if distance > 4 * 24:
                            delta.add(("position mismatch", ident))
        for kind, _ in delta:
            divergences[kind] = divergences.get(kind, 0) + 1
        active = {key: active.get(key, now) for key in delta}
        for key, since in active.items():
            longest[key] = max(longest.get(key, 0), now-since)
        if row["step"] == 19:
            ident = current["id"]
            m, n = a.get(ident), b.get(ident)
            if living(m) or living(n):
                current["status"] = "alive" if living(m) and living(n) else "diverged"
            elif n and not n["destroyed"]:
                current["status"] = "waiting"
            else:
                current["status"] = "removed"

    for item in rounds:
        if item["status"] == "waiting" and item.get("death", ["", ""])[1].endswith(":deferred"):
            item["status"] = "deferred"
        if item["status"] in ("diverged", "waiting", "unfinished"):
            issues.append([item["id"], item["status"]])
    for key, duration in longest.items():
        if duration >= 2.0:
            issues.append([*key, round(duration, 2)])
    if not completed or not samples or not calls:
        issues.append(["incomplete run"])
    near.sort()
    return dict(ok=not issues, issues=issues, samples=samples, hits=calls,
                mismatchSamples=divergences,
                rounds=rounds, seconds=now if completed else None, nearSamples=len(near),
                nearPx={str(q): round(near[int((len(near)-1)*q)], 1)
                        for q in (.5, .95, .99, 1) if near})


def summarize(path):
    with path.open(encoding="utf-8") as source:
        result = analyze(json.loads(line) for line in source)
    path.with_suffix(".summary.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(json.dumps({k: v for k, v in result.items() if k != "rounds"}))
    return result["ok"]


def wave_state(raw, kind, count):
    # The network registry alone cannot detect a second, unregistered native wave.
    states = []
    for response in raw:
        lines = response.splitlines()
        if not lines or lines[0] != f"count={len(lines)-1}":
            return None
        entries = [dict(item.split("=", 1) for item in line.split() if "=" in item)
                   for line in lines[1:]]
        mobs = [(int(m["id"]), int(m["life"])) for m in entries if m.get("type") == kind]
        if (len(mobs) != count or len({i for i, _ in mobs}) != count or
                any(i <= 0 or hp <= 0 for i, hp in mobs)):
            return None
        states.append(sorted(mobs))
    return states[0] if len(states) == 2 and states[0] == states[1] else None


def check_wave(suite, kind, count, stream):
    suite.check_world()
    previous = None
    consecutive = 0
    for _ in range(20):
        raw = suite.both("mobs")
        state = wave_state(raw, kind, count)
        print(json.dumps(dict(raw=raw, state=state)), file=stream, flush=True)
        ids = [i for i, _ in state] if state else None
        consecutive = consecutive + 1 if ids and ids == previous else int(bool(ids))
        if consecutive >= 3:
            print("PASS", kind, state)
            return 0
        previous = ids
        time.sleep(.5)
    print("FAIL", kind, "expected", count, "living mobs with matching IDs and HP")
    return 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--seconds", type=int, default=600)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--mutate", action="store_true")
    modes.add_argument("--check-wave", nargs=2, metavar=("TYPE", "COUNT"),
                       help="observe a native enemy wave without mutating the game")
    modes.add_argument("--analyze", action="store_true", help="read an existing JSONL without connecting")
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if args.analyze:
        return 0 if summarize(args.report) else 1
    if args.check_wave:
        kind, count = args.check_wave
        if not count.isdigit() or int(count) < 1:
            parser.error("COUNT must be a positive integer")
        args.timeout = 30
        args.report.parent.mkdir(parents=True, exist_ok=True)
        with args.report.open("x", encoding="utf-8") as stream, ThreadPoolExecutor(2) as pool:
            return check_wave(Suite([Peer(8790), Peer(8791)], args, pool, []), kind, int(count), stream)
    if not args.mutate:
        parser.error("need --mutate on disposable beta slots")
    if not 20 <= args.seconds <= 3600 or args.seconds % 20:
        parser.error("use a multiple of 20 seconds in 20..3600")
    args.timeout = args.seconds * 1.25 + 60
    args.report.parent.mkdir(parents=True, exist_ok=True)
    with args.report.open("x", encoding="utf-8") as stream, ThreadPoolExecutor(max_workers=2) as pool:
        run(Suite([Peer(8790), Peer(8791)], args, pool, []), args.seconds, stream)
    return 0 if summarize(args.report) else 1


if __name__ == "__main__":
    raise SystemExit(main())
