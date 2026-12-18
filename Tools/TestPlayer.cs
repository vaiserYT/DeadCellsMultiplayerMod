#if DCMM_BETA
using DeadCellsMultiplayerMod.LocalCoop;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Tools;

internal static partial class TestPlayer
{
    private static uint _held;
    private static long _until;
    private static readonly string[] Actions = ["left","right","up","down","jump","roll","primary","secondary",
        "skill1","skill2","use","heal","hom","map","menu","confirm","camleft","camright","camup","camdown","swap","alt","ping","sync"];

    private static void Keys(uint mask)
    {
        if (LocalSeat.Current is { } seat) seat.TestHold(mask, 130);
        else
            for (int i = 0; i < Actions.Length; i++)
                if (((mask ^ _held) & (1u << i)) != 0)
                    TestHarness.DispatchGameKey(LocalControls.Output[i], (mask & (1u << i)) != 0);
        _held = mask;
    }

    internal static object Command(string[] args)
    {
        switch (args)
        {
            case ["bot", "skin" or "head", var body]:
            {
                if (ModEntry.me is not { } hero || hero._level?.game?.user is not { } user)
                    return "ERR no active run";
                var group = args[1] == "skin" ? 13 : 14;
                if (!TestWeapons.IsCosmetic(body, group)) return "ERR invalid cosmetic";
                if (group == 13) hero.applySkin(body.AsHaxeString());
                else if (user.heroHeadSkin?.ToString() != body)
                {
                    hero.heroHead.dispose();
                    user.heroHeadSkin = body.AsHaxeString();
                    hero.heroHead = hero.createHead();
                    bool flag = false;
                    hero.heroHead.init(hero._level, null, ref flag);
                    hero.heroHead.heroHasHead = hero.getSkinInfo()?.head ?? true;
                }
                return "OK";
            }
            case ["skillprobe"]: return ModEntry.Instance?.SkillProbe() ?? "ERR no game";
            case ["skilllist"]: return TestWeapons.SkillList();
            case ["equipskill", var slot, var id] when int.TryParse(slot, out int i): return TestWeapons.EquipSkill(i, id);
            case ["bot", "shot"]: return TestShot.Request();
            case ["bot", "deaths"]: return TestDeaths.Read();
            case ["bot", "deaths", "on"]: return TestDeaths.Set(true);
            case ["bot", "deaths", "off"]: return TestDeaths.Set(false);
            case ["bot", "deaths", "shot"]: return TestDeaths.Arm();
            case ["bot", "status"]: return Status();
            case ["bot", "stop"]: Stop("stopped"); return Status();
            case ["bot", "map"]: return Map();
            case ["bot", "start", var dest]: return Start(null, dest);
            case ["bot", "exit", var ex, var ey] when int.TryParse(ex, out int tx) && int.TryParse(ey, out int ty):
                return Start(new(tx, ty), "");
            case ["bot", "go", var x, var y] when int.TryParse(x, out int cx) && int.TryParse(y, out int cy):
                return Start(new(cx, cy), null);
            case ["bot", "key", var ms, ..] when args.Length >= 4 && int.TryParse(ms, out int duration) && duration is >= 1 and <= 5000:
                uint mask = 0;
                foreach (var action in args.Skip(3))
                {
                    var index = Array.IndexOf(Actions, action);
                    if (index < 0) return "ERR unknown action";
                    mask |= 1u << index;
                }
                Stop("manual");
                _until = Environment.TickCount64 + duration;
                Keys(mask);
                return "OK";
            default: return "ERR bot command";
        }
    }

    internal static void Tick(long now)
    {
        TestDeaths.Tick();
        try
        {
            if (_route != null) Follow(now);
            else if (_held != 0) Keys(now >= _until ? 0 : _held);
        }
        catch (Exception e) { Stop("error " + e.Message); }
    }
}
#endif
