"""Repeat full co-op lifetimes in two already-running, disposable beta processes."""
import argparse
import json
import socket
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from types import SimpleNamespace

from playtest import Peer, Suite, paired, require, same_registry


def offline(p):
    return (p["title"] and not p["inRun"] and not p["connected"] and
            p["role"] == "None" and not p["level"] and p["phase"] == "Disconnected")


def clean(s):
    return (s["role"] == "None" and s["phase"] == "Disconnected" and not s["transport"]
            and not s["ready"] and not s["inRun"] and s["ghosts"] == 0
            and not s["countdown"] and s["activeMenus"] <= 1)


def watchdog(suite):
    require(all(offline(p) for p in suite.preflight("watchdog")), "need two idle title screens")
    require(all(clean(s) for s in suite.both("sessionprobe")), "dirty session before test")
    port = suite.args.port
    suite.call(0, f"menu host {port}")
    suite.wait(lambda a, b: a["listening"] == port and a["role"] == "Host", "host listener")
    generation = suite.call(0, "sessionprobe")["generation"]
    # Accept the TCP connection but never complete the mod handshake.
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(10)
        started = time.monotonic()
        suite.call(1, f"menu join {listener.getsockname()[1]}")
        conn, _ = listener.accept()
        with conn:
            while True:
                host, client = suite.both("sessionprobe")
                elapsed = time.monotonic() - started
                require(host["role"] == "Host" and host["transport"] and
                        host["generation"] == generation, "idle host shut down or restarted")
                require(elapsed < 60, "join timeout did not fire")
                if client["role"] == "None":
                    require(elapsed >= 44 and clean(client), "premature or incomplete disconnect")
                    break
                time.sleep(1)
    suite.call(1, f"menu join {port}")
    suite.wait(lambda a, b: a["connected"] and b["connected"], "reconnect to original host")
    require(suite.call(0, "sessionprobe")["generation"] == generation, "host was replaced")
    for i in (1, 0):
        require(suite.call(i, "sessionleave") == "OK", "lobby exit failed")
    suite.wait(lambda a, b: offline(a) and offline(b), "return to title")
    time.sleep(1)
    after = suite.both("sessiongc")
    require(all(clean(s) for s in after), "session survived disconnect")
    return dict(timeoutSeconds=round(elapsed, 2), hostGeneration=generation, after=after)


def play(suite):
    until = time.monotonic() + 90
    while time.monotonic() < until:
        pair = suite.both("probe")
        if paired(*pair) and all(x["life"] > 1 and not x["downed"] for x in pair):
            if all("cine=- " in s and "remotes=1" in s for s in suite.both("state")):
                return pair
        time.sleep(.3)
    raise TimeoutError("no playable pair")


def active_registry(health, entities):
    if not same_registry(*health) or not health[0]["mobs"]:
        return None
    ids = sorted(m["syncId"] for m in health[0]["mobs"])
    for reply in entities:
        lines = reply.splitlines()
        if not lines or lines[0] != f"count={len(lines) - 1}":
            return None
        bound = [int(row.split()[0].split("=")[1]) for row in lines[1:]]
        if sorted(i for i in bound if i > 0) != ids:
            return None
    return ids


def sleeping_health(health):
    host, client = health
    by_id = {m["syncId"]: m for m in client["mobs"]}
    for m in host["mobs"]:
        if not m["outOfGame"] or m["life"] <= 0:
            continue
        other = by_id.get(m["syncId"])
        if not other or (m["life"], m["maxLife"]) != (other["life"], other["maxLife"]):
            return False
    return True


def stable_registry(suite):
    # A late fallback rebuild can change every NetId without changing the generation.
    deadline = time.monotonic() + 15
    baseline = None
    consecutive = 0
    while time.monotonic() < deadline:
        health = suite.both("mobhealth")
        ids = active_registry(health, suite.both("mobs"))
        if ids and sleeping_health(health):
            require(baseline is None or ids == baseline, "registry IDs changed in live level")
            baseline = ids
            consecutive += 1
            if consecutive == 4:
                return ids
        else:
            consecutive = 0
        time.sleep(1)
    raise TimeoutError("registries, live enemy IDs or sleeping HP did not converge")


