using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

public sealed partial class World
{
    private struct Zone
    {
        public int Id;
        public Vector2 Position;
        public float Height;
        public float Radius;
        public int Owner;
    }

    private sealed class Squad(byte team, int index)
    {
        public readonly byte Team = team;
        public readonly int Index = index;
        public readonly List<Agent> Members = [];
        public int Zone = -1;
        public int RoamTarget = -1;
        public double RoamSince, RoamUntil;
        /// <summary>The body's number for this squad (-1: the brain's own grouping), and its platoon (-1 none). From unit events (World.Leaders.cs).</summary>
        public int BodyId = -1, Platoon = -1;
        /// <summary>Its leader's entity (a person's or a bot's), 0 none.</summary>
        public uint Leader;
        /// <summary>Its own leader's order, and the order its platoon leader gave it.</summary>
        public LeadOrder Order, PlatoonOrder;
    }

    private Zone[] _zones = [];
    private FlowField[] _zoneFlow = [];
    private MapPoint[] _roamPoints = [];
    private FlowField[]? _roamFlow;
    private Rng _squadRng = new(77);
    private readonly List<Squad> _squads = [];

    /// <summary>The match's objectives: hold_zone and interact are understood (World.Objectives.cs).</summary>
    public void SetObjectives(ObjectivesMessage message)
    {
        long start = Stopwatch.GetTimestamp();
        RecordJson(BlockObjectives, message);
        List<Zone> zones = [];
        foreach (ObjectiveInfo info in message.Objectives)
        {
            if (info.Primitive == "hold_zone")
                zones.Add(new Zone { Id = info.Id, Position = new Vector2(info.X, info.Y), Height = info.Z, Radius = info.Radius, Owner = info.OwnerTeam });
        }
        _zones = [.. zones];
        SetSites(message);
        SetRepairs(message); // gear work (World.Gear.cs)
        SetLanes(message); // whose area each is (World.Lanes.cs)
        // Which ways each side's enemies come at each objective (guards face them): long route searches,
        // so done now, not on the first guard's tick mid-match (a 120-400 ms stall on Syr Darya).
        // Read back from each objective's flow field, one objective per core (World.Objectives.cs SetApproaches).
        SetApproaches([.. _map.PointsOf(MapPointKind.Spawn).Select(p => p.Team).Distinct()]);
        FlowField[] zoneFlow = new FlowField[_zones.Length];
        Parallel.For(0, zoneFlow.Length, i => zoneFlow[i] = _map.BuildFlowField(new Vector3(_zones[i].Position, _zones[i].Height)));
        _zoneFlow = zoneFlow;
        // One route search now, so its compile and scratch buffers are paid for before the match.
        if (_zones.Length > 1)
            _map.FindPath(_zones[0].Position, _zones[^1].Position, [], _options.MaxPathNodes);
        Stats.FlowFieldMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        foreach (Squad squad in _squads)
            squad.Zone = -1;
        // Roaming and hunting both route through the interest points: get those ready before the match, not during it.
        EnsureRoamFields();
        // Likewise which way each camp spot faces, for every team already seated.
        if (EnsureCampPoints())
            foreach (byte team in _agents.Select(x => x.Team).Distinct())
                WatchFor(team);
    }

    private void OnObjective(int id, int owner, float progress, ObjectiveFlags flags)
    {
        OnSiteEvent(id, owner, progress, flags);
        OnRepairEvent(id, owner, progress);
        for (int i = 0; i < _zones.Length; i++)
        {
            if (_zones[i].Id == id)
                _zones[i].Owner = owner;
        }
    }

    private void AssignSquad(Agent agent)
    {
        Squad? squad = PartySquadFor(agent);
        if (squad is null)
        {
            foreach (Squad s in _squads)
            {
                if (s.Team == agent.Team && s.Members.Count < 8)
                {
                    squad = s;
                    break;
                }
            }
        }
        if (squad is null)
        {
            squad = new Squad(agent.Team, _squads.Count(s => s.Team == agent.Team));
            _squads.Add(squad);
        }
        agent.Squad = _squads.IndexOf(squad);
        squad.Members.Add(agent);
    }

