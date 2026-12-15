using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// The relationship web within one match (2026-11-19):
/// directed edges between players — friendship (likes playing with), anger
/// (wants to beat / avoids), respect (rates as a player) — that rise and
/// fade with events and change play. Nodes are players: every bot, and every
/// person who plays with them (a human is an entity with no persona, and an
/// edge may point at one), so edges are keyed by ENTITY id and never by
/// seat.
/// <para>Like the moods and the memory (World.Moods.cs, World.Memory.cs) the
/// state is per-agent, event-driven and small: at most
/// <see cref="MaxEdges"/> edges per bot, each updated in O(edges) on the
/// event that moved it and decayed once per decision cycle (never a
/// per-tick scan). Everything is [guess] under the same note as the moods
/// — sizes tuned so the wild-sim population check (kills/hit%/still% move
/// no more than about 10%) holds. Persona is never written: the
/// temperament enters as SIZES only, on the event side (how big a grudge or
/// a bond gets) and on the decay side (how fast a composed bot forgives).
/// Edges survive <c>ResetForSpawn</c> — they are the match's memory of who
/// played with whom — and nothing here is cleared by a respawn.</para>
/// <para>Recording: block kind 11 (<c>{tick, slot, about, kind, value}</c>,
/// the format note in World.Recording.cs) written only when a component
/// moves by at least <see cref="RecordStep"/> since the value last written,
/// and rate-limited to <see cref="RecordSlots"/> writes per
/// <see cref="RecordWindow"/> seconds per bot — a handful of changes a
/// minute, never a snapshot. Readers skip unknown block kinds, so tools
/// built before this stay readable. The web's own draws (only the
/// non-party friend's avenge roll needs one) run on a dedicated
/// <see cref="Agent.SimRng"/> stream so the match runs the same way.
/// no older stream's sequence moves.</para>
/// <para>What an edge changes in play:
/// 1. the NEMESIS — the strongest anger edge: the plain grudge roll of the
/// old revenge flow is replaced by it (a death jumps the anger edge to the
/// killer, repeat killers stack, <c>Grudge</c> scales the gain; a bold bot
/// whose edge is strong hunts the killer's last-known position on
/// respawning, through the familiar RevengePending flow; a timid one avoids
/// the area instead — a penalty on roam and camp points near the
/// last-known, the memory-file pattern);
/// 2. avenge friends first — the party avenging (<c>CallTheParty</c>) also
/// carries a strong non-party friend, with weight and hunt want scaling
/// with the friendship;
/// 3. more careful around the respected — a small cut of the closing push
/// in a fight with a respected enemy (World.Skills.cs <c>Engage</c>), so
/// the bot holds its preferred range a touch further out.</para>
/// </summary>
public sealed partial class World
{
    /// <summary>One directed edge of one bot's web. About an entity id (a bot's seat or a person with none).</summary>
    internal struct RelationEdge
    {
        public uint Entity;
        public float Friend, Anger, Respect;
        /// <summary>When an event last touched the edge: the eviction age.</summary>
        public double Touched;
        /// <summary>Through when the decay has been applied (paused while the two are together).</summary>
        public double Faded;
        /// <summary>The last place the pair's events put the other side, for the nemesis hunt and avoidance.</summary>
        public Vector2 LastKnown;
        public double LastKnownAt;
        public float LastKnownZ;
        /// <summary>How many times this enemy has killed this bot (anger stacks on repeats).</summary>
        public int KilledMe;
        /// <summary>The values last written to the recording, per component, so only real moves write.</summary>
        public float RecordedFriend, RecordedAnger, RecordedRespect;
        public float Kind(RelationKind kind) => kind switch
        {
            RelationKind.Friend => Friend,
            RelationKind.Anger => Anger,
            _ => Respect,
        };
    }

    internal enum RelationKind : byte
    {
        Friend,
        Anger,
        Respect,
    }

    private struct EntityPerf
    {
        public int Kills, Deaths, Streak;
    }

    private sealed class HumanMatchCounter
    {
        public string AccountId = "";
        public string Name = "";
        public byte Team;
        public int Kills, Deaths, Assists, Revives, Objectives;
    }

    private readonly Dictionary<uint, EntityPerf> _entityPerf = [];
    private readonly Dictionary<string, HumanMatchCounter> _humanStats = new(StringComparer.Ordinal);
    private readonly Dictionary<byte, float> _teamScores = [];
    private readonly List<MatchPlayerDelta> _departedDeltas = [];
    private readonly List<PersistedRelation> _departedRelations = [];