def cycle(suite, previous, number, gc_every, check_mobs=False, resume=False):
    before = suite.both("probe")
    require(all(offline(p) for p in before), "need idle title screens")
    initial = suite.both("sessionprobe")
    require(all(clean(s) for s in initial), "dirty session before connect")
    suite.run("continue" if resume else "newgame")
    start = play(suite)
    session = start[0]["session"]
    if not resume:
        require(session and session not in previous, "session id reused")
        previous.add(session)
    ids = stable_registry(suite) if check_mobs else None
    live = suite.both("sessionprobe")
    require(all(x["generation"] == y["generation"] + 1 for x, y in zip(live, initial)),
            "expected exactly one connection")
    end = restarted_ids = None
    if resume:
        host, client = suite.both("probe")
        require(paired(host, client) and not host["foreign"] and client["foreign"],
                "lost host profile ownership after Continue")
    else:
        require(all("localDowned=1" in s for s in suite.both("die")), "death not converted")
        suite.wait(lambda *pair: all(p["downed"] or not p["level"] for p in pair),
                   "both down or loading")
        end = play(suite)
        require(all(p["session"] == session and p["runSeed"] == start[0]["runSeed"]
                    and p["life"] == 100 for p in end), "restart changed session, seed or life")
        restarted_ids = stable_registry(suite) if check_mobs else None
    if number % 4 == 0:
        # A KICK must complete normal auto-return even when a second stop races it.
        require(suite.call(0, "sessionleave") == "OK", "host did not exit")
        time.sleep(.75)
        require(suite.call(1, "sessionleave") == "OK", "client did not exit")
    else:
        require(suite.both("sessionleave") == ("OK", "OK"), "return to title failed")
    suite.wait(lambda *pair: all(offline(p) for p in pair), "return to title")
    time.sleep(1)
    collect = gc_every > 0 and number % gc_every == 0
    after = suite.both("sessiongc" if collect else "sessionprobe")
    require(all(clean(s) for s in after), "session survived disconnect")
    if collect:
        require(all(x["menus"] == x["activeMenus"] == 1 and x["retired"] == 0 for x in after),
                "retired session or title menu survived GC")
    return dict(session=session, seed=start[0]["gameSeed" if resume else "runSeed"], live=live, after=after, gc=collect,
                start=start, restart=end, mobIds=ids, restartMobIds=restarted_ids)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mutate", action="store_true", required=True)
    parser.add_argument("--check-mobs", action="store_true", help="require stable, nonempty enemy IDs")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--resume", action="store_true", help="repeat Continue without killing players")
    mode.add_argument("--watchdog-only", action="store_true",
                      help="test silent TCP peer and rejoin without starting a run")
    parser.add_argument("--cycles", type=int, default=20)
    parser.add_argument("--gc-every", type=int, default=5)
    parser.add_argument("--http", nargs=2, type=int, default=[8790, 8791])
    parser.add_argument("--port", type=int, default=19374)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if args.cycles < 1 or args.gc_every < 0 or not 1024 <= args.port <= 65535:
        parser.error("invalid cycle count, GC interval or port")
    args.report.mkdir(parents=True, exist_ok=False)
    peers = [Peer(n) for n in args.http]
    seen = set()
    with ThreadPoolExecutor(max_workers=2) as pool:
        if args.watchdog_only:
            result = dict(ok=False, events=[])
            suite = Suite(peers, SimpleNamespace(timeout=110, port=args.port, mutate=args.mutate),
                          pool, result["events"])
            try:
                result.update(watchdog(suite))
                result["ok"] = True
                print("Rejoined original host after", result["timeoutSeconds"], "seconds")
            except Exception as ex:
                result["error"] = str(ex)
                raise
            finally:
                (args.report / "watchdog.json").write_text(
                    json.dumps(result, ensure_ascii=False, indent=2), encoding="utf8")
            return
        for i in range(1, args.cycles + 1):
            events = []
            suite = Suite(peers, SimpleNamespace(timeout=200, port=args.port, mutate=args.mutate), pool, events)
            row = dict(cycle=i, ok=False)
            started = time.monotonic()
            try:
                row.update(cycle(suite, seen, i, args.gc_every, args.check_mobs, args.resume))
                row["ok"] = True
            except Exception as ex:
                row["error"] = str(ex)
                raise
            finally:
                row["seconds"] = round(time.monotonic() - started, 2)
                detail = events if not row["ok"] else [e for e in events if e["command"] in
                         ("die", "menu newgame", "sessionleave", "sessionprobe", "sessiongc")]
                (args.report / f"{i:03}.json").write_text(json.dumps(dict(row, events=detail),
                    ensure_ascii=False, indent=2), encoding="utf8")
                print(i, row["ok"], row["seconds"], [(s["retired"], s["menus"], s["memory"] // 1048576)
                                                      for s in row.get("after", ())], flush=True)


if __name__ == "__main__":
    main()
