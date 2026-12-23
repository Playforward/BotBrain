using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Where agents go when nothing is in front of them: roaming toward the fight
/// rather than to the edges of the map, and hunting a place an enemy is
/// believed to be (the one who killed them, gunfire heard in the distance),
/// head on or round the side.
/// </summary>
public sealed partial class World
{
    /// <summary>A place a team knows an enemy was: seen there, shot from there, or killed a teammate from there.</summary>
    private struct Contact
    {
        public byte Team;
        public Vector2 Position;
        /// <summary>The height of the floor there; NaN when nobody said.</summary>
        public float Z;
        public double At;
        /// <summary>K3/N4: how many reports of enemy gunfire this place holds (the minimap); 0 for a place only seen.</summary>
        public float Fire;
    }

    /// <summary>For one team, how each roam point lies between its spawns and the enemy's.</summary>
    private sealed class RoamLayout(int count)
    {
        /// <summary>1 on the shortest way between the two sides, falling toward 0 the further out of the way.</summary>
        public readonly float[] Route = new float[count];
        /// <summary>0 at the team's own spawns, 1 at the enemy's.</summary>
        public readonly float[] Front = new float[count];
    }

    private const int MaxContacts = 48;
    /// <summary>Contacts this close together are one place.</summary>
    private const float ContactMerge = 15f;
    /// <summary>How far a contact's pull reaches around it, metres.</summary>
    private float ContactReach => Scaled(35f);
    /// <summary>How fast a contact goes cold (seconds to fall to a third), and when it is dropped.</summary>
    private float ContactFade => ByLife(25f);
    private float ContactLife => ByLife(60f);
    /// <summary>How far out of the way a point may be before it stops being worth roaming to: 0.25 = a quarter longer than the direct way.</summary>
    private const float RouteSpread = 0.25f;
    private const float FrontSpread = 0.22f;
    /// <summary>Gunfire carries further than the hearing that makes a bot turn round (HearRange): far enough to go and look.</summary>
    private float FarHearRange => Scaled(160f);
    /// <summary>Hunts further than this go by the roam points' route fields first, then a route search for the last stretch. How far a search is worth its cost, the same on any map.</summary>
    private const float HuntSearchRange = 50f;

    private readonly List<Contact> _contacts = [];
    private readonly Dictionary<byte, RoamLayout> _roamLayouts = [];
    private bool _contactsChanged;

    /// <summary>The map's interest points, each with a route field, built the first time anyone needs them.</summary>
    private bool EnsureRoamFields()
    {
        if (_roamFlow is not null)
            return _roamFlow.Length > 0;
        long start = Stopwatch.GetTimestamp();
        // Not inside a one-way pocket (GridMap.InOneWayPocket): every route leads in and none out (2026-12-14).
        _roamPoints = [.. _map.PointsOf(MapPointKind.Interest).Where(p => !_map.InOneWayPocket(p.Position))];
        // One field per core: each a walk over the whole map, each into its own slot.
        FlowField[] roamFlow = new FlowField[_roamPoints.Length];
        NavOverlaySnapshot? snap = NavOverlay;
        Parallel.For(0, roamFlow.Length, i => roamFlow[i] = _map.BuildFlowField(_map.PointAt(_roamPoints[i]), snap));
        _roamFlow = roamFlow;
        BuildSideRoams();
        Stats.FlowFieldMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return _roamFlow.Length > 0;
    }