    /// <summary>
    /// The squad a partied seat should join (World.Parties.cs):
    /// the one its party already shares when that has room; failing that, a
    /// squad with room for the whole party, taking the members already
    /// seated with it — so a party rides in one eight whenever the team's
    /// squads have the space, and splits only when they do not. Null for a
    /// solo, or when nothing fits and the default fill applies.
    /// </summary>
    private Squad? PartySquadFor(Agent agent)
    {
        if (agent.Party < 0)
            return null;
        Party? party = _parties.Find(p => p.Id == agent.Party);
        if (party is null)
            return null;
        Squad? full = null;
        foreach (Agent m in party.Members)
        {
            if (m == agent || (uint)m.Squad >= (uint)_squads.Count)
                continue;
            Squad s = _squads[m.Squad];
            if (s.Team != agent.Team)
                continue;
            if (s.Members.Count < 8)
                return s;
            full ??= s;
        }
        if (full is null)
            return null;
        // A squad with room for the party as it stands: an existing one, or
        // a fresh one (squads are created on demand, so the next eight may
        // not exist yet).
        Squad? into = _squads.FirstOrDefault(s => s.Team == agent.Team && s.Members.Count + party.Members.Count <= 8);
        if (into is null)
        {
            into = new Squad(agent.Team, _squads.Count(s => s.Team == agent.Team));
            _squads.Add(into);
        }
        foreach (Agent m in party.Members)
        {
            if (m == agent || (uint)m.Squad >= (uint)_squads.Count)
                continue;
            _squads[m.Squad].Members.Remove(m);
            into.Members.Add(m);
            m.Squad = _squads.IndexOf(into);
        }
        return into;
    }
    /// <summary>
    /// Once a second: spread each team's squads over the zones, twice as many
    /// on zones the team does not hold as on ones it does.
    /// </summary>
    private void UpdateSquads()
    {
        if (_zones.Length == 0)
        {
            // Nothing to capture: each squad heads for a point where a fight is likely for a while, then
            // another, and sooner if the team is fighting somewhere else.
            if (!EnsureRoamFields())
                return;
            foreach (Squad s in _squads)
            {
                // A squad with a leader's order goes where it was told (World.Leaders.cs).
                if (_chainKnown && OrderOf(s).Active && s.RoamTarget >= 0)
                    continue;
                if (s.RoamTarget >= 0 && _now < s.RoamUntil && !FightMovedAway(s))
                    continue;
                int pick = ChooseRoamPoint(s.Team, 0.5f, ref _squadRng, null, s.RoamTarget);
                s.RoamTarget = pick >= 0 ? pick : _squadRng.NextInt(_roamPoints.Length);
                s.RoamSince = _now;
                s.RoamUntil = _now + _squadRng.Range(40f, 90f);
                // The squad is moving on: those who follow orders drop what they were heading for.
                // A lone wolf takes no orders (World.Parties.cs).
                foreach (Agent a in s.Members)
                {
                    if (a.Goal == Goal.Roam && a.Rng.NextFloat() < ObeyOrder(a))
                    {
                        a.RoamTarget = -1;
                        a.NeedsDecision = true;
                    }
                }
            }
            return;
        }
        Span<int> have = stackalloc int[_zones.Length];
        Span<int> want = stackalloc int[_zones.Length];
        for (int team = 0; team < 256; team++)
        {
            int squads = 0;
            have.Clear();
            foreach (Squad s in _squads)
            {
                if (s.Team != team)
                    continue;
                squads++;
                if (s.Zone < 0)
                    SetSquadZone(s, s.Index % _zones.Length);
                have[s.Zone]++;
            }
            if (squads == 0)
                continue;
            float total = 0;
            for (int z = 0; z < _zones.Length; z++)
                total += _zones[z].Owner == team ? 1 : 2;
            for (int z = 0; z < _zones.Length; z++)
                want[z] = (int)MathF.Round(squads * (_zones[z].Owner == team ? 1 : 2) / total);
            foreach (Squad s in _squads)
            {
                if (s.Team != team || have[s.Zone] <= want[s.Zone])
                    continue;
                if (_chainKnown && OrderOf(s) is { Active: true, Zone: >= 0 })
                    continue; // ordered there by its leader (World.Leaders.cs)
                for (int z = 0; z < _zones.Length; z++)
                {
                    if (have[z] >= want[z])
                        continue;
                    have[s.Zone]--;
                    have[z]++;
                    SetSquadZone(s, z);
                    break;
                }
            }
        }
    }

