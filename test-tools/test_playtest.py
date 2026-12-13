"""Exercise the runner with two deterministic peers, without launching the game."""
import json
import tempfile
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from types import SimpleNamespace
from playtest import Failure, Peer, Suite, paired


class World:
    def __init__(self):
        self.commands = []
        self.dead = False
        self.players = [
            dict(pid=100+i, player=i+1, role=role, slot=i, activeSlot=i, pinnedSlot=str(i),
                 frame=1, protocol=27, channel="beta", version="v", connected=True,
                 session="s", run=9, runSeed=234, level="Prison", mapSeed=55, branch=0,
                 cx=5, cy=1, immortal=False, life=100, downed=False, phase="Playing",
                 inRun=True, revival=dict(nearest=None, remote=[], flasks=2))
            for i, role in enumerate(("Host", "Client"))]

    def execute(self, i, cmd):
        me, other = self.players[i], self.players[1-i]
        self.commands.append((i, cmd))
        if cmd == "probe":
            me["frame"] += 1
            return json.loads(json.dumps(me))
        if cmd == "die":
            me.update(life=0, downed=True)
            other["revival"].update(nearest=me["player"], remote=[me["player"]])
        elif cmd == "holdrevive":
            other.update(life=10, downed=False)
            me["revival"].update(nearest=None, remote=[], flasks=1)
        elif cmd == "exitmap":
            return [dict(x=2, y=3, dest="Next")]
        elif cmd == "exit 2 3":
            me.update(level="Next", mapSeed=60)
        elif cmd == "mobhealth":
            return dict(generation=11, quiesced=False,
                        mobs=[dict(syncId=8, type="Bat", life=10, boss=False, destroyed=False)])
        elif cmd == "killmob 8" and i == 0:
            self.dead = True
        elif cmd == "deathcheck 8" and self.dead:
            return "11:dead"
        elif cmd == "perf report":
            return "frames=100 p95=16 p99=22"
        elif cmd.startswith("menu host "):
            me.update(role="Host", listening=1234)
        elif cmd.startswith("menu join "):
            me.update(role="Client", connected=True)
            other["connected"] = True
        elif cmd == "menu ready":
            me.update(ready=True, allReady=True)
        elif cmd == "menu newgame":
            for p in self.players:
                p.update(inRun=True, phase="Playing")
        elif not cmd.startswith(("perf start", "tp ")):
            raise Failure(cmd)
        return "OK"


class RunnerTests(unittest.TestCase):
    def setUp(self):
        self.world = World()
        self.pool = ThreadPoolExecutor(max_workers=2)
        self.addCleanup(self.pool.shutdown)
        peers = [SimpleNamespace(request=lambda cmd, timeout, i=i: self.world.execute(i, cmd))
                 for i in range(2)]
        self.suite = Suite(peers, SimpleNamespace(timeout=3, port=1234, mutate=True), self.pool, [])

    def test_full_scenario_sequence(self):
        for p in self.world.players:
            p.update(title=True, inRun=False, connected=False, role="None")
        for case in ("inspect", "newgame", "smoke", "mob", "revive-client", "revive-host", "exit", "perf"):
            with self.subTest(case=case):
                self.suite.run(case)
        self.assertIn((0, "holdrevive"), self.world.commands)
        self.assertIn((1, "holdrevive"), self.world.commands)
        self.assertNotIn((1, "killmob 8"), self.world.commands)

    def test_refuses_mismatches(self):
        a, b = self.world.players
        for key in ("session", "run", "runSeed", "level", "mapSeed", "branch", "phase", "connected"):
            with self.subTest(key=key):
                self.assertFalse(paired(a, b | {key: None}))

    def test_same_slot_never_mutates(self):
        self.world.players[1].update(slot=0, pinnedSlot="0")
        with self.assertRaisesRegex(Failure, "DCCM_SAVE_SLOT"):
            self.suite.run("revive-host")
        self.assertEqual({"probe"}, {cmd for _, cmd in self.world.commands})

    def test_mutations_are_opt_in(self):
        self.suite.args.mutate = False
        with self.assertRaisesRegex(Failure, "mutate"):
            self.suite.run("exit")
        self.assertEqual({"probe"}, {cmd for _, cmd in self.world.commands})

    def test_one_sided_success_is_a_failure(self):
        self.suite.peers[1].request = lambda cmd, timeout: (
            "OK" if cmd == "exit 2 3" else self.world.execute(1, cmd))
        self.suite.deadline = time.monotonic() + .2
        with self.assertRaisesRegex(Failure, "arrival"):
            self.suite.run("exit")

    def test_file_peer_ignores_old_responses(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root)
            (path / "pid101.out").write_text('{"ok":true,"id":"old","data":"stale"}')
            answer = self.pool.submit(Peer(None, 101, path).request, "probe", 2)
            cmd = path / "pid101.cmd"
            until = time.monotonic() + 1
            while not cmd.exists() and time.monotonic() < until:
                time.sleep(.01)
            request = json.loads(cmd.read_text())
            self.assertEqual(101, request["pid"])
            self.assertGreater(request["expiresAtMs"], time.time()*1000)
            (path / "pid101.out").write_text(json.dumps(dict(id=request["id"], ok=True, data="fresh")))
            self.assertEqual("fresh", answer.result(timeout=3))


if __name__ == "__main__":
    unittest.main()
