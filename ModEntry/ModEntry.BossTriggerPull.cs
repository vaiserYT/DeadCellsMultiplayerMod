using System.Diagnostics;
using dc.en;
using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod.Interaction;

namespace DeadCellsMultiplayerMod
{
    /// <summary>
    /// Starting a boss fight for everyone, whoever walks in first.
    /// </summary>
    /// <remarks>
    /// A boss fight starts when a hero touches the boss room's hidden trigger: that one event
    /// plays the intro, seals the arena, arms its hazards and wakes the boss. Each game has its own
    /// copy of the trigger, so the player who touches it "pulls" the others to the same spot and
    /// their games fire their own copies.
    ///
    /// The pull used to be a bare position, remembered once per level, and the host refused every
    /// pull from a client. That left three holes: a client who arrived first watched the intro and
    /// then faced a boss that stayed asleep until the host walked in; a pull that reached a player
    /// still in the previous level moved them to those coordinates in the wrong level; and in a
    /// level with several fights only the first one pulled anybody.
    ///
    /// A pull now names the trigger that fired. The receiver looks up its own copy and acts only if
    /// that copy exists in the level it is standing in and has not been used - which is also what
    /// makes it safe for the host to honour: an arena that is already live has a used trigger, so
    /// it can never be restarted from outside.
    /// </remarks>
    public partial class ModEntry
    {
        /// <summary>How long the hero's arrival is given to set the trigger off by itself.</summary>
        private const double BossTriggerPullNativeGraceSeconds = 1.0;

        /// <summary>How long a pull waits out a cinematic or a downed hero before it is dropped.</summary>
        private const double BossTriggerPullGiveUpSeconds = 30.0;

        /// <summary>Sender and receiver build the level from one seed, so this only absorbs rounding.</summary>
        private const int BossTriggerCellTolerance = 1;

        private readonly HashSet<string> _pulledBossTriggerKeys = new(StringComparer.OrdinalIgnoreCase);
        private HiddenTrigger? _pendingPulledBossTrigger;
        private string _pendingPulledBossTriggerLevelId = string.Empty;
        private double _pendingPulledBossTriggerX;
        private double _pendingPulledBossTriggerY;
        private int _pendingPulledBossTriggerDir;
        private long _pendingPulledBossTriggerFireTick;
        private long _pendingPulledBossTriggerExpiryTick;

        private static string BuildBossTriggerKey(string levelId, HiddenTrigger trigger)
        {
            // The event id is part of the identity: two triggers may sit on the same cell.
            var eventId = trigger.genericEventId?.ToString() ?? string.Empty;
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{levelId}#{trigger.cx}:{trigger.cy}#{eventId}");
        }

        private void ResetBossTriggerPulls()
        {
            _pulledBossTriggerKeys.Clear();
            ClearPendingPulledBossTrigger();
        }

        private void ClearPendingPulledBossTrigger()
        {
            _pendingPulledBossTrigger = null;
            _pendingPulledBossTriggerLevelId = string.Empty;
            _pendingPulledBossTriggerFireTick = 0;
            _pendingPulledBossTriggerExpiryTick = 0;
        }

