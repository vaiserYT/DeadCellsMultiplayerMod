using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        internal void ApplyInterpolatedState(Mob self)
        {
            ClientMobState target;
            lock (Sync)
            {
                if (!clientMobTargets.TryGetValue(self, out target))
                    return;
            }

            // Life/death must sync even when the mob is far/off-screen (visual interpolation stays gated below).
            session.Lifecycle.ApplyAuthoritativeLifeState(self, target.Life, target.MaxLife);

            // A locally simulated enemy keeps taking the host's health, but not its transform: the
            // host's copy is asleep, and its last position would drag the enemy back every frame.
            if (session.Ai.IsClientLocalAuthority(self))
                return;

            if (!ShouldProcessClientVisualState(self))
                return;

            if (BossSyncHelpers.IsBossMob(self))
            {
                ApplyAuthoritativeBossTransform(self, target);
                return;
            }

            var forcePositionSnap = target.ForcePositionSnap;
            var forceVerticalPositionSnap = target.ForceVerticalPositionSnap;

            bool hasGravity;
            try
            {
                hasGravity = self.hasGravity;
            }
            catch
            {
                hasGravity = true;
            }

            var networkAttackActive = session.Ai.IsClientNetworkAttackActive(self);
            var jumpLikeMotion =
                hasGravity &&
                (IsJumpLikeAnimPayload(target.AnimPayload) ||
                 (networkAttackActive &&
                  double.IsFinite(target.Dy) &&
                  System.Math.Abs(target.Dy) > ClientJumpVelocityEpsilon));
            var preserveLocalMotion = session.Ai.HasLocalQueuedOrChargingSkill(self) || networkAttackActive;
            // This player's own hit just knocked the enemy back. Host updates in this window predate
            // the hit, so X is left to the local knockback unless the gap is already large.
            var localKnockback = hasGravity && !forcePositionSnap && session.Lifecycle.IsClientLocalKnockbackActive(self);

            // The host position remains authoritative even while a native attack animation/action is
            // running on the replica. Previously those attack windows skipped position convergence,
            // so charges/elite skills could run locally for seconds and permanently diverge online.
            // Keep the native action for visuals, but continuously and safely converge it to the host.
            {
                var currentX = GetWorldX(self);
                var currentY = GetWorldY(self);
                var interpolationAlpha = GetClientInterpolationAlpha();

                // Predict from the LOCAL receive frame, not by subtracting host/client ftime values.
                double predictedX = target.X;
                double predictedY = target.Y;
                var velocityXPx = ToPredictionPixelsPerFrame(target.Dx);
                var velocityYPx = ToPredictionPixelsPerFrame(target.Dy);
                var receiveFrame = target.ReceivedFrame > 0.0 ? target.ReceivedFrame : session.Registry.GetCurrentFrame(self);
                var elapsed = session.Registry.GetCurrentFrame(self) - receiveFrame;
                if (!forcePositionSnap &&
                    elapsed > 0.0 &&
                    (System.Math.Abs(velocityXPx) > 0.001 || System.Math.Abs(velocityYPx) > 0.001))
                {
                    var maxPrediction = hasGravity
                        ? ClientGroundedMaxPredictionFrames
                        : ClientMaxPredictionFrames;
                    elapsed = System.Math.Min(elapsed, maxPrediction);
                    predictedX = target.X + velocityXPx * elapsed;

                    // Flyers always predict Y. Gravity mobs predict Y only during a real jump/leap;
                    // ordinary grounded movement remains controlled by local vanilla collision.
                    if (!hasGravity || jumpLikeMotion)
                        predictedY = target.Y + velocityYPx * elapsed;
                }

                var deltaX = predictedX - currentX;
                var deltaY = predictedY - currentY;
                var distSq = deltaX * deltaX + deltaY * deltaY;
                var hardSnapX = forcePositionSnap ||
                    (!hasGravity &&
                     distSq >= ClientAuthoritativeHardSnapDistancePx * ClientAuthoritativeHardSnapDistancePx);

                var recoverGroundedMobFromBelowFloor =
                    hasGravity &&
                    !forceVerticalPositionSnap &&
                    !IsClientVerticalSyncEnabled() &&
                    ShouldRecoverGroundedMobFromBelowHost(
                        target,
                        currentX,
                        currentY,
                        predictedX,
                        predictedY,
                        velocityYPx);

                // Gravity mobs are never placed directly on the host's floor coordinate. Teleports
                // and fall-through recovery place them a little above it, then vanilla gravity/collision
                // performs the final landing. This avoids embedding the client mob in solid tiles.
                var safeGroundedLanding =
                    hasGravity &&
                    (forceVerticalPositionSnap || recoverGroundedMobFromBelowFloor);

                var syncY = !hasGravity ||
                            jumpLikeMotion ||
                            IsClientVerticalSyncEnabled() ||
                            safeGroundedLanding;
                var hardSnapY = (!hasGravity && hardSnapX) || safeGroundedLanding;

                double lerpedX;
                if (hasGravity && forcePositionSnap)
                {
                    // Teleports are discontinuous in X. Y uses the safe landing path below.
                    lerpedX = predictedX;
                }
                else if (hasGravity)
                {
                    var desiredStep = 0.0;
                    var absDeltaXForGate = System.Math.Abs(deltaX);
                    var canCorrectHorizontally =
                        System.Math.Abs(deltaY) <= ClientGroundedMaxVerticalMismatchPx ||
                        jumpLikeMotion ||
                        // Escape hatch: a grounded mob whose vertical mismatch normally blocks
                        // horizontal correction would otherwise FREEZE in X forever when it lands
                        // on a differently-elevated spot (high-BC blink onto another platform).
                        // Once the horizontal error is large, allow X convergence regardless of
                        // the vertical gap — the safe-landing/vertical paths handle Y separately.
                        absDeltaXForGate >= ClientGroundedMaxDirectCorrectionDistancePx;

                    if (localKnockback && absDeltaXForGate < ClientLocalKnockbackMaxFreeDriftPx)
                        canCorrectHorizontally = false;

                    if (canCorrectHorizontally)
                    {
                        var absDeltaX = System.Math.Abs(deltaX);
                        if (absDeltaX <= ClientGroundedMaxDirectCorrectionDistancePx)
                        {
                            var groundedAlphaCeiling = System.Math.Max(0.35, interpolationAlpha);
                            var distanceAlpha = System.Math.Min(
                                0.35 + absDeltaX / (PixelsPerCase * 8.0),
                                groundedAlphaCeiling);
                            var maxStep = GroundedCorrectionLimit(absDeltaX, velocityXPx,
                                jumpLikeMotion || preserveLocalMotion);
                            desiredStep = absDeltaX < 0.20
                                ? 0.0
                                : System.Math.Clamp(deltaX * distanceAlpha, -maxStep, maxStep);
                        }
                        else
                        {
                            var maxStep = absDeltaX >= ClientGroundedEmergencyDriftDistancePx
                                ? ClientGroundedEmergencyDriftCorrectionPxPerFrame
                                : ClientGroundedLargeDriftCorrectionPxPerFrame;
                            desiredStep = System.Math.Clamp(deltaX, -maxStep, maxStep);
                        }
                    }

                    lerpedX = currentX + desiredStep;
                }
                else
                {
                    lerpedX = hardSnapX
                        ? predictedX
                        : currentX + deltaX * interpolationAlpha;
                }

                var lerpedY = currentY;
                if (syncY)
                {
                    lerpedY = safeGroundedLanding
                        ? predictedY - ClientGroundedSafeLandingLiftPx
                        : (hardSnapY ? predictedY : currentY + deltaY * interpolationAlpha);
                }

                // setPosPixel/setPosCase are vanilla's teleport: they also reset lastSprX/Y, the
                // point vanilla eases the sprite from between 30 Hz logic steps (Entity.spriteUpdate
                // with easeSpritePos). Resetting it made client enemies jump once per step instead of
                // gliding like the host's. Ordinary corrections keep the pre-step point vanilla saved
                // at the start of this fixedUpdate; real snaps still reset it.
                var isSnapMove = forcePositionSnap || hardSnapX || hardSnapY || safeGroundedLanding;
                var keepEaseFrom = false;
                double easeFromX = 0, easeFromY = 0;
                if (!isSnapMove)
                {
                    try
                    {
                        easeFromX = self.lastSprX;
                        easeFromY = self.lastSprY;
                        keepEaseFrom = true;
                    }
                    catch
                    {
                    }
                }

                if (keepEaseFrom && hasGravity && preserveLocalMotion && !localKnockback &&
                    lerpedX != currentX)
                {
                    lerpedX = LimitDivergingDash(easeFromX, currentX, lerpedX, predictedX);
                }

                try
                {
                    if (syncY)
                        self.setPosPixel(lerpedX, lerpedY);
                    else
                        SetWorldXKeepingY(self, lerpedX);

                    if (keepEaseFrom)
                    {
                        self.lastSprX = easeFromX;
                        self.lastSprY = easeFromY;
                    }
                }
                catch
                {
                    if (self.spr != null)
                    {
                        self.spr.x = lerpedX;
                        if (syncY)
                            self.spr.y = lerpedY;
                    }
                }

                if (jumpLikeMotion)
                {
                    TryAlignClientJumpMotion(self, target, predictedY);
                }
                else
                {
                    ApplyClientReplicaVelocityHints(
                        self,
                        target,
                        hasGravity,
                        syncY,
                        preserveLocalMotion,
                        localKnockback,
                        safeGroundedLanding,
                        deltaX,
                        deltaY,
                        lerpedY);
                }
            }

            if (forcePositionSnap || forceVerticalPositionSnap)
                ClearClientForcePositionSnapAfterApply(self, target);

            var responsiveDir = ComputeResponsiveFacingDir(self, target);
            if (responsiveDir != 0)
                self.dir = responsiveDir;
        }

        internal static double LimitDivergingDash(double startX, double currentX, double correctedX, double targetX)
        {
            // A native dash can advance 19 px before our 10 px correction. Undo the
            // part moving away from the host before spending the correction budget.
            // Never advance past the target or treat a discontinuity as a normal step.
            var motion = currentX - startX;
            var error = targetX - currentX;
            if (!double.IsFinite(motion) || System.Math.Abs(motion) > PixelsPerCase ||
                System.Math.Abs(error) <= PixelsPerCase || motion * error >= 0)
                return correctedX;

            var weight = System.Math.Min(1.0, System.Math.Abs(error) / PixelsPerCase - 1.0);
            var available = System.Math.Abs(targetX - correctedX);
            return correctedX - System.Math.Clamp(motion * weight, -available, available);
        }

        internal static double GroundedCorrectionLimit(double distance, double hostVelocity, bool inAction)
        {
            var step = ClientGroundedBaseCorrectionPxPerFrame + System.Math.Abs(hostVelocity) * 0.35;
            if (inAction)
            {
                // The host can already be stationary while a native dash still moves this
                // replica. Close a fraction of the excess gap each tick, with a bounded step.
                var excess = distance - PixelsPerCase * 0.5;
                step = System.Math.Max(step, excess * 0.25);
            }
            return System.Math.Min(step, inAction
                ? ClientGroundedLargeDriftCorrectionPxPerFrame
                : ClientGroundedMaxCorrectionPxPerFrame);
        }

        private void ApplyAuthoritativeBossTransform(Mob boss, ClientMobState target)
        {
            if (boss == null)
                return;

            var hasGravity = true;
            try { hasGravity = boss.hasGravity; } catch { }
            var networkAttackActive = session.Ai.IsClientNetworkAttackActive(boss);
            // During Massive Cuts the Queen hovers at zero vertical speed. The
            // replica still has gravity, so treating her as grounded repeatedly
            // applies the below-floor recovery lift in midair.
            bool hovering = boss is dc.en.mob.boss.Queen &&
                target.AnimPayload?.Contains("massivecuts", StringComparison.OrdinalIgnoreCase) == true;
            var jumpLikeMotion =
                hasGravity &&
                (IsJumpLikeAnimPayload(target.AnimPayload) ||
                 (networkAttackActive &&
                  double.IsFinite(target.Dy) &&
                  System.Math.Abs(target.Dy) > ClientJumpVelocityEpsilon));
            var syncVerticalPosition = !hasGravity || jumpLikeMotion ||
                target.ForcePositionSnap || target.ForceVerticalPositionSnap;

            var currentX = GetWorldX(boss);
            var currentY = GetWorldY(boss);
            var predictedX = target.X;
            var predictedY = target.Y;
            var velocityXPx = ToPredictionPixelsPerFrame(target.Dx);
            var velocityYPx = ToPredictionPixelsPerFrame(target.Dy);
            var receiveFrame = target.ReceivedFrame > 0.0 ? target.ReceivedFrame : session.Registry.GetCurrentFrame(boss);
            var elapsed = System.Math.Clamp(
                session.Registry.GetCurrentFrame(boss) - receiveFrame,
                0.0,
                ClientBossMaxPredictionFrames);

            if (!target.ForcePositionSnap && elapsed > 0.0)
            {
                predictedX += velocityXPx * elapsed;
                if (syncVerticalPosition && !hovering)
                    predictedY += velocityYPx * elapsed;
            }

            // The boss path intentionally keeps ordinary grounded Y movement under vanilla
            // collision. Unlike regular mobs, however, it previously had no recovery when that
            // local replica lost floor contact. Concierge could therefore continue falling forever
            // while the host remained safely landed. Recover upward only after the host is stable;
            // never push a boss down or interrupt a real host jump/fall.
            var recoverGroundedBossFromBelowFloor =
                !hovering && hasGravity &&
                !jumpLikeMotion &&
                !target.ForceVerticalPositionSnap &&
                ShouldRecoverGroundedMobFromBelowHost(
                    target,
                    currentX,
                    currentY,
                    predictedX,
                    predictedY,
                    velocityYPx);
            var safeGroundedLanding =
                !hovering && hasGravity &&
                (target.ForcePositionSnap ||
                 target.ForceVerticalPositionSnap ||
                 recoverGroundedBossFromBelowFloor);
            syncVerticalPosition = hovering || !hasGravity || jumpLikeMotion || safeGroundedLanding;

            var deltaX = predictedX - currentX;
            var deltaY = predictedY - currentY;
            var hardSnap = target.ForcePositionSnap ||
                           target.ForceVerticalPositionSnap ||
                           deltaX * deltaX + (syncVerticalPosition ? deltaY * deltaY : 0.0) >=
                           ClientBossHardSnapDistancePx * ClientBossHardSnapDistancePx;
            var alpha = System.Math.Max(ClientBossMinimumInterpolationAlpha, GetClientInterpolationAlpha());
            var nextX = hardSnap ? predictedX : currentX + deltaX * alpha;
            var nextY = currentY;
            if (safeGroundedLanding)
                nextY = predictedY - ClientGroundedSafeLandingLiftPx;
            else if (syncVerticalPosition)
                nextY = hardSnap ? predictedY : currentY + deltaY * alpha;

            // Keep vanilla's sprite-ease start point across ordinary corrections (see the mob path).
            var keepEaseFrom = false;
            double easeFromX = 0, easeFromY = 0;
            if (!hardSnap && !safeGroundedLanding)
            {
                try
                {
                    easeFromX = boss.lastSprX;
                    easeFromY = boss.lastSprY;
                    keepEaseFrom = true;
                }
                catch
                {
                }
            }

            try
            {
                if (syncVerticalPosition)
                    boss.setPosPixel(nextX, nextY);
                else
                    SetWorldXKeepingY(boss, nextX);

                if (keepEaseFrom)
                {
                    boss.lastSprX = easeFromX;
                    boss.lastSprY = easeFromY;
                }
            }
            catch
            {
                try
                {
                    if (boss.spr != null)
                    {
                        boss.spr.x = nextX;
                        if (syncVerticalPosition)
                            boss.spr.y = nextY;
                    }
                }
                catch
                {
                }
            }

            // While a host-selected native attack is active, keep the host velocity phase on the
            // replica. Boss scripts such as Hand of the King's leaps use velocity/collision to
            // transition into landing and cleanup states. Grounded vertical physics remain local;
            // repeatedly zeroing gravity was what left walking bosses hovering above the floor.
            try
            {
                if (hovering)
                {
                    boss.dy = boss.bdy = 0;
                    boss.fallStartY = nextY;
                }
                if (networkAttackActive)
                {
                    boss.dx = double.IsFinite(target.Dx)
                        ? System.Math.Clamp(target.Dx, -ClientBossVisualVelocityMaxRawMagnitude, ClientBossVisualVelocityMaxRawMagnitude)
                        : 0.0;
                    if (syncVerticalPosition && !hovering)
                    {
                        boss.dy = double.IsFinite(target.Dy)
                            ? System.Math.Clamp(target.Dy, -ClientBossVisualVelocityMaxRawMagnitude, ClientBossVisualVelocityMaxRawMagnitude)
                            : 0.0;
                        boss.bdy = 0;
                    }
                }
                else
                {
                    boss.dx = 0;
                    if (!hasGravity)
                    {
                        boss.dy = 0;
                        boss.bdy = 0;
                        boss.fallStartY = nextY;
                    }
                    else if (safeGroundedLanding)
                    {
                        // Start slightly above the authoritative floor and let vanilla collision
                        // perform the landing. Re-zeroing gravity every client frame was the cause
                        // of grounded bosses hovering instead of walking on the arena floor.
                        boss.dy = 0;
                        boss.bdy = 0;
                        boss.fallStartY = nextY;
                    }
                }

                boss.bdx = 0;
            }
            catch
            {
            }

            if (target.ForcePositionSnap || target.ForceVerticalPositionSnap)
                ClearClientForcePositionSnapAfterApply(boss, target);

            var responsiveDir = ComputeResponsiveFacingDir(boss, target);
            if (responsiveDir != 0)
                boss.dir = responsiveDir;
        }

        private void ApplyClientReplicaVelocityHints(
            Mob mob,
            ClientMobState target,
            bool hasGravity,
            bool syncY,
            bool preserveLocalMotion,
            bool localKnockback,
            bool safeGroundedLanding,
            double deltaX,
            double deltaY,
            double appliedY)
        {
            if (mob == null)
                return;

            try
            {

                var hostDx = double.IsFinite(target.Dx)
                    ? System.Math.Clamp(target.Dx, -ClientReplicaVelocityMaxRawMagnitude, ClientReplicaVelocityMaxRawMagnitude)
                    : 0.0;
                var localDx = mob.dx + mob.bdx;

                // During a host-selected native action, keep small local phase differences so the
                // animation/skill can finish naturally. Correct meaningful divergence immediately.
                // During this player's own knockback the local velocity is the newer truth.
                if (!localKnockback &&
                    (!preserveLocalMotion ||
                     System.Math.Abs(deltaX) >= ClientGroundedMaxCorrectionPxPerFrame ||
                     System.Math.Abs(localDx - hostDx) > 0.50))
                {
                    mob.dx = hostDx;
                    mob.bdx = 0;
                }

                if (!hasGravity && syncY)
                {
                    var hostDy = double.IsFinite(target.Dy)
                        ? System.Math.Clamp(target.Dy, -ClientReplicaVelocityMaxRawMagnitude, ClientReplicaVelocityMaxRawMagnitude)
                        : 0.0;
                    var localDy = mob.dy + mob.bdy;
                    if (!preserveLocalMotion ||
                        System.Math.Abs(deltaY) >= ClientGroundedMaxCorrectionPxPerFrame ||
                        System.Math.Abs(localDy - hostDy) > 0.50)
                    {
                        mob.dy = hostDy;
                        mob.bdy = 0;
                    }
                }
                else if (safeGroundedLanding)
                {
                    // Teleport/fall recovery starts just above the authoritative floor and lets
                    // vanilla collision perform the final landing instead of forcing Y every frame.
                    mob.dy = 0;
                    mob.bdy = 0;
                    mob.fallStartY = appliedY;
                }
            }
            catch
            {
                // Position convergence above is sufficient if optional velocity fields differ in a proxy build.
            }
        }

        private void TryAlignClientJumpMotion(
            Mob mob,
            ClientMobState target,
            double predictedHostY)
        {
            if (mob == null || !double.IsFinite(predictedHostY))
                return;

            try
            {
                var currentX = GetWorldX(mob);
                var currentY = GetWorldY(mob);
                var belowHost = currentY - predictedHostY;

                // Upward-only positional phase repair. Never move a jumping mob down through a floor.
                if (belowHost >= ClientJumpPhaseBelowHostRecoveryPx &&
                    belowHost <= PixelsPerCase * 5.0)
                {
                    var lift = System.Math.Min(
                        belowHost - ClientGroundedSafeLandingLiftPx,
                        ClientJumpPhaseUpwardCorrectionPxPerFrame);
                    if (lift > 0.0)
                        mob.setPosPixel(currentX, currentY - lift);
                }
            }
            catch
            {
                // Velocity alignment below can still repair the next jump phase.
            }

            try
            {
                var hostDx = double.IsFinite(target.Dx)
                    ? System.Math.Clamp(target.Dx, -ClientJumpVelocityMaxRawMagnitude, ClientJumpVelocityMaxRawMagnitude)
                    : 0.0;
                var hostDy = double.IsFinite(target.Dy)
                    ? System.Math.Clamp(target.Dy, -ClientJumpVelocityMaxRawMagnitude, ClientJumpVelocityMaxRawMagnitude)
                    : 0.0;

                var localDx = mob.dx + mob.bdx;
                var localDy = mob.dy + mob.bdy;

                if (System.Math.Abs(hostDx) > ClientJumpVelocityEpsilon &&
                    (System.Math.Sign(localDx) != System.Math.Sign(hostDx) ||
                     System.Math.Abs(localDx - hostDx) > 0.15))
                {
                    mob.dx = hostDx;
                    mob.bdx = 0;
                }

                if (System.Math.Abs(hostDy) > ClientJumpVelocityEpsilon &&
                    (System.Math.Sign(localDy) != System.Math.Sign(hostDy) ||
                     System.Math.Abs(localDy - hostDy) > 0.12))
                {
                    mob.dy = hostDy;
                    mob.bdy = 0;
                }
            }
            catch
            {
                // Keep the local vanilla jump if optional velocity fields are unavailable.
            }
        }

        private void ClearClientForcePositionSnapAfterApply(Mob mob, ClientMobState applied)
        {
            lock (Sync)
            {
                if (!clientMobTargets.TryGetValue(mob, out var current) ||
                    (!current.ForcePositionSnap && !current.ForceVerticalPositionSnap) ||
                    current.ReceivedFrame != applied.ReceivedFrame)
                {
                    return;
                }

                clientMobTargets[mob] = new ClientMobState(
                    current.X,
                    current.Y,
                    current.Dir,
                    current.Life,
                    current.MaxLife,
                    current.AnimPayload,
                    current.StatePayload,
                    current.Time,
                    current.Dx,
                    current.Dy,
                    current.ReceivedFrame,
                    forcePositionSnap: false,
                    forceVerticalPositionSnap: false);
            }
        }

        private bool ShouldRecoverGroundedMobFromBelowHost(
            ClientMobState target,
            double currentX,
            double currentY,
            double predictedX,
            double predictedY,
            double hostVelocityYPx)
        {
            if (target.Life <= 0 ||
                !double.IsFinite(currentX) || !double.IsFinite(currentY) ||
                !double.IsFinite(predictedX) || !double.IsFinite(predictedY) ||
                !double.IsFinite(hostVelocityYPx))
            {
                return false;
            }

            // Dead Cells Y grows downward. Recover only when the client mob has dropped well below
            // the host's authoritative resting position. Never use this path to push a mob downward.
            var belowHostPx = currentY - predictedY;
            if (belowHostPx < ClientGroundedBelowHostRecoveryDistancePx)
                return false;

            if (System.Math.Abs(predictedX - currentX) > ClientGroundedBelowHostRecoveryMaxHorizontalDriftPx)
                return false;

            // Wait until the host has effectively landed. This avoids fighting legitimate vanilla
            // falls, jumps, drop attacks, and knock-backs.
            return System.Math.Abs(hostVelocityYPx) <= ClientGroundedBelowHostRecoveryMaxHostVerticalSpeedPx;
        }

        private double ToPredictionPixelsPerFrame(double velocity)
        {
            if (!double.IsFinite(velocity))
                return 0.0;

            // Dead Cells entity velocity is normally expressed in case fractions per frame. A few
            // proxy/game revisions expose already-scaled values, so avoid multiplying obvious pixel
            // velocities a second time.
            return System.Math.Abs(velocity) <= 1.5
                ? velocity * PixelsPerCase
                : velocity;
        }

        internal bool ShouldPreserveClientAttackMotion(Mob mob)
        {
            if (mob == null)
                return false;

            if (session.Ai.HasLocalQueuedOrChargingSkill(mob))
                return true;

            try
            {
                var motion =
                    System.Math.Abs(mob.dx) +
                    System.Math.Abs(mob.bdx) +
                    System.Math.Abs(mob.dy) +
                    System.Math.Abs(mob.bdy);
                return motion > 0.02;
            }
            catch
            {
                return false;
            }
        }

        private bool ShouldProcessClientVisualState(Mob mob)
        {
            if (mob == null)
                return false;
            if (BossSyncHelpers.IsBossMob(mob))
            {
                // A dead or dying boss belongs entirely to its native death sequence; forcing
                // host visuals onto it can hold the victory cinematic's end conditions hostage.
                bool dyingBoss;
                try { dyingBoss = mob.destroyed || mob.life <= 0; }
                catch { dyingBoss = true; }
                if (dyingBoss)
                    return false;

                // While a boss-intro cinematic runs locally, the cine script owns the boss.
                // Interpolating/snapping it to the host's live fight position (the Hand of the
                // King WALKS IN during his intro) or forcing host anims makes the cine's end
                // conditions unreachable — letterboxed camera and control lock for the whole
                // fight. Life sync is applied before this gate, so HP truth still flows during
                // the cinematic; full visual sync resumes the frame the cine ends.
                return !ModEntry.IsLocalBossIntroCineActive();
            }
            if (session.Ai.HasValidLivingPlayerCombatTarget(mob))
                return true;
            if (session.Ai.IsClientNetworkAttackActive(mob))
                return true;

            if (TryGetMobVisibilityState(mob, out var isOnScreen, out var isOutOfGame, out var onScreenRecent))
            {
                if (isOnScreen || !isOutOfGame || onScreenRecent > 0.0)
                    return true;
            }

            return false;
        }

        internal void ApplyClientAnimationStateBeforeUpdate(Mob self)
        {
            ClientMobState target;
            var shouldApplyAnimThisFrame = true;
            lock (Sync)
            {
                if (!clientMobTargets.TryGetValue(self, out target))
                    return;

                shouldApplyAnimThisFrame = ShouldApplyClientAnimationForFrameLocked(self);
            }

            // While a boss-intro cinematic is running locally, the cine script owns the boss.
            // Forcing the host's (already-fighting) animation payload onto it here kept the
            // intro from ever reaching its end conditions — letterbox and control lock held
            // forever for the second player into the arena (reported on Death). Sync resumes
            // on the first frame after the cine ends.
            if (BossSyncHelpers.IsBossMob(self) && ModEntry.IsLocalBossIntroCineActive())
                return;

            if (!ShouldProcessClientVisualState(self))
                return;

            var responsiveDir = ComputeResponsiveFacingDir(self, target);
            if (responsiveDir != 0)
                self.dir = responsiveDir;

            if (session.Ai.HasLocalQueuedOrChargingSkill(self))
                return;

            // Ordinary mobs keep their local queued attack animation until it completes. Bosses
            // continue accepting host animation transitions during the presentation lease so
            // multi-stage attacks and phase-specific telegraphs do not freeze on an earlier frame.
            if (session.Ai.IsClientNetworkAttackActive(self) && !BossSyncHelpers.IsBossMob(self))
                return;

            if (!shouldApplyAnimThisFrame)
                return;

            if (ApplyAnimPayload(self, target.AnimPayload) && BossSyncHelpers.IsBossMob(self))
                session.Ai.MarkClientBossSkillCallbackLease(self);
        }

        private bool ShouldApplyClientAnimationForFrameLocked(Mob mob)
        {
            if (mob == null)
                return true;

            try
            {
                var level = mob._level ?? session.Registry.CurrentLevel;
                if (level == null)
                    return true;

                var frame = level.ftime;
                if (clientLastAnimationApplyFrameByMob.TryGetValue(mob, out var lastFrame) &&
                    lastFrame == frame)
                {
                    return false;
                }

                clientLastAnimationApplyFrameByMob[mob] = frame;
                return true;
            }
            catch
            {
                return true;
            }
        }

        private bool ApplyAnimPayload(Mob mob, string? payload)
        {
            if (mob == null || mob.life <= 0 || mob.destroyed)
                return false;

            var safePayload = payload ?? string.Empty;

            // For bosses, force animation sync even if the payload is the same
            // This ensures boss transformations and phase changes are visually synced
            if (BossSyncHelpers.IsBossMob(mob) && !string.IsNullOrWhiteSpace(safePayload))
            {
                return ApplyBossAnimPayloadForce(mob, safePayload);
            }
            lock (Sync)
            {
                if (clientLastAppliedAnimPayloadByMob.TryGetValue(mob, out var lastApplied) &&
                    string.Equals(lastApplied, safePayload, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (!TryGetParsedAnimPayloadCached(safePayload, out var parsed))
                return false;

            var spr = mob.spr;
            if (spr == null)
                return false;

            var animManager = GetMobAnimManager(mob);
            if (animManager == null)
                return false;

            try
            {
                var top = GetTopAnimInstance(animManager);
                var currentGroup = top?.group?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(currentGroup))
                    currentGroup = spr.groupName?.ToString() ?? string.Empty;

                if (!string.Equals(currentGroup, parsed.Group, StringComparison.Ordinal))
                {
                    // A host anim name the local lib does not contain (lib swapped mid-transition,
                    // different asset variant) must be skipped, not handed to slib to throw on.
                    if (!SpriteHasAnimGroup(spr, parsed.Group))
                        return false;

                    animManager.play(parsed.Group.AsHaxeString(), null, null).loop(null);
                    top = GetTopAnimInstance(animManager);
                }

                if (top != null)
                {
                    if (top.reverse != parsed.Reverse)
                        top.reverse = parsed.Reverse;
                    if (System.Math.Abs(top.speed - parsed.Speed) > ClientAnimSpeedEpsilon)
                        top.speed = parsed.Speed;
                }
            }
            catch
            {
                return false;
            }

            // Cache only after the sprite and animation manager accepted the payload. Boss and
            // helper proxies can receive their first host snapshot before native graphics finish
            // initialization; caching that failed attempt permanently hid later phase animations.
            lock (Sync)
                clientLastAppliedAnimPayloadByMob[mob] = safePayload;

            return true;
        }
    }
}
