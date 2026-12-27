using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

internal sealed partial class Simulation
{
    private List<MapPoint>?[] _openSpawns = new List<MapPoint>?[3];
    private FlowField?[]? _outFields;
    private FootBodyMotor? _motor;
    private LookSpec? _motorLook;
    private MoveSpec? _motorMove;

    private FootBodyMotor Motor()
    {
        LookSpec look = FootLook;
        MoveSpec move = FootMove;
        if (_motor is not null && ReferenceEquals(_motorLook, look) && ReferenceEquals(_motorMove, move))
            return _motor;
        _motorLook = look;
        _motorMove = move;
        _motor = new FootBodyMotor(FootMotorConfig.FromSpecs(move, look));
        return _motor;
    }

    /// <summary>
    /// Spawn points nobody can walk off: on a scrap of floor cut off from the rest (less than half
    /// the biggest island's reach, the body kit's rule, as the reference game's body drops them), or with no floor
    /// at all at their own height or under them. The reference game's spawning vehicles (bunkers, APCs) stand on
    /// points like that and put their riders out at the vehicle's exit; the sandbox has no exits,
    /// so before 2026-12-21 bots spawned at these points stood under the map (the grid's ground, 0,
    /// where the cell is blocked) or on the scrap, and asked for routes to every objective, about
    /// 40 a second on three big levels, until they died.
    /// </summary>
    private void DropTrappedSpawns()
    {
        if (Map.Nav is not { } nav)
            return;
        List<MapPoint> all = [.. _spawns.SelectMany(list => list)];
        List<Vector3> coords = [.. all.Select(p => FloorOfSpawn(Map.PointAt(p), out Vector3 floor) ? floor : new Vector3(p.Position, float.NaN))];
        HashSet<int> trappedIdx = TrappedTracker.FindTrappedIndices(nav, [.. coords.Select(c => float.IsNaN(c.Z) ? default : c)], 0.5f);
        for (int i = 0; i < coords.Count; i++)
            if (float.IsNaN(coords[i].Z))
                trappedIdx.Add(i); // no floor at all: as cut off as a scrap
        HashSet<MapPoint> trapped = [.. trappedIdx.Select(i => all[i])];
        foreach (List<MapPoint> list in _spawns)
            if (list.Any(p => !trapped.Contains(p)))
                list.RemoveAll(trapped.Contains);
        TrappedSpawns = trapped.Count;
    }

    /// <summary>
    /// The floor a body spawned at <paramref name="at"/> stands on: the mesh within 4 m of the
    /// point's own height, else the first floor under it (a drop zone high in the air, which the
    /// sandbox puts straight on the ground). Never the grid's ground, which is 0 under a blocked cell.
    /// </summary>
    private bool FloorOfSpawn(Vector3 at, out Vector3 floor)
    {
        floor = at;
        if (Map.Nav is not { } nav)
            return true;
        if (nav.Snap(at, 4f, out floor))
            return true;
        if (Map.LandingUnder(at + new Vector3(0, 0, 1.5f), out float land, out long polygon) && polygon != 0
            && nav.Snap(new Vector3(at.X, at.Y, land), 1.5f, out floor))
            return true;
        floor = at;
        return false;
    }

    private List<MapPoint> OpenSpawns(int team)
    {
        if (_openSpawns[team] is { } open)
            return open;
        List<Vector2> structures = Interacts?.Demolition?.Infos().Select(i => new Vector2(i.X, i.Y)).ToList() ?? [];
        List<MapPoint> list = [.. _spawns[team].Where(p => !structures.Any(s => Vector2.Distance(s, p.Position) < 7f))];
        _openSpawns[team] = list.Count > 0 ? list : _spawns[team];
        return _openSpawns[team]!;
    }

    public const float ParachuteSpeed = 5.5f;

    private static void Descend(SimPlayer p)
    {
        p.Velocity = default;
        p.Sprinting = false;
        p.Z -= ParachuteSpeed * Dt;
        if (p.Z > p.LandZ)
            return;
        p.Z = p.LandZ;
        p.Polygon = p.LandPolygon;
        p.FallSpeed = 0;
        p.Parachuting = false;
    }

    private bool LandingUnder(Vector3 at, out float height, out long polygon) => Map.LandingUnder(at, out height, out polygon);

