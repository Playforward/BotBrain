using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Parties and lone wolves (2026-11-19). About a
/// third of bots play in parties of 2–4 [guess at the share]: same team,
/// and the same squad when the body allows (AssignSquad prefers it). Party
/// members keep loose company — their roam picks lean toward the party,
/// a mate's fight is a callout, and a mate's death is avenged with a hunt
/// toward the killer's last-known position. The rest play solo; some solos
/// are lone wolves, who ignore squad orders (for zone following only),
/// keep more room from co-travelers and take odd routes. Everything here
/// is small state: a few ids per world, a party id per agent, and a
/// centroid read off the members' last-known positions at the decision
/// cadence — never a per-tick scan.
/// <para>All constants are [guess] under the same note as the moods: the
/// population check is that kills/hit%/still% in the wild sims move no
/// more than about 10%. Party membership is drawn at seating from a
/// world-level seeded stream in the <c>_roleRng</c> pattern
/// (World.Objectives.cs), so the same seed seats the same parties; the
/// draw rides the seat order, as <c>AssignSquad</c> already does.
/// Persona is never written: membership lives on the agent (who the bot
/// IS for the match, so <c>ResetForSpawn</c> clears none of it), and the
/// temperament ties (lone wolf from low Obedience) read the drawn
/// persona only.</para>
/// <para>This is also the substrate for the later relationship web
/// (recording block kind 11): <see cref="Agent.Party"/> is exposed on the
/// agent and in the recording's agent block, and the vengeance event
/// (<see cref="CallTheParty"/>) is one method the relationship web hangs its
/// friendship events on (World.Relations.cs: a strong non-party
/// friend of the victim avenges too, and the hunt's want scales with the
/// friendship).</para>
/// </summary>
public sealed partial class World
{
    /// <summary>Share of free seats that open a new party [guess: "about 30–40% of bots play in parties"]. Each start then takes the next 2–4 seats of its team for sure, so the share a match lands is 3s/(1+3s) ≈ 35% with only the start rolls to wobble it.</summary>
    private const float PartyStartChance = 0.18f;
    /// <summary>A solo with Obedience below this is a lone wolf [guess: about 1 in 6 solos; drawn from the persona].</summary>
    private const float LoneWolfObedience = 0.45f;
    /// <summary>How much wider a lone wolf's co-travel spacing band is than its SpaceKeep-scaled one [guess].</summary>
    private const float LoneWolfSpace = 2.2f;
    /// <summary>A lone wolf's own roam picks weigh points that would put it this close to a living teammate at AntiCompanyWeight [guess].</summary>
    private const float AntiCompanyReach = 22f, AntiCompanyWeight = 0.35f;
    /// <summary>How near a party's members all must be to the anchor before the party moves on, metres, and how long it lingers once it has [guess].</summary>
    private const float PartyGatheredReach = 25f, PartyDwell = 40f;
    /// <summary>How long an anchor may stand before the party moves on without having gathered, seconds [guess].</summary>
    private const float PartyAnchorAge = 120f;
    /// <summary>How far the party's anchor may sit from a fighting mate before the anchor rides to the fight, metres [guess].</summary>
    private const float PartyFightReach = 45f;
    /// <summary>A fighting mate is a callout only from this near — a distant fight is the squad's business, not the party's [guess].</summary>
    private const float PartyCalloutReach = 70f;
    /// <summary>The ambient company pull on a party member's own roam picks, and the pull of a mate's fight (a callout) [guess].</summary>
    private const float PartyCalloutExtra = 0.2f;
    /// <summary>How often a party member's roam pick keeps loose company with the party (the rest: the squad order and its own habits) [guess; raised from 0.55: picks are rare (one a leg), so the roll must carry most of them].</summary>
    private const float PartyFollowChance = 0.85f;
    /// <summary>Avenging: higher want than the plain revenge chance (the victim's own Grudge), scaled by Boldness [guess].</summary>
    private const float AvengeBonus = 0.3f, AvengeBoldness = 0.1f;
    /// <summary>How far a vengeance hunt's target scatters from where the killer stood [guess: as the plain revenge's 4 m].</summary>
    private const float AvengeScatter = 4f;
    /// <summary>How far off a hunt destination leans toward the party's centroid (Gunfire hunts only; revenge and vengeance are personal) [guess].</summary>
    private const float PartyHuntBias = 0.15f;
    /// <summary>
    /// Ambient company: the band of mate distances a traveling
    /// member drifts within. Below the near edge the SpaceKeep band and the
    /// personal-space rules own the range (company means NEAR, not stacked)
    /// [guess: the plan's loose company is 8–25 m, so 25 is the edge
    /// where company is lost]. The far edge is where the mate stops being
    /// company and becomes another errand: drawn at 70. A first pass
    /// widened it to 95 [guess, measured and dropped]: the scattered tail
    /// sat at p90 87–135 m, but the far pull only half-committed members
    /// to chasing a moving mate across the map — the sver own-party company
    /// share fell 34.1 → 24.9% and the >25 m share rose — so the band came
    /// back in; the far tail is the regroup's and the goals' business.
    /// </summary>
    private const float PartyDriftNear = 25f, PartyDriftFar = 70f;
    private const float PartyDriftFull = 45f;
    private const float PartyDriftLean = 0.35f;
    /// <summary>How long a respawned member keeps its regroup offer open on its opening roam picks, seconds [guess].</summary>
    private const float PartyRegroupWindow = 60f;

