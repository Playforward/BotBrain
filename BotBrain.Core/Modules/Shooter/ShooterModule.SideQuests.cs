using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// How the side-quests of Mind/SideQuestSystem.cs are done in a game of guns (V2-F): where to go, what to do there, and what calls a player
/// away from one. A fight always comes first, and the quest waits for it; an order, a push or its own objective being taken ends it.
/// Off (<c>individuality.side_quests</c>) nothing here runs. All sizes [guess].
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>A step of a quest lost its way this often: there is none.</summary>
    private const int QuestLegsMost = 3;

    // ---- What calls it away, and the next step ----

    /// <summary>Once a decision, with nobody in sight: is it called away, done or lost, and what comes next; or has it an idea.</summary>
    private void ReviewQuest(Agent a, Vector2 position)
    {
        if (!Mind.QuestsOn)
            return;
        if (!a.Quest.Active)
        {
            if (_now < a.Quest.NextAt || _now < a.Quest.ThinkAt)
                return;
            a.Quest.ThinkAt = _now + IndivRange(a, 4f, 8f);
            ConsiderRide(a, position);
            return;
        }
        ref var q = ref a.Quest.Now;
        if (q.Kind == SideQuestKind.OpportunisticBackstab)
        {
            int t = FindTrack(a, q.TargetEntity);
            if (t < 0 || _now - a.Perception.Tracks[t].SeenAt > 3)
                Mind.EndQuest(a, false, "lost them");
            return;
        }
        if (_now >= q.ExpiresAt)
            Mind.EndQuest(a, false, "took too long");
        else if (OrderedSiteFor(a) >= 0 || Ctx.Pushing(a) || PlanCalledBack(a, position))
            Mind.EndQuest(a, false, "needed elsewhere");
        else if (q.Kind == SideQuestKind.JoyrideImpulse)
        {
            if (a.Quest.SeatedAt > 0)
                Mind.EndQuest(a, _now - a.Quest.SeatedAt > 8, "out again");
            else if (!Vehicles.RideStandsFree(a, q.TargetEntity))
                Mind.EndQuest(a, false, "somebody took it");
        }
        else if (a.Quest.WaitUntil > 0 && _now >= a.Quest.WaitUntil)
            Mind.EndQuest(a, q.Kind == SideQuestKind.CornerAmbush, q.Kind == SideQuestKind.CornerAmbush ? "sat it out" : "they never came");
        else if (a.Goal is not (Goal.Engage or Goal.Cover) && _now - a.Combat.LastAttackedAt > 3)
            QuestStep(a, position);
    }

    private void QuestStep(Agent a, Vector2 position)
    {
        ref var q = ref a.Quest.Now;
        if (q.Kind == SideQuestKind.SneakyRevenge && q.Stage == SideQuestStage.Setup && Vector2.DistanceSquared(position, Flat(q.Waypoint)) < Scaled(9f) * Scaled(9f))
        {
            if (!HideBy(a, a.Quest.Watch, q.Waypoint, out a.Quest.Hide))
            {
                Mind.EndQuest(a, false, "nowhere to wait");
                return;
            }
            q.Waypoint = a.Quest.Hide;
            Mind.QuestExecute(a, "round their side, creeping in");
            a.Quest.Legs = 0;
            QuestLeg(a);
        }
        else if (a.Hunting.Reason != HuntReason.SideQuest && a.Quest.WaitUntil == 0)
        {
            if (++a.Quest.Legs > QuestLegsMost)
                Mind.EndQuest(a, false, "no way there");
            else
                QuestLeg(a);
        }
    }

    /// <summary>Off to the next place of its quest: a hunt like any other, but by its own way and without the search at the end.</summary>
    private void QuestLeg(Agent a)
    {
        Vector3 to = a.Quest.Now.Waypoint;
        a.Hunting.Reason = HuntReason.SideQuest;
        a.Hunting.Point = Flat(to);
        a.Hunting.Z = to.Z;
        a.Hunting.HasVia = false;
        a.Hunting.Started = _now;
        a.Hunting.Until = a.Quest.Now.ExpiresAt;
        a.Hunting.ArsUntil = 0;
        a.Nav.HuntFlow = null;
        a.Nav.Path.Clear();
        a.Nav.HasSteer = false;
        a.Nav.StuckRun = 0;
        a.NeedsDecision = true;
        Stats.Hunts[(int)HuntReason.SideQuest]++;
        Ctx.RecordHunt(a);
    }

    // ---- Up again ----

    /// <summary>A new life: a score to settle, or a spawn to hold. True when it has set out on one, in place of what it would have done.</summary>
    private bool QuestAtSpawn(Agent a)
    {
        if (!Mind.QuestsOn || a.Quest.Active || a.Vehicle.Mode != ControlMode.FootShooter || a.Mind.CompanyLead is not null || _now < a.Quest.NextAt || !Nav.EnsureRoamFields())
            return false;
        Vector2 position = PositionOf(a.EntityIndex);
        return OrderedSiteFor(a) < 0 && MayGoAway(a, position) && (SneaksBack(a, position) || HoldsTheSpawn(a, position));
    }

    private bool SneaksBack(Agent a, Vector2 position)
    {
        if (!a.Mind.Nemesis(out uint who, out Vector3 at, out int times) || times < 2
            || !_entityIndex.TryGetValue(who, out int them) || !Ctx.HostileTo(a.Team, _entities[them].Team)
            || Ctx.IndivFloat(a) >= a.Mind.QuestAppetite(SideQuestKind.SneakyRevenge))
            return false;
        Vector2 to = Flat(at) - position;
        float far = to.Length();
        if (far < Scaled(30f) || far > Scaled(180f) || !WideOf(a, position, at, out Vector3 wide))
            return false;
        a.Quest.Watch = at + new Vector3(0, 0, ChestHeight);
        if (!Mind.StartQuest(a, SideQuestKind.SneakyRevenge, who, wide, far / 3f + 25f, "that one again: round the side this time"))
            return false;
        a.Quest.Legs = 0;
        QuestLeg(a);
        return true;
    }

    /// <summary>Floor well off to one side of the straight way there, about level with them.</summary>
    private bool WideOf(Agent a, Vector2 position, Vector3 at, out Vector3 wide)
    {
        Vector2 to = Flat(at) - position;
        float far = to.Length();
        Vector2 ahead = to / far, side = new(-ahead.Y, ahead.X);
        float reach = Math.Clamp(0.5f * far, Scaled(20f), Scaled(50f)), first = Ctx.IndivFloat(a) < 0.5f ? -1 : 1;
        for (int k = 0; k < 6; k++)
        {
            Vector2 want = Flat(at) + side * (k % 2 == 0 ? first : -first) * reach * (1f - 0.15f * k) - ahead * reach * 0.2f;
            if (Nav.MapSnapToFloor(new Vector3(want, at.Z), out wide) && Vector2.DistanceSquared(Flat(wide), want) < Scaled(8f) * Scaled(8f)
                && Connected(wide))
                return true;
        }
        wide = default;
        return false;
    }

    /// <summary>A place to wait for somebody, a dozen metres from where they were, on the side it came round by: out of their sight, best by a wall.</summary>
    private bool HideBy(Agent a, Vector3 watch, Vector3 from, out Vector3 hide)
    {
        hide = default;
        Vector2 there = Flat(watch), back = Flat(from) - there;
        float yaw = MathF.Atan2(back.Y, back.X), best = 0;
        for (int k = 0; k < 16; k++)
        {
            float turn = yaw + IndivRange(a, -1.1f, 1.1f), r = Scaled(IndivRange(a, 9f, 17f));
            Vector2 want = there + new Vector2(MathF.Cos(turn), MathF.Sin(turn)) * r;
            if (!Nav.MapSnapToFloor(new Vector3(want, watch.Z - ChestHeight), out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), want) > 3f * 3f || !Connected(floor))
                continue;
            float score = 0.5f + WallsBy(floor) + (Nav.MapLineOfSight(watch, floor + new Vector3(0, 0, ChestHeight)) ? 0f : 1f) + Ctx.IndivFloat(a);
            if (score > best)
                (best, hide) = (score, floor);
        }
        return best > 0;
    }

    /// <summary>On how many of four sides there is something at its shoulder, as a share.</summary>
    private float WallsBy(Vector3 floor)
    {
        int walls = 0;
        for (int i = 0; i < 4; i++)
            if (!Nav.MapOnFloor(floor + new Vector3(i == 0 ? 1.3f : i == 1 ? -1.3f : 0f, i == 2 ? 1.3f : i == 3 ? -1.3f : 0f, 0)))
                walls++;
        return walls / 4f;
    }

    private bool HoldsTheSpawn(Agent a, Vector2 position)
    {
        int here = 0;
        foreach ((Vector2 at, double _) in a.Spawn.Deaths)
            if (Vector2.DistanceSquared(at, position) < Scaled(35f) * Scaled(35f))
                here++;
        if (here < 2 || a.Plan.KilledFrom == default || Ctx.IndivFloat(a) >= a.Mind.QuestAppetite(SideQuestKind.CornerAmbush))
            return false;
        Vector3 threat = new(a.Plan.KilledFrom, a.Plan.KilledFromZ + EyeHeight), feet = Feet(a);
        Vector2 to = Flat(threat) - position;
        float yaw = MathF.Atan2(to.Y, to.X), best = 0;
        Vector3 hide = default, watch = default;
        for (int k = 0; k < 20; k++)
        {
            float turn = yaw + IndivRange(a, -1.8f, 1.8f), r = Scaled(IndivRange(a, 6f, 26f));
            Vector2 want = position + new Vector2(MathF.Cos(turn), MathF.Sin(turn)) * r;
            if (!Nav.MapSnapToFloor(new Vector3(want, feet.Z), out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), want) > 3f * 3f || !Connected(floor)
                || Nav.MapLineOfSight(threat, floor + new Vector3(0, 0, ChestHeight)))
                continue; // off the line they shot it down
            // Where they would come by: ground on their side of the corner that it can see from there.
            for (int look = -1; look <= 1; look++)
            {
                float way = MathF.Atan2(threat.Y - floor.Y, threat.X - floor.X) + 0.7f * look;
                Vector3 by = floor + new Vector3(MathF.Cos(way), MathF.Sin(way), 0) * Scaled(11f) + new Vector3(0, 0, ChestHeight);
                if (!Nav.MapLineOfSight(floor + new Vector3(0, 0, EyeHeight), by))
                    continue;
                float score = 0.5f + 1.5f * WallsBy(floor) + Ctx.IndivFloat(a);
                if (score > best)
                    (best, hide, watch) = (score, floor, by);
            }
        }
        if (best <= 0 || !Mind.StartQuest(a, SideQuestKind.CornerAmbush, 0, hide, 70f, "not a third time: into a corner"))
            return false;
        (a.Quest.Hide, a.Quest.Watch, a.Quest.Legs) = (hide, watch, 0);
        QuestLeg(a);
        return true;
    }

    // ---- On the way and there ----

    /// <summary>The last stretch to somebody it means to surprise: no running.</summary>
    private bool Creeps(Agent a, Vector2 position) =>
        a.Quest.On(SideQuestKind.SneakyRevenge) && a.Quest.Now.Stage == SideQuestStage.Execute && a.Goal == Goal.Hunt && a.Hunting.Reason == HuntReason.SideQuest
        && Vector2.DistanceSquared(position, Flat(a.Quest.Watch)) < Scaled(40f) * Scaled(40f);

    /// <summary>At the place it meant to wait: low, still, its eyes on where they should come from. True while it has the stick.</summary>
    private bool WaitsInHiding(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.Goal != Goal.Hunt || a.Hunting.Reason != HuntReason.SideQuest || !a.Quest.Active
            || a.Quest.Now.Kind == SideQuestKind.SneakyRevenge && a.Quest.Now.Stage == SideQuestStage.Setup
            || Vector2.DistanceSquared(position, Flat(a.Quest.Hide)) > 1.7f * 1.7f || MathF.Abs(me.Z - a.Quest.Hide.Z) > 1.5f)
            return false;
        if (a.Quest.WaitUntil == 0)
        {
            bool corner = a.Quest.Now.Kind == SideQuestKind.CornerAmbush;
            a.Quest.WaitUntil = _now + (corner ? IndivRange(a, 20f, 35f) : IndivRange(a, 12f, 22f));
            a.Quest.Now.ExpiresAt = a.Hunting.Until = Math.Max(a.Quest.Now.ExpiresAt, a.Quest.WaitUntil + 1);
            Mind.QuestExecute(a, "in the corner, waiting");
        }
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.HasLook = true;
        // The eyes wander a little about the place, slowly.
        Vector2 across = Flat(a.Quest.Watch) - position;
        across = new Vector2(-across.Y, across.X) * 0.22f * MathF.Sin((float)_now * 0.8f + a.Slot);
        a.Intent.LookPoint = a.Quest.Watch + new Vector3(across, 0);
        if (Ctx.BitCrouch != 0)
            a.Intent.Crouch = true;
        return true;
    }

    // ---- A back turned ----

    /// <summary>How far round towards it somebody faces: 1 straight at it, -1 straight away.</summary>
    private float FacesIt(int entity, Vector2 position)
    {
        ref EntityRecord e = ref _entities[entity];
        Vector2 to = position - new Vector2(e.X, e.Y);
        float d = to.Length();
        return d < 0.1f ? 1f : (MathF.Cos(e.Yaw) * to.X + MathF.Sin(e.Yaw) * to.Y) / d;
    }

    /// <summary>One enemy in sight, close, their back to it: some do not shoot yet. Thought about once for each.</summary>
    private void ConsiderBackstab(Agent a, Vector2 position, ref Track held)
    {
        if (!Mind.QuestsOn || a.Quest.Active || _now < a.Quest.NextAt || held.Entity == a.Quest.BackAsked || a.Vehicle.Mode != ControlMode.FootShooter
            || held.Distance < Scaled(13f) || held.Distance > Scaled(30f) || a.Goal == Goal.Engage || a.Ammo <= 0 || a.Objectives.Interacting || a.Combat.HasCover
            || a.Combat.Suppression > 0 || _now - a.Combat.LastAttackedAt < 5 || Ctx.Pushing(a) || a.Gear?.Kit.Role == KitRole.Marksman
            || !_entityIndex.TryGetValue(held.Entity, out int them) || (_entities[them].Flags & EntityFlags.Downed) != 0 || _entities[them].Parent != 0 || FacesIt(them, position) > -0.2f)
            return;
        int seen = 0;
        for (int t = 0; t < MaxTracks; t++)
            if (a.Perception.Tracks[t].State == TrackState.Visible)
                seen++;
        a.Quest.BackAsked = held.Entity;
        if (seen == 1 && Ctx.IndivFloat(a) < a.Mind.QuestAppetite(SideQuestKind.OpportunisticBackstab))
            Mind.StartQuest(a, SideQuestKind.OpportunisticBackstab, held.Entity, new Vector3(held.Position, held.Height), 25f, "has not seen me: closer");
    }

    private const double SneakGivesUpS = 2.5;

    /// <summary>Going up behind somebody: true while it holds its fire. Over when it is near enough, or they turn, or anything else happens.</summary>
    private bool SneaksUp(Agent a, Vector2 position, in Track track, float distance)
    {
        if (!a.Quest.On(SideQuestKind.OpportunisticBackstab) || a.Quest.Now.Stage != SideQuestStage.Setup)
            return false;
        if (track.Entity != a.Quest.Now.TargetEntity || _now >= a.Quest.Now.ExpiresAt || _now - a.Combat.LastAttackedAt < 1 || a.Combat.Suppression > 0
            || !_entityIndex.TryGetValue(track.Entity, out int them))
            Mind.QuestExecute(a, "no time for that");
        else if (FacesIt(them, position) > 0.5f)
            Mind.QuestExecute(a, "they turned round");
        else if (distance <= Scaled(a.Mind.Own("backstab_at", 8f, 12f)))
            Mind.QuestExecute(a, "close enough");
        else
        {
            // They walk off as fast as it comes, or there is no way to them: then from here.
            if (distance < a.Quest.Nearest - 0.5f || a.Quest.NearerAt == 0)
                (a.Quest.Nearest, a.Quest.NearerAt) = (distance, _now);
            if (_now - a.Quest.NearerAt < SneakGivesUpS)
                return true;
            Mind.QuestExecute(a, "no nearer than this");
        }
        return false;
    }

    // ---- A ride ----

    /// <summary>A long walk ahead and a vehicle standing about: a ride, for those who like that.</summary>
    private void ConsiderRide(Agent a, Vector2 position)
    {
        if (!Ctx.VehiclesActive || a.Vehicle.Mode != ControlMode.FootShooter || a.Mind.CompanyLead is not null)
            return;
        Vector2? going = a.Goal switch
        {
            Goal.Objective when PlaysSite(a) => _sites[a.Objectives.Site].Stand,
            Goal.Hunt when a.Hunting.Reason != HuntReason.None => a.Hunting.Point,
            Goal.Roam when (uint)a.Objectives.RoamTarget < (uint)_roamPoints.Length => _roamPoints[a.Objectives.RoamTarget].Position,
            _ => null,
        };
        if (going is not { } to || Vector2.DistanceSquared(to, position) < Scaled(80f) * Scaled(80f))
            return;
        float appetite = a.Mind.QuestAppetite(SideQuestKind.JoyrideImpulse);
        if (appetite <= 0 || Vehicles.StandsEmpty(a, position, Scaled(25f)) is not { } v || Ctx.IndivFloat(a) >= appetite)
            return;
        if (Mind.StartQuest(a, SideQuestKind.JoyrideImpulse, v.Id, VehicleAt(v), QuestRideS, "why walk"))
            a.Vehicle.NextGunThinkAt = 0;
    }

    private const float QuestRideS = 60f;

    /// <summary>What is left of its objective's pull while it is off on a quest; and whether a far hunt is one.</summary>
    private bool OnQuestLeg(Agent a) => a.Quest.Active && a.Hunting.Reason == HuntReason.SideQuest;
}