        /// <summary>True when a peer already announced the fight this trigger starts.</summary>
        private bool IsPulledBossTrigger(HiddenTrigger trigger, string levelId)
        {
            if (trigger == null || _pulledBossTriggerKeys.Count == 0 || string.IsNullOrEmpty(levelId))
                return false;

            try
            {
                return _pulledBossTriggerKeys.Contains(BuildBossTriggerKey(levelId, trigger));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Spends the record once the pulled trigger has really fired. It describes one firing: a
        /// trigger the game later re-arms (Boss Rush reuses rooms) is a new fight that may be
        /// announced or pulled again.
        /// </summary>
        private void ConsumePulledBossTrigger(HiddenTrigger trigger, string levelId)
        {
            try
            {
                _pulledBossTriggerKeys.Remove(BuildBossTriggerKey(levelId, trigger));
            }
            catch
            {
            }

            if (ReferenceEquals(_pendingPulledBossTrigger, trigger))
                ClearPendingPulledBossTrigger();
        }

        private static HiddenTrigger? FindBossFightTrigger(Level level, int cx, int cy, string eventId)
        {
            var entries = DeadCellsMultiplayerMod.Tools.LevelEntityScan.OfType<HiddenTrigger>(level);
            if (entries.Count == 0)
                return null;

            HiddenTrigger? best = null;
            var bestDistance = int.MaxValue;
            for (var i = 0; i < entries.Count; i++)
            {
                var candidate = entries[i];
                if (candidate.destroyed)
                    continue;
                var candidateEventId = candidate.genericEventId?.ToString();
                if (!IsBossFightTriggerEventId(candidateEventId))
                    continue;
                if (eventId.Length > 0 && !string.Equals(candidateEventId, eventId, StringComparison.Ordinal))
                    continue;

                var dx = Math.Abs(candidate.cx - cx);
                var dy = Math.Abs(candidate.cy - cy);
                if (dx > BossTriggerCellTolerance || dy > BossTriggerCellTolerance)
                    continue;

                var distance = dx + dy;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = candidate;
                }
            }

            return best;
        }

        /// <summary>
        /// Decides whether a named pull applies to this game, and if so which local trigger it is.
        /// </summary>
        private bool TryAcceptBossTriggerPull(
            in BossHeroTeleportEvent pull,
            Hero hero,
            string currentLevelId,
            out HiddenTrigger? trigger)
        {
            trigger = null;

            // Sent from another level: its coordinates mean nothing here.
            if (string.IsNullOrWhiteSpace(currentLevelId) ||
                !string.Equals(pull.LevelId, currentLevelId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var level = hero._level;
            if (level == null)
                return false;

            // No such trigger where this hero is (a sub-room, or a room that is not this one):
            // never move a hero to a position that cannot be checked.
            var local = FindBossFightTrigger(level, pull.TriggerCx, pull.TriggerCy, pull.TriggerEventId ?? string.Empty);
            if (local == null)
                return false;

            // This game already ran that trigger - its fight is live or over. Being moved now would
            // drag a player out of the middle of it.
            if (local.used)
                return false;

            _pulledBossTriggerKeys.Add(BuildBossTriggerKey(currentLevelId, local));
            trigger = local;
            return true;
        }

        private static void MoveHeroToBossPull(Hero hero, double x, double y, int dir)
        {
            hero.cancelVelocities();
            hero.setPosPixel(x, y - BossHeroTeleportYOffsetPx);
            hero.dir = dir;
        }

        private void ArmPulledBossTrigger(HiddenTrigger trigger, string levelId, double x, double y, int dir)
        {
            var now = Stopwatch.GetTimestamp();
            _pendingPulledBossTrigger = trigger;
            _pendingPulledBossTriggerLevelId = levelId;
            _pendingPulledBossTriggerX = x;
            _pendingPulledBossTriggerY = y;
            _pendingPulledBossTriggerDir = dir;
            _pendingPulledBossTriggerFireTick = now + (long)(Stopwatch.Frequency * BossTriggerPullNativeGraceSeconds);
            _pendingPulledBossTriggerExpiryTick = now + (long)(Stopwatch.Frequency * BossTriggerPullGiveUpSeconds);
        }

        /// <summary>
        /// Makes sure a pulled-in game really starts its copy of the fight.
        /// </summary>
        /// <remarks>
        /// Arriving on the trigger normally sets it off within a frame. When it does not - the hero
        /// landed a few pixels outside it, or could not be moved yet because a cinematic was
        /// running - the fight would start on one machine only. After a short grace the trigger is
        /// fired directly. Only ever an unused trigger: a used one is never replayed from here.
        /// </remarks>
        private void TickPulledBossTrigger()
        {
            var trigger = _pendingPulledBossTrigger;
            if (trigger == null)
                return;

            try
            {
                var hero = me;
                var now = Stopwatch.GetTimestamp();
                if (_net == null || !_net.IsAlive ||
                    hero == null || hero.destroyed || trigger.destroyed ||
                    !ReferenceEquals(trigger._level, hero._level) ||
                    now >= _pendingPulledBossTriggerExpiryTick)
                {
                    ClearPendingPulledBossTrigger();
                    return;
                }

                // Fired by itself; the trigger hook has already accounted for it.
                if (trigger.used)
                {
                    ClearPendingPulledBossTrigger();
                    return;
                }

                if (now < _pendingPulledBossTriggerFireTick)
                    return;

                var game = dc.pr.Game.Class.ME;
                if (GameHasAnyCinematic(game))
                    return;

                var levelId = _pendingPulledBossTriggerLevelId;
                var x = _pendingPulledBossTriggerX;
                var y = _pendingPulledBossTriggerY;
                var dir = _pendingPulledBossTriggerDir;
                ClearPendingPulledBossTrigger();

                // The local boss still needs its native intro and phase setup.
                // A dead player keeps the corpse anchor and the free head.
                if (!IsLocalPlayerDowned()) MoveHeroToBossPull(hero, x, y, dir);
                RunWithSuppressedBossCineSend(() => trigger.trigger(hero));
                if (DidBossTriggerStart(game, trigger))
                {
                    ConsumePulledBossTrigger(trigger, levelId);
                    MarkBossCineCompleted(levelId);
                }

                Logger.Information(
                    "[NetMod][BossPull] Fired the local boss trigger directly after a pull (event={Event} level={Level})",
                    trigger.genericEventId?.ToString() ?? string.Empty,
                    levelId);
            }
            catch (Exception ex)
            {
                ClearPendingPulledBossTrigger();
                DeadCellsMultiplayerMod.Tools.HookGuard.Report("ModEntry.TickPulledBossTrigger", ex);
            }
        }
    }
}