    internal static readonly string[] ClanTagPool =
    [
        "KDR", "VEX", "OPS", "404", "RED", "FOX", "ACE", "WLF",
        "GHO", "TKO", "777", "SWR", "MAG", "USA", "JPN", "EU",
        "UK", "CAN", "AUS", "BR", "MX", "DE", "FR", "SAS",
        "DEV", "PRO", "MLG", "GG", "EZ", "LAG", "BMB", "RSH",
        "CMP", "SPC", "APX", "NVA", "ECH", "ZRO", "SIX", "UNT",
        "CRE", "FRY", "IRN", "DRK", "CLD", "GRM", "WLD", "TEM",
        "CRW", "PCK", "CLN", "SQD", "PLT", "CMD", "MED", "ENG",
        "SNP", "FLK", "STK", "RAD", "VLT", "210", "K9", "XBL",
    ];

    private sealed class Party(byte team, int id, int target, string? clanTag)
    {
        public readonly byte Team = team;
        public readonly int Id = id;
        /// <summary>The size it is recruiting to, 2 to 4 (3 to 6 for a clan stack).</summary>
        public readonly int Target = target;
        public readonly string? ClanTag = clanTag;
        public readonly List<Agent> Members = [];
        public bool Closed;
        /// <summary>The party's own roam point, drawn like a squad's, and since when it stands.</summary>
        public int RoamTarget = -1;
        public double RoamSince;
        /// <summary>When every living member was first within PartyGatheredReach of the anchor (0 = not gathered); the party lingers PartyDwell past it before moving on.</summary>
        public double GatheredAt;
        /// <summary>A 3–6 player clan stack (World.Tells.cs): mates rescue each other harder.</summary>
        public bool ClanStack;
    }

    private readonly List<Party> _parties = [];
    private int _nextPartyId;
    /// <summary>The parties' own draws (starts, joins, target sizes), seeded like _roleRng so a seed seats the same parties.</summary>
    private Rng _partyRng;
    /// <summary>
    /// Taken only by <see cref="PartySnapshot"/> — never on a hot path. The
    /// party fields it copies are written at seating (<see cref="DrawParty"/>
    /// on the link's thread, and <see cref="World.RemoveAgent"/> when a seat
    /// leaves); the snapshot is read off that thread after the roster is
    /// seated, so the copy alone needs the lock.
    /// </summary>
    private readonly object _partyGate = new();