    private void SetSquadZone(Squad squad, int zone)
    {
        squad.Zone = zone;
        foreach (Agent a in squad.Members)
        {
            // An order is a bias, not a command: some players go where they like.
            // A lone wolf ignores it outright (World.Parties.cs) —
            // for the zone order only; its objective behaviour is unchanged.
            // The draw is consumed either way, so the stream is untouched.
            a.Zone = a.Rng.NextFloat() < (a.LoneWolf ? 1f : (1f - a.P.Obedience) * 0.5f)
                ? OwnChoiceOfZone(a, zone) : zone;
            if (a.Goal is Goal.GoZone or Goal.Hold)
                a.NeedsDecision = true;
        }
    }

    private int OwnChoiceOfZone(Agent a, int ordered)
    {
        if (a.EntityIndex < 0)
            return ordered;
        Vector2 position = PositionOf(a.EntityIndex);
        int best = ordered;
        float bestDistance = float.MaxValue;
        for (int z = 0; z < _zones.Length; z++)
        {
            if (_zones[z].Owner == a.Team)
                continue;
            float d = Vector2.DistanceSquared(position, _zones[z].Position);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = z;
            }
        }
        return best;
    }

    /// <summary>
    /// Soft teammate spacing while co-traveling: the nearest
    /// same-team player within 12 m becomes a lateral push on the steering —
    /// straight away from them, or on the bot's preferred passing side when
    /// they are meeting head on. Worked out here, once per decision cycle
    /// (an O(n) scan per agent, never per tick), and Travel applies it only
    /// for Roam and Hunt, so it has no combat effect.
    /// </summary>
    private void SpacingBias(Agent a, Vector2 position)
    {
        a.SpacingBias = default;
        // SpaceKeep: how much room this bot keeps from a
        // co-traveler. It scales the 12 m band (co-travelers 5–15 m apart)
        // and nothing else; the hard 1.5 m give-way rule in World.Space.cs
        // is untouched. A lone wolf (World.Parties.cs) keeps
        // markedly more: company within about 10 m is crowded for it, so
        // its band widens by LoneWolfSpace [guess].
        float band = 12f * a.P.SpaceKeep * (a.LoneWolf ? LoneWolfSpace : 1f);
        float best = band * band;
        int mate = -1;
        bool mateMoving = false;
        for (int i = 0; i < _agents.Count; i++)
        {
            Agent other = _agents[i];
            if (other == a || !other.Alive || other.EntityIndex < 0 || other.Team != a.Team)
                continue;
            ref EntityRecord oe = ref _entities[other.EntityIndex];
            float dx = oe.X - position.X, dy = oe.Y - position.Y;
            float d2 = dx * dx + dy * dy;
            if (d2 < best)
            {
                best = d2;
                mate = other.EntityIndex;
                mateMoving = oe.Vx * oe.Vx + oe.Vy * oe.Vy > 1f;
            }
        }
        // Only spread out from a teammate who is also on the move: someone
        // standing to fight or camp is routed around, not shoved. A lone
        // wolf (World.Parties.cs) is the exception — company is
        // company whether it moves or not, so it keeps its wider band from
        // standing teammates too (its goal: fewer people near it).
        if (mate < 0 || (!mateMoving && !a.LoneWolf))
            return;
        ref EntityRecord them = ref _entities[mate];
        Vector2 to = new(them.X - position.X, them.Y - position.Y);
        float distance = MathF.Max(0.5f, MathF.Sqrt(best));
        Vector2 away = to / distance;
        // Head on (their velocity opposes mine while the gap closes): pass on
        // this bot's preferred side; otherwise just spread out.
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 myVel = new(me.Vx, me.Vy), theirVel = new(them.Vx, them.Vy);
        bool headOn = Vector2.Dot(myVel, theirVel) < -0.5f && Vector2.Dot(away, myVel) > 0.5f;
        Vector2 side = new Vector2(away.Y, -away.X) * a.P.PassingSide;
        Vector2 push = headOn ? away * 0.3f + side : away;
        a.SpacingBias = push * (1f - distance / band);
    }

    private static bool SeesAnyone(Agent a)
    {
        for (int t = 0; t < MaxTracks; t++)
            if (a.Tracks[t].State == TrackState.Visible)
                return true;
        return false;
    }

    /// <summary>
    /// Picks what the agent is trying to do: fight what it sees, chase what it
    /// remembers, or play the objective. Scored, with the current goal
    /// favoured so it does not flip on small changes.
    /// </summary>
    private void Decide(Agent a)
    {
        a.NeedsDecision = false;
        if (a.EntityIndex < 0)
            return;
        MoodExpire(a); // moods (World.Moods.cs): an expiry only ends what an event began
        RelateDecay(a); // relationship web (World.Relations.cs): edges fade with time apart, on this cadence, never per tick
        Vector2 position = PositionOf(a.EntityIndex);
        // moods: the quiet clock is checked whatever a bot is doing, so long
        // quiet holds and campers get bored too; the SPEND still needs the
        // next roam pick (World.Roaming.cs)
        MoodBoredom(a, position);
        // In a seat (World.Guns.cs): a gun's fight, a ride, or getting off; nothing on foot applies.
        if (a.Mode != ControlMode.FootShooter)
        {
            DecideSeated(a, position);
            return;
        }

        // Pinned down: nothing else until it settles, unless someone is right on
        // top of it. Out on a peek, a shooter it can see is fought:
        // the fight below runs, and cover is kept for the duck back.
        // (2026-11-24 review): a rusher on its drive does not stay
        // pinned — the drive pushes on; it takes its fight inside the
        // objective's ground or dies there.
        bool driving = RusherDriving(a, position);
        if (a.HasCover && StayInCover(a) && !driving && !(a.CoverPeeking && SeesAnyone(a)))
        {
            if (a.Goal != Goal.Cover)
            {
                a.HasSteer = false;
                EndCamp(a);
            }
            a.CompanyDrift = default; // ambient company: pinned is not company time
            a.Goal = Goal.Cover;
            return;
        }

        // Fight: the nearest visible enemy, sticking with the current one unless another is much closer.
        // 2026-11-24: a rusher drives — the dumb, proud push, both right
        // and dumb as the discourse has it: it does not take a fight on the
        // way, not even at the ring's edge; it takes it inside the objective's
        // ground, where it dies a lot. The fire it runs through still rattles
        // it (suppression), and once it is inside the drive ends and it
        // fights normally.
        int visible = -1;
        float nearest = float.MaxValue;
        if (!driving)
            for (int t = 0; t < MaxTracks; t++)
            {
                ref Track track = ref a.Tracks[t];
                if (track.State != TrackState.Visible || _now < a.IgnoreFoesUntil) // K3 mistake: walked on past
                    continue;
                // A Holder engages only what comes into its lane: a target
                // further than its profile range is left to the shooters who
                // play further forward
                // [guess at 45 m].
                if (a.P.Cast == CastKind.Holder && a.Role == Role.Defender && track.Distance > 45f)
                    continue;
                float d = track.Distance * (a.Goal == Goal.Engage && track.Entity == a.TargetEntity ? 0.6f : 1f);
                if (d < nearest)
                {
                    nearest = d;
                    visible = t;
                }
            }
        if (visible >= 0)
        {
            // The Holder breaks off a losing duel early rather than trading
            // it.
            ref Track held = ref a.Tracks[visible];
            if (HolderBreakOff(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity, nearest)
                || VeteranBreakOff(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity, nearest))
                return;
            // A supporter's kit lean:
            // a downed mate at arm's length goes before a distant fight. It is
            // not a skill decision; K3 will tune who actually does it.
            if (SupportGoesFirst(a, position, nearest, out uint supportPatient))
            {
                if (a.Goal != Goal.Assist || a.AssistEntity != supportPatient)
                {
                    a.HasSteer = false;
                    a.Path.Clear();
                    a.HuntFlow = null;
                    a.AssistAtSince = double.NaN;
                    EndCamp(a);
                }
                a.JobAt = _now;
                a.CompanyDrift = default;
                a.AssistEntity = supportPatient;
                a.Goal = Goal.Assist;
                return;
            }
            AddContact(a.Team, a.Tracks[visible].Position);
            a.SpawnReadyUntil = a.SpawnBeatUntil = 0; // nobody keeps fiddling with the loadout in a fight
            a.CompanyDrift = default; // ambient company: a fight owns the feet, no lean rides in from the last leg
            a.Goal = Goal.Engage;
            a.TargetTrack = visible;
            a.TargetEntity = a.Tracks[visible].Entity;
            return;
        }
        // 2026-11-24, verified as asked: the branch above is decided
        // before any site scoring, so the Objective role's SitePull can never
        // outrank a visible enemy at the site — no defender stands at a post
        // with an attacker in view and no fight. The old 72% idle under
        // attack was not this: the attacker was believed but not seen
        // (defence-idle.py on the before recording), and the fix is the
        // alerted post (World.Objectives.cs Post), not a change here.

        // Fight commitment: a fight already on is not dropped at a
        // blink. The current target flickering out of sight does not end it —
        // the bot keeps the fight, aims where they were, and re-acquires them
        // through the normal noticing path — for a persona-scaled window; past
        // it they are really gone and the usual choice applies.
        if (a.Goal == Goal.Engage && a.TargetEntity != 0)
        {
            int held = FindTrack(a, a.TargetEntity);
            if (held >= 0 && a.Tracks[held].State is TrackState.Lost or TrackState.Noticing
                && _now - a.Tracks[held].SeenAt < (2f + 2.5f * a.P.Aggression) * MoodHoldMult(a))
            {
                a.TargetTrack = held;
                return;
            }
        }

        // A gun of its own side close by, worth getting on (World.Guns.cs).
        if (ConsiderGun(a, position))
            return;

        int remembered = -1;
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Tracks[t].State == TrackState.Lost && (remembered < 0 || a.Tracks[t].SeenAt > a.Tracks[remembered].SeenAt))
                remembered = t;
        }
        // map_gazer (repair): while it stares, only what it can see
        // (the branch above) or fire on it pulls it out — a remembered
        // position is not a stimulus, and the stare died to a chase within a
        // tick of starting (measured: the stare's second tick was already
        // Investigate, which is why the review saw stops that "did not turn
        // after").
        bool staring = a.GazerPause && a.Goal == Goal.Roam && _now < a.GazerUntil;
        float chase = 0;
        if (remembered >= 0)
        {
            float freshness = 1f - (float)((_now - a.Tracks[remembered].SeenAt) / a.P.MemorySeconds);
            chase = (0.35f + 0.5f * a.P.Aggression) * MathF.Max(0, freshness) * MoodChaseMult(a);
            if (a.Goal == Goal.Investigate)
                chase *= 1.15f;
        }
        if (_sites.Length > 0)
        {
            EnsureRole(a);
            // One style-for-seat balancing pass, once every agent has a role
            // the seats are filled in arrival order with
            // no choice, so the mix only becomes fixable after the fact.
            if (!_rolesBalanced)
            {
                bool all = true;
                foreach (Agent o in _agents)
                    all &= o.Role != Role.None;
                if (all)
                    BalanceRoles();
            }
            if (_now >= a.SiteReviewAt || _now >= a.SiteRecheckAt)
                ReviewSite(a, position);
        }
        bool site = PlaysSite(a);
        // Seekers, and anyone with no objective to play, roam toward the fighting.
        bool roam = _zones.Length == 0 && !site && EnsureRoamFields();
        float objective = roam ? 0.45f : site ? SitePull(a) : _zones.Length > 0 && a.Zone >= 0 ? 0.45f + 0.3f * a.P.Obedience : 0;
        if (a.Goal is Goal.GoZone or Goal.Hold or Goal.Roam or Goal.Objective)
            objective *= 1.15f;

        ConsiderVehicleHunt(a, position); // a launcher after an enemy vehicle the team has seen (World.Armour.cs)
        float hunt = HuntScore(a);
        // Someone playing an objective does not go far from it after a killer or a sound.
        if (site && hunt > 0 && a.Hunt != HuntReason.Vehicle && Vector2.Distance(a.HuntPoint, _sites[a.Site].Stand) > FarFromSite)
            hunt *= 0.35f;
        float camp = CampScore(a);
        // The Holder keeps its post
        // and lane: a remembered contact far from the site is not its
        // business, and the long-watch spot is worth a little more [guess].
        if (a.P.Cast == CastKind.Holder && a.Role == Role.Defender)
        {
            chase *= 0.3f;
            hunt *= 0.2f;
            camp *= 1.4f;
            objective *= 0.75f;
        }
        // A teammate down or hurt and a medkit in hand (World.Gear.cs): none
        // of this runs for a bot without gear.
        float assist = AssistScore(a, position, out uint patient);
        float repair = RepairScore(a, position, out int structure);
        // A charge to set on an enemy structure, or to pull off its own (World.Armour.cs).
        int chargeSite = -1;
        bool defuse = false;
        bool chargeThink = _repairs.Length > 0 && (_now >= a.NextChargeThinkAt || a.Goal == Goal.Charge);
        float charge = chargeThink ? ChargeScore(a, position, out chargeSite, out defuse) : 0;
        if (charge > 0 && charge > repair && charge > assist && charge >= chase && charge >= objective && charge >= hunt && charge >= camp)
        {
            StartCharge(a, chargeSite, defuse);
            return;
        }
        if (chargeThink && charge <= 0)
            a.NextChargeThinkAt = _now + a.Rng.Range(3f, 6f); // nothing to set or pull: look again in a few seconds
        if (repair > assist && repair >= chase && repair >= objective && repair >= hunt && repair >= camp)
        {
            if (a.Goal != Goal.Repair || a.RepairSite != structure)
            {
                a.HasSteer = false;
                a.Path.Clear();
                a.HuntFlow = null;
                EndCamp(a);
                if (a.RepairSite != structure || _now - a.JobAt >= 12)
                {
                    Stats.RepairsStarted++; // a new job, not the same one picked up again after a fight
                    if (structure >= VehicleSiteBase)
                        Stats.VehicleRepairsStarted++;
                }
            }
            a.JobAt = _now;
            a.CompanyDrift = default;
            a.RepairSite = structure;
            a.Goal = Goal.Repair;
            return;
        }
        if (assist > 0 && assist >= chase && assist >= objective && assist >= hunt && assist >= camp)
        {
            if (a.Goal != Goal.Assist || a.AssistEntity != patient)
            {
                a.HasSteer = false;
                a.Path.Clear();
                a.HuntFlow = null;
                a.AssistAtSince = double.NaN;
                EndCamp(a);
                if (a.AssistEntity != patient || _now - a.JobAt >= 12)
                    Stats.AssistsStarted++; // a new job, not the same one picked up again after a fight
            }
            a.JobAt = _now;
            a.CompanyDrift = default;
            a.AssistEntity = patient;
            a.Goal = Goal.Assist;
            return;
        }

        if (chase > objective && chase > hunt && chase > camp && chase > 0 && !staring)
        {
            ref Track track = ref a.Tracks[remembered];
            bool retarget = a.Goal != Goal.Investigate || a.TargetEntity != track.Entity
                || Vector2.DistanceSquared(a.PathGoal, track.Position) > 16f;
            if (retarget)
            {
                if (_pathBudget <= 0)
                {
                    a.NeedsDecision = true; // try again next tick
                    return;
                }
                _pathBudget--;
                Stats.PathRequests++;
                if (!_map.FindPath(Feet(a), new Vector3(track.Position, track.Height), a.Path, _options.MaxPathNodes))
                {
                    Stats.PathFailures++;
                    track.State = TrackState.Free;
                    a.NeedsDecision = true;
                    return;
                }
                a.PathIndex = 0;
                a.PathGoal = track.Position;
                a.HasSteer = false;
            }
            a.CompanyDrift = default; // ambient company: chasing is not company time
            a.Goal = Goal.Investigate;
            a.TargetTrack = remembered;
            a.TargetEntity = track.Entity;
            return;
        }

        if (camp > objective && camp > hunt && camp > 0)
        {
            if (a.Goal != Goal.Camp)
                a.HasSteer = false;
            a.CompanyDrift = default; // ambient company: a camper is exempt
            a.Goal = Goal.Camp;
            return;
        }

        if (hunt > objective && hunt > 0 && !staring)
        {
            if (a.Goal != Goal.Hunt)
                a.HasSteer = false;
            SpacingBias(a, position);
            a.Goal = Goal.Hunt;
            return;
        }

        if (site && a.Role == Role.Defender && HoldsStructure(a))
        {
            // Holding the front line, or another of its side's structures, instead of the objective (World.Front.cs).
            if (a.Goal != Goal.Guard)
            {
                a.HasSteer = false;
                a.HasPost = false;
            }
            SpacingBias(a, position);
            a.Goal = Goal.Guard;
            return;
        }

        if (site)
        {
            if (a.Goal != Goal.Objective)
            {
                a.HasSteer = false;
                a.HasPost = false;
            }
            a.Flow = _sites[a.Site].Flow;
            // On the way there too, a side spreads out.
            SpacingBias(a, position);
            a.Goal = Goal.Objective;
            return;
        }

        if (roam)
        {
            // Getting ready after a spawn: a dawdling
            // player stands before wandering off. Somewhere to be — a fight
            // (above), a chase, a hunt, a camp or an objective — is not kept
            // waiting by the beat.
            if (_now < a.SpawnReadyUntil)
            {
                a.Goal = Goal.None;
                return;
            }
            SpacingBias(a, position);
            if (a.RoamTarget < 0 || a.Goal != Goal.Roam)
                PickRoamTarget(a, position, own: false);
            a.Goal = Goal.Roam;
            return;
        }

        if (objective > 0)
        {
            ref Zone zone = ref _zones[a.Zone];
            float d = Vector2.Distance(position, zone.Position);
            Goal next = d < zone.Radius * 0.7f ? Goal.Hold
                : a.Goal == Goal.Hold && d < zone.Radius * 1.1f ? Goal.Hold
                : Goal.GoZone;
            if (next != a.Goal || a.Flow != _zoneFlow[a.Zone])
            {
                a.Flow = _zoneFlow[a.Zone];
                a.HasSteer = false;
                a.HasHoldPoint = false;
            }
            a.Goal = next;
            return;
        }
        a.Goal = Goal.None;
    }
}
