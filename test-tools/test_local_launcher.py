"""Exercise the installed launcher under Windows PowerShell without running Dead Cells."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import uuid


LAUNCHER = Path(__file__).resolve().parents[1] / "local-play" / "Start-LocalCoop.ps1"


@unittest.skipUnless(os.name == "nt", "Windows local co-op")
class LocalLauncherTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        self.game = root / "Dead Cells"
        self.profiles = root / "Local Profiles"
        self.mod = self.game / "coremod/mods/DeadCellsMultiplayerMod"
        self.store = root / "Custom Save" / "MSave"
        self.store.mkdir(parents=True)
        self.host_options = self.game / "save/dc_options.json"
        self.guest_options = self.profiles / "LobbyGuest/save/dc_options.json"
        for path in ("coremod/core/host/startup/DeadCellsModding.exe", "coremod/ModCoreVersion.txt",
                     "res.pak", "lang/en/test", "coremod/plugins/ModCore.ModLoader.Default/test"):
            self.write(self.game / path, "stub")
        for name in ("DeadCellsMultiplayerMod.dll", "modinfo.json", "res.pak", "steam_api64.dll"):
            self.write(self.mod / name, "stub")
        shutil.copyfile(LAUNCHER, self.mod / LAUNCHER.name)

    def write(self, path, text):
        path.parent.mkdir(exist_ok=True, parents=True)
        path.write_text(text, encoding="utf-8")

    def prepare(self, guest=True, slot=3):
        args = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", str(self.mod / LAUNCHER.name), "-ProfileRoot", str(self.profiles), "-PrepareOnly"]
        if guest:
            args.extend(["-GuestPair", str(uuid.uuid4()), "-HostProcessId", str(os.getpid()),
                         "-HostPort", "15431", "-HostSlot", "0", "-GuestSlot", str(slot),
                         "-SharedStore", str(self.store)])
        result = subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                timeout=30, creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertEqual(result.returncode, 0, result.stdout)

    def test_missing_options_on_first_launch_and_retry(self):
        self.prepare()
        self.assertFalse(self.host_options.exists())
        self.assertTrue((self.profiles / "LobbyGuest/lang/en/test").is_file())
        options = json.loads(self.guest_options.read_bytes())
        self.assertEqual((options["curSlot"], options["musicVolume"], options["displayMode"]), (3, 0, 0))
        for layout in ("keyboard_normal", "keyboard_custom"):
            self.assertEqual(options[layout]["main_weapon"], [49, None, None, None])
            self.assertEqual(options[layout]["validate"], [32, 13, None, None])
        options["lang"] = "fr"
        self.write(self.guest_options, json.dumps(options))
        self.prepare(slot=4)
        updated = json.loads(self.guest_options.read_bytes())
        self.assertEqual((updated["lang"], updated["curSlot"]), ("fr", 4))
        self.assertFalse(self.host_options.exists())

    def test_no_loose_language_folder_on_gog(self):
        (self.game / "lang").rename(self.game / "unused-lang")
        self.write(self.host_options, '{"lang":"fr"}')
        self.prepare()
        self.assertEqual(json.loads(self.guest_options.read_bytes())["lang"], "fr")
        self.assertFalse((self.profiles / "LobbyGuest/lang").exists())

    def test_redirected_save_root_and_partial_bindings(self):
        self.write(self.host_options, '{"lang":"en"}')
        source = self.store.parent / "dc_options.json"
        self.write(source, '{"lang":"ru","keyboard_normal":{"extra":[3]},"curSlot":8}')
        original = source.read_bytes()
        self.write(self.store / "user_3.dat", "untouched")
        self.prepare()
        guest = json.loads(self.guest_options.read_bytes())
        self.assertEqual((guest["lang"], guest["curSlot"]), ("ru", 3))
        self.assertEqual(guest["keyboard_normal"]["extra"], [3])
        self.assertEqual(source.read_bytes(), original)
        self.assertEqual((self.store / "user_3.dat").read_bytes(), b"untouched")

    def test_standalone_without_usable_options(self):
        self.write(self.host_options, "{")
        self.prepare(guest=False)
        for slot in (0, 1):
            path = self.profiles / f"Player{slot+1}/save/dc_options.json"
            settings = json.loads(path.read_bytes())
            self.assertEqual(settings["curSlot"], slot)
            self.assertEqual(settings["keyboard_custom"]["cancel"], [27, 16, None, None])
        self.assertEqual(self.host_options.read_bytes(), b"{")