    /// <summary>Drawn at seating (<see cref="AddAgent"/>, before the squad is
    /// assigned so the party can share one): a seat the party-making is
    /// mid-way through belongs to that party for sure; a free seat opens a
    /// new party on PartyStartChance (its size 2–4 drawn then); else the
    /// seat is a solo — and a solo with a low-Obedience persona is a lone
    /// wolf. The joins are not rolled: a party that opens takes the next
    /// 2–4 seats of its team whole, so the partied share a match lands is
    /// 3s/(1+3s) ≈ 35% and only the start rolls wobble it. A party is only
    /// real once a second member joins it: its opener seats as a solo
    /// (<c>Party</c> still −1) and is confirmed by the first joiner, so a
    /// party of one never exists, however seating ends.
    /// </summary>
    private void DrawParty(Agent a)
    {
        // Retire the parties whose recruiting is done.
        foreach (Party p in _parties)
        {
            if (!p.Closed && p.Members.Count >= p.Target)
                p.Closed = true;
        }
        Party? open = null;
        foreach (Party p in _parties)
        {
            if (!p.Closed && p.Team == a.Team && p.Members.Count < p.Target)
            {
                open = p;
                break;
            }
        }
        if (open is not null)
        {
            open.Members.Add(a);
            a.Party = open.Id;
            a.ClanTag = open.ClanTag;
            a.ClanStack = open.ClanStack;
            if (open.Members.Count == 2)
            {
                // The first joiner confirms the opener — whose agent block
                // was written while it still seated as a solo, so it is
                // written again with the party id (readers take the last
                // block per slot; the viewer does).
                open.Members[0].Party = open.Id;
                open.Members[0].ClanTag = open.ClanTag;
                RecordAgent(open.Members[0]);
            }
            return;
        }
        if (_partyRng.NextFloat() < _tuning.Social.PartyStartChance)
        {
            int id = _nextPartyId++;
            int target = 2 + _partyRng.NextInt(3);
            string? clanTag = null;
            Rng tagRng = new(_options.Seed ^ ((ulong)(id + 1) * 0xC1A47A61UL));
            if (tagRng.NextFloat() < 0.65f)
            {
                int start = tagRng.NextInt(ClanTagPool.Length);
                for (int k = 0; k < ClanTagPool.Length; k++)
                {
                    string candidate = ClanTagPool[(start + k) % ClanTagPool.Length];
                    if (!_parties.Any(p => p.Team == a.Team && p.ClanTag == candidate))
                    {
                        clanTag = candidate;
                        break;
                    }
                }
                clanTag ??= ClanTagPool[start];
            }
            // A clan stack (individuality work order, layer 4): now and then a
            // tagged party is a 3–6 strong clan, at most one a team. The draw is
            // the tag's own stream, after the tag, so nothing older moves [guess].
            bool stack = false;
            if (clanTag is not null && IndividualityOn && !_parties.Any(p => p.Team == a.Team && p.ClanStack)
                && tagRng.NextFloat() < _tuning.Individuality.Tells.ClanStackChance)
            {
                stack = true;
                target = 3 + tagRng.NextInt(4);
                Stats.ClanStacks++;
            }
            Party party = new(a.Team, id, target, clanTag) { ClanStack = stack };
            party.Members.Add(a);
            a.ClanStack = stack;
            _parties.Add(party);
            return; // the opener's Party stays -1 until a mate confirms it
        }
        // Lone wolf: a temperament tie, read off the persona, never drawn —
        // the Obedience gate that squad following already uses.
        a.LoneWolf = a.P.Obedience < _tuning.Social.LoneWolfObedience;
    }

    private void AssignCliqueParty(Agent a, int cliqueId, string? clanTag)
    {
        int key = (a.Team << 20) ^ cliqueId;
        if (!_cliquePartyByTeam.TryGetValue(key, out int partyId))
        {
            partyId = _nextPartyId++;
            _cliquePartyByTeam[key] = partyId;
            Party created = new(a.Team, partyId, 4, clanTag);
            created.Members.Add(a);
            _parties.Add(created);
            return; // wait for a second clique mate before confirming PartyId
        }
        Party? party = _parties.Find(p => p.Id == partyId);
        if (party is null)
            return;
        party.Members.Add(a);
        a.Party = party.Id;
        a.ClanTag = party.ClanTag;
        if (party.Members.Count == 2)
        {
            party.Members[0].Party = party.Id;
            party.Members[0].ClanTag = party.ClanTag;
            RecordAgent(party.Members[0]);
        }
    }

    /// <summary>Who the bot would obey on the squad layer: a lone wolf takes no orders. Its objective behaviour is unchanged.</summary>
    internal float ObeyOrder(Agent a) => a.LoneWolf ? 0f : a.P.Obedience;

