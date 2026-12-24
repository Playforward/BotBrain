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

    /// <summary>The match's goals, all of them; a kind this brain has no play for is left alone and named in <see cref="SkippedGoals"/>.</summary>
    public void SetGoals(GoalsMessage goals)
    {
        RecordJson(BlockObjectives, goals);
        ObjectivesMessage message = ObjectivesMessage.Of(goals);
        SkippedGoals = message.Skipped;
        SetObjectives(message);
    }

    /// <summary>The kinds of goal the body last sent that this brain does not play.</summary>
    public IReadOnlyList<string> SkippedGoals { get; private set; } = [];

    private void SetObjectives(ObjectivesMessage message)
    {
        long start = Stopwatch.GetTimestamp();
        _waysLayout++; // fields being worked out are for the last ones (World.Barriers.cs)
        List<Zone> zones = [];
        foreach (ObjectiveInfo info in message.Objectives)
        {
            if (info.Primitive == "hold_zone")
                zones.Add(new Zone { Id = info.Id, Position = new Vector2(info.X, info.Y), Height = info.Z, Radius = info.Radius, Owner = info.OwnerTeam });
        }
        _zones = [.. zones];
        MeasureMatch(message); // how long it lasts (World.Rulers.cs)
        SetRace(message); // a match won by a score (World.Race.cs)
        SetCourse(message); // checkpoints to race round (World.Racing.cs)
        SetHandCarry(message); // things carried on foot (World.HandCarry.cs)
        SetSites(message);
        SetRepairs(message); // gear work (World.Gear.cs)
        SetLanes(message); // whose area each is (World.Lanes.cs)
        MeasureLineWalks(); // which structures come before which objective (World.Routes.cs)
        // Which ways each side's enemies come at each objective (guards face them): long route searches,
        // so done now, not on the first guard's tick mid-match (a 120-400 ms stall on Syr Darya).
        // Read back from each objective's flow field, one objective per core (World.Objectives.cs SetApproaches).
        SetApproaches([.. _map.PointsOf(MapPointKind.Spawn).Select(p => p.Team).Distinct()]);
        FlowField[] zoneFlow = new FlowField[_zones.Length];
        NavOverlaySnapshot? snap = NavOverlay;
        Parallel.For(0, zoneFlow.Length, i => zoneFlow[i] = _map.BuildFlowField(new Vector3(_zones[i].Position, _zones[i].Height), snap));
        _zoneFlow = zoneFlow;
        BuildSideZones();
        // One route search now, so its compile and scratch buffers are paid for before the match.
        if (_zones.Length > 1)
            MapFindPath(new Vector3(_zones[0].Position, _zones[0].Height), new Vector3(_zones[^1].Position, _zones[^1].Height), [], _options.MaxPathNodes);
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
        OnCourseEvent(id, flags);
        OnRepairEvent(id, owner, progress);
        for (int i = 0; i < _zones.Length; i++)
        {
            if (_zones[i].Id == id)
            {
                int was = _zones[i].Owner;
                _zones[i].Owner = owner;
                if (owner != was && owner != 255)
                {
                    OnFlowObjectiveFlip((byte)owner, _zones[i].Position);
                    ZoneTaken(i, owner); // World.ZonePlans.cs
                }
            }
        }
    }

    private void AssignSquad(Agent agent)
    {
        Squad? squad = PartySquadFor(agent);
        if (squad is null)
        {
            foreach (Squad s in _squads)
            {
                if (s.Team == agent.Team && s.Members.Count < _squadSize)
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
            if (s.Members.Count < _squadSize)
                return s;
            full ??= s;
        }
        if (full is null)
            return null;
        // A squad with room for the party as it stands: an existing one, or
        // a fresh one (squads are created on demand, so the next eight may
        // not exist yet).
        Squad? into = _squads.FirstOrDefault(s => s.Team == agent.Team && s.Members.Count + party.Members.Count <= _squadSize);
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
                    if (a.Goal == Goal.Roam && a.SimRng.NextFloat() < ObeyOrder(a))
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
            a.Zone = a.SimRng.NextFloat() < (a.LoneWolf ? 1f : (1f - a.P.Obedience) * 0.5f)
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
        float band = 12f * PaceT.Room * a.P.SpaceKeep * (a.LoneWolf ? _tuning.Social.LoneWolfSpace : 1f);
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

    internal static bool SeesAnyone(Agent a)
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
        // The trace the live inspector shows (World.Recording.cs, block 15):
        // when this decision was taken, which rule settled it, and, when the
        // options were weighed, every option's score.
        a.DecidedAt = _now;
        a.ScoreCount = 0;
        a.Why = "";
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
            a.Why = "in a seat";
            DecideSeated(a, position);
            return;
        }

        a.SocialBias = _social.ComputeBias(this, a);
        a.Bias = DecisionEngine.ComputeBias(a, _tuning, a.SocialBias.HoldMult);
        ApplyIndividualityBias(a, ref a.Bias); // tonight, this match's agenda, a late collapse (World.Agendas.cs)

        // Emergency preemption 1: pinned down in cover.
        if (a.HasCover && StayInCover(a) && !Pushing(a) && !(a.CoverPeeking && SeesAnyone(a)))
        {
            a.Why = "pinned, staying in cover";
            SetGoal(a, Goal.Cover);
            return;
        }

        // Emergency preemption 2: nearest visible enemy (with stick-interact, bypass, break-off, and close-support checks).
        int visible = -1;
        float nearest = float.MaxValue;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State != TrackState.Visible)
                continue;
            if (a.P.Cast == CastKind.Holder && a.Role == Role.Defender && track.Distance > _tuning.Combat.HolderEngageRange)
                continue;
            if (LetsThemBe(a, ref track)) // too far off to bother with (World.FightStyles.cs)
            {
                Stats.LetBe++;
                continue;
            }
            float anger = EdgeOf(a, track.Entity, RelationKind.Anger);
            float d = track.Distance
                * (a.Goal == Goal.Engage && track.Entity == a.TargetEntity ? 0.6f : 1f)
                * (Finishing(a, track) ? 4f : 1f) // anyone upright comes before the body on the ground
                * (1f - 0.45f * anger);
            if (d < nearest)
            {
                nearest = d;
                visible = t;
            }
        }
        if (visible >= 0)
        {
            ref Track held = ref a.Tracks[visible];
            if (StickInteract(a, position, ref held))
                return;
            if (CarrierRunsOn(a, position, ref held)) // World.HandCarry.cs
                return;
            if (a.Interacting && a.Goal == Goal.Objective)
                Stats.InteractBailed++;
            if (ShouldBypassSideSkirmish(a, position, ref held))
                return;
            // Out of rounds, nothing to fall back on: off for ammunition, or out of sight (World.Supply.cs).
            if (DryBreakOff(a, position, ref held))
                return;
            byte hp = _entities[a.EntityIndex].Health;
            bool pushingHealthy = Pushing(a) && (hp == 255 || hp / 254f >= CommitT.PushBreakOffHealth);
            if (HolderBreakOff(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity, nearest)
                || (!pushingHealthy && a.Collapse != CollapseResponse.DesperatePush && VeteranBreakOff(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity, nearest))
                || StatProtectorBreakOff(a, nearest))
            {
                a.Why = "enemy in sight, breaking off";
                return;
            }
            if (SupportGoesFirst(a, position, nearest, out uint supportPatient))
            {
                a.Why = "enemy in sight, but a teammate needs help first";
                if (a.Goal != Goal.Assist || a.AssistEntity != supportPatient)
                {
                    a.Path.Clear();
                    a.HuntFlow = null;
                    a.AssistAtSince = double.NaN;
                }
                a.JobAt = _now;
                a.AssistEntity = supportPatient;
                SetGoal(a, Goal.Assist);
                return;
            }
            AddContact(a.Team, a.Tracks[visible].Position, seen: true, z: a.Tracks[visible].Height);
            a.Why = "enemy in sight";
            SetGoal(a, Goal.Engage);
            a.TargetTrack = visible;
            a.TargetEntity = a.Tracks[visible].Entity;
            return;
        }

        // Emergency preemption 3: keep combat commitment briefly through brief occlusion.
        if (a.Goal == Goal.Engage && a.TargetEntity != 0)
        {
            int held = FindTrack(a, a.TargetEntity);
            if (held >= 0 && a.Tracks[held].State is TrackState.Lost or TrackState.Noticing)
            {
                float holdS = CanBushSuppress(a, ref a.Tracks[held])
                    ? MathF.Max(a.Bias.EngageHoldS, ConcealT.BushSuppressMaxS)
                    : a.Bias.EngageHoldS;
                if (_now - a.Tracks[held].SeenAt < holdS)
                {
                    a.Why = "target just out of sight, staying on it";
                    a.TargetTrack = held;
                    return;
                }
            }
        }

        // A downed enemy in view, nobody upright in sight: some finish it off (World.Finishing.cs).
        if (ConsiderFinish(a, position))
            return;

        // Mounted gun of its own side close by.
        if (VehiclesActive && !Pushing(a) && ConsiderGun(a, position))
        {
            a.Why = "a gun of its own side close by";
            return;
        }

        int remembered = -1;
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Tracks[t].State == TrackState.Lost && (remembered < 0 || a.Tracks[t].SeenAt > a.Tracks[remembered].SeenAt))
                remembered = t;
        }
        bool staring = a.GazerPause && a.Goal == Goal.Roam && _now < a.GazerUntil;
        float chase = 0;
        if (remembered >= 0)
        {
            float freshness = 1f - (float)((_now - a.Tracks[remembered].SeenAt) / a.P.MemorySeconds);
            chase = (0.35f + 0.5f * a.P.Aggression) * MathF.Max(0, freshness) * a.SocialBias.ChaseMult
                * RaceChase(a, a.Tracks[remembered].Entity); // World.Race.cs
            if (a.Goal == Goal.Investigate)
                chase *= 1.15f;
        }
        if (_sites.Length > 0)
        {
            EnsureRole(a);
            if (!_rolesBalanced)
            {
                bool all = true;
                foreach (Agent o in _agents)
                    all &= o.Role != Role.None;
                if (all)
                {
                    BalanceRoles();
                    AlignPartyRoles(); // World.Company.cs
                }
            }
            if (_now >= a.SiteReviewAt || _now >= a.SiteRecheckAt || CompanySite(a) is var with && with >= 0 && with != a.Site)
                ReviewSite(a, position);
        }
        ConsiderCompany(a, position); // its friends (World.Company.cs)
        ReviewPlan(a, position); // what it is set on for the next minute or two (World.Plans.cs)
        bool site = PlaysSite(a);
        bool errand = site && OnOwnErrand(a, position); // off on its own for a while (World.Feelings.cs)
        if (errand)
            site = false;
        bool roam = _zones.Length == 0 && !site && EnsureRoamFields();
        float objective = roam ? 0.45f : site ? SitePull(a) : _zones.Length > 0 && a.Zone >= 0 ? 0.45f + 0.3f * a.P.Obedience : 0;
        if (a.Goal is Goal.GoZone or Goal.Hold or Goal.Roam or Goal.Objective)
            objective *= 1.15f;

        ConsiderVehicleHunt(a, position);
        ConsiderSpawnPress(a, position); // a winning side's bold push the enemy spawn (World.Pushes.cs)
        ApplyCalloutMark(a, position);
        float hunt = HuntScore(a);
        if (site && hunt > 0 && a.Hunt is not (HuntReason.Vehicle or HuntReason.Company) && Vector2.Distance(a.HuntPoint, _sites[a.Site].Stand) > FarFromSite)
            hunt *= PlanHunt(a, position) ? 1f : FarHuntShare(a);
        if (site)
            objective *= PlanObjectiveMult(a, position);
        else if (_zones.Length > 0)
            objective *= ZonePlanMult(a); // World.ZonePlans.cs
        float camp = CampScore(a);
        if (a.Hunt == HuntReason.Company)
        {
            objective *= 0.4f;
            camp *= 0.4f;
        }

        float assist = AssistScore(a, position, out uint patient);
        float repair = RepairScore(a, position, out int structure);
        int chargeSite = -1;
        bool defuse = false;
        bool chargeThink = _repairs.Length > 0 && (_now >= a.NextChargeThinkAt || a.Goal == Goal.Charge);
        float charge = chargeThink ? ChargeScore(a, position, out chargeSite, out defuse) : 0;

        // Off by itself for a job, or with its friend (World.Company.cs); one in hand is finished.
        if (CompanyLead(a) is { } lead)
        {
            if (a.Goal != Goal.Repair && (uint)structure < (uint)_repairs.Length)
                repair *= AwayFromFriend(lead, _repairs[structure].Position);
            if (a.Goal != Goal.Charge && !defuse && (uint)chargeSite < (uint)_repairs.Length)
                charge *= AwayFromFriend(lead, _repairs[chargeSite].Position);
            if (a.CampSpot >= 0)
                camp *= AwayFromFriend(lead, _campPoints![a.CampSpot].Position);
        }

        Goal objectiveGoal = site ? (a.Goal == Goal.Guard ? Goal.Guard : Goal.Objective)
            : roam ? Goal.Roam
            : (a.Goal is Goal.Hold or Goal.GoZone ? a.Goal : Goal.GoZone);

        // Pushing in behind a teammate's grenade (World.Pushes.cs): the objective, not a chase or a camp.
        if (Pushing(a))
        {
            objective *= 1.6f;
            hunt *= 0.4f;
            camp *= 0.3f;
            chase *= 0.5f;
        }

        float supply = SupplyScore(a, position, out uint supplyPoint); // ammunition (World.Supply.cs)

        bool carrying = _handCarry.Length > 0;
        Span<GoalCandidate> candidates = stackalloc GoalCandidate[carrying ? 9 : 8];
        candidates[0] = new GoalCandidate { Goal = Goal.Repair, Score = repair, IntPayload = structure };
        candidates[1] = new GoalCandidate { Goal = Goal.Assist, Score = assist, EntityPayload = patient };
        candidates[2] = new GoalCandidate { Goal = Goal.Charge, Score = charge, IntPayload = chargeSite, FlagPayload = defuse };
        candidates[3] = new GoalCandidate { Goal = objectiveGoal, Score = objective * (roam ? 1f : a.Bias.ObjectiveMult) };
        candidates[4] = new GoalCandidate { Goal = Goal.Hunt, Score = !staring ? hunt * a.Bias.HuntMult : 0f };
        candidates[5] = new GoalCandidate { Goal = Goal.Camp, Score = camp * a.Bias.CampMult };
        candidates[6] = new GoalCandidate { Goal = Goal.Investigate, Score = !staring ? chase * a.Bias.ChaseMult : 0f };
        candidates[7] = new GoalCandidate { Goal = Goal.Resupply, Score = supply, EntityPayload = supplyPoint };
        if (carrying) // World.HandCarry.cs
            candidates[8] = new GoalCandidate { Goal = Goal.Carry, Score = HandCarryScore(a, position, out int thing), IntPayload = thing };

        int winnerIdx = DecisionEngine.PickBest(candidates, a.Goal, a.Bias.Hysteresis);
        for (int c = 0; c < candidates.Length && c < a.ScoreGoals.Length; c++)
        {
            a.ScoreGoals[c] = candidates[c].Goal;
            a.Scores[c] = candidates[c].Score;
        }
        a.ScoreCount = (byte)Math.Min(candidates.Length, a.ScoreGoals.Length);
        a.Why = winnerIdx < 0 ? "nothing worth doing" : "weighed its options";
        if (winnerIdx < 0)
        {
            if (chargeThink && charge <= 0)
                a.NextChargeThinkAt = _now + a.SimRng.Range(3f, 6f);
            a.Bias.LastWinner = Goal.None;
            a.Bias.LastScore = 0f;
            SetGoal(a, Goal.None);
            return;
        }

        GoalCandidate winner = candidates[winnerIdx];
        a.Bias.LastWinner = winner.Goal;
        a.Bias.LastScore = winner.Score;
        if (chargeThink && winner.Goal != Goal.Charge && charge <= 0)
            a.NextChargeThinkAt = _now + a.SimRng.Range(3f, 6f);

        if (winner.Goal == Goal.Resupply)
        {
            StartSupply(a, winner.EntityPayload);
            return;
        }
        if (winner.Goal == Goal.Carry)
        {
            StartCarry(a, winner.IntPayload);
            return;
        }
        if (winner.Goal == Goal.Charge)
        {
            StartCharge(a, winner.IntPayload, winner.FlagPayload);
            return;
        }
        if (winner.Goal == Goal.Repair)
        {
            if (a.Goal != Goal.Repair || a.RepairSite != winner.IntPayload)
            {
                a.Path.Clear();
                a.HuntFlow = null;
                if (a.RepairSite != winner.IntPayload || _now - a.JobAt >= 12)
                {
                    Stats.RepairsStarted++;
                    if (winner.IntPayload >= VehicleSiteBase)
                        Stats.VehicleRepairsStarted++;
                }
            }
            a.JobAt = _now;
            a.RepairSite = winner.IntPayload;
            SetGoal(a, Goal.Repair);
            return;
        }
        if (winner.Goal == Goal.Assist)
        {
            if (a.Goal != Goal.Assist || a.AssistEntity != winner.EntityPayload)
            {
                a.Path.Clear();
                a.HuntFlow = null;
                a.AssistAtSince = double.NaN;
                if (a.AssistEntity != winner.EntityPayload || _now - a.JobAt >= 12)
                    Stats.AssistsStarted++;
            }
            a.JobAt = _now;
            a.AssistEntity = winner.EntityPayload;
            SetGoal(a, Goal.Assist);
            return;
        }
        if (winner.Goal == Goal.Investigate)
        {
            ref Track track = ref a.Tracks[remembered];
            bool retarget = a.Goal != Goal.Investigate || a.TargetEntity != track.Entity
                || Vector2.DistanceSquared(a.PathGoal, track.Position) > 16f;
            if (retarget)
            {
                if (_pathBudget <= 0)
                {
                    a.NeedsDecision = true;
                    return;
                }
                _pathBudget--;
                Stats.PathRequests++;
                if (!MapFindPath(Feet(a), new Vector3(track.Position, track.Height), a.Path, _options.MaxPathNodes, team: a.Team))
                {
                    Stats.PathFailures++;
                    track.State = TrackState.Free;
                    a.NeedsDecision = true;
                    return;
                }
                a.PathIndex = 0;
                a.PathGoal = track.Position;
            }
            SetGoal(a, Goal.Investigate);
            a.TargetTrack = remembered;
            a.TargetEntity = track.Entity;
            return;
        }
        if (winner.Goal == Goal.Camp)
        {
            SetGoal(a, Goal.Camp);
            return;
        }
        if (winner.Goal == Goal.Hunt)
        {
            SpacingBias(a, position);
            SetGoal(a, Goal.Hunt);
            return;
        }

        // Objective / Guard / Roam / Zone winner: preserve the original role & zone selection exactly.
        if (FrontLineActive && site && a.Role == Role.Defender && HoldsStructure(a))
        {
            SetGoal(a, Goal.Guard);
            SpacingBias(a, position);
            return;
        }
        if (site)
        {
            SetGoal(a, Goal.Objective);
            a.Flow = SiteFlow(a.Site, a.Team);
            SpacingBias(a, position);
            return;
        }
        if (roam)
        {
            if (_now < a.SpawnReadyUntil)
            {
                SetGoal(a, Goal.None);
                return;
            }
            SpacingBias(a, position);
            if (a.RoamTarget < 0 || a.Goal != Goal.Roam)
                PickRoamTarget(a, position, own: false);
            SetGoal(a, Goal.Roam);
            if (errand)
                a.Why = "off on its own business for a while";
            return;
        }
        if (objective > 0)
        {
            ref Zone zone = ref _zones[a.Zone];
            float d = Vector2.Distance(position, zone.Position);
            Goal next = d < zone.Radius * 0.7f ? Goal.Hold
                : a.Goal == Goal.Hold && d < zone.Radius * 1.1f ? Goal.Hold
                : Goal.GoZone;
            if (next != a.Goal || a.Flow != ZoneFlow(a.Zone, a.Team))
            {
                a.Flow = ZoneFlow(a.Zone, a.Team);
                a.HasSteer = false;
                a.HasHoldPoint = false;
            }
            SetGoal(a, next);
            return;
        }
        SetGoal(a, Goal.None);
    }
}
