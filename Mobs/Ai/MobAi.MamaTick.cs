using System.Globalization;
using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.en.mob.boss.mamaTick;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

internal sealed partial class MobAi
{
    // An impale charge schedules up to 25 random strikes, not a single attack.
    // Only opt into suppressing the replica's choices after a host cue. Older
    // peers and solo runs still use the vanilla attack.
    private sealed class TickReplay
    {
        internal bool PlayingStrike;
        internal string? Prepared;
        internal dc.tool.skill.OldSkill? Slash;
        internal Action? UnplayedSlash;
        internal long NextSlashTime;
        internal long ProtectUntil;
        internal int Phase;
        internal bool CanFollow => Slash?.isCharging() != true && Environment.TickCount64 >= NextSlashTime;
        internal readonly Queue<Action> FollowUps = new();
        internal MamaTickPose? Landing;
        internal double LandingX;
    }

    private readonly ConditionalWeakTable<MamaTick, TickReplay> tickReplays = new();
    private const string TickStrike = "@tick:";

    private static int ArmId(MamaTick boss, TickArm arm)
    {
        if (arm.__uid == boss.leftArm?.__uid) return -1;
        if (arm.__uid == boss.rightArm?.__uid) return -2;
        var arms = boss.furyArms;
        if (arms != null)
            for (int i = 0; i < arms.length; ++i)
                if (arms.getDyn(i) is TickArm other && other.__uid == arm.__uid) return i;
        return -3;
    }

    private bool SuppressTickStrike(MamaTick boss) =>
        IsClient(LobbySession.NetRef) && tickReplays.TryGetValue(boss, out var state) &&
        !state.PlayingStrike && !IsClientLocalAuthority(boss) && session.Registry.IsSyncMob(boss);

    internal void InstallMamaTickHooks()
    {
        // A local target change can interrupt the script between the two
        // halves of harvest. Only a real host interruption, a phase transition
        // or death may cancel an in-flight replica swing.
        Hook_MamaTick.onInterrupt += (orig, boss) =>
        {
            var net = LobbySession.NetRef;
            if (IsClient(net) && tickReplays.TryGetValue(boss, out var state) &&
                state.ProtectUntil > Environment.TickCount64 && !boss.destroyed && boss.life > 1 &&
                state.Phase == boss.bossLevel && !IsClientLocalAuthority(boss))
            {
                Tools.GameTrace.Event("tick", "ignored local interruption");
                return;
            }
            orig(boss);
            if (IsHost(net) && !boss.destroyed && boss.life > 1)
                try { TrySendHostMobAttack(boss, TickStrike + "interrupt", false, null); }
                catch (Exception e) { Tools.HookGuard.Report("MamaTick.interrupt", e); }
        };
        Hook_MamaTick.tryToPreventDeath += (orig, boss, hit, damage) =>
        {
            var prevented = orig(boss, hit, damage);
            // The normal death event is delayed until the end of the outro. A
            // pending claw must stop on the lethal hit, not after the cinematic.
            if (prevented && IsHost(LobbySession.NetRef))
                try { TrySendHostMobAttack(boss, TickStrike + "cancel", false, null); }
                catch (Exception e) { Tools.HookGuard.Report("MamaTick.cancel", e); }
            return prevented;
        };
        Hook_MamaTick.goToSide += (orig, boss) =>
        {
            orig(boss);
            // The host can finish its charge before our native timer. Keep the
            // animation callback but don't let it pick a second, different side.
            if (IsClient(LobbySession.NetRef) && tickReplays.TryGetValue(boss, out var state))
                ApplyTickLanding(boss, state);
        };
        Hook_MamaTick.postUpdate += (orig, boss) =>
        {
            orig(boss);
            if (!IsClient(LobbySession.NetRef) || !tickReplays.TryGetValue(boss, out var state) ||
                state.FollowUps.Count == 0) return;
            if (boss.destroyed || boss.life <= 0 || BossFinaleSync.IsPlaying(boss) || IsClientLocalAuthority(boss))
                state.FollowUps.Clear();
            else if (state.CanFollow)
            {
                try { state.FollowUps.Dequeue()(); }
                catch (Exception e) { Tools.HookGuard.Report("MamaTick.followUp", e); }
            }
        };
        Hook_MamaTick.impale += (orig, boss, arm, x) =>
        {
            if (SuppressTickStrike(boss)) return;
            orig(boss, arm, x);
            if (!IsHost(LobbySession.NetRef)) return;
            try
            {
                var id = ArmId(boss, arm);
                if (id >= -2)
                    TrySendHostMobAttack(boss, FormattableString.Invariant($"{TickStrike}i:{id}:{x:R}"), false, null);
            }
            catch (Exception e) { Tools.HookGuard.Report("MamaTick.impale", e); }
        };
        Hook_MamaTick.spit += (orig, boss, x, y) =>
        {
            if (SuppressTickStrike(boss)) return;
            orig(boss, x, y);
            if (!IsHost(LobbySession.NetRef)) return;
            try { TrySendHostMobAttack(boss, FormattableString.Invariant($"{TickStrike}s:{x}:{y}"), false, null); }
            catch (Exception e) { Tools.HookGuard.Report("MamaTick.spit", e); }
        };
#if DCMM_BETA
        Hook_TickArm.announce += (orig, arm) => { TraceArm(arm, "announce"); orig(arm); };
#endif
        Hook_TickArm.start += (orig, arm, entry) =>
        {
            if (IsClient(LobbySession.NetRef) && arm.mama is { } boss &&
                tickReplays.TryGetValue(boss, out var state) && entry?.animation?.name?.ToString() == "atk2")
            {
                // The next wind-up normally starts ~200 ms after impact. Never
                // start it in the same frame when several packets arrive together.
                state.NextSlashTime = Environment.TickCount64 + 150;
                state.UnplayedSlash = null;
            }
#if DCMM_BETA
            TraceArm(arm, $"anim {entry?.animation?.name}");
#endif
            orig(arm, entry);
        };
    }

#if DCMM_BETA
    private static void TraceArm(TickArm arm, string what)
    {
        try { Tools.GameTrace.Event("tick", $"{what} arm={ArmId(arm.mama, arm)} pos={arm.rx},{arm.ry} body={GetWorldX(arm.mama)} dir={arm.mama.dir} side={arm.mama.isOnSide}"); } catch {}
    }
#endif

