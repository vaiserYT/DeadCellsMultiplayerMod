using dc.en;
using dc.en.inter;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using ModCore.Utilities;

namespace CoopFixes;

public sealed partial class Entry
{
    private static readonly Func<bool> Down = Bind<Func<bool>>(typeof(ModEntry), "IsLocalPlayerDowned");
    private static readonly Func<ModEntry, NetNode, bool> PartnerAlive =
        Bind<Func<ModEntry, NetNode, bool>>(typeof(ModEntry), "HasAliveRemoteTeammate");
    private static readonly System.Reflection.FieldInfo PositionLock = Field(typeof(ModEntry), "_postReviveLockUntilTicks");
    private static readonly Func<bool> Restarting = Bind<Func<bool>>(typeof(ModEntry), "get_TeamRestartInProgress");
    private static readonly Action<ModEntry, NetNode, int> StandUp =
        Bind<Action<ModEntry, NetNode, int>>(typeof(ModEntry), "ReviveLocalPlayer");
    private static readonly Action<IEnumerable<string>> WriteRunes =
        Bind<Action<IEnumerable<string>>>(ModType("AdvancedCoop.CoopAdvancedHardening"), "WriteUnlockRecord");
    private static readonly Func<string, bool> FinaleMarker =
        Bind<Func<string, bool>>(ModType("Mobs.Bosses.BossFinaleSync"), "HasMarker");
    private static readonly System.Reflection.FieldInfo DamageDepth =
        Field(ModType("Mobs.MobsSynchronization.MobLifecycle"), "s_clientOnDamageDepth");

    private static void InstallFinale()
    {
        Hook_KingsHand.tryToPreventDeath += (orig, hand, attack, previousLife) =>
        {
            // The vanilla lethal hit deliberately leaves one HP and uses the
            // hero as an actor. A corpse cinematic must release that actor first.
            if (ModEntry._net is { IsHost: true } net) PrepareActor(net, hand);
            else if (ModEntry._net is { IsHost: false, IsAlive: true, HasRemote: true } &&
                CoopRules.DeferPredictedFinale(hand._level?.map?.id?.ToString(), (int)DamageDepth.GetValue(null)!))
            {
                // Native tryToPreventDeath sets life to one AND locks the AI.
                // Match its return value and life for the outgoing damage hint,
                // but let DCMM restore the replica's HP after onDamage. Only
                // BossFinaleSync.TryStart (outside onDamage) may begin the scene.
                hand.life = 1;
                Log.Information("[CoopFixes] Waiting for host confirmation of KingsHand finale");
                return true;
            }
            return orig(hand, attack, previousLife);
        };
        Hook_Throne.nextScene += (orig, throne, hero) =>
        {
            orig(throne, hero);
            try
            {
                if (ModEntry._net is not { IsAlive: true } net ||
                    hero.HashlinkPointer != ModEntry.me?.HashlinkPointer ||
                    throne._level?.map?.id?.ToString() != "Throne" || !throne.kingIsDead()) return;
                var game = throne._level.game;
                if (!game.user.itemMeta.hasPermanentItem("HomKey".AsHaxeString())) return;
                WriteRunes(["HomKey"]);
                if (net.IsHost && net.HasRemote)
                    net.SendInterFixture(ThroneEvent, throne.cx, throne.cy, $"hom:{game.data.gameSeed}", LevelKey());
                Log.Information("[CoopFixes] Recorded HomKey after the king scene");
            }
            catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Recording the throne reward"); }
        };
    }

    private static void BeforeReplicaFinale(Mob __0, string __1)
    {
        // A predicted local hit is insufficient. Wait for bf:1 from the host.
        if (ModEntry._net is { IsHost: false } net && __0 is KingsHand { life: 1 } hand &&
            !string.IsNullOrEmpty(__1) && FinaleMarker(__1)) PrepareActor(net, hand);
    }

    private static void PrepareActor(NetNode net, KingsHand hand)
    {
        try
        {
            if (!net.IsAlive || !net.HasRemote || !Down() || hand.destroyed ||
                ModEntry.Instance is not { } mod || ModEntry.me is not { destroyed: false } hero ||
                hand._level?.HashlinkPointer != hero._level?.HashlinkPointer) return;
            var alive = PartnerAlive(mod, net);
            if (!CoopRules.CanStandUp(hand._level?.map?.id?.ToString(), Down(), alive, Restarting())) return;
            // Same recovery as the passage body pile. Zero is not a paying reviver.
            StandUp(mod, net, 0);
            // The victory scene moves the hero immediately after revival.
            PositionLock.SetValue(mod, 0L);
            Log.Information("[CoopFixes] Restored downed actor for KingsHand finale, host={Host}", net.IsHost);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Restoring the finale actor"); }
    }

    private static void ReceiveRune(NetNode net, dc.pr.Level level, InterFixtureEvent ev)
    {
        if (level.map?.id?.ToString() != "Throne" || level.game?.data is not { } data ||
            !CoopRules.ConfirmRune(net.IsHost, ev.UserId, !Entities<KingsHand>(level).Any(b => b.life > 0),
                data.gameSeed, ev.Action) ||
            !Entities<Throne>(level).Any(t => t.cx == ev.Cx && t.cy == ev.Cy)) return;
        var meta = level.game.user.itemMeta;
        var key = "HomKey".AsHaxeString();
        if (meta.hasPermanentItem(key) || meta.addPermanentItem(key))
        {
            WriteRunes(["HomKey"]);
            Log.Information("[CoopFixes] Received HomKey from the host's throne scene");
        }
    }
}
