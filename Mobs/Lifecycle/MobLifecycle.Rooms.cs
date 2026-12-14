using System.Runtime.CompilerServices;
using LootType = dc.LootType;
using dc.en;
using Serilog;
using DeadCellsMultiplayerMod.Tools;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

internal sealed partial class MobLifecycle
{
    private sealed class RoomReplica(RoomMobKey key)
    {
        internal readonly RoomMobKey Key = key;
        internal RoomMobFrame? Sent;
        internal long NextSend;
        internal bool Adopted;
        internal bool MirroringDeath;
    }

    private readonly ConditionalWeakTable<Mob, RoomReplica> _roomReplicas = new();
    private readonly Dictionary<RoomMobKey, int> _roomSpawns = new();

    private RoomReplica? RoomInstance(Mob mob)
    {
        if (_roomReplicas.TryGetValue(mob, out var existing)) return existing;
        if (mob._level is not { isSubLevel: true } owner || owner.HashlinkPointer == 0 ||
            ModEntry.me?._level?.HashlinkPointer != owner.HashlinkPointer ||
            !ModEntry.TryGetLocalLevelContext(out _, out var branch) || branch <= 0 ||
            !session.Registry.TryGetCurrentLevelIdentityToken(out var generation) ||
            BossSyncHelpers.IsBossMob(mob)) return null;

        var kind = GetMobTypeIdSafe(mob);
        if (kind.Length == 0) kind = GetMobRuntimeClassKeySafe(mob);
        var spawn = new RoomMobKey(generation, branch, kind, mob.cx, mob.cy, 0);
        var ordinal = _roomSpawns.GetValueOrDefault(spawn);
        _roomSpawns[spawn] = ordinal + 1;
        var replica = new RoomReplica(spawn with { Ordinal = ordinal });
        _roomReplicas.Add(mob, replica);
        if (LobbySession.NetRef is { IsHost: true } host)
            host.RoomMobs.Claim(replica.Key);
        if (TestHarness.Enabled)
            Log.Information("[MobSync] room spawn {Key}", replica.Key);
        return replica;
    }

    // Called before admitting a new actor to MOBREG. A guest that got here
    // first has already been running this actor while the host was elsewhere.
    internal void EnterRoomMob(NetNode net, Mob mob)
    {
        var replica = RoomInstance(mob);
        if (replica == null || replica.Adopted ||
            !net.RoomMobs.TryRead(replica.Key, out var state) || state.Life <= 0) return;
        if (mob.life <= 0 || mob.destroyed || mob.maxLife <= 0 || !mob.canBeHit()) return;
        replica.Adopted = true;
        if (!net.IsHost && session.Registry.TryGetMobSyncId(mob, out _)) return;
        if (TestHarness.Enabled)
            Log.Information("[MobSync] adopting {Frame} hp={HP} origin={X},{Y}", state.Encode(), mob.life, mob.cx, mob.cy);
        // Native spawns roll slightly different HP. Preserve the original roll
        // when plausible, without healing through a hit on the new copy.
        bool untouched = mob.life == mob.maxLife;
        if (Math.Abs((long)mob.maxLife - state.MaxLife) <= Math.Max(5, mob.maxLife / 4))
            mob.maxLife = state.MaxLife;
        mob.life = Math.Min(untouched ? mob.maxLife : Math.Min(mob.life, mob.maxLife), state.Life);
        var x = state.X / MobSyncConstants.PixelsPerCase;
        var y = state.Y / MobSyncConstants.PixelsPerCase;
        if (Math.Abs(x - mob.cx) < 80 && Math.Abs(y - mob.cy) < 80)
        {
            var cx = (int)x;
            // A grounded actor stands at yr=1 in the cell ABOVE the floor.
            // Rounding 32:1 to 33:0 embeds it in the solid tile.
            var cy = Math.Max(0, (int)Math.Ceiling(y) - 1);
            mob.setPosCase(cx, cy, x - cx, y - cy);
        }
        if (state.Dir != 0) mob.dir = state.Dir;
    }

    internal bool UpdateRoomMob(NetNode net, Mob mob)
    {
        if (mob.destroyed || mob.life <= 0 || !_roomReplicas.TryGetValue(mob, out var replica))
            return false;
        if (net.RoomMobs.TryRead(replica.Key, out var remote) && remote.Life == 0)
        {
            // Let the shrine finish spawning and attaching its callbacks. Never
            // delete the entity directly: native onDie releases the arena doors.
            if (!mob.canBeHit() || HasVanillaDeathRun(mob)) return false;
            if (TestHarness.Enabled) Log.Information("[MobSync] mirroring room death {Key}", replica.Key);
            replica.MirroringDeath = true;
            try
            {
                // Replay the native loot for this player. Keep the
                // native death callback but do not offer that pickup twice.
                var meta = AdvancedCoop.CoopAdvancedHardening.LiveUser()?.itemMeta;
                var loot = mob.loots;
                for (int i = (loot?.length ?? 0) - 1; i >= 0; i--)
                    if (loot!.getDyn(i) is LootType.InvItem item &&
                        item.Param0.kind is dc.tool.InventItemKind.Meta key &&
                        meta?.hasPermanentItem(key.Param0) == true)
                        loot.remove(item);
                if (net.IsHost)
                {
                    mob.life = 0;
                    mob.onDie();
                }
                else RunWithSuppressedMobDieSend(() => { mob.life = 0; mob.onDie(); });
            }
            finally { replica.MirroringDeath = false; }
            return true;
        }

        var now = Environment.TickCount64;
        if (now < replica.NextSend) return false;
        replica.NextSend = now + 250;
        PublishRoomMob(net, mob, replica, false);
        return false;
    }

    private void PublishRoomMob(NetNode net, Mob mob, RoomReplica replica, bool dead)
    {
        if (replica.MirroringDeath || !net.HasRemote) return;
        if (!net.IsHost && (!session.Ai.HostAbsent || session.Registry.TryGetMobSyncId(mob, out _))) return;
        if (net.IsHost && !dead && ModEntry.TryGetLocalLevelContext(out var here, out _) &&
            net.AllPeersInRoom(here, replica.Key.Branch))
            return;
        var state = new RoomMobFrame(replica.Key, dead ? 0 : mob.life, mob.maxLife,
            GetWorldX(mob), GetWorldY(mob), mob.dir);
        if (replica.Sent == state || replica.Sent?.Life == 0) return;
        replica.Sent = state;
        if (TestHarness.Enabled && dead) Log.Information("[MobSync] sending {Frame}", state.Encode());
        net.SendRoomMob(state);
    }

    private void PublishRoomDeath(NetNode net, Mob mob)
    {
        if (mob._level?.isSubLevel == true && RoomInstance(mob) is { } replica)
            PublishRoomMob(net, mob, replica, true);
    }
}
