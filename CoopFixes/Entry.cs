using System.Reflection;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using HarmonyLib;
using ModCore.Mods;
using Serilog;

namespace CoopFixes;

public sealed partial class Entry(ModInfo info) : ModBase(info)
{
    private static ILogger Log = null!;
    // Field initializers in other parts of Entry bind to these types.
    // Lookup must be independent of the order in which the files compile.
    private static Type ModType(string name) =>
        typeof(ModEntry).Assembly.GetType("DeadCellsMultiplayerMod." + name, throwOnError: true)!;
    private static Type Lobby => ModType("LobbySession");

    private static MethodInfo Method(Type owner, string name) =>
        AccessTools.DeclaredMethod(owner, name) ?? throw new MissingMethodException(owner.FullName, name);

    private static FieldInfo Field(Type owner, string name) =>
        AccessTools.DeclaredField(owner, name) ?? throw new MissingFieldException(owner.FullName, name);

    private static T Bind<T>(Type owner, string name) where T : Delegate =>
        Method(owner, name).CreateDelegate<T>();

    private const string PatchId = "dcmm.coopfixes.094";
    private static readonly Harmony Patches = new(PatchId);

    private static void Patch(Type owner, string name, string handler, bool after = false)
    {
        var hook = new HarmonyMethod(Method(typeof(Entry), handler));
        Patches.Patch(Method(owner, name), prefix: after ? null : hook, postfix: after ? hook : null);
    }

    public override void Initialize()
    {
        Log = Logger;
        var build = ModType("BuildInfo");
        if (Field(build, "NetworkProtocolVersion").GetRawConstantValue() is not 35 ||
            Field(build, "Version").GetRawConstantValue() is not "0.9.4")
        {
            Log.Warning("[CoopFixes] Requires DeadCellsMultiplayerMod 0.9.4 protocol 35. No hooks installed.");
            return;
        }

        InstallManagedHooks();
        InstallLifts();
        InstallFinale();
        InstallPursuit();
        InstallProgress();
        InstallGuestProfile();
        Log.Information("[CoopFixes] 0.3.1 ready for DCMM 0.9.4 / protocol 35");
    }

    internal static void InstallManagedHooks()
    {
        var sync = typeof(InteractionSync);
        Patch(sync, "TryApplyElevatorRemoteState", nameof(AllowPlatformCorrection));
        Patch(sync, "TryApplyElevatorRemoteActivation", nameof(AllowPlatformStep));
        Patch(sync, "ApplyRemoteFixtureEvents", nameof(ReceiveFixtures));
        Patch(ModType("GameDataSync"), "ApplyLevelGraph", nameof(RestorePassages), after: true);
        Patch(ModType("Mobs.Bosses.BossFinaleSync"), "TryStart", nameof(BeforeReplicaFinale));
        var ai = ModType("Mobs.MobsSynchronization.MobAi");
        Patch(ai, "TryApplyHostMobHitCombatRefresh", nameof(RememberHit), after: true);
        Patch(ai, "TryBalanceHostBossAggro", nameof(ChooseBossTarget));
        Patch(ai, "Hook_Mob_setAttackTarget", nameof(KeepBossTarget));
        Patch(ai, "TrySendHostMobAttack", nameof(SendBossTarget));
        Patch(ModType("GameDataSync"), "user_hook_new_game", nameof(BeforeGuestRestart));
        Patch(Lobby, "RestoreContinueProfile", nameof(PrepareGuestContinue));
        Patch(Lobby, "DeleteProfile", nameof(ClearPurchases), after: true);
        Patch(Lobby, "SaveProfile", nameof(BeforeProfileWrite));
        Patch(Lobby, "ApplySlotProgress", nameof(AfterProfileRead), after: true);
    }
}
