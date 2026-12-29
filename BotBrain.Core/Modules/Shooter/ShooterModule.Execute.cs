using System.Numerics;
using System.Runtime.CompilerServices;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    /// <summary>
    /// Plays the goal an agent has chosen for one step, and settles what else wants its eyes and its feet through
    /// <see cref="GazeArbitrator"/> and <see cref="MovementArbitrator"/>, before its gear and the room about it have their say.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Play(Agent a, ref EntityRecord me, float dt)
    {
        Vector2 position = new(me.X, me.Y);
        // Under a canopy or on a ladder the traversal has the stick; the goal waits (NavigationSystem.Traversal.cs).
        if (RunTraversal(a, ref me, position, dt))
            return;

        BreakLoops(a, ref me, position); // ShooterModule.Circling.cs
        TakeNewsIn(a); // ShooterModule.Timing.cs
        double now = _now;
        MotorTuning motor = _tuning.Motor;
        a.Nav.PaceDrift += -a.Nav.PaceDrift / motor.PaceTau * dt + motor.PaceSigma * MathF.Sqrt(2f * dt / motor.PaceTau) * a.SimRng.Gaussian();
        a.Nav.StepDrift += -a.Nav.StepDrift / motor.StepDriftTau * dt + motor.StepDriftSigma * MathF.Sqrt(2f * dt / motor.StepDriftTau) * a.SimRng.Gaussian();

        if (now < a.Spawn.ReadyUntil && a.Perception.ThreatLookUntil > now)
            a.Spawn.ReadyUntil = a.Spawn.BeatUntil = 0;

        if (now < a.Spawn.BeatUntil && (a.Spawn.LastZ - me.Z) / MathF.Max(dt, 1e-3f) > 2f)
        {
            if (++a.Spawn.FallingUpdates >= 3)
            {
                a.Spawn.BeatUntil = Math.Max(a.Spawn.BeatUntil, now + a.Spawn.Beat);
                a.Spawn.ReadyUntil = Math.Max(a.Spawn.ReadyUntil, a.Spawn.BeatUntil);
            }
        }
        else
            a.Spawn.FallingUpdates = 0;
        a.Spawn.LastZ = me.Z;

        if (a.Goal != Goal.Objective)
            a.Objectives.Interacting = false;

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
            case Goal.Guard:
                GuardSkill(a, ref me, position);
                break;
            case Goal.Cover:
                TakeCover(a, ref me, position);
                break;
            case Goal.Assist:
                Assist(a, ref me, position);
                break;
            case Goal.Repair:
                RepairSkill(a, ref me, position);
                break;
            case Goal.Charge:
                ChargeSkill(a, ref me, position);
                break;
            case Goal.Mount:
                Vehicles.MountSkill(a, ref me, position);
                break;
            case Goal.Resupply:
                SupplySkill(a, ref me, position);
                break;
            case Goal.Carry:
                CarrySkill(a, ref me, position);
                break;
            default:
                LookAround(a, ref me, position);
                break;
        }

        GazeArbitrator gaze = default;
        MovementArbitrator move = default;
        if (a.Intent.HasLook)
        {
            bool cornerLooking = a.Nav.CornerAhead && a.Goal is Goal.GoZone or Goal.Roam or Goal.Hunt or Goal.Investigate
                && Vector2.DistanceSquared(position, a.Nav.CornerAt) < CornerReach * CornerReach;
            GazePriority baseGaze = a.Goal == Goal.Engage ? GazePriority.CombatAim
                : a.Intent.UseItem ? GazePriority.ActiveAction
                : (a.Goal == Goal.Cover || a.Intent.Interact || a.Objectives.Interacting || cornerLooking || a.Perception.WatchingHotLane) ? GazePriority.TaskLook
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

        if (a.Mind.Has("checks_behind") && a.Goal is not (Goal.Engage or Goal.Cover)
            && !a.Objectives.Interacting && !a.Quirk.GazerPause && now >= a.Quirk.NextLookBackAt)
        {
            FlowTuning ft = _tuning.Flow;
            a.Quirk.NextLookBackAt = now + a.Mind.Own("quirk_look_back", ft.ChecksBehindMinS, ft.ChecksBehindMaxS);
            float forwardYaw = a.Intent.Move.LengthSquared() > 0.01f
                ? MathF.Atan2(a.Intent.Move.Y, a.Intent.Move.X) : me.Yaw;
            float rearYaw = WrapAngle(forwardYaw + MathF.PI + FlowGaussian(a) * 0.25f);
            Vector3 eye = new(position, me.Z + EyeHeight);
            if (IsRearOpen(a, position, forwardYaw) && Nav.WallClearAt(eye, rearYaw, ft.WallClearanceM))
            {
                float swing = MathF.PI / MathF.Max(a.Hands.TurnScale * Ctx.MaxTurn, 0.5f);
                a.Quirk.LookBackUntil = now + MathF.Min(1.5f, swing + FlowRange(a, 0.3f, 0.5f));
                a.Nav.LookBackYaw = rearYaw;
            }
        }
        if (a.Mind.Has("checks_behind") && now < a.Quirk.LookBackUntil
            && a.Goal is not (Goal.Engage or Goal.Cover) && !a.Objectives.Interacting)
        {
            gaze.Submit(GazePriority.QuirkGlance, GazeSource.QuirkLookBack, Ctx.LookAlong(position, me.Z, a.Nav.LookBackYaw, a.Hands.EyeLine), suppressSprint: true);
        }

        if (now < a.Spawn.BeatUntil && a.Goal is not (Goal.Engage or Goal.Cover))
        {
            move.Submit(MovePriority.PauseBeat, MoveSource.SpawnBeat, default, 0f, false, cancelInteract: true, resetStuck: true);
            if (now < a.Spawn.BeatUntil - 0.35)
            {
                Vector3 spawnLook = ComputeSpawnLook(a, ref me, position);
                gaze.Submit(GazePriority.TaskLook, GazeSource.SpawnLook, spawnLook);
            }
        }

        TurnToFire(a, ref gaze);

        if (now < a.Combat.WingmanWaitUntil && !a.Social.LoneWolf && a.Goal is not (Goal.Engage or Goal.Cover) && !SeesAnyone(a))
            move.Submit(MovePriority.PauseBeat, MoveSource.WingmanWait, default, 0f, false, resetStuck: true);

        if (now < a.Combat.PostKillUntil && a.Goal is not (Goal.Engage or Goal.Cover))
        {
            move.Submit(MovePriority.PauseBeat, MoveSource.PostKill, default, 0f, false, resetStuck: true);
            if (a.Mind.Has("reload_after_kill") && a.Reserve > 0 && !SeesAnyone(a))
                a.Intent.Reload = true;
        }

        if (TryGetStrikeEscape(a, position, me.Z, out Vector2 strikeDir))
            move.Submit(MovePriority.StrikeDodge, MoveSource.StrikeDodge, strikeDir, 1f, sprint: true, cancelInteract: true, resetStuck: true);

        TickPart was = Stats.Turn(TickPart.Mind);
        Mind.RunIndividuality(a, ref me, position, ref gaze, ref move); // pauses, startles, glances, panic (MindSystem.Tells.cs)
        Callouts.RunCalloutGaze(a, ref me, position, ref gaze);
        Mind.RunSocialGesture(a, position, ref gaze, ref move);
        Stats.Turn(was);

        move.ApplyTo(ref a.Intent, a, position, now);
        gaze.ApplyTo(ref a.Intent, a);

        if (move.WinningSource == MoveSource.StrikeDodge)
            return;

        // By what the feet do in the end: until 2026-12-29 a bot still taking its beat at the spawn hopped on the spot.
        if (Ctx.BitJump != 0 && a.Combat.SpawnHopsLeft > 0 && now >= a.Combat.SpawnHopNextAt
            && a.Intent.Speed > 0.5f && a.Goal is not (Goal.Engage or Goal.Cover) && !a.Objectives.Interacting)
        {
            a.Combat.JumpUntil = now + 0.12;
            a.Combat.SpawnHopsLeft--;
            a.Combat.SpawnHopNextAt = now + a.SimRng.Range(0.95f, 1.35f);
        }

        Mind.ApplySocialGestureButtons(a);
        Mind.IndividualityButtons(a, ref me, position); // the panic's trigger, fidgets, the newbie's crowd lean

        if (now < a.Combat.JumpUntil && Ctx.BitJump != 0)
        {
            a.Intent.Jump = true;
            a.Intent.Crouch = false;
            a.Intent.Prone = false;
        }

        bool sidearmGrind = a.Mind.SidearmGrind;
        if (Ctx.BitSwapWeapon != 0 && a.Combat.UsingSidearm && now >= a.Combat.NextSwapAt
            && (sidearmGrind ? a.Ammo == 0 && a.Reserve == 0 : a.Goal is not (Goal.Engage or Goal.Cover) && !SeesAnyone(a)))
        {
            a.Combat.SwapWeaponUntil = now + 0.12;
            a.Combat.NextSwapAt = now + (sidearmGrind ? 30.0 : 2.0); // a grinder out of pistol rounds fights on with the rifle a while
            a.Combat.UsingSidearm = false;
        }
        // Grinding sidearm kills (MindSystem.Challenges.cs): out of a fight, the pistol comes out, and stays out while it has rounds.
        else if (Ctx.BitSwapWeapon != 0 && sidearmGrind && !a.Combat.UsingSidearm && now >= a.Combat.NextSwapAt
            && a.Goal is not (Goal.Engage or Goal.Cover) && !SeesAnyone(a))
        {
            a.Combat.SwapWeaponUntil = now + 0.12;
            a.Combat.NextSwapAt = now + 2.0;
            a.Combat.UsingSidearm = true;
        }
        if (now < a.Combat.SwapWeaponUntil && Ctx.BitSwapWeapon != 0)
        {
            a.Intent.SwapWeapon = true;
            a.Intent.Fire = false;
            a.Intent.Reload = false;
        }

        NoteAfterKill(a); // ShooterModule.Timing.cs
        if (a.Goal != Goal.Engage && !a.Intent.Interact && a.Reserve > 0 && a.Ammo < TopUpRounds(a) && !a.Intent.SwapWeapon && a.Social.Gesture == GestureKind.None)
            a.Intent.Reload = true;
        if (a.Intent.Reload)
        {
            a.Intent.Sprint = false;
            a.Intent.Aim = false;
            if (!a.Combat.HasCover)
                a.Social.ReloadIntentAt = now;
        }

        RunGear(a, ref me, position);
        ApplyBodySpace(a, ref me, position);
        Nav.FeelTheWall(a, position, me.Z); // held up by something: along it (NavigationSystem.Walls.cs)
        KeepOffPockets(a, position); // never a step off into a drop with no way back
        Nav.TraversalPostPass(a, ref me, position); // ladder queue and mount, vault press, swimmer's limits (NavigationSystem.Traversal.cs)
    }
}
