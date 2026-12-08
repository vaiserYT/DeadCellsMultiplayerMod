namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// The <c>valueCache</c> argument DCCM 35.16 added to <c>HaxeProxyHelper.GetFieldById</c> /
/// <c>SetFieldById</c>.
/// </summary>
/// <remarks>
/// Generated proxies pass a per-instance slot there. The mod reads fields of many different
/// objects through one static <c>ObjFieldInfoCache</c>, so a shared value slot could hand back
/// another object's value. <see cref="Fresh"/> gives an empty slot on every call: nothing cached,
/// the field is always read.
/// </remarks>
internal static class HaxeFieldValueCache
{
    [ThreadStatic]
    private static object? s_slot;

    internal static ref object? Fresh()
    {
        s_slot = null;
        return ref s_slot;
    }
}
