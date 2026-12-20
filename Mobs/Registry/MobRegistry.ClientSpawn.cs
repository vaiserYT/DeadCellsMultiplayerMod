using System.Reflection;
using ModCore.Utilities;
using Type = System.Type;
using dc.en;
using dc.pr;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Client-side replica creation for mobs that exist only on the host.
    /// </summary>
    /// <remarks>
    /// MOBREG can only ever BIND a NetId to a mob the client already has. Level-bootstrap mobs are
    /// fine because both peers generate the same level, but anything the host spawns at runtime —
    /// malaise waves, summons, elite replacements — has no local counterpart, so the registration is
    /// dropped and the enemy is invisible to the second player.
    ///
    /// This builds the missing replica by runtime class name. The host's type signature is
    /// "typeId|RuntimeClass"; the runtime class is a real Haxe-backed type in the generated
    /// GameProxy assembly, so it can be resolved by name and constructed the same way the mod
    /// already constructs a GhostKing: (Level, int x, int y) then init().
    ///
    /// The spawned replica is a puppet like every other client mob — client AI stays locked and the
    /// host remains authoritative for position, HP, state and death. Unsupported type lookups are
    /// cached; a failed native initialization must never be registered as a healthy replica.
    /// </remarks>
    internal sealed partial class MobRegistry
    {
        private readonly Dictionary<string, Type?> _clientSpawnTypeCache = new(StringComparer.Ordinal);
        private long _clientSpawnAttempts;
        private long _clientSpawnSucceeded;

        /// <summary>
        /// Extracts the runtime class portion of a host type signature ("typeId|RuntimeClass").
        /// </summary>
        private string ExtractRuntimeClassKey(string? typeSignature)
        {
            if (string.IsNullOrWhiteSpace(typeSignature))
                return string.Empty;

            var pipe = typeSignature.LastIndexOf('|');
            if (pipe >= 0 && pipe + 1 < typeSignature.Length)
                return typeSignature[(pipe + 1)..].Trim();

            return typeSignature.Trim();
        }

        private Type? ResolveMobRuntimeType(string runtimeClass)
        {
            if (string.IsNullOrWhiteSpace(runtimeClass))
                return null;

            lock (_clientSpawnTypeCache)
            {
                if (_clientSpawnTypeCache.TryGetValue(runtimeClass, out var cached))
                    return cached;
            }

            Type? found = null;
            try
            {
                // Scoped to the assembly that already provided the Mob base type. A full
                // AppDomain scan with GetTypes() would force every type in every loaded assembly
                // to resolve, which is both slow and risky next to a Hashlink-backed proxy.
                found = FindMobTypeInAssembly(typeof(Mob).Assembly, runtimeClass);
            }
            catch
            {
                found = null;
            }

            lock (_clientSpawnTypeCache)
            {
                _clientSpawnTypeCache[runtimeClass] = found;
            }

            return found;
        }

        private Type? FindMobTypeInAssembly(Assembly assembly, string runtimeClass)
        {
            try
            {
                foreach (var type in assembly.GetTypes())
                {
                    if (type.IsAbstract || !typeof(Mob).IsAssignableFrom(type))
                        continue;
                    if (!string.Equals(type.Name, runtimeClass, StringComparison.Ordinal))
                        continue;

                    return type;
                }
            }
            catch
            {
                // A partially-loaded assembly can throw on GetTypes; treat as no match.
            }

            return null;
        }

        /// <summary>
        /// Finds a usable replica constructor.
        /// </summary>
        /// <remarks>
        /// Concrete mobs do NOT expose <c>dc.Entity</c>'s <c>(Level, int, int)</c> shape. The real
        /// signatures are <c>dc.en.Mob(Level, int x, int y, string kind, int dmgTier, int lifeTier)</c>
        /// and, for typical subclasses such as Zombie or MamaTick,
        /// <c>(Level, int x, int y, int dmgTier, int lifeTier)</c>. Only the base Entity declares the
        /// three-argument form, so demanding it matched essentially no real mob type and every
        /// dynamic spawn failed with "no_ctor" - which is why malaise/summoned enemies existed on the
        /// host only. Accept any constructor that begins with (Level, int, int) and whose remaining
        /// parameters can be defaulted, preferring the one with fewest extras.
        /// </remarks>
        private ConstructorInfo? ResolveMobReplicaConstructor(Type mobType)
        {
            ConstructorInfo? best = null;
            var bestExtraCount = int.MaxValue;

            ConstructorInfo[] ctors;
            try
            {
                ctors = mobType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch
            {
                return null;
            }

            foreach (var ctor in ctors)
            {
                var parameters = ctor.GetParameters();
                if (parameters.Length < 3)
                    continue;
                if (parameters[0].ParameterType != typeof(Level))
                    continue;
                if (parameters[1].ParameterType != typeof(int) || parameters[2].ParameterType != typeof(int))
                    continue;

                var usable = true;
                for (var i = 3; i < parameters.Length; i++)
                {
                    var parameterType = parameters[i].ParameterType;
                    if (parameterType.IsValueType || parameterType == typeof(string) || parameterType == typeof(dc.String))
                        continue;

                    usable = false;
                    break;
                }

                if (!usable)
                    continue;

                var extraCount = parameters.Length - 3;
                if (extraCount >= bestExtraCount)
                    continue;

                bestExtraCount = extraCount;
                best = ctor;
            }

            return best;
        }

        private object?[] BuildMobReplicaConstructorArgs(
            ConstructorInfo ctor, Level level, int cx, int cy, string? typeSignature)
        {
            var parameters = ctor.GetParameters();
            var args = new object?[parameters.Length];
            args[0] = level;
            args[1] = cx;
            args[2] = cy;

            for (var i = 3; i < parameters.Length; i++)
            {
                var parameter = parameters[i];
                if (parameter.ParameterType == typeof(string) || parameter.ParameterType == typeof(dc.String))
                {
                    // Template mobs (Bat/S_Worm/etc.) need their real kind during native
                    // construction to find assets and skill data. A later HP snapshot cannot
                    // repair a constructor that already dereferenced a null kind.
                    var kind = DeadCellsMultiplayerMod.PortableCore.MobSpawnAuthority.RequireKind(typeSignature);
                    args[i] = parameter.ParameterType == typeof(dc.String) ? kind.AsHaxeString() : (object)kind;
                    continue;
                }
                int tierStart = parameters[3].ParameterType == typeof(dc.String) ? 4 : 3;
                if (parameters.Length == tierStart + 2 && i >= tierStart &&
                    parameters[tierStart].ParameterType == typeof(int) && parameters[tierStart + 1].ParameterType == typeof(int))
                {
                    args[i] = i == tierStart ? level.map.mobDmgTier : level.map.mobLifeTier;
                    continue;
                }
                if (parameter.HasDefaultValue)
                {
                    args[i] = parameter.DefaultValue;
                    continue;
                }

                var parameterType = parameter.ParameterType;
                args[i] = parameterType.IsValueType ? Activator.CreateInstance(parameterType) : null;
            }

            return args;
        }

        /// <summary>
        /// Creates a client replica for a host-only mob. Returns null when the type cannot be built.
        /// </summary>
        /// <param name="x">Host world position in PIXELS, as carried by MOBREG.</param>
        /// <param name="y">Host world position in PIXELS, as carried by MOBREG.</param>
        private bool IsBeholderTentacle(string? typeSignature) =>
            string.Equals(ExtractRuntimeClassKey(typeSignature), "BeholderTtcl", StringComparison.OrdinalIgnoreCase);

        private Mob? TryCreateClientMobReplica(string? typeSignature, double x, double y)
        {
            // The local boss creates and owns the entire wave. If the host is ahead,
            // wait for native registration so the arena never gets a fifth tentacle.
            // Only the native shrine spawns the loot-bearing guardian. Never
            // manufacture a copy in the parent biome if the guest is still outside.
            if (IsBeholderTentacle(typeSignature) || MobSyncPrimitives.IsRoomSpawn(typeSignature))
                return null;

            System.Threading.Interlocked.Increment(ref _clientSpawnAttempts);

            var runtimeClass = ExtractRuntimeClassKey(typeSignature);
            if (string.IsNullOrWhiteSpace(runtimeClass))
                return null;

            var mobType = ResolveMobRuntimeType(runtimeClass);
            if (mobType == null)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "type_not_found");
                return null;
            }

            Level? level = null;
            try
            {
                level = dc.pr.Game.Class.ME?.hero?._level;
            }
            catch
            {
                level = null;
            }

            // A biome and its optional rooms share a generation. A late parent
            // heartbeat must never create its entire population in a side room.
            if (level == null || level.isSubLevel || currentLevel?.HashlinkPointer != level.HashlinkPointer)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "no_level");
                return null;
            }

            try
            {
                var ctor = ResolveMobReplicaConstructor(mobType);
                if (ctor == null)
                {
                    MobSyncTrace.LogClientSpawn(runtimeClass, false, "no_ctor");
                    return null;
                }

                // Entity constructors take GRID CELL coordinates (see Entity.setPosCase versus
                // Entity.setPosPixel, and dc.level.Mob storing spawns as cx/cy), but MOBREG carries
                // world pixels. Feeding pixels straight in placed every replica 24x too far out,
                // usually outside the level entirely.
                var cx = (int)System.Math.Floor(x / PixelsPerCase);
                var cy = (int)System.Math.Ceiling(y / PixelsPerCase) - 1;
                if (cx < 0 || cy < 0 || cx >= level.map.wid || cy >= level.map.hei)
                    return null;

                // Mark the construction window: the entity registers itself from inside its own
                // constructor, and the registry must not mistake this stand-in for a game spawn.
                Mob? created = null;
                System.Threading.Interlocked.Increment(ref _clientCreatingReplicaDepth);
                try
                {
                    created = ctor.Invoke(BuildMobReplicaConstructorArgs(ctor, level, cx, cy, typeSignature)) as Mob;
                    if (created == null)
                    {
                        MobSyncTrace.LogClientSpawn(runtimeClass, false, "ctor_null");
                        return null;
                    }

                    // Both methods are on the installed proxy's Mob/Entity contract. Let a
                    // failure propagate instead of accepting an uninitialized, frozen enemy.
                    created.init();
                    created.set_level(level);
                    created.setPosPixel(x, y);
                }
                catch
                {
                    // Keep cleanup inside the replica-construction window: registry hooks must
                    // not publish the discarded stand-in as a separate local spawn or death.
                    try { created?.dispose(); } catch { }
                    throw;
                }
                finally
                {
                    System.Threading.Interlocked.Decrement(ref _clientCreatingReplicaDepth);
                }

                _clientSyntheticReplicaCreatedTicks.Remove(created);
                _clientSyntheticReplicaCreatedTicks.Add(
                    created,
                    new System.Runtime.CompilerServices.StrongBox<long>(System.Diagnostics.Stopwatch.GetTimestamp()));

                // The replica must never run its own AI; the host drives it like every other
                // client mob. Position is corrected by the normal authoritative stream.
                session.Ai.TryLockClientMobAiAuthority(created);

                System.Threading.Interlocked.Increment(ref _clientSpawnSucceeded);
                MobSyncTrace.LogClientSpawn(runtimeClass, true, "created");
                return created;
            }
            catch (Exception ex)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, ex.GetType().Name);
                return null;
            }
        }
    }
}
