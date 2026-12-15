using System.Globalization;
using dc.en;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using ModCore.Utilities;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncConstants;
using static DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobSyncPrimitives;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    internal sealed partial class MobReplication
    {
        private int ComputeResponsiveFacingDir(Mob mob, ClientMobState state)
        {
            if (mob == null)
                return NormalizeDir(state.Dir);

            var netDir = NormalizeDir(state.Dir);
            if (netDir != 0)
                return netDir;

            var currentX = GetWorldX(mob);
            var deltaX = state.X - currentX;
            if (deltaX >= ClientTurnSnapDeltaPx)
                return 1;
            if (deltaX <= -ClientTurnSnapDeltaPx)
                return -1;

            return NormalizeDir(mob.dir);
        }

        private void SetWorldXKeepingY(Mob mob, double worldX)
        {
            if (mob == null)
                return;

            // Update X only and preserve the entity's current Y cell/fraction to avoid
            // disturbing native vertical physics (oldSkill/mid-air states).
            var xCellFloat = worldX / PixelsPerCase;
            var xCase = (int)System.Math.Floor(xCellFloat);
            var xFrac = xCellFloat - xCase;

            if (xFrac < 0.0)
                xFrac = 0.0;
            else if (xFrac > 1.0)
                xFrac = 1.0;

            mob.setPosCase(xCase, mob.cy, xFrac, mob.yr);
        }

        private readonly struct ParsedAnimPayload
        {
            public readonly string Group;
            public readonly bool Reverse;
            public readonly double Speed;

            public ParsedAnimPayload(string group, bool reverse, double speed)
            {
                Group = group ?? string.Empty;
                Reverse = reverse;
                Speed = speed;
            }
        }

        internal AnimManager? GetMobAnimManager(Mob mob)
        {
            var spr = mob.spr;
            if (spr == null)
                return null;

            try
            {
                return spr._animManager ?? spr.get_anim();
            }
            catch
            {
                return spr._animManager;
            }
        }

        private AnimInstance? GetTopAnimInstance(AnimManager? animManager)
        {
            var stack = animManager?.stack;
            if (stack == null || stack.length <= 0)
                return null;

            try
            {
                return stack.getDyn(0) as AnimInstance;
            }
            catch
            {
                return null;
            }
        }

        private string BuildAnimPayload(Mob mob)
        {
            var spr = mob.spr;
            if (spr == null)
                return string.Empty;

            var group = spr.groupName?.ToString() ?? string.Empty;
            var reverse = false;
            var speed = 1.0;

            try
            {
                var animManager = GetMobAnimManager(mob);
                var top = GetTopAnimInstance(animManager);
                if (top != null)
                {
                    var topGroup = top.group?.ToString();
                    if (!string.IsNullOrWhiteSpace(topGroup))
                        group = topGroup;
                    reverse = top.reverse;
                    if (top.speed > 0.0)
                        speed = top.speed;
                }
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(group))
                return string.Empty;

            return animationPayloads.Encode(group, reverse, speed);
        }

        private readonly PortableCore.MobAnimationPayloadCache animationPayloads = new();

        private bool TryParseAnimPayload(string? payload, out ParsedAnimPayload parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(payload))
                return false;

            var parts = payload.Split('~', StringSplitOptions.None);
            if (parts.Length < 3)
                return false;

            var encodedGroup = parts[0];
            string group;
            try
            {
                group = Uri.UnescapeDataString(encodedGroup);
            }
            catch
            {
                group = encodedGroup;
            }

            if (string.IsNullOrWhiteSpace(group))
                return false;

            var hasLegacyFrame = parts.Length >= 4 &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
            var reversePart = hasLegacyFrame ? parts[2] : parts[1];
            var speedPart = hasLegacyFrame ? parts[3] : parts[2];

            var reverse = reversePart == "1";
            if (!double.TryParse(speedPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed))
                speed = 1.0;

            parsed = new ParsedAnimPayload(group, reverse, System.Math.Clamp(speed, 0.01, MaxClientAnimPayloadSpeed));
            return true;
        }

        private bool TryGetParsedAnimPayloadCached(string payload, out ParsedAnimPayload parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(payload))
                return false;

            lock (Sync)
            {
                if (parsedAnimPayloadCache.TryGetValue(payload, out parsed))
                    return true;
            }

            if (!TryParseAnimPayload(payload, out parsed))
                return false;

            lock (Sync)
            {
                if (parsedAnimPayloadCache.Count >= ParsedAnimPayloadCacheLimit)
                    parsedAnimPayloadCache.Clear();

                parsedAnimPayloadCache[payload] = parsed;
            }

            return true;
        }


        private bool ApplyBossAnimPayloadForce(Mob mob, string payload)
        {
            if (mob == null || string.IsNullOrWhiteSpace(payload))
                return false;

            if (!TryGetParsedAnimPayloadCached(payload, out var parsed))
                return false;

            try
            {
                var spr = mob.spr;
                if (spr == null)
                    return false;

                var animManager = GetMobAnimManager(mob);
                var top = GetTopAnimInstance(animManager);

                var currentGroup = top?.group?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(currentGroup))
                    currentGroup = spr.groupName?.ToString() ?? string.Empty;

                // Randomized anim variants (walkIdleA / walkIdleB / ...) are rolled independently
                // per peer. They are the same logical state, so the client's locally chosen
                // variant must not be restarted (or, worse, swapped in place) every frame just
                // because the host rolled another letter.
                var groupsMatch = string.Equals(currentGroup, parsed.Group, StringComparison.Ordinal) ||
                                  IsSameAnimVariantFamily(currentGroup, parsed.Group);

                if (!groupsMatch)
                {
                    // CRASH FIX (bossanim-framesafe): never assign top.group / spr.groupName in place.
                    // Swapping the group string while the anim instance keeps its old frame index
                    // makes the next AnimManager._update fetch an out-of-range frame
                    // ("Unknown frame: behemothWalkIdleB(60)") and hard-crashes the render loop.
                    // Group changes must go through play(), which resets the frame counter, and
                    // only to groups this sprite's lib actually contains.
                    if (animManager == null || !SpriteHasAnimGroup(spr, parsed.Group))
                        return false;

                    if (!TryBeginForcedBossAnimGroup(mob, parsed.Group))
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

                lock (Sync)
                {
                    clientLastAppliedAnimPayloadByMob[mob] = payload;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when the sprite's currently attached lib actually contains <paramref name="group"/>.
        /// Boss transformations swap sprite libs natively; a host anim name from the other side of
        /// such a swap must be ignored instead of handed to slib (which throws).
        /// </summary>
        private bool SpriteHasAnimGroup(HSprite? spr, string group)
        {
            if (spr == null || string.IsNullOrWhiteSpace(group))
                return false;

            try
            {
                var groups = spr.lib?.groups;
                return groups != null && groups.exists(group.AsHaxeString());
            }
            catch
            {
                return false;
            }
        }

        private bool IsSameAnimVariantFamily(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return false;

            return string.Equals(StripAnimVariantSuffix(a), StripAnimVariantSuffix(b), StringComparison.Ordinal);
        }

        private string StripAnimVariantSuffix(string group)
        {
            // Dead Cells names randomized variants with a single trailing capital letter after a
            // lowercase/digit character (behemothWalkIdleA, behemothWalkIdleB, ...).
            if (group.Length >= 2)
            {
                var last = group[^1];
                if (last >= 'A' && last <= 'Z')
                {
                    var prev = group[^2];
                    if ((prev >= 'a' && prev <= 'z') || (prev >= '0' && prev <= '9'))
                        return group[..^1];
                }
            }

            return group;
        }

        /// <summary>
        /// Rate-limits forced boss anim group restarts. If native client code re-picks a different
        /// group right after a forced play(), re-forcing the same target every frame would pin the
        /// boss to frame 0 forever. One forced restart per target group per short window keeps the
        /// visual converging without fighting the local animation state machine at frame rate.
        /// </summary>
        private bool TryBeginForcedBossAnimGroup(Mob mob, string group)
        {
            double frame = 0.0;
            try
            {
                var level = mob._level ?? session.Registry.CurrentLevel;
                if (level != null)
                    frame = level.ftime;
            }
            catch
            {
            }

            lock (Sync)
            {
                if (clientLastForcedBossAnimByMob.TryGetValue(mob, out var last) &&
                    string.Equals(last.Group, group, StringComparison.Ordinal))
                {
                    var delta = frame - last.Frame;
                    if (delta >= 0.0 && delta < ClientBossAnimForceReplayCooldownFrames)
                        return false;
                }

                clientLastForcedBossAnimByMob[mob] = (group, frame);
                return true;
            }
        }

    }
}