    /// <summary>Puts a player under a canopy at <paramref name="z"/> over where it stands (tests, the traversal arena).</summary>
    public bool StartParachute(SimPlayer p, float z)
    {
        if (!LandingUnder(new Vector3(p.Position, z), out float land, out long polygon) || z < land + 2f)
            return false;
        p.Z = z;
        p.Parachuting = true;
        p.LandZ = land;
        p.LandPolygon = polygon;
        p.Velocity = default;
        p.FallSpeed = 0;
        return true;
    }

    /// <summary>Under a canopy with traversal on: the body kit's glide, steered by the stick (centred: straight down, as the sandbox always came down).</summary>
    private void SteerChute(SimPlayer p)
    {
        p.Sprinting = false;
        if (!Motor().StepParachute(Map, ref p.Position, ref p.Velocity, ref p.Z, ref p.LandZ, ref p.LandPolygon, p.MoveX, p.MoveY, p.Yaw, Dt,
            blocked: at => Map.Collides(at.X, at.Y, Map.BodyRadius) && Map.Nav is null, glideByDefault: false))
            return;
        p.Polygon = p.LandPolygon;
        p.FallSpeed = 0;
        p.Parachuting = false;
    }

    /// <summary>
    /// Traversal on a navigation mesh: a ladder or vault under way is
    /// stepped; otherwise one is started when the stick pushes into a ladder's foot (or
    /// "climb" is pressed, with <see cref="ClimbPress"/>) or "vault" is pressed at low cover.
    /// Returns true when the tick's movement is taken.
    /// </summary>
    private bool StepTraversal(SimPlayer p, FootBodyMotor motor, NavMap nav)
    {
        if (p.Step.OnLadder)
        {
            if (ExtendedVerbs && (p.Held & BitJump) != 0)
            {
                FootBodyMotor.LetGoOfLadder(ref p.Step, ref p.Position, ref p.Velocity, ref p.FallSpeed, ref p.Polygon);
                return true;
            }
            float z0 = p.Z;
            motor.StepLadder(nav, ref p.Step, ref p.Position, ref p.Velocity, ref p.Z, ref p.FallSpeed, ref p.Polygon, p.MoveY, Dt);
            p.LadderVz = (p.Z - z0) / Dt;
            p.Sprinting = false;
            return true;
        }
        if (p.Step.Vaulting)
        {
            motor.StepVault(nav, ref p.Step, ref p.Position, ref p.Velocity, ref p.Z, ref p.FallSpeed, ref p.Polygon, Dt);
            p.Sprinting = false;
            return true;
        }
        if (p.FallSpeed != 0)
            return false;
        Vector2 forward = new(MathF.Cos(p.Yaw), MathF.Sin(p.Yaw));
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 heading = forward * p.MoveY + right * p.MoveX;
        Vector3 feet = new(p.Position, p.Z);
        if (motor.TryMountLadder(nav, feet, heading, ClimbPress, (p.Held & _bitClimb) != 0 && _bitClimb != 0, out TraversalStep ladder))
        {
            p.Step = ladder;
            p.Velocity = default;
            p.LadderClimbs++;
            return true;
        }
        if (_bitVault != 0 && motor.TryStartVault(nav, feet, heading, (p.Held & _bitVault) != 0, out TraversalStep vault))
        {
            p.Step = vault;
            p.Vaults++;
            p.Crouched = p.Prone = p.Aiming = false;
            return true;
        }
        return false;
    }

