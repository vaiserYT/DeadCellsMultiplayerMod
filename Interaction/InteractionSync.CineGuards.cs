using dc;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using Serilog;

namespace DeadCellsMultiplayerMod.Interaction;

/// <summary>
/// Cutscenes that assume the single-player order of events.
/// </summary>
/// <remarks>
/// The Nunchuck Pan intro (HiddenTrigger "nunchuckPanCine") takes the level's first Pitcher and
/// first ThrowableMushroom and locks their AI, with no null check: alone, the player can never
/// reach those enemies before the trigger. In co-op the other player can kill them first, and the
/// game then crashes ("Null access .lockAiS") the moment this player walks into the trigger.
/// When either actor is gone the trigger is consumed without starting the intro; there is nothing
/// left for it to introduce.
/// </remarks>
public partial class InteractionSync
{
    private const string NunchuckPanCineEventId = "nunchuckPanCine";

    private void Hook_HiddenTrigger_trigger(Hook_HiddenTrigger.orig_trigger orig, HiddenTrigger self, Entity by)
    {
        var skip = false;
        try
        {
            skip = ShouldSkipActorlessCine(self);
        }
        catch (Exception ex)
        {
            Log.Warning("[NetMod][Cine] trigger guard failed: {Message}", ex.Message);
        }

        if (skip)
        {
            try
            {
                self.used = true;
            }
            catch
            {
            }
            return;
        }

        orig(self, by);
    }

    private static bool ShouldSkipActorlessCine(HiddenTrigger trigger)
    {
        if (trigger == null || trigger.used)
            return false;

        var eventId = trigger.genericEventId?.ToString();
        if (!string.Equals(eventId, NunchuckPanCineEventId, StringComparison.Ordinal))
            return false;

        var level = Game.Class.ME?.curLevel;
        if (level == null)
            return false;

        var hasPitcher = HasLiveEntity<dc.en.mob.Pitcher>(level);
        var hasMushroom = HasLiveEntity<dc.en.mob.ThrowableMushroom>(level);
        if (hasPitcher && hasMushroom)
            return false;

        Log.Information(
            "[NetMod][Cine] skipping the Nunchuck Pan intro: its enemies are already gone (pitcher={Pitcher} mushroom={Mushroom})",
            hasPitcher,
            hasMushroom);
        return true;
    }

    /// <summary>Test harness: what the Nunchuck Pan guard sees in the current level.</summary>
    internal static string DescribeCineGuard()
    {
        var level = Game.Class.ME?.curLevel;
        if (level == null)
            return "ERR no level";
        return $"pitcherClid={dc.en.mob.Pitcher.Class.__clid} {DescribeClass(level, dc.en.mob.Pitcher.Class.__clid)} " +
               $"mushroomClid={dc.en.mob.ThrowableMushroom.Class.__clid} {DescribeClass(level, dc.en.mob.ThrowableMushroom.Class.__clid)} " +
               $"vanillaKeys 33887:{DescribeClass(level, 33887)} 55332:{DescribeClass(level, 55332)} " +
               $"hiddenTriggerClid={HiddenTrigger.Class.__clid} {DescribeClass(level, HiddenTrigger.Class.__clid)} " +
               $"firstHiddenTrigger.getCLID={FirstInstanceClid<HiddenTrigger>(level)} {DescribeClass(level, FirstInstanceClid<HiddenTrigger>(level))}";
    }

    private static int FirstInstanceClid<T>(Level level) where T : Entity
    {
        var entities = level.entities;
        if (entities == null)
            return -1;
        for (var i = 0; i < entities.length; i++)
        {
            if (entities.getDyn(i) is T e)
                return e.getCLID();
        }
        return -1;
    }

    private static string DescribeClass(Level level, int clid)
    {
        if (level.entitiesByClass?.get(clid) is not ArrayObj entries)
            return "list=null";
        var live = 0;
        for (var i = 0; i < entries.length; i++)
        {
            if (entries.getDyn(i) is Entity e && !e.destroyed)
                live++;
        }
        return $"list={entries.length} live={live}";
    }

    /// <summary>
    /// The cutscene needs at least one enemy of this type in the level. Scans the entity list by
    /// type: <c>Class.__clid</c> is not the key the game files <c>entitiesByClass</c> under.
    /// </summary>
    private static bool HasLiveEntity<T>(Level level) where T : Entity
    {
        foreach (var e in DeadCellsMultiplayerMod.Tools.LevelEntityScan.OfType<T>(level))
        {
            if (!e.destroyed)
                return true;
        }
        return false;
    }
}
