using System.Globalization;
using System.Runtime.CompilerServices;
using dc.cine;
using dc.en;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using DeadCellsMultiplayerMod.Tools;

namespace DeadCellsMultiplayerMod.Mobs.Bosses;

/// <summary>The hands and eye are separate mobs, but their state transitions
/// are driven by damage callbacks which never run on a passive replica.</summary>
internal static class GiantArenaSync
{
    [Flags]
    internal enum Pose
    {
        None = 0, LeftDown = 1, RightDown = 2, EyeOpen = 4, RightEye = 8,
        Intro = 16, Fighting = 32, Death = 64, Death4 = 128
    }

    private sealed class Encounter
    {
        public bool IntroSeen;
        public bool DeathStarted;
    }

    private static readonly ConditionalWeakTable<Giant, Encounter> Encounters = new();
    // Preparing a hand directly bypasses HandBase.startAction, where vanilla
    // draws a pattern. The delayed execute callback dereferences shootGrid.wid.
    // Carry the selected pattern on the same reliable event as the attack.
    private const string Grid = "shootGrid";
    internal static string WithPattern(Mob mob, string skill)
    {
        if (mob is not HandBase hand || !skill.EndsWith(Grid, StringComparison.OrdinalIgnoreCase) ||
            hand.shootGrid is not { } grid || grid.hei != 5 || grid.wid is not (13 or 14)) return skill;

        Span<char> cells = stackalloc char[grid.wid * 5];
        for (int y = 0; y < 5; y++)
            for (int x = 0; x < grid.wid; x++)
                cells[y * grid.wid + x] = grid.get(x, y) ? '1' : '0';
        return skill + "~" + cells.ToString();
    }

    internal static bool ValidPattern(ReadOnlySpan<char> cells)
        => cells.Length is 65 or 70 && cells.IndexOfAnyExcept('0', '1') < 0;

    internal static bool PreparePattern(Mob mob, ref string skill)
    {
        if (mob is not HandBase hand) return true;
        var separator = skill.IndexOf('~');
        var name = separator < 0 ? skill : skill[..separator];
        if (!name.EndsWith(Grid, StringComparison.OrdinalIgnoreCase)) return true;
        if (separator < 0) return false;
        var cells = skill.AsSpan(separator + 1);
        if (!ValidPattern(cells)) return false;
        var grid = new dc.hl.types.ArrayBytes_Int();
        foreach (var bit in cells) grid.push(bit - '0');
        hand.shootGrid = new ShootGridPattern(grid, cells.Length / 5, 5);
        skill = name;
        return true;
    }

    internal static bool OwnsActor(Mob mob)
        => mob is Giant or HandBase or Eye &&
           dc.pr.Game.Class.ME?.curCine is { destroyed: false } cine &&
           cine is EnterGiantRoom or EnterModifiedGiantRoom or GiantDeath or GiantDeath4;

    internal static Pose Read(Giant giant)
    {
        var state = Encounters.GetOrCreateValue(giant);
        var cine = dc.pr.Game.Class.ME?.curCine;
        if (cine is { destroyed: false })
        {
            if (cine is GiantDeath4) return Pose.Death4;
            if (cine is GiantDeath) return Pose.Death;
            if (cine is EnterGiantRoom or EnterModifiedGiantRoom)
            {
                state.IntroSeen = true;
                return Pose.Intro;
            }
        }

        var pose = state.IntroSeen ? Pose.Fighting : Pose.None;
        if (giant.leftHand?.curAction?.Index == GHAction.Indexes.GH_Grounded) pose |= Pose.LeftDown;
        if (giant.rightHand?.curAction?.Index == GHAction.Indexes.GH_Grounded) pose |= Pose.RightDown;
        if (giant.eye is { poppedOut: true } eye)
            pose |= Pose.EyeOpen | (eye.right ? Pose.RightEye : Pose.None);
        return pose;
    }

