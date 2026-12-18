using dc;


namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        /// <summary>Assigned id for the listen-server host (<see cref="NetNode"/>).</summary>
        internal const int MultiplayerHostAssignedId = 1;

        internal static bool IsLocalPlayerDowned()
        {
            return Instance != null && Instance._localFakeDead;
        }

        internal static bool ShouldAnchorLocalDownedCorpse()
        {
            return Instance != null && Instance._localFakeDead;
        }

        /// <summary>
        /// True when the session host is fake-dead (on host) or their down state was received (on client).
        /// </summary>
        internal static bool IsSessionHostDowned(NetNode? net)
        {
            if (net == null || !net.IsAlive)
                return false;
            if (net.IsHost)
                return IsLocalPlayerDowned();
            return IsRemotePlayerDowned(MultiplayerHostAssignedId);
        }

        private long _walkUntil;
        internal static bool WalkInTransition => Instance is { _carryDeathThroughExit: true } mod &&
            Environment.TickCount64 < mod._walkUntil;

        internal static void PrepareDownedExit(Entity target, bool walkIn = false)
        {
            var instance = Instance;
            var hero = me;
            if (instance == null || hero == null || !instance._localFakeDead)
                return;

            // The exit cinematic must be the only owner of motion during the load.
            // Keep the down state until onLevelChanged. A refused door can then resume
            // normal downed maintenance when the transition watchdog releases it.
            int cx = target.cx, cy = target.cy;
            instance._carryDeathThroughExit = true;
            instance._walkUntil = walkIn ? Environment.TickCount64 + 30000 : 0;
            instance.StopLocalDeadCine();
            instance.RestoreLocalHeroPhysics(hero);
            try { hero.setPosCase(cx, cy, 0.5, 1.0); } catch { }
        }

        internal static bool IsRemotePlayerDowned(int userId)
        {
            var instance = Instance;
            if (instance == null || userId <= 0)
                return false;

            if (!instance._remoteDowned.TryGetValue(userId, out var state) || state == null)
                return false;

            var localLevelId = instance.GetCurrentLevelId();
            if (!string.IsNullOrEmpty(localLevelId) &&
                !string.IsNullOrEmpty(state.LevelId) &&
                !string.Equals(localLevelId, state.LevelId, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        internal static bool HasAnyPlayerDownedForCombat()
        {
            var instance = Instance;
            if (instance == null)
                return false;

            if (instance._localFakeDead)
                return true;

            if (instance._remoteDowned.Count == 0)
                return false;

            var localLevelId = instance.GetCurrentLevelId();
            foreach (var state in instance._remoteDowned.Values)
            {
                if (state == null)
                    continue;
                if (string.IsNullOrEmpty(localLevelId) ||
                    string.IsNullOrEmpty(state.LevelId) ||
                    string.Equals(localLevelId, state.LevelId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsEntityDownedForCombat(Entity? entity)
        {
            if (entity == null)
                return false;

            var localHero = me ?? ModCore.Modules.Game.Instance?.HeroInstance;
            if (localHero != null && ReferenceEquals(entity, localHero))
                return IsLocalPlayerDowned();

            var net = _net;
            var localId = net?.id ?? 0;
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client == null || !ReferenceEquals(entity, client))
                    continue;

                var remoteId = clientIds[i];
                if (remoteId <= 0)
                    return false;
                if (localId > 0 && remoteId == localId)
                    return IsLocalPlayerDowned();
                return IsRemotePlayerDowned(remoteId);
            }

            return false;
        }
    }
}