    // ---- Sizes. All [guess], under the moods' "small but real" note. ----
    /// <summary>Edges kept per bot, top by strength [guess: the plan's ~6; "2–3 friends, 2–3 enemies" is the shape the eviction lands near].</summary>
    internal const int MaxEdges = 6;
    /// <summary>The assist ring kept on a bot victim, entries [guess].</summary>
    internal const int RecentDamageSlots = 4;
    /// <summary>A component must move this far since its last written value to be written [guess].</summary>
    internal const float RecordStep = 0.05f;
    /// <summary>At most this many writes per this window per bot — a handful of changes a minute [guess].</summary>
    internal const int RecordSlots = 4;
    /// <summary>Friendly fire stings: friendship lost per teammate hit [guess].</summary>
    private const float FriendlyFireFriend = 0.15f;
    /// <summary>Anger at a first kill, and what each repeat kill adds on top (stacking, capped by the 0–1 clamp) [guess].</summary>
    private const float AngerBase = 0.3f, AngerGrudge = 0.4f, AngerRepeat = 0.25f;
    /// <summary>Respect for being beaten: by a bot, by its persona Skill (−2 to +2); by a person or high-performing player [guess].</summary>
    private const float RespectBot = 0.1f, RespectBotSkill = 0.08f, RespectHuman = 0.1f;
    /// <summary>Fighting side by side, an assist, a taken objective together: friendship gains [guess].</summary>
    private const float SideBySideFriend = 0.08f, AssistFriend = 0.12f, ObjectiveWinFriend = 0.12f;
    /// <summary>Avenging a death bonds the avenger to the fallen [guess].</summary>
    private const float AvengeBond = 0.15f;
    /// <summary>Killing someone back settles the anger [guess].</summary>
    private const float KillBackForgive = 0.35f;
    /// <summary>A party is seeded high at the match's start [guess].</summary>
    private const float PartySeedFriend = 0.7f;
    /// <summary>How recent a teammate's damage to the victim counts as an assist, seconds [guess].</summary>
    private const float AssistWindow = 5f;
    /// <summary>How near a fighting teammate must stand to a kill to have fought it side by side, metres [guess].</summary>
    private const float SideBySideReach = 25f;
    /// <summary>Phase 4 relationship triggers: savior bonus, vehicle repair/crew bonds, human gesture bond, vehicle steal friction [guess].</summary>
    private const double SaviorWindow = 2.5, RepairBondCooldown = 15.0, CrewBondMinSeatS = 10.0, CrewBondCooldown = 20.0;
    private const float SaviorFriend = 0.25f, SaviorLowHpFriend = 0.30f, SaviorRespect = 0.15f;
    private const float RepairBondFriend = 0.20f, CrewBondFriend = 0.15f, GestureBondFriend = 0.15f;
    private const float VehicleStealFriend = 0.15f, VehicleStealAnger = 0.12f;
    private const float NemesisLongRangeM = 55f;
    private const float StrongRespect = 0.35f;

    // ---- Decay: an edge fades with time apart; strong ones fade slower. ----
    /// <summary>The decay never runs while the pair is this near — time APART fades an edge, metres [guess].</summary>
    private const float TogetherReach = 40f;
    /// <summary>The time scale of each kind's fade, seconds: value loses (1.35 − value)/scale a second — a full edge (rate 0.35/scale) lasts about three times longer than a near-empty one [guess].</summary>
    private const float FadeFriend = 300f, FadeAnger = 300f, FadeRespect = 900f;
    /// <summary>A fresh edge gets this much grace before its fade starts, seconds [guess].</summary>
    private const float FadeGrace = 15f;

    // ---- The play effects' thresholds. ----
    /// <summary>The anger at which an edge is "strong": the nemesis threshold for the respawn hunt and the avoidance [guess].</summary>
    private const float StrongAnger = 0.5f;
    /// <summary>A strong non-party friend's avenge weight: chance = friendship × this, from this much friendship up [guess].</summary>
    private const float AvengeFriendFloor = 0.35f, AvengeFriendWeight = 0.6f;
    /// <summary>How hard a timid bot avoids the nemesis's last-known: points within the reach weigh ×(1 − this × anger × freshness) [guess].</summary>
    private const float NemesisAvoid = 0.75f, NemesisReach = 20f;
    /// <summary>How long the nemesis's last-known stays worth avoiding, seconds [guess].</summary>
    private const float NemesisFresh = 90f;
    /// <summary>The respected enemy's caution: the closing push shrinks by this share of the respect [guess].</summary>
    private const float RespectCaution = 0.25f;

    // ---- Recording block kind 11. ----
    private const float RecordWindow = 60f;

    /// <summary>Which of the agent's edges is about the entity, or −1.</summary>
    private static int EdgeIndex(Agent a, uint entity)
    {
        for (int i = 0; i < a.EdgeCount; i++)
        {
            if (a.Edges[i].Entity == entity)
                return i;
        }
        return -1;
    }

    /// <summary>The value of one component of the edge about the entity, 0 when there is none.</summary>
    internal static float EdgeOf(Agent a, uint entity, RelationKind kind)
    {
        int i = EdgeIndex(a, entity);
        return i < 0 ? 0f : a.Edges[i].Kind(kind);
    }