    private void Spawn(SimPlayer p)
    {
        ForwardSpawnSpec? forward = null;
        float spawnZ = float.NaN;
        bool choseSpawn = false;
        SandboxVehicles.SimVehicle? chosenVehicle = null;
        p.Parachuting = false;
        p.Step = default;
        p.Flight = null;
        p.SpawnedAt = Now;
        p.MoveItemTold = false;
        p.Swimming = false;
        SandboxVehicles.Vacate(p);
        if (p.FixedSpawn is { } fixedPosition)
        {
            p.Position = fixedPosition;
            p.Yaw = p.FixedYaw;
        }
        else
        {
            List<MapPoint> spawns = OpenSpawns(Math.Min((int)p.Team, TeamCount - 1));
            choseSpawn = ChosenSpawn(p, out ForwardSpawnSpec? chosen, out chosenVehicle);
            forward = choseSpawn ? chosen : Interacts?.PickForwardSpawn(p.Team, ref _rng);
            MapPoint point = spawns[_rng.NextInt(spawns.Count)];
            Vector2 at = forward is not null ? new Vector2(forward.X, forward.Y) : point.Position;
            spawnZ = forward is not null ? forward.Z : Map.PointAt(point).Z;
            if (forward is not null && Map.Nav is { } fnav && Interacts?.Demolition?.Infos().Any(i => Vector2.Distance(new Vector2(i.X, i.Y), at) < 7f) == true)
            {
                Vector3 home = spawns.Count > 0 ? Map.PointAt(spawns[0]) : new Vector3(at, forward.Z);
                List<Vector3> route = [];
                bool placed = false;
                for (int k = 0; k < 12 && !placed; k++)
                {
                    float yaw = _rng.Range(0f, MathF.Tau);
                    Vector2 out2 = at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * 9f;
                    for (float dz = -6f; dz <= 0f && !placed; dz += 1.5f)
                        if (fnav.Snap(new Vector3(out2, forward.Z + dz), 1.5f, out Vector3 ground) && Map.FindPath(ground, home, route, 20000))
                        {
                            at = new Vector2(ground.X, ground.Y);
                            placed = true;
                        }
                }
            }
            for (int attempt = 0; attempt < 8; attempt++)
            {
                Vector2 candidate = at + new Vector2(_rng.Range(-2f, 2f), _rng.Range(-2f, 2f));
                if (!Map.Collides(candidate.X, candidate.Y))
                {
                    at = candidate;
                    break;
                }
            }
            p.Position = at;
            p.Yaw = p.Team == 0 ? 0 : MathF.PI;
        }
        p.Velocity = default;
        p.Z = Map.GroundAt(p.Position);
        p.Polygon = 0;
        // The point's own height first (2026-12-21): the grid's ground is 0 where its cell is blocked, and
        // Two levels' bots spawned there under the map.
        if (Map.Nav is not null && !float.IsNaN(spawnZ) && FloorOfSpawn(new Vector3(p.Position, spawnZ), out Vector3 spawnFloor))
        {
            p.Position = new Vector2(spawnFloor.X, spawnFloor.Y);
            p.Z = spawnFloor.Z;
        }
        else if (Map.Nav is { } nav && nav.Snap(new Vector3(p.Position, p.Z), 4f, out Vector3 floor))
        {
            p.Position = new Vector2(floor.X, floor.Y);
            p.Z = floor.Z;
        }
        if (forward is not null && Interacts is not null)
        {
            Interacts.ForwardSpawned++;
            if (LandingUnder(new Vector3(p.Position, forward.Z), out float land, out long landPolygon) && forward.Z > land + 2f)
            {
                p.Z = forward.Z;
                p.Parachuting = true;
                p.LandZ = land;
                p.LandPolygon = landPolygon;
            }
        }
        p.FallSpeed = 0;
        p.Pitch = 0;
        if (Profile is not null)
        {
            p.Body = SandboxProfile.Pick([.. Profile.File.Bodies.Select(b => b.Share)], _rng.NextFloat());
            int pick = SandboxProfile.Pick([.. Profile.File.Guns.Select(g => g.Share)], _rng.NextFloat());
            Profile.BodyLives[p.Body]++;
            p.MaxHealth = p.Health = Profile.File.Bodies[p.Body].Health;
            TakeGun(p, p.Loadout >= 0 && p.Loadout < Profile.File.Guns.Count ? p.Loadout : pick);
        }
        else
        {
            p.Health = 100;
            p.Ammo = Magazine;
            p.Reserve = ReserveAmmo;
        }
        p.ReloadTimer = p.FireCooldown = 0;
        p.SinceDamage = 100;
        p.Alive = true;
        p.MoveX = p.MoveY = p.LookX = p.LookY = 0;
        p.Held = 0;
        p.WanderTarget = -1;
        p.BusyUntil = p.HealLeft = 0;
        p.Downed = false;
        p.LauncherId = -1;
        p.Aiming = false;
        p.Crouched = false;
        p.Prone = false;
        p.UsingSidearm = false;
        p.AirborneTimer = p.JumpCooldown = p.MeleeCooldown = p.SwapCooldown = p.SwapBusyTimer = 0;
        p.SidearmAmmo = 12;
        p.SidearmReserve = 36;
        Gear?.Equip(p);
        if (p.FixedSpawn is null)
            Vehicles?.SpawnIn(p, ref _rng, chosenVehicle, choseSpawn);
    }

