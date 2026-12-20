using System.Globalization;
using System.Text;
using System.Text.Json;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.zdoor;
using dc.pr;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// A file-driven control channel for testing two game instances on one machine.
/// </summary>
/// <remarks>
/// Off unless the environment variable DCCM_TEST_HARNESS=1 is set when the game starts; nothing
/// here runs in normal play. It exists because sync cannot be checked by looking at one screen:
/// the question is always whether the two games agree, and whether both players can be put into
/// a specific situation (at a boss trigger, at a locked door, in different rooms) to find out.
///
/// Each instance watches %TEMP%\dcmm_test\{host|client}.cmd. A command file is one command per
/// line; the answers are written to {host|client}.out. Commands only read state, move the local
/// hero, or do on ONE machine what a player action would have done there (unlock a door, break a
/// wall) - so what the test then observes on the other machine is the real sync path.
/// </remarks>
internal static class TestHarness
{
#if DCMM_BETA
    private static readonly Queue<string> AudioEvents = new();
    internal static void ObserveAudio(dc.level.LevelAudio audio)
    {
        try
        {
            int limit = 64;
            for (var e = audio.newEvents; e != null && limit-- > 0; e = e.next)
            {
                if (AudioEvents.Count >= 64) AudioEvents.Dequeue();
                AudioEvents.Enqueue($"{e.snd?.entry?.get_path()} {e.target?.GetType().Name} {e.volume}");
            }
        }
        catch { }
    }
#endif
    internal static readonly bool Enabled =
        string.Equals(Environment.GetEnvironmentVariable("DCCM_TEST_HARNESS"), "1", StringComparison.Ordinal);

    private static readonly string Dir = Path.Combine(Path.GetTempPath(), "dcmm_test");
    private static long s_nextPollTickMs;
    private static bool s_announced;

    private static int _testKey;
    private static long _releaseKeyAt;

    internal static void DispatchGameKey(int key, bool down)
    {
        double x = 0, y = 0;
        dc.hxd.EventKind kind = down ? new dc.hxd.EventKind.EKeyDown() : new dc.hxd.EventKind.EKeyUp();
        dc.hxd.Window.Class.getInstance.Invoke().@event(new dc.hxd.Event(kind, ref x, ref y) { keyCode = key });
    }

    internal static void Tick()
    {
        if (!Enabled)
            return;

        var now = Environment.TickCount64;
#if DCMM_BETA
        TestPlayer.Tick(now);
#endif
        if (now < s_nextPollTickMs)
            return;
        s_nextPollTickMs = now + 100;

        try
        {
            if (_testKey != 0 && now >= _releaseKeyAt)
            {
                DispatchGameKey(_testKey, false);
                _testKey = 0;
            }
            if (!s_announced)
            {
                s_announced = true;
                Directory.CreateDirectory(Dir);
                Serilog.Log.Warning("[TestHarness] ACTIVE - watching {Dir}", Dir);
            }

            var tag = LobbySession.CurrentRole switch
            {
                NetRole.Host => "host",
                NetRole.Client => "client",
                _ => "none"
            };

            // Before a role exists both instances are "none", so each also answers to its own
            // process id.
            var commandPath = Path.Combine(Dir, tag + ".cmd");
            if (!File.Exists(commandPath))
            {
                tag = "pid" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
                commandPath = Path.Combine(Dir, tag + ".cmd");
                if (!File.Exists(commandPath))
                    return;
            }

            ProcessFile(commandPath, Path.Combine(Dir, tag + ".out"));
        }
        catch (Exception ex)
        {
            HookGuard.Report("TestHarness.Tick", ex);
        }
    }

    internal static void ProcessFile(string commandPath, string outPath)
    {
        if (!Enabled) return;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(commandPath);
            File.Delete(commandPath);
        }
        catch
        {
            return; // still being written; next poll
        }

        var output = new StringBuilder();
        if (lines.Length > 0 && lines[0].TrimStart().StartsWith('{'))
        {
            output.Append(JsonSerializer.Serialize(RunJson(string.Join("\n", lines))));
        }
        else
        {
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0)
                    continue;