    /// <summary>The strongest anger edge, for the nemesis, or −1.</summary>
    private static int NemesisIndex(Agent a)
    {
        int best = -1;
        for (int i = 0; i < a.EdgeCount; i++)
        {
            if (a.Edges[i].Anger > 0 && (best < 0 || a.Edges[i].Anger > a.Edges[best].Anger))
                best = i;
        }
        return best;
    }

    /// <summary>
    /// Moves one bot's edge about the entity by the given deltas, in the
    /// direction the events ran. Composure scales every gain [guess: how
    /// attached it gets — an uncomposed bot bonds hard and grudge hard, a
    /// composed one is milder both ways]; the decay, not the gains, is
    /// where forgiving lives. Components stay clamped 0–1; an all-negative
    /// move about an entity with no edge makes nothing. Records what moved.
    /// </summary>
    private void Relate(Agent a, uint entity, float dFriend, float dAnger, float dRespect,
        Vector2 lastKnown, float lastKnownZ)
    {
        if (entity == 0 || (dFriend == 0 && dAnger == 0 && dRespect == 0))
            return; // entity 0 means nobody
        float attachment = Math.Clamp(1.15f - 0.3f * a.P.Composure, 0.4f, 1.9f);
        dFriend *= attachment;
        dAnger *= attachment;
        dRespect *= attachment;
        int i = EdgeIndex(a, entity);
        if (i < 0)
        {
            if (dFriend <= 0 && dAnger <= 0 && dRespect <= 0)
                return; // nothing to weaken yet
            if (a.EdgeCount >= MaxEdges)
                EvictEdge(a);
            i = EdgeIndex(a, entity);
            if (i < 0)
            {
                i = a.EdgeCount++;
                a.Edges[i] = default;
                a.Edges[i].Entity = entity;
                a.Edges[i].Touched = a.Edges[i].Faded = _now;
            }
        }
        ref RelationEdge edge = ref a.Edges[i];
        edge.Friend = Math.Clamp(edge.Friend + dFriend, 0f, 1f);
        edge.Anger = Math.Clamp(edge.Anger + dAnger, 0f, 1f);
        edge.Respect = Math.Clamp(edge.Respect + dRespect, 0f, 1f);
        edge.Touched = _now;
        if (lastKnown != default)
        {
            edge.LastKnown = lastKnown;
            edge.LastKnownAt = _now;
            edge.LastKnownZ = lastKnownZ;
        }
        RecordEdge(ref a.Edges[i], a);
    }

    /// <summary>The list is full: drop the weakest edge (top by strength keeps the list; the oldest weak one goes).</summary>
    private static void EvictEdge(Agent a)
    {
        int worst = 0;
        for (int i = 1; i < a.EdgeCount; i++)
        {
            ref RelationEdge e = ref a.Edges[i];
            ref RelationEdge w = ref a.Edges[worst];
            float strength = MathF.Max(e.Friend, MathF.Max(e.Anger, e.Respect));
            float worstStrength = MathF.Max(w.Friend, MathF.Max(w.Anger, w.Respect));
            if (strength < worstStrength || (strength == worstStrength && e.Touched < w.Touched))
                worst = i;
        }
        int last = --a.EdgeCount;
        if (worst != last)
            a.Edges[worst] = a.Edges[last];
    }

    /// <summary>
    /// Decay, from the decision cadence (Decide, like MoodExpire — never a
    /// per-tick scan): each edge fades with time apart since it was last
    /// touched, strong edges slower ((1.35 − value)/scale a second), and not
    /// at all while the pair is together (<see cref="TogetherReach"/>) —
    /// playing together is what keeps a friendship. A composed bot's anger
    /// fades faster [guess: Composure is how fast it forgives]. What a pass
    /// moves by <see cref="RecordStep"/> is written, so the viewer sees the
    /// ebb as well as the flow.
    /// </summary>
    private void RelateDecay(Agent a)
    {
        for (int i = 0; i < a.EdgeCount; i++)
        {
            ref RelationEdge edge = ref a.Edges[i];
            double span = _now - edge.Faded;
            if (span <= 0)
                continue;
            edge.Faded = _now;
            if (_now - edge.Touched <= FadeGrace)
                continue; // a fresh edge gets its grace (the span just spent is not lost: Faded already advanced)
            // Together: the fade is paused — the span just spent near each other is not apart.
            if (_entityIndex.TryGetValue(edge.Entity, out int index)
                && (_entities[index].Flags & EntityFlags.Alive) != 0
                && Vector2.DistanceSquared(PositionOf(index), PositionOf(a.EntityIndex)) < TogetherReach * TogetherReach)
                continue;
            float seconds = MathF.Min((float)span, 20f); // a long dead stretch decays at most a pass's worth over
            float before = edge.Friend;
            edge.Friend = MathF.Max(0f, edge.Friend - seconds / FadeFriend * (1.35f - edge.Friend));
            // A composed bot forgives faster: its anger fades harder [guess].
            float forgive = 1f + 0.4f * Math.Clamp(a.P.Composure, 0f, 2.5f);
            float angerBefore = edge.Anger;
            edge.Anger = MathF.Max(0f, edge.Anger - (seconds * forgive) / FadeAnger * (1.35f - edge.Anger));
            float respectBefore = edge.Respect;
            edge.Respect = MathF.Max(0f, edge.Respect - seconds / FadeRespect * (1.35f - edge.Respect));
            if (MathF.Abs(before - edge.Friend) >= RecordStep || MathF.Abs(angerBefore - edge.Anger) >= RecordStep
                || MathF.Abs(respectBefore - edge.Respect) >= RecordStep)
                RecordEdge(ref edge, a);
            if (edge.Friend == 0 && edge.Anger == 0 && edge.Respect == 0 && i < --a.EdgeCount)
            {
                a.Edges[i] = a.Edges[a.EdgeCount];
                i--;
            }
        }
    }

