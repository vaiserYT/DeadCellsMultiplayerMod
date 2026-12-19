using dc.libs.heaps.slib;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.Ghost;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private NetNode.HeroPose _sentPose;
    private long _poseHeartbeat;
    private NetNode.HeadPose _sentHead;
    private long _headHeartbeat;
    private long _equipmentHeartbeat;

    // Boot keeps updating while scripted sequences suspend Hero.update. Sample only after
    // the temporary hero/KingWeapon context has been restored, including direct sprite.set calls.
    private void SyncHeroPoses()
    {
        var net = _net;
        var hero = me;
        if (net == null || !net.IsAlive || hero == null || IsRemoteKingTransitionActive ||
            KingWeaponSupport.IsInKingContext || !TryGetLocalLevelContext(out var level, out var branch)) return;
        try
        {
            var sprite = hero.spr;
            if (sprite == null || sprite.destroyed) return;
            // Hero.update is gated while a cinematic owns the local hero.
            // Keep exchanging positions with existing actors only. No entity
            // creation, attacks or gameplay updates inside the cinematic.
            var world = hero._level?.game;
            bool cinematic = world?.curCine is { destroyed: false } cine &&
                cine is not dc.cine.LevelTransition && !IsModFakeDeathCine(cine) &&
                !IsRemoteKingCreationBlocked && !IsRemoteKingTransitionGuardArmed &&
                !hero.destroyed && world.hero?.HashlinkPointer == hero.HashlinkPointer &&
                world.curLevel?.HashlinkPointer == hero._level?.HashlinkPointer &&
                GetPositionLevelIdCached() == level;
            if (cinematic && !_localFakeDead) SendHeroCoords();
            var now = Environment.TickCount64;
            if (!_localFakeDead && sprite.groupName is { } name)
            {
                var stamp = (long)NetNode.LocalClockMs();
                var pose = new NetNode.HeroPose(stamp, level, branch, name.ToString(), sprite.frame, hero.dir,
                    _glowSprite == sprite.HashlinkPointer ? _weaponGlow : "");
                if (now >= _poseHeartbeat || pose != (_sentPose with { Sequence = stamp }))
                {
                    net.SendHeroPose(pose);
                    _sentPose = pose;
                    _poseHeartbeat = now + 120;
                }
                if (hero.heroHead is { } source)
                {
                    var skin = source.forcedCustomHead?.item?.ToString() ?? dc.Main.Class.ME?.user?.heroHeadSkin?.ToString() ?? "BaseFlame";
                    var head = new NetNode.HeadPose(stamp, level, branch, skin,
                        Velocity(hero.dx + hero.bdx), Velocity(hero.dy + hero.bdy),
                        Part(source.customHeadSpr), Part(source.eye), Part(source.customBackSpr));
                    if (now >= _headHeartbeat || head != (_sentHead with { Sequence = stamp }))
                    {
                        // Returning to BaseFlame skips HeroHead.initCustomHead.
                        // Keep the reliable selection in step with the sampled pose.
                        if (_lastSentHeroHeadSkin != skin && world?.user != null)
                        {
                            net.SendHeroHeadSkin(skin);
                            _lastSentHeroHeadSkin = skin;
                        }
                        net.SendHeadPose(head);
                        _sentHead = head;
                        _headHeartbeat = now + 120;
                    }
                }
                if (now >= _equipmentHeartbeat)
                {
                    _equipmentHeartbeat = now + 1500;
                    SendEquippedWeaponsSafely(hero.inventory);
                }
            }

            int visiblePeers = 0;
            for (int i = 0; i < clients.Length; i++)
            {
                var ghost = clients[i];
                if (ghost == null || ghost.destroyed || clientLastDownedOffsets[i] ||
                    !net.TryGetHeroPose(clientIds[i], out var pose, out var head) ||
                    pose.Level != level || pose.Branch != branch) continue;
                var target = ghost.spr;
                if (target == null || target.destroyed || target.HashlinkPointer == sprite.HashlinkPointer) continue;
                try
                {
                    visiblePeers |= 1 << i;
                    if (cinematic && ghost._level?.HashlinkPointer == hero._level?.HashlinkPointer &&
                        net.TryGetSmoothedRemotePosition(clientIds[i], out var x, out var y))
                    {
                        if (PlaceRemoteKing(i, ghost, x, y - .2))
                            MarkGhostHeadDirty(i, immediate: true);
                        // Some scripts stop Entity.postUpdate, including the sprite follow.
                        if (!ghost.easeSpritePos)
                        {
                            target.x = x;
                            target.y = y - .2;
                            target.posChanged = true;
                        }
                    }
                    ghost.dir = pose.Dir;
                    ApplyFrame(target, pose.Group, pose.Frame);
                    if (clientHeads[i] is { } replica)
                    {
                        bool matches = head.Level == level && head.Branch == branch &&
                            head.Skin == replica.forcedCustomHead?.item?.ToString();
                        replica.HasHeadPose = matches;
                        replica.MotionX = matches ? head.Dx / 64.0 : 0;
                        replica.MotionY = matches ? head.Dy / 64.0 : 0;
                        if (matches)
                        {
                            ApplyFrame(replica.customHeadSpr, head.Main.Group, head.Main.Frame);
                            ApplyFrame(replica.eye, head.Eye.Group, head.Eye.Frame);
                            ApplyFrame(replica.customBackSpr, head.Back.Group, head.Back.Frame);
                        }
                    }
                    if (pose.Glow.Length != 0 && (ghost.LastGlow != pose.Glow || ghost.GlowSprite != target.HashlinkPointer)
                        && NetNode.WeaponGlow.TryRead(pose.Glow, out var glow))
                    {
                        var key = new Hashlink.Virtuals.virtual_animationIntensity_animationScale_animationSpeed_animationTextureMask_inner_key_outer_power_
                        {
                            inner = glow.Inner,
                            outer = glow.Outer,
                            power = glow.Power / 1000.0,
                            key = glow.Key
                        };
                        ghost.setGlowData(0, key, target);
                        ghost.LastGlow = pose.Glow;
                        ghost.GlowSprite = target.HashlinkPointer;
                    }
                }
                catch (Exception ex) { LogVisualSyncFailureOnce("remote pose", ex); }
            }
            SyncKingActions(net, hero, sprite, level, branch, now);
            if (_bond is { Active: true } fusion)
            {
                try { UpdateFusionAppearance(hero, fusion); }
                catch (Exception ex)
                {
                    LogVisualSyncFailureOnce("fusion appearance", ex);
                    EndFusion("Fusion unavailable.");
                }
            }
            if (visiblePeers != 0 && !_localFakeDead && !IsRemoteKingCreationBlocked &&
                !IsRemoteKingTransitionGuardArmed && (cinematic || world?.curCine == null))
            {
                try { SpaceCinematicPlayers(net.id, hero, sprite, cinematic, visiblePeers); }
                catch (Exception ex) { LogVisualSyncFailureOnce("scene spacing", ex); }
            }
            // Hero.update can still have the preceding pose, and can be skipped
            // by cinematics. Resolve every head bone after the final body frame.
            if (dc.pr.Game.Class.ME != null)
            {
                try { UpdateGhostHeads(); }
                catch (Exception ex) { LogVisualSyncFailureOnce("head anchor", ex); }
            }
            FlushPreload(net, level, branch, now);
            TickThrows(net, level, branch, now);
            ReceiveSwings(net, level, branch);
            RenderThrows(Environment.TickCount64);
        }
        catch (Exception ex) { LogVisualSyncFailureOnce("pose", ex); }
    }

    private static int Velocity(double value) => Math.Clamp((int)Math.Round(value * 64), -1024, 1024);

    private static NetNode.HeadPart Part(HSprite? sprite) =>
        sprite?.groupName is { } name ? new(name.ToString(), sprite.frame) : new("", 0);

    private static void ApplyFrame(HSprite? sprite, string groupName, int frame)
    {
        if (sprite == null || sprite.destroyed || string.IsNullOrEmpty(groupName)) return;
        // HSprite.sync runs AFTER Boot.update. An old idle/jump state would
        // advance again after anchoring the head, even on unchanged groups.
        if (sprite._animManager is { needUpdates: true } manager)
        {
            manager.stopWithoutStateAnims(null, null);
            manager.needUpdates = false;
        }
        // Never dispatch network-provided animation names to play() or its gameplay callbacks.
        if (sprite.groupName?.ToString() == groupName)
        {
            if (sprite.frame != frame && sprite.group?.frames is { } frames && frame < frames.length)
                sprite.setFrame(frame);
            return;
        }
        var lib = sprite.lib;
        var name = groupName.AsHaxeString();
        if (lib?.groups?.get(name) is not LibGroup group || group.frames == null || frame >= group.frames.length)
            return;
        bool stop = false;
        sprite.set(lib, name, ref frame, ref stop);
    }
}
