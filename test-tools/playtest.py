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


def resumed(a, b):
    # LoadSave bypasses the new-game descriptor. Require the game's seed and
    # an explicit foreign-user tag on the client, never just two matching menus.
    return (a.get("foreign") is False and b.get("foreign") is True and
            a.get("gameSeed") is not None and a["gameSeed"] == b.get("gameSeed") and
            all(p["phase"] in ("Lobby", "Playing") and
                all(p[k] is None for k in ("session", "run", "runSeed")) for p in (a, b)))


def paired(a, b):
    keys = ("session", "run", "runSeed")
    fresh = (a["session"] and a["runSeed"] and a["run"] and
             all(a[k] == b[k] for k in keys) and a["phase"] == b["phase"] == "Playing")
    return (a["role"] == "Host" and b["role"] == "Client" and
            a["player"] > 0 and b["player"] > 0 and a["player"] != b["player"] and
            (fresh or resumed(a, b)) and a["level"] and
            all(a[k] is not None and a[k] == b[k] for k in ("level", "mapSeed", "branch")) and
            all(p["connected"] and p["inRun"] and p["life"] is not None for p in (a, b)))


def same_registry(a, b):
    def signature(p):
        return sorted((m["syncId"], m["type"]) for m in p["mobs"])
    return (a["generation"] > 0 and a["generation"] == b["generation"] and
            all(not p["quiesced"] and p["trackedCount"] == len(p["mobs"]) and
                all(m["syncId"] > 0 for m in p["mobs"]) and
                len({m["syncId"] for m in p["mobs"]}) == p["trackedCount"] for p in (a, b)) and
            signature(a) == signature(b))


