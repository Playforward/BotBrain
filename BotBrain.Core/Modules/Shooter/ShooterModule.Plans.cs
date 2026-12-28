using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Goals in three layers. The long one is what a player wants out of the match
/// (<see cref="MatchAgenda"/>, MindSystem.Agendas.cs). Here is the middle one: the
/// <see cref="PlanKind"/> it is set on for a minute or two because of that. The
/// short one is the <see cref="Goal"/> Decide weighs from moment to moment.
/// <para>A plan is more than a lean on the scores: a player off on a plan of its
/// own hardly considers its objective until the plan is done, has failed or is
/// given up. What keeps a side from falling apart: only so many of it are away
/// at once, only while enough others have the objective in hand
/// (<see cref="ShooterModule.CrewHasIt"/>), and most come back when it is being taken.</para>
/// <para>Draws are keyed hashes, never SimRng. All sizes [guess]. With
/// <c>individuality.plans.enabled</c> off nothing here runs.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>Whether its plan takes it away from the objective it was given.</summary>
    internal bool PlanAway(Agent a) => a.Plan.Kind switch
    {
        PlanKind.HuntPlayer or PlanKind.Raid or PlanKind.Prowl or PlanKind.Wander or PlanKind.CutOff or PlanKind.HoldArea => true,
        PlanKind.Patrol => PlaysSite(a) ? !Defends(a) : Ctx.PlaysZone(a),
        _ => false,
    };

    private bool Defends(Agent a) => StanceOf(a.Objectives.Site, a.Team) is Stance.Hold or Stance.Calm or Stance.Guard;

    /// <summary>Called back: its objective is being taken, and it is near enough or dutiful enough to care.</summary>
    private bool PlanCalledBack(Agent a, Vector2 position)
    {
        if (Ctx.PlaysZone(a))
            return ZoneCallsBack(a);
        if (!PlaysSite(a))
            return false;
        if (OrderedSiteFor(a) >= 0 || LentTo(a) >= 0 || Ctx.Pushing(a))
            return true;
        return StanceOf(a.Objectives.Site, a.Team) == Stance.Stop
            && (a.Mind.TeamFocus > 0.25f || Vector2.DistanceSquared(position, _sites[a.Objectives.Site].Stand) < Ctx.BySite(_sites[a.Objectives.Site], 60f) * Ctx.BySite(_sites[a.Objectives.Site], 60f));
    }

    /// <summary>Once a decision, on foot: is the plan done, failed or worn out; if there is none, what next; and the next leg of it.</summary>
    private void ReviewPlan(Agent a, Vector2 position)
    {
        if (!Mind.PlansOn || _zones.Length > 0 && !Ctx.PlaysZone(a))
            return;
        if (a.Plan.Kind != PlanKind.None)
        {
            if (_now >= a.Plan.Until)
                Mind.EndPlan(a, "enough of that");
            else if (Ctx.PlaysZone(a) ? a.Plan.Kind == PlanKind.Take && !ZoneToTake(a) : a.Plan.Kind == PlanKind.Take && (!PlaysSite(a) || a.Objectives.Site != a.Plan.Site || StanceOf(a.Plan.Site, a.Team) is not (Stance.Take or Stance.Stop)))
                Mind.EndPlan(a, (uint)a.Plan.Site < (uint)_sites.Length && _sites[a.Plan.Site].Owner == a.Team ? "took it" : "no longer to take");
            else if (a.Plan.Kind == PlanKind.Fix && !AnythingToFix(a) || a.Plan.Kind == PlanKind.Wreck && !AnythingToWreck(a))
                Mind.EndPlan(a, "nothing left to do");
            else if (a.Plan.Kind == PlanKind.StickWith && a.Mind.MateToStickWith is null)
                Mind.EndPlan(a, "lost them");
            else if (Ctx.PlaysZone(a) && PlanAway(a) && ZoneCallsBack(a) && a.Mind.TeamFocus > 0.15f)
                Mind.EndPlan(a, "nobody on the zone");
            else if (PlanAway(a) && a.Plan.Kind != PlanKind.HuntPlayer && PlaysSite(a) && !CrewHasIt(a, 0.5f) && a.Mind.TeamFocus > 0.15f)
                Mind.EndPlan(a, "too few on the objective");
        }
        if (a.Plan.Kind == PlanKind.None && _now >= a.Plan.ThinkAt)
            PickPlan(a, position);
        if (a.Plan.Kind != PlanKind.None && !a.Quest.Active && a.Hunting.Reason == HuntReason.None && a.Goal is not (Goal.Engage or Goal.Cover or Goal.Assist or Goal.Repair or Goal.Charge)
            && _now >= a.Plan.LegAt && !PlanCalledBack(a, position))
            NextPlanLeg(a, position);
    }

    private bool AnythingToFix(Agent a)
    {
        if (a.Gear is not { Forgot: false } g || ToolIndex(g, GearEffect.Repair) < 0)
            return false;
        foreach (ref readonly RepairSiteState r in _repairs.AsSpan())
            if (r.Owner == a.Team && r.Integrity < 1 && r.Reachable)
                return true;
        return false;
    }

    private bool AnythingToWreck(Agent a)
    {
        foreach (ref readonly RepairSiteState r in _repairs.AsSpan())
            if (r.Home != NoTeam && r.Owner == r.Home && r.Integrity >= 1f && r.Reachable && Ctx.HostileTo(a.Team, (byte)r.Home))
                return true;
        return false;
    }

    /// <summary>Who it has it in for: the enemy it is angriest at, if it is angry at anyone.</summary>
    private bool EnemyItWants(Agent a, out uint entity)
    {
        entity = 0;
        if (a.Mind.GrudgeLivesLeft > 0 && a.Mind.GrudgeEntity != 0)
            entity = a.Mind.GrudgeEntity;
        else if (a.Combat.LastAttacker != 0 && (a.Mind.EdgeOf(a.Combat.LastAttacker, RelationKind.Anger) > 0.05f
            || a.Mind.After(MatchMotivation.GrudgeHunter) || a.Mind.Spiteful > 0.7f))
            entity = a.Combat.LastAttacker;
        return entity != 0 && a.Plan.KilledFrom != default && _entityIndex.TryGetValue(entity, out int i)
            && Ctx.HostileTo(a.Team, _entities[i].Team);
    }

    private void PickPlan(Agent a, Vector2 position)
    {
        a.Plan.ThinkAt = _now + IndivRange(a, 10f, 20f);
        Span<float> w = stackalloc float[PlanKinds];
        a.Mind.PlanWants(w);
        bool site = PlaysSite(a), zone = Ctx.PlaysZone(a);
        bool take = zone ? ZoneToTake(a) : site && StanceOf(a.Objectives.Site, a.Team) is Stance.Take or Stance.Stop;
        bool free = MayGoAway(a, position);
        Agent? mate = w[(int)PlanKind.StickWith] > 0 && !a.Social.LoneWolf ? a.Mind.MateToStickWith : null;
        if (!take)
            w[(int)PlanKind.Take] = 0;
        else
        {
            // There is something to take: more of them mean to than hang about round it.
            w[(int)PlanKind.Take] *= 1.5f;
            w[(int)PlanKind.Patrol] *= 0.4f;
        }
        if (!site && !zone || take && !free || zone && !free)
            w[(int)PlanKind.Patrol] = 0;
        if (!free || !EnemyItWants(a, out uint enemy))
        {
            w[(int)PlanKind.HuntPlayer] = 0;
            enemy = 0;
        }
        if (!free)
            w[(int)PlanKind.Raid] = w[(int)PlanKind.Prowl] = w[(int)PlanKind.Wander] = w[(int)PlanKind.CutOff] = w[(int)PlanKind.HoldArea] = 0;
        if (w[(int)PlanKind.Fix] > 0 && !AnythingToFix(a))
            w[(int)PlanKind.Fix] = 0;
        if (w[(int)PlanKind.Wreck] > 0 && !AnythingToWreck(a))
            w[(int)PlanKind.Wreck] = 0;
        if (a.Mind.CompanyLead is not null)
        {
            // It is going about with a friend already: nothing that takes it off by itself (ShooterModule.Company.cs).
            w[(int)PlanKind.HuntPlayer] = w[(int)PlanKind.Raid] = w[(int)PlanKind.Prowl] = w[(int)PlanKind.Wander] = w[(int)PlanKind.CutOff] = w[(int)PlanKind.HoldArea] = 0;
            mate = null;
            if (site && !Defends(a))
                w[(int)PlanKind.Patrol] = 0;
        }
        if (mate is null)
            w[(int)PlanKind.StickWith] = 0;
        float total = 0;
        foreach (float x in w)
            total += x;
        if (total <= 0)
            return; // nothing it fancies is possible: it plays on as it is
        float roll = Ctx.IndivFloat(a) * total;
        PlanKind pick = PlanKind.None;
        for (int i = 1; i < w.Length; i++)
        {
            if (w[i] <= 0)
                continue;
            pick = (PlanKind)i;
            roll -= w[i];
            if (roll < 0)
                break;
        }
        a.Plan.Kind = pick;
        a.Plan.Until = _now + IndivRange(a, PlanT.MinS, PlanT.MaxS) * (0.7f + 0.8f * a.Mind.Stubbornness);
        a.Plan.Deaths = 0;
        a.Plan.LegAt = 0;
        a.Plan.Legs = 0;
        a.Plan.Site = site ? a.Objectives.Site : -1;
        a.Plan.Entity = pick == PlanKind.HuntPlayer ? enemy : pick == PlanKind.StickWith ? mate!.EntityId : 0;
        if (pick == PlanKind.HuntPlayer)
        {
            a.Plan.Point = a.Plan.KilledFrom;
            a.Plan.Z = a.Plan.KilledFromZ;
        }
        else if (pick is PlanKind.HoldArea or PlanKind.CutOff)
            a.Plan.Point = default; // chosen with its first leg
        a.Plan.Note = pick switch
        {
            PlanKind.Take => "set on this objective",
            PlanKind.Patrol => "keeping an eye on the area",
            PlanKind.HuntPlayer => "out to get one player",
            PlanKind.Raid => "going for their spawn",
            PlanKind.Prowl => "looking for a fight",
            PlanKind.Fix => "mending things",
            PlanKind.Wreck => "blowing things up",
            PlanKind.StickWith => $"going about with {mate!.Mind.Name}",
            PlanKind.HoldSpot => "finding a spot to sit",
            PlanKind.HoldArea => "holding the busy ground",
            PlanKind.CutOff => "cutting off their way back",
            _ => "having a look round",
        };
        if (pick == PlanKind.Take)
            a.Objectives.SiteRecheckAt = Math.Max(a.Objectives.SiteRecheckAt, a.Plan.Until); // sticks with it
        Stats.Plans[(int)pick]++;
        Mind.RecordIndividual(a, "plan", pick.ToString(), a.Plan.Note);
    }

    /// <summary>Whether its side can spare it: no objective of its own, or enough others on that and not too many away already.</summary>
    private bool MayGoAway(Agent a, Vector2 position)
    {
        if (Ctx.PlaysZone(a))
            return MayLeaveZone(a);
        if (!PlaysSite(a))
            return true;
        if (PlanCalledBack(a, position) || _sites[a.Objectives.Site].Carry != 0 || !CrewHasIt(a))
            return false;
        int side = 0, away = 0;
        foreach (Agent o in _agents)
        {
            if (o.Team != a.Team)
                continue;
            side++;
            if (o != a && PlaysSite(o) && (PlanAway(o) || _now < o.Felt.ErrandUntil))
                away++;
        }
        // A side that is behind keeps more of its people on the job.
        float share = PlanT.AwayShare * (1f - 0.6f * Ctx.Deficit(a.Team));
        return away + 1 <= share * side;
    }

    /// <summary>The next bit of ground the plan takes it to: a hunt like any other from there on (ShooterModule.Roaming.cs).</summary>
    private void NextPlanLeg(Agent a, Vector2 position)
    {
        a.Plan.LegAt = _now + IndivRange(a, 2f, 5f);
        Vector2 to;
        float z, seconds;
        switch (a.Plan.Kind)
        {
            case PlanKind.HuntPlayer:
                // Where it last saw them itself, or where they killed it from; then round about there.
                int t = FindTrack(a, a.Plan.Entity);
                if (t >= 0 && a.Perception.Tracks[t].State == TrackState.Lost && a.Perception.Tracks[t].SeenAt > a.Plan.SeenAt)
                {
                    a.Plan.Point = a.Perception.Tracks[t].Position;
                    a.Plan.Z = a.Perception.Tracks[t].Height;
                    a.Plan.SeenAt = a.Perception.Tracks[t].SeenAt;
                    a.Plan.Legs = 0;
                }
                if (a.Plan.Legs > 3 + (int)(4f * a.Mind.Stubbornness))
                {
                    Mind.EndPlan(a, "cannot find them");
                    return;
                }
                if (a.Plan.Legs == 0)
                    (to, z) = (a.Plan.Point, a.Plan.Z);
                else if (!RoamPointNear(a, a.Plan.Point, Scaled(12f), Scaled(25f + 12f * a.Plan.Legs), position, out to, out z))
                    return;
                seconds = 60f;
                break;
            case PlanKind.Raid:
                if (!SpawnEdge(a, position, out to, out z))
                {
                    Mind.EndPlan(a, "no way to their spawn");
                    return;
                }
                seconds = 70f;
                break;
            case PlanKind.Prowl:
                if (!HottestFight(a, position, out to, out z)
                    && !(Ctx.KillRace ? AreaToHold(a, position, out to, out z) : PlaysSite(a) && RoamPointNear(a, position, Scaled(30f), Scaled(110f), position, out to, out z)))
                    return;
                seconds = 45f;
                break;
            case PlanKind.Wander:
                // With no objective to leave, its roaming is a wander already, and knows its friends and its haunts.
                if (!PlaysSite(a) || !RoamPointNear(a, position, Scaled(25f), Scaled(60f + 80f * a.Mind.Curiosity), position, out to, out z))
                    return;
                seconds = 45f;
                break;
            case PlanKind.Patrol when PlaysSite(a) && !Defends(a):
                if (!RoamPointNear(a, _sites[a.Objectives.Site].Stand, Ctx.BySite(_sites[a.Objectives.Site], 15f), Ctx.BySite(_sites[a.Objectives.Site], 60f), position, out to, out z))
                    return;
                seconds = 35f;
                break;
            case PlanKind.Patrol when Ctx.PlaysZone(a):
                if (!RoundTheZone(a, position, out to, out z))
                    return;
                seconds = 25f;
                break;
            case PlanKind.HoldArea:
                // A few turns about the place, then wherever is worth holding by then: the fight moves.
                if (a.Plan.Legs % AreaLegs == 0)
                {
                    if (!AreaToHold(a, position, out to, out z))
                        return;
                    a.Plan.Point = to;
                }
                else if (!RoamPointNear(a, a.Plan.Point, 0f, Scaled(RaceT.AreaM), position, out to, out z))
                {
                    a.Plan.Legs = 0; // nowhere else about here
                    return;
                }
                seconds = 30f;
                break;
            case PlanKind.CutOff:
                if (!WayFromSpawn(a, position, out to, out z))
                {
                    Mind.EndPlan(a, "no way there");
                    return;
                }
                a.Plan.Point = to;
                seconds = 45f;
                break;
            case PlanKind.StickWith:
                if (a.Mind.MateToStickWith is not { Alive: true, EntityIndex: >= 0 } mate)
                    return;
                if (PlaysSite(a) && PlaysSite(mate) && a.Objectives.Site != mate.Objectives.Site && OrderedSiteFor(a) < 0 && StanceOf(a.Objectives.Site, a.Team) != Stance.Stop
                    && CrewHasIt(a))
                {
                    a.Objectives.Site = mate.Objectives.Site; // what they play, it plays
                    a.Objectives.HasPost = false;
                    a.Objectives.BackHold = false;
                    a.Nav.HasSteer = false;
                    Ctx.RecordRole(a);
                }
                to = PositionOf(mate.EntityIndex);
                z = _entities[mate.EntityIndex].Z;
                if (Vector2.DistanceSquared(position, to) < Scaled(16f) * Scaled(16f))
                {
                    // In a kill race the two go in together: the same fight, and the second one round the side (StartHunt).
                    if (!Ctx.KillRace || mate.Goal != Goal.Hunt || mate.Hunting.Reason == HuntReason.Company)
                        return;
                    (to, z) = (mate.Hunting.Point, mate.Hunting.Z);
                }
                seconds = 10f;
                break;
            case PlanKind.HoldSpot:
                if (a.Camping.Spot < 0)
                    ConsiderCamping(a, position);
                a.Plan.LegAt = _now + IndivRange(a, 6f, 12f);
                return;
            default:
                return;
        }
        a.Plan.Legs++;
        StartHunt(a, HuntReason.Plan, to, z, seconds);
    }

    /// <summary>One of the map's places on the ways between the sides, so far from a point, not where it already is.</summary>
    private bool RoamPointNear(Agent a, Vector2 from, float near, float far, Vector2 position, out Vector2 to, out float z)
    {
        to = default;
        z = 0;
        if (!Nav.EnsureRoamFields())
            return false;
        Vector3 feet = Feet(a);
        for (int attempt = 0, tries = 24; attempt < tries; attempt++)
        {
            int i = (int)(Ctx.IndivFloat(a) * _roamPoints.Length) % _roamPoints.Length;
            float d2 = Vector2.DistanceSquared(_roamPoints[i].Position, from);
            if (d2 < near * near || d2 > far * far || Vector2.DistanceSquared(_roamPoints[i].Position, position) < Scaled(12f) * Scaled(12f)
                || !float.IsFinite(Nav.RoamFlow(a.Team)[i].DistanceFrom(feet)))
                continue;
            Vector3 at = _map.PointAt(_roamPoints[i]);
            to = Flat(at);
            z = at.Z;
            return true;
        }
        return false;
    }

    /// <summary>Where its side last knew of enemies, the fresher and nearer the likelier: what it would hear and see on the map itself.</summary>
    private bool HottestFight(Agent a, Vector2 position, out Vector2 to, out float z)
    {
        to = default;
        z = 0;
        float best = 0;
        if (a.Mind.OwnBeliefs)
        {
            if (!a.Mind.WorstBelief(position, Scaled(15f), Scaled(160f), Scaled(60f), out Vector3 worst))
                return false;
            (to, z) = (Flat(worst), Ctx.HeightOn && !float.IsNaN(worst.Z) ? worst.Z : _entities[a.EntityIndex].Z);
            return true;
        }
        foreach (Contact c in Ctx.Contacts)
        {
            float d = Vector2.Distance(c.Position, position);
            if (c.Team != a.Team || d < Scaled(15f) || d > Scaled(160f))
                continue;
            float score = MathF.Exp(-(float)(_now - c.At) / Ctx.ContactFade) / (1f + d / Scaled(60f)) * (0.5f + Ctx.IndivFloat(a));
            if (score > best)
            {
                best = score;
                to = c.Position;
                z = Ctx.HeightOn && !float.IsNaN(c.Z) ? c.Z : _entities[a.EntityIndex].Z;
            }
        }
        return best > 0;
    }

    /// <summary>A place short of the nearest enemy spawn, on its own side of it: no nearer than the push of a winning side goes (ShooterModule.Pushes.cs).</summary>
    private bool SpawnEdge(Agent a, Vector2 position, out Vector2 to, out float z)
    {
        to = default;
        z = 0;
        MapPoint? spawn = null;
        float nearest = float.MaxValue;
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            float d = Vector2.DistanceSquared(position, p.Position);
            if (Ctx.HostileTo(a.Team, (byte)p.Team) && d < nearest)
            {
                nearest = d;
                spawn = p;
            }
        }
        if (spawn is not { } s || nearest < 1f)
            return false;
        Vector2 dir = (position - s.Position) / MathF.Sqrt(nearest);
        z = _map.PointAt(s).Z;
        for (int attempt = 0; attempt < 14; attempt++)
        {
            Vector2 want = s.Position + dir * (Scaled(SpawnEdgeM) + MathF.Max(0, s.Radius) + Scaled(IndivRange(a, 4f, 30f + 3f * attempt))) + new Vector2(-dir.Y, dir.X) * Scaled(IndivRange(a, -30f - 3f * attempt, 30f + 3f * attempt));
            if (!Nav.MapSnapToFloor(new Vector3(want, z), out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), position) < 10f * 10f)
                continue;
            to = Flat(floor);
            z = floor.Z;
            return true;
        }
        // No floor that way (a cliff, a wall, water): a place on the ways about there that it can walk to.
        float keepOff = Scaled(SpawnEdgeM) + MathF.Max(0, s.Radius);
        return RoamPointNear(a, s.Position, keepOff, keepOff + Scaled(45f), position, out to, out z)
            || RoamPointNear(a, s.Position, keepOff, keepOff + Scaled(110f), position, out to, out z);
    }

    // ---- What the plan does to the choices Decide weighs. ----

    /// <summary>How much of its objective's pull is left while it is off on a plan of its own; and more of it when the plan is that objective.</summary>
    private float PlanObjectiveMult(Agent a, Vector2 position)
    {
        if (OnQuestLeg(a))
            return PlanT.AwayObjective;
        if (!Mind.PlansOn || a.Plan.Kind == PlanKind.None)
            return 1f;
        if (a.Plan.Kind == PlanKind.Take)
            return 1.35f;
        if (PlanCalledBack(a, position))
            return 1f;
        if (PlanAway(a) || a.Plan.Kind == PlanKind.StickWith)
            return a.Hunting.Reason == HuntReason.Plan ? PlanT.AwayObjective : 1f;
        if (a.Plan.Kind == PlanKind.HoldSpot && a.Camping.Spot >= 0 && StanceOf(a.Objectives.Site, a.Team) != Stance.Stop && (Defends(a) || CrewHasIt(a, 0.5f)))
            return 0.35f; // it has its spot: it sits in it
        return a.Plan.Kind is PlanKind.Fix or PlanKind.Wreck or PlanKind.HoldSpot ? 0.75f : 1f;
    }

    /// <summary>Whether a far hunt of its is its own plan, and not held back for its objective's sake.</summary>
    private bool PlanHunt(Agent a, Vector2 position) => Mind.PlansOn && a.Hunting.Reason == HuntReason.Plan && !PlanCalledBack(a, position);

    internal float PlanRepairMult(Agent a) => a.Plan.Kind == PlanKind.Fix ? 2.2f : 1f;
    internal float PlanRepairReach(Agent a) => a.Plan.Kind == PlanKind.Fix ? 1.8f : 1f;
    internal float PlanChargeMult(Agent a) => a.Plan.Kind == PlanKind.Wreck ? 1.7f : 1f;

    /// <summary>Somewhere a body has room on every side, not wedged between things.</summary>
    private bool RoomToStand(Vector2 at, float z, int team)
    {
        if (!Nav.MapStandable(new Vector3(at, z), team: team))
            return false;
        for (int i = 0; i < 4; i++)
            if (!Nav.MapOnFloor(new Vector3(at + new Vector2(i == 0 ? 1.2f : i == 1 ? -1.2f : 0f, i == 2 ? 1.2f : i == 3 ? -1.2f : 0f), z)))
                return false;
        return true;
    }

    /// <summary>Held up on a walk round the objective: not that way, and not again for a while.</summary>
    private void PatrolStuck(Agent a)
    {
        if (!a.Plan.Patrolling)
            return;
        a.Plan.Patrolling = false;
        a.Objectives.HasPost = false;
        a.Objectives.PostDeep = false;
        a.Nav.Path.Clear();
        a.Plan.PatrolRestUntil = _now + IndivRange(a, 15f, 30f);
    }

    /// <summary>
    /// Instead of standing at its post until something comes: a walk to another
    /// place round its objective, and a look about there. Not while the
    /// objective is under attack (the post, its peeks and its sidesteps are for
    /// that), and never so many that nobody is left at it.
    /// </summary>
    private bool TryPatrol(Agent a, ref Site s, Vector2 position, float z)
    {
        if (!Mind.PlansOn || _now < a.Plan.PatrolRestUntil || a.Mind.Cast == CastKind.Holder && a.Plan.Kind != PlanKind.Patrol || a.Plan.Kind == PlanKind.HoldSpot || !Nav.EnsureRoamFields()
            || Ctx.BelievedEnemyNear(a, s.Position, AttackReach, 4f) || Ctx.ContactNear(a.Team, s.Position, AttackReach, s.StandZ))
            return false;
        // Friends walk round together, or stand together (ShooterModule.Company.cs).
        if (CompanyAtSite(a) is { Objectives.HasPost: true } friend)
        {
            if (!friend.Plan.Patrolling || !PostBeside(a, friend))
                return false;
            a.Objectives.PostDrift = false;
            a.Objectives.Band = PostBand.Forward;
            a.Plan.Patrolling = true;
            a.Objectives.PostUntil = Math.Max(friend.Objectives.PostUntil, _now + 2);
            Stats.PatrolLegs++;
            return true;
        }
        float go = a.Plan.Kind == PlanKind.Patrol ? 0.95f : 0.15f + 0.75f * a.Mind.TraitNow(a.Mind.Restless, 0.2f);
        if (Ctx.IndivFloat(a) >= go)
            return false;
        int here = 0, out_ = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || !o.Alive || o.Team != a.Team || o.Objectives.Site != a.Objectives.Site)
                continue;
            here++;
            if (o.Plan.Patrolling)
                out_++;
        }
        if (here >= 2 && out_ + 1 > PlanT.PatrolShare * (here + 1))
            return false;
        float reach = Ctx.BySite(s, a.Plan.Kind == PlanKind.Patrol ? 50f : 22f + 26f * a.Mind.Curiosity);
        Vector2 best = default;
        float bestZ = 0, bestScore = 0;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            Vector2 at;
            float atZ;
            if ((attempt & 1) == 0)
            {
                if (!RoamPointNear(a, s.Stand, Scaled(8f), reach, position, out at, out atZ))
                    continue;
            }
            else
            {
                float yaw = IndivRange(a, -MathF.PI, MathF.PI), r = IndivRange(a, Scaled(10f), reach);
                if (!Nav.MapSnapToFloor(new Vector3(s.Stand + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r, s.StandZ), out Vector3 floor))
                    continue;
                (at, atZ) = (Flat(floor), floor.Z);
            }
            float away = Vector2.Distance(at, position), walk = Nav.SiteFlow(a.Objectives.Site, a.Team).DistanceFrom(new Vector3(at, atZ));
            if (away < 9f || !float.IsFinite(walk) || walk > 2f * reach || !RoomToStand(at, atZ, a.Team) || PostTaken(a, at))
                continue;
            float score = (0.4f + Ctx.IndivFloat(a)) * (1f + 2f * a.Mind.HeatAt(at)) / (1f + away / Scaled(60f));
            if (score > bestScore)
                (best, bestZ, bestScore) = (at, atZ, score);
        }
        if (bestScore <= 0 || !PostRoute(a, new Vector3(position, z), best, bestZ))
            return false;
        a.Objectives.PostPoint = best;
        a.Objectives.PostZ = bestZ;
        a.Objectives.PostLook = ThreatYaw(a.Team, a.Objectives.Site, best);
        a.Objectives.HasPost = true;
        a.Objectives.PostDeep = true;
        a.Objectives.PostDrift = false;
        a.Objectives.PeekUntil = 0;
        a.Objectives.Band = PostBand.Forward;
        a.Plan.Patrolling = true;
        // The walk, then a look about.
        a.Objectives.PostUntil = _now + Vector2.Distance(best, position) / 2.6f + IndivRange(a, 3f, 9f) * a.Mind.DwellMult;
        Stats.PatrolLegs++;
        return true;
    }

    /// <summary>[guess] How many places about its area a player holds before it looks again at which area that should be.</summary>
    internal const int AreaLegs = 4;
}
