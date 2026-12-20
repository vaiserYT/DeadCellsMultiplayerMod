namespace DeadCellsMultiplayerMod;

/// <summary>
/// One authoritative identity for packaging, log diagnostics, and the network handshake.
/// Bump <see cref="NetworkProtocolVersion"/> whenever peers would interpret a packet differently.
/// </summary>
internal static class BuildInfo
{
    public const string Version = "0.9.3";
#if DCMM_BETA
    public const string Channel = "beta";
#else
    public const string Channel = "stable";
#endif
    public static readonly string SourceMarker = $"v{Version}-p{NetworkProtocolVersion}";

    // Protocol 24: level traps are shared. INTERFIX kind "trap" carries "fire" (crumbling, flip,
    //   pendulum, pulley), "open"/"closed" (lever platforms), "in"/"out" (triggered spikes) and
    //   host-only "rot:<angle>" for rotating balls/axes. A protocol 23 peer ignores these and its
    //   traps stay where its own hero left them, so the two are kept from pairing.
    // Protocol 23: all interaction addresses include level#branch, matching the fixture
    // adapter. Unscoped/old packets are rejected instead of affecting another room's objects.
    // Protocol 22: a co-op "Continue" resumes the HOST's saved world for everyone.
    //   * CWORLD: before a LoadSave launch the host sends its save file in parts; a joining
    //     player loads that instead of a slot of their own and refuses to resume without it.
    //     A protocol 21 host never sends it, so a joining player on this build would wait in
    //     the lobby; a protocol 21 joining player would load an unrelated local save, which is
    //     the split-world failure this change exists to end.
    //   * Joining players no longer need a save or a matching co-op world id to continue.
    // Protocol 21: shared world state and boss fights that start for everyone.
    //   * BOSSHEROTELE carries level|triggerCx|triggerCy|eventId after the position. The receiver
    //     acts only if its own copy of that trigger exists in its current level and is unused,
    //     and the HOST now honours a named pull from a client (it refused all of them before). A
    //     protocol 20 peer sends unnamed pulls, which the host still refuses, so a client on the
    //     old build could never start a fight for a host on this one.
    //   * INTERDOOR actions gained "open:<dir>", "unlock", "state_open:<dir>" and
    //     "state_closed_locked". A protocol 20 peer ignores the lock ones and stays shut out of a
    //     door its partner unlocked.
    //   * INTERFIX: sub-room door (ZDoor) unlock/open and secret-wall breaks, shared as a union.
    //   * MOBPOS: a client reports positions of enemies it is simulating alone because the host
    //     is in another level or sub-room.
    //   * WPNVISUAL: a weapon whose replica faulted is switched to presentation-only on every peer.
    // Protocol 20: online reliability and party-split recovery.
    //   * ANIM, HEADANIM, HP and MOBDRAW are sent reliably; only player positions and MOBMOVE stay
    //     on the lossy channel, and MOBMOVE lines are kept inside one Steam datagram.
    //   * Mob state payloads may carry an "el:1" elite marker that the client acts on.
    //   * RUNEGAIN: a client reports permanent unlocks earned during the session to the host.
    //   * A client follows through an exit on its own when every other player is already in the
    //     destination level, and holds walk-in level triggers until the host has gone through.
    // None of these change how an existing line is parsed, but a protocol 19 peer would apply only
    // half of each exchange (it never sends RUNEGAIN, never follows a split party, still drops
    // interest updates), so the two builds are kept from pairing.
    // Protocol 19: launch convergence, level-boundary identity, sequenced level seeds and ordered player positions.
    //   * The host re-publishes the full launch prerequisite set (GEN/CGDATA/RUNCOMMIT/SEED/
    //     RUNEXEC) until the client confirms, and GEN is host-cached and replayed to late joiners.
    //     A protocol 17 peer never sends or expects that repetition.
    //   * RUNREADY is now actually emitted, so the session phase reaches Playing and the save guard
    //     disarms. A peer that never sends it would leave the other side's launch unconfirmed.
    //   * EXITREADY carries the reporting peer's level id; a protocol 17 peer omits it and its
    //     readiness would be accepted for the wrong level.
    //   * EXITCOMMIT: the host now AUTHORS level transitions (sequence + door + destination). A
    //     peer that neither sends nor waits for it would transition on its own timing.
    //   * SPAWNANCHOR: host-approved safe spawn for mid-run joiners.
    //   * Boss snapshots may carry Conjunctivius vulnerability/arena-platform fields; a peer
    //     without them computes vulnerability locally and can disagree with the host.
    //   * LSEED now carries a monotonic generation sequence (level|seq|seed), preventing a delayed
    //     seed from a previous visit/restart from being consumed by a new generation of the same
    //     level id. Protocol 18 interpreted the second field as the seed itself.
    //   * Position snapshots carry the sender level id plus a monotonic sequence, so a delayed
    //     unreliable Steam packet from the previous passage cannot overwrite new-world coordinates.
    //   * Protocol 25: boss snapshots carry the host boss's target (bt:), a boss replica levels up
    //     to the host phase, and remote hits that the host's replay refused are applied directly.
    //     A protocol 24 peer would keep its own boss target and phase.
    //   * Protocol 26: remote hits carry their knockback, weapon pushes outside a hit travel as
    //     "kb|" mob events, timed shooters follow the host's phase ("ts:"), carnivorous plants
    //     share their bite, and bridge levers, secret levers and purple elevator buttons ("btn")
    //     act for both players. A protocol 25 peer would ignore all of these.
    //   * Protocol 27: LSEED carries the host's generation seed and run seed, and secret rooms are
    //     keyed by their parent level. The host announces players who left ("LEFT|"), and lasting
    //     world changes are replayed on request (INTERFIX "sync"). A protocol 26 peer would build
    //     some levels from its own seed and reject every enemy update in them.
    //   * Protocol 28: RUNEPROG grants temporary access only. RUNEGAIN now also goes from
    //     host to clients for shared rewards. A protocol 27 client would save the full snapshot.
    //   * Protocol 29: rune pickups are personal. RUNEPROG remains a pre-run snapshot.
    //     ROOMMOB carries pre-registration room state. Older peers
    //     cannot associate a native side-room spawn with a delayed host entry.
    //   * Protocol 30: remote body frames, weapon colors, swings and impacts.
    //   * Protocol 31: cosmetic thrown sprites and elemental ground effects.
    // Protocol 32: owner-scoped active skill sprites and grenade effects.
    // Protocol 33: INTERDOOR key_open/paid_open mirror the consumed key or payment.
    // Protocol 34: LSEED includes the host's cursed biome selection.
    public const int NetworkProtocolVersion = 34;
}
