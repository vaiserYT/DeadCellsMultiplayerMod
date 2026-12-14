using dc.libs.heaps.slib;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.Ghost;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private NetNode.HeroPose _sentPose;
    private long _poseHeartbeat;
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
            var now = Environment.TickCount64;
            if (!_localFakeDead && sprite.groupName is { } name)
            {
                var pose = new NetNode.HeroPose(FrameCount, level, branch, name.ToString(), sprite.frame, hero.dir,
                    _glowSprite == sprite.HashlinkPointer ? _weaponGlow : "");
                if (now >= _poseHeartbeat || pose != (_sentPose with { Sequence = FrameCount }))
                {
                    net.SendHeroPose(pose);
                    _sentPose = pose;
                    _poseHeartbeat = now + 300;
                }
                if (now >= _equipmentHeartbeat)
                {
                    _equipmentHeartbeat = now + 1500;
                    SendEquippedWeaponsSafely(hero.inventory);
                }
            }

            for (int i = 0; i < clients.Length; i++)
            {
                var ghost = clients[i];
                if (ghost == null || ghost.destroyed || clientLastDownedOffsets[i] ||
                    !net.TryGetHeroPose(clientIds[i], out var pose) ||
                    pose.Level != level || pose.Branch != branch) continue;
                var target = ghost.spr;
                if (target == null || target.destroyed || target.HashlinkPointer == sprite.HashlinkPointer) continue;
                try
                {
                    ghost.dir = pose.Dir;
                    ApplyPose(target, pose);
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

    private static void ApplyPose(HSprite sprite, NetNode.HeroPose pose)
    {
        // Never dispatch network-provided animation names to play() or its gameplay callbacks.
        if (sprite.groupName?.ToString() == pose.Group)
        {
            if (sprite.frame != pose.Frame && sprite.group?.frames is { } frames && pose.Frame < frames.length)
                sprite.setFrame(pose.Frame);
            return;
        }
        var lib = sprite.lib;
        var name = pose.Group.AsHaxeString();
        if (lib?.groups?.get(name) is not LibGroup group || group.frames == null || pose.Frame >= group.frames.length)
            return;
        int frame = pose.Frame;
        // stopAllAnims=true re-enables KingSkin's state machine. It selects jump
        // during HSprite.sync, after Boot.update, even for a grounded remote player.
        sprite._animManager?.stopWithoutStateAnims(name, frame);
        bool stop = false;
        sprite.set(lib, name, ref frame, ref stop);
    }
}
