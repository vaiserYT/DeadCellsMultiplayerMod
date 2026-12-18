#if DCMM_BETA
using System.Runtime.InteropServices;
using dc.en;
using dc.en.inter;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using static DeadCellsMultiplayerMod.Tools.PlatformRoute;

namespace DeadCellsMultiplayerMod.Tools;

internal static partial class TestPlayer
{
    private const uint Left = 1, Right = 2, Up = 4, Down = 8, Jump = 16, Roll = 32, Attack = 64,
        Use = 1024, Skip = 16384, Confirm = 32768;
    private static PlatformRoute? _route;
    private static nint _level;
    private static Cell _goal;
    private static Exit? _exit;
    private static Door? _waitingDoor;
    private static Cell? _plate;
    private static string _state = "idle";
    private static List<Step> _steps = [];
    private static int _index, _replans, _attacks, _scrolls;
    private static long _deadline, _stepSince, _nextSense, _nextUse, _combatSince;
    private static long _launch, _settled;
    private static readonly HashSet<Cell> _detours = [];
    private static readonly Dictionary<(Cell, Cell), int> _failures = [];
    private static uint _reaction;
    private static bool _reading;
    private static List<Door> _doors = [];
    private static List<UpgradeShrine> _shrines = [];
    private static List<ItemDrop> _scrollDrops = [];
    private static List<Mob> _mobs = [];
    private static long _refresh;
    private static object Status()
    {
        var hero = ModEntry.me;
        return new
        {
            state = _state,
            active = _route != null,
            held = _held,
            shot = TestShot.Status,
            x = hero?.cx,
            y = hero?.cy,
            xr = hero?.xr,
            yr = hero?.yr,
            dy = hero?.dy,
            goal = _goal,
            remaining = _steps.Count - _index,
            next = _index < _steps.Count ? _steps[_index].To : (Cell?)null,
            plate = _plate,
            replans = _replans,
            attacks = _attacks,
            scrolls = _scrolls
        };
    }

    private static void Stop(string reason)
    {
        _state = reason;
        _route = null;
        _exit = null;
        _waitingDoor = null;
        _plate = null;
        _steps = [];
        _index = 0;
        _doors.Clear();
        _shrines.Clear();
        _scrollDrops.Clear();
        _mobs.Clear();
        Keys(0);
    }

    private static (int w, int h, int[] cells) Grid(dc.pr.Level level)
    {
        var map = level.map;
        int w = map.wid, h = map.hei;
        var grid = map.collisions;
        if (w <= 0 || h <= 0 || (long)w * h > 2000000 || grid.length < w * h || grid.bytes == 0)
            throw new InvalidOperationException("invalid map");
        var cells = new int[w * h];
        Marshal.Copy(grid.bytes, cells, 0, cells.Length);
        return (w, h, cells);
    }

    private static object Map()
    {
        if (ModEntry.me?._level is not { } level) return "ERR no level";
        var (w, h, cells) = Grid(level);
        var rows = new string[h];
        for (int y = 0; y < h; y++)
        {
            var row = new char[w];
            for (int x = 0; x < w; x++)
            {
                int t = cells[y * w + x];
                row[x] = (t & 8) != 0 ? '=' : (t & 64) != 0 ? 'r' : (t & 1) != 0 ? '#' :
                    (t & 16) != 0 ? 'H' : (t & 512) != 0 ? '/' : '.';
            }
            rows[y] = new string(row);
        }
        return new
        {
            w,
            h,
            rows,
            shrines = LevelEntityScan.OfType<UpgradeShrine>(level)
            .Where(s => !s.destroyed && s.item != null).Select(s => new { s.cx, s.cy }).ToArray()
        };
    }