    internal static bool TryParse(string payload, out Pose pose)
    {
        pose = Pose.None;
        var start = payload.IndexOf(".gi:", StringComparison.Ordinal);
        if (start < 0) return false;
        var token = payload.AsSpan(start + 4);
        int end = token.IndexOf('.');
        if (!byte.TryParse(end < 0 ? token : token[..end], NumberStyles.None,
                CultureInfo.InvariantCulture, out var value)) return false;
        pose = (Pose)value;
        return pose is Pose.None or Pose.Intro or Pose.Death or Pose.Death4 ||
               (value >= (int)Pose.Fighting && value < 48 &&
                (!pose.HasFlag(Pose.RightEye) || pose.HasFlag(Pose.EyeOpen)));
    }

    internal static void Apply(Giant giant, string payload)
    {
        if (!TryParse(payload, out var pose) || pose is Pose.None or Pose.Intro) return;
        try
        {
            var game = dc.pr.Game.Class.ME;
            if (game?.hero == null || game.curLevel != giant._level || giant.life <= 0) return;
            var state = Encounters.GetOrCreateValue(giant);
            if (state.DeathStarted) return;
            if (game.curCine is { destroyed: false } cine)
            {
                if (cine is GiantDeath or GiantDeath4) state.DeathStarted = true;
                else if (cine is EnterGiantRoom or EnterModifiedGiantRoom)
                    cine.onExit();
                return;
            }
            if (pose is Pose.Death or Pose.Death4)
            {
                if (giant.eye == null || giant.leftHand == null || giant.rightHand == null) return;
                state.DeathStarted = true;
                giant.leftHand.resetAction();
                giant.rightHand.resetAction();
                giant.eye.life = 1;
                if (pose == Pose.Death4) _ = new GiantDeath4(game.hero);
                else _ = new GiantDeath(game.hero);
                return;
            }

            int charges = payload.IndexOf(".gc:", StringComparison.Ordinal);
            if (charges >= 0 && payload.Length >= charges + 6)
            {
                SetCharges(giant, giant.leftHand, false, payload[charges + 4] - '0');
                SetCharges(giant, giant.rightHand, true, payload[charges + 5] - '0');
            }

            SetGrounded(giant.leftHand, pose.HasFlag(Pose.LeftDown));
            SetGrounded(giant.rightHand, pose.HasFlag(Pose.RightDown));
            if (giant.eye is not { } eye) return;
            var right = pose.HasFlag(Pose.RightEye);
            if (pose.HasFlag(Pose.EyeOpen))
            {
                if (!eye.poppedOut || eye.right != right) eye.popOut(right);
            }
            else if (eye.poppedOut) eye.popIn();
        }
        catch (Exception ex) { HookGuard.Report("Giant.apply", ex); }
    }

    private static void SetCharges(Giant giant, Hand? hand, bool right, int charges)
    {
        if (hand == null || hand.destroyed || charges is < 0 or > 3) return;
        hand.superCharges = charges;
        if ((right ? giant.rightSuperCharges : giant.leftSuperCharges) == charges) return;
        bool showFx = false;
        giant.updateSuperCharges(right, charges, HaxeProxy.Runtime.Ref<bool>.From(ref showFx));
    }

    private static void SetGrounded(Hand? hand, bool down)
    {
        if (hand == null || hand.destroyed || (hand.curAction?.Index == GHAction.Indexes.GH_Grounded) == down) return;
        if (down) hand.setAction(new GHAction.GH_Grounded());
        else hand.resetAction();
    }

    internal static void FinishDeath(Mob mob)
    {
        if (mob is not Giant || dc.pr.Game.Class.ME?.curCine is not { destroyed: false } cine ||
            cine is not (GiantDeath or GiantDeath4)) return;
        try { cine.onExit(); }
        catch (Exception ex) { HookGuard.Report("Giant.finish", ex); }
    }
}
