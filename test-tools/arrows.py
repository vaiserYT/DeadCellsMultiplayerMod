"""Check lodged arrows and retrieval with two test profiles on the PrisonStart seed 885138."""
import json
import time
from pathlib import Path
from playtest import Peer, require


def check(shooter, observer, bow, count, left, attack):
    def ask(peer, command):
        return peer.request(command, 5)

    for peer in (shooter, observer):
        state = ask(peer, "probe")
        require(state["inRun"] and state["level"] == "PrisonStart" and state["connected"]
                and state["mapSeed"] == 885138 and ask(peer, "localprobe")["device"].startswith("Keyboard"),
                "need isolated PrisonStart keyboard pair, seed 885138")
    owner = ask(shooter, "probe")["player"]
    ask(observer, "tp 45 45")
    ask(shooter, "tp 48 45")
    require(ask(shooter, f"equip 0 {bow}")["ok"], bow)
    time.sleep(.4)
    ask(shooter, f"localinput {left} 110")
    time.sleep(.35)
    require(not ask(shooter, "arrowprobe")["local"], "clear previous shot first")
    ask(shooter, f"localinput {attack} 340")
    start = time.monotonic()
    matched = []
    while time.monotonic() - start < 7:
        local = ask(shooter, "arrowprobe")["local"]
        remote = [r for r in ask(observer, "arrowprobe")["remote"] if r["owner"] == owner]
        if matched and not local and not remote:
            return dict(bow=bow, owner=owner, samples=len(matched), first=matched[0],
                        goneAfter=round(time.monotonic() - start, 3))
        def signature(rows):
            return sorted((r["track"], r["id"], r["x"], r["y"]) for r in rows)
        if (len(local) == count and all(r["wall"] for r in local) and all(r["visible"] for r in remote)
                and signature(local) == signature(remote)):
            matched.append(signature(local))
        time.sleep(.04)
    raise AssertionError((bow, local, remote, len(matched)))


if __name__ == "__main__":
    host, guest = Peer(8790), Peer(8791)
    results = []
    for spec in [(host, guest, "StartBow", 1, 65, 74), (guest, host, "DualBow", 3, 37, 49),
                 (host, guest, "MagicBow", 5, 65, 74)]:
        results.append(check(*spec))
        print(results[-1], flush=True)
    path = Path("logs/local/arrows.json")
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(results, indent=2))
