using System.Numerics;
using System.Runtime.CompilerServices;

namespace BotBrain.Maps;

/// <summary>
/// A simple kinematic ground vehicle on a level's floor (2026-11-30, V2
/// "simple driving"), for a body that has to move a vehicle itself because
/// no game client drives it: a server-side body, and the sandbox. Pedals and
/// steering in; speed, facing and the floor under it out. No physics: it
/// gathers and sheds speed at set rates, turns on a circle no tighter than
/// its turning radius, follows the floor of the navigation mesh (the mesh is
/// its road), slides along what it meets and loses most of its speed doing
/// so, and stops dead when the front (or the back, reversing) of its hull
/// would go into a wall or another vehicle. Every number is the body's; all
/// positions are the brain's (x, y on the ground, z up).
/// </summary>
public sealed class GroundVehicle
{
    /// <summary>How it handles: speeds m/s, rates m/s², turning radius m, top yaw rate rad/s, hull half length and width m.</summary>
    public sealed record Handling(float TopSpeed, float ReverseSpeed, float Accel, float Brake, float TurnRadius, float MaxYawRate, float HalfLength, float HalfWidth)
    {
        /// <summary>Slowing with no pedal held, m/s² [guess].</summary>
        public float Coast { get; init; } = 1.5f;
        /// <summary>The side pull it holds in a bend, m/s²; past it the nose pushes wide. 0: it holds any.</summary>
        public float Grip { get; init; }
        /// <summary>How long its way takes to follow its nose, s (a boat slides on). 0: it goes where it points.</summary>
        public float Drift { get; init; }
        /// <summary>It floats: its road is the water and the shore stops it.</summary>
        public bool Water { get; init; }

        /// <summary>From what a game says of it (ATTACH-PROTOCOL 6.4): <paramref name="water"/> for a boat.</summary>
        public static Handling Of(float topSpeed, float reverse, float accel, float brake, float turnRadius, float maxYawDegS, float length, float width, float grip, float drift, bool water) =>
            new(topSpeed, reverse, accel, brake, turnRadius, maxYawDegS * MathF.PI / 180f, length / 2, width / 2) { Grip = grip, Drift = drift, Water = water };
    }

    /// <summary>May change under way: a boost, a handbrake.</summary>
    public Handling Spec { get; set; }
    /// <summary>The floor under its middle.</summary>
    public Vector3 Position;
    /// <summary>Facing (radians, 0 along +x, counter-clockwise), signed speed along it, and the hull's pitch (nose up positive) and roll (right side down positive).</summary>
    public float Yaw, Speed, Pitch, Roll;
    /// <summary>How far its way lies off its nose, radians (<see cref="Handling.Drift"/>).</summary>
    public float Slip;
    /// <summary>The mesh polygon under it (0: look it up).</summary>
    public long Polygon;
    /// <summary>
    /// The level's own ground under its middle (the collision triangles), what
    /// the hull rests on. <see cref="Position"/> is on the navigation mesh's
    /// floor, which lies 0.1–0.4 m above the real ground (Recast's detail; measured
    /// 2026-12-01), so a vehicle placed on it floats.
    /// </summary>
    public float GroundZ = float.NaN;
    /// <summary>The pedal as last applied, −1 to 1.</summary>
    public float Pedal;
    /// <summary>It hit something on the last step, and what: "scrape", "hull" or "vehicle" (for logs and tests).</summary>
    public bool Blocked;
    public string? BlockedBy;
    private int _tiltTick;

    public GroundVehicle(Handling spec, Vector3 position, float yaw)
    {
        Spec = spec;
        Position = position;
        Yaw = yaw;
    }

    /// <summary>Forward along its facing.</summary>
    public Vector2 Forward => new(MathF.Cos(Yaw), MathF.Sin(Yaw));

    /// <summary>Its velocity on the ground, m/s.</summary>
    public Vector2 Velocity => (Slip == 0 ? Forward : new Vector2(MathF.Cos(Yaw + Slip), MathF.Sin(Yaw + Slip))) * Speed;