    private static object Start(Cell? target, string? dest)
    {
        Stop("idle");
        if (ModEntry.me is not { _level: { } level } hero || hero.life <= 0) return "ERR no hero";
        if (dest != null)
        {
            var exits = LevelEntityScan.OfType<Exit>(level)
                .Where(e => !e.destroyed && !e.locked && (target is { } address ?
                    e.cx == address.X && e.cy == address.Y : e.destLevel?.ToString() == dest)).ToArray();
            if (exits.Length == 0) return "ERR no unlocked exit, see exitmap";
            _exit = exits.MinBy(e => Math.Abs(e.cx - hero.cx) + Math.Abs(e.cy - hero.cy))!;
            target = new(_exit.cx, _exit.cy);
        }
        var route = NavigationMap(level);
        if (target is not { } cell || route.Snap(cell, 2) is not { } goal)
        { Stop("invalid goal"); return "ERR no floor at target"; }
        _goal = goal;
        _level = level.HashlinkPointer;
        _route = route;
        _replans = _attacks = _scrolls = 0;
        _detours.Clear();
        _failures.Clear();
        _reading = false;
        _reaction = 0;
        _refresh = _nextSense = _nextUse = _combatSince = 0;
        long now = Environment.TickCount64;
        _deadline = now + 240000;
        _shrines = LevelEntityScan.OfType<UpgradeShrine>(level);
        Plan(hero, now);
        return Status();
    }

    private static PlatformRoute NavigationMap(dc.pr.Level level, Door? considerOpen = null)
    {
        var (w, h, cells) = Grid(level);
        _doors = LevelEntityScan.OfType<Door>(level);
        foreach (var door in _doors)
        {
            if (door.destroyed || door.cx < 0 || door.cx >= w) continue;
            for (int y = door.cy; y >= 0 && y > door.cy - 5 && y < h; y--)
            {
                int i = y * w + door.cx;
                if (door.HashlinkPointer == considerOpen?.HashlinkPointer || door.openFactor > .8) cells[i] = 0;
                else if (door.locked) cells[i] = 3;
                else if ((cells[i] & 3) == 1) cells[i] = 0;
            }
        }
        return new PlatformRoute(w, h, cells);
    }

    private static List<Step>? ViaPlate(Hero hero, Cell start)
    {
        // Test a hypothetical opening in our grid only. Wait for the real door
        // to move before planning the rest of the route from the live map.
        foreach (var plate in LevelEntityScan.OfType<PressurePlate>(hero._level))
        {
            if (plate.destroyed || !plate.active || plate.multiUse) continue;
            var doors = _doors.OfType<dc.en.inter.door.TriggeredDoor>().Where(d => !d.destroyed);
            var trigger = plate.triggerId?.ToString();
            // Anonymous plates use a proximity score in PressurePlate.execute.
            // This is a route candidate only. A platform may win instead, so
            // Follow still waits for the chosen door to actually open.
            var door = trigger == null
                ? doors.MinBy(d => PlateDistance(new(plate.cx, plate.cy), new(d.cx, d.cy)))
                : doors.FirstOrDefault(d => d.triggerId?.ToString() == trigger && d.locked && d.openFactor < .1);
            if (door == null || !door.locked || door.openFactor >= .1 ||
                _route!.Snap(new(plate.cx, plate.cy), 1) is not { } target ||
                _route.Plan(start, target) is not { } steps ||
                NavigationMap(hero._level, door).Plan(target, _goal) == null) continue;
            _waitingDoor = door;
            _plate = target;
            return steps;
        }
        return null;
    }

    private static void Plan(Hero hero, long now)
    {
        var route = _route!;
        var start = route.Snap(new(hero.cx, hero.cy), 4);
        if (start == null) { Stop("no floor"); return; }
        var steps = route.Plan(start.Value, _plate ?? _goal);
        if (steps == null && _plate == null) steps = ViaPlate(hero, start.Value);
        if (steps == null)
        { Stop("no path"); return; }
        if (_exit != null && _plate == null)
        {
            // Small detours only. Require a viable return path from the shrine.
            foreach (var shrine in _shrines)
            {
                if (shrine.destroyed || shrine.item == null) continue;
                var pos = new Cell(shrine.cx, shrine.cy);
                if (_detours.Contains(pos) || !steps.Any(s => s.To.Distance(pos) <= 9) ||
                    route.Snap(pos, 1) is not { } floor || floor == start.Value ||
                    route.Plan(start.Value, floor) is not { } there ||
                    route.Plan(floor, _goal) is not { } onward ||
                    there.Sum(s => s.Cost) + onward.Sum(s => s.Cost) > steps.Sum(s => s.Cost) + 260) continue;
                _detours.Add(pos);
                steps = [.. there, .. onward];
                break;
            }
        }
        _steps = steps;
        BeginStep(now);
        _index = 0;
        _state = "planned";
    }

