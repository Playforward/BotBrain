using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    private Rng _squadRng = new(77);

    internal void AssignSquad(Agent agent)
    {
        Squad? squad = PartySquadFor(agent);
        if (squad is null)
        {
            foreach (Squad s in _squads)
            {
                if (s.Team == agent.Team && s.Members.Count < Ctx.SquadSize)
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
        agent.Social.Squad = _squads.IndexOf(squad);
        squad.Members.Add(agent);
    }

    /// <summary>
    /// The squad a partied seat should join (SocialGroupSystem.cs):
    /// the one its party already shares when that has room; failing that, a
    /// squad with room for the whole party, taking the members already
    /// seated with it — so a party rides in one eight whenever the team's
    /// squads have the space, and splits only when they do not. Null for a
    /// solo, or when nothing fits and the default fill applies.
    /// </summary>
    private Squad? PartySquadFor(Agent agent)
    {
        if (agent.Social.Party < 0)
            return null;
        Party? party = Ctx.Parties.Find(p => p.Id == agent.Social.Party);
        if (party is null)
            return null;
        Squad? full = null;
        foreach (Agent m in party.Members)
        {
            if (m == agent || (uint)m.Social.Squad >= (uint)_squads.Count)
                continue;
            Squad s = _squads[m.Social.Squad];
            if (s.Team != agent.Team)
                continue;
            if (s.Members.Count < Ctx.SquadSize)
                return s;
            full ??= s;
        }
        if (full is null)
            return null;
        // A squad with room for the party as it stands: an existing one, or
        // a fresh one (squads are created on demand, so the next eight may
        // not exist yet).
        Squad? into = _squads.FirstOrDefault(s => s.Team == agent.Team && s.Members.Count + party.Members.Count <= Ctx.SquadSize);
        if (into is null)
        {
            into = new Squad(agent.Team, _squads.Count(s => s.Team == agent.Team));
            _squads.Add(into);
        }
        foreach (Agent m in party.Members)
        {
            if (m == agent || (uint)m.Social.Squad >= (uint)_squads.Count)
                continue;
            _squads[m.Social.Squad].Members.Remove(m);
            into.Members.Add(m);
            m.Social.Squad = _squads.IndexOf(into);
        }
        return into;
    }
    /// <summary>
    /// Once a second: spread each team's squads over the zones, twice as many
    /// on zones the team does not hold as on ones it does.
    /// </summary>
    internal void UpdateSquads()
    {
        if (_zones.Length == 0)
        {
            // Nothing to capture: each squad heads for a point where a fight is likely for a while, then
            // another, and sooner if the team is fighting somewhere else.
            if (!Nav.EnsureRoamFields())
                return;
            foreach (Squad s in _squads)
            {
                // A squad with a leader's order goes where it was told (ShooterModule.Leaders.cs).
                if (Ctx.ChainKnown && Ctx.OrderOf(s).Active && s.RoamTarget >= 0)
                    continue;
                if (s.RoamTarget >= 0 && _now < s.RoamUntil && !FightMovedAway(s))
                    continue;
                int pick = ChooseRoamPoint(s.Team, 0.5f, ref _squadRng, null, s.RoamTarget);
                s.RoamTarget = pick >= 0 ? pick : _squadRng.NextInt(_roamPoints.Length);
                s.RoamSince = _now;
                s.RoamUntil = _now + _squadRng.Range(40f, 90f);
                // The squad is moving on: those who follow orders drop what they were heading for.
                // A lone wolf takes no orders (SocialGroupSystem.cs).
                foreach (Agent a in s.Members)
                {
                    if (a.Goal == Goal.Roam && a.SimRng.NextFloat() < a.Mind.ObeyOrder)
                    {
                        a.Objectives.RoamTarget = -1;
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
                int planned = _tuning.TeamPlanner.Enabled ? PlannedZone(s) : -1; // its members hear of it one by one (ShooterModule.TeamPlan.cs)
                if (s.Zone < 0)
                    SetSquadZone(s, planned >= 0 ? planned : s.Index % _zones.Length);
                else if (planned >= 0)
                    s.Zone = planned;
                have[s.Zone]++;
            }
            if (squads == 0)
                continue;
            float total = 0;
            if (_tuning.TeamPlanner.Enabled)
                continue; // the squads were shared out already (TeamPlanner.cs)
            for (int z = 0; z < _zones.Length; z++)
                total += _zones[z].Owner == team ? 1 : 2;
            for (int z = 0; z < _zones.Length; z++)
                want[z] = (int)MathF.Round(squads * (_zones[z].Owner == team ? 1 : 2) / total);
            foreach (Squad s in _squads)
            {
                if (s.Team != team || have[s.Zone] <= want[s.Zone])
                    continue;
                if (Ctx.ChainKnown && Ctx.OrderOf(s) is { Active: true, Zone: >= 0 })
                    continue; // ordered there by its leader (ShooterModule.Leaders.cs)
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
            // A lone wolf ignores it outright (SocialGroupSystem.cs) —
            // for the zone order only; its objective behaviour is unchanged.
            // The draw is consumed either way, so the stream is untouched.
            a.Objectives.Zone = a.SimRng.NextFloat() < (a.Social.LoneWolf ? 1f : (1f - a.Mind.Obedience) * 0.5f)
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
        a.Nav.SpacingBias = default;
        // SpaceKeep: how much room this bot keeps from a
        // co-traveler. It scales the 12 m band (co-travelers 5–15 m apart)
        // and nothing else; the hard 1.5 m give-way rule in ShooterModule.Space.cs
        // is untouched. A lone wolf (SocialGroupSystem.cs) keeps
        // markedly more: company within about 10 m is crowded for it, so
        // its band widens by LoneWolfSpace [guess].
        float band = 12f * PaceT.Room * a.Mind.SpaceKeep * (a.Social.LoneWolf ? _tuning.Social.LoneWolfSpace : 1f);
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
        // wolf (SocialGroupSystem.cs) is the exception — company is
        // company whether it moves or not, so it keeps its wider band from
        // standing teammates too (its goal: fewer people near it).
        if (mate < 0 || (!mateMoving && !a.Social.LoneWolf))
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
        Vector2 side = new Vector2(away.Y, -away.X) * a.Mind.PassingSide;
        Vector2 push = headOn ? away * 0.3f + side : away;
        a.Nav.SpacingBias = push * (1f - distance / band);
    }

    /// <summary>
    /// Picks what the agent is trying to do: fight what it sees, chase what it
    /// remembers, or play the objective. Scored, with the current goal
    /// favoured so it does not flip on small changes.
    /// </summary>
    private void Decide(Agent a)
    {
        Vector2 position = PositionOf(a.EntityIndex);
        Mind.WeighMood(a);
        Mind.GlanceAtMap(a, position); // Mind/PrivateBeliefSystem.cs
        a.Bias = DecisionEngine.ComputeBias(a, _tuning, a.SocialBias.HoldMult);
        Mind.ApplyIndividualityBias(a, ref a.Bias); // tonight, this match's agenda, a late collapse (MindSystem.Agendas.cs)

        // Hands on the work: that is finished first, then the fight (ShooterModule.Objectives.cs).
        if (FinishesWork(a, position))
            return;

        // Emergency preemption 1: pinned down in cover.
        if (a.Combat.HasCover && StayInCover(a) && !Ctx.Pushing(a) && !(a.Combat.CoverPeeking && SeesAnyone(a)))
        {
            a.Trace.Why = "pinned, staying in cover";
            SetGoal(a, Goal.Cover);
            return;
        }

        // Emergency preemption 2: nearest visible enemy (with stick-interact, bypass, break-off, and close-support checks).
        int visible = -1;
        float nearest = float.MaxValue;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            if (track.State != TrackState.Visible)
                continue;
            if (a.Mind.Cast == CastKind.Holder && a.Objectives.Role == Role.Defender && track.Distance > _tuning.Combat.HolderEngageRange)
                continue;
            if (LetsThemBe(a, ref track)) // too far off to bother with (ShooterModule.FightStyles.cs)
            {
                Stats.LetBe++;
                continue;
            }
            float anger = a.Mind.EdgeOf(track.Entity, RelationKind.Anger);
            float d = track.Distance
                * (a.Goal == Goal.Engage && track.Entity == a.TargetEntity ? HoldsOnTo(a) : 1f)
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
            ref Track held = ref a.Perception.Tracks[visible];
            if (StickInteract(a, position, ref held))
                return;
            if (CarrierRunsOn(a, position, ref held)) // ShooterModule.HandCarry.cs
                return;
            if (a.Objectives.Interacting && a.Goal == Goal.Objective)
                Stats.InteractBailed++;
            if (ShouldBypassSideSkirmish(a, position, ref held))
                return;
            // Out of rounds, nothing to fall back on: off for ammunition, or out of sight (ShooterModule.Supply.cs).
            if (DryBreakOff(a, position, ref held))
                return;
            if (Vehicles.DuckIn(a, position, held.Position)) // VehicleRacingModule.Refill.cs
            {
                a.Trace.Why = "badly hurt, getting inside";
                return;
            }
            byte hp = _entities[a.EntityIndex].Health;
            bool pushingHealthy = Ctx.Pushing(a) && (hp == 255 || hp / 254f >= CommitT.PushBreakOffHealth);
            if (ThinksBetterOfIt(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity, held.Distance)) // ShooterModule.Thinking.cs
            {
                a.Trace.Why = "enemy in sight, breaking off";
                return;
            }
            if (ThinksOn && a.Goal == Goal.Engage && held.Entity == a.TargetEntity)
                nearest *= 0.6f / HoldsOnTo(a); // how hard it holds on to them is no distance
            if (!TooProudToLeave(a) && !SeesItThrough(a, held.Distance) && (HolderBreakOff(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity, nearest)
                || (!pushingHealthy && a.Mind.Collapse != CollapseResponse.DesperatePush && VeteranBreakOff(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity, nearest))
                || Mind.StatProtectorBreakOff(a, nearest)))
            {
                a.Trace.Why = "enemy in sight, breaking off";
                return;
            }
            if (SupportGoesFirst(a, position, nearest, out uint supportPatient))
            {
                a.Trace.Why = "enemy in sight, but a teammate needs help first";
                if (a.Goal != Goal.Assist || a.Work.AssistEntity != supportPatient)
                {
                    a.Nav.Path.Clear();
                    a.Nav.HuntFlow = null;
                    a.Work.AssistAtSince = double.NaN;
                }
                a.Work.JobAt = _now;
                a.Work.AssistEntity = supportPatient;
                SetGoal(a, Goal.Assist);
                return;
            }
            AddContact(a.Team, a.Perception.Tracks[visible].Position, seen: true, z: a.Perception.Tracks[visible].Height, by: a);
            ConsiderBackstab(a, position, ref held); // ShooterModule.SideQuests.cs
            a.Trace.Why = "enemy in sight";
            SetGoal(a, Goal.Engage);
            a.TargetTrack = visible;
            a.TargetEntity = a.Perception.Tracks[visible].Entity;
            return;
        }

        // Emergency preemption 3: keep combat commitment briefly through brief occlusion.
        if (a.Goal == Goal.Engage && a.TargetEntity != 0)
        {
            int held = FindTrack(a, a.TargetEntity);
            if (held >= 0 && a.Perception.Tracks[held].State is TrackState.Lost or TrackState.Noticing)
            {
                float holdS = CanBushSuppress(a, ref a.Perception.Tracks[held])
                    ? MathF.Max(a.Bias.EngageHoldS, ConcealT.BushSuppressMaxS)
                    : a.Bias.EngageHoldS;
                if (_now - a.Perception.Tracks[held].SeenAt < holdS * HoldsOnFor(a))
                {
                    a.Trace.Why = "target just out of sight, staying on it";
                    a.TargetTrack = held;
                    return;
                }
            }
        }

        // A downed enemy in view, nobody upright in sight: some finish it off (ShooterModule.Finishing.cs).
        if (ConsiderFinish(a, position))
            return;

        // Mounted gun of its own side close by.
        if (Ctx.VehiclesActive && !Ctx.Pushing(a) && Vehicles.ConsiderGun(a, position))
        {
            a.Trace.Why = "a gun of its own side close by";
            return;
        }

        int remembered = -1;
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Perception.Tracks[t].State == TrackState.Lost && (remembered < 0 || a.Perception.Tracks[t].SeenAt > a.Perception.Tracks[remembered].SeenAt))
                remembered = t;
        }
        bool staring = a.Quirk.GazerPause && a.Goal == Goal.Roam && _now < a.Quirk.GazerUntil;
        float chase = 0;
        if (remembered >= 0)
        {
            float freshness = 1f - (float)((_now - a.Perception.Tracks[remembered].SeenAt) / a.Mind.MemorySeconds);
            chase = (0.35f + 0.5f * a.Mind.Aggression) * MathF.Max(0, freshness) * a.SocialBias.ChaseMult
                * RaceChase(a, a.Perception.Tracks[remembered].Entity); // ShooterModule.Race.cs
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
                    all &= o.Objectives.Role != Role.None;
                if (all)
                {
                    BalanceRoles();
                    AlignPartyRoles(); // ShooterModule.Company.cs
                }
            }
            if (_now >= a.Objectives.SiteReviewAt || _now >= a.Objectives.SiteRecheckAt || CompanySite(a) is var with && with >= 0 && with != a.Objectives.Site || PlanIsNews(a))
                ReviewSite(a, position);
        }
        if (_zones.Length > 1)
            ConsiderZone(a); // the one its side wants it at (ShooterModule.TeamPlan.cs)
        ConsiderPart(a, position); // at a fight with its friends (ShooterModule.FriendRoles.cs)
        ConsiderCompany(a, position); // its friends (ShooterModule.Company.cs)
        ReviewQuest(a, position); // something of its own (ShooterModule.SideQuests.cs)
        ReviewPlan(a, position); // what it is set on for the next minute or two (ShooterModule.Plans.cs)
        bool site = PlaysSite(a);
        bool errand = site && OnOwnErrand(a, position); // off on its own for a while (MindSystem.Feelings.cs)
        if (errand)
            site = false;
        bool roam = _zones.Length == 0 && !site && Nav.EnsureRoamFields();
        float objective = roam ? 0.45f : site ? SitePull(a) : _zones.Length > 0 && a.Objectives.Zone >= 0 ? 0.45f + 0.3f * a.Mind.Obedience : 0;
        if (a.Goal is Goal.GoZone or Goal.Hold or Goal.Roam or Goal.Objective)
            objective *= 1.15f;

        ConsiderVehicleHunt(a, position);
        ConsiderSpawnPress(a, position); // a winning side's bold push the enemy spawn (ShooterModule.Pushes.cs)
        Callouts.ApplyCalloutMark(a, position);
        float hunt = HuntScore(a);
        if (site && hunt > 0 && a.Hunting.Reason is not (HuntReason.Vehicle or HuntReason.Company) && Vector2.Distance(a.Hunting.Point, _sites[a.Objectives.Site].Stand) > FarFromSite)
            hunt *= PlanHunt(a, position) || OnQuestLeg(a) ? 1f : FarHuntShare(a);
        if (site)
            objective *= PlanObjectiveMult(a, position);
        else if (_zones.Length > 0)
            objective *= ZonePlanMult(a); // ShooterModule.ZonePlans.cs
        float camp = CampScore(a);
        if (a.Hunting.Reason == HuntReason.Company)
        {
            objective *= 0.4f;
            camp *= 0.4f;
        }

        float assist = AssistScore(a, position, out uint patient);
        float repair = RepairScore(a, position, out int structure);
        int chargeSite = -1;
        bool defuse = false;
        bool chargeThink = _repairs.Length > 0 && (_now >= a.Objectives.NextChargeThinkAt || a.Goal == Goal.Charge);
        float charge = chargeThink ? ChargeScore(a, position, out chargeSite, out defuse) : 0;

        // Off by itself for a job, or with its friend (ShooterModule.Company.cs); one in hand is finished.
        if (a.Mind.CompanyLead is { } lead)
        {
            if (a.Goal != Goal.Repair && (uint)structure < (uint)_repairs.Length)
                repair *= Ctx.AwayFromFriend(lead, _repairs[structure].Position);
            if (a.Goal != Goal.Charge && !defuse && (uint)chargeSite < (uint)_repairs.Length)
                charge *= Ctx.AwayFromFriend(lead, _repairs[chargeSite].Position);
            if (a.Camping.Spot >= 0)
                camp *= Ctx.AwayFromFriend(lead, Ctx.CampPoints![a.Camping.Spot].Position);
        }

        Goal objectiveGoal = site ? (a.Goal == Goal.Guard ? Goal.Guard : Goal.Objective)
            : roam ? Goal.Roam
            : (a.Goal is Goal.Hold or Goal.GoZone ? a.Goal : Goal.GoZone);

        // Pushing in behind a teammate's grenade (ShooterModule.Pushes.cs): the objective, not a chase or a camp.
        if (Ctx.Pushing(a))
        {
            objective *= 1.6f;
            hunt *= 0.4f;
            camp *= 0.3f;
            chase *= 0.5f;
        }

        float supply = SupplyScore(a, position, out uint supplyPoint); // ammunition (ShooterModule.Supply.cs)

        float heal = Vehicles.HealWant(a, position, out uint shelter); // into a vehicle that heals (VehicleRacingModule.Refill.cs)

        bool carrying = Ctx.HandCarry.Length > 0;
        Span<GoalCandidate> candidates = stackalloc GoalCandidate[8 + (carrying ? 1 : 0) + (heal > 0 ? 1 : 0)];
        candidates[0] = new GoalCandidate { Goal = Goal.Repair, Score = repair, IntPayload = structure };
        candidates[1] = new GoalCandidate { Goal = Goal.Assist, Score = assist, EntityPayload = patient };
        candidates[2] = new GoalCandidate { Goal = Goal.Charge, Score = charge, IntPayload = chargeSite, FlagPayload = defuse };
        candidates[3] = new GoalCandidate { Goal = objectiveGoal, Score = objective * (roam ? 1f : a.Bias.ObjectiveMult) };
        candidates[4] = new GoalCandidate { Goal = Goal.Hunt, Score = !staring ? hunt * a.Bias.HuntMult : 0f };
        candidates[5] = new GoalCandidate { Goal = Goal.Camp, Score = camp * a.Bias.CampMult };
        candidates[6] = new GoalCandidate { Goal = Goal.Investigate, Score = !staring ? chase * a.Bias.ChaseMult : 0f };
        candidates[7] = new GoalCandidate { Goal = Goal.Resupply, Score = supply, EntityPayload = supplyPoint };
        if (carrying) // ShooterModule.HandCarry.cs
            candidates[8] = new GoalCandidate { Goal = Goal.Carry, Score = HandCarryScore(a, position, out int thing), IntPayload = thing };
        if (heal > 0)
            candidates[^1] = new GoalCandidate { Goal = Goal.Mount, Score = heal, EntityPayload = shelter };

        CountTurningBack(a, position, candidates, remembered); // ShooterModule.Circling.cs
        int winnerIdx = DecisionEngine.PickBest(candidates, a.Goal, a.Bias.Hysteresis);
        winnerIdx = KeepsAtIt(a, position, candidates, winnerIdx, remembered); // ShooterModule.Circling.cs
        for (int c = 0; c < candidates.Length && c < a.Trace.ScoreGoals.Length; c++)
        {
            a.Trace.ScoreGoals[c] = candidates[c].Goal;
            a.Trace.Scores[c] = candidates[c].Score;
        }
        a.Trace.ScoreCount = (byte)Math.Min(candidates.Length, a.Trace.ScoreGoals.Length);
        a.Trace.Why = winnerIdx < 0 ? "nothing worth doing" : "weighed its options";
        if (winnerIdx < 0)
        {
            if (chargeThink && charge <= 0)
                a.Objectives.NextChargeThinkAt = _now + a.SimRng.Range(3f, 6f);
            a.Bias.LastWinner = Goal.None;
            a.Bias.LastScore = 0f;
            SetGoal(a, Goal.None);
            return;
        }

        GoalCandidate winner = candidates[winnerIdx];
        a.Bias.LastWinner = winner.Goal;
        a.Bias.LastScore = winner.Score;
        if (chargeThink && winner.Goal != Goal.Charge && charge <= 0)
            a.Objectives.NextChargeThinkAt = _now + a.SimRng.Range(3f, 6f);

        if (winner.Goal is Goal.Resupply or Goal.Mount)
        {
            if (winner.Goal == Goal.Mount ? !Vehicles.StartRefill(a, winner.EntityPayload) : !StartSupply(a, winner.EntityPayload))
            {
                SetGoal(a, Goal.None); // no getting in there after all: something else, next time round
                a.NeedsDecision = true;
            }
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
            if (a.Goal != Goal.Repair || a.Objectives.RepairSite != winner.IntPayload)
            {
                a.Nav.Path.Clear();
                a.Nav.HuntFlow = null;
                if (a.Objectives.RepairSite != winner.IntPayload || _now - a.Work.JobAt >= 12)
                {
                    Stats.RepairsStarted++;
                    if (winner.IntPayload >= VehicleSiteBase)
                        Stats.VehicleRepairsStarted++;
                }
            }
            a.Work.JobAt = _now;
            a.Objectives.RepairSite = winner.IntPayload;
            SetGoal(a, Goal.Repair);
            return;
        }
        if (winner.Goal == Goal.Assist)
        {
            if (a.Goal != Goal.Assist || a.Work.AssistEntity != winner.EntityPayload)
            {
                a.Nav.Path.Clear();
                a.Nav.HuntFlow = null;
                a.Work.AssistAtSince = double.NaN;
                if (a.Work.AssistEntity != winner.EntityPayload || _now - a.Work.JobAt >= 12)
                    Stats.AssistsStarted++;
            }
            a.Work.JobAt = _now;
            a.Work.AssistEntity = winner.EntityPayload;
            SetGoal(a, Goal.Assist);
            return;
        }
        if (winner.Goal == Goal.Investigate)
        {
            ref Track track = ref a.Perception.Tracks[remembered];
            bool retarget = a.Goal != Goal.Investigate || a.TargetEntity != track.Entity
                || Vector2.DistanceSquared(a.Nav.PathGoal, track.Position) > 16f;
            if (retarget)
            {
                if (Ctx.PathBudget <= 0)
                {
                    a.NeedsDecision = true;
                    return;
                }
                Ctx.PathBudget--;
                Stats.PathRequests++;
                if (!Nav.MapFindPath(Feet(a), new Vector3(track.Position, track.Height), a.Nav.Path, Ctx.Options.MaxPathNodes, team: a.Team))
                {
                    Stats.PathFailures++;
                    track.State = TrackState.Free;
                    a.NeedsDecision = true;
                    return;
                }
                a.Nav.PathIndex = 0;
                a.Nav.PathGoal = track.Position;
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
        if (Ctx.FrontLineActive && site && a.Objectives.Role == Role.Defender && HoldsStructure(a))
        {
            SetGoal(a, Goal.Guard);
            SpacingBias(a, position);
            return;
        }
        if (site)
        {
            SetGoal(a, Goal.Objective);
            a.Nav.Flow = Nav.SiteFlow(a.Objectives.Site, a.Team);
            SpacingBias(a, position);
            return;
        }
        if (roam)
        {
            if (_now < a.Spawn.ReadyUntil)
            {
                SetGoal(a, Goal.None);
                return;
            }
            SpacingBias(a, position);
            if (a.Objectives.RoamTarget < 0 || a.Goal != Goal.Roam)
                PickRoamTarget(a, position, own: false);
            SetGoal(a, Goal.Roam);
            if (errand)
                a.Trace.Why = "off on its own business for a while";
            return;
        }
        if (objective > 0)
        {
            ref Zone zone = ref _zones[a.Objectives.Zone];
            float d = Vector2.Distance(position, zone.Position);
            Goal next = d < zone.Radius * 0.7f ? Goal.Hold
                : a.Goal == Goal.Hold && d < zone.Radius * 1.1f ? Goal.Hold
                : Goal.GoZone;
            if (next != a.Goal || a.Nav.Flow != Nav.ZoneFlow(a.Objectives.Zone, a.Team))
            {
                a.Nav.Flow = Nav.ZoneFlow(a.Objectives.Zone, a.Team);
                a.Nav.HasSteer = false;
                a.Nav.HasHoldPoint = false;
            }
            SetGoal(a, next);
            return;
        }
        SetGoal(a, Goal.None);
    }
}
