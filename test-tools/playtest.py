"""Run two-peer co-op checks against local game processes. Python 3.10+, no packages."""
import argparse
import http.client
import json
import os
import re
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


def downed_heads_match(players, inputs, actions):
    for i, player in enumerate(players):
        heads = [h for h in inputs[i]["heads"] if not (h["destroyed"] or h["skill"] or h["forCinematic"])]
        if len(heads) != int(player["downed"]):
            return False
        if not player["downed"]:
            continue
        local = actions[i]["local"]
        peer = next((g["action"] for g in actions[1-i]["remote"] if g["id"] == player["player"]), None)
        # Local sprite anchor is the floor, the network sample uses the centre.
        if not local or not peer or peer["kind"] != "Homunculus" or peer["parts"] != 18 or \
                abs(local["x"] - peer["x"]) > 12 or abs(local["y"] - peer["y"]) > 16:
            return False
    return True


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


def check_menu_bounds(snapshot):
    labels = snapshot["menu"]
    require(labels, "menu was not rendered")
    viewport = snapshot.get("viewport") or snapshot
    for label in labels:
        require(0 <= label["x"] < label["x"] + label["w"] <= viewport["width"] and
                0 <= label["y"] < label["y"] + label["h"] <= viewport["height"],
                "text outside viewport")
    ordered = sorted(labels, key=lambda item: item["y"])
    for i, a in enumerate(ordered):
        for b in ordered[i + 1:]:
            if b["y"] >= a["y"] + a["h"] - .25:
                break
            require(a["x"] + a["w"] <= b["x"] or b["x"] + b["w"] <= a["x"],
                    "overlapping menu labels")


def check_text_metrics(snapshot):
    scale = snapshot["layout"]
    labels = snapshot["menu"]
    viewport = snapshot.get("viewport") or snapshot
    require(scale > 0 and labels and len(labels) >= 6, "multiplayer hub was not rendered")
    check_menu_bounds(snapshot)
    if all(t.get("face") == "Segoe UI" for t in labels):
        # System text is cropped to the ink bounds. Check the em size and
        # the visible glyphs separately instead of comparing to atlas padding.
        size = max(t["size"] for t in labels)
        if viewport.get("page") == "Hub":
            scale = min(scale, (viewport["height"] - 30) / 548, (viewport["width"] - 32) / 800)
            require(len(labels) == 10, "incomplete co-op hub")
            require(abs(labels[0]["size"] - min(72, max(13, 39 * scale))) <= 1, "unexpected hub title size")
            for button in labels[2:-2:2]:
                require(abs(button["size"] - min(72, max(13, 31 * scale))) <= 1, "unexpected action size")
        else:
            require(abs(size - min(72, max(13, 30 * scale))) <= 1, "unexpected button font size")
        require(.5 * size <= max(t["renderedHeight"] for t in labels) <= 1.3 * size,
                "unexpected system glyph height")
    else:
        require(abs(max(t["renderedHeight"] for t in labels) / scale - 33.48) < 1,
                "unexpected button height relative to its panel")


