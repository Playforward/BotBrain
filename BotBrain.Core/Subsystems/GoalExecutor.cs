using System.Numerics;
using System.Runtime.CompilerServices;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Executes the winning goal handler for an agent and arbitrates competing gaze
/// and movement requests through <see cref="GazeArbitrator"/> and
/// <see cref="MovementArbitrator"/> before gear/body-space post-passes.
/// </summary>
internal sealed class GoalExecutor
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Execute(World world, Agent a, ref EntityRecord me, float dt)
    {
        Vector2 position = new(me.X, me.Y);
        a.Intent = default;
        a.WatchingHotLane = false;

        if (a.Mode != ControlMode.FootShooter)
        {
            world.SeatedSkill(a, ref me, position, dt);
            return;
        }

        // Under a canopy or on a ladder the traversal has the stick; the goal waits (World.Traversal.cs).
        if (world.RunTraversal(a, ref me, position, dt))
            return;

        double now = world.Now;
        MotorTuning motor = world.Tuning.Motor;
        a.PaceDrift += -a.PaceDrift / motor.PaceTau * dt + motor.PaceSigma * MathF.Sqrt(2f * dt / motor.PaceTau) * a.SimRng.Gaussian();
        a.StepDrift += -a.StepDrift / motor.StepDriftTau * dt + motor.StepDriftSigma * MathF.Sqrt(2f * dt / motor.StepDriftTau) * a.SimRng.Gaussian();

        if (now < a.SpawnReadyUntil && a.ThreatLookUntil > now)
            a.SpawnReadyUntil = a.SpawnBeatUntil = 0;

        if (now < a.SpawnBeatUntil && (a.SpawnLastZ - me.Z) / MathF.Max(dt, 1e-3f) > 2f)
        {
            if (++a.FallingUpdates >= 3)
            {
                a.SpawnBeatUntil = Math.Max(a.SpawnBeatUntil, now + a.SpawnBeat);
                a.SpawnReadyUntil = Math.Max(a.SpawnReadyUntil, a.SpawnBeatUntil);
            }
        }
        else
            a.FallingUpdates = 0;
        a.SpawnLastZ = me.Z;

        if (a.Goal != Goal.Objective)
            a.Interacting = false;

        switch (a.Goal)
        {
            case Goal.Engage:
                world.Engage(a, ref me, position);
                break;
            case Goal.Investigate:
            case Goal.GoZone:
            case Goal.Roam:
            case Goal.Hunt:
                world.Travel(a, ref me, position);
                break;
            case Goal.Hold:
                world.Hold(a, ref me, position);
                break;
            case Goal.Camp:
                world.Camp(a, ref me, position);
                break;
            case Goal.Objective:
                world.PlaySite(a, ref me, position);
                break;
            case Goal.Guard:
                world.GuardSkill(a, ref me, position);
                break;
            case Goal.Cover:
                world.TakeCover(a, ref me, position);
                break;
            case Goal.Assist:
                world.Assist(a, ref me, position);
                break;
            case Goal.Repair:
                world.RepairSkill(a, ref me, position);
                break;
            case Goal.Charge:
                world.ChargeSkill(a, ref me, position);
                break;
            case Goal.Mount:
                world.MountSkill(a, ref me, position);
                break;
            case Goal.Resupply:
                world.SupplySkill(a, ref me, position);
                break;
            case Goal.Carry:
                world.CarrySkill(a, ref me, position);
                break;
            default:
                world.LookAround(a, ref me, position);
                break;
        }

        GazeArbitrator gaze = default;
        MovementArbitrator move = default;
        if (a.Intent.HasLook)
        {
            bool cornerLooking = a.CornerAhead && a.Goal is Goal.GoZone or Goal.Roam or Goal.Hunt or Goal.Investigate
                && Vector2.DistanceSquared(position, a.CornerAt) < World.CornerReach * World.CornerReach;
            GazePriority baseGaze = a.Goal == Goal.Engage ? GazePriority.CombatAim
                : a.Intent.UseItem ? GazePriority.ActiveAction
                : (a.Goal == Goal.Cover || a.Intent.Interact || a.Interacting || cornerLooking || a.WatchingHotLane) ? GazePriority.TaskLook
                : GazePriority.IdleWatch;
            GazeSource baseSource = a.Goal == Goal.Engage ? GazeSource.CombatAim
                : a.Goal == Goal.None ? GazeSource.IdleWatch
                : GazeSource.TaskLook;
            gaze.Submit(baseGaze, baseSource, a.Intent.LookPoint, a.Intent.LookYawRate, pitchRate: a.Intent.LookPitchRate);
        }
        if (a.Intent.Move != default || a.Intent.Speed > 0f)
        {
            MovePriority baseMove = a.Goal == Goal.Engage ? MovePriority.CombatFootwork : MovePriority.TaskMove;
            MoveSource baseMoveSrc = a.Goal == Goal.Engage ? MoveSource.CombatFootwork : MoveSource.TaskMove;
            move.Submit(baseMove, baseMoveSrc, a.Intent.Move, a.Intent.Speed, a.Intent.Sprint);
        }

        if (a.P.Has("checks_behind") && a.Goal is not (Goal.Engage or Goal.Cover)
            && !a.Interacting && !a.GazerPause && now >= a.NextQuirkLookBackAt)
        {
            FlowTuning ft = world.Tuning.Flow;
            a.NextQuirkLookBackAt = now + PersonaHash.Float(a.P.Seed, "quirk_look_back", ft.ChecksBehindMinS, ft.ChecksBehindMaxS);
            float forwardYaw = a.Intent.Move.LengthSquared() > 0.01f
                ? MathF.Atan2(a.Intent.Move.Y, a.Intent.Move.X) : me.Yaw;
            float rearYaw = World.WrapAngle(forwardYaw + MathF.PI + world.FlowGaussian(a) * 0.25f);
            Vector3 eye = new(position, me.Z + world.EyeHeight);
            if (world.IsRearOpen(a, position, forwardYaw) && world.WallClearAt(eye, rearYaw, ft.WallClearanceM))
            {
                float swing = MathF.PI / MathF.Max(a.P.Sensitivity * world.MaxTurnRate, 0.5f);
                a.QuirkLookBackUntil = now + MathF.Min(1.5f, swing + world.FlowRange(a, 0.3f, 0.5f));
                a.LookBackYaw = rearYaw;
            }
        }
        if (a.P.Has("checks_behind") && now < a.QuirkLookBackUntil
            && a.Goal is not (Goal.Engage or Goal.Cover) && !a.Interacting)
        {
            gaze.Submit(GazePriority.QuirkGlance, GazeSource.QuirkLookBack, world.LookAlong(position, me.Z, a.LookBackYaw, a.P.EyeLine), suppressSprint: true);
        }

        if (now < a.SpawnBeatUntil && a.Goal is not (Goal.Engage or Goal.Cover))
        {
            move.Submit(MovePriority.PauseBeat, MoveSource.SpawnBeat, default, 0f, false, cancelInteract: true, resetStuck: true);
            if (now < a.SpawnBeatUntil - 0.35)
            {
                Vector3 spawnLook = world.ComputeSpawnLook(a, ref me, position);
                gaze.Submit(GazePriority.TaskLook, GazeSource.SpawnLook, spawnLook);
            }
        }

        world.TurnToFire(a, ref gaze);

        if (now < a.WingmanWaitUntil && !a.LoneWolf && a.Goal is not (Goal.Engage or Goal.Cover) && !World.SeesAnyone(a))
            move.Submit(MovePriority.PauseBeat, MoveSource.WingmanWait, default, 0f, false, resetStuck: true);

        if (world.HasJumpBit && a.SpawnHopsLeft > 0 && now >= a.SpawnHopNextAt
            && a.Intent.Speed > 0.5f && a.Goal is not (Goal.Engage or Goal.Cover) && !a.Interacting)
        {
            a.JumpUntil = now + 0.12;
            a.SpawnHopsLeft--;
            a.SpawnHopNextAt = now + a.SimRng.Range(0.95f, 1.35f);
        }

        if (now < a.PostKillUntil && a.Goal is not (Goal.Engage or Goal.Cover))
        {
            move.Submit(MovePriority.PauseBeat, MoveSource.PostKill, default, 0f, false, resetStuck: true);
            if (a.P.Has("reload_after_kill") && a.Reserve > 0 && !World.SeesAnyone(a))
                a.Intent.Reload = true;
        }

        if (world.TryGetStrikeEscape(a, position, me.Z, out Vector2 strikeDir))
            move.Submit(MovePriority.StrikeDodge, MoveSource.StrikeDodge, strikeDir, 1f, sprint: true, cancelInteract: true, resetStuck: true);

        world.RunIndividuality(a, ref me, position, ref gaze, ref move); // pauses, startles, glances, panic (World.Tells.cs)
        world.RunCalloutGaze(a, ref me, position, ref gaze);
        world.RunSocialGesture(a, position, ref gaze, ref move);

        move.ApplyTo(ref a.Intent, a, position, now);
        gaze.ApplyTo(ref a.Intent, a);

        if (move.WinningSource == MoveSource.StrikeDodge)
            return;

        world.ApplySocialGestureButtons(a);
        world.IndividualityButtons(a, ref me, position); // the panic's trigger, fidgets, the newbie's crowd lean

        if (now < a.JumpUntil && world.HasJumpBit)
        {
            a.Intent.Jump = true;
            a.Intent.Crouch = false;
            a.Intent.Prone = false;
        }

        bool sidearmGrind = world.SidearmGrind(a);
        if (world.HasSwapWeaponBit && a.UsingSidearm && now >= a.NextSwapAt
            && (sidearmGrind ? a.Ammo == 0 && a.Reserve == 0 : a.Goal is not (Goal.Engage or Goal.Cover) && !World.SeesAnyone(a)))
        {
            a.SwapWeaponUntil = now + 0.12;
            a.NextSwapAt = now + (sidearmGrind ? 30.0 : 2.0); // a grinder out of pistol rounds fights on with the rifle a while
            a.UsingSidearm = false;
        }
        // Grinding sidearm kills (World.Challenges.cs): out of a fight, the pistol comes out, and stays out while it has rounds.
        else if (world.HasSwapWeaponBit && sidearmGrind && !a.UsingSidearm && now >= a.NextSwapAt
            && a.Goal is not (Goal.Engage or Goal.Cover) && !World.SeesAnyone(a))
        {
            a.SwapWeaponUntil = now + 0.12;
            a.NextSwapAt = now + 2.0;
            a.UsingSidearm = true;
        }
        if (now < a.SwapWeaponUntil && world.HasSwapWeaponBit)
        {
            a.Intent.SwapWeapon = true;
            a.Intent.Fire = false;
            a.Intent.Reload = false;
        }

        if (a.Goal != Goal.Engage && !a.Intent.Interact && a.Reserve > 0 && a.Ammo < world.TopUpRounds(a) && !a.Intent.SwapWeapon && a.Gesture == GestureKind.None)
            a.Intent.Reload = true;
        if (a.Intent.Reload)
        {
            a.Intent.Sprint = false;
            a.Intent.Aim = false;
            if (!a.HasCover)
                a.ReloadIntentAt = now;
        }

        world.RunGear(a, ref me, position);
        world.ApplyBodySpace(a, ref me, position);
        world.FeelTheWall(a, position, me.Z); // held up by something: along it (World.Walls.cs)
        world.KeepOffPockets(a, position); // never a step off into a drop with no way back
        world.TraversalPostPass(a, ref me, position); // ladder queue and mount, vault press, swimmer's limits (World.Traversal.cs)
    }
}
