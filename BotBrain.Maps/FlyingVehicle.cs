using System.Numerics;

namespace BotBrain.Maps;

/// <summary>
/// A simple aircraft for a body that has to move one itself (2026-12-23): the sandbox, or a server with no game behind it.
/// It flies by wire, as the <c>fly</c> control mode asks (ATTACH-PROTOCOL 6.1): turn, throttle, slide and climb in; place,
/// nose and speed out. No aerodynamics: one that hovers goes where the stick says with its nose dipped as far as it is
/// pushed, a wing keeps its speed up and rolls along the ground until it has enough. The level's own triangles stop it, and
/// meeting them faster than <see cref="Handling.TouchMs"/> breaks it.
/// </summary>
public sealed class FlyingVehicle(FlyingVehicle.Handling spec, Vector3 position, float yaw)
{
    /// <summary>How it handles: metres, seconds, radians. <c>MinSpeed</c> 0 for one that hovers.</summary>
    public sealed record Handling(bool Hover, float TopSpeed, float MinSpeed, float SideSpeed, float Climb, float Accel, float TurnRate, float PitchMost, float CeilingZ, float HalfLength, float Tall)
    {
        /// <summary>The hardest it may touch anything and stay whole, m/s [guess].</summary>
        public float TouchMs { get; init; } = 6f;
        /// <summary>How quickly the nose follows the stick, s [guess].</summary>
        public float NoseS { get; init; } = 0.4f;
        /// <summary>Backwards at most this share of the top speed [guess].</summary>
        public float BackShare { get; init; } = 0.4f;
    }

    public Handling Spec => spec;
    /// <summary>The bottom of its hull, in the middle.</summary>
    public Vector3 Position = position;
    public Vector3 Velocity;
    public float Yaw = yaw, Pitch, Roll;
    public bool OnGround = true;
    /// <summary>It flew into something too fast: the body decides what becomes of it.</summary>
    public bool Crashed;

    public Vector2 Forward => new(MathF.Cos(Yaw), MathF.Sin(Yaw));

    public void Step(GridMap map, float turn, float throttle, float slide, float climb, float dt)
    {
        (turn, throttle, slide, climb) = (Math.Clamp(turn, -1, 1), Math.Clamp(throttle, -1, 1), Math.Clamp(slide, -1, 1), Math.Clamp(climb, -1, 1));
        Vector2 flat = new(Velocity.X, Velocity.Y);
        float along = Vector2.Dot(flat, Forward);
        Vector3 want;
        float nose;
        if (spec.Hover)
        {
            bool sits = OnGround && climb <= 0;
            float turnRate = sits ? 0 : -turn * spec.TurnRate;
            Yaw = Wrap(Yaw + turnRate * dt);
            Vector2 right = new(Forward.Y, -Forward.X);
            Vector2 go = sits ? default : Forward * throttle * spec.TopSpeed * (throttle < 0 ? spec.BackShare : 1) + right * slide * spec.SideSpeed;
            want = new Vector3(go, climb * spec.Climb);
            nose = sits ? 0 : -throttle * spec.PitchMost;
            Roll += ((sits ? 0 : slide * spec.PitchMost) - Roll) * Follow(dt);
        }
        else
        {
            bool rolls = OnGround && along < spec.MinSpeed;
            // On the ground the throttle is the engine and the brake; in the air it chooses between slowest and fastest.
            float speed = OnGround ? MathF.Max(0, throttle) * spec.TopSpeed : spec.MinSpeed + (spec.TopSpeed - spec.MinSpeed) * (throttle + 1) / 2;
            float grip = OnGround ? Math.Clamp(along / MathF.Max(1f, spec.MinSpeed), 0, 1) : 1;
            Yaw = Wrap(Yaw - turn * spec.TurnRate * grip * dt);
            float now = OnGround ? MoveTo(along, speed, spec.Accel * dt) : MathF.Max(spec.MinSpeed, MoveTo(Velocity.Length(), speed, spec.Accel * dt));
            float steepest = MathF.Sin(spec.PitchMost) * now;
            float up = rolls ? 0 : Math.Clamp(climb * spec.Climb, -steepest, steepest);
            // A wing goes where its nose points; only up and down take their time, and what goes up does not go along.
            float rise = OnGround && up <= 0 ? 0 : Math.Clamp(MoveTo(Velocity.Z, up, spec.Accel * dt), -now, now);
            want = Velocity = new Vector3(Forward * MathF.Sqrt(MathF.Max(0, now * now - rise * rise)), rise);
            nose = MathF.Atan2(Velocity.Z, MathF.Max(1f, now));
            Roll += ((OnGround ? 0 : turn * 0.8f) - Roll) * Follow(dt);
        }
        Vector3 change = want - Velocity;
        float most = spec.Accel * dt;
        Velocity += change.Length() <= most ? change : change / change.Length() * most;
        Pitch += (nose - Pitch) * Follow(dt);
        Meet(map, dt);
    }

    private float Follow(float dt) => 1 - MathF.Exp(-dt / spec.NoseS);

    private static float MoveTo(float from, float to, float most) => from + Math.Clamp(to - from, -most, most);

    /// <summary>Moves it, stopped by the level: sideways by its hull's reach, down onto the ground.</summary>
    private void Meet(GridMap map, float dt)
    {
        Vector3 step = Velocity * dt, middle = Position + new Vector3(0, 0, spec.Tall / 2);
        Vector2 flat = new(step.X, step.Y);
        float length = flat.Length();
        if (length > 1e-4f)
        {
            Vector3 dir = new(flat / length, 0);
            float reach = length + spec.HalfLength;
            if (map.Raycast(middle, dir, reach) < reach - 1e-3f)
            {
                Hit(new Vector2(Velocity.X, Velocity.Y).Length());
                Velocity = new Vector3(0, 0, Velocity.Z);
                step = new Vector3(0, 0, step.Z);
            }
        }
        Vector3 to = Position + step;
        float ground = Ground(map, new Vector2(to.X, to.Y), MathF.Max(Position.Z, to.Z) + spec.Tall);
        if (to.Z <= ground)
        {
            if (!OnGround)
                Hit(MathF.Abs(Velocity.Z) + (spec.Hover ? 0.5f * new Vector2(Velocity.X, Velocity.Y).Length() : 0));
            to.Z = ground;
            Velocity.Z = MathF.Max(0, Velocity.Z);
            OnGround = true;
        }
        else
            // A dip in the ground under one that rolls is not flying.
            OnGround = OnGround && Velocity.Z <= 0 && to.Z - ground < 0.5f;
        if (OnGround)
            to.Z = ground;
        if (to.Z > spec.CeilingZ)
        {
            to.Z = spec.CeilingZ;
            Velocity.Z = MathF.Min(0, Velocity.Z);
        }
        Position = to;
    }

    private void Hit(float speed) => Crashed |= speed > spec.TouchMs;

    private static float Ground(GridMap map, Vector2 at, float from)
    {
        if (map.Mesh is not { } mesh)
            return map.GroundAt(at);
        float reach = from - mesh.Min.Z + 1f, d = mesh.Raycast(new Vector3(at, from), -Vector3.UnitZ, reach);
        return d < reach ? from - d : mesh.Min.Z;
    }

    private static float Wrap(float a) => MathF.IEEERemainder(a, MathF.Tau);
}
