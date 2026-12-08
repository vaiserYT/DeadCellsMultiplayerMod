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
