using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    /// <summary>Share of free seats that open a new party [guess: "about 30–40% of bots play in parties"]. Each start then takes the next 2–4 seats of its team for sure, so the share a match lands is 3s/(1+3s) ≈ 35% with only the start rolls to wobble it.</summary>
    private const float PartyStartChance = 0.18f;
    /// <summary>A solo with Obedience below this is a lone wolf [guess: about 1 in 6 solos; drawn from the persona].</summary>
    private const float LoneWolfObedience = 0.45f;
    /// <summary>How much wider a lone wolf's co-travel spacing band is than its SpaceKeep-scaled one [guess].</summary>
    private const float LoneWolfSpace = 2.2f;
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
    private float PartyDriftNear => Scaled(25f);
    private float PartyDriftFar => Scaled(70f);
    private const float PartyDriftLean = 0.35f;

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
    private int _nextPartyId;
    /// <summary>
    /// Taken only by <see cref="PartySnapshot"/> — never on a hot path. The
    /// party fields it copies are written at seating (<see cref="DrawParty"/>
    /// on the link's thread, and <see cref="World.RemoveAgent"/> when a seat
    /// leaves); the snapshot is read off that thread after the roster is
    /// seated, so the copy alone needs the lock.
    /// </summary>
    private readonly object _partyGate = new();

    /// <summary>Drawn at seating (<see cref="World.AddAgent"/>, before the squad is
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
    internal void DrawParty(Agent a)
    {
        // Retire the parties whose recruiting is done.
        foreach (Party p in Ctx.Parties)
        {
            if (!p.Closed && p.Members.Count >= p.Target)
                p.Closed = true;
        }
        Party? open = null;
        foreach (Party p in Ctx.Parties)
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
            a.Social.Party = open.Id;
            a.Social.ClanTag = open.ClanTag;
            a.Social.ClanStack = open.ClanStack;
            if (open.Members.Count == 2)
            {
                // The first joiner confirms the opener — whose agent block
                // was written while it still seated as a solo, so it is
                // written again with the party id (readers take the last
                // block per slot; the viewer does).
                open.Members[0].Social.Party = open.Id;
                open.Members[0].Social.ClanTag = open.ClanTag;
                RecordAgent(open.Members[0]);
            }
            return;
        }
        if (Ctx.PartyRng.NextFloat() < _tuning.Social.PartyStartChance)
        {
            int id = _nextPartyId++;
            int target = 2 + Ctx.PartyRng.NextInt(3);
            string? clanTag = null;
            Rng tagRng = new(Ctx.Options.Seed ^ ((ulong)(id + 1) * 0xC1A47A61UL));
            if (tagRng.NextFloat() < 0.65f)
            {
                int start = tagRng.NextInt(ClanTagPool.Length);
                for (int k = 0; k < ClanTagPool.Length; k++)
                {
                    string candidate = ClanTagPool[(start + k) % ClanTagPool.Length];
                    if (!Ctx.Parties.Any(p => p.Team == a.Team && p.ClanTag == candidate))
                    {
                        clanTag = candidate;
                        break;
                    }
                }
                clanTag ??= ClanTagPool[start];
            }
            // A clan stack (individuality, layer 4): now and then a
            // tagged party is a 3–6 strong clan, at most one a team. The draw is
            // the tag's own stream, after the tag, so nothing older moves [guess].
            bool stack = false;
            if (clanTag is not null && IndividualityOn && !Ctx.Parties.Any(p => p.Team == a.Team && p.ClanStack)
                && tagRng.NextFloat() < _tuning.Individuality.Tells.ClanStackChance)
            {
                stack = true;
                target = 3 + tagRng.NextInt(4);
                Stats.ClanStacks++;
            }
            Party party = new(a.Team, id, target, clanTag) { ClanStack = stack };
            party.Members.Add(a);
            a.Social.ClanStack = stack;
            Ctx.Parties.Add(party);
            return; // the opener's Party stays -1 until a mate confirms it
        }
        // Lone wolf: a temperament tie, read off the persona, never drawn —
        // the Obedience gate that squad following already uses.
        a.Social.LoneWolf = a.P.Obedience < _tuning.Social.LoneWolfObedience;
    }

    internal void AssignCliqueParty(Agent a, int cliqueId, string? clanTag)
    {
        int key = (a.Team << 20) ^ cliqueId;
        if (!Ctx.CliquePartyByTeam.TryGetValue(key, out int partyId))
        {
            partyId = _nextPartyId++;
            Ctx.CliquePartyByTeam[key] = partyId;
            Party created = new(a.Team, partyId, 4, clanTag);
            created.Members.Add(a);
            Ctx.Parties.Add(created);
            return; // wait for a second clique mate before confirming PartyId
        }
        Party? party = Ctx.Parties.Find(p => p.Id == partyId);
        if (party is null)
            return;
        party.Members.Add(a);
        a.Social.Party = party.Id;
        a.Social.ClanTag = party.ClanTag;
        if (party.Members.Count == 2)
        {
            party.Members[0].Social.Party = party.Id;
            party.Members[0].Social.ClanTag = party.ClanTag;
            RecordAgent(party.Members[0]);
        }
    }

    /// <summary>Who the bot would obey on the squad layer: a lone wolf takes no orders. Its objective behaviour is unchanged.</summary>
    internal float ObeyOrder(Agent a) => a.Social.LoneWolf ? 0f : a.P.Obedience;

    /// <summary>The party's living members' mean position, or null when nobody is out there.</summary>
    internal Vector2? PartyCentroid(Agent a)
    {
        if (a.Social.Party < 0)
            return null;
        Vector2 sum = default;
        int count = 0;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Social.Party != a.Social.Party || m.Team != a.Team || !m.Alive || m.EntityIndex < 0)
                continue;
            sum += PositionOf(m.EntityIndex);
            count++;
        }
        return count > 0 ? sum / count : null;
    }

    /// <summary>A party mate in a fight right now, nearest first — the callout's source. O(4): the party is 2–4.</summary>
    internal Agent? NearestPartyMate(Agent a, Vector2 position)
    {
        if (a.Social.Party < 0)
            return null;
        Agent? best = null;
        float bestDistance = float.MaxValue;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Social.Party != a.Social.Party || m.Team != a.Team || !m.Alive || m.EntityIndex < 0)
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
        if (a.Social.LoneWolf)
            return false;

        int bestIdx = -1;
        float bestPull = 0f;
        float bestDistSq = float.MaxValue;

        if (a.Social.Party >= 0 && NearestPartyMate(a, position) is { } pm)
        {
            bestIdx = pm.EntityIndex;
            bestPull = 1f;
            bestDistSq = Vector2.DistanceSquared(PositionOf(pm.EntityIndex), position);
        }

        for (int e = 0; e < a.Social.EdgeCount; e++)
        {
            ref RelationEdge edge = ref a.Social.Edges[e];
            if ((edge.Friend < 0.50f && edge.Respect < 0.35f) || !_entityIndex.TryGetValue(edge.Entity, out int ei))
                continue;
            ref EntityRecord rec = ref _entities[ei];
            if (Ctx.EntitySeenTick[ei] != _tick || (rec.Flags & EntityFlags.Alive) == 0 || rec.Team != a.Team || ei == a.EntityIndex)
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
            if (edge.Friend < friendMin && d2 > Scaled(35f) * Scaled(35f))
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
            int s = _agents[_agentOfEntity[bestIdx]].Objectives.Site;
            if ((uint)s < (uint)_sites.Length)
                buddySite = s;
        }
        else if (_sites.Length > 0)
        {
            float nearSiteD2 = Scaled(25f) * Scaled(25f);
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

    internal Vector2 PartyDrift(Agent a, Vector2 position)
    {
        if (a.Social.LoneWolf || !StrongBuddyPos(a, position, out Vector2 buddyPos, out float pull, out _))
            return default;
        Vector2 to = buddyPos - position;
        float distance = to.Length();
        if (distance <= PartyDriftNear || distance >= PartyDriftFar)
            return default;
        float ramp = Math.Clamp((distance - PartyDriftNear) / (PartyDriftFar - PartyDriftNear), 0f, 1f);
        return to / distance * (PartyDriftLean * pull * ramp);
    }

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
            Agent? a = (uint)slot < (uint)Ctx.AgentBySlot.Length ? Ctx.AgentBySlot[slot] : null;
            return a is null ? (-1, false, null) : (a.Social.Party, a.Social.LoneWolf, a.Social.ClanTag);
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
                parties[a.Slot] = a.Social.Party;
                lone[a.Slot] = a.Social.LoneWolf;
                tags[a.Slot] = a.Social.ClanTag;
            }
            return new WorldParties(parties, lone, tags);
        }
    }
}
