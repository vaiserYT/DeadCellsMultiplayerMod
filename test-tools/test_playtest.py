"""Exercise the runner with two deterministic peers, without launching the game."""
import json
import tempfile
import time
import unittest
from unittest.mock import patch
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from types import SimpleNamespace
from playtest import Failure, Peer, Suite, paired, same_registry, check_text_metrics


class World:
    def __init__(self):
        self.commands = []
        self.dead = False
        self.players = [
            dict(pid=100+i, player=i+1, role=role, slot=i, activeSlot=i, pinnedSlot=str(i),
                 frame=1, protocol=28, channel="beta", version="v", connected=True,
                 session="s", run=9, runSeed=234, level="Prison", mapSeed=55, branch=0,
                 cx=5, cy=1, immortal=False, life=100, downed=False, phase="Playing",
                 inRun=True, runes=[], revival=dict(nearest=None, remote=[], flasks=2))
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
            return dict(generation=11, quiesced=False, trackedCount=1,
                        mobs=[dict(syncId=8, type="Bat", x=240, y=96, life=10, boss=False, destroyed=False)])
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
        elif cmd == "menu continue":
            for p in self.players:
                p.update(inRun=True, phase="Lobby", session=None, run=None, runSeed=None,
                         gameSeed=111, foreign=p["role"] == "Client")
        elif cmd.startswith("testrune "):
            me["runes"].append(cmd.split()[1])
            return True
        elif cmd == "headlist":
            return [dict(id="BobbyFlame", parts=2, effects=0), dict(id="BaseFlame", parts=0, effects=4)]
        elif cmd == "textprobe":
            return dict(heads=[dict(id="BobbyFlame", parts=2, attached=True),
                               dict(id="BaseFlame", parts=0, attached=True, active=92,
                                    effects=4, additive=True, eye="fxSmallStar")])
        elif cmd == "progress":
            advanced = i == 0 or (me["inRun"] and not me.get("foreign"))
            return dict(slot=i, forge=[500,3000,10000] if advanced else [17,0,0], head="BaseFlame" if i else "BobbyFlame", live=me["inRun"], foreign=me.get("foreign", False),
                        runs=100 if advanced else 1, completed=5 if advanced else 0,
                        bossCells=2, skins=3, permanent=(["BossRune1"] if advanced else []) + me["runes"],
                        unlocked=["TestItem"] if advanced else [], unlockedCount=int(advanced))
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
        self.suite = Suite(peers, SimpleNamespace(timeout=3, port=1234, mutate=True, dest=None, first=None),
                           self.pool, [])

    def test_hub_rejects_overlapping_clipped_and_oversized_text(self):
        labels = [dict(x=50, y=40*i, w=240, h=27, renderedHeight=27) for i in range(6)]
        snapshot = dict(layout=.81, menu=labels, width=1280, height=720)
        check_text_metrics(snapshot)
        for change in (dict(y=20), dict(w=1240), dict(renderedHeight=36)):
            bad = [labels[0], labels[1] | change, *labels[2:]]
            with self.subTest(change=change), self.assertRaises(Failure):
                check_text_metrics(snapshot | dict(menu=bad))

    def test_coop_hub_is_inside_the_letterboxed_scene(self):
        rows = [dict(x=40, y=45*i, w=180, h=20, renderedHeight=20, face="Segoe UI", size=size)
                for i, size in enumerate([28, 16, 22, 15, 22, 15, 22, 15, 16, 13])]
        snapshot = dict(layout=.71, menu=rows, width=960, height=1009,
                        viewport=dict(width=960, height=601, originY=204, page="Hub"))
        check_text_metrics(snapshot)
        for i, change in ((9, dict(y=600)), (2, dict(size=13)), (0, dict(size=22))):
            bad = [*rows[:i], rows[i] | change, *rows[i+1:]]
            with self.subTest(i=i), self.assertRaises(Failure):
                check_text_metrics(snapshot | dict(menu=bad))

    def test_system_font_metrics_use_visible_ink(self):
        rows = [dict(x=50, y=32*i, w=120, h=16, renderedHeight=16,
                     face="Segoe UI", size=21) for i in range(6)]
        snapshot = dict(layout=.71, menu=rows, width=960, height=600)
        check_text_metrics(snapshot)
        for change in (dict(size=32), dict(renderedHeight=30), dict(y=39)):
            with self.subTest(change=change), self.assertRaises(Failure):
                check_text_metrics(snapshot | dict(menu=[rows[0] | change, *rows[1:]]))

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

    def test_continue_checks_both_free_head_owners(self):
        from playtest import downed_heads_match
        owner, partner = self.world.players
        owner["downed"] = True
        head = dict(skill=False, destroyed=False, forCinematic=False)
        local, other = dict(heads=[head]), dict(heads=[])
        replica = dict(id=owner["player"], action=dict(kind="Homunculus", parts=18, x=116, y=72))
        a, b = dict(local=dict(x=116, y=80)), dict(remote=[replica])
        self.assertTrue(downed_heads_match([owner, partner], [local, other], [a, b]))
        self.assertTrue(downed_heads_match([partner, owner], [other, local], [b, a]))
        self.assertFalse(downed_heads_match([owner, partner], [local, local], [a, b]))
        self.assertFalse(downed_heads_match([owner, partner], [dict(heads=[head, head]), other], [a, b]))
        replica["id"] = 0
        self.assertFalse(downed_heads_match([owner, partner], [local, other], [a, b]))
        replica["id"] = owner["player"]
        replica["action"]["x"] += 64
        self.assertFalse(downed_heads_match([owner, partner], [local, other], [a, b]))

    def test_continue_needs_foreign_user_and_live_world(self):
        a, b = self.world.players
        for p in (a, b):
            p.update(session=None, run=None, runSeed=None, phase="Lobby", gameSeed=111, foreign=p is b)
        self.assertTrue(paired(a, b))
        for key, bad in (("foreign", False), ("gameSeed", 112), ("mapSeed", 56), ("inRun", False),
                         ("phase", "Disconnected"), ("life", None), ("run", 1)):
            with self.subTest(key=key):
                self.assertFalse(paired(a, b | {key: bad}))
        self.assertFalse(paired(a | {"foreign": True}, b))

    def test_continue_keeps_personal_progress_then_transitions(self):
        for p in self.world.players:
            p.update(title=True, inRun=False, connected=False, role="None")
        self.suite.run("continue")
        self.suite.run("exit")
        self.assertIn((1, "mobhealth"), self.world.commands)

    def test_lobby_rejects_head_substitution_and_missing_particles(self):
        from playtest import lobby_heads_match
        catalog = {item["id"]: item for item in self.world.execute(0, "headlist")}
        owners = [dict(head=name) for name in ("BobbyFlame", "BaseFlame")]
        custom, default = self.world.execute(0, "textprobe")["heads"]
        self.assertTrue(lobby_heads_match([custom, default], owners, catalog))
        self.assertFalse(lobby_heads_match([default, default], owners, catalog))
        self.assertFalse(lobby_heads_match([custom, default | dict(active=0)], owners, catalog))

    def test_mixed_saves_reject_foreign_unlocks_on_new_game(self):
        self.suite.args.mixed_progress = True
        for p in self.world.players:
            p.update(title=True, inRun=False, connected=False, role="None")
        with self.assertRaisesRegex(Failure, "player 2 changed personal unlocked"):
            self.suite.run("newgame")

    def test_mixed_saves_refuse_equal_progress_before_hosting(self):
        self.suite.args.mixed_progress = True
        for i, p in enumerate(self.world.players):
            p.update(title=True, inRun=False, connected=False, role="None")
            self.suite.peers[i].request = lambda cmd, timeout, i=i: self.world.execute(
                0 if cmd == "progress" else i, cmd)
        with self.assertRaisesRegex(Failure, "different permanent runes"):
            self.suite.run("newgame")
        self.assertFalse(any(cmd.startswith("menu ") for _, cmd in self.world.commands))

    def test_runes_are_personal_and_reject_reuse(self):
        from unittest.mock import patch
        with patch("playtest.time.sleep"):
            self.suite.run("runes")
        self.assertEqual([["LadderKey"], ["TeleportKey"]], [p["runes"] for p in self.world.players])
        self.assertIn((0, "testrune LadderKey"), self.world.commands)
        self.assertIn((1, "testrune TeleportKey"), self.world.commands)
        with self.assertRaisesRegex(Failure, "disposable profiles"):
            self.suite.run("runes")

    def test_continue_rejects_cloned_forge(self):
        def reply(i, cmd):
            result = self.world.execute(i, cmd)
            if i == 1 and cmd == "progress" and result["live"]:
                result["forge"] = self.world.execute(0, cmd)["forge"]
            return result
        for i, p in enumerate(self.world.players):
            p.update(title=True, inRun=False, connected=False, role="None")
            self.suite.peers[i].request = lambda cmd, timeout, i=i: reply(i, cmd)
        with self.assertRaisesRegex(Failure, "wrong personal forge"):
            self.suite.run("continue")

    def test_continue_rejects_changed_progress_even_if_both_match(self):
        def reply(i, cmd):
            result = self.world.execute(i, cmd)
            if cmd == "progress" and result["live"]:
                result["unlocked"] = ["DifferentItem"]
            return result
        for i, p in enumerate(self.world.players):
            p.update(title=True, inRun=False, connected=False, role="None")
            self.suite.peers[i].request = lambda cmd, timeout, i=i: reply(i, cmd)
        with self.assertRaisesRegex(Failure, "wrong personal unlocks"):
            self.suite.run("continue")

    def test_registry_rejects_incomplete_or_divergent_replicas(self):
        a = self.world.execute(0, "mobhealth") | {"trackedCount": 1}
        self.assertTrue(same_registry(a, a))
        for update in (dict(quiesced=True), dict(generation=12), dict(trackedCount=2),
                       dict(mobs=[dict(syncId=8, type="Zombie")]), dict(mobs=[])):
            self.assertFalse(same_registry(a, a | update))
        duplicate = a | dict(trackedCount=2, mobs=a["mobs"] * 2)
        self.assertFalse(same_registry(duplicate, duplicate))

    def test_deferred_death_requires_wake_even_after_host_tombstone_expires(self):
        replies = [iter(("11:dead", "11:unconfirmed")), iter(("11:deferred", "11:dead"))]
        for i, peer in enumerate(self.suite.peers):
            peer.request = lambda cmd, timeout, i=i: (
                next(replies[i]) if cmd == "deathcheck 8" else self.world.execute(i, cmd))
        self.suite.run("mob")
        self.assertEqual(1, self.world.commands.count((1, "tp 10 3")))

    def test_deferred_alone_is_not_dead(self):
        self.suite.deadline = time.monotonic() + .4
        self.suite.peers[1].request = lambda cmd, timeout: (
            "11:deferred" if cmd == "deathcheck 8" else self.world.execute(1, cmd))
        with self.assertRaisesRegex(Failure, "confirmed death"):
            self.suite.run("mob")

    def test_missing_door_index_blocks_activation(self):
        self.suite.deadline = time.monotonic() + .2
        self.suite.peers[1].request = lambda cmd, timeout: (
            [dict(x=2, y=3, dest="Next", indexed=False)] if cmd == "exitmap" else self.world.execute(1, cmd))
        with self.assertRaisesRegex(Failure, "indexed"):
            self.suite.run("exit")
        self.assertNotIn((0, "exit 2 3"), self.world.commands)

    def test_head_cycle_detects_invisible_particles_and_restores_cosmetics(self):
        sent = [[], []]
        def respond(side, command):
            if command == "headlist":
                return [dict(id="BaseFlame", effects=4, parts=0)]
            if command.startswith("sendhead "):
                sent[side].append(command.split()[1])
                return "OK"
            if command in ("headprobe", "headcycle"):
                peer = dict(requested="BaseFlame", applied="BaseFlame", effects=4, active=100,
                            custom=False, visible=True, eye=True, normal=True, additive=True,
                            normalAlpha=1, position=True, attached=True, fxAtlas=True, color=132)
                visible = dict(local="Original" + str(side), peers=[peer])
                if command == "headprobe":
                    return visible
                hidden = visible | dict(peers=[peer | dict(normal=False, additive=False)])
                return dict(before=visible, hidden=hidden, restored=hidden)
            return self.world.execute(side, command)

        for i, peer in enumerate(self.suite.peers):
            peer.request = lambda cmd, timeout, i=i: respond(i, cmd)
        with self.assertRaisesRegex(Failure, "visibility"):
            self.suite.run("head")
        self.assertEqual(sent, [["BaseFlame", "Original0"], ["BaseFlame", "Original1"]])

    def test_destination_must_match_before_activation(self):
        self.suite.args.dest = "Missing"
        with self.assertRaisesRegex(Failure, "no common"):
            self.suite.run("exit")
        self.assertNotIn((0, "exit 2 3"), self.world.commands)

    def test_guard_refuses_to_down_a_peer_if_the_helper_has_no_charge(self):
        for victim, case in enumerate(("revive-guard-host", "revive-guard-client")):
            self.world.players[1-victim]["revival"]["flasks"] = 0
            with self.assertRaisesRegex(Failure, "need flask"):
                self.suite.run(case)
            self.assertNotIn((victim, "die"), self.world.commands)
            self.world.players[1-victim]["revival"]["flasks"] = 2

    @patch("playtest.time.sleep")
    def test_guard_stops_if_interruption_cost_a_charge(self, sleep):
        helper = self.world.players[1]["revival"]
        def respond(cmd, timeout):
            if cmd == "holdrevive":
                helper.update(holding=1, flasks=1)
                return "OK"
            if cmd == "tp 10 1":
                helper.update(holding=0, nearest=None)
            return self.world.execute(1, cmd)
        self.suite.peers[1].request = respond
        with self.assertRaisesRegex(Failure, "interrupted hold"):
            self.suite.run("revive-guard-host")
        self.assertNotIn((0, "droprevive"), self.world.commands)

    @patch("playtest.time.sleep")
    def test_staggered_exit_waits_for_second_player(self, sleep):
        self.suite.args.first = "client"
        self.suite.args.dest = "Next"
        activated = []

        def activate(i, cmd):
            if cmd == "exitui":
                return f"OK door=2:3 inside=1 pressed={int(i in activated)} expected=2"
            if cmd == "exit 2 3":
                activated.append(i)
                if len(activated) == 2:
                    for p in self.world.players:
                        p.update(level="Next", mapSeed=60)
                return "OK"
            return self.world.execute(i, cmd)

        for i, peer in enumerate(self.suite.peers):
            peer.request = lambda cmd, timeout, i=i: activate(i, cmd)
        self.suite.run("exit")
        self.assertEqual([1, 0], activated)
        sleep.assert_called_once_with(2.5)

    @patch("playtest.time.sleep")
    def test_staggered_exit_detects_lost_press_before_second_player_moves(self, sleep):
        self.suite.args.first = "host"
        for ui, reason in [
            ("door=2:3 inside=1 pressed=0", "lost readiness"),
            ("door=2:3 inside=0 pressed=0", "left the exit circle"),
            ("door=2:30 inside=1 pressed=1", "lost the door"),
        ]:
            activated = []

            def respond(i, cmd):
                if cmd == "exitui":
                    return f"OK {ui}\nvisual door=2:3 inside=1 pressed=1"
                if cmd == "exit 2 3":
                    activated.append(i)
                    return "OK"
                return self.world.execute(i, cmd)

            for i, peer in enumerate(self.suite.peers):
                peer.request = lambda cmd, timeout, i=i: respond(i, cmd)
            with self.assertRaisesRegex(Failure, reason):
                self.suite.run("exit")
            self.assertEqual([0], activated)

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
