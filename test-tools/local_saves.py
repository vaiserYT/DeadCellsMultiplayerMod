"""Exercise the local lobby picker in a MenuHostOnly test profile, without starting a run."""
import argparse
import re
import time

from playtest import Peer, check_menu_bounds, check_text_metrics, require


def check_picker(host):
    def command(cmd):
        return host.request(cmd, 8)

    def pick(action, kind, guest=2):
        result = command("menu localpicker " + action)
        expected = f"OK {kind} host=1 guest={guest} active={active} visible={kind == 'None'}"
        require(result == expected, f"{action}: expected {expected}, got {result}")
        time.sleep(.45)

    require(command("testhub") == "OK", "open the test host title screen first")
    time.sleep(.5)
    check_text_metrics(command("textprobe"))
    require(command("menu localseats 1,2,Player 2") == "OK local slots", "need an isolated profile")
    time.sleep(.5)
    check_menu_bounds(command("textprobe"))
    active = re.search(r"active=(\d+)", command("menu localpicker state")).group(1)
    pick("2", "MultiplayerSlots")
    pick("pick1", "MultiplayerSlots")
    labels = command("menu localpicker labels")
    require("3=True" in labels and labels.count("True") == 1, f"expected only Back, got {labels}")
    pick("import", "MultiplayerSlots")
    pick("pick4", "None", 4)
    pick("1", "MultiplayerSlots", 4)
    pick("pick4", "MultiplayerSlots", 4)
    pick("cancel", "None", 4)
    pick("2", "MultiplayerSlots", 4)
    pick("import", "OriginalSourceSelection", 4)
    pick("cancel", "MultiplayerSlots", 4)
    pick("cancel", "None", 4)
    check_menu_bounds(command("textprobe"))
    print("OK local picker, slot isolation, import cancellation and menu bounds")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=8790)
    args = parser.parse_args()
    check_picker(Peer(args.port))
