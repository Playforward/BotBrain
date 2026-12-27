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
    // Traversal. A game's own numbers come through its MoveSpec; these defaults are [guess].
    /// <summary>Up or down a ladder, m/s [guess 2.2].</summary>
    public float ClimbSpeed { get; init; } = 2.2f;
    /// <summary>Swimming at the surface, m/s [guess 2.4].</summary>
    public float SwimSpeed { get; init; } = 2.4f;
    /// <summary>Across and down under a canopy, m/s [guess 6 and 5.5].</summary>
    public float ParachuteGlide { get; init; } = 6f;
    public float ParachuteDescent { get; init; } = 5.5f;
    /// <summary>How long a vault over low cover takes, s, and how high over its ends the arc rises, m [guess 0.7, 0.9].</summary>
    public float VaultTime { get; init; } = 0.7f;
    public float VaultRise { get; init; } = 0.9f;
    /// <summary>How near a ladder's or vault's start (sideways) a body must be to take it, m [guess 0.8, 1.3].</summary>
    public float LadderReach { get; init; } = 0.8f;
    public float VaultReach { get; init; } = 1.3f;

    public static FootMotorConfig FromSpecs(MoveSpec move, LookSpec look) => new()
    {
        WalkSpeed = move.WalkMS,
        SprintSpeed = move.SprintMS,
        CrouchSpeed = move.CrouchMS,
        Look = look,
        ClimbSpeed = move.ClimbMS > 0 ? move.ClimbMS : 2.2f,
        SwimSpeed = move.SwimMS > 0 ? move.SwimMS : 2.4f,
        ParachuteGlide = move.ParachuteGlideMS > 0 ? move.ParachuteGlideMS : 6f,
        ParachuteDescent = move.ParachuteDescentMS > 0 ? move.ParachuteDescentMS : 5.5f,
    };
}

/// <summary>
/// A body part-way through a ladder or a vault, for <see cref="FootBodyMotor.StepLadder"/>
/// and <see cref="FootBodyMotor.StepVault"/>: which link, and how far along (a ladder's from its
/// low end up, 0..1; a vault's in time, 0..1).
/// </summary>
public struct TraversalStep
{
    public TraversalLink Link;
    public bool Active;
    public float Progress;

