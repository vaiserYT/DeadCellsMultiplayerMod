using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Modules;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Tools.ModLang
{
    public class MultiplayerModLang :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnGameEndInit
    {
        private ModEntry? Entry;
        public MultiplayerModLang(ModEntry entry)
        {
            Entry = entry;
            EventSystem.AddReceiver(this);
            GetText.Instance.RegisterMod("DeadCellsMultiplayerModLang");
        }

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
        {
            entry.Logger.Information("\x1b[32m[[ModEntry.MultiplayerModLang] Initializing MultiplayerModLang...]\x1b[0m ");
        }

        void IOnGameEndInit.OnGameEndInit()
        {
            var res = Entry!.Info.ModRoot!.GetFilePath("res.pak");
            // An exception here ends the game at boot ("Fatal Error ... Can't open res.pak"). The
            // file can be briefly locked (antivirus scan, the launcher still writing it), so retry
            // for up to ~2 s, then start without the mod's extra art rather than not at all.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    FsPak.Instance.FileSystem.loadPak(res.AsHaxeString());
                    return;
                }
                catch (Exception ex) when (attempt < 8)
                {
                    Entry.Logger.Warning("[MultiplayerModLang] res.pak not readable yet (attempt {Attempt}): {Message}", attempt, ex.Message);
                    System.Threading.Thread.Sleep(250);
                }
                catch (Exception ex)
                {
                    Entry.Logger.Error(ex, "[MultiplayerModLang] res.pak could not be loaded; continuing without the mod's UI art");
                    return;
                }
            }
        }
    }
}