def lobby_heads_match(previews, profiles, catalog):
    if len(previews) != len(profiles):
        return False
    for preview, owner in zip(previews, profiles):
        name = owner["head"]
        if preview["id"] != name or not preview["attached"] or preview["parts"] != catalog[name]["parts"]:
            return False
        if name == "BaseFlame" and (not preview["active"] or not preview["additive"] or
                                    preview["effects"] != catalog[name]["effects"] or not preview["eye"]):
            return False
    return True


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
            mixed = case == "newgame" and getattr(self.args, "mixed_progress", False)
            if case == "continue" or mixed:
                original = self.both("progress")
            if mixed:
                require(set(original[0]["permanent"]) != set(original[1]["permanent"]) and
                        original[0]["unlockedCount"] != original[1]["unlockedCount"],
                        "need profiles with different permanent runes and unlocked item counts")
            if getattr(self.args, "loopback_steam", False):
                for i, command in enumerate(("menu hoststeam", "menu joinsteam")):
                    reply = self.call(i, command)
                    require("loopback Steam" in reply and reply.startswith("OK"), f"{command}: {reply}")
            else:
                self.call(0, f"menu host {self.args.port}")
                self.wait(lambda a, b: a["role"] == "Host" and a["listening"] == self.args.port, "listener")
                self.call(1, f"menu join {self.args.port}")
            self.wait(lambda a, b: a["connected"] and b["connected"] and b["role"] == "Client", "connection")
            if mixed:
                catalog = {item["id"]: item for item in self.call(0, "headlist")}
                self.wait(lambda a, b: all(lobby_heads_match(p["heads"], original, catalog) for p in (a, b)),
                          "both lobby previews to match the selected saves", "textprobe")
            self.both("menu ready")
            self.wait(lambda a, b: a["allReady"] and b["ready"], "lobby ready")
            self.call(0, f"menu {case}")
        if case == "rune-elite-solo":
            require(h["connected"] and c["connected"] and h["role"] == "Host" and c["role"] == "Client"
                    and h["session"] == c["session"] and h["level"] == c["level"] == "PrisonCourtyard",
                    "need a paired run in PrisonCourtyard")
            def split(host, guest):
                return "sub=0 " in host and "sub=1 " in guest and "hostAbsent=1 " in guest
            self.wait(split, "guest alone in the shrine", "state")
            probe = self.call(1, "runeprobe")
            require(len(probe["elites"]) == 1 and probe["elites"][0]["id"] == -1 and
                    "LadderKey" in probe["elites"][0]["loot"] and not probe["drops"] and
                    self.call(1, "mobs").splitlines()[0] == "count=1", "need only the unbound vine guardian")
            require(self.call(1, "realhit -1 50000").startswith("OK life"), "guardian hit failed")
            self.wait(lambda _, guest: not guest["elites"] and
                      sum(d["item"] == "LadderKey" for d in guest["drops"]) == 1,
                      "one vine rune after a local kill", "runeprobe")
            require(split(*self.both("state")), "host entered the room during the test")
            return
        before = self.check_world()
        if case == "newgame":
            require(before[0]["session"] and not before[1].get("foreign"),
                    "expected a newly launched run")
            if mixed:
                for side, (old, live) in enumerate(zip(original, self.both("progress"))):
                    require(live["live"] and not live["foreign"], "expected a personal profile")
                    for key in ("unlocked", "unlockedCount", "skins", "completed", "permanent"):
                        require(old[key] == live[key], f"player {side+1} changed personal {key}")
                    require(live["bossCells"] == original[0]["bossCells"], "wrong shared difficulty")
                self.wait(same_registry, "same mobs with mixed progress", "mobhealth")
                self.wait(lambda a, b: a == b and len(a) > 0, "same exits with mixed progress", "exitmap")
        if case == "continue":
            require(resumed(*before), "expected the host's saved world")
            host, client = self.both("progress")
            require(host["live"] and client["live"] and not host["foreign"] and client["foreign"],
                    "expected a live host profile and its foreign copy")
            require(original[0]["bossCells"] == host["bossCells"] == client["bossCells"],
                    "wrong resumed world difficulty")
            for saved, live in zip(original, (host, client)):
                for key in ("unlockedCount", "skins", "completed", "runs", "forge"):
                    require(saved[key] == live[key], f"wrong personal {key} on slot {live['slot']}")
                require(set(saved["unlocked"]) == set(live["unlocked"]), "wrong personal unlocks")
                require(set(saved["permanent"]) <= set(live["permanent"]), "lost personal runes")
            self.wait(lambda x, y: x == y and all(e.get("indexed", True) for e in x),
                      "same exits after Continue", "exitmap")
            if any(s["downed"] for s in before):
                self.wait(lambda a, b: downed_heads_match(before, [a, b], self.both("actionprobe")),
                          "one free head per downed player, visible to the partner", "inputprobe")
            self.wait(same_registry, "same mob registry after Continue", "mobhealth")
            return
        if case in ("smoke", "newgame"):
            return
        if case == "perf":
            self.both("perf start 5")
            self.wait(lambda a, b: all("p95=" in r and "p99=" in r for r in (a, b)), "frame reports", "perf report")
        elif case == "rift":
            self.rift(before)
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
                walking = self.call(first, command)
                if isinstance(walking, dict):
                    while walking["state"] != "at exit":
                        require(walking["active"], f"walk to {dest} stopped: {walking}")
                        time.sleep(.2)
                        walking = self.call(first, "bot status")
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
        elif case in ("vine-host-first", "vine-client-first"):
            self.vine_route(0 if case == "vine-host-first" else 1)
        elif case == "local-input":
            seats = self.both("localprobe")
            require([s["Seat"] for s in seats] == [0, 1] and
                    not any(s["_fault"] or s["_held"] for s in seats), "need two idle local seats")
            keys = {("KeyboardLeft", "KeyboardRight"): (68, 37),
                    ("KeyboardLeft", "Pad1"): (68, 4), ("Pad1", "Pad2"): (8, 4)}
            devices = tuple(s["device"] for s in seats)
            require(devices in keys, "unexpected local seat assignment")
            require(all(s["_width"] > 0 and s["_height"] > 0 for s in seats) and
                    any(seats[0][axis] != seats[1][axis] for axis in ("_x", "_y")), "overlaid windows")
            for i, code in enumerate(keys[devices]):
                require(self.call(i, f"localinput {code} 770") == "OK", "input rejected")
            self.wait(lambda a, b: a["right"] and not a["left"] and b["left"] and not b["right"],
                      "independent movement", "localprobe")
            self.wait(lambda a, b: not (a["_held"] or b["_held"]), "released controls", "localprobe")
            end = self.both("probe")
            require(end[0]["cx"] > before[0]["cx"] and end[1]["cx"] < before[1]["cx"],
                    "need an unobstructed platform and both players moving")
        elif case == "mob":
            self.mob()
        elif case in ("rune-elite-host", "rune-elite-client"):
            self.rune_elite(0 if case.endswith("-host") else 1)
        elif case == "runes":
            initial = [set(p["permanent"]) for p in self.both("progress")]
            rewards = ("LadderKey", "TeleportKey")
            require(all(known.isdisjoint(rewards) for known in initial),
                    "need two disposable profiles without LadderKey and TeleportKey")
            for index, rune in enumerate(rewards):
                require(self.call(index, f"testrune {rune}") is True, f"could not grant {rune}")
                expected = [known.union([rewards[i]]) if i <= index else known
                            for i, known in enumerate(initial)]
                self.wait(lambda *peers: [set(p["permanent"]) for p in peers] == expected,
                          f"only the earned runes after {rune}", "progress")
                time.sleep(2)
                require([set(p["permanent"]) for p in self.both("progress")] == expected,
                        f"shared a personal reward after {rune}")
        elif case == "head":
            self.head()
        elif case == "wipe-arboretum":
            self.wipe_arboretum(before)
            return
        elif case.startswith("revive-"):
            self.revive(before, 0 if case.endswith("-host") else 1, case.startswith("revive-guard-"),
                        case.startswith("revive-late-"))
        after = self.check_world()
        for key in ("session", "run", "runSeed") + (() if case == "exit" else ("level", "branch", "mapSeed")):
            require(before[0][key] == after[0][key], f"unexpected change of {key}")

    def wipe_arboretum(self, before):
        # Exercise native level loading, save purges and the all-down restart.
        # Stay at the entrance: a head here must never vote for an empty destination.
        def ready(level):
            self.wait(lambda a, b: paired(a, b) and a["level"] == level and
                      all(not p["downed"] and p["life"] > 0 for p in (a, b)),
                      f"both players alive in {level}")
            self.wait(lambda *s: all("cine=-" in line and "remotes=1" in line for line in s),
                      f"remote avatars in {level}", "state")

        require(before[0]["level"] == "PrisonStart", "start in Prisoners' Quarters")
        ready("PrisonStart")
        for level in ("T_Greenhouse", "Greenhouse"):
            responses = self.both(f"goalone {level}")
            require(all("OK leaving" in s for s in responses), str(responses))
            ready(level)
        for _ in range(2):
            saved = self.call(0, "testsave")
            require(saved is True, f"host save failed: {saved}")
            time.sleep(1)
            ready("Greenhouse")

        first = int(self.args.first == "client")
        self.call(first, "die")
        self.wait(lambda *p: p[first]["downed"] and not p[1-first]["downed"], "first death")
        time.sleep(3)
        self.call(1-first, "die")
        ready("PrisonStart")
        time.sleep(2)
        after = self.check_world()
        for old, new in zip(before, after):
            require(new["pid"] == old["pid"] and new["level"] == "PrisonStart" and
                    new["gameSeed"] == old["gameSeed"] and not new["downed"] and new["life"] > 0,
                    f"unexpected state after team wipe: {new}")

    def rift(self, before):
        parent = before[0]["level"]
        require(parent != "Challenge", "start in the parent biome")
        first = int(self.args.first == "client")
        lever = self.call(first, "find SecretLever")
        cells = re.findall(r"SecretLever cell=(\d+):(\d+) used=0", lever)
        require(len(cells) == 1, "need one unused secret lever")
        x, y = map(int, cells[0])
        self.wait(lambda *states: all("cine=-" in s for s in states), "end of cinematic", "state")
        self.call(first, f"tp {x} {y}")
        time.sleep(.6)
        require("SecretLever canBeActivated=1" in self.call(first, f"activate {x} {y}"),
                "failed to pull the lever")
        for dest in ("Challenge", parent):
            # Enter at each peer's actual portal, including when placement differs.
            pattern = re.compile(r"Portal cell=(\d+):(\d+) dest=" + re.escape(dest) + r" light=1")
            maps = self.wait(lambda *maps: all(len(pattern.findall(s)) == 1 for s in maps),
                             f"one open portal to {dest} on both peers", "find Portal")
            self.wait(lambda *states: all("cine=-" in s for s in states), "portal cinematic", "state")
            coords = [tuple(map(int, pattern.search(s).groups())) for s in maps]
            for side, (x, y) in enumerate(coords):
                self.call(side, f"tp {x} {y}")
            visible = re.compile(pattern.pattern + r" rootVisible=1")
            self.wait(lambda *maps: all(visible.search(s) for s in maps), "visible portals", "find Portal")
            time.sleep(.5)
            for side in (first, 1-first):
                x, y = coords[side]
                require("Portal canBeActivated=1" in self.call(side, f"activate {x} {y}"),
                        f"player {side+1} cannot enter {dest}")
                time.sleep(.4)
            self.wait(lambda a, b: paired(a, b) and a["level"] == dest, f"arrival in {dest}")
            time.sleep(1)
        self.deadline = min(self.deadline, time.monotonic()+4)
        self.wait(same_registry, "mob sync before the transition timeout", "mobhealth")

    def vine_route(self, first):
        """Walk from the approach to the plate and back. No teleport past a gate."""
        require(all(p["level"] == "PrisonCourtyard" and p["branch"] == 0 for p in self.both("probe")),
                "start on the Promenade outside the vine room")
        require(all("LadderKey" not in p["permanent"] for p in self.both("progress")), "need fresh profiles")
        require(all(isinstance(p, dict) and not p["_fault"] for p in self.both("localprobe")), "need local seats")
        doors = re.findall(r"zdoor type=ZDoor cell=(\d+):(\d+)", self.call(0, "inter"))
        require(len(doors) == 1, "need one vine entrance")
        x, y = map(int, doors[0])
        gate = f"TriggeredDoor cell={x-6:04}:{y:04}"
        require(f"PressurePlate cell={x-8:04}:{y:04}" in self.call(0, "find PressurePlate"),
                "expected a pressure plate before the gate")

        def opened(side):
            return any(gate in line and "closed=0" in line for line in self.call(side, "doors").splitlines())

        def hold(side, mask, duration, settle=.13):
            require(self.call(side, f"localhold {mask} {duration}") == "OK", "input failed")
            time.sleep(duration / 1000 + settle)

        def walk(side, target):
            for _ in range(6):
                dx = target - self.call(side, "probe")["cx"]
                if not dx:
                    return
                hold(side, 1 if dx < 0 else 2, min(2180, abs(dx) * 99))
            raise Failure(f"player {side+1} blocked on the way to {target}")

        if not opened(0) and not opened(1):
            self.both(f"tp {x-14} {y}")
            hold(1, 2, 1000, .6)
            # A long stride may clear the pressure surface. Stand on it.
            if not opened(1):
                walk(1, x-8)
            time.sleep(.8)
        require(opened(0) and opened(1), "plate did not raise both gates")
        for turn, side in enumerate((first, 1-first)):
            walk(side, x)
            hold(side, 1024, 250, 2)
            require("sub=1 " in self.call(side, "state") and
                    "EliteShrine cell=0052:0032" in self.call(side, "find EliteShrine"), "failed to enter shrine")
            walk(side, 52)
            time.sleep(4)
            if turn == 0:
                enemies = self.call(side, "runeprobe")["elites"]
                require(len(enemies) == 1 and "LadderKey" in enemies[0]["loot"], "no guardian")
                require(self.call(side, f"realhit {enemies[0]['id']} 50000").startswith("OK life"), "hit failed")
            loot = self.wait(lambda *p: not p[side]["elites"] and
                             any(d["item"] == "LadderKey" and not d["pickLocked"] for d in p[side]["drops"]),
                             "a personal vine rune", "runeprobe")[side]
            drops = [d for d in loot["drops"] if d["item"] == "LadderKey"]
            require(len(drops) == 1 and "LadderKey" not in self.call(side, "progress")["permanent"],
                    "duplicate drop or rune granted before pickup")
            walk(side, drops[0]["x"])
            hold(side, 1024, 270, .65)
            for _ in range(16):
                if "MajorItemFound" not in self.call(side, "state"):
                    break
                hold(side, 16, 150, .64)
            require("LadderKey" in self.call(side, "progress")["permanent"], "rune pickup failed")
            walk(side, 30)
            if "used=True" not in self.call(side, "find VineLadder"):
                hold(side, 1024, 215, 1.2)
            hold(side, 4, 2100)
            hold(side, 4, 1250)
            require(self.call(side, "probe")["cy"] == 20, "could not climb the vine")
            hold(side, 17, 470, .055)
            hold(side, 17, 435, .35)
            walk(side, 20)
            hold(side, 1024, 280, 2)
            require("sub=0 " in self.call(side, "state"), "could not leave shrine")
            walk(side, x-14)
            time.sleep(2)
            require(opened(0) and opened(1), "gate closed after returning to the main level")
            if turn == 0:
                require("LadderKey" not in self.call(1-side, "progress")["permanent"], "remote rune grant")

    def rune_elite(self, attacker):
        # Start beside the same awakened guardian in both games. Test the actual
        # hit, registry and death hooks, never the force-kill or grant commands.
        def guardians(probe):
            return {(m["id"], item): m for m in probe["elites"] if m["id"] > 0
                    for item in m["loot"] if item in ("LadderKey", "TeleportKey")}

        pair = self.wait(lambda a, b: len(guardians(a).keys() & guardians(b).keys()) == 1,
                         "one shared, registered rune guardian", "runeprobe")
        mob_id, rune = next(iter(guardians(pair[0]).keys() & guardians(pair[1]).keys()))
        mob = guardians(pair[attacker])[mob_id, rune]

        def count(probe):
            return sum(d["item"] == rune for d in probe["drops"])

        require(not any(map(count, pair)), f"{rune} already on ground")
        hit = self.call(attacker, f"realhit {mob_id} {max(9000, mob['maxLife'] * 10)}")
        require(hit.startswith("OK life"), f"hit failed: {hit}")
        self.wait(lambda *peers: all(count(p) == 1 and
                  not any(m["id"] == mob_id or rune in m["loot"] for m in p["elites"])
                  for p in peers), f"guardian gone and one {rune} on each side", "runeprobe")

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
                        choices=["inspect", "smoke", "newgame", "continue", "rift", "runes", "mob", "head", "text",
                                 "vine-host-first", "vine-client-first",
                                 "local-input", "rune-elite-host", "rune-elite-client", "rune-elite-solo",
                                 "revive-host", "revive-client", "revive-guard-host", "revive-guard-client",
                                 "revive-late-host", "revive-late-client", "wipe-arboretum", "exit", "perf"])
    transport = parser.add_mutually_exclusive_group()
    transport.add_argument("--pids", type=int, nargs=2, metavar=("HOST", "CLIENT"))
    transport.add_argument("--http", type=int, nargs=2, default=(8790, 8791), metavar=("HOST", "CLIENT"))
    parser.add_argument("--mixed-progress", action="store_true",
                        help="newgame: require different unlocks and verify shared difficulty, exits and mobs")
    parser.add_argument("--loopback-steam", action="store_true", help="newgame/continue via test Steam bridge")
    parser.add_argument("--port", type=int, default=1234)
    parser.add_argument("--dest", help="exit scenario only: choose a specific destination")
    parser.add_argument("--first", choices=["host", "client"], help="first peer to activate an exit, pull the rift lever or die in the Arboretum")
    parser.add_argument("--timeout", type=float, default=90)
    parser.add_argument("--mutate", action="store_true", help="allow gameplay changes in dedicated beta slots")
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    if args.mixed_progress and args.case != "newgame":
        parser.error("--mixed-progress requires newgame")
    if args.dest and args.case != "exit":
        parser.error("--dest requires exit")
    if args.first and args.case not in ("exit", "rift", "wipe-arboretum"):
        parser.error("--first requires exit, rift or wipe-arboretum")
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