                output.Append("> ").AppendLine(line);
                try { Execute(line, output); }
                catch (Exception ex) { output.Append("ERR ").AppendLine(ex.Message); }
            }
        }

        var tmpPath = outPath + ".tmp";
        File.WriteAllText(tmpPath, output.ToString());
        File.Move(tmpPath, outPath, overwrite: true);
    }

    private static string F(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    // Called by Tick or by the optional local GameControl API on the game thread.
    internal static object RunJson(string json) => PlaytestRequest.Dispatch(json, Enabled, ExecuteJson);

    private static object ExecuteJson(string command)
    {
        // These two can also be exercised by the transport tests before DCCM loads.
        if (command == "ping")
            return new { pid = Environment.ProcessId, version = BuildInfo.Version, protocol = BuildInfo.NetworkProtocolVersion };
        if (command == "trace")
            return GameTrace.Recent(80);
        return ExecuteGameCommand(command);
    }

    private static object ExecuteGameCommand(string command)
    {
#if DCMM_BETA
        if (command.StartsWith("p2settings ", StringComparison.Ordinal))
            return UI.PlayerTwoSettings.Test(command.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (command.StartsWith("exit ", StringComparison.Ordinal)) command = "bot " + command;
        if (command.StartsWith("bot ", StringComparison.Ordinal) || command.StartsWith("equipskill ", StringComparison.Ordinal)
            || command is "skillprobe" or "skilllist")
        {
            if (!Enabled || !int.TryParse(Environment.GetEnvironmentVariable("DCCM_SAVE_SLOT"), out _))
                return "ERR isolated test slot required";
            return TestPlayer.Command(command.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
#endif
        switch (command)
        {
#if DCMM_BETA
            case "inputprobe":
            {
                var c = dc.Boot.Class.ME.controller;
                var b = c.get_bindings();
                int[] Codes(dc.hl.types.ArrayBytes_Int a) => Enumerable.Range(0,a.length).Select(i => LobbySession.GetBinding(a,i)).ToArray();
                var h = ModEntry.me;
                var g = dc.pr.Game.Class.ME;
                return new { live = g?.curLevel?.map?.id?.ToString(), awake=g?.hero?.awake, init=g?.hero?.initDone,
                    cine = g?.curCine?.GetType().Name, gctrl=g?.controller != null, me=h!=null,
                    current=ModEntry.Instance?.game?.HashlinkPointer == g?.HashlinkPointer,
                    ownerRef=ReferenceEquals(g?.hero?._level?.game, ModEntry.Instance?.game),
                    heroRef=ReferenceEquals(g?.hero, ModEntry.Instance?.game?.hero),
                    gameUser=g?.user!=null, gameData=g?.data!=null, sameLevel=g?.hero?._level?.game?.HashlinkPointer==g?.HashlinkPointer,
                    gone=g?.hero?.destroyed, inactive=g?.hero?.isOutOfGame, paused=g?.paused, modal=g?.wasModalPause,
                    cooldown=g?.hero?.cd?.fastCheck!=null, restart=ModEntry.Instance?.IsRestartingWorld(g),
                    hx=g?.hero?.cx, hy=g?.hero?.cy,
                    visible=g?.hero?.visible, gravity=g?.hero?.hasGravity, hasHead=g?.hero?.heroHead?.heroHasHead,
                    heads=LevelEntityScan.OfType<Homunculus>(g?.curLevel).Select(x=>new {x.forCinematic,skill=x.sourceSkill!=null,x.destroyed,x.cx,x.cy}).ToArray(),
                    life=g?.hero?.life, counter=g?.hud?.cellsCount?.value, real=g?.hero?.cells, c.mode, main = c.mainMode?.GetType().Name, c.isLocked, gc = c.gc != null,
                    heldPad=Enumerable.Range(0, 12).Where(i => c.padIsDown(i)).ToArray(),
                    pads = c.activeGamepads?.length, manual=h?.controller?.manualLock,
                    mapping=Codes(dc.libs.heaps.GamePad.Class.MAPPING),
                    primary=Codes(b.primary), secondary=Codes(b.secondary), padA=Codes(b.padA),padB=Codes(b.padB),padC=Codes(b.padC),
                    cells=h?._level?.game?.hud?.cellsCount?.value, money=h?._level?.game?.hud?.moneyCount?.value,
                    backpack=h?.inventory?.getBackpackWeapon()?.getItemKind()?.ToString() };
            }
            case "fusion": case "fusion open": case "fusion cancel": case "fusion confirm":
            case "fusion next": case "fusion prev": case "fusion left": case "fusion right":
                if (Enabled && int.TryParse(Environment.GetEnvironmentVariable("DCCM_SAVE_SLOT"), out _) &&
                    ModEntry.Instance is { } mod) return mod.TestFusion(command);
                return "ERR pinned test required";
#endif
            case "probe":
                return Probe();
            case "worldprobe":
                return MobSync.WorldProbe();
            case "actiontrace":
                return ModEntry.clients.Where(g => g != null).Select(g => g.Actions.TakeTrace()).ToArray();
            case "actionprobe":
            {
                var hero = ModEntry.me;
                var hom = hero?._level != null ? ModEntry.PlayerHomunculus(hero) : null;
                var remote = new List<object>();
                for (int i = 0; i < ModEntry.clients.Length; i++)
                    if (ModEntry.clients[i] is { } ghost)
                    {
                        var head = ModEntry.clientHeads[i];
                        remote.Add(new { id = ModEntry.clientIds[i], action = ghost.Actions.Probe(),
                            headEye = head?.eye?.visible, headFx = head?.headNormalSb?.visible,
                            body = ghost.spr?.groupName?.ToString(), visible = ghost.visible });
                    }
                return new { cine = hero?._level?.game?.curCine?.GetType().Name,
                    local = hom == null ? null : new { x = hom.spr?.x, y = hom.spr?.y, hom.visible,
                        parts = hom.parts?.length, back = hom.backParts?.length }, remote };
            }
            case "actionkey hom": case "actionkey left": case "actionkey right": case "actionkey confirm":
            case "actionkey jump": case "actionkey use": case "actionkey pause":
                if (BuildInfo.Channel != "beta" || ModEntry.me?._level == null || _testKey != 0)
                    return "ERR need an idle test player";
                _testKey = command[10..] switch { "hom" => 86, "left" => 65, "right" => 68, "confirm" => 13, "use" => 82, "pause" => 27, _ => 32 };
                _releaseKeyAt = Environment.TickCount64 + (_testKey is 65 or 68 ? 650 : 150);
                DispatchGameKey(_testKey, true);
                return "OK";
            case "localprobe":
                return LocalCoop.LocalSeat.Current?.Probe() ?? "ERR no local seat";
            case "roommap":
            {
                var map = ModEntry.me?._level?.map;
                if (map == null || map.wid <= 0 || map.hei <= 0 || (long)map.wid * map.hei > 40000)
                    return "ERR need a small room";
                var grid = map.collisions;
                var cells = new int[map.wid * map.hei];
                for (var i = 0; i < cells.Length; i++)
                    cells[i] = Convert.ToInt32(grid.getDyn(i), CultureInfo.InvariantCulture);
                return new { map.wid, map.hei, cells };
            }
            case "affixlist":
                return TestWeapons.Affixes();
            case "weaponlist":
                return TestWeapons.Catalog();
            case "arrowprobe":
                return ModEntry.Instance?.ArrowProbe() ?? "ERR no mod";
            case "weaponprobe":
                return new { slots = ReadSlots(), frames = SpriteFrames.ToArray() };
#if DCMM_BETA
            case "audioprobe":
            {
                var events = AudioEvents.ToArray();
                AudioEvents.Clear();
                var options = dc.Main.Class.ME.options;
                return new { events, options.masterVolume, options.sfxVolume, options.musicVolume, options.ambientVolume };
            }
            case "testdrop":
            case "testmotion":
            case "characterprobe":
            case "testkeydoor":
            case "testkey":
            case "testgold":
            case "testforge":
            case "pauseprobe":
            case "roomprobe":
            case "testside":
            case "testside challenge":
            case "testside conditional":
            case "testside teleport":
            case "testside regular":
            case "testbag":
            case "testtemplate":
            case "testresearch":
            case "testcharacter":
            case "testsave":
            {
                if (!Enabled || BuildInfo.Channel != "beta" ||
                    !int.TryParse(Environment.GetEnvironmentVariable("DCCM_SAVE_SLOT"), out _) ||
                    ModEntry.me is not { } player || player._level?.game is not { } game)
                    return "ERR requires a pinned test run";
                if (command == "roomprobe")
                {
                    var area = player._level;
                    return new {
                        area.isSubLevel,
                        doors = LevelEntityScan.OfType<ZDoor>(area).Where(d => !d.destroyed)
                            .Select(d => new { kind = d.GetType().Name, d.cx, d.cy, d.linkId, d.lockZDoor, d.visited,
                                dest = d.destMap?.id?.ToString(), parent = area.from?.map?.HashlinkPointer == d.destMap?.HashlinkPointer,
                                arrival = d switch {
                                    RunicZDoor r => r.isArrival, ChallengeZDoor c => c.isArrival,
                                    ConditionalZDoor b => b.isArrival, TeleportZDoor t => t.isExit, _ => d.visited } }).ToArray(),
                        returns = LevelEntityScan.OfType<Interactive>(area)
                            .Where(d => !d.destroyed && d is EntranceTeleporter or SubTeleporter)
                            .Select(d => new { kind = d.GetType().Name, d.cx, d.cy }).ToArray()
                    };
                }
                if (command.StartsWith("testside", StringComparison.Ordinal))
                {
                    var door = LevelEntityScan.OfType<ZDoor>(player._level).Find(d =>
                        !d.destroyed && d.destMap != null && command switch
                        {
                            "testside challenge" => d is ChallengeZDoor { isArrival: false },
                            "testside conditional" => d is ConditionalZDoor { isArrival: false },
                            "testside teleport" => d is TeleportZDoor { isExit: false },
                            "testside regular" => d.GetType() == typeof(ZDoor),
                            _ => d is RunicZDoor { isArrival: false }
                        });
                    if (door == null || player._level.isSubLevel) return "ERR no side room";
                    bool save = false, animate = false;
                    var map = door.destMap;
                    int link = door.linkId;
                    game.activateSubLevel(map, link, ref save, ref animate);
                    return "OK";
                }
                if (command == "testbag")
                {
                    var item = new dc.tool.InventItem(new dc.tool.InventItemKind.Weapon("StartSword".AsHaxeString()));
                    bool armory = false;
                    var drop = new ItemDrop(player._level, player.cx, player.cy, item, false, ref armory);
                    drop.init();
                    return new { slot = player.inventory.hasBackpackSlot(), canStore=player.inventory.canPutInBackpack(item) };
                }
                if (command == "testtemplate")
                {
                    if (LobbySession.CurrentRole != NetRole.Host) return "ERR host only";
                    var l = player._level;
                    var bat = new dc.en.mob.Bat(l, player.cx + 4, player.cy - 2,
                        "BatKamikaze".AsHaxeString(), l.map.mobDmgTier, l.map.mobLifeTier);
                    bat.init();
                    return bat.life;
                }
                if (command == "testmotion") return LobbySession.NetRef?.DescribeRemoteMotion() ?? "offline";
                if (command == "pauseprobe")
                    return new { game.paused, game.wasModalPause, game._pauseAfterFrames,
                        game.curLevel.isBlur, filter = game.curLevel.root?.filter?.GetType().Name,
                        scroller = game.curLevel.scroller?.filter?.GetType().Name };
                if (command == "testresearch")
                {
                    var user = game.user;
                    user.itemMeta.forgeInvestedCells.set(1, 17);
                    user.tutorial.dones.set("jump".AsHaxeString(), true);
                    var unlocked = user.itemMeta.unlockItem("Flask1".AsHaxeString());
                    var rapier = "Rapier".AsHaxeString();
                    user.itemMeta.revealItem(rapier, false);
                    var weapon = user.itemMeta.unlockItem(rapier);
                    return new { unlocked, weapon, user.userStats.runs, flags = user.flags?.value };
                }
                if (command == "testdrop")
                {
                    var gear = player.inventory.getEquippedWeaponOn(1) ?? player.inventory.getActiveOn(0);
                    if (gear == null) return "ERR equip secondary weapon or skill first";
                    var dropped = player.dropAndUpdateItem(gear);
                    bool hud = true, init = false, transform = false, armory = false;
                    player.onEquipedItemsChange(ref hud, ref init, ref transform);
                    new ItemDrop(player._level, player.cx, player.cy, dropped, false, ref armory).init();
                    return new { id = dropped.getItemKind().ToString(), player.cx, player.cy };
                }
                if (command == "testsave")
                    return dc.Main.Class.ME.writeSave();
                if (command == "testkeydoor")
                {
                    var door = new dc.en.inter.door.LockedDoor(player._level, player.cx + 5, player.cy, null, null);
                    door.init();
                    return new { door.cx, door.cy };
                }
                if (command == "testkey")
                {
                    var key = dc.tool.InventItem.Class.fromItem.Invoke("GenericKey".AsHaxeString(), null);
                    player.inventory.add(key);
                    return player.inventory.countItemKind("GenericKey".AsHaxeString());
                }
                if (command == "testgold") game.data.money = 50000;
                if (command == "testforge") game.user.itemMeta.forgeInvestedCells.set(1, 17);
                var flask = LobbySession.Flask(player);
                if (command == "testcharacter")
                {
                    TestWeapons.AddTestSkill(player);
                    player.life = System.Math.Min(37, player.maxLife);
                    player.cells = 17;
                    game.data.money = 543;
                    flask.healings = 1;
                }
                var perks = player.inventory.getAllPerks();
                var runtime = player.weaponsManager.mainWeapons;
                return new {
                    player.life, player.maxLife, player.cells, flask.healings, game.data.money,
                    perks = Enumerable.Range(0, perks.length).Select(i =>
                        ((dc.tool.InventItem)perks.getDyn(i)).getItemKind().ToString()).ToArray(),
                    keys = player.inventory.countItemKind("GenericKey".AsHaxeString()),
                    player.brutalityTier, player.tacticTier, player.survivalTier,
                    skills = Enumerable.Range(0, 2).Select(i =>
                        player.inventory.getActiveOn(i)?.getItemKind()?.ToString() ?? "-").ToArray(),
                    active = player.inventory.getActiveOn(0)?.kind is dc.tool.InventItemKind.Active skill
                        ? skill.Param0.ToString() : "-",
                    inventory = Enumerable.Range(0, 2).Select(i =>
                        player.inventory.getEquippedWeaponOn(i)?.kind is dc.tool.InventItemKind.Weapon w
                            ? w.Param0.ToString() : "-").ToArray(),
                    equipped = Enumerable.Range(0, 2).Select(i => i < runtime.length &&
                        runtime.getDyn(i) is dc.tool.Weapon weapon &&
                        weapon.item?.HashlinkPointer == player.inventory.getEquippedWeaponOn(i)?.HashlinkPointer).ToArray()
                };
            }
#endif
            case "runeprobe":
                return RuneProbe();
            case "testquit":
                if (!Enabled || BuildInfo.Channel != "beta" || LobbySession.GetTitleScreen() == null ||
                    CoopSession.Current != null || LobbySession.NeedsRunExit() ||
                    !int.TryParse(Environment.GetEnvironmentVariable("DCCM_SAVE_SLOT"), out _))
                    return "ERR return to a pinned offline title first";
                _ = Task.Delay(450).ContinueWith(_ =>
                    MainThreadPump.EnqueueCriticalMainThreadCoalesced("test:quit", () =>
                    {
                        if (LobbySession.GetTitleScreen() != null && CoopSession.Current == null &&
                            !LobbySession.NeedsRunExit()) dc.hxd.System.Class.exit.Invoke();
                    }));
                return "OK";
            case "sessionprobe":
                return SessionProbe();
#if DCMM_BETA
            case "heapcheck":
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Hashlink.HashlinkNative.hl_gc_major();
                return SessionProbe();
#endif
            case "sessiongc":
                if (CoopSession.Current != null || LobbySession.IsInActualRun()) return "ERR session still active";
                GC.Collect();
                return SessionProbe();
            case "sessionleave":
                if (BuildInfo.Channel != "beta" || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DCCM_SAVE_SLOT")))
                    return "ERR requires a pinned test slot";
                if (LobbySession._hostDisconnectCountdownActive)
                    return "OK"; // already returning, let the normal countdown finish
                var leaveRun = LobbySession.NeedsRunExit();
                if (leaveRun)
                {
                    LobbySession.StopNetworkFromMenu("test_return");
                    LobbySession.ForceExitToMainMenu();
                }
                else if (LobbySession.GetTitleScreen() is { } screen)
                    LobbySession.ReturnFromMultiplayerHubToTitle(screen);
                return "OK";
            case "textprobe":
                return TextProbe();
            case "testhub":
                if (LobbySession.GetTitleScreen() is not { } title || LobbySession.NetRef?.IsAlive == true ||
                    LobbySession.ReadSessionSnapshot().InActualRun)
                    return "ERR requires an offline title screen";
                LobbySession.ShowMultiplayerMenu(title);
                return "OK";
            case "progress":
                return ProgressProbe();
            case "testrune LadderKey":
            case "testrune TeleportKey":
                var meta = AdvancedCoop.CoopAdvancedHardening.LiveUser()?.itemMeta;
                if (BuildInfo.Channel != "beta" || LobbySession.NetRef is not { IsAlive: true, HasRemote: true }
                    || meta == null || Environment.GetEnvironmentVariable("DCCM_SAVE_SLOT") !=
                        LobbySession.ResolveSaveSlotNumber(null).ToString(CultureInfo.InvariantCulture))
                    return "ERR requires a pinned test co-op run";
                var rune = command["testrune ".Length..].AsHaxeString();
                return !meta.hasPermanentItem(rune) && meta.addPermanentItem(rune);
            case "levelcatalog":
            {
                var levels = Data.Class.level.all;
                var names = new List<string>();
                for (int i = 0; i < levels.array.length; i++)
                    names.Add(levels.getDyn(i).id.ToString());
                return names;
            }
            case "mobhealth":
                return MobSync.BuildSyncHealthSnapshot() ?? "ERR no session";
            case "headprobe":
                return HeadProbe();
            case "headlist":
                return HeadCatalog();
            case "headcycle":
                return CycleHeadVisibility();
            case "exitmap":
                return LevelEntityScan.OfType<Exit>(ModEntry.me?._level)
                    .Where(e => !e.destroyed && !e.locked)
                    .Select(e => new { x = e.cx, y = e.cy, dest = e.destLevel?.ToString(),
                        indexed = MultiplayerModUI.LevelExit.LevelExitSync.IsIndexedForDiagnostics(e) })
                    .ToArray();
        }
        if (command.StartsWith("equip ", StringComparison.Ordinal))
        {
            var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is not (3 or 4) || !int.TryParse(parts[1], out var slot)) return "ERR equip <0|1> <id> [affix]";
            return TestWeapons.Equip(parts[2], slot, parts.Length == 4 ? parts[3] : null);
        }
        var output = new StringBuilder();
        Execute(command, output);
        return output.ToString().TrimEnd();
    }

    internal static object? LabelMetric(dc.ui.Text? t)
    {
        if (t?.parent == null) return null;
        return new { x = t.x, y = t.y, w = t.textWidth * System.Math.Abs(t.scaleX),
            h = t.textHeight * System.Math.Abs(t.scaleY), parentScale = System.Math.Abs(t.parent.matD),
            renderedHeight = t.textHeight * System.Math.Abs(t.matD) };
    }

    private static readonly List<WeakReference> Retired = new(), Menus = new();
    internal static void Retire(NetNode node) => Retired.Add(new WeakReference(node));
    internal static void TrackMenu(object menu) => Menus.Add(new WeakReference(menu));

    private static object SessionProbe()
    {
        Retired.RemoveAll(w => !w.IsAlive);
        Menus.RemoveAll(w => !w.IsAlive);
        var session = RunLaunchCoordinator.GetSessionSnapshot();
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        return new { generation = CoopSession.Generation, stop = CoopSession.LastStop,
            phase = session.Phase.ToString(), reason = session.LastReason, sequence = session.TransitionSequence,
            role = LobbySession.CurrentRole.ToString(), transport = CoopSession.Current != null,
            ghosts = ModEntry.clients.Count(c => c != null), retired = Retired.Count, menus = Menus.Count,
            ready = LobbySession.ReadSessionSnapshot().LocalReady, inRun = LobbySession.IsInActualRun(),
            heap = GC.GetTotalMemory(false), memory = proc.PrivateMemorySize64, handles = proc.HandleCount,
            textures = dc.Boot.Class.ME?.engine?.mem?.textures?.length, texBytes = dc.Boot.Class.ME?.engine?.mem?.texMemory,
            managedCommit = GC.GetGCMemoryInfo().TotalCommittedBytes,
            threads = proc.Threads.Count, queues = MainThreadPump.PendingCounts(),
            activeMenus = Menus.Count(w => w.Target is MultiplayerModUI.Connection.ConnectionUI ui && ui.IsLiveMenu),
            countdown = LobbySession._hostDisconnectCountdownActive };
    }

    private static object TextProbe()
    {
        var window = dc.hxd.Window.Class.getInstance();
        var text = Assets.Class.makeText("Multiplayer 123".AsHaxeString(), 0xffffff, false, null);
        try
        {
            var samples = new List<object>();
            foreach (var factor in new[] { 0.5, 0.8, 1.0, 1.6 })
            {
                text.customScale = factor;
                text.onResize();
                samples.Add(new { factor, x = text.scaleX, y = text.scaleY,
                    w = text.textWidth, h = text.textHeight, high = text.highResFont });
            }
            return new { pid = Environment.ProcessId, width = window.get_width(), height = window.get_height(),
                mode = window.window.displayMode, fullScreen = window.fullScreenMode,
                pixelScale = Main.Class.ME.pixelScale, textScale = text.get_pixelScale.Invoke(), samples,
                layout = UiScale.GetResolutionScale(), fontFactor = UiScale.FontFactor,
                viewport = MultiplayerModUI.Connection.ConnectionUI.MenuViewport(),
                menu = MultiplayerModUI.Connection.ConnectionUI.TextMetrics(),
                lobby = MultiplayerModUI.Connection.ConnectionUI.LobbyTextMetrics(),
                heads = MultiplayerModUI.Connection.LobbyHeadFx.Metrics(),
                hud = MultiplayerModUI.lifeUI.MultiplayerUI.TextMetrics(),
                nickname = GhostHero.LabelMetrics(),
                counter = MultiplayerModUI.LevelExit.LevelExitSync.CounterMetrics() };
        }
        finally { text.remove(); }
    }

    private static object CycleHeadVisibility()
    {
        for (int slot = 0; slot < ModEntry.clients.Length; slot++)
        {
            var ghost = ModEntry.clients[slot];
            var head = ModEntry.clientHeads[slot];
            if (ghost == null || head == null || !ghost.visible)
                continue;
            var before = HeadProbe();
            object hidden;
            try
            {
                ghost.visible = false;
                head.updateHeadFx(0);
                hidden = HeadProbe();
            }
            finally
            {
                ghost.visible = true;
                head.updateHeadFx(0);
            }
            return new { before, hidden, restored = HeadProbe() };
        }
        return "ERR no visible peer";
    }

    private static object HeadProbe()
    {
        var peers = new List<object>();
        for (int i = 0; i < ModEntry.clientHeads.Length; i++)
        {
            var head = ModEntry.clientHeads[i];
            var ghost = ModEntry.clients[i];
            if (head == null || ghost == null)
                continue;
            peers.Add(new {
                player = ModEntry.clientIds[i], requested = ghost.RemoteHeadSkinId, body = ghost.RemoteSkinId,
                x = ghost.spr?.x, y = ghost.spr?.y,
                applied = head.forcedCustomHead?.item?.ToString(),
                effects = head.forcedCustomHead?.particleEffects?.length,
                group = ghost.spr?.groupName?.ToString(), frame = ghost.spr?.frame,
                anchor = head.AnchorGroup, anchorFrame = head.AnchorFrame,
                visualHero = head.hero?.HashlinkPointer != ModEntry.me?.HashlinkPointer,
                headGroup = head.customHeadSpr?.groupName?.ToString(), headFrame = head.customHeadSpr?.frame,
                eyeGroup = head.eye?.groupName?.ToString(), eyeFrame = head.eye?.frame,
                vx = head.MotionX, vy = head.MotionY,
                normalParticles = head.headNormalSb?.first != null, addParticles = head.headAddSb?.first != null,
                eyePos = new[] { head.eye?.x, head.eye?.y }, bonePos = new[] { head.forcedPos?.x, head.forcedPos?.y },
                active = head.pool?.nalloc, visible = ghost.visible, color = head.headBlack,
                normal = head.headNormalSb?.visible, additive = head.headAddSb?.visible,
                normalAlpha = head.headNormalSb?.alpha, additiveAlpha = head.headAddSb?.alpha,
                attached = head.headNormalSb?.parent != null && head.headAddSb?.parent != null,
                fxAtlas = ReferenceEquals(head.headNormalSb?.tile, Assets.Class.fx.pages.getDyn(0)),
                eye = head.eye?.visible, custom = head.customHead, position = head.forcedPos != null
            });
        }
        return new { local = Main.Class.ME?.user?.heroHeadSkin?.ToString(),
                     body = Main.Class.ME?.user?.heroSkin?.ToString(),
                     appliedBody = ModEntry.me?.getSkinInfo()?.item?.ToString(),
                     x = ModEntry.me?.spr?.x, y = ModEntry.me?.spr?.y,
                     localActive = ModEntry.me?.heroHead?.pool?.nalloc,
                     localHead = ModEntry.me?.heroHead?.customHeadSpr?.groupName?.ToString(),
                     localFrame = ModEntry.me?.heroHead?.customHeadSpr?.frame, peers };
    }

    private static List<object> HeadCatalog()
    {
        var rows = ModEntry.customHeads;
        var result = new List<object>();
        for (int i = 0; i < rows.array.length; i++)
        {
            var row = rows.getDyn(i);
            result.Add(new { id = row.item.ToString(), atlas = row.atlas?.ToString(),
                effects = Count(row.particleEffects), parts = Count(row.properties) });
        }
        return result;

        static int Count(object? values) => values switch {
            dc.hl.types.ArrayDyn dyn => dyn.get_length(),
            dc.hl.types.ArrayObj array => array.length,
            _ => 0
        };
    }

    private static object ProgressProbe()
    {
        var live = AdvancedCoop.CoopAdvancedHardening.LiveUser();
        // The title screen may not have a User yet, or may still refer to the
        // single-player store. Read the pinned slot through the native slot picker.
        var user = live;
        if (user == null && LobbySession.GetTitleScreen() != null)
        {
            var previous = LobbySession._forceMultiplayerSaveStore;
            try
            {
                LobbySession._forceMultiplayerSaveStore = true;
                bool includeUser = true;
                var slots = dc.tool.Save.Class.listSlots.Invoke(HaxeProxy.Runtime.Ref<bool>.From(ref includeUser));
                int slot = LobbySession.ResolveSaveSlotNumber(null);
                for (int i = 0; i < slots.length; i++)
                {
                    var info = slots.getDyn(i);
                    if (info.index == slot)
                    {
                        user = info.user;
                        if (user != null) LobbySession.ApplySlotProgress(user);
                        break;
                    }
                }
            }
            finally { LobbySession._forceMultiplayerSaveStore = previous; }
        }
        var meta = user?.itemMeta;
        if (user == null || meta?.permanentItems == null || meta.itemProgress == null)
            return "ERR no player progress loaded";
        var permanent = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < meta.permanentItems.length; i++)
            if (meta.permanentItems.getDyn(i)?.ToString() is string id)
                permanent.Add(id);
        var unlocked = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < meta.itemProgress.length; i++)
        {
            var entry = meta.itemProgress.getDyn(i) as dc.tool.ItemProgress;
            if (entry is not null && entry.unlocked && entry.itemId?.ToString() is string itemId)
                unlocked.Add(itemId);
        }
        var tutorials = new List<string>();
        if (user.tutorial?.dones is { } dones)
        {
            var keys = dones.keys();
            while (keys.hasNext.Invoke()) tutorials.Add(keys.next.Invoke().ToString());
        }
        return new {
            live = live != null, slot = LobbySession.ResolveSaveSlotNumber(null), tutorials, flags = user.flags?.value,
            foreign = LobbySession.IsForeignWorldUser(user),
            body = user.heroSkin?.ToString() ?? "PrisonerDefault",
            effectiveCells = user.br_numActivated(), ownedCells = user.br_numGot(),
            head = user.heroHeadSkin?.ToString() ?? "BaseFlame",
            runs = user.userStats?.runs, completed = user.userStats?.runsCompleted,
            bossCells = user.bossRuneActivated, permanent, unlocked,
            forge = Enumerable.Range(1, 3).Select(i => meta.f_getInvestedCells(i)).ToArray(),
            unlockedCount = meta.countUnlockedItems(), skins = user.countUnlockedSkin()
        };
    }

    private static object Probe()
    {
        var lobby = LobbySession.ReadSessionSnapshot();
        var net = LobbySession.NetRef;
        var hero = ModEntry.me;
        if (Safe(() => hero == null || hero.destroyed, true)) hero = null;
        var map = Safe(() => hero?._level?.map, null);
        var descriptor = lobby.Role == NetRole.Host
            ? RunLaunchCoordinator.GetCurrentHostDescriptor()
            : RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        var hasRoom = ModEntry.TryGetLocalLevelContext(out _, out var branch);
        return new
        {
            pid = Environment.ProcessId, frame = ModEntry.FrameCount,
            version = BuildInfo.Version, channel = BuildInfo.Channel, protocol = BuildInfo.NetworkProtocolVersion,
            slot = LobbySession.ResolveSaveSlotNumber(null),
            activeSlot = Safe(() => dc.Main.Class.ME?.options?.curSlot, null),
            pinnedSlot = Environment.GetEnvironmentVariable("DCCM_SAVE_SLOT"),
            title = Safe(() => LobbySession.GetTitleScreen() != null, false),
            role = lobby.Role.ToString(), player = net?.id ?? 0,
            listening = Safe(() => net?.ListenerEndpoint?.Port, null),
            connected = net is { IsAlive: true, HasRemote: true },
            ready = lobby.LocalReady, allReady = !lobby.InActualRun && net is { IsHost: true, IsAlive: true } && LobbySession.AllPlayersReady(),
            inRun = lobby.InActualRun, phase = RunLaunchCoordinator.GetSessionSnapshot().Phase.ToString(),
            session = descriptor?.SessionId, run = descriptor?.RunId, runSeed = descriptor?.RunSeed,
            // Continue uses LoadSave, without a new-game launch descriptor.
            foreign = LobbySession.IsForeignWorldUser(hero?._level?.game?.user),
            gameSeed = Safe(() => hero?._level?.game?.data?.gameSeed, null),
            level = Safe(() => map?.id?.ToString(), null), mapSeed = Safe(() => map?.seed, null),
            branch = hasRoom ? branch : (int?)null,
            cx = Safe(() => hero?.cx, null), cy = Safe(() => hero?.cy, null),
            infection = Safe(() => hero?._level?.game?.data?.heroInfection, null),
            infectionTier = Safe(() => hero?._level?.game?.data?.infectionTier, null),
            life = Safe(() => hero?.life, null), downed = ModEntry.IsLocalPlayerDowned(),
            revival = ModEntry.TestRevivalProbe(),
            immortal = MultiplayerSettingsStorage.DebugPlayerImmortal
        };
    }

    private static readonly Queue<string> SpriteFrames = new();
    private static string? _lastSprites;

    private static object ReadSlots()
    {
        static string Item(dc.tool.InventItem? item) => item?.kind is dc.tool.InventItemKind.Weapon w
            ? $"{w.Param0}#{item.permanentId}" : "-";
        var inv = ModEntry.me?.inventory;
        var slots = new Dictionary<int, string[]>();
        slots[ModEntry._net?.id ?? 0] = [Item(inv?.getEquippedWeaponOn(0)), Item(inv?.getEquippedWeaponOn(1))];
        for (int i = 0; i < ModEntry.clients.Length; i++)
            if (ModEntry.clients[i]?.kingWeaponsManager is { } weapons)
                slots[ModEntry.clientIds[i]] = [Item(weapons.SlotItem(0)), Item(weapons.SlotItem(1))];
        return slots;
    }

    internal static void SampleSprites()
    {
        try
        {
            if (ModEntry.me is not { } hero || hero.spr == null) return;
            var row = $"{ModEntry._net?.id}={hero.spr.groupName}:{hero.spr.frame}";
            for (int i = 0; i < ModEntry.clients.Length; i++)
                if (ModEntry.clients[i]?.spr is { } spr)
                {
                    row += $" {ModEntry.clientIds[i]}={spr.groupName}:{spr.frame}";
                    if (ModEntry.clients[i].Actions.SceneOffset is var dx && dx != 0)
                        row += $" spacing{ModEntry.clientIds[i]}={dx:0.#}";
                    if (ModEntry.clientHeads[i] is { } head)
                        row += $" head{ModEntry.clientIds[i]}={head.AnchorGroup}:{head.AnchorFrame}";
                }
            if (hero._level?.game?.curCine is { } cine) row += " " + cine.GetType().Name;
            if (row == _lastSprites) return;
            _lastSprites = row;
            if (SpriteFrames.Count >= 240) SpriteFrames.Dequeue();
            SpriteFrames.Enqueue($"{Environment.TickCount64} {row}");
        }
        catch (Exception ex) { HookGuard.Report("TestHarness.SampleSprites", ex); }
    }

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); } catch { return fallback; }
    }

    private static void Execute(string line, StringBuilder output)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hero = ModEntry.me;
        var level = Safe(() => hero?._level, null);

        switch (parts[0].ToLowerInvariant())
        {
#if DCMM_BETA
            case "localpads":
                if (parts.Length != 4 || !uint.TryParse(parts[1], out var pad1) ||
                    !uint.TryParse(parts[2], out var pad2) || !int.TryParse(parts[3], out var durationMs) ||
                    LocalCoop.LocalSeat.Current?.TestPads(pad1, pad2, durationMs) != true)
                    output.AppendLine("ERR localpads packedXInput1 packedXInput2 milliseconds");
                else output.AppendLine("OK");
                break;
            case "localps2":
                if (parts.Length != 5 || !uint.TryParse(parts[1], out var p1) ||
                    !uint.TryParse(parts[2], out var p2) || !int.TryParse(parts[3], out var layout) ||
                    !int.TryParse(parts[4], out var duration) ||
                    LocalCoop.LocalSeat.Current?.TestPs2(p1, p2, layout, duration) != true)
                    output.AppendLine("ERR localps2 rawButtons1 rawButtons2 adapterMode milliseconds");
                else output.AppendLine("OK");
                break;
#endif
            case "localinput":
            case "localhold":
                if (LocalCoop.LocalSeat.Current is not { } seat || parts.Length != 3 ||
                    !uint.TryParse(parts[1], out var mask) || !int.TryParse(parts[2], out var ms))
                    output.AppendLine("ERR localhold mask milliseconds");
                else
                {
                    if (parts[0] == "localinput") seat.TestInput((int)mask, ms);
                    else seat.TestHold(mask, ms);
                    output.AppendLine("OK");
                }
                break;
            case "sendhead":
                if (parts.Length != 2 || ModEntry._net is not { IsAlive: true } net)
                {
                    output.AppendLine("ERR need a session and a head id");
                    break;
                }
                // Exercise the real HEAD message without changing the local save.
                net.SendHeroHeadSkin(parts[1]);
                output.AppendLine("OK head sent");
                break;
            case "state":
                WriteState(output, hero, level);
                break;

            case "mobs":
                WriteMobs(output, level);
                break;

            case "deathcheck":
                output.AppendLine(MobSync.TestDeathState(int.Parse(parts[1], CultureInfo.InvariantCulture)));
                break;

            case "boss":
                WriteMobs(output, level, bossesOnly: true);
                break;

            case "mobbuckets":
                output.AppendLine(MobSync.TestMobBuckets());
                break;

            case "mobperf":
                output.AppendLine(parts.Length == 1 ? MobFrameProbe.Report() :
                    MobFrameProbe.Start(int.Parse(parts[1], CultureInfo.InvariantCulture)));
                break;

            case "perf":
                if (parts.Length >= 2 && parts[1] == "start")
                {
                    var seconds = parts.Length >= 3 &&
                                  double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
                        ? s
                        : 8;
                    output.AppendLine(SmoothnessProbe.Start(seconds));
                }
                else
                {
                    output.AppendLine(SmoothnessProbe.Report());
                }
                break;

            case "silentkill":
                output.AppendLine(MobSync.TestSilentHostKill(int.Parse(parts[1], CultureInfo.InvariantCulture)));
                break;

            case "strand":
                output.AppendLine(MobSync.TestStrandClientMob(
                    int.Parse(parts[1], CultureInfo.InvariantCulture),
                    parts.Length > 2 && parts[2] == "zero"));
                break;

            case "bursthit":
                output.AppendLine(MobSync.TestClientHit(
                    int.Parse(parts[1], CultureInfo.InvariantCulture), 5, burst: true));
                break;

            case "hitmob":
                output.AppendLine(MobSync.TestClientHit(
                    int.Parse(parts[1], CultureInfo.InvariantCulture),
                    parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 100));
                break;

            case "aggrowhy":
            {
                var bm = FindMobBySyncId(level, int.Parse(parts[1], CultureInfo.InvariantCulture));
                output.AppendLine(bm == null ? "ERR no such mob" : MobSync.DescribeHostBossAggro(bm));
                break;
            }

            case "tgtwhy":
                output.AppendLine(MobSync.DescribeTargetResolution(int.Parse(parts[1], CultureInfo.InvariantCulture)));
                break;

            case "killtime":
                output.AppendLine(MobSync.TestKillTime());
                break;

            case "bump":
            {
                // bump <id> [pow]: the game's own knockback, away from this player's hero, on this
                // machine's copy of the enemy. On the host it is an authoritative knockback the
                // client must show smoothly; on a client it is what a weapon hit does locally.
                var id = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var pow = parts.Length > 2 ? double.Parse(parts[2], CultureInfo.InvariantCulture) : 1.0;
                var mob = FindMobBySyncId(level, id);
                if (mob == null || hero == null) { output.AppendLine("ERR no such mob or no hero"); break; }
                mob.bumpAwayFrom(hero, pow, true);
                output.AppendLine(string.Create(CultureInfo.InvariantCulture, $"OK bump id={id} pow={pow} dx={mob.dx:0.###} dy={mob.dy:0.###}"));
                break;
            }

            case "cineguard":
                output.AppendLine("OK " + DeadCellsMultiplayerMod.Interaction.InteractionSync.DescribeCineGuard());
                break;

            case "mtrace":
            {
                // mtrace <id> <seconds> | mtrace report: one enemy's drawn x, every frame.
                if (parts.Length > 1 && parts[1] == "report") { output.AppendLine(MobTrace.Report()); break; }
                var mob = FindMobBySyncId(level, int.Parse(parts[1], CultureInfo.InvariantCulture));
                if (mob == null) { output.AppendLine("ERR no such mob"); break; }
                var seconds = parts.Length > 2 ? double.Parse(parts[2], CultureInfo.InvariantCulture) : 2.0;
                output.AppendLine(MobTrace.Start(mob, seconds));
                break;
            }

            case "realhit":
            {
                // realhit <id> [dmg]: this player's hero really hits the enemy (native hit, with
                // its knockback), as a weapon would; the mod's damage hook reports it as usual.
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                var mob = FindMobBySyncId(level, int.Parse(parts[1], CultureInfo.InvariantCulture));
                if (mob == null) { output.AppendLine("ERR no such mob"); break; }
                var dmg = parts.Length > 2 ? double.Parse(parts[2], CultureInfo.InvariantCulture) : 5.0;
                var bdx0 = mob.bdx;
                var life0 = mob.life;
                dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(hero, dmg, null, mob);
                output.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"OK life {life0}->{mob.life} bdx {bdx0:0.###}->{mob.bdx:0.###} mob={mob.cx}:{mob.cy} hero={hero.cx}:{hero.cy}"));
                break;
            }

            case "setlife":
            {
                // Test only, host: sets a mob's life to a share of its max (e.g. "setlife 43 0.3"),
                // so later boss phases can be reached without a long fight.
                if (LobbySession.NetRef?.IsHost != true) { output.AppendLine("ERR host only"); break; }
                var mob = FindMobBySyncId(level, int.Parse(parts[1], CultureInfo.InvariantCulture));
                if (mob == null) { output.AppendLine("ERR no such mob"); break; }
                var share = double.Parse(parts[2], CultureInfo.InvariantCulture);
                mob.life = System.Math.Max(1, (int)(mob.maxLife * share));
                if (mob is dc.en.mob.Boss b) { try { b.checkForLevelUp(); } catch { } }
                output.AppendLine($"OK life={mob.life}/{mob.maxLife}");
                break;
            }

            case "cineskip":
            {
                // Test only: ends the running cutscene the way the skip button would, for intros
                // that wait on a dialogue key press the test rig cannot give.
                var cine = Safe(() => dc.pr.Game.Class.ME?.curCine, null);
                if (cine == null || Safe(() => cine.destroyed, true)) { output.AppendLine("ERR no cine"); break; }
                var name = cine.GetType().Name;
                output.AppendLine(cine.onExit() ? "OK skipped " + name : "ERR unskippable " + name);
                break;
            }

            case "mobfix":
                output.AppendLine("OK " + MobSync.DescribeStrandedForDiagnostics());
                break;

            case "doors":
                WriteDoors(output, level);
                break;

            case "inter":
                WriteInteractives(output, level);
                break;

            case "tp":
            {
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                var cx = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var cy = int.Parse(parts[2], CultureInfo.InvariantCulture);
                hero.cancelVelocities();
                hero.setPosCase(cx, cy, 0.5, 1.0);
                output.AppendLine($"OK hero at {hero.cx}:{hero.cy}");
                break;
            }

            case "immortal":
                MultiplayerSettingsStorage.DebugPlayerImmortal = parts.Length > 1 && parts[1] == "on";
                output.AppendLine($"OK immortal={(MultiplayerSettingsStorage.DebugPlayerImmortal ? 1 : 0)}");
                break;

            case "heal":
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                hero.life = Safe(() => hero.maxLife, hero.life);
                output.AppendLine($"OK life={hero.life}");
                break;

            case "unlockdoor":
            {
                // What a key does on the machine of the player holding it.
                var door = FindAt<Door>(level, parts);
                if (door == null) { output.AppendLine("ERR no door there"); break; }
                door.locked = false;
                output.AppendLine($"OK door {door.cx}:{door.cy} locked={(door.locked ? 1 : 0)}");
                break;
            }

            case "unlockzdoor":
            {
                var door = FindAt<ZDoor>(level, parts);
                if (door == null) { output.AppendLine("ERR no zdoor there"); break; }
                door.lockZDoor = false;
                output.AppendLine($"OK zdoor {door.cx}:{door.cy} lock={(door.lockZDoor ? 1 : 0)}");
                break;
            }

            case "openrunic":
            {
                // What striking a rune door with the right rune does on that player's machine.
                var door = FindAt<RunicZDoor>(level, parts);
                if (door == null) { output.AppendLine("ERR no rune door there"); break; }
                door.open();
                output.AppendLine($"OK rune door {door.cx}:{door.cy} open={(door.isOpen ? 1 : 0)}");
                break;
            }

            case "breakwall":
            {
                var wall = FindAt<BreakableWall>(level, parts);
                if (wall == null) { output.AppendLine("ERR no wall there"); break; }
                wall.life = 0;
                wall.onDie();
                output.AppendLine($"OK wall {wall.cx}:{wall.cy} broken={(Safe(() => wall.broken, false) ? 1 : 0)}");
                break;
            }

            case "menu":
                output.AppendLine(LobbySession.RunTestMenuCommand(
                    parts.Length > 1 ? parts[1].ToLowerInvariant() : string.Empty,
                    parts.Length > 2 ? parts[2] : null));
                break;

            case "killmob":
            {
                // The plainest possible death, on this machine only. On the host it is the
                // authoritative kill; on a client it is a kill the host has not agreed to.
                var id = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var mob = FindMobBySyncId(level, id);
                if (mob == null) { output.AppendLine("ERR no such mob"); break; }
                mob.life = 0;
                mob.onDie();
                output.AppendLine($"OK kill requested id={id}");
                break;
            }

            case "seed":
                output.AppendLine(LobbySession.SeedBetaSavesFromStableOnce());
                break;

            case "hurt":
            {
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                var amount = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 10;
                hero.life = System.Math.Max(1, hero.life - amount);
                hero.updateLifeBar();
                output.AppendLine($"OK life={hero.life}/{hero.maxLife}");
                break;
            }

            case "die":
                // The game's own death entry point, which co-op turns into "downed".
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                MultiplayerSettingsStorage.DebugPlayerImmortal = false;
                hero.life = 0;
                hero.onDie();
                output.AppendLine("OK died; " + ModEntry.TestDownedState());
                break;

            case "revive":
                output.AppendLine(ModEntry.TestReviveNearest());
                break;

            case "delayrevive":
                output.AppendLine(ModEntry.TestDelayReviveReply());
                break;

            case "droprevive":
                output.AppendLine(ModEntry.TestDropNextRevive());
                break;

            case "holdrevive":
                output.AppendLine(ModEntry.TestHoldRevive());
                break;

            case "dlc":
                output.AppendLine(DeadCellsMultiplayerMod.AdvancedCoop.DlcMaskSync.Describe());
                break;

            case "dlcfake":
                output.AppendLine(DeadCellsMultiplayerMod.AdvancedCoop.DlcMaskSync.TestReduceOwnMask(
                    int.Parse(parts[1], CultureInfo.InvariantCulture)));
                break;

            case "downed":
                output.AppendLine(ModEntry.TestDownedState());
                break;

            case "affect":
            {
                // affect <id> <seconds>: put a timed status effect on this hero (then e.g. "die" to
                // be downed while it runs out). "affect" alone lists the active ones.
                if (hero == null)
                {
                    output.AppendLine("ERR no hero");
                    break;
                }
                if (parts.Length >= 3 &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var affectId) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var affectSec))
                {
                    hero.setAffectS(affectId, affectSec, HaxeProxy.Runtime.Ref<double>.Null, null);
                }
                // hero.affects holds one list per effect id.
                var affects = Safe(() => hero.affects, null);
                var active = new StringBuilder();
                var total = 0;
                for (var i = 0; affects != null && i < affects.length; i++)
                {
                    if (affects.getDyn(i) is not dc.hl.types.ArrayObj perId || perId.length == 0)
                        continue;
                    total += perId.length;
                    active.Append(' ').Append(i).Append('x').Append(perId.length);
                }
                output.Append("OK active=").Append(total).Append(active).AppendLine();
                break;
            }

            case "setdest":
            {
                // setdest <cx> <cy> <LevelId>: retarget an exit (run on BOTH peers, then "exit" on
                // the host) to reach a boss arena without playing the whole route.
                var exit = FindAt<Exit>(level, parts);
                if (exit == null || parts.Length < 4) { output.AppendLine("ERR no exit there / no level id"); break; }
                exit.destLevel = parts[3].AsHaxeString();
                output.AppendLine($"OK exit {exit.cx}:{exit.cy} dest={exit.destLevel}");
                break;
            }

            case "goalone":
            {
                // goalone <LevelId>: leave for a level without asking anybody, to test a player who
                // loads ahead of the host.
                if (parts.Length < 2) { output.AppendLine("ERR no level id"); break; }
                dc.cine.LevelTransition.Class.@goto(parts[1].AsHaxeString());
                output.AppendLine($"OK leaving for {parts[1]}");
                break;
            }

            case "exit":
            {
#if DCMM_BETA
                output.AppendLine(parts.Length == 3
                    ? JsonSerializer.Serialize(ExecuteGameCommand($"bot exit {parts[1]} {parts[2]}"))
                    : "ERR exit <x> <y>");
#else
                output.AppendLine("ERR use a beta harness to walk to an exit");
#endif
                break;
            }

            case "gates":
            {
                // What the transition room's two gates check: own cells/blueprints, own mutations.
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                var perks = "-";
                foreach (var pm in DeadCellsMultiplayerMod.Tools.LevelEntityScan.OfType<dc.en.inter.npc.PerkMaster>(level))
                    perks = Safe(() => pm.getAvailablePerks(), -1).ToString(CultureInfo.InvariantCulture);
                output.Append("OK cells=").Append(Safe(() => hero.cells, -1))
                    .Append(" blueprints=").Append(Safe(() => hero.blueprints?.length ?? -1, -1))
                    .Append(" mutationsLeft=").Append(perks);
                foreach (var field in LevelEntityScan.OfType<dc.en.inter.ForceField>(level))
                    if (!field.destroyed)
                        output.Append(" field").Append(field.cx).Append('=').Append(field.closed ? "shut" : "open");
                foreach (var door in LevelEntityScan.OfType<dc.en.inter.door.BossDoor>(level))
                    if (!door.destroyed)
                        output.Append(" bossDoor").Append(door.cx).Append('=').Append(door._closed ? "shut" : "open");
                foreach (var d in DeadCellsMultiplayerMod.Tools.LevelEntityScan.OfType<dc.en.inter.door.TriggeredDoor>(level))
                    output.Append(" gate").Append(d.cx).Append('=').Append(Safe(() => d._closed, true) ? "shut" : "open");
                output.AppendLine();
                break;
            }

            case "cells":
            {
                // cells <n>: this player now carries n cells.
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                var want = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var delta = want - hero.cells;
                if (delta > 0) hero.addCells(delta, HaxeProxy.Runtime.Ref<bool>.Null);
                else if (delta < 0) hero.substractCells(-delta, HaxeProxy.Runtime.Ref<bool>.Null);
                output.AppendLine($"OK cells={hero.cells}");
                break;
            }

            case "perk":
            {
                // perk <id>: this player picks a mutation.
                if (hero == null) { output.AppendLine("ERR no hero"); break; }
                hero.applyItemPickEffect(hero, new dc.tool.InventItem(new dc.tool.InventItemKind.Perk(parts[1].AsHaxeString())));
                output.AppendLine("OK perk " + parts[1]);
                break;
            }

            case "exitui":
                output.AppendLine(DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit.LevelExitSync.DescribeDoorVisuals());
                break;

            case "traps":
                WriteTraps(output, level);
                break;

            case "types":
                WriteTypes(output, level);
                break;

            case "exits":
            {
                var rows = new List<string>();
                foreach (var ex in DeadCellsMultiplayerMod.Tools.LevelEntityScan.OfType<Exit>(level))
                {
                    if (Safe(() => ex.destroyed, true))
                        continue;
                    rows.Add($"{ex.GetType().Name} cell={ex.cx}:{ex.cy} dest={Safe(() => ex.destLevel?.ToString(), "?")} name={Safe(() => ex.destName?.ToString(), "?")} locked={(Safe(() => ex.locked, false) ? 1 : 0)}");
                }
                output.Append("count=").Append(rows.Count).AppendLine();
                foreach (var row in rows)
                    output.AppendLine(row);
                break;
            }

            case "activate":
            {
                // activate <cx> <cy>: this player's hero presses the interactive at that cell
                // (button, lever...), as the interact key would.
                if (hero == null || level?.entities == null) { output.AppendLine("ERR no hero"); break; }
                var cx = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var cy = int.Parse(parts[2], CultureInfo.InvariantCulture);
                var done = false;
                for (var i = 0; i < level.entities.length && !done; i++)
                {
                    if (level.entities.getDyn(i) is not dc.en.Interactive it || it.cx != cx || it.cy != cy || Safe(() => it.destroyed, true))
                        continue;
                    var can = Safe(() => it.canBeActivated(hero), false);
                    if (can)
                        it.onActivate(hero, false);
                    output.AppendLine($"OK {it.GetType().Name} canBeActivated={(can ? 1 : 0)}");
                    done = true;
                }
                if (!done) output.AppendLine("ERR nothing interactive there");
                break;
            }

            case "find":
                WriteFind(output, level, parts.Length > 1 ? parts[1] : string.Empty);
                break;

            default:
                output.AppendLine("ERR unknown command");
                break;
        }
    }

    private static Mob? FindMobBySyncId(Level? level, int syncId)
    {
        foreach (var mob in LevelEntityScan.OfType<Mob>(level))
        {
            if (!Safe(() => mob.destroyed, true) &&
                MobSync.GetSyncIdForDiagnostics(mob) == syncId)
            {
                return mob;
            }
        }

        return null;
    }

    private static void WriteTraps(StringBuilder output, Level? level)
    {
        var entities = level?.entities;
        if (entities == null) { output.AppendLine("ERR no level"); return; }

        var rows = new List<string>();
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not dc.en.LevelTrap trap || Safe(() => trap.destroyed, true))
                continue;

            var state = trap switch
            {
                dc.en.ltrap.UnstablePF pf => $"ready={(Safe(() => pf.ready, false) ? 1 : 0)}",
                dc.en.ltrap.UnstableGround g => $"ready={(Safe(() => g.ready, false) ? 1 : 0)}",
                dc.en.ltrap.FlipPF f => $"closed={(Safe(() => f.closed, false) ? 1 : 0)}",
                dc.en.ltrap.TriggeredPF t => $"open={(Safe(() => t.isOpen, false) ? 1 : 0)}",
                dc.en.ltrap.TriggerTrap t => $"triggered={(Safe(() => t.triggered, false) ? 1 : 0)}",
                dc.en.ltrap.Pulley p => $"triggered={(Safe(() => p.triggered, false) ? 1 : 0)}",
                dc.en.ltrap.RotatingBall b => "ang=" + F(Safe(() => b.ang, double.NaN)) +
                    " off=" + F(Safe(() => b.angOffset, double.NaN)) +
                    " spd=" + F(Safe(() => b.speed, double.NaN)) +
                    " sg=" + Safe(() => b.syncGroup, -1) +
                    " seen=" + F(Safe(() => System.Math.Atan2(b.ball.y, b.ball.x), double.NaN)) +
                    " bx=" + F(Safe(() => b.ball.x, double.NaN)) + " by=" + F(Safe(() => b.ball.y, double.NaN)),
                dc.en.ltrap.RotatingAxes a => "ang=" + F(Safe(() => a.ang, double.NaN)) +
                    " off=" + F(Safe(() => a.angOffset, double.NaN)) +
                    " spd=" + F(Safe(() => a.speed, double.NaN)) +
                    " sg=" + Safe(() => a.syncGroup, -1) +
                    " seen=" + F(Safe(() => System.Math.Atan2(a.axe0.y, a.axe0.x), double.NaN)),
                dc.en.ltrap.CarnivorousPlant p => "tOpen=" + F(Safe(() => p.tOpen, double.NaN)) +
                    " tClose=" + F(Safe(() => p.tClose, double.NaN)) +
                    " closedSpr=" + Safe(() => p.frontSprite?.groupName?.ToString() ?? "?", "?") +
                    " boss=" + (Safe(() => p.fromGardenerBoss, false) ? 1 : 0),
                dc.en.ltrap.TimedShooter s => "phase=" + F(PhaseOf(level, Safe(() => s.offsetF, double.NaN), Safe(() => s.tickS, double.NaN))) +
                    " period=" + F(Safe(() => s.tickS, double.NaN) * 60.0),
                dc.en.ltrap.TumulusTimedShooter s => "phase=" + F(PhaseOf(level, Safe(() => s.offsetF, double.NaN), Safe(() => s.tickS, double.NaN))) +
                    " period=" + F(Safe(() => s.tickS, double.NaN) * 60.0),
                _ => string.Empty
            };
            rows.Add($"trap type={trap.GetType().Name} cell={trap.cx:0000}:{trap.cy:0000} {state}");
        }

        rows.Sort(StringComparer.Ordinal);
        output.Append("count=").Append(rows.Count)
            .Append(" ftime=").Append(F(Safe(() => level!.game.ftime, double.NaN)))
            .Append(" utcMs=").Append(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).AppendLine();
        foreach (var row in rows)
            output.AppendLine(row);
    }

    private static double PhaseOf(Level? level, double offsetF, double tickS)
    {
        var ftime = Safe(() => level!.game.ftime, double.NaN);
        var period = tickS * 60.0;
        if (!double.IsFinite(ftime) || !double.IsFinite(offsetF) || !(period > 0))
            return double.NaN;
        var r = (ftime - offsetF) % period;
        return r < 0 ? r + period : r;
    }

    private static void WriteTypes(StringBuilder output, Level? level)
    {
        var entities = level?.entities;
        if (entities == null) { output.AppendLine("ERR no level"); return; }

        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Entity entity || Safe(() => entity.destroyed, true))
                continue;
            var name = entity.GetType().Name;
            counts[name] = counts.TryGetValue(name, out var c) ? c + 1 : 1;
        }

        foreach (var pair in counts)
            output.Append(pair.Key).Append('=').Append(pair.Value).Append(' ');
        output.AppendLine();
    }

    private static void WriteFind(StringBuilder output, Level? level, string needle)
    {
        var entities = level?.entities;
        if (entities == null) { output.AppendLine("ERR no level"); return; }

        var rows = new List<string>();
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Entity entity || Safe(() => entity.destroyed, true))
                continue;
            var name = entity.GetType().Name;
            if (!name.Contains(needle, StringComparison.OrdinalIgnoreCase))
                continue;
            var extra = entity switch
            {
                PressurePlate plate => $" active={plate.active} multi={plate.multiUse}",
                VineLadder vine => $" used={vine.used} growing={vine.goingUp} height={vine.ladderHei} can={vine.canBeActivated(ModEntry.me)}",
                dc.en.inter.Portal p => $" dest={p.destMap?.id} light={(Safe(() => p.lightVisible, false) ? 1 : 0)} rootVisible={(Safe(() => p.root != null && p.root.visible, false) ? 1 : 0)}",
                dc.en.inter.SecretLever l => $" used={(Safe(() => l.isUsed, false) ? 1 : 0)}",
                dc.en.inter.PurpleElevatorButton b => $" activated={(Safe(() => b.isActivated, false) ? 1 : 0)}",
                _ => string.Empty
            };
            rows.Add($"{name} cell={entity.cx:0000}:{entity.cy:0000}{extra}");
        }

        rows.Sort(StringComparer.Ordinal);
        output.Append("count=").Append(rows.Count).AppendLine();
        foreach (var row in rows)
            output.AppendLine(row);
    }

    private static T? FindAt<T>(Level? level, string[] parts) where T : Entity
    {
        if (level == null || parts.Length < 3)
            return null;

        var cx = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var cy = int.Parse(parts[2], CultureInfo.InvariantCulture);
        foreach (var candidate in LevelEntityScan.OfType<T>(level))
        {
            if (!Safe(() => candidate.destroyed, true) &&
                candidate.cx == cx && candidate.cy == cy)
            {
                return candidate;
            }
        }

        return null;
    }

    private static void WriteState(StringBuilder output, Hero? hero, Level? level)
    {
        var game = Safe(() => dc.pr.Game.Class.ME, null);
        var cine = Safe(() => game?.curCine, null);
        var cineName = cine != null && !Safe(() => cine.destroyed, true) ? cine.GetType().Name : "-";
        var levelId = Safe(() => level?.map?.id?.ToString(), null) ?? "-";
        var isSub = Safe(() => level != null && level.isSubLevel, false);
        var net = LobbySession.NetRef;

        output.Append("role=").Append(LobbySession.CurrentRole)
            .Append(" netAlive=").Append(net != null && net.IsAlive ? 1 : 0)
            .Append(" level=").Append(levelId)
            .Append(" sub=").Append(isSub ? 1 : 0)
            .Append(" cine=").Append(cineName);

        if (hero != null)
        {
            output.Append(" hero=").Append(Safe(() => hero.cx, -1)).Append(':').Append(Safe(() => hero.cy, -1))
                .Append(" life=").Append(Safe(() => hero.life, -1)).Append('/').Append(Safe(() => hero.maxLife, -1))
                .Append(" downed=").Append(ModEntry.IsLocalPlayerDowned() ? 1 : 0);
        }

        output.Append(" build=").Append(BuildInfo.Version)
            .Append(" immortal=").Append(MultiplayerSettingsStorage.DebugPlayerImmortal ? 1 : 0)
            .Append(' ').Append(MobSync.DescribeRegistryForDiagnostics());

        var remotes = 0;
        for (var i = 0; i < ModEntry.clients.Length; i++)
        {
            var remote = ModEntry.clients[i];
            if (remote == null || Safe(() => remote.destroyed, true))
                continue;
            remotes++;
            output.Append(" remote").Append(i).Append('=')
                .Append(Safe(() => remote.cx, -1)).Append(':').Append(Safe(() => remote.cy, -1));
        }

        output.Append(" remotes=").Append(remotes).AppendLine();
    }

    private static object RuneProbe()
    {
        var entities = ModEntry.me?._level?.entities;
        var elites = new List<object>();
        var drops = new List<object>();
        for (int i = 0; entities != null && i < entities.length; i++)
        {
            var entity = entities.getDyn(i);
            if (entity is Mob mob && !mob.destroyed && mob.elite)
            {
                var loot = new List<string>();
                var items = mob.loots;
                for (int j = 0; items != null && j < items.length; j++)
                {
                    var entry = items.getDyn(j);
                    loot.Add(entry is LootType.InvItem item ? ItemId(item.Param0) : entry?.GetType().Name ?? "?");
                }
                elites.Add(new { id = MobSync.GetSyncIdForDiagnostics(mob), type = mob.type?.ToString(),
                    x = mob.cx, y = mob.cy, mob.life, mob.maxLife, loot, roomSeed = mob._level?.map?.seed });
            }
            if (entity is ItemDrop drop && !drop.destroyed && drop.item != null)
                drops.Add(new { item = ItemId(drop.item), x = drop.cx, y = drop.cy, drop.pickLocked });
        }
        return new { elites, drops };

        static string ItemId(dc.tool.InventItem item) => item?.kind is dc.tool.InventItemKind.Meta meta
            ? meta.Param0.ToString() : item?.getItemKind()?.ToString() ?? "?";
    }

    private static void WriteMobs(StringBuilder output, Level? level, bool bossesOnly = false)
    {
        var entities = level?.entities;
        if (entities == null) { output.AppendLine("ERR no level"); return; }

        var rows = new List<string>();
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Mob mob || Safe(() => mob.destroyed, true))
                continue;
            if (bossesOnly && mob is not dc.en.mob.AmazonBase && !BossSyncHelpers.IsBossMob(mob))
                continue;

            var type = Safe(() => mob.type?.ToString(), null) ?? mob.GetType().Name;
            if (bossesOnly)
            {
                rows.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"id={MobSync.GetSyncIdForDiagnostics(mob)} type={type} life={Safe(() => mob.life, -1)}/{Safe(() => mob.maxLife, -1)} {DeadCellsMultiplayerMod.Mobs.Bosses.BossStateSync.DescribeForDiagnostics(mob)} aiLocked={(Safe(() => mob.aiLocked(), false) ? 1 : 0)} cell={Safe(() => mob.cx, 0)}:{Safe(() => mob.cy, 0)} anim={Safe(() => mob.spr?.groupName?.ToString(), "?")} tgt={TargetOf(mob)}"));
                continue;
            }
            var x = Safe(() => (mob.cx + mob.xr) * 24.0, 0.0);
            var y = Safe(() => (mob.cy + mob.yr) * 24.0, 0.0);
            rows.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"id={MobSync.GetSyncIdForDiagnostics(mob)} type={type} px={F(x)} py={F(y)} life={Safe(() => mob.life, -1)} elite={(Safe(() => mob.elite, false) ? 1 : 0)} boss={(BossSyncHelpers.IsBossMob(mob) ? 1 : 0)} aiLocked={(Safe(() => mob.aiLocked(), false) ? 1 : 0)} localAuth={(MobSync.IsClientLocalAuthorityForDiagnostics(mob) ? 1 : 0)} tgt={TargetOf(mob)}"));
        }

        rows.Sort(StringComparer.Ordinal);
        output.Append("count=").Append(rows.Count).AppendLine();
        foreach (var row in rows)
            output.AppendLine(row);
    }

    /// <summary>Who this enemy is going after: me (this machine's hero), remote (the other player), none.</summary>
    private static string TargetOf(Mob mob)
    {
        var target = Safe<Entity?>(() => mob.aTarget, null);
        if (target == null)
            return "none";
        if (ReferenceEquals(target, ModEntry.me))
            return "me";
        var name = target.GetType().Name;
        return name.Contains("King", StringComparison.Ordinal) || name.Contains("Ghost", StringComparison.Ordinal) ? "remote" : name;
    }

    private static void WriteDoors(StringBuilder output, Level? level)
    {
        var entities = level?.entities;
        if (entities == null) { output.AppendLine("ERR no level"); return; }

        var rows = new List<string>();
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is not Door door || Safe(() => door.destroyed, true))
                continue;

            rows.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"door type={door.GetType().Name} cell={door.cx:0000}:{door.cy:0000} locked={(Safe(() => door.locked, false) ? 1 : 0)} closed={(Safe(() => door._closed, false) ? 1 : 0)} broken={(Safe(() => door.broken, false) ? 1 : 0)}"));
        }

        rows.Sort(StringComparer.Ordinal);
        output.Append("count=").Append(rows.Count).AppendLine();
        foreach (var row in rows)
            output.AppendLine(row);
    }

    private static void WriteInteractives(StringBuilder output, Level? level)
    {
        var entities = level?.entities;
        if (entities == null) { output.AppendLine("ERR no level"); return; }

        var rows = new List<string>();
        for (var i = 0; i < entities.length; i++)
        {
            var entity = entities.getDyn(i);
            switch (entity)
            {
                case HiddenTrigger trigger when !Safe(() => trigger.destroyed, true):
                    rows.Add($"trigger id={Safe(() => trigger.genericEventId?.ToString(), null) ?? "-"} cell={trigger.cx:0000}:{trigger.cy:0000} used={(Safe(() => trigger.used, false) ? 1 : 0)}");
                    break;

                case ZDoor zDoor when !Safe(() => zDoor.destroyed, true):
                    rows.Add($"zdoor type={zDoor.GetType().Name} cell={zDoor.cx:0000}:{zDoor.cy:0000} lock={(Safe(() => zDoor.lockZDoor, false) ? 1 : 0)} open={(zDoor is RunicZDoor runic ? (Safe(() => runic.isOpen, false) ? "1" : "0") : "-")}");
                    break;

                case BreakableWall wall when !Safe(() => wall.destroyed, true):
                    rows.Add($"wall cell={wall.cx:0000}:{wall.cy:0000} broken={(Safe(() => wall.broken, false) ? 1 : 0)}");
                    break;

                case Entity other when !Safe(() => other.destroyed, true):
                {
                    var name = other.GetType().Name;
                    if (name.Contains("Exit", StringComparison.Ordinal) ||
                        name.Contains("Teleport", StringComparison.Ordinal) ||
                        name.Contains("Portal", StringComparison.Ordinal))
                    {
                        rows.Add($"exit type={name} cell={other.cx:0000}:{other.cy:0000}");
                    }
                    break;
                }
            }
        }

        rows.Sort(StringComparer.Ordinal);
        output.Append("count=").Append(rows.Count).AppendLine();
        foreach (var row in rows)
            output.AppendLine(row);
    }
}