    /// <summary>
    /// An edge change goes to the recording as block kind 11
    /// (<c>RecordJson</c>), only when a component moved at least
    /// <see cref="RecordStep"/> since its last written value, and no more
    /// often than <see cref="RecordSlots"/> writes per
    /// <see cref="RecordWindow"/> seconds for this bot. A write the rate
    /// limit refuses keeps the old recorded values, so the accumulated move
    /// goes out with the next allowed write.
    /// </summary>
    private void RecordEdge(ref RelationEdge edge, Agent a)
    {
        bool friendMoved = MathF.Abs(edge.Friend - edge.RecordedFriend) >= RecordStep;
        bool angerMoved = MathF.Abs(edge.Anger - edge.RecordedAnger) >= RecordStep;
        bool respectMoved = MathF.Abs(edge.Respect - edge.RecordedRespect) >= RecordStep;
        if (!friendMoved && !angerMoved && !respectMoved)
            return;
        int recent = 0;
        for (int i = 0; i < RecordSlots; i++)
            recent += a.EdgeRecordedAt[i] > 0 && _now - a.EdgeRecordedAt[i] < RecordWindow ? 1 : 0;
        if (recent >= RecordSlots)
            return;
        if (friendMoved)
            TryRecordEdgeComponent(a, edge.Entity, "friend", edge.Friend, ref edge.RecordedFriend, ref recent);
        if (angerMoved)
            TryRecordEdgeComponent(a, edge.Entity, "anger", edge.Anger, ref edge.RecordedAnger, ref recent);
        if (respectMoved)
            TryRecordEdgeComponent(a, edge.Entity, "respect", edge.Respect, ref edge.RecordedRespect, ref recent);
    }

    private void TryRecordEdgeComponent(Agent a, uint about, string kind, float value, ref float recorded, ref int recent)
    {
        if (recent >= RecordSlots)
            return;
        a.EdgeRecordedAt[a.EdgeRecordIndex++ % RecordSlots] = _now;
        recent++;
        RecordJson(BlockEdge, new { tick = _tick, slot = a.Slot, about, kind, value = Round3(value) });
        recorded = value;
    }

    private static float Round3(float v) => MathF.Round(v, 3);

    // ---- The events that move edges. ----