def check_text_metrics(snapshot):
    scale = snapshot["layout"]
    labels = snapshot["menu"]
    require(scale > 0 and labels and len(labels) >= 6, "multiplayer hub was not rendered")
    for label in labels:
        require(0 <= label["x"] < label["x"] + label["w"] <= snapshot["width"] and
                0 <= label["y"] < label["y"] + label["h"] <= snapshot["height"],
                "text outside viewport")
    ordered = sorted(labels, key=lambda item: item["y"])
    for i, a in enumerate(ordered):
        for b in ordered[i + 1:]:
            if b["y"] >= a["y"] + a["h"] - .25:
                break
            require(a["x"] + a["w"] <= b["x"] or b["x"] + b["w"] <= a["x"],
                    "overlapping hub labels")
    require(abs(max(t["renderedHeight"] for t in labels) / scale - 33.48) < 1,
            "unexpected button height relative to its panel")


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

    def preflight(self, case):
        h, c = self.both("probe")
        require(h["pid"] != c["pid"], "both endpoints refer to one process")
        for peer, state in zip(self.peers, (h, c)):
            peer.pid = state["pid"]
        require(all(h[k] == c[k] for k in ("protocol", "channel", "version")), "incompatible builds")
        if case not in ("inspect", "smoke", "perf"):
            require(self.args.mutate, "use --mutate only for disposable beta runs")
            require(h["channel"] == "beta" and h["slot"] != c["slot"] and
                    all(str(p["slot"]) == p["pinnedSlot"] and p["slot"] == p["activeSlot"]
                        and 0 <= p["slot"] <= 5 for p in (h, c)),
                    "need beta builds and different DCCM_SAVE_SLOT values (0..5)")
        return h, c

    def run(self, case):
        h, c = self.preflight(case)
        if case == "inspect":
            for name, p in zip(("host", "client"), (h, c)):
                print(name, json.dumps(p, ensure_ascii=False))
            return
        if case == "text":
            require(all(p["title"] and not p["inRun"] and p["role"] == "None" for p in (h, c)),
                    "need two idle title screens")
            require(self.both("testhub") == ("OK", "OK"), "cannot open multiplayer hub")
            first = self.wait(lambda a, b: a.get("menu") and b.get("menu"), "hub labels", "textprobe")
            time.sleep(.4)
            for old, state in zip(first, self.both("textprobe")):
                check_text_metrics(state)
                require([t["h"] for t in old["menu"]] == [t["h"] for t in state["menu"]],
                        "hub typography changed after opening")
            return
        if case in ("newgame", "continue"):
            require(all(p["title"] and not p["inRun"] and p["role"] == "None" for p in (h, c)),
                    "need two idle title screens")
            if case == "continue":
                original = self.both("progress")
            if getattr(self.args, "loopback_steam", False):
                for i, command in enumerate(("menu hoststeam", "menu joinsteam")):
                    reply = self.call(i, command)
                    require("loopback Steam" in reply and reply.startswith("OK"), f"{command}: {reply}")
            else:
                self.call(0, f"menu host {self.args.port}")
                self.wait(lambda a, b: a["role"] == "Host" and a["listening"] == self.args.port, "listener")
                self.call(1, f"menu join {self.args.port}")
            self.wait(lambda a, b: a["connected"] and b["connected"] and b["role"] == "Client", "connection")
            self.both("menu ready")
            self.wait(lambda a, b: a["allReady"] and b["ready"], "lobby ready")
            self.call(0, f"menu {case}")
        before = self.check_world()
        if case == "newgame":
            require(before[0]["session"] and not before[1].get("foreign"),
                    "expected a newly launched run")
        if case == "continue":
            require(resumed(*before), "expected the host's saved world")
            host, client = self.both("progress")
            require(host["live"] and client["live"] and not host["foreign"] and client["foreign"],
                    "expected a live host profile and its foreign copy")
            for key in ("unlocked", "unlockedCount", "skins", "completed", "runs", "bossCells"):
                require(original[0][key] == host[key] == client[key], f"wrong resumed {key}")
            require(set(original[0]["permanent"]) <= set(host["permanent"]) <= set(client["permanent"]),
                    "missing host unlocks after Continue")
            self.wait(lambda x, y: x == y and all(e.get("indexed", True) for e in x),
                      "same exits after Continue", "exitmap")
            self.wait(same_registry, "same mob registry after Continue", "mobhealth")
            return
        if case in ("smoke", "newgame"):
            return
        if case == "perf":
            self.both("perf start 5")
            self.wait(lambda a, b: all("p95=" in r and "p99=" in r for r in (a, b)), "frame reports", "perf report")
        elif case == "exit":
            exits = self.wait(lambda *maps: all(
                any(e["dest"] for e in items) and
                all(e.get("indexed", True) for e in items if e["dest"])
                for items in maps), "open doors indexed by ExitSync", "exitmap")
            choices = [{(e["x"], e["y"], e["dest"]) for e in items if e["dest"]} for items in exits]
            matching = sorted(e for e in choices[0] & choices[1] if e[2] != before[0]["level"])
            if self.args.dest:
                matching = [e for e in matching if e[2] == self.args.dest]
            require(matching, "no common unlocked exit")
            x, y, dest = matching[0]
            command = f"exit {x} {y}"
            if self.args.first:
                first = int(self.args.first == "client")
                self.call(first, command)
                time.sleep(2.5)
                ui = self.both("exitui")[first]
                require(all(p["level"] == before[0]["level"] for p in self.both("probe")),
                        "transition started before second activation")
                # Only the first line is the active selection. Later lines include
                # counters for other doors that were previously on screen.
                selection = ui.partition("\n")[0].split()
                require(f"door={x}:{y}" in selection and "inside=1" in selection,
                        f"first player left the exit circle or lost the door: {ui}")
                require("pressed=1" in selection, f"first player lost readiness inside the exit: {ui}")
                self.call(1-first, command)
            else:
                self.both(command)
            self.wait(lambda a, b: paired(a, b) and a["level"] == dest, f"arrival in {dest}")
        elif case == "mob":
            self.mob()
        elif case == "runes":
            initial = [set(p["permanent"]) for p in self.both("progress")]
            rewards = ("LadderKey", "TeleportKey")
            require(all(known.isdisjoint(rewards) for known in initial),
                    "need two disposable profiles without LadderKey and TeleportKey")
            for index, rune in enumerate(rewards):
                require(self.call(index, f"testrune {rune}") is True, f"could not grant {rune}")
                expected = [known.union(rewards[:index+1]) for known in initial]
                self.wait(lambda *peers: [set(p["permanent"]) for p in peers] == expected,
                          f"only the earned runes after {rune}", "progress")
        elif case == "head":
            self.head()
        elif case.startswith("revive-"):
            self.revive(before, 0 if case.endswith("-host") else 1, case.startswith("revive-guard-"),
                        case.startswith("revive-late-"))
        after = self.check_world()
        for key in ("session", "run", "runSeed") + (() if case == "exit" else ("level", "branch", "mapSeed")):
            require(before[0][key] == after[0][key], f"unexpected change of {key}")

    def revive(self, states, victim, guard=False, late=False):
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
        if guard:
            self.call(helper, "holdrevive")
            self.wait(lambda *p: p[helper]["revival"]["holding"] == target["player"], "hold started")
            self.call(helper, f"tp {target['cx']+5} {target['cy']}")
            self.wait(lambda *p: p[helper]["revival"]["nearest"] is None and
                      not p[helper]["revival"]["holding"], "hold cancelled after leaving")
            time.sleep(.8)
            cancelled = self.both("probe")
            require(cancelled[victim]["downed"] and cancelled[helper]["revival"]["flasks"] == flasks,
                    "interrupted hold spent a charge or revived the player")
            self.call(helper, f"tp {target['cx']} {target['cy']}")
            self.wait(lambda *p: p[helper]["revival"]["nearest"] == target["player"], "back in reach")
            self.call(victim, "droprevive")
            self.call(helper, "holdrevive")
            self.wait(lambda *p: p[helper]["revival"]["pending"] == target["player"] and
                      p[helper]["revival"]["flasks"] == flasks-1, "one reserved charge")
            self.wait(lambda *p: not p[helper]["revival"]["pending"] and p[victim]["downed"] and
                      p[helper]["revival"]["flasks"] == flasks, "timeout returned the charge")
        if late:
            require(self.call(helper, "delayrevive") == "OK", "cannot delay revive receipt")
        self.call(helper, "holdrevive")
        if late:
            self.wait(lambda *p: p[helper]["revival"]["pending"] == target["player"] and
                      p[helper]["revival"]["flasks"] == flasks-1 and not p[victim]["downed"],
                      "helper waiting for delayed receipt")
            self.wait(lambda *p: not p[helper]["revival"]["pending"] and
                      p[helper]["revival"]["flasks"] == flasks, "temporary refund")
        self.wait(lambda *p: paired(*p) and not p[victim]["downed"] and p[victim]["life"] > 0 and
                  target["player"] not in p[helper]["revival"]["remote"] and
                  not p[helper]["revival"].get("pending") and
                  p[helper]["revival"]["flasks"] == flasks-1, "revival and exactly one spent flask")

    def head(self):
        catalogs = [{row["id"]: row for row in rows} for rows in self.both("headlist")]
        require(catalogs[0] == catalogs[1] and "BaseFlame" in catalogs[0], "incompatible head catalogs")
        initial = self.both("headprobe")
        require(all(len(p["peers"]) == 1 for p in initial), "need two players together")
        original = [p["local"] or "BaseFlame" for p in initial]

        def matches(snapshot, side, name):
            if len(snapshot["peers"]) != 1:
                return False
            peer = snapshot["peers"][0]
            spec = catalogs[side][name]
            return (snapshot["local"] == initial[side]["local"] and
                    peer["requested"] == peer["applied"] == name and
                    peer["effects"] == spec["effects"] and peer["custom"] == bool(spec["parts"]) and
                    all(peer[k] for k in ("visible", "attached", "fxAtlas", "position", "normal", "additive"))
                    and (not spec["effects"] or peer["active"] > 0)
                    and (name != "BaseFlame" or (peer["eye"] and peer["normalAlpha"] > .01)))

        try:
            names = [name for name in catalogs[0] if name != "BaseFlame"]
            for left, right in [*zip(names, reversed(names)), ("BaseFlame", "BaseFlame")]:
                self.call(0, f"sendhead {left}")
                self.call(1, f"sendhead {right}")
                self.wait(lambda a, b: matches(a, 0, right) and matches(b, 1, left),
                          f"remote heads {left}/{right}", "headprobe")
            for i, cycle in enumerate(self.both("headcycle")):
                hidden = cycle["hidden"]["peers"][0]
                require(not hidden["normal"] and not hidden["additive"], "particles stayed visible")
                require(matches(cycle["restored"], i, "BaseFlame") and
                        cycle["restored"]["peers"][0]["color"] == cycle["before"]["peers"][0]["color"],
                        "head visibility or color not restored")
        finally:
            # Restore both advertised cosmetics even after the scenario deadline.
            restore = [self.pool.submit(peer.request, f"sendhead {name}", 3)
                       for peer, name in zip(self.peers, original)]
            for result in restore:
                result.result()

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
        # The host's tombstone expires independently of the client's wake-up.
        # Remember actual confirmation, never treating absence or zero HP as death.
        host_dead = approached = False
        while time.monotonic() < self.deadline:
            host, client = self.both(f"deathcheck {ident}")
            require(all(s.startswith(f"{generation}:") for s in (host, client)), "mob generation changed")
            host_dead |= host == f"{generation}:dead"
            if host_dead and client == f"{generation}:dead":
                return
            if host_dead and not approached and client == f"{generation}:deferred":
                target = next(m for m in health[1]["mobs"] if m["syncId"] == ident)
                self.call(1, f"tp {int(target['x']/24)} {int(target['y']/24)-1}")
                approached = True
            time.sleep(.25)
        raise Failure("timeout waiting for confirmed death on both peers")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("case", nargs="?", default="inspect",
                        choices=["inspect", "smoke", "newgame", "continue", "runes", "mob", "head", "text",
                                 "revive-host", "revive-client", "revive-guard-host", "revive-guard-client",
                                 "revive-late-host", "revive-late-client", "exit", "perf"])
    transport = parser.add_mutually_exclusive_group()
    transport.add_argument("--pids", type=int, nargs=2, metavar=("HOST", "CLIENT"))
    transport.add_argument("--http", type=int, nargs=2, default=(8790, 8791), metavar=("HOST", "CLIENT"))
    parser.add_argument("--loopback-steam", action="store_true", help="newgame/continue via test Steam bridge")
    parser.add_argument("--port", type=int, default=1234)
    parser.add_argument("--dest", help="exit scenario only: choose a specific destination")
    parser.add_argument("--first", choices=["host", "client"], help="activate one side 2.5 s earlier")
    parser.add_argument("--timeout", type=float, default=90)
    parser.add_argument("--mutate", action="store_true", help="allow gameplay changes in dedicated beta slots")
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    if args.case != "exit" and (args.dest or args.first):
        parser.error("--dest and --first require exit")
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
