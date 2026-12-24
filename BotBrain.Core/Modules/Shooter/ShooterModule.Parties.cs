using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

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
/// (ShooterModule.Objectives.cs), so the same seed seats the same parties; the
/// draw rides the seat order, as <c>AssignSquad</c> already does.
/// Persona is never written: membership lives on the agent (who the bot
/// IS for the match, so <c>ResetForSpawn</c> clears none of it), and the
/// temperament ties (lone wolf from low Obedience) read the drawn
/// persona only.</para>
/// <para>This is also the substrate for the later relationship web
/// (recording block kind 11): <see cref="Agent.SocialState.Party"/> is exposed on the
/// agent and in the recording's agent block, and the vengeance event
/// (<see cref="ShooterModule.CallTheParty"/>) is one method the relationship web hangs its
/// friendship events on (MindSystem.Relations.cs: a strong non-party
/// friend of the victim avenges too, and the hunt's want scales with the
/// friendship).</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>
    /// The roam point nearest where the company is, that this bot can walk
    /// to and did not just leave: the outright pick a party mate's fight or
    /// the party's centroid sends a member to. Same shape as the squad
    /// order's outright pick, so arrivals spread by the SpaceKeep band and
    /// personal space — company means near, not on top.
    /// </summary>
    private int NearestRoamPoint(Vector2 at, Vector3 feet, int previous, int team)
    {
        if (!Nav.EnsureRoamFields())
            return -1;
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < _roamPoints.Length; i++)
        {
            if (i == previous)
                continue;
            float d = Nav.RoamFlow(team)[i].DistanceFrom(feet);
            if (float.IsInfinity(d) || d <= Scaled(12f))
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
    /// grudge pending keeps that instead. (MindSystem.Relations.cs)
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
            bool mate = m.Social.Party >= 0 && m.Social.Party == victim.Social.Party;
            float friend = m.Mind.EdgeOf(victimEntity, RelationKind.Friend);
            float chance = mate
                ? Math.Clamp(m.Mind.Grudge + AvengeBonus + AvengeBoldness * m.Mind.BoldnessTrait, 0f, 0.95f)
                : friend < AvengeFriendFloor ? 0f : Math.Clamp(AvengeFriendWeight * friend, 0f, 0.95f);
            // Party mates roll on _partyRng so paired no-party controls keep
            // each agent's SimRng synchronized; friends roll on m.SimRng.
            ref Rng draws = ref (mate ? ref Ctx.PartyRng : ref m.SimRng);
            if (chance <= 0 || draws.NextFloat() >= chance)
                continue;
            // Avenging a death bonds the avenger to the fallen — both
            // directions: the dead one's edge is the match's memory too.
            Mind.Relate(m, victimEntity, AvengeBond, 0, 0, default, 0);
            Mind.Relate(victim, m.EntityId, AvengeBond, 0, 0, default, 0);
            m.Social.VengeanceEntity = victimEntity;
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
            else if (!m.Social.RevengePending && !m.Social.VengeancePending)
            {
                m.Social.VengeancePending = true;
                m.Social.VengeancePoint = at + new Vector2(draws.Gaussian(), draws.Gaussian()) * AvengeScatter;
                m.Social.VengeanceZ = z;
            }
        }
    }

    /// <summary>The squad's ordered zone's centre, for tests and tools; null before the first order.</summary>
    internal Vector2? OrderedZoneOf(Agent a) =>
        (uint)a.Social.Squad < (uint)_squads.Count && _squads[a.Social.Squad].Zone >= 0 ? _zones[_squads[a.Social.Squad].Zone].Position : null;

    /// <summary>The squad's ordered zone's index, for tests and tools; -1 before the first order.</summary>
    internal int OrderedZoneIndexOf(Agent a) =>
        (uint)a.Social.Squad < (uint)_squads.Count ? _squads[a.Social.Squad].Zone : -1;

    /// <summary>A lone wolf's own roam picks weigh points that would put it this close to a living teammate at AntiCompanyWeight [guess].</summary>
    internal const float AntiCompanyWeight = 0.35f;
    internal float AntiCompanyReach => Scaled(22f);
    /// <summary>How near a party's members all must be to the anchor before the party moves on, metres, and how long it lingers once it has [guess].</summary>
    private float PartyGatheredReach => Scaled(25f);
    private float PartyDwell => Ctx.ByLife(40f);
    /// <summary>How long an anchor may stand before the party moves on without having gathered, seconds [guess].</summary>
    internal float PartyAnchorAge => Ctx.ByLife(120f);
    /// <summary>A fighting mate is a callout only from this near — a distant fight is the squad's business, not the party's [guess].</summary>
    internal float PartyCalloutReach => Scaled(70f);
    /// <summary>The ambient company pull on a party member's own roam picks, and the pull of a mate's fight (a callout) [guess].</summary>
    internal const float PartyCalloutExtra = 0.2f;
    /// <summary>How often a party member's roam pick keeps loose company with the party (the rest: the squad order and its own habits) [guess; raised from 0.55: picks are rare (one a leg), so the roll must carry most of them].</summary>
    internal const float PartyFollowChance = 0.85f;
    /// <summary>Avenging: higher want than the plain revenge chance (the victim's own Grudge), scaled by Boldness [guess].</summary>
    internal const float AvengeBonus = 0.3f, AvengeBoldness = 0.1f;
    /// <summary>How far a vengeance hunt's target scatters from where the killer stood [guess: as the plain revenge's 4 m].</summary>
    internal const float AvengeScatter = 4f;
    /// <summary>How far off a hunt destination leans toward the party's centroid (Gunfire hunts only; revenge and vengeance are personal) [guess].</summary>
    internal const float PartyHuntBias = 0.15f;
    /// <summary>How long a respawned member keeps its regroup offer open on its opening roam picks, seconds [guess].</summary>
    internal float PartyRegroupWindow => Ctx.ByLife(60f);

    /// <summary>
    /// Whether every living member of the party stands within PartyGatheredReach
    /// of its anchor — the party has met up. O(4) flow lookups on the
    /// picking member's cadence, never per tick. The party lingers
    /// PartyDwell past the gathering before its anchor is drawn anew.
    /// </summary>
    internal bool PartyGathered(Party party, int anchor)
    {
        foreach (Agent m in _agents)
        {
            if (m.Social.Party != party.Id || m.Team != party.Team || !m.Alive || m.EntityIndex < 0)
                continue;
            float d = Nav.RoamFlow(party.Team)[anchor].DistanceFrom(Feet(m));
            if (float.IsInfinity(d) || d > PartyGatheredReach)
                return false;
        }
        if (party.GatheredAt == 0)
            party.GatheredAt = _now;
        return _now - party.GatheredAt >= PartyDwell;
    }
}