    /// <summary>
    /// A party is seeded high at the match's start (World.Parties.cs
    /// <c>DrawParty</c>): every pair of mates opens with a strong friendship.
    /// Drawn at the pair's first spawn after both have entity ids — edges are
    /// keyed by entity id, which a seating agent does not have yet — and
    /// idempotent, so both directions are in place once both mates have
    /// spawned.
    /// </summary>
    private void RelatePartySeed(Agent a)
    {
        if (a.Party < 0 || a.EntityIndex < 0)
            return;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Party != a.Party || m.Team != a.Team || m.EntityIndex < 0)
                continue;
            uint mine = m.EntityId, theirs = a.EntityId;
            if (EdgeIndex(a, mine) < 0)
                Relate(a, mine, PartySeedFriend, 0, 0, default, 0);
            if (EdgeIndex(m, theirs) < 0)
                Relate(m, theirs, PartySeedFriend, 0, 0, default, 0);
        }
    }

    /// <summary>
    /// A teammate's bullet (World.Perception.cs <c>OnDamage</c>): friendship
    /// sours a little. The last-known position is untouched — a teammate is
    /// no nemesis.
    /// </summary>
    private void RelateFriendlyFire(Agent victim, int attacker)
    {
        Relate(victim, _entities[attacker].Id, -FriendlyFireFriend, 0, 0, default, 0);
    }

    /// <summary>
    /// A kill (World.Perception.cs <c>OnKill</c>, killer <paramref name="a"/>,
    /// victim's entity): killing them back settles the anger; a bot that
    /// helped in the last seconds made the play together; so did a teammate
    /// fighting an enemy of the same side right alongside.
    /// </summary>
    private void RelateKill(Agent a, int victim, int killerTeam, int victimTeam)
    {
        uint victimEntity = _entities[victim].Id;
        Relate(a, victimEntity, 0, -KillBackForgive, 0, default, 0);
        Vector2 at = PositionOf(a.EntityIndex);
        float z = _entities[a.EntityIndex].Z;
        // The assist: the victim's own last few seconds of damage name the helpers.
        Agent? victimAgent = _agentOfEntity[victim] >= 0 ? _agents[_agentOfEntity[victim]] : null;
        if (victimAgent is not null)
        {
            for (int i = 0; i < World.RecentDamageSlots; i++)
            {
                (uint entity, double at2) = victimAgent.RecentDamage[i];
                if (entity == 0 || entity == victimEntity || _now - at2 > AssistWindow
                    || !_entityIndex.TryGetValue(entity, out int helper) || helper == a.EntityIndex
                    || _entities[helper].Team != killerTeam)
                    continue;
                Relate(a, entity, AssistFriend, 0, 0, PositionOf(helper), _entities[helper].Z);
                if (_agentOfEntity[helper] >= 0)
                    Relate(_agents[_agentOfEntity[helper]], a.EntityId, AssistFriend, 0, 0, at, z);
            }
        }
        // Side by side: a teammate in a fight of its own, next to the kill.
        foreach (Agent m in _agents)
        {
            if (m == a || !m.Alive || m.EntityIndex < 0 || m.Team != killerTeam
                || m.Goal != Goal.Engage || m.TargetEntity == 0
                || !_entityIndex.TryGetValue(m.TargetEntity, out int target)
                || _entities[target].Team != victimTeam
                || Vector2.DistanceSquared(PositionOf(m.EntityIndex), at) > SideBySideReach * SideBySideReach)
                continue;
            Relate(m, a.EntityId, SideBySideFriend, 0, 0, at, z);
            Relate(a, m.EntityId, SideBySideFriend, 0, 0, PositionOf(m.EntityIndex), _entities[m.EntityIndex].Z);
        }
    }

    private void RecordEntityKill(uint killerEntity, uint victimEntity)
    {
        if (killerEntity != 0)
        {
            _entityPerf.TryGetValue(killerEntity, out EntityPerf kp);
            kp.Kills++;
            kp.Streak++;
            _entityPerf[killerEntity] = kp;
        }
        if (victimEntity != 0)
        {
            _entityPerf.TryGetValue(victimEntity, out EntityPerf vp);
            vp.Deaths++;
            vp.Streak = 0;
            _entityPerf[victimEntity] = vp;
        }
    }

    private float PerfRespect(uint entity, bool isBot)
    {
        if (!_entityPerf.TryGetValue(entity, out EntityPerf p) || p.Kills < 2)
            return isBot ? -1f : RespectHuman;
        float kd = p.Kills / MathF.Max(1f, p.Deaths);
        return Math.Clamp(0.08f + 0.04f * p.Streak + 0.05f * MathF.Min(kd, 4f), RespectHuman, 0.45f);
    }

    private bool InVehicle(int entityIndex)
    {
        foreach (VehicleState v in _vehicleList)
        {
            if (v.EntityIndex < 0)
                continue;
            foreach (int occ in v.Occupant)
            {
                if (occ == entityIndex)
                    return true;
            }
        }
        return false;
    }

    private void RelateSavior(uint killerEntity, int killerIndex, int victimIndex, byte killerTeam)
    {
        uint victimEntity = _entities[victimIndex].Id;
        Vector2 killerPos = PositionOf(killerIndex);
        float killerZ = _entities[killerIndex].Z;
        foreach (Agent m in _agents)
        {
            if (!m.Alive || m.EntityIndex < 0 || m.Team != killerTeam || m.EntityId == killerEntity)
                continue;
            if (m.LastAttacker != victimEntity || _now - m.LastAttackedAt > SaviorWindow)
                continue;
            ref EntityRecord me = ref _entities[m.EntityIndex];
            bool lowHp = me.Health != 255 && me.Health < 127;
            Relate(m, killerEntity, lowHp ? SaviorLowHpFriend : SaviorFriend, 0, SaviorRespect, killerPos, killerZ);
            TriggerThankYou(m, killerEntity);
        }
    }

    private void RelateVehicleCrew(Agent a, VehicleState v)
    {
        if (a.SeatedAt <= 0 || _now - a.SeatedAt < CrewBondMinSeatS || _now - a.LastCrewBondAt < CrewBondCooldown)
            return;
        a.LastCrewBondAt = _now;
        foreach (int occ in v.Occupant)
        {
            if (occ < 0 || occ == a.EntityIndex)
                continue;
            ref EntityRecord mate = ref _entities[occ];
            if ((mate.Flags & EntityFlags.Alive) == 0 || mate.Team != a.Team)
                continue;
            Relate(a, mate.Id, CrewBondFriend, 0, 0, default, 0);
        }
    }

    /// <summary>
    /// A death (World.Roaming.cs <c>OnAgentDied</c>): the anger edge to the
    /// killer jumps — more for repeat killers, scaled by the victim's
    /// <c>Grudge</c> — and respect rises for being beaten by a skilled or
    /// dominating opponent. Tracks long-range and vehicle nemesis deaths for
    /// counter-loadout adaptation.
    /// </summary>
    private void RelateDeath(Agent a, int killer, Vector2 at)
    {
        uint killerEntity = _entities[killer].Id;
        int i = EdgeIndex(a, killerEntity);
        int repeats = i >= 0 ? Math.Min(a.Edges[i].KilledMe, 3) : 0;
        bool killerIsBot = _agentOfEntity[killer] >= 0;
        float perfRespect = PerfRespect(killerEntity, killerIsBot);
        float respect = killerIsBot
            ? MathF.Max(RespectBot + RespectBotSkill * _agents[_agentOfEntity[killer]].P.Skill, perfRespect)
            : perfRespect;
        Relate(a, killerEntity, 0,
            AngerBase + AngerGrudge * a.P.Grudge + AngerRepeat * repeats,
            respect, at, _entities[killer].Z);
        if (a.NemesisCounterEntity != killerEntity)
        {
            a.NemesisCounterEntity = killerEntity;
            a.NemesisLongRangeKills = 0;
            a.NemesisVehicleKills = 0;
        }
        float deathDist = Vector2.Distance(PositionOf(a.EntityIndex), at);
        if (deathDist > NemesisLongRangeM)
            a.NemesisLongRangeKills++;
        if (InVehicle(killer))
            a.NemesisVehicleKills++;
        int after = EdgeIndex(a, killerEntity);
        if (after >= 0)
            a.Edges[after].KilledMe++;
        // The nemesis: the strongest anger edge, strong enough to act on, and
        // it must be the killer's — a fresh death points at a fresh place; an
        // older, stronger grudge has no fresh position to hunt or avoid.
        int nemesis = NemesisIndex(a);
        if (nemesis < 0 || a.Edges[nemesis].Entity != killerEntity || a.Edges[nemesis].Anger < StrongAnger)
            return;
        ref RelationEdge edge = ref a.Edges[nemesis];
        a.RevengeEntity = edge.Entity;
        // The old plain revenge's 4 m scatter around where the killer stood.
        a.RevengePoint = edge.LastKnown + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * 4f;
        a.RevengeZ = edge.LastKnownZ;
        a.RevengePending = a.P.Boldness >= 0 || (a.Mood == Mood.Reckless && a.P.Boldness > -0.5f && a.SimRng.NextFloat() < 0.90f);
    }

    /// <summary>
    /// An objective was taken (World.Objectives.cs <c>OnSiteEvent</c>): the
    /// bots of the taking team that were playing it won together.
    /// </summary>
    private void RelateObjectiveWin(int site, byte team)
    {
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent m = _agents[i];
            if (m.Team != team || m.Site != site || m.EntityIndex < 0)
                continue;
            for (int j = i + 1; j < _agents.Count; j++)
            {
                Agent o = _agents[j];
                if (o.Team != team || o.Site != site || o.EntityIndex < 0)
                    continue;
                Relate(m, o.EntityId, ObjectiveWinFriend, 0, 0,
                    PositionOf(o.EntityIndex), _entities[o.EntityIndex].Z);
                Relate(o, m.EntityId, ObjectiveWinFriend, 0, 0,
                    PositionOf(m.EntityIndex), _entities[m.EntityIndex].Z);
            }
        }
    }

    // ---- What the edges change in play. ----

    /// <summary>
    /// The nemesis avoidance (World.Roaming.cs <c>ChooseRoamPoint</c> and
    /// World.Camping.cs <c>ConsiderCamping</c>, the memory-file pattern): a
    /// timid bot's point weights shrink near the last-known position of its
    /// strongest anger edge, the harder the stronger and fresher it is. A
    /// bold bot feels nothing — its anger hunts instead of avoiding — and a
    /// stale or cold grudge avoids nothing.
    /// </summary>
    private float NemesisFactor(Agent a, Vector2 at)
    {
        if (a.P.Boldness >= 0)
            return 1f;
        int i = NemesisIndex(a);
        if (i < 0 || a.Edges[i].Anger < StrongAnger || _now - a.Edges[i].LastKnownAt > NemesisFresh)
            return 1f;
        ref RelationEdge edge = ref a.Edges[i];
        if (Vector2.DistanceSquared(edge.LastKnown, at) > NemesisReach * NemesisReach)
            return 1f;
        float freshness = 1f - (float)((_now - edge.LastKnownAt) / NemesisFresh);
        return Math.Clamp(1f - NemesisAvoid * edge.Anger * freshness, 0.25f, 1f);
    }

    /// <summary>The respected enemy's caution (World.Skills.cs <c>Engage</c>): against a respected target the bot closes a little less, so it holds its preferred range a touch further out [guess].</summary>
    internal static float RespectCautionMult(Agent a, uint entity)
    {
        float respect = EdgeOf(a, entity, RelationKind.Respect);
        return respect <= 0 ? 1f : 1f - RespectCaution * respect;
    }

    internal static float MaxTrackedEnemyRespect(Agent a)
    {
        float best = 0f;
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Tracks[t].State is TrackState.Visible or TrackState.Lost)
                best = MathF.Max(best, EdgeOf(a, a.Tracks[t].Entity, RelationKind.Respect));
        }
        return best;
    }

    private string? ResolveAccountId(uint entityId)
    {
        if (entityId == 0 || !_entityIndex.TryGetValue(entityId, out int idx))
            return null;
        if (_agentOfEntity[idx] >= 0)
            return _agents[_agentOfEntity[idx]].AccountId;
        return _players.TryGetValue(entityId, out PlayerIdentity p) && !string.IsNullOrEmpty(p.AccountId) ? p.AccountId : null;
    }

    private void SeedEdge(Agent a, uint targetEntity, float friend, float anger, float respect)
    {
        if (targetEntity == 0 || MathF.Max(friend, MathF.Max(anger, respect)) < 0.05f)
            return;
        int i = EdgeIndex(a, targetEntity);
        if (i < 0)
        {
            if (a.EdgeCount >= MaxEdges)
                EvictEdge(a);
            i = EdgeIndex(a, targetEntity);
            if (i < 0)
            {
                i = a.EdgeCount++;
                a.Edges[i] = default;
                a.Edges[i].Entity = targetEntity;
                a.Edges[i].Touched = a.Edges[i].Faded = _now;
            }
        }
        ref RelationEdge edge = ref a.Edges[i];
        edge.Friend = Math.Clamp(MathF.Max(edge.Friend, friend), 0f, 1f);
        edge.Anger = Math.Clamp(MathF.Max(edge.Anger, anger), 0f, 1f);
        edge.Respect = Math.Clamp(MathF.Max(edge.Respect, respect), 0f, 1f);
        edge.Touched = _now;
        RecordEdge(ref edge, a);
    }

    internal void SeedPersistedRelationsFor(Agent a)
    {
        if (_roster is null || string.IsNullOrEmpty(a.AccountId) || a.EntityIndex < 0)
            return;
        Dictionary<string, uint> targetMap = new(StringComparer.Ordinal);
        foreach (Agent m in _agents)
        {
            if (m == a || m.EntityIndex < 0 || string.IsNullOrEmpty(m.AccountId) || a.SeededEntities.Contains(m.EntityId))
                continue;
            targetMap.TryAdd(m.AccountId, m.EntityId);
        }
        foreach ((uint entityId, PlayerIdentity p) in _players)
        {
            if (entityId == 0 || string.IsNullOrEmpty(p.AccountId) || a.SeededEntities.Contains(entityId))
                continue;
            targetMap.TryAdd(p.AccountId, entityId);
        }
        if (targetMap.Count == 0)
            return;
        foreach (PersistedRelation r in _roster.LoadRelations(a.AccountId, targetMap.Keys))
        {
            if (targetMap.TryGetValue(r.ToAccount, out uint targetEntity) && a.SeededEntities.Add(targetEntity))
                SeedEdge(a, targetEntity, r.Friend * 0.75f, r.Anger * 0.75f, r.Respect * 0.75f);
        }
    }

    private void SeedPersistedRelationsForTarget(uint targetEntity, string targetAccountId)
    {
        if (_roster is null || targetEntity == 0 || string.IsNullOrEmpty(targetAccountId))
            return;
        string[] single = [targetAccountId];
        foreach (Agent a in _agents)
        {
            if (string.IsNullOrEmpty(a.AccountId) || a.AccountId == targetAccountId || !a.SeededEntities.Add(targetEntity))
                continue;
            foreach (PersistedRelation r in _roster.LoadRelations(a.AccountId, single))
                SeedEdge(a, targetEntity, r.Friend * 0.75f, r.Anger * 0.75f, r.Respect * 0.75f);
        }
    }

    private HumanMatchCounter? EnsureHumanCounter(uint entityId)
    {
        if (!_players.TryGetValue(entityId, out PlayerIdentity p) || string.IsNullOrEmpty(p.AccountId))
            return null;
        if (!_humanStats.TryGetValue(p.AccountId, out HumanMatchCounter? c))
        {
            c = new HumanMatchCounter { AccountId = p.AccountId, Name = string.IsNullOrEmpty(p.Name) ? p.AccountId : p.Name };
            _humanStats[p.AccountId] = c;
        }
        if (!string.IsNullOrEmpty(p.Name))
            c.Name = p.Name;
        if (p.Team is int team)
            c.Team = (byte)team;
        else if (_entityIndex.TryGetValue(entityId, out int idx))
            c.Team = _entities[idx].Team;
        return c;
    }

    internal void TrackKillStats(uint killerEntity, uint victimEntity, int killerIndex, int victimIndex)
    {
        if (_roster is null)
            return;
        if (_agentOfEntity[killerIndex] >= 0)
            _agents[_agentOfEntity[killerIndex]].MatchKills++;
        else if (EnsureHumanCounter(killerEntity) is { } hk)
            hk.Kills++;

        if (_agentOfEntity[victimIndex] >= 0)
        {
            Agent vAgent = _agents[_agentOfEntity[victimIndex]];
            vAgent.MatchDeaths++;
            byte kTeam = _entities[killerIndex].Team;
            for (int i = 0; i < RecentDamageSlots; i++)
            {
                (uint entity, double at2) = vAgent.RecentDamage[i];
                if (entity == 0 || entity == killerEntity || entity == victimEntity || _now - at2 > AssistWindow)
                    continue;
                if (!_entityIndex.TryGetValue(entity, out int helper) || _entities[helper].Team != kTeam)
                    continue;
                if (_agentOfEntity[helper] >= 0)
                    _agents[_agentOfEntity[helper]].MatchAssists++;
                else if (EnsureHumanCounter(entity) is { } ha)
                    ha.Assists++;
            }
        }
        else if (EnsureHumanCounter(victimEntity) is { } hv)
            hv.Deaths++;
    }

    internal void TrackReviveStats(uint medicEntity)
    {
        if (_roster is null || medicEntity == 0 || !_entityIndex.TryGetValue(medicEntity, out int mIdx))
            return;
        if (_agentOfEntity[mIdx] >= 0)
            _agents[_agentOfEntity[mIdx]].MatchRevives++;
        else if (EnsureHumanCounter(medicEntity) is { } hm)
            hm.Revives++;
    }

    internal void TrackObjectiveWinStats(int site, byte team)
    {
        if (_roster is null)
            return;
        foreach (Agent m in _agents)
        {
            if (m.Team == team && m.Site == site && m.EntityIndex >= 0)
                m.MatchObjectives++;
        }
        Vector2 sPos = _sites[site].Position;
        foreach ((uint entityId, _) in _players)
        {
            if (!_entityIndex.TryGetValue(entityId, out int idx) || _entities[idx].Team != team || (_entities[idx].Flags & EntityFlags.Alive) == 0)
                continue;
            if (Vector2.DistanceSquared(PositionOf(idx), sPos) <= 25f * 25f && EnsureHumanCounter(entityId) is { } ho)
                ho.Objectives++;
        }
    }

    private void ArchiveLeavingAgent(Agent a)
    {
        if (_roster is null || string.IsNullOrEmpty(a.AccountId))
            return;
        _departedDeltas.Add(new MatchPlayerDelta(
            a.AccountId, true, a.P.Name,
            a.MatchKills, a.MatchDeaths, a.MatchAssists, a.MatchRevives, a.MatchObjectives,
            false, a.P.Style));
        for (int i = 0; i < a.EdgeCount; i++)
        {
            ref RelationEdge e = ref a.Edges[i];
            if (ResolveAccountId(e.Entity) is { } targetAcc)
                _departedRelations.Add(new PersistedRelation(a.AccountId, targetAcc, e.Friend, e.Anger, e.Respect, 0));
        }
    }

    private void FlushRoster()
    {
        if (_roster is null)
            return;
        byte? winningTeam = null;
        if (_teamScores.Count >= 2)
        {
            float bestScore = float.MinValue;
            bool tied = false;
            foreach ((byte team, float sc) in _teamScores)
            {
                if (sc > bestScore)
                {
                    bestScore = sc;
                    winningTeam = team;
                    tied = false;
                }
                else if (MathF.Abs(sc - bestScore) < 1e-4f)
                    tied = true;
            }
            if (tied)
                winningTeam = null;
        }

        List<MatchPlayerDelta> deltas = new(_agents.Count + _humanStats.Count + _departedDeltas.Count);
        deltas.AddRange(_departedDeltas);
        foreach (Agent a in _agents)
        {
            if (string.IsNullOrEmpty(a.AccountId))
                continue;
            deltas.Add(new MatchPlayerDelta(
                a.AccountId, true, a.P.Name,
                a.MatchKills, a.MatchDeaths, a.MatchAssists, a.MatchRevives, a.MatchObjectives,
                winningTeam is byte wt && a.Team == wt, a.P.Style));
        }
        foreach (HumanMatchCounter h in _humanStats.Values)
        {
            deltas.Add(new MatchPlayerDelta(
                h.AccountId, false, h.Name,
                h.Kills, h.Deaths, h.Assists, h.Revives, h.Objectives,
                winningTeam is byte wt && h.Team == wt, null));
        }

        List<PersistedRelation> rels = new(_departedRelations.Count + _agents.Count * MaxEdges);
        rels.AddRange(_departedRelations);
        foreach (Agent a in _agents)
        {
            if (string.IsNullOrEmpty(a.AccountId))
                continue;
            for (int i = 0; i < a.EdgeCount; i++)
            {
                ref RelationEdge e = ref a.Edges[i];
                if (ResolveAccountId(e.Entity) is { } targetAcc)
                    rels.Add(new PersistedRelation(a.AccountId, targetAcc, e.Friend, e.Anger, e.Respect, 0));
            }
        }
        if (deltas.Count > 0 || rels.Count > 0)
            _roster.RecordMatchSummary(_title, deltas, rels);
    }
}
