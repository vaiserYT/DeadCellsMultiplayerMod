using dc.pr.infection;
using dc.tool;
using DeadCellsMultiplayerMod.PortableCore;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobAi
    {
        internal void Hook_MoreMobs_spawnMobAtPos(
            Hook_MoreMobs.orig_spawnMobAtPos orig, MoreMobs self, CPoint position)
        {
            var net = LobbySession.NetRef;
            // The host registers its dynamic spawn through MOBREG. Running this producer on both
            // peers creates unrelated extra enemies which have no matching host NetId. Do not
            // suppress generic Mob constructors: level bootstrap and native attacks also use them.
            if (!MultiplayerSettingsStorage.EnableMobsSync || MobSpawnAuthority.MaySpawnMalaiseLocally(
                    net?.IsAlive == true, net?.IsHost == true, _clientHostAbsent))
                orig(self, position);
        }
    }
}
