using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.BodyKit;

/// <summary>Per-game parameters for on-foot locomotion, posture speeds, stick turning, and mesh gravity.</summary>
public sealed record FootMotorConfig
{
    public float WalkSpeed { get; init; } = 4.2f;
    public float SprintSpeed { get; init; } = 6.5f;
    public float CrouchSpeed { get; init; } = 2.0f;
    public float ProneSpeed { get; init; } = 0.9f;
    public float AimSpeedScale { get; init; } = 0.65f;
    public float SideWalkSpeed { get; init; }
    public float SideSprintSpeed { get; init; }
    public float Accel { get; init; } = 40f;
    public float MoveDeadzone { get; init; } = 0.15f;
    public float SprintMinForward { get; init; } = 0.7f;
    public float SprintMinMagnitude { get; init; } = 0.8f;
    public float Gravity { get; init; } = 9.81f;
    public float StepTolerance { get; init; } = 0.05f;
    public float DropMinSpeedSq { get; init; } = 0.25f;
    public float StepUpHeight { get; init; } = 0.6f;
    public float JumpVelocity { get; init; } = 4.5f;
    public float SlideFriction { get; init; } = 8f;
    public float PitchMin { get; init; } = -1.4f;
    public float PitchMax { get; init; } = 1.4f;
    public LookSpec Look { get; init; } = new();

    public static FootMotorConfig FromSpecs(MoveSpec move, LookSpec look) => new()
    {
        WalkSpeed = move.WalkMS,
        SprintSpeed = move.SprintMS,
        CrouchSpeed = move.CrouchMS,
        Look = look,
    };
}

/// <summary>Mutable kinematic state integrated by <see cref="FootBodyMotor"/>.</summary>
public struct FootBodyState
{
    public Vector2 Position;
    public Vector2 Velocity;
    public float Height;
    public float FallSpeed;
    public float Yaw;
    public float Pitch;
    public long Polygon;
    public bool Sprinting;
    public bool Grounded;
}

/// <summary>Shared game-agnostic on-foot movement, stick turning, jump, and NavMap mesh integration.</summary>
public sealed class FootBodyMotor(FootMotorConfig config)
{
    public FootMotorConfig Config { get; } = config;

    public static float WrapAngle(float angle)
    {
        while (angle > MathF.PI) angle -= 2 * MathF.PI;
        while (angle < -MathF.PI) angle += 2 * MathF.PI;
        return angle;
    }

    public static float StickCurve(float stick, LookSpec look)
    {
        float magnitude = MathF.Abs(stick);
        if (magnitude <= look.Deadzone)
            return 0;
        float norm = MathF.Min(1f, (magnitude - look.Deadzone) / MathF.Max(1e-4f, 1f - look.Deadzone));
        return MathF.Sign(stick) * MathF.Pow(norm, look.CurveExponent);
    }

    public float StickCurve(float stick) => StickCurve(stick, Config.Look);

    public void StepLook(ref float yaw, ref float pitch, float lookX, float lookY, float dt, bool aiming = false)
    {
        LookSpec look = Config.Look;
        float aimScale = aiming && look.AimScale > 0 ? Math.Clamp(look.AimScale, 0.1f, 1f) : 1f;
        yaw = WrapAngle(yaw - StickCurve(lookX, look) * look.MaxTurnDegS * aimScale * (MathF.PI / 180f) * dt);
        pitch = Math.Clamp(pitch + StickCurve(lookY, look) * look.MaxPitchDegS * aimScale * (MathF.PI / 180f) * dt,
            Config.PitchMin, Config.PitchMax);
    }

    public float ComputeSpeed(float moveX, float moveY, bool sprinting, bool crouched, bool prone, bool aiming)
    {
        float walk = Config.WalkSpeed;
        float sprint = Config.SprintSpeed;
        if (Config.SideWalkSpeed > 0 || Config.SideSprintSpeed > 0)
        {
            float sideWalk = Config.SideWalkSpeed > 0 ? Config.SideWalkSpeed : walk;
            float sideSprint = Config.SideSprintSpeed > 0 ? Config.SideSprintSpeed : sprint;
            float ax = MathF.Abs(moveX), ay = MathF.Abs(moveY);
            float denom = ax + ay;
            if (denom > 1e-4f)
            {
                walk = (ay * walk + ax * sideWalk) / denom;
                sprint = (ay * sprint + ax * sideSprint) / denom;
            }
        }
        float speed = sprinting ? sprint : prone ? Config.ProneSpeed : crouched ? Config.CrouchSpeed : walk;
        if (aiming && !sprinting)
            speed *= Config.AimSpeedScale;
        return speed;
    }

    public Vector2 ComputeWantedVelocity(float moveX, float moveY, float yaw, bool sprintHeld,
        bool crouched, bool prone, bool aiming, out bool sprinting, float stickLimit = 1f)
    {
        Vector2 stick = new(moveX, moveY);
        float rawLen = stick.Length();
        float cap = MathF.Min(1f, stickLimit);
        float magnitude = MathF.Min(cap, rawLen);
        sprinting = sprintHeld && !crouched && !prone && moveY > Config.SprintMinForward && magnitude > Config.SprintMinMagnitude;
        if (magnitude < Config.MoveDeadzone || rawLen < 1e-6f)
            return Vector2.Zero;

        float speed = ComputeSpeed(stick.X, stick.Y, sprinting, crouched, prone, aiming);
        Vector2 forward = new(MathF.Cos(yaw), MathF.Sin(yaw));
        Vector2 right = new(forward.Y, -forward.X);
        return (forward * stick.Y + right * stick.X) / rawLen * magnitude * speed;
    }