    private static void BeginStep(long now)
    {
        _stepSince = now;
        _launch = _settled = 0;
    }

    private static uint Face(double dx) => dx < -.17 ? Left : dx > .17 ? Right : 0;

    private static void Follow(long now)
    {
        var hero = ModEntry.me;
        if (hero?._level is not { } level || level.HashlinkPointer != _level) { Stop("level changed"); return; }
        if (hero.destroyed || hero.life <= 0 || now > _deadline) { Stop(hero.life <= 0 ? "dead" : "timeout"); return; }
        if (level.game.curCine is { } cine)
        {
            _stepSince = now;
            _state = cine.GetType().Name;
            if (cine is dc.cine.TierItemFound)
            {
                _reading = true;
                Keys(now % 400 < 140 ? Confirm : 0);
            }
            else Keys(cine.GetType() == typeof(dc.GameCinematic) ? Skip : 0);
            return;
        }
        if (_reading) { _scrolls++; _reading = false; }
        if (_waitingDoor is { } door && (door.destroyed || door.openFactor > .8 || !door.locked))
        {
            _plate = null;
            _waitingDoor = null;
            _route = NavigationMap(level);
            Keys(0);
            Plan(hero, now);
            return;
        }
        if (now >= _nextSense)
        {
            _nextSense = now + 70;
            _reaction = React(hero, now);
        }
        if (_reaction != 0 || _state == "fighting" && now < _nextSense)
        {
            Keys(_reaction);
            _stepSince = now;
            return;
        }
        double x = hero.cx + hero.xr;
        var here = new Cell(hero.cx, hero.cy);
        bool grounded = Math.Abs(hero.dy) < .02 && hero.yr >= .92;
        while (_index < _steps.Count)
        {
            var current = _steps[_index];
            bool climbed = current.Action == Move.Climb && here.X == current.To.X &&
                (current.To.Y < current.From.Y ? here.Y <= current.To.Y : here.Y >= current.To.Y);
            if (here != current.To && !climbed) break;
            if (!grounded && current.Action is Move.Jump or Move.Fall or Move.Drop && now - _stepSince < 1200)
            {
                Keys(Face(current.To.X + .5 - x));
                return;
            }
            _index++;
            BeginStep(now);
            if (current.Action != Move.Walk) _nextSense = 0;
        }
        if (_index >= _steps.Count)
        {
            if (_plate is { } plate)
            {
                _state = "pressure plate";
                Keys(Face(plate.X + .5 - x));
                if (now - _stepSince > 2500) Stop("door stayed closed");
                return;
            }
            if (here != _goal)
            {
                Keys(Face(_goal.X + .5 - x));
                if (now - _stepSince > 1000) { if (++_replans > 30) Stop("stuck"); else Plan(hero, now); }
                return;
            }
            if (now - _stepSince < 160) { Keys(0); return; }
            if (_exit == null) { Stop("arrived"); return; }
            if (_exit.destroyed || _exit.locked) { Stop("exit locked"); return; }
            _state = "at exit";
            Keys(now - _stepSince < 340 ? Use : 0);
            return;
        }
        var step = _steps[_index];
        long elapsed = now - _stepSince;
        if (elapsed > (step.Action is Move.Fall or Move.Drop ? 2800 : 1550) ||
            step.Action == Move.Walk && here.Distance(step.To) > 2 && elapsed > 180 ||
            step.Action == Move.Jump && _launch != 0 && now - _launch > 800 && grounded)
        {
            if (++_replans > 30) { Stop("stuck"); return; }
            var key = (step.From, step.To);
            _failures[key] = _failures.GetValueOrDefault(key) + 1;
            if (_failures[key] >= 2) _route!.Blocked.Add(key);
            Keys(0);
            Plan(hero, now);
            return;
        }
        uint dir = Face(step.To.X + .5 - x);
        _state = step.Action.ToString();
        if (step.Action != Move.Climb && _route!.OnLadder(here) && !grounded && Math.Abs(hero.dy) < .001 &&
            elapsed < 500)
        {
            Keys(Down);
            return;
        }
        switch (step.Action)
        {
            case Move.Jump:
                int rise = step.From.Y - step.To.Y;
                int span = Math.Abs(step.From.X - step.To.X);
                if (_launch == 0)
                {
                    // Release jump and settle at the launch point, even after a ledge
                    // grab. Holding the previous jump prevents the next key-down.
                    double offset = step.From.X + .5 - x;
                    if (!grounded || Math.Abs(offset) > .46)
                    {
                        _settled = 0;
                        Keys(Face(offset));
                        return;
                    }
                    if (_settled == 0) _settled = now;
                    if (now - _settled < 74) { Keys(0); return; }
                    _launch = now;
                }
                long air = now - _launch;
                int delay = rise >= 4 ? Math.Clamp(445 - 80 * span, 0, 340) : 0;
                if (_failures.ContainsKey((step.From, step.To))) delay = Math.Max(0, delay - 85);
                if (air < delay) dir = 0;
                if (air < 160 || (rise >= 2 || span >= 5) && air is >= 240 and < 475) dir |= Jump;
                break;
            case Move.Drop:
                if (elapsed < 180) dir |= Down | Jump;
                break;
            case Move.Fall:
                // Steering back as soon as the actor leaves the tile grabs the
                // same ledge. Clear it first, then align with the landing.
                if (here.Y <= step.From.Y + 2)
                {
                    int sign = Math.Sign(step.To.X - step.From.X);
                    dir = (x - step.To.X - .5) * sign < .5 ? Face(sign) : 0;
                }
                break;
            case Move.Climb:
                dir |= step.From.Y < step.To.Y ? Down : Up;
                break;
            case Move.Roll:
                if (elapsed < 170) dir |= Roll;
                break;
        }
        Keys(dir);
    }

