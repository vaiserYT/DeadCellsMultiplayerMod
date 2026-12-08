using System.Reflection;

namespace DeadCellsMultiplayerMod.Tools;

/// <summary>
/// Keeps saves that mention this mod loadable by every build of it.
/// </summary>
/// <remarks>
/// When a mod-defined object ends up in a save, the mod loader records it by its full .NET name,
/// assembly version included - for example
/// "DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing, DeadCellsMultiplayerMod, Version=0.8.74.0".
/// On load it asks .NET for exactly that, and .NET only accepts an already-loaded assembly whose
/// version is the same or HIGHER. Development builds counted 0.8.74, 0.8.91...; the public release
/// then restarted at 0.5.1. From that moment every save holding such an object failed to resolve
/// ("Could not load file or assembly ... Version=0.8.74.0"), the loader dropped the data with
/// "save data may be corrupted after saving", and the half-restored object stayed in the level -
/// the start of the crash-on-every-launch loops.
///
/// Two independent measures, either of which is enough on its own:
///   * the project pins AssemblyVersion to a fixed value above everything ever shipped, so the
///     identity no longer moves with release numbering;
///   * this resolver answers any request for this assembly's name with the loaded assembly,
///     whatever version the save asked for, so a save written by a build with a higher number
///     still resolves too.
/// Once the type resolves, GhostKing.onReload destroys the restored husk as it was always meant to.
/// </remarks>
internal static class SaveTypeIdentity
{
    private static int s_installed;
    private static int s_reported;

    internal static void Install()
    {
        if (Interlocked.Exchange(ref s_installed, 1) != 0)
            return;

        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
    }

    private static Assembly? Resolve(object? sender, ResolveEventArgs args)
    {
        try
        {
            var self = typeof(SaveTypeIdentity).Assembly;
            var requested = new AssemblyName(args.Name);
            if (!string.Equals(requested.Name, self.GetName().Name, StringComparison.OrdinalIgnoreCase))
                return null;

            if (Interlocked.Exchange(ref s_reported, 1) == 0)
            {
                Serilog.Log.Information(
                    "[NetMod][SaveIdentity] A save refers to this mod as version {Requested}; answered with the loaded build {Loaded}",
                    requested.Version,
                    self.GetName().Version);
            }

            return self;
        }
        catch
        {
            return null;
        }
    }
}