    /// <summary>
    /// One step: <paramref name="steer"/> −1 (left) to 1 (right) as a stick's
    /// x; <paramref name="pedal"/> 1 full throttle to −1 full brake, which
    /// reverses once it has stopped. <paramref name="others"/> are the other
    /// vehicles' hulls to keep out of.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Step(GridMap map, float steer, float pedal, float dt, ReadOnlySpan<Hull> others = default, NavOverlaySnapshot? overlay = null)
    {
        steer = Math.Clamp(steer, -1f, 1f);
        pedal = Math.Clamp(pedal, -1f, 1f);
        Pedal = pedal;
        Blocked = false;
        BlockedBy = null;
        Handling h = Spec;
        float v = Speed;
        if (pedal > 0.05f)
        {
            if (v < -0.2f)
                v = MathF.Min(0, v + h.Brake * pedal * dt);
            else
            {
                float target = pedal * h.TopSpeed;
                v = v < target ? MathF.Min(target, v + h.Accel * (0.4f + 0.6f * pedal) * dt) : MathF.Max(target, v - h.Coast * dt);
            }
        }
        else if (pedal < -0.05f)
        {
            if (v > 0.2f)
                v = MathF.Max(0, v + h.Brake * pedal * dt);
            else
            {
                float target = pedal * h.ReverseSpeed;
                v = v > target ? MathF.Max(target, v - h.Accel * 0.6f * dt) : MathF.Min(target, v + h.Coast * dt);
            }
        }
        else
            v = v > 0 ? MathF.Max(0, v - h.Coast * dt) : MathF.Min(0, v + h.Coast * dt);

        // Stick right turns right, which is yaw falling; backing up turns the other way, as a car does.
        float yawRate = Math.Clamp(-steer * v / MathF.Max(0.5f, h.TurnRadius), -h.MaxYawRate, h.MaxYawRate);
        if (h.Grip > 0 && MathF.Abs(yawRate * v) > h.Grip)
        {
            // More than the tyres hold: it turns as far as they do, and scrubs speed off doing it [guess: half the overload].
            float over = MathF.Abs(yawRate * v) - h.Grip;
            yawRate = MathF.Sign(yawRate) * h.Grip / MathF.Abs(v);
            v -= MathF.Sign(v) * MathF.Min(MathF.Abs(v), 0.5f * MathF.Min(over, h.Brake) * dt);
        }
        float yaw = Wrap(Yaw + yawRate * dt);
        if (h.Drift > 0)
            Slip = Math.Clamp((Slip - yawRate * dt) * MathF.Exp(-dt / h.Drift), -1f, 1f);
        Vector2 forward = new(MathF.Cos(yaw + Slip), MathF.Sin(yaw + Slip));
        Vector2 from = new(Position.X, Position.Y);
        Vector2 want = from + forward * v * dt;
        Vector3 moved;
        long polygonBefore = Polygon;
        if (map.Nav is { } nav)
            moved = nav.Move(Position, new Vector3(want, Position.Z), ref Polygon, overlay);
        else
        {
            Vector2 flat = map.Move(from, want);
            moved = new Vector3(flat, map.GroundAt(flat));
        }
        Vector2 got = new(moved.X, moved.Y);
        float intended = MathF.Abs(v) * dt;
        if (intended > 1e-4f && Vector2.Distance(got, want) > 0.3f * intended + 0.01f)
        {
            // Scraped along something: it loses most of its way [guess].
            Blocked = true;
            BlockedBy = "scrape";
            v *= 0.5f;
        }
        if (h.Water && map.Nav is { } sea && sea.AreaOf(Polygon) != NavMap.SwimArea)
        {
            // Onto the shore: aground until it backs off.
            (Blocked, BlockedBy, Speed, Yaw, Polygon) = (true, "shore", 0, yaw, polygonBefore);
            return;
        }
        // The hull's leading corners into a wall, or into another vehicle: stopped dead, unless it was already so.
        bool hull = MathF.Abs(v) > 0.05f && WorseCorners(map, from, Position.Z, Yaw, got, moved.Z, yaw, v > 0, overlay);
        if (hull || (MathF.Abs(v) > 0.05f && IntoOther(from, Yaw, got, yaw, others)))
        {
            Blocked = true;
            BlockedBy = hull ? "hull" : "vehicle";
            Speed = 0;
            Yaw = yaw;
            // It did not move, so it is still on the floor it was on. Left on the piece ahead (until 2026-12-21),
            // every later move started from the wrong one and the vehicle stood frozen against nothing.
            Polygon = polygonBefore;
            return;
        }
        Position = moved;
        Yaw = yaw;
        Speed = v;
        GroundZ = Under(map, new Vector2(Position.X, Position.Y), Position.Z);
        // The hull leans with the ground under its ends and sides, a few times a second.
        if (++_tiltTick % 3 == 0)
            Tilt(map, dt * 3);
    }

