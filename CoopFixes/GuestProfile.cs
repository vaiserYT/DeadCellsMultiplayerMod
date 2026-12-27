using System.Text.Json;
using dc.achievements;
using dc.hl.types;
using DeadCellsMultiplayerMod;
using ModCore.Utilities;
using GuestProfile = CoopFixes.CoopRules.GuestProfile;

namespace CoopFixes;

public sealed partial class Entry
{
    private static readonly System.Reflection.FieldInfo ContinueProfile = Field(Lobby, "_continueProfile");
    private static readonly System.Reflection.FieldInfo OriginalSkin = Field(ModType("GameDataSync"), "_origHeroSkin");
    private static readonly System.Reflection.FieldInfo OriginalHead = Field(ModType("GameDataSync"), "_origHeroHeadSkin");
    private static readonly Action<dc.User, string> RememberLook =
        Bind<Action<dc.User, string>>(ModType("MultiplayerModUI.Connection._ConnectionUI"), "RememberLocalHeroSkinFromUser");
    [ThreadStatic] private static bool mergingResearch;
    private static string ProfilePath(string folder, int slot) => Path.Combine(folder, $"slot-{slot}.guest.json");

    private static void InstallGuestProfile()
    {
        dc.en.Hook_Hero.applySkin += (orig, hero, id) =>
        {
            orig(hero, id);
            if (ReferenceEquals(hero, ModEntry.me)) CaptureLiveProfile();
        };
        dc.tool.Hook_HeroHead.initCustomHead += (orig, head) =>
        {
            orig(head);
            if (ReferenceEquals(head, ModEntry.me?.heroHead)) CaptureLiveProfile();
        };
        dc.Hook__Achievements.setAchievement += (orig, id, show) =>
        {
            orig(id, show);
            // Capture only what the game actually recorded locally. Do not call
            // the platform API or promote a rejected achievement request.
            CaptureLiveProfile();
        };
    }

    private static void PrepareGuestContinue(dc.User __0)
    {
        // At this point __0 is the host's world, and DCMM is about to replace
        // its research with the local player's profile. Do the same for awards.
        try
        {
            if (ModEntry._net is not { IsHost: false, IsAlive: true } || __0 == null) return;
            var local = ContinueProfile.GetValue(null) as dc.User;
            __0.localAchievements = local?.localAchievements?.copy() ?? (ArrayObj)ArrayUtils.CreateDyn().array;
            if (local?.heroSkin != null) __0.heroSkin = local.heroSkin;
            if (local?.heroHeadSkin != null) __0.heroHeadSkin = local.heroHeadSkin;
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Preparing guest cosmetics and achievements"); }
    }

    private static void CaptureLiveProfile()
    {
        try
        {
            if (ModEntry._net is not { IsHost: false, IsAlive: true } ||
                dc.pr.Game.Class.ME?.user is not { } user) return;
            SaveGuestProfile(user);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Capturing guest profile"); }
    }

    private static IEnumerable<string> Earned(dc.User user)
    {
        var list = user.localAchievements;
        if (list == null) yield break;
        for (int i = 0; i < list.length; i++)
            if (list.getDyn(i) is EAchievement entry) yield return entry.Index.ToString();
    }

    private static void SaveGuestProfile(dc.User user)
    {
        try
        {
            if (ModEntry._net is not { IsHost: false, IsAlive: true } || !ClientPlaying() || LoadingWorld() ||
                Restarting() || CharacterBlocked.GetValue(null) is not false ||
                (long)CharacterSession.GetValue(null)! != Generation() ||
                user.HashlinkPointer != dc.pr.Game.Class.ME?.user?.HashlinkPointer) return;
            int slot = (int)CharacterSlot.GetValue(null)!;
            if (slot < 0 || slot != Slot(null)) return;
            string folder = CharacterFolder();
            string path = ProfilePath(folder, slot);
            byte[]? previous = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var old = previous == null ? new GuestProfile(slot, null, null, []) : GuestProfile.Read(previous, slot);
            var profile = old.Merge(user.heroSkin?.ToString(), user.heroHeadSkin?.ToString(), Earned(user));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(profile);
            if (previous != null && previous.AsSpan().SequenceEqual(bytes)) return;
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(path + ".tmp", bytes);
            File.Move(path + ".tmp", path, true);
            RememberGuestLook(user);
            Log.Information("[CoopFixes] Saved guest slot {Slot}, skin {Skin}, head {Head}, local achievements {Count}",
                slot, profile.Skin, profile.Head, profile.Achievements.Length);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Saving guest profile"); }
    }

    private static void RememberGuestLook(dc.User user)
    {
        // Keep the lobby and the disconnect restore in sync with the tailor.
        OriginalSkin.SetValue(null, user.heroSkin?.ToString());
        OriginalHead.SetValue(null, user.heroHeadSkin?.ToString());
        RememberLook(user, "CoopFixes");
    }

    private static void RestoreGuestProfile(dc.User user, int slot)
    {
        try
        {
            if (mergingResearch || ModEntry._net is not { IsHost: false, IsAlive: true } || slot < 0) return;
            string path = ProfilePath(CharacterFolder(), slot);
            if (!File.Exists(path)) return;
            var profile = GuestProfile.Read(File.ReadAllBytes(path), slot);
            var skin = user.heroSkin;
            var head = user.heroHeadSkin;
            if (profile.Skin != null)
            {
                user.heroSkin = profile.Skin.AsHaxeString();
                try { if (user.getHeroSkinInfos() == null) user.heroSkin = skin; }
                catch { user.heroSkin = skin; }
            }
            if (profile.Head != null)
            {
                user.heroHeadSkin = profile.Head.AsHaxeString();
                try { if (user.getHeroHeadSkinInfos() == null) user.heroHeadSkin = head; }
                catch { user.heroHeadSkin = head; }
            }
            RememberGuestLook(user);
            user.localAchievements ??= (ArrayObj)ArrayUtils.CreateDyn().array;
            var seen = Earned(user).ToHashSet(StringComparer.Ordinal);
            foreach (string name in profile.Achievements)
            {
                if (!seen.Add(name) || !Enum.IsDefined(typeof(EAchievement.Indexes), name)) continue;
                if (dc._Type.s_createEnum(EAchievement.Class, name.AsHaxeString(), null) is EAchievement value)
                    user.localAchievements.push(value);
            }
            Log.Information("[CoopFixes] Restored guest slot {Slot}, skin {Skin}, head {Head}, local achievements {Count}",
                slot, user.heroSkin?.ToString(), user.heroHeadSkin?.ToString(), user.localAchievements.length);
        }
        catch (Exception ex) { Log.Warning(ex, "[CoopFixes] Restoring guest profile"); }
    }
}