    public Vector2 StepVelocity(Vector2 current, Vector2 wanted, float dt, bool grounded = true)
    {
        float accel = grounded ? Config.Accel : MathF.Max(1f, Config.SlideFriction);
        Vector2 delta = wanted - current;
        float maxStep = accel * dt;
        float deltaLen = delta.Length();
        return deltaLen > maxStep && deltaLen > 1e-6f ? current + delta * (maxStep / deltaLen) : wanted;
    }

    public bool StepJump(ref FootBodyState state)
    {
        if (!state.Grounded || state.FallSpeed > 0)
            return false;
        state.FallSpeed = -Config.JumpVelocity;
        state.Grounded = false;
        return true;
    }

    public static float FloorUnder(NavMap nav, Vector2 position, float height, long polygon)
    {
        if (polygon == 0 || !nav.Mesh.GetTileAndPolyByRef(polygon, out var tile, out var poly).Succeeded())
            return height;
        return nav.Mesh.GetPolyHeight(tile, poly, NavMap.ToRecast(new Vector3(position, height)), out float h)
            ? h : height;
    }

    public float WalkOnMesh(NavMap nav, ref Vector2 position, ref Vector2 velocity, ref float height,
        ref float fallSpeed, ref long polygon, Vector2 target, float dt, bool applyVelocityProjection = true, bool immediateDrop = false)
    {
        Vector2 oldPos = position;
        float floor;
        Vector2 flat;
        if (!immediateDrop && (fallSpeed > 0 || height > FloorUnder(nav, position, height, polygon) + Config.StepTolerance))
        {
            Vector3 across = nav.Move(new Vector3(position, height), new Vector3(target, height), ref polygon);
            flat = new Vector2(across.X, across.Y);
            floor = across.Z;
        }
        else
        {
            Vector3 moved = nav.Move(new Vector3(position, height), new Vector3(target, height), ref polygon);
            flat = new Vector2(moved.X, moved.Y);
            floor = moved.Z;
            if (Vector2.DistanceSquared(flat, target) > 1e-4f)
            {
                bool stopped = Vector2.Distance(flat, oldPos) < 0.5f * Vector2.Distance(target, oldPos);
                if (stopped && velocity.LengthSquared() > Config.DropMinSpeedSq && nav.DropAt(moved, velocity, out Vector3 landing))
                {
                    flat = new Vector2(landing.X, landing.Y);
                    if (immediateDrop)
                    {
                        polygon = 0;
                        position = flat;
                        height = landing.Z;
                        fallSpeed = 0;
                        return Vector2.Distance(oldPos, flat);
                    }
                    nav.Floor(landing, out polygon, out _, across: 0.5f, below: 1f, above: 1f);
                    floor = landing.Z;
                }
                else if (applyVelocityProjection && dt > 1e-5f)
                {
                    velocity = (flat - oldPos) / dt;
                }
            }
        }
        position = flat;
        if (floor < height - Config.StepTolerance || fallSpeed < 0)
        {
            fallSpeed += Config.Gravity * dt;
            float nextHeight = height - fallSpeed * dt;
            if (fallSpeed > 0 && nextHeight <= floor)
            {
                height = floor;
                fallSpeed = 0;
            }
            else
            {
                height = nextHeight;
            }
        }
        else
        {
            height = floor;
            fallSpeed = 0;
        }
        return Vector2.Distance(oldPos, flat);
    }

    public float WalkOnGrid(GridMap map, ref Vector2 position, ref Vector2 velocity, ref float height,
        ref float fallSpeed, Vector2 target, float dt, float dropTolerance = 0.15f)
    {
        Vector2 oldPos = position;
        Vector2 next = map.Move(position, target);
        if (Vector2.DistanceSquared(next, target) > 1e-4f && dt > 1e-5f)
            velocity = (next - oldPos) / dt;
        position = next;
        float ground = map.GroundAt(next);
        if (height > ground + dropTolerance || fallSpeed < 0)
        {
            fallSpeed += Config.Gravity * dt;
            float nextHeight = height - fallSpeed * dt;
            if (fallSpeed > 0 && nextHeight <= ground)
            {
                height = ground;
                fallSpeed = 0;
            }
            else
            {
                height = nextHeight;
            }
        }
        else
        {
            height = ground;
            fallSpeed = 0;
        }
        return Vector2.Distance(oldPos, next);
    }

    public float Step(GridMap map, ref FootBodyState state, float moveX, float moveY, float lookX, float lookY,
        bool sprintHeld, bool crouched, bool prone, bool aiming, float dt, float stickLimit = 1f)
    {
        StepLook(ref state.Yaw, ref state.Pitch, lookX, lookY, dt, aiming);
        Vector2 wanted = ComputeWantedVelocity(moveX, moveY, state.Yaw, sprintHeld, crouched, prone, aiming,
            out bool sprinting, stickLimit);
        state.Sprinting = sprinting;
        state.Velocity = StepVelocity(state.Velocity, wanted, dt, state.Grounded);
        if (state.Velocity.LengthSquared() < 1e-5f && state.Grounded && state.FallSpeed == 0)
            return 0;

        Vector2 target = state.Position + state.Velocity * dt;
        float dist = map.Nav is { } nav && state.Polygon != 0
            ? WalkOnMesh(nav, ref state.Position, ref state.Velocity, ref state.Height, ref state.FallSpeed, ref state.Polygon, target, dt)
            : WalkOnGrid(map, ref state.Position, ref state.Velocity, ref state.Height, ref state.FallSpeed, target, dt);
        state.Grounded = state.FallSpeed == 0;
        return dist;
    }
}
