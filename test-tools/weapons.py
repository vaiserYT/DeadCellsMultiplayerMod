"""Exercise both ends of a local isolated two-profile run. Writes each result before continuing."""
import argparse
import json
import time
from pathlib import Path
from playtest import Peer, require


def sample(snapshot, owner, after):
    key = f"{owner}="
    return {part for row in snapshot["frames"] if int(row.split()[0]) > after
            for part in row.split() if part.startswith(key) and "=idle:" not in part}


def run(path, retry, selected):
    a, b = Peer(8790), Peer(8791)
    def ask(peer, cmd):
        return peer.request(cmd, 7)

    for p in (a, b):
        state = ask(p, "probe")
        require(state["inRun"] and state["connected"] and state["level"] == "PrisonStart"
                and ask(p, "localprobe")["device"].startswith("Keyboard"),
                "need two isolated local keyboard peers in PrisonStart")
    catalog = ask(a, "weaponlist")
    require(sorted(catalog) == sorted(ask(b, "weaponlist")), "different catalogs")
    results = json.loads(path.read_text()) if path.exists() else {}
    paired = ("CrossBow", "Crossbow", "TickScythe", "Lantern", "HardLight", "SnakeSword", "ClubBroken")
    for name in sorted(catalog, key=lambda n: (any(k in n for k in paired), n)):
        if selected and name not in selected:
            continue
        if name in results and (not retry or results[name].get("match")):
            continue
        if results.get(name, {}).get("pending") and not selected:
            print("Interrupted previously:", name, flush=True)
            continue
        slot = int(name.endswith(("OffHand", "Right")) or name == "HardLightGun")
        row = results[name] = {"pending": True, "slot": slot}
        def save():
            path.write_text(json.dumps(results, indent=2))
        save()
        try:
            info = ask(a, f"equip {slot} {name}")
            row["equip"] = info
            if not isinstance(info, dict) or not info.get("ok"):
                if "linked pair" in str(info):
                    del results[name]
                    save()
                    print("linked pair, reset required", flush=True)
                    break
                row["pending"] = False
                save()
                continue
            time.sleep(1.2 if name == "LanternOffHand" else .25)
            base = [ask(p, "weaponprobe") for p in (a,b)]
            row["input"] = ask(a, f"localinput {74 + slot} 470")
            time.sleep(1.08)
            end = [ask(p, "weaponprobe") for p in (a,b)]
            src, dst = (sample(s, 1, int(t["frames"][-1].split()[0])) for s,t in zip(end,base))
            row["slots"] = [s["slots"].get("1") for s in base]
            row["frames"] = [len(src), len(dst), len(src & dst)]
            row["groups"] = sorted({f.split(":")[0][2:] for f in src & dst})
            # These variants retain the base item ID in the inventory. Keep the
            # requested variant and the observed ID separate in the report.
            expected = {"GoldDiggerEvolved": "GoldDigger", "ClubBroken": "Club"}.get(name, name)
            row["observed"] = row["slots"][0][slot].split("#")[0]
            row["match"] = bool(src & dst and row["slots"][0] == row["slots"][1] and
                                row["observed"] in (name, expected))
            row["pending"] = False
            save()
            print(name, row["frames"], row["match"], flush=True)
        except Exception as exc:
            row["error"] = str(exc)
            save()
            raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--report", required=True, type=Path)
    parser.add_argument("--retry", action="store_true")
    parser.add_argument("--only", nargs="+")
    parser.add_argument("--mutate", required=True, action="store_true", help="replace local test inventory")
    args = parser.parse_args()
    run(args.report, args.retry, args.only)
