"""Run two-peer co-op checks against local game processes. Python 3.10+, no packages."""
import argparse
import http.client
import json
import os
from pathlib import Path
import sys
import tempfile
import time
import uuid
from concurrent.futures import ThreadPoolExecutor


class Failure(Exception):
    pass


def require(ok, message):
    if not ok:
        raise Failure(message)


class Peer:
    def __init__(self, port, pid=None, directory=None):
        self.port = port
        self.pid = pid
        self.directory = directory or Path(tempfile.gettempdir()) / "dcmm_test"

    def request(self, command, timeout):
        key = uuid.uuid4().hex
        packet = json.dumps(dict(id=key, pid=self.pid, command=command,
                                 expiresAtMs=int((time.time() + timeout) * 1000)))
        if self.port is None:
            result = self._file(packet, key, timeout)
        else:
            conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=timeout)
            try:
                conn.request("POST", "/api/test/run", packet, {"Content-Type": "application/json"})
                response = conn.getresponse()
                body = response.read()
                require(response.status == 200, f"HTTP {response.status}: {body[:240]!r}")
                result = json.loads(body)
            finally:
                conn.close()
        require(result.get("id") == key, "stale or unrelated response")
        require(result.get("ok") is True, f"{command}: {result.get('error')}")
        return result["data"]

    def _file(self, packet, key, timeout):
        path = self.directory / f"pid{self.pid}.cmd"
        temp = path.with_suffix(f".{key}.tmp")
        reply = path.with_suffix(".out")
        self.directory.mkdir(exist_ok=True, parents=True)
        temp.write_text(packet, encoding="utf-8")
        try:
            # Publish a complete file only if no command is pending. Never replace another caller.
            if os.name == "nt":
                temp.rename(path)
            else:
                os.link(temp, path)
        finally:
            temp.unlink(missing_ok=True)
        until = time.monotonic() + timeout
        while time.monotonic() < until:
            try:
                answer = json.loads(reply.read_text(encoding="utf-8-sig"))
                if isinstance(answer, dict) and answer.get("id") == key:
                    return answer
            except (FileNotFoundError, PermissionError, json.JSONDecodeError):
                pass
            time.sleep(.04)
        raise Failure(f"no reply from pid{self.pid} within {timeout:.1f}s")


def paired(a, b):
    keys = ("session", "run", "runSeed", "level", "mapSeed")
    return (a["role"] == "Host" and b["role"] == "Client" and
            a["player"] > 0 and b["player"] > 0 and a["player"] != b["player"] and
            a["session"] and a["level"] and a["runSeed"] and a["run"] and
            all(a[k] is not None and a[k] == b[k] for k in keys) and
            a["branch"] == b["branch"] and
            all(p["connected"] and p["inRun"] and p["phase"] == "Playing" and
                p["life"] is not None for p in (a, b)))