    private void Turn(SimPlayer p)
    {
        p.Aiming = ExtendedVerbs && (p.Held & BitAim) != 0 && p.ReloadTimer <= 0 && p.SwapBusyTimer <= 0 && !p.Sprinting;
        if (p.Aiming)
            p.AimTicks++;
        float prevYaw = p.Yaw;
        Motor().StepLook(ref p.Yaw, ref p.Pitch, p.LookX, p.LookY, Dt, p.Aiming);
        p.MaxYawStep = MathF.Max(p.MaxYawStep, MathF.Abs(FootBodyMotor.WrapAngle(p.Yaw - prevYaw)));
    }

    private void Walk(SimPlayer p)
    {
        p.AirborneTimer = MathF.Max(0, p.AirborneTimer - Dt);
        p.JumpCooldown = MathF.Max(0, p.JumpCooldown - Dt);
        p.MeleeCooldown = MathF.Max(0, p.MeleeCooldown - Dt);
        p.SwapCooldown = MathF.Max(0, p.SwapCooldown - Dt);
        p.SwapBusyTimer = MathF.Max(0, p.SwapBusyTimer - Dt);

        if (ExtendedVerbs && (p.Held & BitJump) != 0 && p.AirborneTimer <= 0 && p.JumpCooldown <= 0)
        {
            p.AirborneTimer = 0.45f;
            p.JumpCooldown = 0.85f;
            p.Jumps++;
        }
        p.Prone = ExtendedVerbs && p.AirborneTimer <= 0 && (p.Held & BitProne) != 0;
        p.Crouched = ExtendedVerbs && p.AirborneTimer <= 0 && !p.Prone && (p.Held & BitCrouch) != 0;
        if (p.Prone)
            p.ProneTicks++;
        else if (p.Crouched)
            p.CrouchTicks++;

        if (StepMoves(p))
            return; // in the air by a special move (SimMoves.cs)
        FootBodyMotor motor = Motor();
        if (Traversal && Map.Nav is { } tnav)
        {
            if (StepTraversal(p, motor, tnav))
                return;
            p.Swimming = FootBodyMotor.InWater(tnav, p.Polygon);
            if (p.Swimming)
            {
                p.Crouched = p.Prone = p.Aiming = false;
                p.SwimTicks++;
            }
        }
        float stickLimit = 1f;
        if (Gear is not null && Now < p.BusyUntil)
        {
            stickLimit = 0.35f;
            p.Held &= ~BitSprint;
        }
        bool sprintReq = (p.Held & BitSprint) != 0 && p.ReloadTimer <= 0 && (p.Held & BitFire) == 0 && !p.Aiming;
        Vector2 wanted = motor.ComputeWantedVelocity(p.MoveX, p.MoveY, p.Yaw, sprintReq, p.Crouched, p.Prone, p.Aiming, out bool sprinting, stickLimit);
        if (Traversal && p.Swimming)
        {
            wanted = motor.SwimVelocity(p.MoveX, p.MoveY, p.Yaw, stickLimit);
            sprinting = false;
        }
        if (Profile is not null)
            wanted *= Profile.File.Bodies[p.Body].Speed;
        if (Now < p.BurstUntil && sprinting)
            wanted *= p.BurstSpeed;
        p.Sprinting = sprinting;
        p.Velocity = motor.StepVelocity(p.Velocity, wanted, Dt);

        Vector2 oldPosition = p.Position;
        float oldZ = p.Z;
        long oldPolygon = p.Polygon;
        Vector2 wantedPosition = p.Position + p.Velocity * Dt;
        if (PlayAreas.TryGetValue(p.Team, out PlayArea? area) && area.Leaves(p.Position, wantedPosition))
        {
            Vector2 slid = PlayArea.Slide(area.Outline, p.Position, wantedPosition);
            if (Vector2.Distance(slid, p.Position) < 0.5f * Vector2.Distance(wantedPosition, p.Position))
                BorderTicks++;
            p.Velocity = (slid - p.Position) / Dt;
            wantedPosition = slid;
        }
        if (Vehicles is { SolidOnFoot: true } solid)
            wantedPosition = solid.KeepOut(p.Position, wantedPosition);
        if (Map.Nav is { } nav)
        {
            float walked = FootBodyMotor.OffTheMesh(Map, p.Position, p.Z, p.Polygon)
                ? motor.WalkOffMesh(Map, ref p.Position, ref p.Velocity, ref p.Z, ref p.FallSpeed, ref p.Polygon, wantedPosition, Dt)
                : motor.WalkOnMesh(nav, ref p.Position, ref p.Velocity, ref p.Z, ref p.FallSpeed, ref p.Polygon,
                    wantedPosition, Dt, applyVelocityProjection: true, immediateDrop: true, overlay: BodyOverlay());
            if (PointBlockedByBarrier(new Vector3(p.Position, p.Z), Map.BodyRadius) && !PointBlockedByBarrier(new Vector3(oldPosition, oldZ), Map.BodyRadius))
            {
                p.Position = oldPosition;
                p.Z = oldZ;
                p.Polygon = oldPolygon;
                p.Velocity = default;
                return;
            }
            p.Distance += walked;
            return;
        }
        Vector2 next = Map.Move(p.Position, wantedPosition);
        if (next != wantedPosition && Map.HasGround && !Map.IsBlocked(wantedPosition)
            && Map.GroundAt(wantedPosition) < p.Z - 0.6f
            && !Map.Collides(wantedPosition.X, wantedPosition.Y, Map.BodyRadius)
            && NoWayOut(p.Position))
            next = wantedPosition;
        if (PointBlockedByBarrier(new Vector3(next, p.Z), Map.BodyRadius) && !PointBlockedByBarrier(new Vector3(oldPosition, oldZ), Map.BodyRadius))
        {
            p.Velocity = default;
            return;
        }
        if (next.X != wantedPosition.X)
            p.Velocity.X = 0;
        if (next.Y != wantedPosition.Y)
            p.Velocity.Y = 0;
        p.Distance += Vector2.Distance(next, p.Position);
        p.Position = next;

        float ground = Map.GroundAt(next);
        if (ground < p.Z - 0.05f)
        {
            p.FallSpeed += 9.81f * Dt;
            p.Z = MathF.Max(ground, p.Z - p.FallSpeed * Dt);
        }
        else
        {
            p.Z = ground;
            p.FallSpeed = 0;
        }
    }

