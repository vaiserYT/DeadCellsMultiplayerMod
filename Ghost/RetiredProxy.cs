using System.Reflection;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

// DCCM keeps custom proxies stateful until HashLink can collect the backing
// object. A generated getter's managed cache can root the entire outgoing
// Level, which in turn keeps the backing object alive. Drop only these
// disposable caches here. Native teardown belongs to the entity's dispose method.
internal static class RetiredProxy<T> where T : HaxeProxyBase
{
    private static readonly FieldInfo[] Caches = FindCaches().ToArray();

    private static IEnumerable<FieldInfo> FindCaches()
    {
        for (var type = typeof(T).BaseType; type != null && type != typeof(HaxeProxyBase); type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.DeclaredOnly |
                                                 BindingFlags.Public | BindingFlags.NonPublic))
                if (field.Name.StartsWith("cachedFieldValue_", StringComparison.Ordinal) &&
                    !field.FieldType.IsValueType && !field.IsInitOnly)
                    yield return field;
    }

    internal static void Clear(T proxy)
    {
        foreach (var field in Caches) field.SetValue(proxy, null);
    }
}