    /// <summary>The party's living members' mean position, or null when nobody is out there.</summary>
    private Vector2? PartyCentroid(Agent a)
    {
        if (a.Party < 0)
            return null;
        Vector2 sum = default;
        int count = 0;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Party != a.Party || m.Team != a.Team || !m.Alive || m.EntityIndex < 0)
                continue;
            sum += PositionOf(m.EntityIndex);
            count++;
        }
        return count > 0 ? sum / count : null;
    }

    /// <summary>A party mate in a fight right now, nearest first — the callout's source. O(4): the party is 2–4.</summary>
    private Agent? NearestPartyMate(Agent a, Vector2 position)
    {
        if (a.Party < 0)
            return null;
        Agent? best = null;
        float bestDistance = float.MaxValue;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Party != a.Party || m.Team != a.Team || !m.Alive || m.EntityIndex < 0)
                continue;
            float d = Vector2.DistanceSquared(PositionOf(m.EntityIndex), position);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = m;
            }
        }
        return best;
    }

    /// <summary>
    /// Ambient co-travel drift: the lean a party member adds to
    /// its steer direction while its movement is just travel — a Roam, the
    /// leg of a Hunt (its last stretch is the hunt's own), a zone or post
    /// approach — toward its nearest LIVING own-party mate when that mate
    /// stands PartyDriftNear to PartyDriftFar off. A few degrees of lean on
    /// the steering-refresh cadence (Travel), never a retarget: the road
    /// still goes to the goal, so the drift loses to any real destination,
    /// and it does nothing below the near edge, where the SpaceKeep band and
    /// the personal-space rules own the range. Own-party only, 2–4 bots:
    /// never a team-wide drift (the herd stays broken), a lone wolf (never
    /// partied) feels nothing, and two parties crossing pull only each to
    /// its own. Never while fighting, pinned, chasing or working an
    /// objective's interact — those goals do not reach the callers, and the
    /// hunt's last stretch is gated there.
    /// </summary>
    internal bool StrongBuddyPos(Agent a, Vector2 position, out Vector2 buddyPos, out float pull, out int buddySite)
    {
        buddyPos = default;
        pull = 0f;
        buddySite = -1;
        if (a.LoneWolf)
            return false;

        int bestIdx = -1;
        float bestPull = 0f;
        float bestDistSq = float.MaxValue;

        if (a.Party >= 0 && NearestPartyMate(a, position) is { } pm)
        {
            bestIdx = pm.EntityIndex;
            bestPull = 1f;
            bestDistSq = Vector2.DistanceSquared(PositionOf(pm.EntityIndex), position);
        }

        for (int e = 0; e < a.EdgeCount; e++)
        {
            ref RelationEdge edge = ref a.Edges[e];
            if ((edge.Friend < 0.50f && edge.Respect < 0.35f) || !_entityIndex.TryGetValue(edge.Entity, out int ei))
                continue;
            ref EntityRecord rec = ref _entities[ei];
            if (_entitySeenTick[ei] != _tick || (rec.Flags & EntityFlags.Alive) == 0 || rec.Team != a.Team || ei == a.EntityIndex)
                continue;
            bool isHuman = (rec.Flags & EntityFlags.Human) != 0;
            float friendMin = isHuman ? 0.50f : 0.72f;
            float respectMin = isHuman ? 0.35f : 0.45f;
            float p = edge.Friend >= friendMin ? edge.Friend
                : edge.Respect >= respectMin ? 0.55f * edge.Respect
                : 0f;
            if (p <= 0f)
                continue;
            float d2 = Vector2.DistanceSquared(new Vector2(rec.X, rec.Y), position);
            if (edge.Friend < friendMin && d2 > 35f * 35f)
                continue; // Respect rally only applies within 35 m
            if (p > bestPull + 0.05f || (MathF.Abs(p - bestPull) <= 0.05f && d2 < bestDistSq))
            {
                bestIdx = ei;
                bestPull = p;
                bestDistSq = d2;
            }
        }

        if (bestIdx < 0)
            return false;
        buddyPos = PositionOf(bestIdx);
        pull = bestPull;
        if (_agentOfEntity[bestIdx] >= 0)
        {
            int s = _agents[_agentOfEntity[bestIdx]].Site;
            if ((uint)s < (uint)_sites.Length)
                buddySite = s;
        }
        else if (_sites.Length > 0)
        {
            float nearSiteD2 = 25f * 25f;
            for (int s = 0; s < _sites.Length; s++)
            {
                float d2 = Vector2.DistanceSquared(buddyPos, _sites[s].Position);
                if (d2 < nearSiteD2)
                {
                    nearSiteD2 = d2;
                    buddySite = s;
                }
            }
        }
        return true;
    }

    private Vector2 PartyDrift(Agent a, Vector2 position)
    {
        if (a.LoneWolf || !StrongBuddyPos(a, position, out Vector2 buddyPos, out float pull, out _))
            return default;
        Vector2 to = buddyPos - position;
        float distance = to.Length();
        if (distance <= PartyDriftNear || distance >= PartyDriftFar)
            return default;
        float ramp = Math.Clamp((distance - PartyDriftNear) / (PartyDriftFar - PartyDriftNear), 0f, 1f);
        return to / distance * (PartyDriftLean * pull * ramp);
    }

    /// <summary>
    /// Whether every living member of the party stands within PartyGatheredReach
    /// of its anchor — the party has met up. O(4) flow lookups on the
    /// picking member's cadence, never per tick. The party lingers
    /// PartyDwell past the gathering before its anchor is drawn anew.
    /// </summary>
    private bool PartyGathered(Party party, int anchor)
    {
        foreach (Agent m in _agents)
        {
            if (m.Party != party.Id || m.Team != party.Team || !m.Alive || m.EntityIndex < 0)
                continue;
            float d = _roamFlow![anchor].DistanceFrom(Feet(m));
            if (float.IsInfinity(d) || d > PartyGatheredReach)
                return false;
        }
        if (party.GatheredAt == 0)
            party.GatheredAt = _now;
        return _now - party.GatheredAt >= PartyDwell;
    }

    /// <summary>
    /// The roam point nearest where the company is, that this bot can walk
    /// to and did not just leave: the outright pick a party mate's fight or
    /// the party's centroid sends a member to. Same shape as the squad
    /// order's outright pick, so arrivals spread by the SpaceKeep band and
    /// personal space — company means near, not on top.
    /// </summary>
    private int NearestRoamPoint(Vector2 at, Vector3 feet, int previous)
    {
        if (!EnsureRoamFields())
            return -1;
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < _roamPoints.Length; i++)
        {
            if (i == previous)
                continue;
            float d = _roamFlow![i].DistanceFrom(feet);
            if (float.IsInfinity(d) || d <= 12f)
                continue;
            float off = Vector2.DistanceSquared(_roamPoints[i].Position, at);
            if (off < bestDistance)
            {
                bestDistance = off;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// A party mate has died to a known killer: the death is a callout.
    /// Living mates hunt for the killer's last-known position now (a fight
    /// they are already in still wins in Decide — a party member fights its
    /// own fight first); dead ones go back for them when they respawn, like
    /// the plain revenge does. One-shot per mate, and a mate with its own
    /// grudge pending keeps that instead. (World.Relations.cs)
    /// extends it: a strong non-party friend of the victim also gets avenge
    /// weight, scaling with the friendship (strangers get none beyond this
    /// party path), and every avenge hunt's want scales with the friendship
    /// for the fallen (HuntScore reads the edge).
    /// </summary>
    private void CallTheParty(Agent victim, int killer, Vector2 at)
    {
        uint victimEntity = victim.EntityId;
        float z = _entities[killer].Z;
        foreach (Agent m in _agents)
        {
            if (m == victim || m.Team != victim.Team)
                continue;
            bool mate = m.Party >= 0 && m.Party == victim.Party;
            float friend = EdgeOf(m, victimEntity, RelationKind.Friend);
            float chance = mate
                ? Math.Clamp(m.P.Grudge + AvengeBonus + AvengeBoldness * m.P.Boldness, 0f, 0.95f)
                : friend < AvengeFriendFloor ? 0f : Math.Clamp(AvengeFriendWeight * friend, 0f, 0.95f);
            // Party mates roll on _partyRng so paired no-party controls keep
            // each agent's SimRng synchronized; friends roll on m.SimRng.
            ref Rng draws = ref (mate ? ref _partyRng : ref m.SimRng);
            if (chance <= 0 || draws.NextFloat() >= chance)
                continue;
            // Avenging a death bonds the avenger to the fallen — both
            // directions: the dead one's edge is the match's memory too.
            Relate(m, victimEntity, AvengeBond, 0, 0, default, 0);
            Relate(victim, m.EntityId, AvengeBond, 0, 0, default, 0);
            m.VengeanceEntity = victimEntity;
            // T12 gate (2026-11-19): a bot with live objective business does
            // not peel to avenge — working a claim, stopping an enemy one, or
            // holding its post comes first, and a Calm site releases it (the
            // hunt's want can still draw it once the stance is calm). The
            // bond above still drips: the relationship is real even when the
            // feet stay on the site. Measured (pwo-final-syr): with the
            // mid-match front inside the 60 m FarFromSite damp, avenging
            // hunts took 13–18% of the objective players' time, the defence
            // drifted 20–40 m off its posts, and C was never worked again
            // after it opened at 139 s. A dead mate's respawn avenge is not
            // gated: its hunt points at the death spot, which pulls the
            // returning bot back towards the site, not away from it.
            if (OwesItsSite(m))
                continue;
            if (m.Alive && m.EntityIndex >= 0)
            {
                Vector2 point = at + new Vector2(draws.Gaussian(), draws.Gaussian()) * AvengeScatter;
                StartHunt(m, HuntReason.Avenge, point, z, draws.Range(45f, 80f));
            }
            else if (!m.RevengePending && !m.VengeancePending)
            {
                m.VengeancePending = true;
                m.VengeancePoint = at + new Vector2(draws.Gaussian(), draws.Gaussian()) * AvengeScatter;
                m.VengeanceZ = z;
            }
        }
    }

    /// <summary>The squad's ordered zone's centre, for tests and tools; null before the first order.</summary>
    internal Vector2? OrderedZoneOf(Agent a) =>
        (uint)a.Squad < (uint)_squads.Count && _squads[a.Squad].Zone >= 0 ? _zones[_squads[a.Squad].Zone].Position : null;

    /// <summary>The squad's ordered zone's index, for tests and tools; -1 before the first order.</summary>
    internal int OrderedZoneIndexOf(Agent a) =>
        (uint)a.Squad < (uint)_squads.Count ? _squads[a.Squad].Zone : -1;

    /// <summary>
    /// A copy of the party roster, for the body's in-process query
    /// (<see cref="BrainServer.PartiesFor"/>). Party fields are written at
    /// seating (<see cref="DrawParty"/>, and <see cref="World.RemoveAgent"/>
    /// when a seat leaves) on the link's thread; the body reads this after
    /// the whole roster is seated, off that thread, so the copy takes
    /// <see cref="_partyGate"/> — the only lock the party layer takes, and
    /// never on a hot path (once per match, not per tick).
    /// </summary>
    internal (int Party, bool LoneWolf, string? ClanTag) PartyOfSlot(int slot)
    {
        lock (_partyGate)
        {
            Agent? a = (uint)slot < (uint)_agentBySlot.Length ? _agentBySlot[slot] : null;
            return a is null ? (-1, false, null) : (a.Party, a.LoneWolf, a.ClanTag);
        }
    }

    internal WorldParties PartySnapshot()
    {
        lock (_partyGate)
        {
            Dictionary<int, int> parties = new(_agents.Count);
            Dictionary<int, bool> lone = new(_agents.Count);
            Dictionary<int, string?> tags = new(_agents.Count);
            foreach (Agent a in _agents)
            {
                parties[a.Slot] = a.Party;
                lone[a.Slot] = a.LoneWolf;
                tags[a.Slot] = a.ClanTag;
            }
            return new WorldParties(parties, lone, tags);
        }
    }
}

/// <summary>
/// A copy of one world's party roster, handed to its body in process
/// (<see cref="BrainServer.PartiesFor"/>, over no wire):
/// <see cref="PartyOf"/> is slot → party id (−1 for a solo),
/// <see cref="LoneWolf"/> is slot → lone wolf, and
/// <see cref="ClanTagOf"/> is slot → optional party clan tag, all as seated. Neither
/// lives in the persona, so the body cannot derive it from the seat's
/// account id — this copy is the only way it learns.
/// </summary>
public sealed record WorldParties(
    IReadOnlyDictionary<int, int> PartyOf,
    IReadOnlyDictionary<int, bool> LoneWolf,
    IReadOnlyDictionary<int, string?>? ClanTagOf = null);