    private static uint React(Hero hero, long now)
    {
        if (now >= _refresh)
        {
            _refresh = now + 1250;
            _mobs = LevelEntityScan.OfType<Mob>(hero._level);
            _shrines = LevelEntityScan.OfType<UpgradeShrine>(hero._level);
            _scrollDrops = LevelEntityScan.OfType<ItemDrop>(hero._level).Where(d => !d.destroyed &&
                d.item?.getItemKind()?.ToString() is "AnyUp" or "AllUp" or "BTUp" or "BSUp" or "TSUp" or
                "BrutalityUp" or "TacticUp" or "SurvivalUp" or "QuarterUp").ToList();
        }
        if (now >= _nextUse && Math.Abs(hero.dy) < .04)
        {
            foreach (var drop in _scrollDrops)
                if (!drop.destroyed && !drop.pickLocked && Math.Abs(hero.cx - drop.cx) <= 1 &&
                    Math.Abs(hero.cy - drop.cy) <= 1 && drop.canBeActivated(hero))
                { _state = "scroll"; _nextUse = now + 800; return Use; }
            foreach (var shrine in _shrines)
                if (!shrine.destroyed && shrine.item != null && Math.Abs(hero.cx - shrine.cx) <= 1 &&
                    Math.Abs(hero.cy - shrine.cy) <= 1 && shrine.canBeActivated(hero))
                { _state = "scroll"; _nextUse = now + 800; return Use; }
            foreach (var door in _doors)
                if (!door.destroyed && !door.locked && door.openFactor < .1 && Math.Abs(hero.cx - door.cx) <= 1 &&
                    Math.Abs(hero.cy - door.cy) <= 1 && door.canBeActivated(hero))
                { _state = "door"; _nextUse = now + 650; return Use; }
        }
        Mob? nearest = null;
        double dx = 3.3;
        foreach (var m in _mobs)
        {
            if (m.destroyed || ModEntry.IsSkillActor(m) || Math.Abs(m.cy - hero.cy) > 1 || m.life <= 0) continue;
            double diff = m.cx + m.xr - hero.cx - hero.xr;
            if (Math.Abs(diff) >= Math.Abs(dx) || _route!.WallBetween(new(hero.cx, hero.cy), new(m.cx, m.cy)) ||
                !MobSyncPrimitives.IsMobHostileToPlayers(m)) continue;
            dx = diff;
            nearest = m;
        }
        if (nearest != null)
        {
            if (_combatSince == 0) _combatSince = now;
            if (now - _combatSince < 7000)
            {
                _state = "fighting";
                bool strike = (now - _combatSince) % 320 < 185;
                if (strike && (_held & Attack) == 0) _attacks++;
                return Face(dx) | (strike ? Attack : 0);
            }
        }
        else _combatSince = 0;
        _state = "moving";
        return 0;
    }
}
#endif