class Suite:
    def __init__(self, peers, args, pool, log):
        self.peers, self.args, self.pool, self.log = peers, args, pool, log
        self.deadline = time.monotonic() + args.timeout

    def call(self, index, command):
        left = self.deadline - time.monotonic()
        require(left > 0, f"timeout before {command}")
        started = time.monotonic()
        event = dict(peer=("host", "client")[index], command=command)
        try:
            result = self.peers[index].request(command, min(left, 40))
            event["data"] = result
            return result
        except Exception as exc:
            event["error"] = str(exc)
            raise Failure(f"{event['peer']} {command}: {exc}") from exc
        finally:
            event["ms"] = round(1000 * (time.monotonic() - started))
            self.log.append(event)

    def both(self, command):
        futures = [self.pool.submit(self.call, i, command) for i in range(2)]
        return tuple(f.result() for f in futures)

    def wait(self, condition, why, command="probe"):
        while time.monotonic() < self.deadline:
            result = self.both(command)
            if condition(*result):
                return result
            time.sleep(.25)
        raise Failure(f"timeout waiting for {why}")

    def check_world(self):
        a, b = self.wait(paired, "same session, run, level, branch and seeds")
        return self.wait(lambda x, y: paired(x, y) and x["session"] == a["session"] and
                         x["run"] == a["run"] and x["frame"] > a["frame"] and y["frame"] > b["frame"],
                         "both game loops to advance")

    def run(self, case):
        h, c = self.both("probe")
        require(h["pid"] != c["pid"], "both endpoints refer to one process")
        for peer, state in zip(self.peers, (h, c)):
            peer.pid = state["pid"]
        require(all(h[k] == c[k] for k in ("protocol", "channel", "version")), "incompatible builds")
        if case == "inspect":
            for name, p in zip(("host", "client"), (h, c)):
                print(name, json.dumps(p, ensure_ascii=False))
            return
        if case not in ("smoke", "perf"):
            require(self.args.mutate, "use --mutate only for disposable beta runs")
            require(h["channel"] == "beta" and h["slot"] != c["slot"] and
                    all(str(p["slot"]) == p["pinnedSlot"] and p["slot"] == p["activeSlot"]
                        and 0 <= p["slot"] <= 5 for p in (h, c)),
                    "need beta builds and different DCCM_SAVE_SLOT values (0..5)")
        if case == "newgame":
            require(all(p["title"] and not p["inRun"] and p["role"] == "None" for p in (h, c)),
                    "need two idle title screens")
            self.call(0, f"menu host {self.args.port}")
            self.wait(lambda a, b: a["role"] == "Host" and a["listening"] == self.args.port, "listener")
            self.call(1, f"menu join {self.args.port}")
            self.wait(lambda a, b: a["connected"] and b["connected"] and b["role"] == "Client", "connection")
            self.both("menu ready")
            self.wait(lambda a, b: a["allReady"] and b["ready"], "lobby ready")
            self.call(0, "menu newgame")
        before = self.check_world()
        if case in ("smoke", "newgame"):
            return
        if case == "perf":
            self.both("perf start 5")
            self.wait(lambda a, b: all("p95=" in r and "p99=" in r for r in (a, b)), "frame reports", "perf report")
        elif case == "exit":
            exits = self.both("exitmap")
            choices = [{(e["x"], e["y"], e["dest"]) for e in items if e["dest"]} for items in exits]
            matching = sorted(e for e in choices[0] & choices[1] if e[2] != before[0]["level"])
            require(matching, "no common unlocked exit")
            x, y, dest = matching[0]
            self.both(f"exit {x} {y}")
            self.wait(lambda a, b: paired(a, b) and a["level"] == dest, f"arrival in {dest}")
        elif case == "mob":
            self.mob()
        elif case.startswith("revive-"):
            self.revive(before, 0 if case == "revive-host" else 1)
        after = self.check_world()
        for key in ("session", "run", "runSeed") + (() if case == "exit" else ("level", "branch", "mapSeed")):
            require(before[0][key] == after[0][key], f"unexpected change of {key}")

    def revive(self, states, victim):
        helper = 1 - victim
        target, sender = states[victim], states[helper]
        flasks = sender["revival"]["flasks"]
        require(all(not s["downed"] and s["life"] > 0 for s in states), "both must be alive")
        require(flasks and flasks > 0 and not target["immortal"], "need flask and mortal target")
        self.call(helper, f"tp {target['cx']} {target['cy']}")
        self.wait(lambda a, b: paired(a, b) and abs(a["cx"]-b["cx"]) <= 1 and abs(a["cy"]-b["cy"]) <= 1,
                  "players in reach")
        self.call(victim, "die")
        self.wait(lambda *p: p[victim]["downed"] and p[helper]["revival"]["nearest"] == target["player"],
                  "downed body visible and in range")
        self.call(helper, "holdrevive")
        self.wait(lambda *p: paired(*p) and not p[victim]["downed"] and p[victim]["life"] > 0 and
                  target["player"] not in p[helper]["revival"]["remote"] and
                  p[helper]["revival"]["flasks"] == flasks-1, "revival and exactly one spent flask")

    def mob(self):
        health = self.both("mobhealth")
        generation = health[0]["generation"]
        require(generation > 0 and all(p["generation"] == generation and not p["quiesced"] for p in health),
                "mob registries not ready")
        live = [{(m["syncId"], m["type"]) for m in p["mobs"] if m["syncId"] > 0 and
                 m["life"] > 0 and not m["destroyed"] and not m["boss"]} for p in health]
        shared = sorted(live[0] & live[1])
        require(shared, "no shared living non-boss mob")
        ident = shared[0][0]
        self.call(0, f"killmob {ident}")
        self.wait(lambda a, b: a == b == f"{generation}:dead", "confirmed death on both peers", f"deathcheck {ident}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("case", nargs="?", default="inspect",
                        choices=["inspect", "smoke", "newgame", "mob", "revive-host", "revive-client", "exit", "perf"])
    transport = parser.add_mutually_exclusive_group()
    transport.add_argument("--pids", type=int, nargs=2, metavar=("HOST", "CLIENT"))
    transport.add_argument("--http", type=int, nargs=2, default=(8790, 8791), metavar=("HOST", "CLIENT"))
    parser.add_argument("--port", type=int, default=1234)
    parser.add_argument("--timeout", type=float, default=90)
    parser.add_argument("--mutate", action="store_true", help="allow gameplay changes in dedicated beta slots")
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    ids = args.pids or args.http
    if min(ids) <= 0 or ids[0] == ids[1] or not 1024 <= args.port <= 65535 or not 0 < args.timeout <= 600:
        parser.error("need distinct positive endpoints, port 1024..65535, timeout 0..600 seconds")
    peers = [Peer(None, pid) for pid in ids] if args.pids else [Peer(port) for port in ids]
    path = args.report or Path("logs") / f"playtest-{args.case}-{time.time_ns()}.json"
    report = dict(case=args.case, ok=False, events=[])
    with ThreadPoolExecutor(max_workers=2) as pool:
        suite = Suite(peers, args, pool, report["events"])
        try:
            suite.run(args.case)
            report["ok"] = True
        except Exception as exc:
            report["error"] = str(exc)
            print(exc, file=sys.stderr)
            suite.deadline = time.monotonic() + 3
            try:
                suite.both("trace")
            except Failure:
                pass
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print("PASS" if report["ok"] else "FAIL", args.case, path)
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