    private bool NoWayOut(Vector2 at)
    {
        _outFields ??= [.. _spawns.Select(list => list.Count > 0 ? Map.BuildFlowField(list[0].Position) : null)];
        bool any = false;
        foreach (FlowField? field in _outFields)
        {
            if (field is null)
                continue;
            any = true;
            if (!float.IsPositiveInfinity(field.DistanceFrom(new Vector3(at, 0))))
                return false;
        }
        return any;
    }

    private void Wander(SimPlayer p)
    {
        if (_interest.Count == 0)
            return;
        if (p.WanderTarget < 0 || Vector2.DistanceSquared(p.Position, _interest[p.WanderTarget].Position) < 16f)
        {
            p.WanderTarget = _rng.NextInt(_interest.Count);
            p.WanderSteer = p.Position;
        }
        if (!_wanderFields.TryGetValue(p.WanderTarget, out FlowField? field))
            _wanderFields[p.WanderTarget] = field = Map.BuildFlowField(_interest[p.WanderTarget].Position);
        if (Tick % 6 == 0 || Vector2.DistanceSquared(p.Position, p.WanderSteer) < 1f)
            p.WanderSteer = field.SteerPoint(p.Position);
        Vector2 to = p.WanderSteer - p.Position;
        if (to.LengthSquared() < 0.01f)
        {
            p.MoveX = p.MoveY = 0;
            return;
        }
        float error = FootBodyMotor.WrapAngle(MathF.Atan2(to.Y, to.X) - p.Yaw);
        p.Yaw = FootBodyMotor.WrapAngle(p.Yaw + Math.Clamp(error, -3f * Dt, 3f * Dt));
        p.MoveX = 0;
        p.MoveY = MathF.Abs(error) < 0.6f ? 1f : 0.3f;
        p.LookX = p.LookY = 0;
    }
}