    /// <summary>Whether the move puts more of the hull's leading end into something than before.</summary>
    private bool WorseCorners(GridMap map, Vector2 from, float fromZ, float fromYaw, Vector2 to, float toZ, float toYaw, bool ahead, NavOverlaySnapshot? overlay)
    {
        if (map.Nav is not { } nav)
            return false;
        return Off(map, nav, from, fromZ, fromYaw, ahead, overlay) < Off(map, nav, to, toZ, toYaw, ahead, overlay);
    }

    /// <summary>The height above the ground at which the hull meets things: above kerbs and low rubble, below a wall's top [guess].</summary>
    public const float BumperHeight = 0.7f;

    /// <summary>
    /// How many of the leading end's test points are blocked. The nose's
    /// middle must stay on the floor of the mesh; and the leading corners and
    /// nose, at bumper height over the ground under each, must not be behind
    /// the level's own geometry (a rock, a tree, a wall, a fence the walkers'
    /// mesh only goes round), seen from the hull's middle. Before 2026-12-01
    /// only the mesh was asked, with the corners let off, so hulls clipped
    /// through objects (seen in a live match).
    /// </summary>
    private int Off(GridMap map, NavMap nav, Vector2 at, float z, float yaw, bool ahead, NavOverlaySnapshot? overlay)
    {
        Vector2 f = new(MathF.Cos(yaw), MathF.Sin(yaw)), r = new(f.Y, -f.X);
        float sign = ahead ? 1 : -1;
        Vector3 floor = new(at, z);
        int off = 0;
        if (!nav.StraightWalk(floor, new Vector3(at + f * sign * 0.9f * Spec.HalfLength, z), overlay))
            off++;
        if (map.Mesh is null && overlay is not { ActiveVolumes.Count: > 0 })
            return off;
        float middleGround = Under(map, at, z);
        Vector3 middle = new(at, (middleGround < z - 0.5f ? z : middleGround) + BumperHeight);
        Span<Vector2> points = [at + f * sign * 0.95f * Spec.HalfLength + r * 0.9f * Spec.HalfWidth,
                                at + f * sign * 0.95f * Spec.HalfLength - r * 0.9f * Spec.HalfWidth,
                                at + f * sign * (Spec.HalfLength + 0.3f),
                                at + f * sign * 0.4f * Spec.HalfLength + r * 0.95f * Spec.HalfWidth, // the sides, toward the leading end:
                                at + f * sign * 0.4f * Spec.HalfLength - r * 0.95f * Spec.HalfWidth]; // a turn swings them into things
        foreach (Vector2 p in points)
        {
            // The ground under each test point from its own floor's height (2026-12-21): from the middle's, a bank
            // rising more than about 1.2 m over half the hull (21° on a 6 m APC) put the probe's start inside the
            // bank, it found the ground under that, and the ray to the nose ran into the bank: on a hilly level drivers
            // wedged at the foot of a 24° bank again and again, the route going straight up it.
            bool onFloor = nav.Floor(new Vector3(p, z), out _, out Vector3 pointFloor, across: 0.8f, below: 2.5f, above: 2.5f);
            float near = onFloor ? pointFloor.Z : z;
            float ground = Under(map, p, near);
            // A seam in the level's collision (two pieces that do not meet, as at the end of a bridge): the probe falls
            // through to whatever is below, and the ray to it runs into the floor. The walkers' floor is there.
            if (onFloor && ground < near - 0.5f)
                ground = near;
            Vector3 target = new(p, ground + BumperHeight);
            Vector3 d = target - middle;
            float length = d.Length();
            if (length > 1e-3f && map.Raycast(middle, d / length, length, overlay) < length - 0.05f)
                off++;
        }
        return off;
    }

