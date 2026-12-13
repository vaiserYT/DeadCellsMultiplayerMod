namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal static class MobSyncConstants
    {
        internal const int ParsedAnimPayloadCacheLimit = 1024;
        internal const double ClientInterpolationAlpha = 0.72;

        /// <summary>Coalesce rapid client hit MOBEVENT spam; keep small so multi-hit weapons still report.</summary>
        internal const double ClientAnimSpeedEpsilon = 0.05;

        /// <summary>Frames to wait before re-forcing the same boss anim group after a forced play(); prevents fighting the local animation state machine at frame rate (which pins the anim to frame 0).</summary>
        internal const double ClientBossAnimForceReplayCooldownFrames = 20.0;

        /// <summary>Upper clamp for anim speed carried in payloads; a corrupt value must not fast-forward frames unbounded.</summary>
        internal const double MaxClientAnimPayloadSpeed = 10.0;

        internal static readonly bool ClientSyncVerticalPosition = false;
        internal const double ClientTurnSnapDeltaPx = 2.0;
        internal const double MobStatePositionEpsilon = 0.25;
        internal const double HostMobStateMidPositionEpsilon = 1.20;
        internal const double HostMobStateDormantPositionEpsilon = 6.00;
        internal const double MobFallbackMinimumScoreGap = 4.0;

        /// <summary>Client-side recovery radius for an authoritative snapshot whose sync-id mapping was lost.</summary>
        internal const double ClientStateRebindMaxDistancePx = 24.0 * 48.0;

        /// <summary>Nearest same-type candidate must beat the next candidate by this many pixels before rebinding.</summary>
        internal const double ClientStateRebindMinimumGapPx = 12.0;

        /// <summary>Cooldown in frames between logging ambiguous fallback rejections to prevent log spam.</summary>
        internal const int AmbiguousFallbackLogCooldownFrames = 60;

        /// <summary>Client/host mobs can drift while fighting. Direct sync-id hits are allowed within this many pixels instead of requiring exact coordinates.</summary>
        internal const double MobHitTrustedSyncIdDistancePx = 24.0 * 64.0;

        /// <summary>Host-side fallback radius for client kill reports whose sync id was pruned locally while the mob is still alive.</summary>
        internal const double MobHitMissingSyncIdRebindDistancePx = 24.0 * 48.0;

        /// <summary>How often the host catch-up pass covers remaining tracked mobs.</summary>
        internal const double HostAuthoritativeFullResyncIntervalFrames = 45.0;

        // A visible mob's affect/boss metadata is refreshed at a bounded cadence when no
        // explicit dirty hook fired. This avoids rebuilding the same payload every frame while
        // still converging phase changes within 100 ms at 30 FPS.
        internal const double HostStatePayloadRefreshIntervalFrames = 3.0;

        /// <summary>Reliable keyframe interval for mobs actively fighting or visible to either player.</summary>
        internal const double HostActiveReliableKeyframeIntervalFrames = 8.0;

        /// <summary>Bosses get a tighter reliable state cadence without increasing traffic for every normal mob.</summary>
        internal const double HostBossReliableKeyframeIntervalFrames = 3.0;

        /// <summary>After a level registry rebuild, resend MOBREG + catch-up a few times for late-loading clients.</summary>
        internal const int HostAuthoritativeBootstrapResyncCount = 6;

        internal const double HostAuthoritativeBootstrapResyncIntervalFrames = 5.0;

        // After bootstrap, heal a missed/failed runtime registration or a late-loading client.
        internal const double HostMobRegistryHeartbeatIntervalFrames = 30.0 * 3.0;

        /// <summary>
        /// MOBREG resends re-armed by a runtime spawn (summon/malaise/elite). One send can be lost
        /// or rejected by a still-loading client, which would leave the mob host-only forever.
        /// </summary>
        internal const int RuntimeSpawnRegistryResendCount = 3;

        /// <summary>Max mobs included in one catch-up pass (byte budget still applies).</summary>
        internal const int HostPriorityResyncCatchUpBudgetPerFlush = 48;

        /// <summary>Keep a short host-side tombstone for dead mobs so clients that miss the one death packet still clean up 0-HP ghosts.</summary>
        internal const int HostAuthoritativeDeathTombstoneResendCount = 18;

        internal const double HostAuthoritativeDeathTombstoneResendIntervalFrames = 8.0;
        internal const double HostAuthoritativeDeathTombstoneRetainFrames = 30.0 * 20.0;

        /// <summary>Client-side dormant tombstone for a host-owned sync id whose local replica was removed without a host-confirmed death.</summary>
        internal const double ClientMobTombstoneRetainFrames = 30.0 * 30.0;

        /// <summary>Cap on simultaneous client tombstones so a desync storm cannot grow the dictionary unbounded.</summary>
        internal const int ClientMobTombstoneMaxCount = 128;

        /// <summary>Cooldown between replica-recreate attempts for a tombstoned sync id (rate-limits recreation without starving recovery).</summary>
        internal const double ClientMobTombstoneRecreateCooldownFrames = 10.0;

        /// <summary>After this many failed recreate attempts the tombstone is released (e.g. an unconstructable host-only type).</summary>
        internal const int ClientMobTombstoneMaxRecreateFails = 4;

        /// <summary>Distance where the client stops smoothing and snaps to the host to avoid drawing enemies through walls.</summary>
        internal const double ClientAuthoritativeHardSnapDistancePx = 24.0 * 10.0;

        /// <summary>Clamp host velocity prediction so reduced-rate packets cannot overshoot through walls on clients.</summary>
        internal const double ClientMaxPredictionFrames = 4.0;

        /// <summary>
        /// How far past its last packet a walking enemy keeps moving on the client. Moving enemies are
        /// sent about every 3 frames (50 ms) and arrive with network jitter on top; at 1.5 frames the
        /// enemy stopped and waited for each packet (measured as 70-135 ms stalls online). 4 frames
        /// covers a late packet; the per-frame X correction limits keep any overshoot to a few pixels.
        /// </summary>
        internal const double ClientGroundedMaxPredictionFrames = 4.0;

        /// <summary>Ground mobs are corrected in small X steps. Direct large setPos snaps cut through solid tiles and corners.</summary>
        internal const double ClientGroundedBaseCorrectionPxPerFrame = 2.25;

        internal const double ClientGroundedMaxCorrectionPxPerFrame = 4.50;
        internal const double ClientGroundedMaxDirectCorrectionDistancePx = 24.0 * 8.0;

        /// <summary>During a local knockback, host corrections wait unless the gap exceeds this.</summary>
        internal const double ClientLocalKnockbackMaxFreeDriftPx = 24.0 * 4.0;

        /// <summary>Large grounded drift (elite teleports/charges or a missed packet) must still converge instead of freezing forever.</summary>
        internal const double ClientGroundedLargeDriftCorrectionPxPerFrame = 10.0;

        internal const double ClientGroundedEmergencyDriftCorrectionPxPerFrame = 16.0;
        internal const double ClientGroundedEmergencyDriftDistancePx = 24.0 * 20.0;
        internal const double ClientGroundedMaxVerticalMismatchPx = 18.0;

        /// <summary>Unlabelled discontinuities are teleports only when horizontal motion dominates.</summary>
        internal const double ClientTeleportHorizontalSnapDistancePx = 24.0 * 4.0;

        internal const double ClientTeleportUnlabelledMaxVerticalDeltaPx = 24.0 * 3.0;
        internal const double ClientTeleportHorizontalDominanceRatio = 1.25;
        internal const double ClientTeleportAnimSnapDistancePx = 24.0;
        internal const double ClientTeleportVerticalSnapMinimumDeltaPx = 24.0;
        internal const double ClientTeleportVerticalSnapMaxHostVerticalSpeedPx = 3.0;

        /// <summary>
        /// Any single unlabelled discontinuity this large (in either axis) is treated as a
        /// teleport even when it is not horizontally dominant. High-BC blink enemies warp
        /// diagonally/vertically and some carry no teleport anim token; without this backstop
        /// their jump lands the client in the ordinary-interpolation path and drifts for the
        /// whole encounter. Kept well above any real single-frame run/fall delta.
        /// </summary>
        internal const double ClientTeleportUnlabelledMagnitudeSnapDistancePx = 24.0 * 9.0;

        /// <summary>Place gravity mobs slightly above the authoritative landing point and let vanilla collision finish the landing.</summary>
        internal const double ClientGroundedSafeLandingLiftPx = 18.0;

        /// <summary>Upward-only safety recovery for a gravity mob that fell below the host's landed position.</summary>
        internal const double ClientGroundedBelowHostRecoveryDistancePx = 16.0;

        internal const double ClientGroundedBelowHostRecoveryMaxHorizontalDriftPx = 24.0 * 6.0;
        internal const double ClientGroundedBelowHostRecoveryMaxHostVerticalSpeedPx = 1.5;

        /// <summary>Jumping chase attacks keep vanilla motion but receive bounded host phase/velocity alignment.</summary>
        internal const double ClientJumpPhaseUpwardCorrectionPxPerFrame = 6.0;

        internal const double ClientJumpPhaseBelowHostRecoveryPx = 24.0;
        internal const double ClientJumpVelocityEpsilon = 0.03;
        internal const double ClientJumpVelocityMaxRawMagnitude = 4.0;

        /// <summary>Bound host velocity hints used by non-boss client replicas; prevents corrupt snapshots from injecting extreme local physics.</summary>
        internal const double ClientReplicaVelocityMaxRawMagnitude = 8.0;

        internal const double ClientAiAuthorityLockDurationSeconds = 99999.0;

        /// <summary>Boss replicas converge much more tightly than ordinary grounded mobs.</summary>
        internal const double ClientBossHardSnapDistancePx = 24.0 * 3.0;

        internal const double ClientBossMinimumInterpolationAlpha = 0.82;
        internal const double ClientBossMaxPredictionFrames = 1.5;
        internal const double ClientBossVisualVelocityMaxRawMagnitude = 12.0;
        internal const double AuthoritativeAffectPresenceSeconds = 99999.0;
        internal const double PixelsPerCase = 24.0;
        internal const double ClientNetworkAttackMinActiveFrames = 20.0;

        /// <summary>
        /// A malformed or boss-specific native skill must not leave the client replica autonomous
        /// forever.  Twenty seconds is long enough for multi-stage attacks, leaps and projectile
        /// cleanup, after which only a still queued/charging skill may retain the visual lease.
        /// </summary>
        internal const double ClientBossVisualAttackMaxActiveFrames = 30.0 * 20.0;

        /// <summary>Retry an early boss attack briefly while a native phase/proxy replacement finishes registering.</summary>
        internal const double ClientPendingBossAttackRetryFrames = 30.0 * 1.5;

        internal const int ClientPendingBossAttackLimit = 64;
        internal const string ContactAttackPacketSkillId = "@contact";
        internal const string OldSkillPreparePacketPrefix = "@oldprep:";
        internal const string OldSkillChargeCompletePacketPrefix = "@oldcc:";
        internal const string OldSkillExecutePacketPrefix = "@oldexec:";
        internal const string NewSkillExecutePacketPrefix = "@newexec:";
        internal const int MobWirePacketByteBudget = 4096;

        /// <summary>
        /// MOBMOVE is the one mob line sent as an unreliable Steam datagram, which Steam rejects
        /// above 1200 bytes. Under the old shared 4096 budget a busy room produced move lines
        /// that were dropped whole online while arriving intact over localhost TCP.
        /// </summary>
        internal const int MobMoveWirePacketByteBudget = 1000;

        /// <summary>
        /// MOBDRAW is sent unreliably; a lost interest-granting draw used to strand the host
        /// relevance gate forever. Re-assert interest this often (~2s at 30fps) while visible.
        /// </summary>
        internal const double ClientDrawHeartbeatIntervalFrames = 30.0 * 2.0;

        internal static double GetClientInterpolationAlpha()
        {
            var configured = MultiplayerSettingsStorage.MobsInterpolationQuality;
            if (double.IsNaN(configured) || double.IsInfinity(configured))
                return ClientInterpolationAlpha;

            return System.Math.Clamp(configured, 0.20, 1.00);
        }

        /// <summary>User toggle (and dev flag); combined per-mob with <c>!hasGravity</c> for client mob Y sync.</summary>
        internal static bool IsClientVerticalSyncEnabled()
        {
            return ClientSyncVerticalPosition || MultiplayerSettingsStorage.SyncVerticalPosition;
        }
    }
}
