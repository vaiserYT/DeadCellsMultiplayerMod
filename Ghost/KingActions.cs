using dc;
using Math = System.Math;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.tool;
using dc.ui.icon;
using ModCore.Utilities;
using ActionKind = NetNode.ActionKind;
using Sample = NetNode.KingAction;

namespace DeadCellsMultiplayerMod.Ghost.GhostBase;

// All objects here belong to the remote King. There is no extra Entity, input
// controller, inventory or collision participant on the observing machine.
internal sealed class KingActions
{
    private dc.h2d.Object? _icon;
    private dc.ui.BossCell? _cell;
    private HSprite? _actor;
    private double _rotation, _alpha, _scaleX, _scaleY;
    private HSprite? _eye;
    private HSprite[]? _parts;
    private HSpriteBatch? _batch;
    private readonly List<HomunculusLigament> _threads = new(4);
    private Sample _sample;
    private double _x, _y;
    internal bool InScene => _sample.Kind is ActionKind.Cinematic or ActionKind.Pickup or ActionKind.BossCell;
    internal double SceneOffset { get; private set; }
    private HSprite? _shiftedBody;
    private double _originalX;

    internal void SpaceBody(HSprite body, double x)
    {
        _shiftedBody = body;
        _originalX = body.x;
        SceneOffset = x - _originalX;
        body.x = x;
        body.posChanged = true;
        if (_icon != null)
        {
            _icon.x = x + _x / 4;
            _icon.posChanged = true;
        }
    }

    internal void RestoreSpacing()
    {
        var body = _shiftedBody;
        if (body == null) return;
        _shiftedBody = null;
        var offset = SceneOffset;
        SceneOffset = 0;
        if (!body.destroyed && Math.Abs(body.x - (_originalX + offset)) < .001)
        {
            body.x = _originalX;
            body.posChanged = true;
        }
        if (_icon?.parent != null)
        {
            _icon.x = _originalX + _x / 4;
            _icon.posChanged = true;
        }
    }

    internal bool HideHead => _sample.Kind switch
    {
        ActionKind.Homunculus => _eye != null && (_sample.D & 4) != 0,
        ActionKind.Cinematic => (_sample.D & 256) != 0,
        _ => false
    };

    internal void Update(GhostKing ghost, NetNode.ActionFrame frame)
    {
        var action = frame.To;
        var prior = frame.From;
        var body = ghost.spr;
        if (action.Kind == ActionKind.Clear || body?.parent == null || body.destroyed)
        {
            if (_sample.Kind != ActionKind.Clear) Clear();
            return;
        }
        if (action.Kind != _sample.Kind || action.Level != _sample.Level || action.Branch != _sample.Branch ||
            (action.Kind == ActionKind.Pickup && action.Data != _sample.Data))
            Clear();

        _sample = action;
        _x = frame.X;
        _y = frame.Y;

        if (action.Kind == ActionKind.Cinematic)
        {
            if (_actor == null || _actor.HashlinkPointer != body.HashlinkPointer)
            {
                RestoreActor();
                _actor = body;
                (_rotation, _alpha, _scaleX, _scaleY) = (body.rotation, body.alpha, body.scaleX, body.scaleY);
            }
            body.x = _x;
            body.y = _y;
            body.alpha = frame.Mix(prior.D & 255, action.D & 255) / 255;
            body.rotation = frame.Mix(prior.C, action.C) / 1000;
            body.scaleX = Math.Sign(prior.A) == Math.Sign(action.A)
                ? frame.Mix(prior.A, action.A)/100 : action.A/100.0;
            body.scaleY = frame.Mix(prior.B, action.B)/100;
            body.posChanged = true;
            return;
        }

        if (action.Kind is ActionKind.Pickup or ActionKind.BossCell)
        {
            if (_icon == null)
            {
                if (action.Kind == ActionKind.BossCell)
                {
                    // Only the UI ornament. The loot entity and unlock stay local.
                    _cell = new dc.ui.BossCell(ghost._level.game);
                    _icon = _cell.root;
                }
                else
                {
                    var kind = action.Data.AsHaxeString();
                    if (Data.Class.item.byId.get(kind) == null) return;
                    var icon = Icon.Class.createItemIcon.Invoke(kind, null);
                    double cx = .5, cy = .5;
                    icon.setCenterRatio(ref cx, ref cy);
                    _icon = icon;
                }
                ghost._level.scroller.addChildAt(_icon, Const.Class.DP_FOREGROUND);
            }
            _icon.x = body.x + _x/4;
            _icon.y = body.y + _y/4;
            _icon.scaleX = frame.Mix(prior.A, action.A)/100.0;
            _icon.scaleY = frame.Mix(prior.B, action.B)/100.0;
            _icon.rotation = frame.Mix(prior.C, action.C)/1000.0;
            _icon.alpha = frame.Mix(prior.D, action.D)/255.0;
            _icon.posChanged = true;
            Trace(_icon.x, _icon.y);
            return;
        }

        if (_eye == null) CreateHomunculus(ghost, action.C);
        if (_eye == null || _parts == null) return;
        Span<byte> bytes = stackalloc byte[Sample.Parts * Sample.BytesPerPart];
        Span<byte> prev = stackalloc byte[Sample.Parts * Sample.BytesPerPart];
        if (!Convert.TryFromBase64String(action.Data, bytes, out _) ||
            !Convert.TryFromBase64String(prior.Data, prev, out _)) return;
        for (int i = 0; i < _parts.Length; i++)
        {
            var part = _parts[i];
            int j = i * Sample.BytesPerPart;
            part.x = _x + (frame.Mix(prev[j], bytes[j])-128)*.5;
            part.y = _y + (frame.Mix(prev[j+1], bytes[j+1])-128)*.5;
            part.scaleX = (frame.Mix(prev[j+2], bytes[j+2])-128)/48.0;
            part.scaleY = (frame.Mix(prev[j+3], bytes[j+3])-128)/48.0;
            part.posChanged = true;
        }
        _eye.x = _x + frame.Mix(prior.A, action.A);
        _eye.y = _y + frame.Mix(prior.B, action.B);
        _eye.visible = (action.D & 1) != 0;
        _eye.posChanged = true;
        Trace(_x, _y);

        bool tethered = (action.D & 2) != 0;
        if (_batch != null) _batch.visible = tethered;
        if (!tethered) return;
        double hx = ghost.get_headX(), hy = ghost.get_headY();
        double dx = hx-_x, dy = hy-_y;
        double tension = Math.Min(1, Math.Sqrt(dx*dx+dy*dy)/(18*24));
        foreach (var strand in _threads) strand.render(_x, _y, hx, hy, tension);
    }

