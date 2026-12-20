using dc;
using dc.level;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod
{
    /// <summary>
    /// Keeps host and client on the same seed when the game has to re-roll a level.
    /// </summary>
    /// <remarks>
    /// <c>LevelGen.generate</c> tries <c>GENMAP_TRY</c> layouts. When none is valid it logs
    /// "LevelGen seed error", picks a NEW seed with <c>Std.random(999999)</c>, writes it into
    /// <c>Game.data.gameSeed</c> and calls itself again (at most twice). Both players hit the same
    /// failure, but each rolls its own random seed: from then on every MapBuilder (room placement,
    /// merchants, altars, mobs) and every later level is built from a different seed, and mob sync
    /// rejects everything because the level identity no longer matches (seen live: PrisonStart
    /// 197 vs 196 entities after a re-roll, Greenhouse 80 vs 88 mobs two levels later).
    /// In co-op the re-roll is therefore derived from the seed that failed, so both sides land on
    /// the same replacement seed without any network round trip.
    /// </remarks>
    public partial class ModEntry
    {
        [ThreadStatic]
        private static Stack<int>? t_levelGenSeeds;

        private dc.hl.types.ArrayObj Hook_LevelGen_generate(
            Hook_LevelGen.orig_generate orig,
            LevelGen self,
            User user,
            int seed,
            Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_ ldat,
            Ref<bool> resetCount)
        {
            var seeds = t_levelGenSeeds ??= new Stack<int>();

            // generate() only calls itself for the re-roll, so a nested call is exactly that.
            if (seeds.Count > 0 && _netRole != NetRole.None)
            {
                var failedSeed = seeds.Peek();
                var replacement = DeriveRetrySeed(failedSeed);
                try
                {
                    var data = dc.pr.Game.Class.ME?.data;
                    if (data != null)
                        data.gameSeed = replacement;
                }
                catch (Exception ex)
                {
                    Logger.Warning("[NetMod][LevelGen] could not store the re-rolled game seed: {Message}", ex.Message);
                }

                Logger.Information(
                    "[NetMod][LevelGen] level {LevelId} failed on seed {Failed}; re-rolling to shared seed {Seed} (game picked {Random})",
                    SafeLevelId(ldat),
                    failedSeed,
                    replacement,
                    seed);
                seed = replacement;
            }

            else if (_netRole == NetRole.Client)
            {
                seed = UseHostGenerationSeed(LevelSyncKey(SafeLevelId(ldat)), seed);
            }

            seeds.Push(seed);
            try
            {
                return orig(self, user, seed, ldat, resetCount);
            }
            finally
            {
                seeds.Pop();
            }
        }

        /// <summary>Host: the seed of the generation that is running right now.</summary>
        private static GameDataSync.LevelGenerationSeeds? CurrentGenerationSeeds()
        {
            if (t_levelGenSeeds is not { Count: > 0 } seeds)
                return null;
            var game = dc.pr.Game.Class.ME;
            if (game?.data == null)
                return null;
            return new(seeds.Peek(), game.data.gameSeed, CursedBiomes.Capture(game));
        }

        private string _secretLevelParentId = string.Empty;

        /// <summary>
        /// Secret rooms ("Challenge") have the same id in every level. With the bare id the newest
        /// one replaced all others, and a late joiner who used it up in the first level had none
        /// left for the host's level.
        /// </summary>
        private string LevelSyncKey(string levelId)
            => _secretLevelParentId.Length == 0 ? levelId : levelId + "@" + _secretLevelParentId;

        /// <summary>
        /// How long to wait for the host. Secret rooms are generated right after their level, so a
        /// longer wait means the host has none here, and that must not end the session.
        /// </summary>
        private int HostLevelWaitMs => _secretLevelParentId.Length == 0 ? 60000 : 12000;

        private LevelMap Hook_Game_genSecretLevel(
            dc.pr.Hook_Game.orig_genSecretLevel orig, dc.pr.Game self, dc.pr.Level level, dc.tool.InventItem item)
        {
            var previous = _secretLevelParentId;
            try { _secretLevelParentId = level?.map?.id?.ToString() ?? string.Empty; }
            catch { _secretLevelParentId = string.Empty; }

            try
            {
                return orig(self, level!, item);
            }
            finally
            {
                _secretLevelParentId = previous;
            }
        }

        /// <summary>
        /// Client: build the level from the seed the host used, not from this game's own.
        /// </summary>
        /// <remarks>
        /// The game uses gameSeed plus a private counter (GameData.uniq) that goes up with every
        /// level and secret room it generates. One player generating a room the other did not, or
        /// joining late, made the counters differ for the rest of the run: the layout still matched,
        /// but the level identity did not, so every enemy packet was rejected and all enemies and
        /// bosses stood still on the client.
        /// </remarks>
        private int UseHostGenerationSeed(string levelId, int ownSeed)
        {
            if (!GameDataSync.TryWaitRemoteGenerationSeeds(levelId, HostLevelWaitMs, out var host))
            {
                _levelWithoutSeed = levelId;
                return ownSeed;
            }

            _levelWithoutSeed = string.Empty;
            try
            {
                var game = dc.pr.Game.Class.ME;
                game.data.gameSeed = host.Game;
                host.Curses.Apply(game);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "[NetMod][LevelGen] Could not apply the host's biome state for {Level}", levelId);
                LobbySession.AbortClientWorldSync($"invalid biome state: {levelId}");
            }
            if (host.Level == ownSeed)
                return ownSeed;

            Logger.Information(
                "[NetMod][LevelGen] level {LevelId}: using the host's generation seed {Host} (own was {Own})",
                levelId,
                host.Level,
                ownSeed);
            return host.Level;
        }

        /// <summary>Same range as the game's <c>Std.random(999999)</c>, never the failed seed.</summary>
        internal static int DeriveRetrySeed(int failedSeed)
        {
            unchecked
            {
                var h = (uint)failedSeed * 2654435761u ^ 0x9E3779B9u;
                h ^= h >> 15;
                h *= 2246822519u;
                h ^= h >> 13;
                var next = (int)(h % 999999u);
                return next == failedSeed ? (next + 1) % 999999 : next;
            }
        }

        private static string SafeLevelId(
            Hashlink.Virtuals.virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_? ldat)
        {
            try { return ldat?.id?.ToString() ?? "?"; } catch { return "?"; }
        }
    }
}
