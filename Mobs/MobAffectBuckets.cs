using dc.hl.types;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

/// <summary>Short-lived view of getAllAffects(). Read only within the current game-thread callback.</summary>
internal readonly ref struct MobAffectBuckets
{
    private readonly ArrayObj source;
    private readonly HashlinkArray? buckets;

    internal MobAffectBuckets(ArrayObj source)
    {
        this.source = source;
        var array = source.array;
        buckets = array != null && array.Count >= source.length ? array : null;
    }

    internal int LengthAt(int index)
    {
        if (buckets != null)
        {
            // HashlinkArray returns native objects. getDyn normally unwraps them for us.
            // Unknown representations must still go through the native accessor.
            object? raw = buckets[index];
            if (raw == null) return 0;
            if (raw is ArrayObj direct) return direct.length;
            if (raw is HashlinkObj native && native.AsHaxe() is ArrayObj wrapped)
                return wrapped.length;
        }

        return (source.getDyn(index) as ArrayObj)?.length ?? 0;
    }
}