    private void CreateHomunculus(GhostKing ghost, int color)
    {
        var atlas = Assets.Class.gameElements;
        var group = "bodyPart".AsHaxeString();
        if (atlas.groups.get(group) is not LibGroup { frames.length: > 0 } frames ||
            atlas.pages.getDyn(0) is not Tile page) return;
        var scroller = ghost._level.scroller;
        _parts = new HSprite[Sample.Parts];
        for (int i = 0; i < _parts.Length; i++)
        {
            int frame = (i%9)%frames.frames.length;
            var part = _parts[i] = new HSprite(atlas, group, ref frame, null);
            Configure(part, .9, i < 9 || i%3 == 0 ? 0x4f2e02 : color);
            scroller.addChildAt(part, Const.Class.DP_ROOM_FRONT_HERO);
        }
        int first = 0;
        _eye = new HSprite(Assets.Class.fx, "fxSmallStar".AsHaxeString(), ref first, null);
        Configure(_eye, .5, 0xffbf00);
        _eye.rotation = Math.PI/2;
        _eye.blendMode = new BlendMode.Add();
        scroller.addChildAt(_eye, Const.Class.DP_ROOM_FRONT_HERO);
        _batch = new HSpriteBatch(page, null) { hasRotationScale = true };
        scroller.addChildAt(_batch, Const.Class.DP_FOREGROUND);
        for (int i = 0; i < 4; i++)
        {
            var strand = new HomunculusLigament(_batch, 8+i, .85+i*.04, null)
            {
                offX = (i%2 == 0 ? -1 : 1) * (3+i),
                offY = (i < 2 ? 1 : -1) * (2+i),
                curveDist = 76+i*10,
                visible = true
            };
            _threads.Add(strand);
        }
    }

    private static void Configure(HSprite sprite, double pivotY, int rgb)
    {
        sprite.pivot.centerFactorX = .5;
        sprite.pivot.centerFactorY = pivotY;
        sprite.pivot.usingFactor = true;
        sprite.pivot.isUndefined = false;
        sprite.color.x = ((rgb>>16)&255)/255.0;
        sprite.color.y = ((rgb>>8)&255)/255.0;
        sprite.color.z = (rgb&255)/255.0;
    }

    private Queue<double[]>? _trace;
    private void Trace(double x, double y)
    {
        if (!Tools.TestHarness.Enabled) return;
        _trace ??= new();
        if (_trace.Count >= 480) _trace.Dequeue();
        _trace.Enqueue([Environment.TickCount64, (int)_sample.Kind, x, y, _sample.Sequence]);
    }

    internal double[][] TakeTrace()
    {
        var frames = _trace?.ToArray() ?? [];
        _trace?.Clear();
        return frames;
    }

    internal object Probe() => new
    {
        kind = _sample.Kind.ToString(), item = _icon == null ? null : _sample.Data,
        icon = _icon?.parent != null && _icon.visible, x = _icon?.x ?? _x, y = _icon?.y ?? _y,
        eye = _eye?.parent != null && _eye.visible, parts = _parts?.Count(p => p?.parent != null) ?? 0,
        threads = _threads.Count, seq = _sample.Sequence
    };

    private void RestoreActor()
    {
        var actor = _actor;
        _actor = null;
        if (actor == null || actor.destroyed) return;
        actor.alpha = _alpha;
        actor.rotation = _rotation;
        actor.scaleX = Math.CopySign(Math.Abs(_scaleX), actor.scaleX);
        actor.scaleY = _scaleY;
        actor.posChanged = true;
    }

    internal void Clear()
    {
        try { RestoreSpacing(); } catch { }
        try { RestoreActor(); } catch { }
        _sample = default;
        foreach (var thread in _threads)
            try { thread.dispose(); } catch { }
        _threads.Clear();
        try { _batch?.remove(); } catch { }
        _batch = null;
        if (_parts != null)
            foreach (var part in _parts)
                try { part?.remove(); } catch { }
        _parts = null;
        try { _eye?.remove(); } catch { }
        _eye = null;
        try { _icon?.remove(); } catch { }
        _icon = null;
        try { _cell?.destroy(); } catch { }
        _cell = null;
    }
}