    public readonly bool OnLadder => Active && Link.IsLadder;
    public readonly bool Vaulting => Active && Link.IsVault;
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
        ref float fallSpeed, ref long polygon, Vector2 target, float dt, bool applyVelocityProjection = true, bool immediateDrop = false, NavOverlaySnapshot? overlay = null)
    {
        Vector2 oldPos = position;
        float floor;
        Vector2 flat;
        if (!immediateDrop && (fallSpeed > 0 || height > FloorUnder(nav, position, height, polygon) + Config.StepTolerance))
        {
            float currentFloor = FloorUnder(nav, position, height, polygon);
            if (height > currentFloor + Config.StepUpHeight)
            {
                flat = position;
                floor = currentFloor;
                velocity = Vector2.Zero;
            }
            else
            {
                Vector3 across = nav.Move(new Vector3(position, height), new Vector3(target, height), ref polygon, overlay);
                flat = new Vector2(across.X, across.Y);
                floor = across.Z;
            }
        }
        else
        {
            Vector3 moved = nav.Move(new Vector3(position, height), new Vector3(target, height), ref polygon, overlay);
            flat = new Vector2(moved.X, moved.Y);
            floor = moved.Z;
            if (Vector2.DistanceSquared(flat, target) > 1e-4f)
            {
                bool stopped = Vector2.Distance(flat, oldPos) < 0.5f * Vector2.Distance(target, oldPos);
                if (stopped && velocity.LengthSquared() > Config.DropMinSpeedSq
                    && nav.LinkAt(moved, velocity, out _, out Vector3 landing, out byte linkArea)
                    && NavMap.IsWalkOffLink(linkArea) && linkArea != NavMap.JumpArea
                    && landing.Z < height - Config.StepTolerance)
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

    /// <summary>
    /// Whether a body stands where the navigation mesh cannot take it on: no floor of it under the feet, or a scrap of floor
    /// with no way to the main ground (<see cref="NavMap.LeadsToMainGround"/>), such as a roof. There
    /// <see cref="WalkOffMesh"/> moves it, as <see cref="WalkOnMesh"/> would hold it on the spot for good.
    /// </summary>
    public static bool OffTheMesh(GridMap map, Vector2 position, float height, long polygon) =>
        map is { Nav: { } nav, Mesh: not null }
        && !((polygon != 0 || nav.PolygonAt(new Vector3(position, height), out polygon, out _)) && nav.LeadsToMainGround(polygon));

    /// <summary>
    /// One tick of walking on the level's own collision, for a body the mesh has no way for (<see cref="OffTheMesh"/>): along
    /// the wall it meets, up what it can step on, and over an edge, falling to what is below, as a person walks off a roof.
    /// </summary>
    public float WalkOffMesh(GridMap map, ref Vector2 position, ref Vector2 velocity, ref float height,
        ref float fallSpeed, ref long polygon, Vector2 target, float dt)
    {
        if (map.Mesh is not { } mesh || map.Nav is not { } nav)
            return 0;
        Vector2 from = position;
        float z = height;
        bool Open(Vector2 to)
        {
            Vector2 way = to - from;
            float length = way.Length();
            if (length < 1e-5f)
                return true;
            Vector3 reach = new(way / length * (length + map.BodyRadius), 0);
            foreach (float up in (ReadOnlySpan<float>)[Config.StepUpHeight + 0.05f, 1.4f])
                if (!mesh.LineOfSight(new Vector3(from, z + up), new Vector3(from, z + up) + reach))
                    return false;
            return mesh.Raycast(new Vector3(to, z + Config.StepUpHeight), -Vector3.UnitZ, 400f) < 400f; // never out over nothing
        }
        Vector2 alongX = new(target.X, from.Y), alongY = new(from.X, target.Y);
        position = Open(target) ? target : Open(alongX) ? alongX : Open(alongY) ? alongY : from;
        if (dt > 1e-5f && position != target)
            velocity = (position - from) / dt;
        float down = mesh.Raycast(new Vector3(position, height + Config.StepUpHeight), -Vector3.UnitZ, 400f);
        float ground = down < 400f ? height + Config.StepUpHeight - down : height;
        if (height > ground + Config.StepTolerance || fallSpeed < 0)
        {
            fallSpeed += Config.Gravity * dt;
            height -= fallSpeed * dt;
            if (fallSpeed > 0 && height <= ground)
                (height, fallSpeed) = (ground, 0);
        }
        else
            (height, fallSpeed) = (ground, 0);
        polygon = nav.Floor(new Vector3(position, height), out long under, out _, across: 0.3f, below: 0.4f, above: 0.4f) ? under : 0;
        return Vector2.Distance(from, position);
    }

    public float WalkOnGrid(GridMap map, ref Vector2 position, ref Vector2 velocity, ref float height,
        ref float fallSpeed, Vector2 target, float dt, float dropTolerance = 0.15f, NavOverlaySnapshot? overlay = null)
    {
        Vector2 oldPos = position;
        Vector2 next = map.Move(position, target);
        if (overlay is { ActiveVolumes.Count: > 0 } && !overlay.PointBlocked(new Vector3(position, height), map.BodyRadius)
            && (overlay.PointBlocked(new Vector3(next, height), map.BodyRadius) || overlay.SegmentIntersectsBlocked(new Vector3(position, height), new Vector3(next, height), map.BodyRadius)))
        {
            Vector2 tryX = map.Move(position, new Vector2(target.X, position.Y));
            Vector2 tryY = map.Move(position, new Vector2(position.X, target.Y));
            next = !overlay.PointBlocked(new Vector3(tryX, height), map.BodyRadius) && !overlay.SegmentIntersectsBlocked(new Vector3(position, height), new Vector3(tryX, height), map.BodyRadius) ? tryX
                : !overlay.PointBlocked(new Vector3(tryY, height), map.BodyRadius) && !overlay.SegmentIntersectsBlocked(new Vector3(position, height), new Vector3(tryY, height), map.BodyRadius) ? tryY
                : position;
        }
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

    // ---- Non-walk traversal: shared by every body that has them. ----

    /// <summary>
    /// One tick under a canopy: down at <see cref="FootMotorConfig.ParachuteDescent"/> and across at
    /// <see cref="FootMotorConfig.ParachuteGlide"/> the way the stick says (camera-relative), or, with
    /// it centred, on the way the body faces when <paramref name="glideByDefault"/> (nobody hangs still
    /// under a chute) or straight down when not. With a map, no glide into a wall, a hillside or what
    /// <paramref name="blocked"/> refuses (out of bounds, a vehicle): straight down from there; the
    /// landing follows the floor under wherever the body is. On a map with a navigation mesh it does
    /// not come down on a roof or a ledge with no way off (<see cref="GridMap.OpenLanding"/>): in time
    /// it turns to the nearest place it can land, and slides off what it touches first. Returns true on
    /// the tick it lands (its velocity then capped to a run).
    /// </summary>
    public bool StepParachute(GridMap? map, ref Vector2 position, ref Vector2 velocity, ref float height,
        ref float landHeight, ref long landPolygon, float moveX, float moveY, float yaw, float dt,
        Func<Vector2, bool>? blocked = null, bool glideByDefault = true, NavOverlaySnapshot? overlay = null)
    {
        Vector2 forward = new(MathF.Cos(yaw), MathF.Sin(yaw));
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 stick = new(moveX, moveY);
        float magnitude = MathF.Min(1f, stick.Length());
        Vector2 wanted = magnitude >= Config.MoveDeadzone
            ? (right * stick.X + forward * stick.Y) / stick.Length() * magnitude * Config.ParachuteGlide
            : glideByDefault ? forward * Config.ParachuteGlide : Vector2.Zero;
        // Over a roof or a ledge with no way off: the stick has its way while there is height enough to be off it before the
        // canopy is down, and then the body makes for the nearest place it can land.
        bool steps = map is { Nav: not null, Mesh: not null }, makesFor = false;
        if (steps && !map!.OpenLanding(new Vector3(position, height), out _, out _, out float surface))
        {
            float left = height - (float.IsNaN(surface) ? landHeight : surface);
            if (left < CanopyWatchM && map.NearestOpenLanding(new Vector3(position, height), CanopyReachM, velocity / MathF.Max(1f, Config.ParachuteGlide),
                blocked, out Vector3 place, out _))
            {
                Vector2 way = new(place.X - position.X, place.Y - position.Y);
                if (left / Config.ParachuteDescent < way.Length() / Config.ParachuteGlide + CanopySpareS)
                {
                    wanted = way / MathF.Max(0.01f, way.Length()) * Config.ParachuteGlide;
                    makesFor = true;
                }
            }
        }
        velocity = StepVelocity(velocity, wanted, dt);
        Vector2 next = position + velocity * dt;
        if (map is not null && velocity.LengthSquared() > 1e-4f)
        {
            Vector3 from = new(position, height), to = new(next, height);
            // Sliding along the roof to its edge, it goes over what stands on it: the start looks down from above that.
            Vector3 over = makesFor ? to + new Vector3(0, 0, CanopyStepM) : to;
            bool known = map.LandingUnder(over, out float land, out long polygon);
            // Low, it no longer flies out over what it could not land on: thin things would take it back as it slides off them.
            bool shut = steps && !makesFor && !map.OpenLanding(to, out _, out _, out float top) && !(height - top > Config.ParachuteDescent * CanopySpareS);
            if (!known || shut || !makesFor && (blocked?.Invoke(next) == true || land > height - 0.5f || (map.Mesh is not null && !map.LineOfSight(from, to, overlay))))
            {
                velocity = default;
                next = position;
            }
            else
            {
                landHeight = land;
                landPolygon = polygon;
            }
        }
        position = next;
        height -= Config.ParachuteDescent * dt;
        bool open = true;
        if (steps && height <= landHeight + 1f)
        {
            open = map!.OpenLanding(new Vector3(position, MathF.Max(height, landHeight)), out Vector3 floor, out long under);
            if (open)
                (landHeight, landPolygon) = (floor.Z, under);
        }
        if (height > landHeight)
            return false;
        height = landHeight;
        if (makesFor && !open)
            return false; // on its feet on a roof, and on its way off it
        if (velocity.Length() > Config.WalkSpeed)
            velocity = Vector2.Normalize(velocity) * Config.WalkSpeed;
        return true;
    }

    /// <summary>Under a canopy over ground with no way off: from this high above it a place to land is looked for, metres [guess].</summary>
    private const float CanopyWatchM = 30f;
    /// <summary>How far off such a place may be, metres [guess].</summary>
    private const float CanopyReachM = 60f;
    /// <summary>The height kept in hand to get there, in seconds of falling [guess].</summary>
    private const float CanopySpareS = 1f;
    /// <summary>What the body goes over as it slides off a roof, metres [guess].</summary>
    private const float CanopyStepM = 3f;

    /// <summary>
    /// A ladder at the feet the body may get on: one starting within
    /// <see cref="FootMotorConfig.LadderReach"/> whose way across lies within 60° of
    /// <paramref name="heading"/> (a straight-up ladder takes any). A game that needs a
    /// press (<paramref name="needsPress"/>, manifest action "climb") mounts only with
    /// <paramref name="pressed"/>; others on contact while the body pushes into it.
    /// </summary>
    public bool TryMountLadder(NavMap nav, Vector3 feet, Vector2 heading, bool needsPress, bool pressed, out TraversalStep step)
    {
        step = default;
        if ((needsPress && !pressed) || (!needsPress && heading.LengthSquared() < 0.04f))
            return false;
        if (!nav.TraversalLinkAt(feet, Config.LadderReach, out TraversalLink link, a => a == NavMap.LadderArea, heading, minDot: 0.5f, heightTolerance: 0.8f))
            return false;
        step = new TraversalStep { Link = link, Active = true, Progress = link.Up ? 0f : 1f };
        return true;
    }

    /// <summary>
    /// One tick on a ladder: up with the stick forward, down with it back, at
    /// <see cref="FootMotorConfig.ClimbSpeed"/>, held to the line between its ends (no drift
    /// sideways). Off at the top or the foot onto that end's floor. Returns true on the tick it
    /// gets off. A body that lets go (<see cref="LetGoOfLadder"/>) is off at once instead.
    /// </summary>
    public bool StepLadder(NavMap nav, ref TraversalStep step, ref Vector2 position, ref Vector2 velocity, ref float height,
        ref float fallSpeed, ref long polygon, float moveY, float dt)
    {
        TraversalLink link = step.Link;
        Vector3 low = link.Up ? link.Start : link.End, high = link.Up ? link.End : link.Start;
        float rise = MathF.Max(0.5f, high.Z - low.Z);
        float push = MathF.Abs(moveY) < Config.MoveDeadzone ? 0 : moveY;
        step.Progress = Math.Clamp(step.Progress + push * Config.ClimbSpeed * dt / rise, 0f, 1f);
        Vector3 at = Vector3.Lerp(low, high, step.Progress);
        // The rungs are at the foot's side: the body stays over the foot until the last half metre of the climb.
        float over = MathF.Max(0f, (step.Progress * rise - (rise - 0.5f)) / 0.5f);
        Vector2 flat = Vector2.Lerp(new Vector2(low.X, low.Y), new Vector2(high.X, high.Y), over);
        velocity = dt > 1e-5f ? (flat - position) / dt : default;
        position = flat;
        height = at.Z;
        fallSpeed = 0;
        bool off = (push > 0 && step.Progress >= 1f) || (push < 0 && step.Progress <= 0f);
        if (!off)
            return false;
        Vector3 end = step.Progress >= 1f ? high : low;
        position = new Vector2(end.X, end.Y);
        height = end.Z;
        velocity = default;
        nav.Floor(end, out polygon, out _, across: 0.5f, below: 1f, above: 1f);
        step = default;
        return true;
    }

    /// <summary>Lets go of a ladder (a jump while on it, or being shot off): half a metre back from the rungs, falling from there.</summary>
    public static void LetGoOfLadder(ref TraversalStep step, ref Vector2 position, ref Vector2 velocity, ref float fallSpeed, ref long polygon)
    {
        Vector2 across = step.Link.Across;
        Vector2 back = across.LengthSquared() > 1e-4f ? -Vector2.Normalize(across) * (step.Link.Up ? 1f : -1f) : Vector2.Zero;
        position += back * 0.5f;
        velocity = back;
        fallSpeed = 0.01f;
        polygon = 0;
        step = default;
    }

    /// <summary>
    /// A vault the body may start: the vault action pressed (<paramref name="pressed"/>)
    /// with a vault link starting within <see cref="FootMotorConfig.VaultReach"/> going within 35° of
    /// <paramref name="heading"/>.
    /// </summary>
    public bool TryStartVault(NavMap nav, Vector3 feet, Vector2 heading, bool pressed, out TraversalStep step)
    {
        step = default;
        if (!pressed || heading.LengthSquared() < 1e-4f)
            return false;
        if (!nav.TraversalLinkAt(feet, Config.VaultReach, out TraversalLink link, a => a == NavMap.VaultArea, heading, minDot: 0.82f, heightTolerance: 0.6f))
            return false;
        step = new TraversalStep { Link = link, Active = true, Progress = 0f };
        return true;
    }

    /// <summary>
    /// One tick of a vault: across the obstacle in <see cref="FootMotorConfig.VaultTime"/> on a low
    /// arc (<see cref="FootMotorConfig.VaultRise"/> over its ends), out the far side carrying on at a
    /// walk. Returns true on the tick it lands.
    /// </summary>
    public bool StepVault(NavMap nav, ref TraversalStep step, ref Vector2 position, ref Vector2 velocity, ref float height,
        ref float fallSpeed, ref long polygon, float dt)
    {
        TraversalLink link = step.Link;
        step.Progress = MathF.Min(1f, step.Progress + dt / MathF.Max(0.1f, Config.VaultTime));
        Vector3 at = Vector3.Lerp(link.Start, link.End, step.Progress);
        Vector2 flat = new(at.X, at.Y);
        velocity = dt > 1e-5f ? (flat - position) / dt : default;
        position = flat;
        height = at.Z + MathF.Sin(MathF.PI * step.Progress) * Config.VaultRise;
        fallSpeed = 0;
        if (step.Progress < 1f)
            return false;
        height = link.End.Z;
        Vector2 across = link.Across;
        velocity = across.LengthSquared() > 1e-4f ? Vector2.Normalize(across) * Config.WalkSpeed : default;
        nav.Floor(link.End, out polygon, out _, across: 0.5f, below: 1f, above: 1f);
        step = default;
        return true;
    }

    /// <summary>Whether the floor polygon a body stands on is swimmable water.</summary>
    public static bool InWater(NavMap nav, long polygon) => polygon != 0 && nav.AreaOf(polygon) == NavMap.SwimArea;

    /// <summary>
    /// The velocity a swimming body wants: the stick's, at most
    /// <see cref="FootMotorConfig.SwimSpeed"/>, never a sprint, crouch or prone. Walking it out
    /// onto the bank is <see cref="WalkOnMesh"/>'s, as on any floor.
    /// </summary>
    public Vector2 SwimVelocity(float moveX, float moveY, float yaw, float stickLimit = 1f)
    {
        Vector2 wanted = ComputeWantedVelocity(moveX, moveY, yaw, false, false, false, false, out _, stickLimit);
        float speed = wanted.Length();
        return speed > Config.SwimSpeed ? wanted * (Config.SwimSpeed / speed) : wanted;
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
