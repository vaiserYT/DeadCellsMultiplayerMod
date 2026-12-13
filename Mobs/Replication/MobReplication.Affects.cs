using System.Globalization;
using dc.en;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        private void ApplyAuthoritativeAffectState(int mobSyncId, Mob mob, string? wirePayload)
        {
            if (mob == null || mob.destroyed)
                return;

            if (!TryDecodeStatePayloadFromWire(wirePayload, out var safePayload))
                return;

            // Affects run vanilla calls (setAffectS etc.) on the mob; never do that on a mob
            // culled locally on a client (same .cx hazard class as culled deaths/attacks).
            // Checked BEFORE the dedupe cache so the payload re-applies once the mob wakes.
            if (!IsHost(LobbySession.NetRef) && IsMobCulledLocally(mob))
                return;

            lock (Sync)
            {
                var sameMob = clientLastAppliedHostAffectMobBySyncId.TryGetValue(mobSyncId, out var lastMob) &&
                              ReferenceEquals(lastMob, mob);
                if (sameMob &&
                    clientLastAppliedHostAffectPayloadBySyncId.TryGetValue(mobSyncId, out var lastApplied) &&
                    string.Equals(lastApplied, safePayload, StringComparison.Ordinal))
                {
                    return;
                }

                clientLastAppliedHostAffectPayloadBySyncId[mobSyncId] = safePayload;
                clientLastAppliedHostAffectMobBySyncId[mobSyncId] = mob;
            }

            RunWithSuppressedClientAffectDirty(() =>
            {
                if (BossSyncHelpers.IsBossMob(mob))
                {
                    BossStateSync.ApplyBossStateFromPayload(mob, safePayload);
                    session.Ai.MarkClientBossPresentationLease(mob);
                    return;
                }

                ApplyHostEliteMarker(mob, safePayload);
                ApplyExplicitAffectPayload(mob, safePayload);
                BossStateSync.ApplyBossStateFromPayload(mob, safePayload);
            });
        }

        private void RunWithSuppressedClientAffectDirty(Action action)
        {
            if (action == null)
                return;

            suppressClientAffectDirtyDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressClientAffectDirtyDepth--;
            }
        }

        private void ApplyExplicitAffectPayload(Mob mob, string payload)
        {
            if (mob == null || mob.destroyed)
                return;

            var desired = ParseAffectStatePayload(payload);
            PruneMissingSyncedAffects(mob, desired);

            foreach (var affectId in desired)
                ApplySyncedAffectPresence(mob, affectId);
        }

        private void PruneMissingSyncedAffects(Mob mob, HashSet<int> desired)
        {
            if (mob == null || mob.destroyed)
                return;

            List<int>? staleAffectIds = null;
            try
            {
                var affects = mob.getAllAffects();
                if (affects == null || affects.length <= 0)
                    return;

                var count = affects.length;
                var buckets = new MobAffectBuckets(affects);
                for (int i = 0; i < count; i++)
                {
                    if (desired.Contains(i))
                        continue;
                    if (buckets.LengthAt(i) <= 0)
                        continue;

                    staleAffectIds ??= new List<int>();
                    staleAffectIds.Add(i);
                }
            }
            catch
            {
                return;
            }

            if (staleAffectIds == null)
                return;

            for (int i = 0; i < staleAffectIds.Count; i++)
            {
                try
                {
                    mob.removeAllAffects(staleAffectIds[i]);
                }
                catch
                {
                }
            }
        }

        private void ApplySyncedAffectPresence(Mob mob, int affectId)
        {
            if (mob == null || mob.destroyed || affectId < 0)
                return;

            var hadAffect = false;

            try
            {
                hadAffect = mob.hasAffect(affectId);
            }
            catch
            {
            }

            if (!hadAffect)
            {
                try
                {
                    mob.setAffectS(affectId, AuthoritativeAffectPresenceSeconds, HaxeProxy.Runtime.Ref<double>.Null, null);
                }
                catch
                {
                }
            }
        }

        private HashSet<int> ParseAffectStatePayload(string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return new HashSet<int>();

            // Do not retain unusually large/corrupt payloads. Normal affect signatures are short
            // and repeat frequently, making this cache much cheaper than Split + HashSet per packet.
            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (_affectPayloadParseCache.TryGetValue(payload, out var cached))
                        return cached;
                }
            }

            var affects = new HashSet<int>();
            var decoded = payload;
            try { decoded = Uri.UnescapeDataString(decoded); } catch { }
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                var parts = decoded.Split('.', StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    var token = parts[i]?.Trim();
                    if (string.IsNullOrWhiteSpace(token))
                        continue;

                    var idPart = token;
                    var separator = token.IndexOf(':');
                    if (separator > 0)
                        idPart = token[..separator];

                    if (int.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id >= 0)
                        affects.Add(id);
                }
            }

            if (payload.Length <= 512)
            {
                lock (Sync)
                {
                    if (!_affectPayloadParseCache.ContainsKey(payload))
                    {
                        _affectPayloadParseCache[payload] = affects;
                        _affectPayloadParseCacheOrder.Enqueue(payload);
                        while (_affectPayloadParseCacheOrder.Count > AffectPayloadParseCacheLimit)
                        {
                            var oldest = _affectPayloadParseCacheOrder.Dequeue();
                            _affectPayloadParseCache.Remove(oldest);
                        }
                    }
                }
            }

            return affects;
        }
    }
}
