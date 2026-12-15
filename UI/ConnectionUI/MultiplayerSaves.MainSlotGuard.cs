using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod
{
    /// <summary>
    /// Keeps multiplayer progress out of the player's main save slots.
    /// </summary>
    /// <remarks>
    /// Multiplayer saves live beside the normal ones, in MSave, under the same slot numbers. Which
    /// of the two a save goes to was decided only by "is a session active right now". But the
    /// session can end while its run - and the player data loaded for it - is still in memory: the
    /// host stops hosting and plays on, the connection drops, a client is sent back to the menu.
    /// The next save then resolved to the normal store and wrote the multiplayer slot's data over
    /// the main save with the same number. Slot 1 is both the usual main slot and the usual
    /// multiplayer slot, so that is the save most at risk.
    ///
    /// The rule here does not depend on session state at all. Player data that was read from a
    /// multiplayer slot is remembered as such for as long as the object exists, and it is only ever
    /// written back to a multiplayer slot.
    /// </remarks>
    internal static partial class LobbySession
    {
        private static readonly ConditionalWeakTable<dc.User, object> s_multiplayerStoreUsers = new();
        private static readonly object s_multiplayerStoreUserTag = new();
        private static int _multiplayerStoreWriteScopeDepth;

        internal static void MarkUserFromMultiplayerStore(dc.User? user)
        {
            if (user == null)
                return;

            try
            {
                s_multiplayerStoreUsers.AddOrUpdate(user, s_multiplayerStoreUserTag);
            }
            catch
            {
            }
        }

        internal static bool IsUserFromMultiplayerStore(dc.User? user)
        {
            return user != null && s_multiplayerStoreUsers.TryGetValue(user, out _);
        }

        /// <summary>
        /// True while a save is being written that must land in the multiplayer store whatever the
        /// session state says. Checked first by ShouldUseMultiplayerSaveStore.
        /// </summary>
        internal static bool IsMultiplayerStoreWriteForced => _multiplayerStoreWriteScopeDepth > 0;

        internal readonly struct MultiplayerStoreWriteScope : IDisposable
        {
            private readonly bool _active;

            internal MultiplayerStoreWriteScope(bool active)
            {
                _active = active;
                if (active)
                    _multiplayerStoreWriteScopeDepth++;
            }

            public void Dispose()
            {
                if (_active && _multiplayerStoreWriteScopeDepth > 0)
                    _multiplayerStoreWriteScopeDepth--;
            }
        }

        /// <summary>
        /// Call around a save. Returns a scope that routes the write to the multiplayer store when
        /// this player data belongs there but the current session state would send it to a main slot.
        /// </summary>
        internal static MultiplayerStoreWriteScope GuardMainSlotAgainstMultiplayerUser(dc.User? user, Serilog.ILogger? log)
        {
            var multiplayerStoreNow = ShouldUseMultiplayerSaveStore();
            if (multiplayerStoreNow)
            {
                // Whatever this object was before, it now lives in a multiplayer slot.
                MarkUserFromMultiplayerStore(user);
                return new MultiplayerStoreWriteScope(false);
            }

            if (!IsUserFromMultiplayerStore(user))
                return new MultiplayerStoreWriteScope(false);

            log?.Warning(
                "[NetMod][SaveGuard] A save of multiplayer player data was about to go to main slot {Slot}; kept it in the multiplayer slot instead (role={Role})",
                ResolveSaveSlotNumber(null) + 1,
                _role);
            return new MultiplayerStoreWriteScope(true);
        }
    }
}