    /// <summary>
    /// Works out, once per team, how far each roam point is out of the way
    /// between its spawns and the enemy's, and how far forward it is. Uses the
    /// walking distances the roam points' route fields already hold, so it
    /// costs no new searches. A map without spawns of both sides gets every
    /// point weighted alike.
    /// </summary>
    private RoamLayout LayoutFor(byte team)
    {
        if (_roamLayouts.TryGetValue(team, out RoamLayout? layout))
            return layout;
        int n = _roamPoints.Length;
        layout = new RoamLayout(n);
        List<Vector3> own = [], enemy = [];
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            if (p.Team == team)
                own.Add(_map.PointAt(p));
            else if (_hostile[team * 256 + p.Team])
                enemy.Add(_map.PointAt(p));
        }
        float[] toOwn = new float[n], toEnemy = new float[n];
        float shortest = float.PositiveInfinity;
        for (int i = 0; i < n; i++)
        {
            toOwn[i] = MeanDistance(RoamFlow(team)[i], own);
            toEnemy[i] = MeanDistance(_roamFlow![i], enemy);
            shortest = MathF.Min(shortest, toOwn[i] + toEnemy[i]);
        }
        for (int i = 0; i < n; i++)
        {
            float sum = toOwn[i] + toEnemy[i];
            if (float.IsInfinity(shortest))
            {
                layout.Route[i] = 1;
                layout.Front[i] = 0.5f;
            }
            else if (float.IsInfinity(sum))
            {
                // Cannot be walked to from one side or the other.
                layout.Route[i] = 0.02f;
                layout.Front[i] = 0.5f;
            }
            else
            {
                float detour = (sum / shortest - 1f) / RouteSpread;
                layout.Route[i] = MathF.Max(0.02f, MathF.Exp(-detour * detour));
                layout.Front[i] = toOwn[i] / MathF.Max(1f, sum);
            }
        }
        _roamLayouts[team] = layout;
        return layout;
    }

    private static float MeanDistance(FlowField field, List<Vector3> from)
    {
        float sum = 0;
        int count = 0;
        foreach (Vector3 p in from)
        {
            float d = field.DistanceFrom(p);
            if (float.IsInfinity(d))
                continue;
            sum += d;
            count++;
        }
        return count == 0 ? float.PositiveInfinity : sum / count;
    }

    /// <summary>How much the team's recent contacts pull toward a place: 0 for nothing known, up to 2.</summary>
    private float HeatAt(byte team, Vector2 position, float z = float.NaN)
    {
        float heat = 0;
        foreach (Contact c in _contacts)
        {
            if (c.Team != team)
                continue;
            float age = (float)(_now - c.At);
            float d2 = ApartSquared(c.Position, c.Z, position, z);
            heat += MathF.Exp(-age / ContactFade - d2 / (ContactReach * ContactReach));
        }
        return MathF.Min(heat, 2f);
    }

    /// <summary>
    /// Whether the team believes an enemy has lately been near a place:
    /// a fresh contact within reach, metres. Players are careful where the
    /// fight has lately been (World.Skills.cs Travel jogs there, not sprints).
    /// </summary>
    private bool ContactNear(byte team, Vector2 position, float reach, float z = float.NaN)
    {
        foreach (Contact c in _contacts)
        {
            if (c.Team != team || _now - c.At > ContactFade)
                continue;
            if (ApartSquared(c.Position, c.Z, position, z) < reach * reach)
                return true;
        }
        return false;
    }

    /// <summary>How far a team member who likes the given front line wants to roam to a point.</summary>
    private float RoamScore(byte team, int point, float frontLine)
    {
        RoamLayout layout = LayoutFor(team);
        float f = (layout.Front[point] - frontLine) / FrontSpread;
        return layout.Route[point] * (0.15f + 0.85f * MathF.Exp(-f * f)) * (1f + 4f * HeatAt(team, _roamPoints[point].Position, RoamZ(point)));
    }

    /// <summary>
    /// A per-life execution-noise multiplier for one roam point: the same
    /// draw every time within the life, different across lives and points,
    /// so two lives of the same bot leave the spawn on different bearings.
    /// </summary>
    private static float LifeLaneNoise(ulong seed, int point, float sigma)
    {
        Rng r = new(seed ^ (ulong)(point + 1) * 0x9E3779B97F4A7C15UL);
        return MathF.Exp(sigma * r.Gaussian());
    }

    /// <summary>
    /// A roam point drawn by weight: on the way between the two sides, near the
    /// chosen front line, and above all near where the team last met the enemy.
    /// Points it cannot walk to, is standing at, or has just left are skipped.
    /// A bot's own draw adds (a) a persistent per-point lane bias (the habit
    /// half of lane diversity), (b) a per-life noise multiplier (the execution
    /// half), and (c) a shortest-vs-least-turns tilt when it picks for itself.
    /// Zero seed/sigma means none of that (the squad's own draws).
    /// </summary>
    internal int ChooseRoamPoint(byte team, float frontLine, ref Rng rng, Vector3? from, int exclude,
        ulong noiseSeed = 0, float noiseSigma = 0, ulong personaSeed = 0, float laneSigma = 0,
        Vector2? heading = null, float tilt = 0, int favourite = -1, bool[]? highGround = null,
        float oddRoutes = 0, bool boredPush = false, Agent? memory = null, bool antiCompany = false)
    {
        int n = _roamPoints.Length;
        Span<float> weight = n <= 128 ? stackalloc float[n] : new float[n];
        float total = 0;
        for (int i = 0; i < n; i++)
        {
            weight[i] = 0;
            if (i == exclude)
                continue;
            float flowDistance = float.PositiveInfinity;
            if (from is { } position)
            {
                flowDistance = RoamFlow(team)[i].DistanceFrom(position);
                if (float.IsInfinity(flowDistance) || flowDistance <= Scaled(12f))
                    continue;
            }
            weight[i] = RoamScore(team, i, frontLine);
            // Wanderer signature (item E, 2026-11-18): odd routes —
            // the heat pull mostly off (it goes where the fight is not) and
            // a mild bonus for points out of the way of the direct line
            // between the sides. Weights only; no new draws. : the
            // factor scales with the weight now (wanderer 1.0 — unchanged;
            // a lone wolf's 0.5 takes half of both), so the mild wolf keeps
            // the mild version.
            if (oddRoutes > 0)
            {
                float heat = HeatAt(team, _roamPoints[i].Position, RoamZ(i));
                weight[i] *= (1f + 0.5f * heat * oddRoutes) / (1f + 4f * heat)
                    * (1f + oddRoutes * 1.2f * (1f - LayoutFor(team).Route[i]));
            }
            // Boredom (World.Moods.cs): the one riskier pick is a restricted
            // choice, not a nudge — toward the last place the team knew
            // action (within reach of it), or, the memory gone stale, an odd
            // far leg. Everything else is off the table for this pick.
            if (boredPush)
            {
                double since = _now - _lastFightAt[team];
                if (since > 0 && since < ByMatch(180f))
                {
                    if (Vector2.DistanceSquared(_roamPoints[i].Position, _lastFight[team]) > Scaled(BoredPushReach) * Scaled(BoredPushReach))
                    {
                        weight[i] = 0;
                        continue;
                    }
                }
                else if (flowDistance < Scaled(BoredFarLeg))
                {
                    weight[i] = 0;
                    continue;
                }
            }
            // Lane habits apply only to points that are genuinely on a way
            // between the sides: the empty rim stays empty a design rule
            // however much a bot fancies it.
            if ((laneSigma > 0 || noiseSigma > 0) && LayoutFor(team).Route[i] >= 0.1f)
            {
                if (laneSigma > 0)
                    weight[i] *= Persona.Affinity(personaSeed, i, laneSigma);
                if (noiseSigma > 0)
                    weight[i] *= LifeLaneNoise(noiseSeed, i, noiseSigma);
            }
            if (heading is { } hd)
            {
                // Shortest-tilt bots prefer what is near; least-turns bots
                // prefer what lies ahead of where they already face.
                Vector2 fromFlat = new(from!.Value.X, from!.Value.Y);
                Vector2 to = _roamPoints[i].Position - fromFlat;
                float forward = to.LengthSquared() > 1f
                    ? Vector2.Dot(to / to.Length(), hd) : 0f;
                float byDistance = MathF.Exp(-flowDistance / Scaled(70f));
                float byTurns = 0.3f + 0.7f * MathF.Max(0f, forward);
                weight[i] *= (1f - tilt) * byDistance + tilt * byTurns;
            }
            // Signature quirks, straight into the weighting — no
            // new draws, so the bot's stream is untouched:
            // favourite_spot: the one point it fixed is where it goes
            // whatever its front-line habit says — its weight is worked out
            // with the front term satisfied (the fight heat inside still
            // applies), times the quirk's pull. A plain multiplier lost to
            // the front term's own ×6.7 spread in the sandbox.
            if (i == favourite)
                weight[i] = RoamScore(team, i, LayoutFor(team).Front[i]) * FavouriteWeight;
            // high_ground: points that stand well above their surroundings.
            if (highGround is not null && highGround[i])
                weight[i] *= HighGroundWeight;
            // Memory within the match (World.Memory.cs): the bot's
            // own death spots and earned good places tilt the same weights —
            // a timid bot detours where it died, a bold one contests it, and
            // a place that went well pulls. The squad's own picks carry no
            // memory: this is one player's history.
            // The relationship web (World.Relations.cs) rides the
            // same parameter: a timid bot's picks also detour the nemesis's
            // last-known position (the factor is 1 for everyone else).
            if (memory is not null)
            {
                if (memory.DeathNoteCount > 0 || memory.GoodNoteCount > 0)
                    {
                        // K3: a rookie learns nothing from where it died, and is drawn back to it a little (the
                        // exponent is 1 at Savvy 0.8) [guess]. Only the avoidance half (factor under 1): the
                        // good places a bot has earned stay as they were.
                        float memoryFactor = MemoryFactor(memory, _roamPoints[i].Position);
                        weight[i] *= memoryFactor < 1f && !_k3Off ? MathF.Pow(memoryFactor, 1.6f * memory.P.Savvy - 0.3f) : memoryFactor;
                    }
                weight[i] *= NemesisFactor(memory, _roamPoints[i].Position);
                weight[i] *= FireHeatFactor(memory, _roamPoints[i].Position); // K3/N4: veterans stay out of heavy fire, rookies run toward the noise
            }
            // Lone wolves (World.Parties.cs) avoid groups: a point
            // that would put the wolf within AntiCompanyReach of a living
            // teammate weighs AntiCompanyWeight. Weights only; no new draws.
            // (memory is the picking agent on the wolf's own picks.)
            if (antiCompany)
            {
                foreach (Agent other in _agents)
                {
                    if (other == memory || !other.Alive || other.EntityIndex < 0 || other.Team != team)
                        continue;
                    if (Vector2.DistanceSquared(_roamPoints[i].Position, PositionOf(other.EntityIndex))
                        < AntiCompanyReach * AntiCompanyReach)
                    {
                        weight[i] *= AntiCompanyWeight;
                        break;
                    }
                }
            }
            total += weight[i];
        }
        if (total <= 0)
            return -1;
        float pick = rng.NextFloat() * total;
        for (int i = 0; i < n; i++)
        {
            pick -= weight[i];
            if (pick <= 0 && weight[i] > 0)
                return i;
        }
        return n - 1;
    }

    /// <summary>
    /// Chooses where a roaming agent heads next: its squad's point, unless it
    /// is going its own way or has just been there, and never somewhere it
    /// cannot walk to or is already standing. Two quirks land here
    /// favourite_spot records the point it picked on its first
    /// eligible life and pulls later lives back to it; follows_mate puts most
    /// of its own picks 8–15 m off the nearest living teammate.
    /// </summary>
    private void PickRoamTarget(Agent a, Vector2 position, bool own, Vector2? heading = null)
    {
        Squad squad = _squads[a.Squad];
        int previous = a.RoamTarget, pick = -1;
        Vector3 feet = new(position, _entities[a.EntityIndex].Z);
        // Where its friend is headed (World.Company.cs). There first: it hangs about until they move on.
        if (CompanyLead(a) is { Goal: Goal.Roam, RoamTarget: >= 0 } friend && !float.IsInfinity(RoamFlow(a.Team)[friend.RoamTarget].DistanceFrom(feet)))
        {
            pick = friend.RoamTarget;
            a.RegroupUntil = 0; // regrouping is what this is
            if (own && pick == previous)
                a.RoamPauseUntil = Math.Max(a.RoamPauseUntil, _now + 2);
        }
        // Regroup after death (World.Parties.cs): the opening roam
        // pick of a member that respawned with living mates heads to the
        // party's standing anchor (when one is live and walkable) or the
        // living centroid. An opening pick only — own:false, Decide's —
        // never an arrival or a gazer pick; an objective order or a believed
        // enemy never reaches here (they win in Decide first). A pick that
        // finds nothing walkable leaves the offer standing until the window
        // runs out.
        if (pick < 0 && !own && a.Party >= 0 && !a.LoneWolf && _now < a.RegroupUntil)
        {
            Party? mine = _parties.Find(p => p.Id == a.Party);
            Vector2? target = mine is not null && mine.RoamTarget >= 0
                && (uint)mine.RoamTarget < (uint)_roamPoints.Length
                && !float.IsInfinity(RoamFlow(a.Team)[mine.RoamTarget].DistanceFrom(feet))
                ? _roamPoints[mine.RoamTarget].Position : PartyCentroid(a);
            int regroup = target is { } at ? NearestRoamPoint(at, feet, previous, a.Team) : -1;
            if (regroup >= 0)
            {
                pick = regroup;
                a.RegroupUntil = 0; // spent on this one pick, like the boredom spend
            }
        }
        // favourite_spot (repaired 2026-11-18): the fixed point
        // wins outright when the bot picks for itself, and half the time even
        // against the squad's roam point on a no-zone map — "the guy who
        // drifts back to his spot". It never overrides a zone order: a bot
        // sent to a zone goes there (this quirk shows on the wandering maps;
        // overriding those detoured an ordered bot in the corner fixture).
        // The weighted pull (×6; ×4 and ×8 lost too) could not beat the lane
        // habits' spread in the wild (carriers revisited their busiest cell
        // no more than anyone else), and the squad's roam orders — which on
        // a no-zone map keep coming every 40–90 s — swallowed what was left;
        // the no-zone pull is 0.7 (measured: 0.5 left the carriers' revisits
        // inside the controls' range, ~8 vs ~8, because the lane habits
        // already concentrate the controls on their own cells).
        // The per-life draw is QuirkRng's, never the main stream's.
        // The regroup above stands in front of it: the party is who the bot
        // came back for.
        if (pick < 0 && a.P.Has("favourite_spot") && a.FavouriteRoam >= 0 && a.FavouriteRoam != previous
            && (own || _zones.Length == 0)
            && a.SimRng.NextFloat() < (own ? 0.85f : 0.7f))
        {
            float d = RoamFlow(a.Team)[a.FavouriteRoam].DistanceFrom(feet);
            if (!float.IsInfinity(d) && d > Scaled(12f))
                pick = a.FavouriteRoam;
        }
        // Parties (World.Parties.cs), in front of the squad order:
        // a mate in a fight is a callout — it wins its pick a little more
        // often than a squad order does (Obedience + PartyCalloutExtra) —
        // and otherwise the member keeps loose company with the party on
        // PartyFollowChance of its picks, heading for where its nearest
        // living party mate is headed (its roam target), or to where it is,
        // the way a squad order picks the squad's point for its members —
        // an outright pick, the shape that measurably bunches a squad. The
        // rolls cap both, so a member still fights its own fight and takes
        // its own quirks: favourite_spot above wins outright first, and a
        // roll the bot loses leaves the squad order and its own habits
        // standing. Arrivals at one point still spread — the SpaceKeep band
        // and personal space stand (company means near, not on top). The
        // draws use the world's own _partyRng, never an agent stream that
        // paired controls keep synchronized.
        Agent? partyMate = a.Party >= 0 ? NearestPartyMate(a, position) : null;
        if (pick < 0 && partyMate is not null && partyMate.Goal == Goal.Engage
            && Vector2.DistanceSquared(position, PositionOf(partyMate.EntityIndex)) < PartyCalloutReach * PartyCalloutReach
            && _partyRng.NextFloat() < Math.Clamp(a.P.Obedience + PartyCalloutExtra, 0f, 0.9f))
        { pick = NearestRoamPoint(PositionOf(partyMate.EntityIndex), feet, previous, a.Team); }
        else if (pick < 0 && a.Party >= 0 && _partyRng.NextFloat() < PartyFollowChance)
        {
            // The party's own roam point, drawn the way a squad's is (world
            // stream, no origin): the shared anchor the members keep loose
            // company on. It is replaced every 40–90 s, when the whole
            // party has gathered at it and lingered — or the moment a mate
            // is fighting far from it: the anchor rides to the fight.
            // A member still takes its own quirks on the picks the roll
            // refuses, and the squad order below stands for the rest.
            // (tried re-hopping the anchor to the living centroid
            // whenever the company drifted more than PartyGatheredReach off
            // it; measured on the paired 32-bot fixture, it pulled members
            // out of the squad company around them — nearest-teammate
            // median and close share both flipped against the dissolved
            // control — so it was dropped: the members' own drift and the
            // regroup do the gathering.)
            Party? party = _parties.Find(p => p.Id == a.Party);
            if (party is not null && (party.RoamTarget < 0
                || (uint)party.RoamTarget < (uint)_roamPoints.Length
                && !float.IsInfinity(RoamFlow(a.Team)[party.RoamTarget].DistanceFrom(feet))
                && (PartyGathered(party, party.RoamTarget)
                    // The party wanders as one: the anchor stands until the
                    // whole living party has gathered at it and lingered —
                    // not on a timer, which expired mid-travel and had the
                    // members chasing a moving point (measured: the pairwise
                    // probe never converged). The age cap bounds the wait
                    // when a member is dead or stuck elsewhere.
                    || _now - party.RoamSince > PartyAnchorAge)))
            {
                // The whole party has gathered at its anchor and lingered,
                // or a mate is fighting far from it: the anchor is drawn
                // anew — to the fight, when there is one — and everyone
                // heads there together (a party wanders as one, loosely).
                bool fight = partyMate is { } mate && mate.Goal == Goal.Engage;
                // The next anchor is a short hop from the last one (the tilt
                // term weights points by walking distance from it), so the
                // party drifts as a group instead of strung out across a
                // whole new leg; a fight pulls it there outright.
                Vector2 hop = (uint)party.RoamTarget < (uint)_roamPoints.Length
                    ? _roamPoints[party.RoamTarget].Position : position;
                int pick2 = fight
                    ? NearestRoamPoint(PositionOf(partyMate!.EntityIndex), feet, party.RoamTarget, a.Team)
                    : ChooseRoamPoint(a.Team, 0.5f, ref _partyRng, new Vector3(hop, _entities[a.EntityIndex].Z),
                        party.RoamTarget, heading: Vector2.UnitX, tilt: 1f);
                party.RoamTarget = pick2 >= 0 ? pick2 : _partyRng.NextInt(_roamPoints.Length);
                party.RoamSince = _now;
                party.GatheredAt = 0;
            }
            if (party is null || party.RoamTarget < 0
                || float.IsInfinity(RoamFlow(a.Team)[party.RoamTarget].DistanceFrom(feet)))
            {
                // No anchor to take (nobody left to hold it, or it cannot be
                // walked to): hang near the nearest mate.
                pick = NearestRoamPoint(partyMate is null ? position : PositionOf(partyMate.EntityIndex), feet, previous, a.Team);
            }
            else
            {
                // The anchor itself, even when the member already stands on
                // it: the party has met up there, and it stays until the
                // party moves on (the gathered dwell, or the timer). Without
                // this, a member at the anchor was handed the second-nearest
                // point and wandered off, and the mates kept missing each
                // other (measured in the pairwise probe: 20–60 m apart).
                pick = party.RoamTarget;
            }
        }
        if (pick < 0 && a.Party < 0 && !a.LoneWolf
            && StrongBuddyPos(a, position, out Vector2 friendPos, out float friendPull, out _)
            && friendPull >= 0.65f && Vector2.Distance(position, friendPos) <= Scaled(55f)
            && a.SimRng.NextFloat() < 0.50f * PaceT.Herd)
        {
            pick = NearestRoamPoint(friendPos, feet, previous, a.Team);
        }
        if (pick < 0 && !own && squad.RoamTarget >= 0 && squad.RoamTarget != previous && a.SimRng.NextFloat() < ObeyOrder(a) * PaceT.Herd
            && a.Mood != Mood.Bored) // bored (World.Moods.cs): the one push is the bot's own; the squad's stale order sits this pick out
        {
            float distance = RoamFlow(a.Team)[squad.RoamTarget].DistanceFrom(feet);
            if (!float.IsInfinity(distance) && distance > Scaled(12f))
                pick = squad.RoamTarget;
        }
        if (pick < 0)
        {
            // This bot's own habits: persistent lane weights, this life's
            // execution noise, and its shortest-vs-least-turns tilt.
            Vector2 face = heading ?? (a.EntityIndex >= 0
                ? new Vector2(MathF.Cos(_entities[a.EntityIndex].Yaw), MathF.Sin(_entities[a.EntityIndex].Yaw))
                : Vector2.UnitX);
            // follows_mate: with no objective order (objective
            // roles are exempt — a defender still defends) and no fight, most
            // of its roam picks land 8–15 m off the nearest living teammate
            // instead of the usual weighted pick; personal space is untouched
            // (never closer than the offset puts it). Per-life draws from
            // LifeRng, never Rng.
            if (a.P.Has("follows_mate") && a.Role is Role.None or Role.Seeker
                && a.SimRng.NextFloat() < 0.6f)
            {
                int mate = NearestLivingMate(a, position);
                if (mate >= 0)
                {
                    float angle = a.SimRng.Range(0f, 2 * MathF.PI);
                    float distance = a.SimRng.Range(8f, 15f);
                    Vector2 spot = PositionOf(mate)
                        + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * distance;
                    int nearest = -1;
                    float best = float.MaxValue;
                    for (int i = 0; i < _roamPoints.Length; i++)
                    {
                        if (i == previous)
                            continue;
                        float d = RoamFlow(a.Team)[i].DistanceFrom(feet);
                        if (float.IsInfinity(d) || d <= Scaled(12f))
                            continue;
                        float off = Vector2.DistanceSquared(_roamPoints[i].Position, spot);
                        if (off < best)
                        {
                            best = off;
                            nearest = i;
                        }
                    }
                    if (nearest >= 0)
                        pick = nearest;
                }
            }
            if (pick < 0)
            {
                pick = ChooseRoamPoint(a.Team, a.P.FrontLine, ref a.SimRng, feet, previous,
                    a.LifeNoiseSeed, a.LifeNoiseSigma, a.P.Seed, a.P.LaneSigma, face, a.P.RouteTilt,
                    a.P.Has("favourite_spot") ? a.FavouriteRoam : -1,
                    a.P.Has("high_ground") ? RoamPerched() : null,
                    // Lone wolves take odd routes too: a mild
                    // curiosity-style odd-point weight, under the wanderer
                    // style's full one.
                    MathF.Max(a.LoneWolf ? 0.5f : 0f, a.P.Archetype == PlayArchetype.Flanker ? 1f : 0f),
                    boredPush: a.Mood == Mood.Bored,
                    memory: a,
                    antiCompany: a.LoneWolf);
                // Somewhere no teammate is already going, where the game wants a side spread out.
                for (int again = 0; PaceT.SpreadM > 0 && pick >= 0 && again < 3 && TakenByMate(a, pick); again++)
                {
                    int other = ChooseRoamPoint(a.Team, a.P.FrontLine, ref a.SimRng, feet, pick, a.LifeNoiseSeed + (ulong)again + 1, 1f, a.P.Seed, a.P.LaneSigma, face, a.P.RouteTilt);
                    if (other >= 0)
                        pick = other;
                }
            }
            // favourite_spot: on the first life with a pick of its
            // own, that point is the bot's favourite for the rest of the
            // match — every own pick afterwards (this life and later ones)
            // leans back to it.
            if (pick >= 0 && a.P.Has("favourite_spot") && a.FavouriteRoam < 0)
                a.FavouriteRoam = pick;
        }
        if (pick < 0)
            pick = a.SimRng.NextInt(_roamPoints.Length);
        a.RoamTarget = pick;
        // Boredom spends itself in this one pick (World.Moods.cs): the pull
        // above was the spend, whether or not it won against the squad's
        // order or the bot's other habits.
        if (a.Mood == Mood.Bored && pick >= 0)
            SetMood(a, Mood.Steady, "spent it on one push");
        a.Flow = RoamFlow(a.Team)[pick];
        a.HasSteer = false;
    }

    /// <summary>Whether a living teammate roams to a place near this one already (PaceTuning.SpreadM).</summary>
    private bool TakenByMate(Agent a, int point)
    {
        foreach (Agent m in _agents)
        {
            if (m != a && m.Team == a.Team && m.Alive && m.Goal == Goal.Roam && (uint)m.RoamTarget < (uint)_roamPoints.Length
                && Vector2.DistanceSquared(_roamPoints[m.RoamTarget].Position, _roamPoints[point].Position) < PaceT.SpreadM * PaceT.SpreadM)
                return true;
        }
        return false;
    }

    /// <summary>The nearest living teammate of one team (follows_mate), or -1.</summary>
    private int NearestLivingMate(Agent a, Vector2 position)
    {
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent other = _agents[i];
            if (other == a || !other.Alive || other.EntityIndex < 0 || other.Team != a.Team)
                continue;
            float d = Vector2.DistanceSquared(PositionOf(other.EntityIndex), position);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = other.EntityIndex;
            }
        }
        return best;
    }

    /// <summary>Whether the squad's point has gone cold while the team is fighting somewhere else.</summary>
    private bool FightMovedAway(Squad s)
    {
        if (_now < s.RoamSince + 8)
            return false;
        float here = HeatAt(s.Team, _roamPoints[s.RoamTarget].Position, RoamZ(s.RoamTarget)), best = 0;
        for (int i = 0; i < _roamPoints.Length; i++)
            best = MathF.Max(best, HeatAt(s.Team, _roamPoints[i].Position, RoamZ(i)));
        return best >= 0.6f && here < 0.2f * best;
    }

    /// <summary>Remembers, for a team, that an enemy was at a place just now.</summary>
    internal void AddContact(byte team, Vector2 position, bool seen = true, float fire = 0f, float? z = null, float? flowWeight = null, float height = float.NaN)
    {
        float at = z ?? height; // where it is, for telling floors apart (World.Height.cs)
        // Enemy flow: every contact sighting, gunshot, or sensor report feeds the per-team flow grid.
        ReportFlow(team, position, z ?? (HeightOn && !float.IsNaN(at) ? at : null), flowWeight ?? (seen ? FlowT.SeenWeight : FlowT.HeardWeight));
        // 2026-11-24: an enemy SEEN near an objective ends its
        // quiet. A guessed position (heard fire) does not: the fire itself
        // is what NoteSiteFire counts, and the guess of a far shooter
        // scattered inside the quiet radius and reset the clock every
        // minute of every "quiet" spell.
        if (seen)
            NoteSiteEnemyKnown(team, position);
        int oldest = -1;
        for (int i = 0; i < _contacts.Count; i++)
        {
            Contact c = _contacts[i];
            if (c.Team == team && ApartSquared(c.Position, c.Z, position, at) < Scaled(ContactMerge) * Scaled(ContactMerge))
            {
                // Same place: keep it fresh, drifting toward the newest report.
                // Fire reports pile up (and cool with the contact's age); a plain sighting adds none.
                float kept = c.Fire * MathF.Exp(-(float)(_now - c.At) / FireFade);
                _contacts[i] = c with { Position = Vector2.Lerp(c.Position, position, 0.3f), Z = float.IsNaN(at) ? c.Z : at, At = _now, Fire = kept + fire };
                return;
            }
            if (oldest < 0 || c.At < _contacts[oldest].At)
                oldest = i;
        }
        Contact added = new() { Team = team, Position = position, Z = at, At = _now, Fire = fire };
        if (_contacts.Count < MaxContacts)
            _contacts.Add(added);
        else
            _contacts[oldest] = added;
        _contactsChanged = true;
        MoodContact(team, position); // moods (World.Moods.cs): where the team last knew action
    }

    /// <summary>Once a second: forget cold contacts and record what each team knows.</summary>
    private void UpdateContacts()
    {
        int removed = _contacts.RemoveAll(c => _now - c.At > ContactLife);
        if (removed > 0)
            _contactsChanged = true;
        if (_contactsChanged)
            RecordContacts();
        _contactsChanged = false;
    }

    /// <summary>Starts a hunt: going to where an enemy is believed to be, round the side if this player flanks.</summary>
    private void StartHunt(Agent a, HuntReason reason, Vector2 target, float targetZ, float seconds)
    {
        if (a.EntityIndex < 0 || !EnsureRoamFields())
            return;
        Vector2 position = PositionOf(a.EntityIndex);
        // Per-bot destination scatter: two players going to
        // the same sound do not arrive at the same metre.
        // A spawn push (World.Pushes.cs) spreads along the edge itself, never into the spawn.
        if (reason != HuntReason.SpawnPress)
            target += new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * a.P.HuntScatter;
        // Parties (World.Parties.cs): a heard fight leans a
        // little toward where the party is — the bot still goes to the
        // sound, it goes there the way a friend would. Revenge and
        // vengeance are personal: their targets are not bent.
        if (a.Party >= 0 && reason == HuntReason.Gunfire && PartyCentroid(a) is { } centroid)
            target = Vector2.Lerp(target, centroid, PartyHuntBias);
        if (!MapSnapToFloor(new Vector3(target, targetZ), out Vector3 floor))
            return;
        target = Flat(floor);
        a.Hunt = reason;
        a.HuntPoint = target;
        a.HuntZ = floor.Z;
        a.HuntStarted = _now;
        a.HuntUntil = _now + seconds;
        a.HuntFlow = null;
        a.HuntArsUntil = 0;
        a.Path.Clear();
        a.HasSteer = false;
        a.StuckRun = 0;
        float targetRespect = reason == HuntReason.Revenge ? EdgeOf(a, a.RevengeEntity, RelationKind.Respect) : MaxTrackedEnemyRespect(a);
        float flankChance = Math.Clamp((a.P.Flank + (targetRespect >= 0.35f ? 0.35f * targetRespect : 0f)) * FlankLean(a), 0f, 0.95f);
        bool shared = PaceT.FlankShared && MateHunts(a, target);
        a.HasHuntVia = (a.SimRng.NextFloat() < flankChance || shared) && FlankPoint(a, position, target, out a.HuntVia, out a.HuntViaZ);
        a.NeedsDecision = true;
        Stats.Hunts[(int)reason]++;
        if (a.HasHuntVia)
            Stats.Flanks++;
        RecordHunt(a);
    }

    /// <summary>Whether a living teammate is already on its way to about the same spot (PaceTuning.FlankShared).</summary>
    private bool MateHunts(Agent a, Vector2 target)
    {
        foreach (Agent m in _agents)
        {
            if (m != a && m.Team == a.Team && m.Alive && m.Goal == Goal.Hunt && Vector2.DistanceSquared(m.HuntPoint, target) < PaceT.SpreadM * PaceT.SpreadM)
                return true;
        }
        return false;
    }

    /// <summary>
    /// A point off to one side of the line from here to the target and short
    /// of it, so the last stretch comes in across the enemy's view rather than
    /// down it. Fails where neither side has walkable ground.
    /// </summary>
    private bool FlankPoint(Agent a, Vector2 from, Vector2 target, out Vector2 via, out float viaZ)
    {
        via = default;
        viaZ = 0;
        Vector2 to = target - from;
        float distance = to.Length();
        if (distance < PaceT.FlankFromM)
            return false;
        Vector2 forward = to / distance, side = new(-forward.Y, forward.X);
        float least = MathF.Min(20f, 0.8f * PaceT.FlankFromM);
        float reach = Math.Clamp(distance * 0.45f, least, MathF.Max(least, Scaled(45f)));
        float first = a.SimRng.NextFloat() < 0.5f ? -1 : 1;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            float s = attempt == 0 ? first : -first;
            Vector2 candidate = target - forward * reach * 0.4f + side * s * reach;
            if (!MapSnapToFloor(new Vector3(candidate, a.HuntZ), out Vector3 floor))
                continue;
            Vector2 cell = Flat(floor);
            // Snapping must not have dragged it back onto the direct line or far from where it was meant to be.
            if (Vector2.DistanceSquared(cell, candidate) > Scaled(10f) * Scaled(10f))
                continue;
            via = cell;
            viaZ = floor.Z;
            return true;
        }
        return false;
    }

    /// <summary>How much an agent wants to carry on its hunt, compared like the other goals in Decide.</summary>
    private float HuntScore(Agent a)
    {
        if (a.Hunt == HuntReason.None)
            return 0;
        if (_now >= a.HuntUntil)
        {
            a.Hunt = HuntReason.None;
            return 0;
        }
        if (a.Hunt == HuntReason.Company)
            return a.Goal == Goal.Hunt ? 1.1f : 0.95f; // World.Company.cs
        float left = (float)((a.HuntUntil - _now) / Math.Max(1, a.HuntUntil - a.HuntStarted));
        // Avenging (World.Parties.cs) wants a little more than the
        // plain revenge does [guess]: the friend is gone and the killer is
        // owed. (World.Relations.cs): both wants now read the web —
        // the revenge hunt is the nemesis's anger edge (it fired because the
        // edge was strong, and it cools as the edge fades), and the avenge
        // hunt's want scales with the friendship for the fallen (a party
        // mate opens at its seeded friendship).
        float want = a.Hunt switch
        {
            HuntReason.Revenge => 0.4f + 0.6f * EdgeOf(a, a.RevengeEntity, RelationKind.Anger),
            HuntReason.Avenge => 0.7f + 0.3f * a.P.Grudge + 0.2f * EdgeOf(a, a.VengeanceEntity, RelationKind.Friend),
            HuntReason.Vehicle => VehicleHuntWant(a), // World.Armour.cs
            HuntReason.Flock => 0.85f + 0.3f * a.P.Rush, // World.Pushes.cs
            HuntReason.SpawnPress => 0.6f + 0.4f * a.P.Rush,
            HuntReason.Plan => 0.85f, // World.Plans.cs
            _ => 0.5f + 0.4f * a.P.Rush,
        } * (a.Hunt == HuntReason.Revenge ? MathF.Max(1f, MoodHuntMult(a)) : MoodHuntMult(a));
        // A supporter seeks fights less; a brawler more; a marksman still
        // picks at what it sees.
        float kit = a.Gear?.Kit.Hunt ?? 1f;
        return want * (0.5f + 0.5f * left) * (a.Goal == Goal.Hunt ? 1.15f : 1f) * kit;
    }

    /// <summary>
    /// The next point to walk at on a hunt. Far legs follow the route field of
    /// the roam point nearest the leg's end; the last stretch is a route
    /// search. On arrival an area-restricted search runs
    /// first: a few seconds of tight turns round the place (mean turn about
    /// 65°, Brown 2013) before the hunt lets go. Returns false when the hunt
    /// is over.
    /// </summary>
    private bool HuntSteer(Agent a, Vector2 position)
    {
        if (a.Hunt == HuntReason.Company)
            return CompanySteer(a, position); // World.Company.cs
        // The search is done: the hunt is over, roaming picks the next long leg.
        if (a.HuntArsUntil > 0 && _now >= a.HuntArsUntil)
        {
            a.Hunt = HuntReason.None;
            return false;
        }
        // In the search: steer to the current tight-turn waypoint.
        if (a.HuntArsUntil > _now)
        {
            if (Vector2.DistanceSquared(position, a.ArsPoint) < 3f * 3f || _now >= a.ArsNextAt)
            {
                DrawArsPoint(a, position);
                a.HasSteer = false;
            }
            a.Steer = a.ArsPoint;
            return true;
        }
        Vector2 leg = a.HasHuntVia ? a.HuntVia : a.HuntPoint;
        float legZ = a.HasHuntVia ? a.HuntViaZ : a.HuntZ;
        if (Vector2.DistanceSquared(position, leg) < 3f * 3f)
        {
            if (!a.HasHuntVia)
            {
                // Got there and nobody is here: look round the place first
                // (a player searches the area, it does not stand on the spot).
                if (_now < a.HuntUntil - 3 && a.SimRng.NextFloat() < 0.85f
                    && DrawArsPoint(a, position))
                {
                    a.HuntArsUntil = _now + a.SimRng.Range(1.5f, 3.5f);
                    a.HasSteer = false;
                    return true;
                }
                // Let it go.
                a.Hunt = HuntReason.None;
                return false;
            }
            a.HasHuntVia = false;
            a.HuntFlow = null;
            a.Path.Clear();
            leg = a.HuntPoint;
            legZ = a.HuntZ;
        }

        if (RouteTo(a, position, leg, legZ))
            return true;
        a.Hunt = HuntReason.None;
        return false;
    }

    /// <summary>
    /// One tight-turn waypoint of the area-restricted search: 8 to 18 m out at
    /// 30° to 100° off the way it was heading, on standable ground. Returns
    /// false when four tries found nothing walkable.
    /// </summary>
    private bool DrawArsPoint(Agent a, Vector2 position)
    {
        Vector2 ahead = a.Steer - position;
        float heading = ahead.LengthSquared() > 1f
            ? MathF.Atan2(ahead.Y, ahead.X)
            : _entities[a.EntityIndex].Yaw;
        float z = _entities[a.EntityIndex].Z;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            float turn = a.SimRng.Range(0.5f, 1.7f) * (a.SimRng.NextFloat() < 0.5f ? -1f : 1f);
            float angle = heading + turn;
            Vector2 candidate = position + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * Scaled(a.SimRng.Range(8f, 18f));
            if (!MapStandable(new Vector3(candidate, z), team: a.Team))
                continue;
            a.ArsPoint = candidate;
            a.ArsNextAt = _now + a.SimRng.Range(0.7f, 1.4f);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Sets <c>a.Steer</c> toward a place anywhere on the map. Far away it
    /// follows the route field of the roam point nearest the place
    /// (<c>a.HuntFlow</c>); within <see cref="HuntSearchRange"/>, or at that
    /// roam point, it searches a route (<c>a.Path</c>). False when there is no
    /// way there. The caller clears <c>a.Path</c> and <c>a.HuntFlow</c> when
    /// the place changes.
    /// </summary>
    private bool RouteTo(Agent a, Vector2 position, Vector2 leg, float legZ, bool allowBreachable = false)
    {
        Vector3 feet = Feet(a);
        if (a.Path.Count > 0 && a.PathGoal == leg)
        {
            if (FollowPath(a, position))
                return true;
            a.Path.Clear(); // knocked off the route: search again from here
        }

        bool near = Vector2.DistanceSquared(position, leg) < HuntSearchRange * HuntSearchRange;
        if ((!near || a.OwnWay.Count > 0) && OwnWaySteer(a, position, leg, legZ, breach: allowBreachable))
            return true; // its own way there (World.Routes.cs)
        bool ownComing = !near && RoutesOn && (a.OwnWayJob is not null || _now >= a.OwnWayRetryAt); // being worked out, or in the queue for it
        if (a.HuntFlow is null && !near && EnsureRoamFields())
        {
            // The roam point nearest the leg's end that can be walked to from here.
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < _roamPoints.Length; i++)
            {
                float d = Vector2.DistanceSquared(_roamPoints[i].Position, leg);
                if (d < bestDistance && !float.IsInfinity(RoamFlow(a.Team)[i].DistanceFrom(feet)))
                {
                    bestDistance = d;
                    best = i;
                }
            }
            if (best >= 0)
                a.HuntFlow = RoamFlow(a.Team)[best];
        }
        bool atFlowEnd = a.HuntFlow is not null && Vector2.DistanceSquared(position, a.HuntFlow.Target) < 6f * 6f;
        bool wantSearch = near || a.HuntFlow is null || atFlowEnd;
        if (ownComing && a.HuntFlow is not null)
            wantSearch = false; // a moment along the shared field, not the whole of the shortest way
        if (wantSearch && RouteHeldBack(a, feet, leg))
        {
            // A search here failed a moment ago: the answer is the same, and asking again only takes
            // the tick's budget from the bots who have a route to find (Canal 2026-12-21: 99% of one
            // side's objective searches failed, retried about 40 times a second).
            Stats.RouteHeldBack++;
            a.Path.Clear();
            return false;
        }
        if (wantSearch && _pathBudget <= 0)
            Stats.RouteStarved++;
        if (wantSearch && _pathBudget > 0)
        {
            _pathBudget--;
            Stats.PathRequests++;
            int goal = (int)a.Goal, team = Math.Min((int)a.Team, BrainStats.RouteTeams - 1);
            Stats.RouteAsks[goal]++;
            Stats.RouteAsksTeam[team]++;
            if (MapFindPath(feet, new Vector3(leg, legZ), a.Path, _options.MaxPathNodes, allowBreachable, team: a.Team))
            {
                a.RouteFailStreak = 0;
                a.PathIndex = 0;
                a.PathGoal = leg;
                a.Steer = Flat(a.Path[0]);
                return true;
            }
            Stats.PathFailures++;
            Stats.RouteFails[goal]++;
            Stats.RouteFailsTeam[team]++;
            NoteRouteFailed(a, feet, leg);
            a.Path.Clear();
            if (near || atFlowEnd || a.HuntFlow is null)
                return false;
        }
        if (a.HuntFlow is null)
            return true; // waiting for a route search; keep the last steering point
        a.Steer = a.HuntFlow.SteerPoint(feet);
        return true;
    }

    /// <summary>[guess] How long a failed leg is not searched again: 1 s, doubling with each failure in a row, at most 30 s.</summary>
    private const float RouteBackoffFirst = 1f, RouteBackoffMax = 30f;
    /// <summary>[guess] Failures in a row (any leg) from about one spot that read as a bot with no way off it: it then searches no leg until it moves or the wait ends.</summary>
    private const int RouteCutOffStreak = 3;
    /// <summary>[guess] Moving this far (m) from where the last search failed lifts the backoff: the bot may have found its way off.</summary>
    private const float RouteBackoffMove = 6f;
    /// <summary>[guess] A leg within this (m) of the one that failed is the same leg.</summary>
    private const float RouteSameLeg = 4f;

    /// <summary>Whether a route search from <paramref name="feet"/> to <paramref name="leg"/> is held back: the same leg failed from about here moments ago, or every search from here has.</summary>
    private bool RouteHeldBack(Agent a, Vector3 feet, Vector2 leg)
    {
        if (a.RouteFailStreak == 0 || _now >= a.RouteFailUntil)
            return false;
        if (Vector3.DistanceSquared(feet, a.RouteFailFeet) > RouteBackoffMove * RouteBackoffMove)
            return false;
        return a.RouteFailStreak >= RouteCutOffStreak || Vector2.DistanceSquared(leg, a.RouteFailLeg) < RouteSameLeg * RouteSameLeg;
    }

    private void NoteRouteFailed(Agent a, Vector3 feet, Vector2 leg)
    {
        a.RouteFailStreak = Vector3.DistanceSquared(feet, a.RouteFailFeet) <= RouteBackoffMove * RouteBackoffMove ? a.RouteFailStreak + 1 : 1;
        a.RouteFailLeg = leg;
        a.RouteFailFeet = feet;
        a.RouteFailUntil = _now + MathF.Min(RouteBackoffMax, RouteBackoffFirst * MathF.Pow(2f, Math.Min(a.RouteFailStreak, 8) - 1));
    }

    /// <summary>
    /// When an agent dies: the team learns where the killer was, and if the
    /// agent bears grudges it will go back there after it respawns. The killer
    /// is whoever hurt it last, within a few seconds; the game's kill screen
    /// shows players who killed them, so knowing where is fair.
    /// </summary>
    private void OnAgentDied(Agent a)
    {
        a.RageQuitDeaths++;
        // A night that started tilted (World.Session.cs) quits sooner [guess].
        bool tiltedNight = IndividualityOn && a.Session == SessionCondition.AlreadyTilted;
        bool left = false;
        if (_canBrainSeatLeave && _options.EnableRageQuits
            && a.P.Composure < (tiltedNight ? -0.1f : -0.4f) && a.RageQuitDeaths >= (tiltedNight ? 4 : 6) && _now - a.LastKillOrStartAt >= 30.0
            && (!_lastTeamRageQuitAt.TryGetValue(a.Team, out double lastLeave) || _now - lastLeave >= 90.0)
            && a.SimRng.NextFloat() < 0.12f)
        {
            _lastTeamRageQuitAt[a.Team] = _now;
            RequestBrainLeave(a.Slot, "rage_quit");
            _options.Sessions?.LoggedOff(a.AccountId);
            left = true;
        }
        // Logging off tired, or quitting a lost cause (World.Session.cs, World.Agendas.cs).
        if (!left && !SessionDeath(a))
            CollapseDeath(a);
        PlanDeath(a); // its plan (World.Plans.cs): again, or something else
        FeelDeath(a); // feelings (World.Feelings.cs): before the grudge below grows, so "again" means an earlier death
        MoodDeath(a); // moods (World.Moods.cs): confidence ends here, quick deaths tilt
        RememberDeath(a); // memory (World.Memory.cs): the place joins the death list
        NoteWayDeath(a); // objectives (World.Objectives.cs): the switcher's count of deaths on one approach way
        a.RevengePending = false;
        // Killed at its spot: the enemy knows it now.
        EndCamp(a, burned: a.AtCamp);
        if (a.LastAttacker == 0 || _now - a.LastAttackedAt > 4 || !_entityIndex.TryGetValue(a.LastAttacker, out int killer))
        {
            if (_now - a.LastAttackedAt <= 4 && a.ThreatLookUntil > 0 && a.EntityIndex >= 0)
                ReportFlow(a.Team, Flat(a.ThreatPoint), a.ThreatPoint.Z - ChestHeight, FlowT.DeathWeight * 0.7f);
            return;
        }
        if (!_hostile[a.Team * 256 + _entities[killer].Team])
            return;
        Vector2 at = PositionOf(killer);
        a.KilledFrom = at;
        a.KilledFromZ = _entities[killer].Z;
        NoteFall(a.Team, PositionOf(a.EntityIndex)); // World.UnderFire.cs
        AddContact(a.Team, at, seen: true, z: _entities[killer].Z, flowWeight: FlowT.DeathWeight);
        // Avenging (World.Parties.cs): the death is a callout to
        // the party, and to the strong friends the web knows about. The web
        // (World.Relations.cs) also takes the grudge from here: the
        // anger edge to the killer jumps — repeat killers stack, Grudge
        // scales the gain — and the plain grudge roll of the old revenge
        // flow is replaced by it. A bold bot whose edge is strong marks the
        // nemesis and hunts its last-known position after respawning; a
        // timid one avoids the area instead (NemesisFactor).
        CallTheParty(a, killer, at);
        RelateDeath(a, killer, at);
        AgendaDeath(a, killer, at); // a grudge hunter's lock (World.Agendas.cs)
        if (!a.RevengePending)
            return;
        a.RevengePending = true;
        a.RevengePoint = at + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * 4f;
        a.RevengeZ = _entities[killer].Z;
    }

    private void OnAgentSpawned(Agent a)
    {
        // Getting ready: most players move out almost at
        // once; a few dawdle — check the loadout, look about — on a
        // heavy-tailed draw, not a uniform wait. The beat holds back only
        // self-chosen wandering (Decide): a fight, a chase, a hunt, an
        // objective or a camp is not kept waiting.
        double ready = a.SimRng.NextFloat() < 0.85f
            ? _now + a.SimRng.Range(0.03f, 0.25f)
            : _now + Math.Clamp(a.SimRng.LogNormal(8f, 0.35f), 4f, 16f);
        // A Rusher leaves at once every life (
        // ): the drive is the point, the dawdle is not [guess].
        if (a.P.Cast == CastKind.Rusher)
            ready = _now + a.SimRng.Range(0.03f, 0.15f);
        // This life's execution noise on roam choices: a strong lean, so two
        // lives of the same bot take different lanes.
        a.LifeNoiseSeed = a.SimRng.NextU64();
        a.LifeNoiseSigma = a.SimRng.Range(0.8f, 1.5f);
        // A moment at spawn: every life, whatever it is
        // headed for, starts with a beat of getting oriented — feet still,
        // eyes about, then a turn to the way out. The bolder are off sooner.
        // Drawn after the draws so they keep their values for a seed;
        // the dawdlers' longer wait still wins where it is drawn.
        a.SpawnBeat = Math.Clamp(a.SimRng.LogNormal(0.6f + 0.8f * (1f - a.P.Aggression), 0.5f), 0.4f, 2.5f);
        if (a.P.Cast == CastKind.Rusher)
            a.SpawnBeat = Math.Min(a.SpawnBeat, 0.35f);
        a.SpawnBeat *= PaceT.Beats;
        a.SpawnBeatUntil = _now + a.SpawnBeat;
        a.SpawnReadyUntil = Math.Max(ready, a.SpawnBeatUntil);
        ref EntityRecord body = ref _entities[a.EntityIndex];
        a.SpawnLastZ = body.Z;
        a.FallingUpdates = 0;
        // The first look behind comes after a while on the move, not at once.
        a.NextLookBackAt = _now + a.SimRng.Range(8f, 20f) / (0.5f + a.P.ScanHabit);
        // Signature quirks: another whole life lived, and the two
        // quiet-time cadences start — checks_behind's look round, and
        // map_gazer's first stop-and-stare some way into the life.
        a.Lives++;
        MoodSpawned(a); // moods (World.Moods.cs): the quiet clock, the warm-up beat, a mood keeps running
        AgendaSpawned(a); // a grudge's lives (World.Agendas.cs)
        a.OrientSite = -1; // a new life looks about at each objective again (World.Tells.cs)
        RelatePartySeed(a); // relationship web (World.Relations.cs): the party's friendship is seeded once both mates have entity ids
        SeedPersistedRelationsFor(a);
        FriendTagAlong(a); // a human friend from past matches (World.Tells.cs)
        // Regroup after death (World.Parties.cs): a member that
        // respawns with living mates opens its next roam toward the party —
        // the standing anchor when one is live, else the living centroid —
        // instead of wherever its habits would send it. The brain half of
        // "spawn together"; the body's same-spawn-point hint is the other
        // half. Set whatever this life starts on: a vengeance hunt runs
        // first (it is already the party's business), an objective order or
        // a believed enemy wins in Decide, and the window just bounds the
        // offer so it cannot fire a stray pick half a match later.
        if (a.Party >= 0 && !a.LoneWolf && PartyCentroid(a) is not null)
            a.RegroupUntil = _now + PartyRegroupWindow;
        a.NextQuirkLookBackAt = _now + PersonaHash.Float(a.P.Seed, "quirk_look_back", FlowT.ChecksBehindMinS, FlowT.ChecksBehindMaxS);
        a.NextGazerAt = _now + PersonaHash.Float(a.P.Seed, "quirk_gazer", 30f, 70f);
        a.SprintSince = 0;
        a.SprintRestUntil = 0;
        a.CornerAhead = false;
        // The first looks start from where the body faces.
        // Its own timer and stream, so the bot's main random stream is drawn
        // exactly as before (a change there reshuffles every later draw).
        a.SpawnYaw = a.SpawnLookYaw = body.Yaw;
        a.SpawnLookPitch = a.P.EyeLine;
        a.SpawnLookUntil = _now + a.SimRng.Range(0.3f, 0.8f);
        a.LifeKills = 0;
        a.LastReviverEntity = 0;
        if (a.P.HasSignature("spawn_hopper"))
        {
            a.SpawnHopsLeft = 2 + a.SimRng.NextInt(2);
            a.SpawnHopNextAt = _now + a.SimRng.Range(0.7f, 1.3f);
        }
        if (!a.RevengePending && !a.VengeancePending)
        {
            ConsiderCamping(a, PositionOf(a.EntityIndex));
            return;
        }
        if (a.RevengePending)
        {
            a.RevengePending = false;
            // The nemesis hunt (World.Relations.cs) is for a living
            // enemy: if the killer died before this bot respawned, the
            // grudge rides on in the edges (it hunts them another life) and
            // this life starts like any other.
            if (_entityIndex.TryGetValue(a.RevengeEntity, out int nemesis)
                && (_entities[nemesis].Flags & EntityFlags.Alive) != 0)
            {
                StartHunt(a, HuntReason.Revenge, a.RevengePoint, a.RevengeZ, a.SimRng.Range(60f, 100f));
                return;
            }
        }
        // Avenging (World.Parties.cs): a party mate died to a
        // known killer while this bot was dead — it goes back for them
        // instead of camping, like its own revenge would.
        a.VengeancePending = false;
        StartHunt(a, HuntReason.Avenge, a.VengeancePoint, a.VengeanceZ, a.SimRng.Range(45f, 80f));
    }

    /// <summary>
    /// Gunfire carries a long way. Players who go to it do: more often the
    /// more they like to rush, and only if they are not busy with something
    /// closer to hand. Each listener hears at most every two seconds.
    /// </summary>
    private void HearFarGunfire(byte shooterTeam, Vector2 source, float sourceZ)
    {
        int count = QueryNear(source, FarHearRange);
        for (int i = 0; i < count; i++)
        {
            int agentIndex = _agentOfEntity[_near[i]];
            if (agentIndex < 0)
                continue;
            Agent a = _agents[agentIndex];
            if (!a.Alive || !_hostile[a.Team * 256 + shooterTeam] || _now < a.NextHearAt)
                continue;
            a.NextHearAt = _now + 2;
            // K3: rookies often miss distant fire; veterans keep the direction and turn their eyes to it.
            if (!_k3Off && a.SimRng.NextFloat() > 0.45f + 0.5f * a.P.Savvy)
                continue;
            // moods (World.Moods.cs): fire HEARD (this near) is company, the
            // quiet is over — far gunfire only makes a team contact, and a
            // fight two streets over does not keep a bored bot interested
            if (a.Goal is Goal.Engage or Goal.Investigate || a.Hunt != HuntReason.None)
                continue;
            Vector2 position = PositionOf(a.EntityIndex);
            float distance = Vector2.Distance(position, source);
            if (distance < Scaled(25f))
                continue; // close enough that the near-hearing alert handles it
            // Heard, roughly: the further away, the worse the guess of where.
            Vector2 guess = source + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * (3f + 0.08f * distance);
            AddContact(a.Team, guess, seen: false, fire: _k3Off ? 0f : 0.5f, height: sourceZ);
            a.HeardPoint = new Vector3(guess, sourceZ + ChestHeight);
            a.HeardAt = _now;
            // Rookies run toward the noise; veterans mostly do not (x1.8 to x0.3) [guess].
            if (a.SimRng.NextFloat() < a.P.Rush * 0.5f * (_k3Off ? 1f : 1.8f - 1.5f * a.P.Savvy))
                StartHunt(a, HuntReason.Gunfire, guess, sourceZ, a.SimRng.Range(30f, 50f));
        }
    }
}