    private static void ApplyTickLanding(MamaTick boss, TickReplay state)
    {
        if (state.Landing is not { } pose || boss.destroyed || boss.life <= 0) return;
        if (Math.Abs(GetWorldX(boss) - state.LandingX) > 0.5)
            boss.setPosPixel(state.LandingX, GetWorldY(boss));
        pose.Apply(boss);
    }

    private bool TryCaptureTickCharge(MamaTick boss, string skill, out string cue)
    {
        cue = "";
        if (skill == OldSkillChargeCompletePacketPrefix + "change side" &&
            MamaTickPose.Capture(boss) is { } landing)
        {
            cue = "land:" + landing.Encode();
            return true;
        }
        if (!skill.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ||
            !TryGetMobOldSkill(boss, skill[OldSkillPreparePacketPrefix.Length..], out var old) ||
            MamaTickPose.Capture(boss) is not { } pose) return false;
        cue = FormattableString.Invariant($"mt:{old.chargeF:R}:{old.chargeMaxF:R}:{old.chargeMul:R}:{boss.slashHit}:{pose.Encode()}");
        Tools.GameTrace.Event("tick", $"prep {skill} {cue} data={old.data}");
        return true;
    }

    private bool HandleTickAttack(MamaTick boss, in NetNode.MobAttack attack, ClientMobAttackIntent intent)
    {
        if (boss.destroyed || boss.life <= 0 || boss._level == null ||
            (session.Registry.CurrentLevel != null && !ReferenceEquals(boss._level, session.Registry.CurrentLevel)))
            return true;

        var id = attack.SkillId;
        if (id == TickStrike + "cancel" || id == TickStrike + "interrupt")
        {
            if (tickReplays.TryGetValue(boss, out var pending))
            {
                pending.ProtectUntil = 0;
                pending.FollowUps.Clear();
                pending.Landing = null;
                pending.Prepared = null;
                pending.UnplayedSlash = null;
                boss.interruptSkills();
                Tools.GameTrace.Event("tick", "cancelled pending attack");
            }
            return true;
        }
        if (id.StartsWith(TickStrike, StringComparison.Ordinal))
        {
            ReplayTickStrike(boss, id[TickStrike.Length..]);
            return true;
        }

        // Native prepare handles the entire wind-up, charge completion and
        // scripted follow-up. Replaying queueAttack and oldcc as well starts
        // the same attack again and can even reverse the next change of side.
        if (tickReplays.TryGetValue(boss, out var replay))
        {
            if (id == OldSkillChargeCompletePacketPrefix + "change side" &&
                attack.BossCue is { } land && land.StartsWith("land:", StringComparison.Ordinal) &&
                MamaTickPose.TryParse(land[5..], out var landing) &&
                Math.Abs(attack.X - GetWorldX(boss)) <= 1440)
            {
                replay.Landing = landing;
                replay.LandingX = attack.X;
                ApplyTickLanding(boss, replay);
            }
            if (id.StartsWith(OldSkillChargeCompletePacketPrefix, StringComparison.Ordinal) &&
                id[OldSkillChargeCompletePacketPrefix.Length..] == replay.Prepared)
            {
                replay.Prepared = null;
                // Target changes can cancel a wind-up on the replica. Recover
                // only a confirmed slash that never reached the impact frame.
                if (replay.UnplayedSlash is { } retry && replay.Slash?.isCharging() == false &&
                    replay.FollowUps.Count == 0)
                {
                    replay.UnplayedSlash = null;
                    retry();
                }
                return true;
            }
            if (id.StartsWith("slash ", StringComparison.Ordinal)) return true;
        }
        if (!id.StartsWith(OldSkillPreparePacketPrefix, StringComparison.Ordinal) ||
            attack.BossCue is not { } cue || !cue.StartsWith("mt:", StringComparison.Ordinal))
            return false;

        var fields = cue.Split(':', 6);
        if (fields.Length != 6 ||
            !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var charge) || !(charge is >= 0 and <= 3600) ||
            !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var max) || !(max is >= 0 and <= 3600) ||
            !double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var mul) || !(mul is > 0 and <= 100) ||
            !int.TryParse(fields[4], out var slash) || slash is < -1 or > 100 ||
            !MamaTickPose.TryParse(fields[5], out var pose)) return false;
        var skill = id[OldSkillPreparePacketPrefix.Length..];
        if (!TryGetMobOldSkill(boss, skill, out var old)) return false;

        var state = tickReplays.GetOrCreateValue(boss);
        state.Landing = null;
        state.Prepared = skill;
        var isSlash = skill.StartsWith("slash ", StringComparison.Ordinal);
        void Prepare() => WithClientNetworkAttackReplayContext(boss, () =>
        {
            state.Phase = boss.bossLevel;
            state.ProtectUntil = skill == "harvest" || isSlash || skill == "diagonal slash"
                ? Environment.TickCount64 + (long)(charge * 1000 / 60) + 500
                : 0;
            MarkClientBossSkillCallbackLease(boss);
            if (isSlash) state.Slash = old;
            state.UnplayedSlash = isSlash ? Prepare : null;
            boss.dir = pose.Dir;
            boss.slashHit = slash;
            // Host prep is authoritative even if the prior local cooldown
            // still has a few frames left. The diagonal wind-up adds its
            // height relative to idle. The snapshot already includes it.
            old.resetCoolDown();
            if (skill == "diagonal slash" && boss.leftArm is { } claw)
                claw.ry = 0;
            old.chargeMaxF = max;
            old.chargeMul = mul;
            ProcessClientOldSkillPrepare(boss, skill, intent);
            if (!old.isCharging() && boss.aTarget is { destroyed: false })
                old.prepare(intent.Data);
            Tools.GameTrace.Event("tick", $"prepared {skill} {cue} actual={old.chargeF} data={old.data}");
            if (old.isCharging())
                old.chargeF = charge;
            else
                Tools.GameTrace.Event("tick", $"unavailable wind-up {skill}");
            pose.Apply(boss);
        });

        // An early follow-up must not overwrite slashHit while the first claw
        // is still winding up. The old skill reads this counter on impact.
        if (isSlash && slash > 0 && (!state.CanFollow || state.FollowUps.Count != 0))
        {
            if (state.FollowUps.Count < 2) state.FollowUps.Enqueue(Prepare);
        }
        else
        {
            state.FollowUps.Clear();
            Prepare();
        }
        return true;
    }

    private void ReplayTickStrike(MamaTick boss, string cue)
    {
        var fields = cue.Split(':');
        if (fields.Length != 3 || !int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ||
            !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value)) return;

        if (fields[0] is not ("i" or "s")) return;
        var state = tickReplays.GetOrCreateValue(boss);
        state.PlayingStrike = true;
        try
        {
            if (fields[0] == "i" && Math.Abs(value - GetWorldX(boss)) <= 1440)
            {
                var arm = index switch
                {
                    -1 => boss.leftArm,
                    -2 => boss.rightArm,
                    >= 0 when boss.furyArms is { } arms && index < arms.length => arms.getDyn(index) as TickArm,
                    _ => null
                };
                if (arm == null) return;
                boss.impale(arm, value);
            }
            else if (fields[0] == "s" && value == Math.Truncate(value) &&
                     Math.Abs((double)index - boss.cx) <= 60 && Math.Abs(value - boss.cy) <= 30)
                boss.spit(index, (int)value);
            else return;

            Tools.GameTrace.Event("tick", $"replayed {cue}");
        }
        finally { state.PlayingStrike = false; }
    }
}
