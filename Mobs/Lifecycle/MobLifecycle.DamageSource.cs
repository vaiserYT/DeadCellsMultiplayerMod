using dc;
using dc.en;
using dc.tool;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Ghost;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobLifecycle
    {
        private double ReadAttackIntentDamage(AttackData? attack)
        {
            if (attack == null)
                return 0.0;

            try
            {
                // baseDmg is Haxe Dynamic on the proxy; bind it statically before converting.
                object? rawBaseDmg = attack.baseDmg;
                if (TryConvertAttackDamageScalar(rawBaseDmg, out var baseDmg))
                    // The guest's attack intent precedes computeFinalDmg. Include
                    // the same bonus when the host replays the base hit.
                    return ModEntry.FusionDamage(attack,baseDmg);
            }
            catch
            {
            }

            // Dots, environmental relays and a few scripted sources build the attack without a
            // baseDmg. rawFinalDmg is the rolled attacker-side figure; unlike inflictedDmg it is not
            // the post-mitigation result, but it is computed with the target known, so treat it only
            // as an approximation used to keep the hit alive instead of reporting "no damage".
            try
            {
                if (TryConvertAttackDamageScalar(attack.rawFinalDmg, out var rawFinalDmg))
                    return rawFinalDmg;
            }
            catch
            {
            }

            return 0.0;
        }

        private bool TryConvertAttackDamageScalar(object? raw, out double value)
        {
            value = 0.0;
            if (raw == null)
                return false;

            try
            {
                value = System.Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return false;
            }

            if (!double.IsFinite(value) || value <= 0.0)
            {
                value = 0.0;
                return false;
            }

            return true;
        }

        private double EstimateClientAttackDamageHint(double attackIntentDamage, int previousLife, int reportedLife, bool suppressedLethal)
        {
            // The attack's own construction input is the authoritative intent: it does not depend on
            // what this replica happened to absorb, so it stays correct even while the host stream is
            // continuously rewriting local HP. Preferring it over the observed delta is what stops a
            // client hit from being reported as "no damage" and dropped by the host.
            //
            // No upper bound is applied here on purpose. Clamping against this replica's HP would
            // put the client's own (frequently stale) life back into a value whose whole point is to
            // be independent of it, and would silently under-report every hit landed while the
            // replica showed less HP than the host. The sanity bound belongs on the authority:
            // TryReplayIncomingSpecialHitReaction already clamps against the host mob's real life.
            if (attackIntentDamage > 0.0)
                return System.Math.Max(1.0, attackIntentDamage);

            // Last resort for attacks that expose no readable input. A local delta has already passed
            // through this replica's mitigation, so it is a lower bound on the real intent, never the
            // truth - the host still resolves it natively against its own mob.
            var observedDelta = System.Math.Max(0, previousLife - reportedLife);
            if (suppressedLethal && previousLife > 0)
                observedDelta = System.Math.Max(observedDelta, previousLife);

            return observedDelta > 0 ? observedDelta : 0.0;
        }

        private bool IsDamageFromLocalPlayer(AttackData attack)
        {
            if (attack == null)
                return false;

            var localHero = (Entity?)(ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance);
            var gameHero = (Entity?)ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero == null && gameHero == null)
                return false;

            try
            {
                var source = attack.source;
                if (IsLocalPlayerDamageSource(source, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                var carrier = attack.carrier;
                if (IsLocalPlayerDamageSource(carrier, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                var sourceWeapon = attack.sourceWeapon;
                if (sourceWeapon == null)
                    return false;

                var owner = (Entity?)sourceWeapon.owner;
                if (IsLocalPlayerDamageSource(owner, localHero, gameHero))
                    return true;
            }
            catch
            {
            }

            try
            {
                InventItem sourceItem;
                try
                {
                    sourceItem = attack.sourceItem;
                }
                catch
                {
                    sourceItem = null!;
                }

                if (sourceItem != null &&
                    KingWeaponSupport.TryGetSourceByItem(sourceItem, out var kingSkin) &&
                    kingSkin != null &&
                    !IsKnownRemoteClientEntity(kingSkin))
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private bool IsLocalPlayerDamageSource(Entity? source, Entity? localHero, Entity? gameHero)
        {
            if (ModEntry.IsOwnedSkillSource(source)) return true;
            if (source == null)
                return false;

            if (localHero != null && IsSameEntityForDamage(source, localHero))
                return true;

            if (gameHero != null && IsSameEntityForDamage(source, gameHero))
                return true;

            try
            {
                if ((source is Hero || source is KingSkin) && !IsKnownRemoteClientEntity(source))
                    return true;
            }
            catch
            {
            }

            return false;
        }

        private bool IsKnownRemoteClientEntity(Entity? source)
        {
            if (source == null)
                return false;

            for (int i = 0; i < ModEntry.clients.Length; i++)
            {
                var client = ModEntry.clients[i];
                if (client != null && IsSameEntityForDamage(source, client))
                    return true;
            }

            return false;
        }

        private bool IsSameEntityForDamage(Entity? left, Entity? right)
        {
            if (left == null || right == null)
                return false;

            if (ReferenceEquals(left, right))
                return true;

            try
            {
                var leftUid = left.__uid;
                var rightUid = right.__uid;
                if (leftUid > 0 && rightUid > 0 && leftUid == rightUid)
                    return true;
            }
            catch
            {
            }

            return false;
        }
    }
}
