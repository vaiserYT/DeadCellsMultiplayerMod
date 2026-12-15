using dc;
using dc.libs.heaps.slib;
using dc.tool;
using Serilog;
using Effect = Hashlink.Virtuals.virtual_blendMode_fxFlags_movingCount_particleConf_staticCount_tickRate_;
using Conf = Hashlink.Virtuals.virtual_alphaProps_animProps_colorProps_id_lifeProps_physicsProps_posProps_rotProps_scaleProps_sprName_;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

internal sealed class LobbyHeadFx
{
    private static readonly List<LobbyHeadFx> Active = new();
    private readonly HeroHead _head;
    private readonly List<(Effect Effect, Conf Conf)> _layers = new();
    private readonly double[] _due;
    // generateParticleFromConf only uses its arguments and the shared FX atlas.
    // No level process or gameplay callbacks are needed here.
    private readonly Fx _fx = new();
    private double _time;

    private LobbyHeadFx(HeroHead head)
    {
        _head = head;
        var effects = head.forcedCustomHead.particleEffects;
        for (int i = 0; i < effects.length; i++)
        {
            // DCCM can expose CDB rows as dynamic objects, even inside ArrayObj.
            var row = effects.getDyn(i);
            Effect effect = row is Effect typed ? typed : new Effect
            {
                particleConf = ((string)row.particleConf.ToString()).AsHaxeString(),
                tickRate = (double)row.tickRate,
                fxFlags = (int)row.fxFlags,
                staticCount = (int)row.staticCount,
                blendMode = (int)row.blendMode
            };
            if (effect.staticCount <= 0) continue;
            var conf = dc._Data.CustomHead_particleEffects_Impl_.Class.get_particleConf.Invoke(effect);
            if (conf != null) _layers.Add((effect, conf));
        }
        _due = new double[_layers.Count];
    }

    internal static dc.h2d.Object Create(string id, HSprite body, double scale)
    {
        var root = new dc.h2d.Object(null) { scaleX = -scale, scaleY = scale };
        HeroHead? head = null;
        try
        {
            head = LobbyHeadSkin.Create(id, body, root);
            var preview = new LobbyHeadFx(head);
            // Start with a populated flame even on the first lobby frame.
            for (int i = 0; i < 20; i++) preview.Tick(1.0 / 60);
            Active.Add(preview);
            Log.Debug("[ConnectionUI] Lobby head {Id}: {Parts} parts, {Layers} idle FX",
                id, head.headParts.length, preview._layers.Count);
        }
        catch (Exception ex)
        {
            head?.dispose();
            Log.Warning(ex, "[ConnectionUI] Unable to preview head {Id}", id);
            if (id != "BaseFlame") return Create("BaseFlame", body, scale);
        }
        return root;
    }

    private void Tick(double dt)
    {
        if (_layers.Count == 0) return;
        _time += dt;
        for (int i = 0; i < _layers.Count; i++)
        {
            if (_time < _due[i]) continue;
            var (effect, conf) = _layers[i];
            _due[i] = _time + effect.tickRate;
            if ((effect.fxFlags & 8) != 0 && _head.eye?.visible != true) continue;
            var batch = effect.blendMode == 1 ? _head.headAddSb : _head.headNormalSb;
            for (int n = 0; n < effect.staticCount; n++)
            {
                double x = 0, y = 0, dir = 1, alpha = 1;
                var p = _fx.generateParticleFromConf(conf, _head.pool, batch, ref x, ref y, ref dir, ref alpha);
                if ((effect.fxFlags & 4) != 0)
                {
                    double ratio = 1;
                    p.colorize(_head.headBlack, ref ratio);
                }
                if ((effect.fxFlags & 32) != 0 && effect.particleConf?.ToString() == "BaseHeadEyeCore")
                    p.x += 2;
            }
        }
        _head.pool.update(dt * 30, null);
    }

    internal static void TickAll(double dt)
    {
        for (int i = Active.Count - 1; i >= 0; i--)
        {
            var preview = Active[i];
            if (preview._head.parent?.parent != null)
            {
                try { preview.Tick(dt); continue; }
                catch (Exception ex) { Log.Warning(ex, "[ConnectionUI] Lobby head update failed"); }
            }
            Active.RemoveAt(i);
            preview._head.dispose();
        }
    }

    internal static void ClearAll()
    {
        foreach (var preview in Active) preview._head.dispose();
        Active.Clear();
    }

    internal static object Metrics() => Active.Select(p => new
    {
        id = p._head.forcedCustomHead.item.ToString(),
        sprite = p._head.customHeadSpr?.groupName?.ToString(),
        frame = p._head.customHeadSpr?.frame,
        eye = p._head.eye?.groupName?.ToString(),
        parts = p._head.headParts.length,
        active = p._head.pool.nalloc,
        effects = p._layers.Count,
        attached = p._head.parent?.parent != null,
        additive = p._layers.Any(l => l.Effect.blendMode == 1)
    }).ToArray();
}
