using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    internal bool HasAimBit => Ctx.BitAim != 0;
    internal uint AimBit => Ctx.BitAim;

    /// <summary>Where every player stood half a second and a second ago (snapshots twice a second), for the startle's "out of nowhere".</summary>
    private Dictionary<uint, Vector3> _posOlder = [], _posOld = [];

    /// <summary>Twice a second (World.Tick): the newest snapshot becomes the older one.</summary>
    internal void SnapshotPositions()
    {
        if (!IndividualityOn)
            return;
        (_posOlder, _posOld) = (_posOld, _posOlder);
        _posOld.Clear();
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (e.Kind == EntityKind.Player && (e.Flags & EntityFlags.Alive) != 0)
                _posOld[e.Id] = new Vector3(e.X, e.Y, e.Z);
        }
    }

    /// <summary>Inside the goal executor's arbitration: pauses, startles, glances, the panic, the orienting beat.</summary>
    public void RunIndividuality(Agent a, ref EntityRecord me, Vector2 position, ref GazeArbitrator gaze, ref MovementArbitrator move)
    {
        if (!IndividualityOn)
            return;
        a.Motor.AimNoiseMult = SessionAimNoiseMult(a);
        Panic(a);
        if (_now < a.Tells.PanicUntil)
            a.Motor.AimNoiseMult *= _tuning.Individuality.Hands.PanicAimNoiseMult;
        SessionPause(a, ref me, position, ref gaze, ref move);
        Startle(a, ref me, position, ref gaze);
        if (_now < a.Tells.RubberneckUntil && a.Goal is not (Goal.Engage or Goal.Cover) && !SeesAnyone(a))
            gaze.Submit(GazePriority.QuirkGlance, GazeSource.Rubberneck, a.Tells.RubberneckPoint);
        Orient(a, position, ref move);
    }

    /// <summary>After arbitration: the panic's held trigger, the fidget's aim tap, the newbie's lean toward the crowd.</summary>
    public void IndividualityButtons(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!IndividualityOn)
            return;
        if (_now < a.Tells.PanicUntil && a.Goal == Goal.Engage && a.Ammo > 0 && !a.Intent.SwapWeapon && !a.Intent.Melee)
        {
            a.Intent.Fire = true;
            a.Intent.Reload = false;
        }
        // A startle's reflex shot (friendly fire games only): one squeeze as the gun jumps onto the friend.
        if (_now >= a.Tells.StartleShotAt && _now < a.Tells.StartleShotAt + 0.1 && a.Ammo > 0 && !a.Intent.SwapWeapon && !a.Intent.Melee)
        {
            a.Intent.Fire = true;
            a.Intent.Reload = false;
        }
        Fidget(a);
        FollowCrowd(a, ref me, position);
    }

    // ---- The panic sprayer ----

    /// <summary>Ambushed close by someone it has only just seen: the panic sprayer holds the trigger down for a second or two, maybe hops.</summary>
    private void Panic(Agent a)
    {
        bool newcomer = _tuning.Individuality.SkillTierHabits && a.Mind.Newcomer; // ShooterModule.Tiers.cs
        if (a.Tonight.Hand != AimHandStyle.PanicSprayer && !newcomer || a.Goal != Goal.Engage || _now < a.Tells.PanicUntil + 3 || a.TargetTrack < 0)
            return;
        ref Track t = ref a.Perception.Tracks[a.TargetTrack];
        HandsTuning h = _tuning.Individuality.Hands;
        if (t.State != TrackState.Visible || t.Distance > h.PanicRangeM || _now - t.VisibleSince > h.PanicFreshS)
            return;
        a.Tells.PanicUntil = _now + IndivRange(a, 1.0f, 2.0f);
        Stats.PanicSprays++;
        if (Ctx.BitJump != 0 && Ctx.IndivFloat(a) < 0.25f && _now >= a.Combat.NextJumpAt)
        {
            a.Combat.JumpUntil = _now + 0.12;
            a.Combat.NextJumpAt = _now + 1.4;
        }
        RecordIndividual(a, "panic", "spray", $"ambushed at {t.Distance:F1} m");
    }

    // ---- Friendly-fire startle ----

    private void Startle(Agent a, ref EntityRecord me, Vector2 position, ref GazeArbitrator gaze)
    {
        if (_now < a.Tells.StartleUntil)
        {
            gaze.Submit(GazePriority.ActiveAction, GazeSource.Startle, a.Tells.StartlePoint);
            a.Motor.NextPlanAt = Math.Min(a.Motor.NextPlanAt, _now); // the hands jump at once
            return;
        }
        if (_now < a.Tells.StartleCheckAt || _now < a.Tells.NextStartleAt || a.Goal is Goal.Engage or Goal.Cover || SeesAnyone(a))
            return;
        a.Tells.StartleCheckAt = _now + 0.1;
        TellsTuning tt = TellsT;
        float range = tt.StartleRangeM;
        int count = Ctx.QueryNear(position, range);
        for (int i = 0; i < count; i++)
        {
            int idx = Ctx.Near[i];
            if (idx == a.EntityIndex)
                continue;
            ref EntityRecord mate = ref _entities[idx];
            if (mate.Team != a.Team || (mate.Flags & EntityFlags.Alive) == 0 || (mate.Flags & EntityFlags.InSeat) != 0 || mate.Id == a.Tells.StartleEntity)
                continue;
            Vector2 rel = new Vector2(mate.X, mate.Y) - position;
            float d = rel.Length();
            if (d > range || d < 0.5f)
                continue;
            Vector2 vel = new(mate.Vx, mate.Vy);
            float closing = -Vector2.Dot(vel, rel / d);
            if (closing < tt.StartleClosingMS)
                continue;
            float bearing = MathF.Abs(WrapAngle(MathF.Atan2(rel.Y, rel.X) - me.Yaw));
            if (bearing > a.P.FovHalfAngle)
                continue;
            // Out of nowhere: where it really was half a second to a second ago
            // was further off and out of sight (round a corner, through a door)
            // or outside the view. Seen coming, it is no surprise.
            if (!_posOlder.TryGetValue(mate.Id, out Vector3 before))
                continue;
            Vector2 before2 = new(before.X, before.Y);
            Vector2 relBefore = before2 - position;
            Vector3 eye = new(position, me.Z + EyeHeight);
            if (relBefore.Length() < range + 1f)
                continue;
            bool outOfView = MathF.Abs(WrapAngle(MathF.Atan2(relBefore.Y, relBefore.X) - me.Yaw)) > a.P.FovHalfAngle;
            if (!outOfView && Nav.MapLineOfSight(eye, new Vector3(before2, before.Z + ChestHeight)))
                continue;
            a.Tells.StartleEntity = mate.Id;
            a.Tells.NextStartleAt = _now + 20;
            float chance = tt.StartleChance * (1f + MathF.Max(0f, -a.P.Composure)) * (a.P.Composure > 0.5f ? 0.4f : 1f)
                * (a.Tonight.Session is SessionCondition.Tired or SessionCondition.AlreadyTilted ? 1.6f : 1f);
            if (Ctx.IndivFloat(a) >= Math.Clamp(chance, 0f, 1f))
                return;
            a.Tells.StartleUntil = _now + IndivRange(a, tt.StartleMinS, tt.StartleMaxS);
            a.Tells.StartlePoint = new Vector3(mate.X, mate.Y, mate.Z + ChestHeight);
            Stats.Startles++;
            Stats.StartleTicks += (long)MathF.Round((float)(a.Tells.StartleUntil - _now) * Ctx.TickHz);
            gaze.Submit(GazePriority.ActiveAction, GazeSource.Startle, a.Tells.StartlePoint);
            a.Motor.NextPlanAt = _now;
            RecordIndividual(a, "startle", mate.Id.ToString(), $"teammate at {d:F1} m round a corner, closing {closing:F1} m/s");
            // Where friends can be hurt, some startles let a round off as the gun jumps (from a playtest, 2026-12-15).
            if (Ctx.FriendlyFire && a.Ammo > 0 && Ctx.IndivFloat(a) < Math.Clamp(tt.StartleShotChance * (1f + MathF.Max(0f, -a.P.Composure)), 0f, 0.6f))
            {
                a.Tells.StartleShotAt = a.Tells.StartleUntil - 0.02;
                Stats.StartleShots++;
                RecordIndividual(a, "startle_shot", mate.Id.ToString(), "a reflex round at a friend");
            }
            return;
        }
    }

    // ---- Rubbernecking ----

    /// <summary>
    /// An ally died or something blew up near the bots of a team: some who
    /// are not fighting take a look (the kill feed, an explosion event).
    /// Cheap: once per event, over the agents.
    /// </summary>
    public void Rubberneck(Vector3 at, byte team, bool anyTeam)
    {
        if (!IndividualityOn)
            return;
        TellsTuning tt = TellsT;
        float r2 = tt.RubberneckRangeM * tt.RubberneckRangeM;
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || (!anyTeam && a.Team != team) || a.Goal is Goal.Engage or Goal.Cover
                || a.Vehicle.Mode != ControlMode.FootShooter || _now < a.Tells.RubberneckUntil + 4 || _now < a.Tells.RubberneckNextAt)
                continue;
            Vector2 p = PositionOf(a.EntityIndex);
            float d2 = Vector2.DistanceSquared(p, new Vector2(at.X, at.Y));
            if (d2 > r2 || d2 < 9f || SeesAnyone(a))
                continue;
            Vector3 eye = new(p, _entities[a.EntityIndex].Z + EyeHeight);
            float yawTo = MathF.Atan2(at.Y - p.Y, at.X - p.X);
            if (!Nav.WallClearAt(eye, yawTo, MathF.Min(FlowT.WallClearanceM, MathF.Sqrt(d2))))
            {
                Stats.RubberneckWallBlocked++;
                continue;
            }
            if (Ctx.IndivFloat(a) >= tt.RubberneckChance * (0.6f + 0.4f * a.P.Curiosity))
                continue;
            a.Tells.RubberneckUntil = _now + IndivRange(a, 0.6f, 1.0f);
            a.Tells.RubberneckNextAt = _now + FlowT.RubberneckCooldownS;
            a.Tells.RubberneckPoint = at + new Vector3(0, 0, ChestHeight);
            Stats.Rubbernecks++;
        }
    }

    // ---- Fidgets ----

    private void Fidget(Agent a)
    {
        if (Ctx.BitAim == 0)
            return;
        if (_now < a.Tells.FidgetUntil)
        {
            a.Intent.Aim = true;
            a.Intent.Sprint = false;
            return;
        }
        if (_now < a.Tells.NextFidgetAt)
            return;
        a.Tells.NextFidgetAt = _now + 3;
        if (a.Goal is not (Goal.Roam or Goal.GoZone or Goal.Hunt) || _now - a.Social.QuietSince < TellsT.FidgetQuietS || SeesAnyone(a) || a.Intent.Reload)
            return;
        if (Ctx.IndivFloat(a) >= TellsT.FidgetChance)
            return;
        a.Tells.FidgetUntil = _now + IndivRange(a, 0.25f, 0.5f);
        Stats.Fidgets++;
    }

    // ---- Map familiarity and the lost newbie ----

    /// <summary>
    /// A player who does not know the map takes a beat (about 0.8 s at no
    /// familiarity) at an objective the first time it reaches it in a life:
    /// where is the console, which way is in.
    /// </summary>
    private void Orient(Agent a, Vector2 position, ref MovementArbitrator move)
    {
        if (_now < a.Tells.OrientUntil)
        {
            move.Submit(MovePriority.PauseBeat, MoveSource.Orienting, default, 0f, false, cancelInteract: true, resetStuck: true);
            return;
        }
        if (a.Tonight.Familiarity >= 0.3f && !a.Wants.After(MatchMotivation.LostNewbie))
            return;
        if (a.Goal != Goal.Objective || (uint)a.Objectives.Site >= (uint)_sites.Length || a.Objectives.Site == a.Tells.OrientSite || SeesAnyone(a))
            return;
        if (Vector2.DistanceSquared(position, _sites[a.Objectives.Site].Stand) > 12f * 12f)
            return;
        a.Tells.OrientSite = a.Objectives.Site;
        float beat = 0.8f * (1.2f - a.Tonight.Familiarity) * (a.Wants.After(MatchMotivation.LostNewbie) ? 1.3f : 1f);
        a.Tells.OrientUntil = _now + Math.Clamp(beat, 0.3f, 1.4f);
        Stats.OrientBeats++;
    }

    /// <summary>
    /// The lost newbie (and, a little, anyone who barely knows the map)
    /// leans its walk toward the nearest teammate ahead of it — following
    /// the crowd. Never off the floor, never on an objective's last steps.
    /// </summary>
    private void FollowCrowd(Agent a, ref EntityRecord me, Vector2 position)
    {
        float pull = a.Wants.After(MatchMotivation.LostNewbie) ? 0.45f : _tuning.Individuality.SkillTierHabits && a.Mind.Newcomer ? 0.35f : a.Tonight.Familiarity < 0.3f ? 0.2f : 0f;
        if (pull <= 0 || a.Intent.Speed <= 0 || a.Intent.Move.LengthSquared() < 0.01f
            || a.Goal is not (Goal.Roam or Goal.GoZone or Goal.Hunt or Goal.Objective) || a.Objectives.Interacting)
            return;
        if (a.Goal == Goal.Objective && (uint)a.Objectives.Site < (uint)_sites.Length && Vector2.DistanceSquared(position, _sites[a.Objectives.Site].Stand) < Ctx.BySite(_sites[a.Objectives.Site], 20f) * Ctx.BySite(_sites[a.Objectives.Site], 20f))
            return;
        Vector2 dir = Vector2.Normalize(a.Intent.Move);
        int count = Ctx.QueryNear(position, Scaled(30f));
        float best = float.MaxValue;
        Vector2 toward = default;
        for (int i = 0; i < count; i++)
        {
            int idx = Ctx.Near[i];
            if (idx == a.EntityIndex)
                continue;
            ref EntityRecord mate = ref _entities[idx];
            if (mate.Team != a.Team || (mate.Flags & EntityFlags.Alive) == 0)
                continue;
            Vector2 rel = new Vector2(mate.X, mate.Y) - position;
            float d2 = rel.LengthSquared();
            if (d2 < 36f || d2 >= best || Vector2.Dot(rel, dir) <= 0)
                continue;
            best = d2;
            toward = rel / MathF.Sqrt(d2);
        }
        if (best == float.MaxValue)
            return;
        Vector2 leaned = Vector2.Normalize(dir * (1f - pull) + toward * pull);
        if (Nav.MapOnFloor(new Vector3(position + leaned * 2f, me.Z)))
        {
            a.Intent.Move = leaned;
            Stats.CrowdLeanTicks++;
        }
    }

    // ---- Silent bonds: a human friend from past matches ----

    /// <summary>
    /// At a spawn: a bot that counts a human teammate as a good friend
    /// (revived, carried it, across matches via the roster) may tag along
    /// with them for a while (MindSystem.Gestures.cs ApplyTagAlong).
    /// </summary>
    public void FriendTagAlong(Agent a)
    {
        if (!IndividualityOn || a.Social.LoneWolf || a.Social.TagAlongHuman != 0 || Ctx.Players.Count == 0)
            return;
        foreach ((uint id, PlayerIdentity _) in Ctx.Players)
        {
            if (!_entityIndex.TryGetValue(id, out int hi) || _agentOfEntity[hi] >= 0)
                continue;
            ref EntityRecord h = ref _entities[hi];
            if (h.Team != a.Team || (h.Flags & EntityFlags.Alive) == 0)
                continue;
            float friend = EdgeOf(a, id, RelationKind.Friend);
            if (friend < 0.5f || Ctx.IndivFloat(a) >= 0.5f * friend)
                continue;
            a.Social.TagAlongHuman = id;
            a.Social.TagAlongUntil = _now + IndivRange(a, 25f, 50f);
            Stats.FriendTagAlongs++;
            return;
        }
    }
}