    /// <summary>What it rests on at a point: the ground, or the water's surface.</summary>
    private float Under(GridMap map, Vector2 at, float near) => Spec.Water ? near : GroundUnder(map, at, near);

    /// <summary>The level's ground under a point near a floor height: the collision triangles straight down from a little above, else the floor itself.</summary>
    public static float GroundUnder(GridMap map, Vector2 at, float near)
    {
        if (map.Mesh is not { } mesh)
            return near;
        const float above = 1.2f, reach = 3f;
        float d = mesh.Raycast(new Vector3(at, near + above), -Vector3.UnitZ, reach);
        return d < reach ? near + above - d : near;
    }

    /// <summary>A vehicle's footprint: its middle, facing and half length and width.</summary>
    public readonly record struct Hull(Vector2 At, float Yaw, float HalfLength, float HalfWidth);

    /// <summary>This vehicle's footprint now.</summary>
    public Hull Footprint => new(new Vector2(Position.X, Position.Y), Yaw, Spec.HalfLength, Spec.HalfWidth);

    /// <summary>Whether the move takes the hull into another's (rectangles overlapping) and nearer to it than it was.</summary>
    private bool IntoOther(Vector2 from, float fromYaw, Vector2 to, float toYaw, ReadOnlySpan<Hull> others)
    {
        Hull mine = new(to, toYaw, Spec.HalfLength, Spec.HalfWidth);
        foreach (Hull other in others)
            if (Overlap(mine, other) && Vector2.DistanceSquared(to, other.At) < Vector2.DistanceSquared(from, other.At))
                return true;
        return false;
    }

    /// <summary>Two footprints overlap (separating axes of two rectangles).</summary>
    public static bool Overlap(Hull a, Hull b)
    {
        Span<Vector2> axes = [new(MathF.Cos(a.Yaw), MathF.Sin(a.Yaw)), new(-MathF.Sin(a.Yaw), MathF.Cos(a.Yaw)), new(MathF.Cos(b.Yaw), MathF.Sin(b.Yaw)), new(-MathF.Sin(b.Yaw), MathF.Cos(b.Yaw))];
        Vector2 d = b.At - a.At;
        foreach (Vector2 axis in axes)
        {
            float ra = Reach(a, axis), rb = Reach(b, axis);
            if (MathF.Abs(Vector2.Dot(d, axis)) > ra + rb)
                return false;
        }
        return true;
    }

    private static float Reach(Hull h, Vector2 axis)
    {
        Vector2 f = new(MathF.Cos(h.Yaw), MathF.Sin(h.Yaw)), r = new(f.Y, -f.X);
        return h.HalfLength * MathF.Abs(Vector2.Dot(f, axis)) + h.HalfWidth * MathF.Abs(Vector2.Dot(r, axis));
    }

    private void Tilt(GridMap map, float dt)
    {
        Vector2 at = new(Position.X, Position.Y), f = Forward, r = new(f.Y, -f.X);
        float l = 0.8f * Spec.HalfLength, w = 0.8f * Spec.HalfWidth;
        float Height(Vector2 p) => Under(map, p, Position.Z);
        float pitch = MathF.Atan2(Height(at + f * l) - Height(at - f * l), 2 * l);
        // Right side down is positive: the right higher than the left is a negative roll.
        float roll = -MathF.Atan2(Height(at + r * w) - Height(at - r * w), 2 * w);
        float k = 1 - MathF.Exp(-dt / 0.25f);
        Pitch += (Math.Clamp(pitch, -0.6f, 0.6f) - Pitch) * k;
        Roll += (Math.Clamp(roll, -0.5f, 0.5f) - Roll) * k;
    }

    private static float Wrap(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }
}
