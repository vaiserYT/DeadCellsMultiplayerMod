using dc;
using dc.en;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobAi
    {
        internal void Hook_Mob_contactAttack(Hook_Mob.orig_contactAttack orig, Mob self, Entity pow)
        {
            var net = LobbySession.NetRef;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(pow))
                return;

            orig(self, pow);

            try
            {
                if (!IsHost(net) || !IsPreservablePlayerCombatTargetForMob(self, pow))
                    return;

                if (ShouldSendHostContactPacket(self, pow))
                    TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, pow);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.contactAttack", ex);
            }
        }

        internal void Hook_Mob_onTouch(Hook_Mob.orig_onTouch orig, Mob self, Entity atk)
        {
            var net = LobbySession.NetRef;
            if (IsHost(net) && IsInvalidPlayerTargetEntity(atk))
                return;

            orig(self, atk);

            try
            {
                if (!IsHost(net) || !session.Registry.IsSyncMob(self) || !IsPreservablePlayerCombatTargetForMob(self, atk))
                    return;

                session.Registry.EnsureMobTracked(self);
                if (ShouldSendHostContactPacket(self, atk))
                    TrySendHostMobAttack(self, ContactAttackPacketSkillId, false, null, atk);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.onTouch", ex);
            }
        }

        /// <summary>
        /// Shared entry for the enemy-skill hooks: resolves the owning mob and whether a client
        /// must refuse the skill. Contained, because these hooks fire from inside every enemy and
        /// boss attack and a throw here would unwind into the skill that is executing.
        /// </summary>
        private bool ShouldBlockSkillHook(Entity? owner, string site, out NetNode? net, out Mob? ownerMob)
        {
            net = null;
            ownerMob = null;
            try
            {
                net = LobbySession.NetRef;
                ownerMob = owner as Mob;
                return ShouldBlockAutonomousClientBossSkill(net, ownerMob);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report(site + ".before", ex);
                return false;
            }
        }

        internal void Hook_OldMobSkill_execute(Hook_OldMobSkill.orig_execute orig, OldMobSkill self, double? a)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldMobSkill.execute", out var net, out var ownerMob))
                return;

            // A replayed skill finishes its charge in native code a few frames after the replay,
            // and some skill bodies read the owner's target without a null check (Dracula's
            // beast form: headLaser crashed the joiner's game with "Null access"). A client
            // replica's target can be gone by then, so give it the local hero, which is what
            // vanilla would be aiming at.
            if (ownerMob != null && IsClient(net))
            {
                try
                {
                    var target = ownerMob.aTarget;
                    if ((target == null || target.destroyed) && ModEntry.me != null && !ModEntry.me.destroyed)
                        ownerMob.aTarget = ModEntry.me;
                }
                catch
                {
                }
            }

            try
            {
                orig(self, a);
            }
            catch (Exception ex)
            {
                // An exception escaping a hook ends the game. Losing one attack is the better outcome.
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldMobSkill.execute.orig", ex);
                return;
            }

            try
            {
                var skillId = self?.id?.ToString() ?? string.Empty;

                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return;

                if (IsClient(net))
                {
                    RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                    return;
                }

                if (!IsHost(net))
                    return;

                TrySendHostMobAttack(ownerMob, OldSkillChargeCompletePacketPrefix + skillId, false, null);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldMobSkill.execute.after", ex);
            }
        }

        internal bool Hook_OldSkill_prepare(Hook_OldSkill.orig_prepare orig, OldSkill self, int? data)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldSkill.prepare", out var net, out var ownerMob))
                return false;

            var prepared = false;
            try
            {
                prepared = orig(self, data);
            }
            catch
            {
                return false;
            }

            if (!prepared || self is OldMobSkill)
                return prepared;

            try
            {
                if (!IsHost(net))
                    return true;

                var skillId = self?.id?.ToString() ?? string.Empty;
                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return true;

                Entity? explicitTarget = null;
                try { explicitTarget = ownerMob.aTarget; } catch { }
                TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, data, explicitTarget);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldSkill.prepare.after", ex);
            }

            return true;
        }

        internal void Hook_OldSkill_execute(Hook_OldSkill.orig_execute orig, OldSkill self, double? ratio)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldSkill.execute", out var net, out var ownerMob))
                return;

            orig(self, ratio);

            try
            {
                if (self is OldMobSkill)
                    return;

                var skillId = self?.id?.ToString() ?? string.Empty;

                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return;

                if (IsClient(net))
                {
                    RegisterClientQueuedOldSkillMarker(ownerMob, skillId);
                    return;
                }

                if (!IsHost(net))
                    return;

                TrySendHostMobAttack(ownerMob, OldSkillExecutePacketPrefix + skillId, false, null);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldSkill.execute.after", ex);
            }
        }

        internal bool Hook_OldMobSkill_prepareOnOwnerTarget(Hook_OldMobSkill.orig_prepareOnOwnerTarget orig, OldMobSkill self, bool? data, int? e)
        {
            if (ShouldBlockSkillHook(self?.owner, "OldMobSkill.prepareOnOwnerTarget", out var net, out var ownerMob))
                return false;

            var prepared = false;
            try
            {
                prepared = orig(self, data, e);
            }
            catch
            {
                return false;
            }

            if (!prepared)
                return false;

            try
            {
                if (!IsHost(net))
                    return true;

                var skillId = self?.id?.ToString() ?? string.Empty;
                if (ownerMob == null || string.IsNullOrWhiteSpace(skillId))
                    return true;

                Entity? explicitTarget = null;
                try { explicitTarget = ownerMob.aTarget; } catch { }
                TrySendHostMobAttack(ownerMob, OldSkillPreparePacketPrefix + skillId, false, e, explicitTarget);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("OldMobSkill.prepareOnOwnerTarget.after", ex);
            }

            return true;
        }

        internal void Hook_Mob_queueAttack(Hook_Mob.orig_queueAttack orig, Mob self, OldMobSkill a, bool requiresTargetInArea, int? data)
        {
            NetNode? net = null;
            var refuse = false;
            try
            {
                net = LobbySession.NetRef;
                refuse = IsClient(net) &&
                         session.Registry.IsSyncMob(self) &&
                         !IsClientNetworkQueuedAttackAllowed(self) &&
                         !IsClientLocalAuthority(self);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.queueAttack.before", ex);
            }

            if (refuse)
                return;

            orig(self, a, requiresTargetInArea, data);

            try
            {
                if (self == null || a == null)
                    return;

                if (!IsHost(net))
                    return;

                var skillId = a.id?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(skillId))
                    return;

                session.Registry.EnsureMobTracked(self);
                TrySendHostMobAttack(self, skillId, requiresTargetInArea, data);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("Mob.queueAttack.after", ex);
            }
        }

        private bool IsClientNetworkQueuedAttackAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkQueuedAttackDepth > 0 &&
                   clientNetworkQueuedAttackMob != null &&
                   ReferenceEquals(clientNetworkQueuedAttackMob, mob);
        }

        private void WithClientNetworkQueuedAttackContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkQueuedAttackMob;
            clientNetworkQueuedAttackMob = mob;
            clientNetworkQueuedAttackDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkQueuedAttackDepth--;
                clientNetworkQueuedAttackMob = previousMob;
            }
        }

        private bool IsClientNetworkAttackReplayAllowed(Mob? mob)
        {
            if (mob == null)
                return false;

            return clientNetworkAttackReplayDepth > 0 &&
                   clientNetworkAttackReplayMob != null &&
                   ReferenceEquals(clientNetworkAttackReplayMob, mob);
        }

        private void WithClientNetworkAttackReplayContext(Mob mob, Action action)
        {
            if (mob == null || action == null)
                return;

            var previousMob = clientNetworkAttackReplayMob;
            clientNetworkAttackReplayMob = mob;
            clientNetworkAttackReplayDepth++;
            try
            {
                action();
            }
            finally
            {
                clientNetworkAttackReplayDepth--;
                clientNetworkAttackReplayMob = previousMob;
            }
        }

        private bool ShouldBlockAutonomousClientBossSkill(NetNode? net, Mob? ownerMob)
        {
            if (!IsClient(net) || ownerMob == null || !session.Registry.IsSyncMob(ownerMob) ||
                !BossSyncHelpers.IsBossMob(ownerMob))
            {
                return false;
            }

            // Network replay opens the attack directly.  A host-cued presentation lease then lets
            // delayed vanilla callbacks, projectiles, phase scripts and landing cleanup finish on
            // the client.  Outside either context the replica stays locked and cannot choose a new
            // boss attack independently.
            return !IsClientNetworkAttackReplayAllowed(ownerMob) &&
                   !IsClientBossSkillCallbackLeaseActive(ownerMob);
        }

        internal void Hook_MobSkill_execute(Hook_MobSkill.orig_execute orig, MobSkill self, double? ratio)
        {
            if (ShouldBlockSkillHook(self?.owner, "MobSkill.execute", out var net, out var ownerMob))
                return;

            orig(self, ratio);

            try
            {
                if (!IsHost(net))
                    return;

                var skillId = self?.id?.ToString() ?? string.Empty;

                if (ownerMob != null && !string.IsNullOrWhiteSpace(skillId))
                    TrySendHostMobAttack(ownerMob, NewSkillExecutePacketPrefix + skillId, false, null);
            }
            catch (Exception ex)
            {
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("MobSkill.execute.after", ex);
            }
        }
    }
}
