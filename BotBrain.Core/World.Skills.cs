using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

public sealed partial class World
{
    /// <summary>Turns the current goal into what the hands should be doing this moment.</summary>
    private void RunSkill(Agent a, float dt)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 position = new(me.X, me.Y);
        a.Intent = default;
        // The getting-ready beat ends at once at fire: nobody keeps fiddling
        // with the loadout while shot at (cycle 03 item 1).
        if (_now < a.SpawnReadyUntil && a.ThreatLookUntil > _now)
            a.SpawnReadyUntil = 0;
        if (a.Goal != Goal.Objective)
            a.Interacting = false;
        switch (a.Goal)
        {
            case Goal.Engage:
                Engage(a, ref me, position);
                break;
            case Goal.Investigate:
            case Goal.GoZone:
            case Goal.Roam:
            case Goal.Hunt:
                Travel(a, ref me, position);
                break;
            case Goal.Hold:
                Hold(a, ref me, position);
                break;
            case Goal.Camp:
                Camp(a, ref me, position);
                break;
            case Goal.Objective:
                PlaySite(a, ref me, position);
                break;
            case Goal.Cover:
                TakeCover(a, ref me, position);
                break;
            default:
                LookAround(a, ref me, position);
                break;
        }
        TurnToFire(a);
        // Just killed someone: a short beat — hands busy, eyes still moving, no
        // feet — before it moves on. A fresh fight or being pinned ends it at once.
        if (_now < a.PostKillUntil && a.Goal is not (Goal.Engage or Goal.Cover))
        {
            a.Intent.Move = default;
            a.Intent.Speed = 0;
            a.Intent.Sprint = false;
            // Standing still on purpose is not being stuck.
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
        }
        // Topping up the magazine when nothing is happening. The moment is
        // personal (the bolder keep a fuller magazine) and situational: under
        // recent fire or with a believed enemy close, only a really low mag is
        // worth stopping for.
        if (a.Goal != Goal.Engage && !a.Intent.Interact && a.Reserve > 0 && a.Ammo < TopUpRounds(a))
            a.Intent.Reload = true;
        // Nobody reloads at a full sprint: the mag work happens at a jog or standing.
        if (a.Intent.Reload)
            a.Intent.Sprint = false;
    }

    /// <summary>
    /// The round count below which a bot not in a fight wants a top-up: by
    /// persona (bolder players top up sooner, expecting the next fight) and
    /// situation (under recent fire, or with a believed enemy right there,
    /// wait until the magazine is really low) — not a fixed trigger.
    /// </summary>
    private float TopUpRounds(Agent a)
    {
        bool uneasy = _now - a.LastAttackedAt < 3 || a.Suppression > 2
            || BelievedEnemyNear(a, PositionOf(a.EntityIndex), 50f, 2f);
        return uneasy ? 8f : 10f + 16f * a.P.Aggression;
    }

    /// <summary>
    /// Whether an enemy is believed within reach, metres: seen now, or
    /// remembered from no longer ago than <paramref name="fresh"/> seconds
    /// (a memory from ten seconds back does not stop a player topping up).
    /// </summary>
    private bool BelievedEnemyNear(Agent a, Vector2 position, float reach, float fresh)
    {
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State is not (TrackState.Visible or TrackState.Lost))
                continue;
            if (track.State == TrackState.Lost && _now - track.SeenAt >= fresh)
                continue;
            // Distances from where they are believed to be, not the stale last-sight range.
            if (Vector2.DistanceSquared(track.Position, position) < reach * reach)
                return true;
        }
        return false;
    }

    /// <summary>Beyond this, metres, bursts are a few rounds with time to re-aim between.</summary>
    private const float LongRange = 40f;
    /// <summary>How quickly a held aiming error is walked in while firing, seconds (to about a third).</summary>
    private const float AimWalkInSeconds = 1.5f;

    private void Engage(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.TargetTrack < 0 || a.Tracks[a.TargetTrack].Entity != a.TargetEntity)
        {
            a.NeedsDecision = true;
            return;
        }
        ref Track track = ref a.Tracks[a.TargetTrack];
        if (track.State != TrackState.Visible)
        {
            // Lost sight mid-fight: the fight holds through a blink (Decide
            // commits) — the crosshair stays where they were last known and
            // the feet keep fighting, but nobody shoots at a guess.
            a.NeedsDecision = true;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = new Vector3(track.Position, track.Height + ChestHeight);
            Vector2 toLast = track.Position - position;
            float lastRange = MathF.Max(0.5f, toLast.Length());
            Vector2 lastRight = new(toLast.Y / lastRange, -toLast.X / lastRange);
            if (_now >= a.StrafeUntil)
            {
                a.StrafeDirection = a.Rng.NextFloat() > a.P.StrafeHabit ? 0 : a.Rng.NextFloat() < 0.5f ? -1 : 1;
                a.StrafeUntil = _now + a.Rng.Range(0.4f, 1.4f);
            }
            if (a.StrafeDirection != 0 && !_map.OnFloor(new Vector3(position + lastRight * a.StrafeDirection * 1.2f, me.Z)))
                a.StrafeDirection = -a.StrafeDirection;
            if (a.StrafeDirection != 0)
            {
                a.Intent.Move = lastRight * a.StrafeDirection;
                a.Intent.Speed = 1;
            }
            return;
        }

        // Aim where they are believed to be now, not where they were last seen.
        Vector2 target = track.Position + track.Velocity * (float)(_now - track.SeenAt);
        Vector2 to = target - position;
        float distance = MathF.Max(0.5f, to.Length());
        Vector2 forward = to / distance;
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 relative = track.Velocity - new Vector2(me.Vx, me.Vy);
        // Where the agent believes the middle of them is: off by a little that
        // stays put (an angle, so it matters on a small, far figure) and is
        // walked in while the shots go out. Drawn anew for a new target, or
        // after a while away from this one.
        if (a.AimBiasEntity != a.TargetEntity || _now - a.AimBiasAt > 2)
        {
            a.AimBiasEntity = a.TargetEntity;
            a.AimBias = new Vector2(a.Rng.Gaussian(), a.Rng.Gaussian()) * a.P.AimBias;
        }
        else if (a.FireHeld)
            a.AimBias *= MathF.Exp(-(float)(_now - a.AimBiasAt) / AimWalkInSeconds);
        a.AimBiasAt = _now;
        Vector2 aimAt = target + right * (a.AimBias.X * distance);
        float aimHeight = track.Height + ChestHeight + a.AimBias.Y * distance;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(aimAt, aimHeight);
        a.Intent.LookYawRate = (to.X * relative.Y - to.Y * relative.X) / (distance * distance);

        // On target is judged against that belief, and far away "close enough" is an angle, not the body.
        Vector2 toAim = aimAt - position;
        float yawError = WrapAngle(MathF.Atan2(toAim.Y, toAim.X) - me.Yaw);
        float pitchError = MathF.Atan2(aimHeight - (me.Z + EyeHeight), distance) - me.Pitch;
        bool onTarget = MathF.Abs(yawError) < MathF.Max(MathF.Atan2(0.45f, distance) * a.P.TriggerSlop, a.P.TriggerFloor)
            && MathF.Abs(pitchError) < MathF.Max(MathF.Atan2(0.7f, distance) * a.P.TriggerSlop, a.P.TriggerFloor);
        // A camper fights from its spot: no closing in, and only the odd sidestep.
        bool camping = Camping(a, position);
        // The hands cannot have got there yet: a person needs their reaction
        // time of continuous sight before the first shot, longer if they were
        // caught moving and have to settle, quicker already pre-aimed on a spot.
        bool moving = me.Vx * me.Vx + me.Vy * me.Vy > 1f;
        float dwell = a.P.Reaction * (camping ? 0.5f : moving ? 1.5f : 1f);
        bool settled = _now - track.VisibleSince >= dwell;
        // Too far to bother: close in first, unless dug in or already under fire.
        bool hold = distance > a.P.HoldFireRange && !camping && _now - a.LastAttackedAt > 4;
        bool fire = onTarget && a.Ammo > 0 && !hold && settled;
        if (fire)
        {
            // Held trigger up close, bursts further out, a few rounds at a time far away.
            if (a.BurstEnd == 0)
                a.BurstEnd = _now + (distance < 15f ? 1.5f
                    : distance < LongRange ? 0.8f - 0.5f * a.P.BurstDiscipline
                    : 0.12f + 0.25f * (1 - a.P.BurstDiscipline));
            else if (_now >= a.BurstEnd)
            {
                a.PauseUntil = _now + (distance < LongRange ? a.Rng.Range(0.12f, 0.35f) : a.Rng.Range(0.3f, 0.7f));
                a.BurstEnd = 0;
            }
            fire = _now >= a.PauseUntil;
        }
        a.Intent.Fire = fire;
        a.Intent.Reload = a.Ammo == 0;

        if (_now >= a.StrafeUntil)
        {
            float habit = camping ? a.P.StrafeHabit * 0.3f : a.P.StrafeHabit;
            a.StrafeDirection = a.Rng.NextFloat() > habit ? 0 : a.Rng.NextFloat() < 0.5f ? -1 : 1;
            a.StrafeUntil = _now + a.Rng.Range(0.4f, 1.4f);
        }
        if (a.StrafeDirection != 0 && !_map.OnFloor(new Vector3(position + right * a.StrafeDirection * 1.2f, me.Z)))
            a.StrafeDirection = -a.StrafeDirection;
        Vector2 move = right * a.StrafeDirection * 0.9f;
        if (distance > a.P.PreferredRange && !camping)
            move += forward * 0.8f;
        else if (distance < 6f)
            move -= forward * 0.6f;
        if (move.LengthSquared() > 0.01f)
        {
            a.Intent.Move = Vector2.Normalize(move);
            a.Intent.Speed = 1;
        }
    }

    private void Travel(Agent a, ref EntityRecord me, Vector2 position)
    {
        bool investigating = a.Goal == Goal.Investigate;
        // Where it expects an enemy at the end of this stretch: walks the last of it, eyes on that spot.
        Vector2? closingOn = investigating ? a.PathGoal : a.Goal == Goal.Hunt && !a.HasHuntVia ? a.HuntPoint : null;
        if (!a.HasSteer || _now >= a.SteerRefreshAt || Vector2.DistanceSquared(position, a.Steer) < 1.44f)
        {
            if (a.Goal == Goal.Hunt)
            {
                if (!HuntSteer(a, position))
                {
                    a.NeedsDecision = true;
                    return;
                }
            }
            else if (a.Goal == Goal.Camp)
            {
                if (a.CampSpot < 0 || !RouteTo(a, position, _campPoints![a.CampSpot].Position, _map.PointAt(_campPoints[a.CampSpot]).Z))
                {
                    EndCamp(a);
                    return;
                }
            }
            else if (investigating)
            {
                if (a.Path.Count == 0 || !FollowPath(a, position))
                {
                    // No route, or knocked off it: ask for a new one from here.
                    ForgetInvestigateRoute(a);
                    a.NeedsDecision = true;
                    return;
                }
                if (a.PathIndex == a.Path.Count - 1 && Vector2.DistanceSquared(position, a.Steer) < 4f)
                {
                    // Got there and nobody is here. Let it go.
                    if (a.TargetTrack >= 0 && a.Tracks[a.TargetTrack].State == TrackState.Lost)
                        a.Tracks[a.TargetTrack].State = TrackState.Free;
                    a.NeedsDecision = true;
                    return;
                }
            }
            else if (a.Flow is not null)
            {
                a.Steer = a.Flow.SteerPoint(new Vector3(position, me.Z));
                if (a.Goal == Goal.Roam && Vector2.DistanceSquared(position, a.Flow.Target) < 36f)
                {
                    PickRoamTarget(a, position, own: true); // got there; somewhere else next
                    ConsiderCamping(a, position);
                }
            }
            a.HasSteer = true;
            // How long a steering point is held before the next look: the
            // persona's repath delay (0.25–1.1 s). Slow repathers overshoot
            // corners (cycle 03 item 3).
            a.SteerRefreshAt = _now + a.P.RepathTau;
        }

        Vector2 to = a.Steer - position;
        float length = to.Length();
        if (length < 0.05f)
            return;
        Vector2 direction = to / length;
        // Travel texture (cycle 03 item 3), Roam and Hunt only so nothing
        // here touches a fight: the bot's own pace, a heading wobble sized by
        // persona, a slowly wandering line, and soft spacing to a teammate
        // alongside (worked out once per decision, never per tick).
        bool textured = a.Goal is Goal.Roam or Goal.Hunt;
        if (textured)
        {
            float dt = _tickDt;
            Vector2 raw = direction;
            direction = Vector2.Normalize(direction + Wandering(a));
            if (a.SpacingBias.LengthSquared() > 0.001f)
                direction = Vector2.Normalize(direction + a.SpacingBias * 0.5f);
            float wobble = a.LifeRng.Gaussian() * a.P.HeadingNoise * MathF.Sqrt(dt);
            float ca = MathF.Cos(wobble), sa = MathF.Sin(wobble);
            direction = new Vector2(direction.X * ca - direction.Y * sa, direction.X * sa + direction.Y * ca);
            // Texture never steers into a wall: if the blended direction has
            // no floor a step ahead, walk the plain way and let the wobble
            // live on open ground only.
            if (!_map.OnFloor(new Vector3(position + direction * 2f, me.Z)))
                direction = raw;
        }
        // Sprint is a choice, not the default (cycle 02): near a believed
        // enemy, near where the team lately met one, while rattled, or walking
        // in to a camp spot, a player is careful — jog. Also a short pause now
        // and then on a quiet way, to look a corner or vantage over.
        bool pausing = a.Goal == Goal.Roam && _now < a.RoamPauseUntil;
        if (pausing)
        {
            // Standing to look is not being stuck.
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
        }
        else
            CheckStuck(a, position, ref direction);
        a.Intent.Move = pausing ? default : direction;
        // The bot's own pace (cycle 03 item 3) on its own wandering legs —
        // Roam, Hunt, GoZone, Investigate — where a population spans about
        // 2:1 from slowest to fastest. Objective and camp approaches keep
        // the body's full speed: nobody dawdles on the way to work. Below
        // 0.8 the body's sprint check (a near-full stick) never fires: those
        // players jog everywhere they wander.
        bool ownLegs = a.Goal is Goal.Roam or Goal.Hunt or Goal.Investigate or Goal.GoZone;
        a.Intent.Speed = pausing ? 0 : ownLegs ? a.P.SpeedMult : 1f;
        bool careful = a.Suppression > 0
            || BelievedEnemyNear(a, position, 45f, a.P.MemorySeconds)
            || ContactNear(a.Team, position, 30f)
            || a.Goal == Goal.Camp;
        a.Intent.Sprint = !careful && !pausing && (!ownLegs || a.P.SpeedMult >= 0.8f)
            && (closingOn is not { } end || Vector2.DistanceSquared(position, end) > 30f * 30f);

        // Eyes: mostly where the feet are going, with the odd glance to the side.
        if (_now >= a.NextGlanceAt)
        {
            a.GlanceOffset = a.Rng.Gaussian() * 0.6f * a.P.ScanHabit * (a.Intent.Sprint ? 0.3f : 1f);
            a.GlanceUntil = _now + a.Rng.Range(0.4f, 1.0f);
            a.NextGlanceAt = a.GlanceUntil + a.Rng.Range(1.5f, 5f) / (0.5f + a.P.ScanHabit);
            if (a.Goal == Goal.Roam)
            {
                // A pause on a quiet way, and longer the further the bot has
                // walked since the last one ("wait longer after a long move",
                // Chen 2008's ON/OFF rhythm). Same single draw as before; the
                // pressure saturates so late-life bots are not parked.
                if (a.Rng.NextFloat() < (0.05f + 0.1f * a.P.ScanHabit)
                    * (0.3f + MathF.Min(a.PauseTravelled, 100f) / 50f))
                {
                    a.RoamPauseUntil = _now + Math.Clamp(a.Rng.LogNormal(1.1f, 0.55f), 0.4f, 5f);
                    a.PauseTravelled = 0;
                }
            }
        }
        a.PauseTravelled += MathF.Sqrt(me.Vx * me.Vx + me.Vy * me.Vy) * _tickDt;
        a.Intent.HasLook = true;
        if (closingOn is { } spot && Vector2.DistanceSquared(position, spot) < 20f * 20f)
        {
            a.Intent.LookPoint = new Vector3(spot, me.Z + ChestHeight);
        }
        else
        {
            float heading = MathF.Atan2(direction.Y, direction.X) + (_now < a.GlanceUntil ? a.GlanceOffset : 0);
            a.Intent.LookPoint = new Vector3(position + new Vector2(MathF.Cos(heading), MathF.Sin(heading)) * 20f, me.Z + EyeHeight - 0.1f);
        }
    }

    /// <summary>
    /// The wandering line (cycle 03 item 3): a slowly evolving offset on the
    /// steer direction, capped at the persona's <c>Wander</c>. Per-life
    /// execution noise — the same bot walks a different curve each life.
    /// </summary>
    private Vector2 Wandering(Agent a)
    {
        if (_now >= a.WanderNextAt)
        {
            a.WanderNextAt = _now + a.LifeRng.Range(1.5f, 4f);
            a.WanderVec += new Vector2(a.LifeRng.Gaussian(), a.LifeRng.Gaussian()) * a.P.Wander * 0.5f;
            float cap = a.P.Wander, len = a.WanderVec.Length();
            if (len > cap)
                a.WanderVec *= cap / len;
        }
        return a.WanderVec;
    }

    /// <summary>
    /// Walks a stored route: drops waypoints already reached, skips ahead to
    /// the furthest of the next few that is a straight walk from here, and
    /// returns false when not even the next one is (pushed off the route), so
    /// the caller searches again from where the body really is.
    /// </summary>
    private bool FollowPath(Agent a, Vector2 position)
    {
        Vector3 feet = Feet(a);
        while (a.PathIndex < a.Path.Count - 1 && Vector2.DistanceSquared(position, Flat(a.Path[a.PathIndex])) < 1.44f)
            a.PathIndex++;
        for (int k = Math.Min(a.Path.Count - 1, a.PathIndex + 3); k > a.PathIndex; k--)
        {
            if (_map.ClearPath(feet, a.Path[k]))
            {
                a.PathIndex = k;
                break;
            }
        }
        a.Steer = Flat(a.Path[a.PathIndex]);
        // Routes hug corners, so a body a little off the line still counts as on it: only its centre must see the waypoint.
        if (_map.OpenLine(feet, a.Path[a.PathIndex]))
            return true;
        // Cut the corner it just rounded: back to that corner first.
        if (a.PathIndex > 0 && _map.OpenLine(feet, a.Path[a.PathIndex - 1]))
        {
            a.Steer = Flat(a.Path[a.PathIndex - 1]);
            return true;
        }
        return false;
    }

    /// <summary>Makes the next decision search a new route for the investigation instead of keeping this one.</summary>
    private static void ForgetInvestigateRoute(Agent a)
    {
        a.Path.Clear();
        a.PathGoal = new Vector2(1e9f);
    }

    /// <summary>
    /// No progress for a second means stuck on something: step sideways and
    /// pick a new line. A stored route is searched again from here; stuck three
    /// times running on the way to a guessed place, the agent gives up on it.
    /// </summary>
    private void CheckStuck(Agent a, Vector2 position, ref Vector2 direction)
    {
        if (_now >= a.StuckCheckAt)
        {
            if (a.StuckCheckAt > 0 && Vector2.DistanceSquared(position, a.StuckReference) < 0.25f)
            {
                a.SidestepUntil = _now + 0.5;
                a.SidestepDirection = a.Rng.NextFloat() < 0.5f ? -1 : 1;
                a.HasSteer = false;
                Stats.StuckEvents++;
                Stats.GoalStuck[(int)a.Goal]++;
                a.StuckRun++;
                if (a.Goal == Goal.Hunt)
                {
                    a.Path.Clear();
                    if (a.StuckRun >= 3)
                    {
                        a.Hunt = HuntReason.None;
                        a.NeedsDecision = true;
                    }
                }
                else if (a.Goal == Goal.Camp)
                {
                    a.Path.Clear();
                    if (a.StuckRun >= 3)
                        EndCamp(a);
                }
                else if (a.Goal == Goal.Investigate)
                {
                    ForgetInvestigateRoute(a);
                    if (a.StuckRun >= 3 && a.TargetTrack >= 0 && a.Tracks[a.TargetTrack].State == TrackState.Lost)
                        a.Tracks[a.TargetTrack].State = TrackState.Free;
                    a.NeedsDecision = true;
                }
            }
            else
            {
                a.StuckRun = 0;
            }
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
        }
        if (_now < a.SidestepUntil)
            direction = Vector2.Normalize(direction * 0.3f + new Vector2(-direction.Y, direction.X) * a.SidestepDirection);
    }

    private void Hold(Agent a, ref EntityRecord me, Vector2 position)
    {
        ref Zone zone = ref _zones[a.Zone];
        if (!a.HasHoldPoint || _now >= a.HoldUntil)
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                float angle = a.Rng.Range(0, 2 * MathF.PI), radius = zone.Radius * 0.8f * MathF.Sqrt(a.Rng.NextFloat());
                Vector2 candidate = zone.Position + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
                if (!_map.Standable(new Vector3(candidate, zone.Height)))
                    continue;
                a.HoldPoint = candidate;
                a.HasHoldPoint = true;
                break;
            }
            a.HoldUntil = _now + a.Rng.Range(3f, 9f);
        }
        if (a.HasHoldPoint)
        {
            Vector2 to = a.HoldPoint - position;
            float length = to.Length();
            if (length > 1f)
            {
                a.Intent.Move = to / length;
                a.Intent.Speed = 0.7f;
            }
        }
        LookAround(a, ref me, position);
    }

    private void LookAround(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (_now >= a.ScanUntil)
        {
            a.ScanYaw = WrapAngle(a.ScanYaw + a.Rng.Gaussian() * 1.0f);
            a.ScanUntil = _now + a.Rng.Range(1f, 3f) / (0.5f + a.P.ScanHabit);
        }
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(position + new Vector2(MathF.Cos(a.ScanYaw), MathF.Sin(a.ScanYaw)) * 20f, me.Z + EyeHeight - 0.1f);
    }

    /// <summary>
    /// The hands. Takes what the skill wants and produces stick and trigger
    /// values the way a thumb would: the aim is re-planned a few times a
    /// second from a noisy estimate of the error, the thumb takes time to get
    /// where it is going, and it is never perfectly still.
    /// </summary>
    private void RunMotor(Agent a, float dt, ActFrame act)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        ref Intent intent = ref a.Intent;
        Persona p = a.P;

        if (intent.HasLook)
        {
            if (_now >= a.NextPlanAt)
            {
                Vector3 eye = new(me.X, me.Y, me.Z + EyeHeight);
                Vector3 d = intent.LookPoint - eye;
                float yawError = WrapAngle(MathF.Atan2(d.Y, d.X) - me.Yaw);
                float pitchError = MathF.Atan2(d.Z, MathF.Sqrt(d.X * d.X + d.Y * d.Y)) - me.Pitch;
                // The error is judged, not measured: bigger turns are judged worse.
                yawError = yawError * (1 + p.AimNoise * a.Rng.Gaussian()) + p.AimJitter * a.Rng.Gaussian();
                pitchError = pitchError * (1 + p.AimNoise * a.Rng.Gaussian()) + p.AimJitter * a.Rng.Gaussian();
                float yawRate = yawError / p.AimTimeConstant + intent.LookYawRate * p.Pursuit;
                float pitchRate = pitchError / p.AimTimeConstant;
                // Stick right turns right, which is decreasing yaw.
                Vector2 target = new(-StickFor(yawRate, _maxTurn), StickFor(pitchRate, _maxPitch));
                float length = target.Length();
                a.LookTarget = length > 1 ? target / length : target;
                a.NextPlanAt = _now + p.PlanInterval * a.Rng.Range(0.7f, 1.3f);
            }
        }
        else
        {
            a.LookTarget = default;
        }
        // Ordinary pushes go straight where the plan wants them. When the
        // plan asks for the top of the range — the whip turn at a spotted
        // enemy or a route bend, which is where the stick used to pin — the
        // thumb rises to a persona peak for a moment and then carries the
        // turn further out on the stick, easing off. Nobody holds the stick
        // on its stop; how hard they whip and how far out they carry the
        // long way round is personality.
        float demand = a.LookTarget.Length();
        const float top = 0.95f;
        float peak = 0.88f + 0.12f * p.Rotate;
        float carry = 0.78f + 0.05f * p.Rotate;
        if (demand > top)
        {
            if (a.PushHoldUntil == 0)
            {
                // Whip up: a couple of ticks to the persona's peak, then carry.
                a.PushCap = MathF.Min(peak, a.PushCap + dt / 0.06f);
                if (a.PushCap >= peak - 0.01f)
                    a.PushHoldUntil = _now + 0.1 + 0.1 * p.Rotate;
            }
            else if (_now >= a.PushHoldUntil)
                a.PushCap = MathF.Max(carry, a.PushCap - dt / 0.1f);
        }
        else
        {
            a.PushCap = demand;
            a.PushHoldUntil = 0;
        }
        Vector2 eased = a.PushCap < demand ? a.LookTarget * (a.PushCap / demand) : a.LookTarget;
        Spring(ref a.LookStick, ref a.LookVelocity, eased, p.ThumbSpeed, dt);
        float unsteady = p.Tremor * (0.3f + a.LookStick.Length());
        Vector2 look = a.LookStick + new Vector2(a.Rng.Gaussian(), a.Rng.Gaussian()) * unsteady;

        // Movement is relative to the view: forward on the stick is wherever the camera faces.
        Vector2 wanted = default;
        if (intent.Speed > 0)
        {
            Vector2 forward = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
            Vector2 right = new(forward.Y, -forward.X);
            wanted = new Vector2(Vector2.Dot(intent.Move, right), Vector2.Dot(intent.Move, forward)) * intent.Speed;
        }
        a.MoveStick += (wanted - a.MoveStick) * (1 - MathF.Exp(-dt / 0.07f));

        if (intent.Fire != a.FireWanted)
        {
            a.FireWanted = intent.Fire;
            a.FireChangeAt = _now + (intent.Fire ? a.Rng.Range(0.05f, 0.12f) : a.Rng.Range(0.03f, 0.1f));
        }
        if (a.FireHeld != a.FireWanted && _now >= a.FireChangeAt)
            a.FireHeld = a.FireWanted;

        uint held = 0;
        if (a.FireHeld)
            held |= _bitFire;
        if (intent.Sprint)
            held |= _bitSprint;
        if (intent.Reload)
            held |= _bitReload;
        if (intent.Interact)
            held |= _bitInteract;

        a.Sent = new ActRecord
        {
            Slot = (ushort)a.Slot,
            FromTick = _tick,
            Axis0 = ToAxis(a.MoveStick.X),
            Axis1 = ToAxis(a.MoveStick.Y),
            Axis2 = ToAxis(look.X),
            Axis3 = ToAxis(look.Y),
            Held = held,
        };
        act.Add(a.Sent);
    }

    /// <summary>The stick deflection that produces a turn rate, inverting the game's response curve.</summary>
    private float StickFor(float rate, float maxRate)
    {
        float r = MathF.Min(1f, MathF.Abs(rate) / maxRate);
        if (r < 1e-3f)
            return 0;
        return MathF.Sign(rate) * (_deadzone + (1 - _deadzone) * MathF.Pow(r, _inverseExponent));
    }

    /// <summary>A critically damped spring, stepped exactly so it is stable at any tick length.</summary>
    private static void Spring(ref Vector2 value, ref Vector2 velocity, Vector2 target, float omega, float dt)
    {
        float decay = MathF.Exp(-omega * dt);
        Vector2 offset = value - target;
        Vector2 temp = (velocity + omega * offset) * dt;
        value = target + (offset + temp) * decay;
        velocity = (velocity - omega * temp) * decay;
    }

    private static short ToAxis(float value) => (short)(Math.Clamp(value, -1f, 1f) * 32767f);
}
