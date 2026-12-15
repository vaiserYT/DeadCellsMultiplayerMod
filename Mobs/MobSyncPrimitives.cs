using System.Globalization;
using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.pr;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal static class MobSyncPrimitives
    {
        internal static bool TrySplitStateTypeSignature(string? rawValue, out string typeId, out string runtimeClass)
        {
            typeId = string.Empty;
            runtimeClass = string.Empty;

            if (string.IsNullOrWhiteSpace(rawValue))
                return false;

            var value = rawValue.Trim();
            var pipeIndex = value.IndexOf('|');
            if (pipeIndex < 0)
                return false;

            if (pipeIndex > 0)
                typeId = NormalizeMobTypeKey(value[..pipeIndex]);

            if (pipeIndex + 1 < value.Length)
                runtimeClass = NormalizeMobTypeKey(value[(pipeIndex + 1)..]);

            return !string.IsNullOrWhiteSpace(typeId) || !string.IsNullOrWhiteSpace(runtimeClass);
        }

        internal static string GetMobTypeIdSafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                return NormalizeMobTypeKey(mob.type?.ToString());
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static string GetMobRuntimeClassKeySafe(Mob? mob)
        {
            if (mob == null)
                return string.Empty;

            try
            {
                var runtimeType = mob.GetType();
                if (runtimeType == null)
                    return string.Empty;

                return NormalizeMobTypeKey(runtimeType.FullName ?? runtimeType.Name);
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static string NormalizeMobTypeKey(string? rawType)
        {
            if (string.IsNullOrWhiteSpace(rawType))
                return string.Empty;

            var value = rawType.Trim();

            var slash = value.LastIndexOf('/');
            var dot = value.LastIndexOf('.');
            var colon = value.LastIndexOf(':');
            var separator = System.Math.Max(System.Math.Max(slash, dot), colon);
            if (separator >= 0 && separator + 1 < value.Length)
                value = value[(separator + 1)..];

            return value.Trim();
        }

        internal static bool IsMobHostileToPlayers(Mob? mob)
        {
            if (mob == null)
                return false;

            try
            {
                var level = mob._level;
                var mobTeam = mob._team;
                if (level == null || mobTeam == null)
                    return false;

                return ReferenceEquals(mobTeam, level.teamMob);
            }
            catch
            {
                return false;
            }
        }

        internal static int SafeMobMaxLife(Mob mob)
        {
            try
            {
                return mob.maxLife > 0 ? mob.maxLife : 1;
            }
            catch
            {
                return 1;
            }
        }

        internal static bool SafeDestroyed(Mob mob)
        {
            try { return mob.destroyed; } catch { return true; }
        }

        internal static double ReadBdx(Mob mob)
        {
            try { return mob.bdx; } catch { return 0.0; }
        }

        /// <summary>
        /// True when this mob is culled on THIS machine (far from the local hero, vanilla is not
        /// simulating it). Client-side, such mobs must not be pushed into vanilla simulation:
        /// their behavior state was never proximity-initialized, and forcing them awake makes vanilla
        /// update null-deref a few frames later (Null access .cx while fighting far from the
        /// host). Returns false on any read failure so callers fall back to existing behavior.
        /// </summary>
        internal static bool IsMobCulledLocally(Mob mob)
        {
            if (mob == null)
                return false;

            try
            {
                return mob.isOutOfGame && !mob.isOnScreen;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryGetMobLifeAndMaxSafe(Mob mob, out int life, out int maxLife)
        {
            life = 0;
            maxLife = 1;
            if (mob == null)
                return false;

            try
            {
                life = mob.life;
                maxLife = System.Math.Max(1, mob.maxLife);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static int GetMobLifeOrFallback(Mob mob, int fallback)
        {
            if (mob == null)
                return fallback;

            try
            {
                return mob.life < 0 ? 0 : mob.life;
            }
            catch
            {
                return fallback;
            }
        }

        internal static bool IsHost(NetNode? net) => net != null && net.IsAlive && net.IsHost;
        internal static bool IsClient(NetNode? net) => net != null && net.IsAlive && !net.IsHost;

        internal static string GetLevelTraceIdSafe(Level? level)
        {
            if (level == null)
                return string.Empty;

            try
            {
                return level.map?.id?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static int GetEntityCountSafe(Level? level)
        {
            try
            {
                return level?.entities?.length ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        internal static string GetLevelRuntimeKey(Level? level)
        {
            if (level == null)
                return string.Empty;

            try
            {
                return RuntimeHelpers.GetHashCode(level).ToString("X8", CultureInfo.InvariantCulture);
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static string MobSyncNetRoleForTrace(NetNode? net) =>
            net == null || !net.IsAlive ? "none" : (net.IsHost ? "host" : "client");

        internal static bool TryGetMobVisibilityState(Mob mob, out bool isOnScreen, out bool isOutOfGame, out double onScreenRecent)
        {
            isOnScreen = false;
            isOutOfGame = true;
            onScreenRecent = 0.0;
            if (mob == null)
                return false;

            try
            {
                isOnScreen = mob.isOnScreen;
                isOutOfGame = mob.isOutOfGame;
                onScreenRecent = mob.onScreenRecent;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsApproximatelyEqual(double a, double b, double epsilon)
        {
            return System.Math.Abs(a - b) <= epsilon;
        }

        internal static bool IsBossRelatedEntity(string? type)
        {
            if (string.IsNullOrWhiteSpace(type))
                return false;

            var lowerType = type.ToLowerInvariant();
            return lowerType.Contains("tentacle") ||
                   lowerType.Contains("claw") ||
                   lowerType.Contains("hand") ||
                   lowerType.Contains("eye") ||
                   lowerType.Contains("scythe") ||
                   lowerType.Contains("appendage") ||
                   lowerType.Contains("proxy") ||
                   lowerType.Contains("ttcl");
        }

        /// <summary>
        /// Quantizes world coordinates to integer CELLS (floor(world / PixelsPerCase)). A mob's
        /// cell is stable across host/client even when the peers' pixel coordinates drift by a
        /// fraction of a tile (spawn snapping, gravity landing, interpolation: 1000.0 vs 1000.1
        /// both live in the same cell), so cells are the correct granularity for cross-peer
        /// identity/position matching. The old int32-pixel quantization flipped at a 0.5px
        /// boundary, which is far below the real host/client coordinate divergence.
        /// </summary>
        internal static void QuantizeWorldPositionToCells(double x, double y, out int cx, out int cy)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                cx = 0;
                cy = 0;
                return;
            }

            const double lim = int.MaxValue - 8;
            cx = (int)System.Math.Clamp(System.Math.Floor(x / PixelsPerCase), -lim, lim);
            cy = (int)System.Math.Clamp(System.Math.Floor(y / PixelsPerCase), -lim, lim);
        }

        /// <summary>Computes a mob's integer cell from its live world position.</summary>
        internal static void GetMobWorldCells(Mob? mob, out int cx, out int cy)
        {
            if (mob == null)
            {
                cx = 0;
                cy = 0;
                return;
            }

            try
            {
                QuantizeWorldPositionToCells(GetWorldX(mob), GetWorldY(mob), out cx, out cy);
            }
            catch
            {
                cx = 0;
                cy = 0;
            }
        }

        internal static bool IsRoomSpawn(string? type) => type?.StartsWith("@room_", StringComparison.Ordinal) == true;

        private static string ScopedType(Mob mob)
        {
            var type = GetMobTypeIdSafe(mob);
            var level = mob._level;
            return level != null && level.isSubLevel
                ? $"@room_{level.map?.seed}_{type}" : type;
        }

        internal static string BuildMobStateTypeSignature(Mob mob)
        {
            var typeId = ScopedType(mob);
            var runtimeClass = GetMobRuntimeClassKeySafe(mob);

            if (!string.IsNullOrWhiteSpace(typeId) && !string.IsNullOrWhiteSpace(runtimeClass))
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{typeId}|{runtimeClass}");
            }

            if (!string.IsNullOrWhiteSpace(typeId))
                return typeId;

            return runtimeClass;
        }

        internal static bool DoesMobMatchStateType(Mob? mob, string? stateType)
        {
            if (mob == null)
                return false;

            if (string.IsNullOrWhiteSpace(stateType))
                return true;

            var actualType = ScopedType(mob);
            var actualClass = GetMobRuntimeClassKeySafe(mob);

            if (TrySplitStateTypeSignature(stateType, out var expectedType, out var expectedClass))
            {
                var typeMatches = string.IsNullOrWhiteSpace(expectedType) ||
                                  (!string.IsNullOrWhiteSpace(actualType) &&
                                   string.Equals(expectedType, actualType, StringComparison.OrdinalIgnoreCase));

                var classMatches = string.IsNullOrWhiteSpace(expectedClass) ||
                                   (!string.IsNullOrWhiteSpace(actualClass) &&
                                    string.Equals(expectedClass, actualClass, StringComparison.OrdinalIgnoreCase));

                return typeMatches && classMatches;
            }

            var legacyExpected = NormalizeMobTypeKey(stateType);
            if (string.IsNullOrWhiteSpace(legacyExpected))
                return true;

            if (!string.IsNullOrWhiteSpace(actualType) &&
                string.Equals(legacyExpected, actualType, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(actualClass) &&
                string.Equals(legacyExpected, actualClass, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        internal static int NormalizeDir(int dir)
        {
            if (dir < 0) return -1;
            if (dir > 0) return 1;
            return 0;
        }

        internal static double GetWorldX(Entity entity)
        {
            return (entity.cx + entity.xr) * PixelsPerCase;
        }

        internal static double GetWorldY(Entity entity)
        {
            return (entity.cy + entity.yr) * PixelsPerCase;
        }

        internal static double GetSyncX(Entity entity)
        {
            try
            {
                var spr = entity.spr;
                if (spr != null)
                    return spr.x;
            }
            catch
            {
            }

            return GetWorldX(entity);
        }

        internal static double GetSyncY(Entity entity)
        {
            try
            {
                var spr = entity.spr;
                if (spr != null)
                    return spr.y;
            }
            catch
            {
            }

            return GetWorldY(entity);
        }
    }
}
