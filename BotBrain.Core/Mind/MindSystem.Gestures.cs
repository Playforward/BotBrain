using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    private const float GestureThankReach = 14f;       // [guess] Max distance to thank a medic by name/eye-contact.
    private const float MirrorScanRange = 6f;          // [guess] Distance within which human crouch/jump gestures draw notice.
    private const double MirrorScanInterval = 0.06;    // [guess] Throttle for nearby human-gesture polling.
    private const double MirrorEchoCooldown = 6.0;     // [guess] Minimum gap between MirrorBot gesture echoes.
    private const double GestureDamageQuiet = 2.0;     // [guess] Seconds after taking damage before gestures can play.
    private const float NemesisTauntRange = 18f;       // [guess] Max distance from slain nemesis for a payback taunt.
    private const float TagAlongFollowMin = 6f;        // [guess] Minimum follow gap behind tagged human teammate.
    private const float TagAlongFollowMax = 38f;       // [guess] Maximum tether distance for casual tag-along.
    private const float DriverGlanceRange = 18f;       // [guess] Distance to notice running teammates while boarding.

    /// <summary>[guess] ~50% of bots acknowledge a revive or heal; medics and casuals slightly more often.</summary>
    internal static bool IsThanker(Persona p) =>
        PersonaHash.Float(p.Seed, "gesture_thanker", 0f, 1f) < (p.Archetype is PlayArchetype.Medic or PlayArchetype.Casual ? 0.65f : 0.48f);

    /// <summary>[guess] ~15% of bots taunt after settling a strong nemesis grudge.</summary>
    internal static bool IsTaunter(Persona p) =>
        p.Composure < -0.35f && p.Boldness > 0.35f && PersonaHash.Float(p.Seed, "gesture_taunter", 0f, 1f) < 0.55f;

    /// <summary>[guess] Probability a bot echoes an out-of-combat human crouch/jump greeting.</summary>
    internal static float SocialEchoChance(Persona p) =>
        Math.Clamp(0.50f + (p.Archetype is PlayArchetype.Casual or PlayArchetype.Medic or PlayArchetype.Wildcard ? 0.25f
            : p.Archetype == PlayArchetype.Camper ? -0.25f : 0f) + 0.08f * p.Curiosity, 0.20f, 0.90f);

    internal bool GestureBlocked(Agent a) =>
        a.Vehicle.Mode != ControlMode.FootShooter
        || a.Goal is Goal.Engage or Goal.Cover
        || SeesAnyone(a)
        || (a.Combat.LastAttacker != 0 && _now - a.Combat.LastAttackedAt < GestureDamageQuiet)
        || a.Combat.Suppression > 1.0f
        || a.Objectives.Interacting;

    internal void ClearGesture(Agent a)
    {
        a.Social.Gesture = GestureKind.None;
        a.Social.GestureUntil = 0;
        a.Social.GestureTarget = 0;
        a.Social.GestureShootGround = false;
    }

    public void TriggerThankYou(Agent a, uint helperEntity)
    {
        if (helperEntity == 0 || !IsThanker(a.P) || GestureBlocked(a))
            return;
        if (!_entityIndex.TryGetValue(helperEntity, out int hi))
            return;
        ref EntityRecord he = ref _entities[hi];
        if ((he.Flags & EntityFlags.Alive) == 0 || Vector2.DistanceSquared(PositionOf(a.EntityIndex), new Vector2(he.X, he.Y)) > GestureThankReach * GestureThankReach)
            return;
        a.Social.Gesture = GestureKind.ThankYou;
        a.Social.GestureTarget = helperEntity;
        a.Social.GesturePoint = new Vector3(he.X, he.Y, he.Z + EyeHeight);
        a.Social.GestureStartedAt = _now;
        a.Social.GestureUntil = _now + a.SimRng.Range(0.35f, 0.55f);
        a.Social.GestureShootGround = false;
    }

    private void ObserveNearbyHumanGesture(Agent a, Vector2 position)
    {
        if (a.Social.Gesture != GestureKind.None || GestureBlocked(a)
            || _now < a.Social.NextHumanScanAt || _now < a.Social.LastMirrorEchoAt + MirrorEchoCooldown)
            return;
        a.Social.NextHumanScanAt = _now + MirrorScanInterval;

        int count = Ctx.QueryNear(position, MirrorScanRange);
        int humanIdx = -1;
        float bestD2 = MirrorScanRange * MirrorScanRange;
        for (int i = 0; i < count; i++)
        {
            int idx = Ctx.Near[i];
            ref EntityRecord e = ref _entities[idx];
            if ((e.Flags & EntityFlags.Human) == 0 || e.Team != a.Team || (e.Flags & EntityFlags.Alive) == 0)
                continue;
            Vector2 toBot = position - new Vector2(e.X, e.Y);
            float d2 = toBot.LengthSquared();
            if (d2 >= bestD2)
                continue;
            if (d2 >= 0.25f)
            {
                Vector2 hFwd = new(MathF.Cos(e.Yaw), MathF.Sin(e.Yaw));
                if (Vector2.Dot(hFwd, toBot / MathF.Sqrt(d2)) < 0.45f)
                    continue;
            }
            bestD2 = d2;
            humanIdx = idx;
        }
        if (humanIdx < 0)
        {
            a.Social.WatchHumanEntity = 0;
            a.Social.WatchHumanCrouchToggles = 0;
            return;
        }

        ref EntityRecord human = ref _entities[humanIdx];
        bool crouched = (human.Flags & EntityFlags.Crouched) != 0;
        if (a.Social.WatchHumanEntity != human.Id)
        {
            a.Social.WatchHumanEntity = human.Id;
            a.Social.WatchHumanWasCrouched = crouched;
            a.Social.WatchHumanCrouchToggles = 0;
            a.Social.WatchHumanWindowStart = _now;
        }
        else if (crouched != a.Social.WatchHumanWasCrouched)
        {
            a.Social.WatchHumanWasCrouched = crouched;
            if (_now - a.Social.WatchHumanWindowStart > 2.0)
            {
                a.Social.WatchHumanWindowStart = _now;
                a.Social.WatchHumanCrouchToggles = 1;
            }
            else
                a.Social.WatchHumanCrouchToggles++;
        }

        bool jumped = (human.Flags & EntityFlags.Airborne) != 0 && Ctx.BitJump != 0;
        bool crouchSpam = a.Social.WatchHumanCrouchToggles >= 2;
        if (!jumped && !crouchSpam)
            return;

        a.Social.WatchHumanCrouchToggles = 0;
        a.Social.LastMirrorEchoAt = _now;
        Relate(a, human.Id, ShooterModule.GestureBondFriend, 0, 0, new Vector2(human.X, human.Y), human.Z);
        float chance = SocialEchoChance(a.P);
        if (a.SimRng.NextFloat() >= chance)
            return;

        a.Social.GestureTarget = human.Id;
        a.Social.GesturePoint = new Vector3(human.X, human.Y, human.Z + EyeHeight);
        a.Social.GestureStartedAt = _now;
        a.Social.GestureShootGround = false;
        if (jumped)
        {
            a.Social.Gesture = GestureKind.MirrorJump;
            a.Social.GestureUntil = _now + a.SimRng.Range(0.35f, 0.55f);
            a.Combat.JumpUntil = _now + 0.12;
        }
        else
        {
            a.Social.Gesture = GestureKind.MirrorCrouch;
            a.Social.GestureUntil = _now + a.SimRng.Range(0.55f, 0.85f);
        }

        if (!a.Social.LoneWolf && a.SimRng.NextFloat() < chance * 0.70f)
        {
            a.Social.TagAlongHuman = human.Id;
            a.Social.TagAlongUntil = _now + a.SimRng.Range(20f, 40f);
        }
    }

    public void TryStartNemesisTaunt(Agent a, int victimEntityIndex, float angerBeforeKill)
    {
        if (angerBeforeKill < StrongAnger || !IsTaunter(a.P)
            || a.Vehicle.Mode != ControlMode.FootShooter || (a.Combat.LastAttacker != 0 && _now - a.Combat.LastAttackedAt < 0.6)
            || a.Combat.Suppression > 1.0f || a.Objectives.Interacting)
            return;
        ref EntityRecord victim = ref _entities[victimEntityIndex];
        Vector2 myPos = PositionOf(a.EntityIndex);
        Vector2 vPos = new(victim.X, victim.Y);
        if (Vector2.DistanceSquared(myPos, vPos) > NemesisTauntRange * NemesisTauntRange)
            return;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            if (track.State == TrackState.Visible && track.Entity != victim.Id)
                return;
        }
        if (a.Goal == Goal.Engage && a.TargetEntity == victim.Id)
        {
            SetGoal(a, Goal.None);
            a.TargetTrack = -1;
            a.TargetEntity = 0;
            a.NeedsDecision = true;
        }
        a.Social.Gesture = GestureKind.NemesisTaunt;
        a.Social.GestureTarget = victim.Id;
        a.Social.GesturePoint = new Vector3(victim.X, victim.Y, victim.Z + 0.2f);
        a.Social.GestureStartedAt = _now;
        a.Social.GestureUntil = _now + a.SimRng.Range(1.2f, 1.8f);
        a.Social.GestureShootGround = Ctx.BitCrouch == 0 || a.SimRng.NextFloat() < 0.35f;
    }

    public void RunSocialGesture(Agent a, Vector2 position, ref GazeArbitrator gaze, ref MovementArbitrator move)
    {
        NodAtSpawn(a, position); // MindSystem.Chemistry.cs
        ObserveNearbyHumanGesture(a, position);
        if (a.Social.Gesture == GestureKind.None)
            return;
        if (GestureBlocked(a) || _now >= a.Social.GestureUntil)
        {
            ClearGesture(a);
            return;
        }
        if (a.Social.GestureTarget != 0 && a.Social.Gesture != GestureKind.NemesisTaunt && _entityIndex.TryGetValue(a.Social.GestureTarget, out int ti))
        {
            ref EntityRecord te = ref _entities[ti];
            if ((te.Flags & EntityFlags.Alive) != 0)
                a.Social.GesturePoint = new Vector3(te.X, te.Y, te.Z + EyeHeight);
        }

        double elapsed = _now - a.Social.GestureStartedAt;
        switch (a.Social.Gesture)
        {
            case GestureKind.ThankYou:
            case GestureKind.MirrorCrouch:
                Vector3 look = a.Social.GesturePoint;
                if (Ctx.BitCrouch == 0)
                    look.Z += (((int)(elapsed * 7.0) & 1) == 0 ? -0.45f : 0.15f);
                gaze.Submit(GazePriority.SocialGesture, GazeSource.SocialGesture, look, suppressSprint: true);
                move.Submit(MovePriority.PauseBeat, MoveSource.SocialGesture, default, 0f, false, resetStuck: true);
                break;
            case GestureKind.MirrorJump:
                gaze.Submit(GazePriority.SocialGesture, GazeSource.SocialGesture, a.Social.GesturePoint, suppressSprint: true);
                move.Submit(MovePriority.PauseBeat, MoveSource.SocialGesture, default, 0f, false, resetStuck: true);
                break;
            case GestureKind.NemesisTaunt:
                Vector2 toBody = new Vector2(a.Social.GesturePoint.X, a.Social.GesturePoint.Y) - position;
                float dist = toBody.Length();
                gaze.Submit(GazePriority.SocialGesture, GazeSource.SocialGesture, a.Social.GesturePoint, suppressSprint: true);
                if (dist > 2.0f)
                    move.Submit(MovePriority.PauseBeat, MoveSource.SocialGesture, toBody / dist, 0.55f, false, resetStuck: true);
                else
                    move.Submit(MovePriority.PauseBeat, MoveSource.SocialGesture, default, 0f, false, resetStuck: true);
                break;
        }
    }

    public void ApplySocialGestureButtons(Agent a)
    {
        if (a.Social.Gesture == GestureKind.None)
            return;
        if (GestureBlocked(a) || _now >= a.Social.GestureUntil)
        {
            ClearGesture(a);
            return;
        }
        double elapsed = _now - a.Social.GestureStartedAt;
        if (a.Social.Gesture is GestureKind.ThankYou or GestureKind.MirrorCrouch)
        {
            if (Ctx.BitCrouch != 0)
            {
                a.Intent.Crouch = ((int)(elapsed * 7.0) & 1) == 0;
                a.Intent.Sprint = false;
            }
        }
        else if (a.Social.Gesture == GestureKind.NemesisTaunt)
        {
            if (!a.Social.GestureShootGround && Ctx.BitCrouch != 0)
            {
                a.Intent.Crouch = ((int)(elapsed * 6.0) & 1) == 0;
                a.Intent.Sprint = false;
            }
            else if (a.Social.GestureShootGround && a.Ammo > 4 && elapsed is >= 0.35 and <= 0.85)
            {
                a.Intent.Fire = ((int)(elapsed * 10.0) & 1) == 0;
                a.Intent.Sprint = false;
            }
        }
    }

    public void ApplyTagAlong(Agent a, ref EntityRecord me, Vector2 position, ref Vector2 direction)
    {
        if (a.Social.TagAlongHuman == 0)
            return;
        if (_now >= a.Social.TagAlongUntil || !_entityIndex.TryGetValue(a.Social.TagAlongHuman, out int hi))
        {
            a.Social.TagAlongHuman = 0;
            return;
        }
        ref EntityRecord human = ref _entities[hi];
        if ((human.Flags & EntityFlags.Alive) == 0 || human.Team != a.Team)
        {
            a.Social.TagAlongHuman = 0;
            return;
        }
        if (a.Goal != Goal.Roam)
            return;
        Vector2 toHuman = new Vector2(human.X, human.Y) - position;
        float dist = toHuman.Length();
        if (dist <= TagAlongFollowMin || dist >= TagAlongFollowMax)
            return;
        Vector2 steered = Vector2.Normalize(direction * 0.35f + (toHuman / dist) * 0.65f);
        if (Nav.MapOnFloor(new Vector3(position + steered * 2f, me.Z)))
            direction = steered;
    }

    public void DriverWaitGlance(Agent a, byte team, Vector2 vehiclePos)
    {
        if (a.Vehicle.DrivePhase != DrivePhase.Boarding)
            return;
        int count = Ctx.QueryNear(vehiclePos, DriverGlanceRange);
        int bestIdx = -1;
        float bestD2 = DriverGlanceRange * DriverGlanceRange;
        for (int i = 0; i < count; i++)
        {
            int idx = Ctx.Near[i];
            ref EntityRecord mate = ref _entities[idx];
            if (mate.Team != team || (mate.Flags & EntityFlags.Alive) == 0 || (mate.Flags & EntityFlags.InSeat) != 0)
                continue;
            Vector2 toVeh = vehiclePos - new Vector2(mate.X, mate.Y);
            float d2 = toVeh.LengthSquared();
            if (d2 < 9f || d2 >= bestD2)
                continue;
            float speed = MathF.Sqrt(mate.Vx * mate.Vx + mate.Vy * mate.Vy);
            if (speed < 2.0f)
                continue;
            Vector2 velDir = new(mate.Vx / speed, mate.Vy / speed);
            if (Vector2.Dot(velDir, toVeh / MathF.Sqrt(d2)) < 0.4f)
                continue;
            bestD2 = d2;
            bestIdx = idx;
        }
        if (bestIdx < 0)
            return;
        ref EntityRecord runner = ref _entities[bestIdx];
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(runner.X, runner.Y, runner.Z + EyeHeight);
        a.Trace.LastGazeSource = GazeSource.SocialGesture;
        a.Vehicle.DriveBoardUntil = Math.Min(a.Vehicle.SeatedAt + 10.0, Math.Max(a.Vehicle.DriveBoardUntil, _now + 1.5));
    }
}
