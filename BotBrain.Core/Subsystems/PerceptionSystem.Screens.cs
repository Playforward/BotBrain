using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// The ways of seeing that are not through the player's own eyes (V2-H, V2-I, V2-K): a camera behind it, a screen seen from the side, and a
/// radar beside the road ahead. They
/// say who shows, as <see cref="LookThroughOwnEyes"/> does; how long it takes a player to notice is the same for all (<see cref="Perceive"/>).
/// </summary>
internal sealed partial class PerceptionSystem
{
    /// <summary>A camera over the shoulder is about this much above the eyes, m, and shows about this much more to each side than the eyes do. [guess]</summary>
    private const float CameraUpM = 2f, WiderView = 1.6f;
    /// <summary>What is at the edge of a screen is as far from where one looks as this share of the field of view. [guess]</summary>
    private const float ScreenEdge = 0.95f;

    /// <summary>
    /// From behind the shoulder: more to the sides, and what is close behind; walls hide things, but the camera looks over low ones. A game
    /// that says how much its screen shows (<see cref="ControlContract.ViewM"/>) shows all of that, whichever way the player faces. Who a
    /// player's side does not see the game does not send.
    /// </summary>
    private int LookOverTheShoulder(Agent a, ref Sighting[]? into)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 eye = new(me.X, me.Y);
        Vector3 eye3 = new(me.X, me.Y, me.Z + EyeHeight), camera = eye3 with { Z = eye3.Z + CameraUpM };
        Vector2 facing = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        float[]? view = Ctx.Controls.ContractOf(a.ModeId)?.ViewM;
        bool screen = view is { Length: >= 2 };
        float reach = screen ? MathF.Sqrt(view![0] * view[0] + view[1] * view[1]) : _tuning.Perception.ViewRange;
        float wide = MathF.Cos(MathF.Min(MathF.PI, WiderView * a.P.FovHalfAngle));
        int count = Near(a, eye, reach, ref into, out int[] near), found = 0;
        for (int i = 0; i < count; i++)
        {
            ref EntityRecord other = ref _entities[near[i]];
            if (near[i] == a.EntityIndex || !Ctx.Hostile[a.Team * 256 + other.Team])
                continue;
            Vector2 to = new(other.X - eye.X, other.Y - eye.Y);
            float distance = to.Length(), cos = distance > 0.01f ? Vector2.Dot(to, facing) / distance : 1f;
            bool close = distance < 2f * _tuning.Perception.CloseSense, inView;
            if (screen)
            {
                inView = Ctx.OnScreen(a, new Vector3(other.X, other.Y, other.Z), out float share);
                cos = MathF.Cos(MathF.Min(share, 1f) * ScreenEdge * a.P.FovHalfAngle);
            }
            else
            {
                inView = cos >= wide || close;
                if (inView)
                    cos = MathF.Cos(MathF.Acos(Math.Clamp(cos, -1f, 1f)) / WiderView); // it is on the screen: no further off than that
            }
            Vector3 chest = new(other.X, other.Y, other.Z + ChestHeight);
            bool visible = inView && (Nav.MapLineOfSight(eye3, chest) || Nav.MapLineOfSight(camera, chest));
            into![found++] = new Sighting { Index = near[i], Distance = distance, Cos = cos, Concealment = 1f, Close = close, InView = inView, Visible = visible, SolidVisible = visible };
        }
        return found;
    }

    /// <summary>All that is on a screen seen from the side: the depths lie behind one another, and nothing hides anything.</summary>
    private int LookAtTheScreen(Agent a, ref Sighting[]? into)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 eye = new(me.X, me.Y);
        float reach = Ctx.Controls.ContractOf(a.ModeId)?.ViewM is { Length: >= 2 } view ? MathF.Sqrt(view[0] * view[0] + view[1] * view[1]) : _tuning.Perception.ViewRange;
        int count = Near(a, eye, reach, ref into, out int[] near), found = 0;
        for (int i = 0; i < count; i++)
        {
            ref EntityRecord other = ref _entities[near[i]];
            if (near[i] == a.EntityIndex || !Ctx.Hostile[a.Team * 256 + other.Team])
                continue;
            bool shows = Ctx.OnScreen(a, new Vector3(other.X, other.Y, other.Z), out float share);
            into![found++] = new Sighting
            {
                Index = near[i], Distance = Vector2.Distance(eye, new Vector2(other.X, other.Y)), Cos = MathF.Cos(MathF.Min(share, 1f) * ScreenEdge * a.P.FovHalfAngle),
                Concealment = 1f, InView = shows, Visible = shows, SolidVisible = shows,
            };
        }
        return found;
    }

    /// <summary>
    /// The road ahead, mirrors and a radar: who is near along the way, whatever is between. What is ahead is looked at; what comes up behind
    /// is in the mirrors, at the edge of what one looks at; and beside the back wheels there is no mirror either, only the radar. Here a car
    /// is a player too: whoever sits in it is not told of apart.
    /// </summary>
    private int LookAtTheRadar(Agent a, ref Sighting[]? into)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 at = new(me.X, me.Y), facing = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        float reach = Ctx.Controls.ContractOf(a.ModeId)?.ViewM is { Length: >= 1 } view && view[0] > 0 ? view[0] : _tuning.Perception.ViewRange;
        if (into is null || into.Length < Ctx.EntityCount)
            into = new Sighting[Math.Max(Ctx.EntityCount, 16)];
        int found = 0;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord other = ref _entities[i];
            if (i == a.EntityIndex || other.Kind is not (EntityKind.Player or EntityKind.Vehicle) || (other.Flags & EntityFlags.Alive) == 0 || !Ctx.InFrame(i)
                || !Ctx.Hostile[a.Team * 256 + other.Team])
                continue;
            Vector2 to = new(other.X - at.X, other.Y - at.Y);
            float distance = to.Length(), ahead = Vector2.Dot(to, facing), beside = MathF.Abs(to.X * facing.Y - to.Y * facing.X);
            if (distance > reach || distance < 0.3f) // that near it is what this player sits in
                continue;
            float cos = distance > 0.01f ? ahead / distance : 1f;
            bool blind = ahead < 0 && beside > -ahead;
            // On the glass, in the mirrors, or only on the radar: each further from where one looks. [guess at the shares]
            float share = ahead >= 0 ? MathF.Min(0.8f, MathF.Acos(Math.Clamp(cos, -1f, 1f)) / MathF.PI * 2) : blind ? ScreenEdge : 0.85f;
            into[found++] = new Sighting
            {
                Index = i, Distance = distance, Cos = MathF.Cos(share * a.P.FovHalfAngle), Concealment = 1f, Close = distance < 2f * _tuning.Perception.CloseSense,
                InView = true, Visible = true, SolidVisible = true,
            };
        }
        return found;
    }

    /// <summary>The living players about, into this thread's own list, with room in <paramref name="into"/> for them all.</summary>
    private int Near(Agent a, Vector2 at, float reach, ref Sighting[]? into, out int[] near)
    {
        near = t_near is { } buffer && buffer.Length >= Ctx.Near.Length ? buffer : t_near = new int[Ctx.Near.Length];
        int count = Ctx.QueryNear(at, reach, near);
        if (into is null || into.Length < count + 1)
            into = new Sighting[Math.Max(count + 1, 16)];
        return count;
    }
}
