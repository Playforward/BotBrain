using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>A player off the ground by a special move of the game's (<see cref="Simulation.Moves"/>).</summary>
internal sealed class SimFlight
{
    public required MoveShape Shape;
    public uint Bit;
    public Vector3 Velocity;
    public bool SecondUsed;
    /// <summary>A hook's ledge.</summary>
    public Vector3? PullTo;
    public float Since, From;
}

/// <summary>
/// Special moves as a game's own body would do them (<c>--moves FILE</c>, the manifest's list): a leap is thrown up and
/// steered in the air, a hook draws one to the ledge looked at, a glider sinks slowly, a burst is faster for a while.
/// Real flights through the level's collision, so that a press at the wrong place or time misses.
/// </summary>
internal sealed partial class Simulation
{
    public List<MoveVerb> Moves { get; set; } = [];
    /// <summary>How hard things fall in this game, m/s²; 0: as on the earth.</summary>
    public float GravityMS2;
    private uint[] _moveBits = [];
    private MoveShape[] _moveShapes = [];
    /// <summary>Seconds in the air by a special move, and how high it carried people in all: for the report.</summary>
    public float AirSeconds, ClimbedByMoves;
    public int Flights, FlightsLost;

    /// <summary>Adds the moves' buttons to the actions, after everything older, and the list to the manifest.</summary>
    private void DeclareMoves(List<string> actions)
    {
        float gravity = GravityMS2 > 0 ? GravityMS2 : 9.81f;
        _moveBits = new uint[Moves.Count];
        _moveShapes = new MoveShape[Moves.Count];
        for (int i = 0; i < Moves.Count; i++)
        {
            MoveVerb m = Moves[i];
            string action = m.Action.Length > 0 ? m.Action : m.Id;
            if (!actions.Contains(action))
                actions.Add(action);
            _moveBits[i] = 1u << actions.IndexOf(action);
            _moveShapes[i] = new MoveShape(m.Id, Enum.Parse<MoveKind>(m.Kind, ignoreCase: true))
            {
                Up = m.UpMS, SecondUp = m.SecondUpMS, Gravity = m.GravityMS2 > 0 ? m.GravityMS2 : gravity, Run = m.RunMS, AirAccel = m.AirAccelMS2, AirMax = m.AirMaxMS,
                Reach = m.ReachM, Rise = m.RiseM, Speed = m.SpeedMS, Sink = m.SinkMS,
            };
        }
    }

    /// <summary>A second into each life, what each player has on it: one of the items the moves ask for, the same all match.</summary>
    private void TellCarried(SimPlayer p)
    {
        if (p.MoveItemTold || Now - p.SpawnedAt < 1f)
            return;
        p.MoveItemTold = true;
        int[] items = [.. Moves.Where(m => m.Item is > 0).Select(m => m.Item!.Value).Distinct()];
        if (items.Length == 0)
            return;
        p.MoveItem = items[p.Id % (uint)items.Length];
        if (p.Kind == PlayerKind.Bot)
            Events.Add(new EventRecord { Kind = EventKind.Carries, A = p.Id, C = (uint)p.MoveItem, Value = 1, X = float.NaN, Y = float.NaN, Z = float.NaN });
    }

    /// <summary>The special moves' part of a player's tick; true when it is in the air and has moved.</summary>
    private bool StepMoves(SimPlayer p)
    {
        if (Moves.Count == 0 || Map.Nav is not { } nav)
            return false;
        TellCarried(p);
        uint pressed = p.Held & ~p.HeldLast;
        p.HeldLast = p.Held;
        if (p.Flight is { } flight)
        {
            StepFlight(p, flight, pressed, nav);
            return true;
        }
        if (p.FallSpeed > 0 || p.Step.Active)
            return false;
        if (TakeJumpLink(p, nav))
            return true;
        if (p.MoveReadyAt.Length != Moves.Count)
            p.MoveReadyAt = new float[Moves.Count];
        // The one that goes highest, of those on this button that it can do now.
        int chosen = -1;
        for (int i = 0; i < Moves.Count; i++)
            if ((pressed & _moveBits[i]) != 0 && Now >= p.MoveReadyAt[i] && (Moves[i].Item is not > 0 || Moves[i].Item == p.MoveItem)
                && (chosen < 0 || _moveShapes[i].Top > _moveShapes[chosen].Top))
                chosen = i;
        if (chosen < 0)
            return false;
        p.MoveReadyAt[chosen] = Now + Moves[chosen].CooldownS;
        MoveShape shape = _moveShapes[chosen];
        switch (shape.Kind)
        {
            case MoveKind.Burst:
                p.BurstUntil = Now + Moves[chosen].DurationS;
                p.BurstSpeed = MathF.Max(1f, Moves[chosen].SpeedMult);
                return false;
            case MoveKind.Pull when LedgeAimedAt(p, shape) is not { } ledge:
                return false; // hit nothing
            case MoveKind.Pull:
                TakeOff(p, new SimFlight { Shape = shape, Bit = _moveBits[chosen], PullTo = LedgeAimedAt(p, shape) });
                break;
            default:
                TakeOff(p, new SimFlight { Shape = shape, Bit = _moveBits[chosen], Velocity = new Vector3(p.Velocity, shape.Kind == MoveKind.Leap ? shape.Up : 0) });
                break;
        }
        return true;
    }

    /// <summary>The level's own jumps (<see cref="NavMap.JumpArea"/>), taken by pushing at them, once the edge has stopped it, as a game's body does (the BotAgent bridge): over to where they lead at a running pace.</summary>
    private bool TakeJumpLink(SimPlayer p, NavMap nav)
    {
        const float pushed = 0.5f, stopped = 1.5f;
        Vector2 stick = new(p.MoveX, p.MoveY);
        if (stick.LengthSquared() < pushed * pushed || p.Velocity.LengthSquared() > stopped * stopped)
            return false;
        Vector2 forward = new(MathF.Cos(p.Yaw), MathF.Sin(p.Yaw)), heading = Vector2.Normalize(forward * p.MoveY + new Vector2(forward.Y, -forward.X) * p.MoveX);
        if (!nav.LinkAt(new Vector3(p.Position, p.Z), heading, out _, out Vector3 landing, out byte area) || area != NavMap.JumpArea)
            return false;
        TakeOff(p, new SimFlight { Shape = _jumpLink, PullTo = landing });
        JumpLinks++;
        return true;
    }

    /// <summary>[guess] As fast as somebody runs and climbs over one.</summary>
    private static readonly MoveShape _jumpLink = new("jump link", MoveKind.Pull) { Speed = 5f };
    public int JumpLinks;

    private void TakeOff(SimPlayer p, SimFlight flight)
    {
        flight.Since = Now;
        flight.From = p.Z;
        p.Flight = flight;
        p.Crouched = p.Prone = p.Sprinting = false;
        p.Polygon = 0;
        Flights++;
    }

    /// <summary>The ledge a hook thrown the way a player looks takes hold of: a floor's edge within its reach, nearly under the crosshair and in sight.</summary>
    private Vector3? LedgeAimedAt(SimPlayer p, MoveShape shape)
    {
        if (Map.Moves is not { } places)
            return null;
        Vector3 eye = new(p.Position, p.Z + 1.6f);
        Vector3 look = new(MathF.Cos(p.Yaw) * MathF.Cos(p.Pitch), MathF.Sin(p.Yaw) * MathF.Cos(p.Pitch), MathF.Sin(p.Pitch));
        Vector3? best = null;
        float nearest = 0.99f;
        foreach (int i in places.Near(new Vector3(p.Position, p.Z), shape.Reach))
        {
            MoveLink l = places.Links[i];
            Vector3 to = l.To + new Vector3(0, 0, 0.3f) - eye;
            float under = Vector3.Dot(Vector3.Normalize(to), look);
            if (places.Moves[l.Move] != shape.Id || to.Length() > shape.Reach + 1f || under <= nearest || !Map.LineOfSight(eye, l.To + new Vector3(0, 0, 0.3f)))
                continue;
            nearest = under;
            best = l.To;
        }
        return best;
    }

    private void StepFlight(SimPlayer p, SimFlight f, uint pressed, NavMap nav)
    {
        AirSeconds += Dt;
        Vector3 was = new(p.Position, p.Z);
        if (f.PullTo is { } ledge)
        {
            Vector3 to = ledge - was;
            float step = f.Shape.Speed * Dt;
            f.Velocity = Vector3.Normalize(to) * f.Shape.Speed;
            if (to.Length() <= step)
            {
                Land(p, f, ledge, nav);
                return;
            }
            Put(p, was + Vector3.Normalize(to) * step, f);
            return;
        }
        Vector2 forward = new(MathF.Cos(p.Yaw), MathF.Sin(p.Yaw)), right = new(forward.Y, -forward.X);
        Vector2 stick = forward * p.MoveY + right * p.MoveX, across = new(f.Velocity.X, f.Velocity.Y);
        bool gliding = f.Shape.Kind == MoveKind.Glide && (p.Held & f.Bit) != 0;
        float top = gliding ? f.Shape.Speed : MathF.Max(f.Shape.AirMax, f.Shape.Run), push = (gliding ? f.Shape.Speed : f.Shape.AirAccel) * Dt;
        Vector2 change = stick * top - across;
        if (stick.LengthSquared() > 0.01f || gliding)
            across += change.Length() > push ? change / change.Length() * push : change;
        if (f.Shape.SecondUp > 0 && !f.SecondUsed && (pressed & f.Bit) != 0)
        {
            f.SecondUsed = true;
            f.Velocity.Z = f.Shape.SecondUp;
        }
        f.Velocity = new Vector3(across, gliding ? MathF.Max(-f.Shape.Sink, f.Velocity.Z - f.Shape.Gravity * Dt) : f.Velocity.Z - f.Shape.Gravity * Dt);
        Vector3 now = was + f.Velocity * Dt;
        // Walls stop one across, a ceiling stops one going up.
        foreach (float h in (ReadOnlySpan<float>)[0.3f, 1.7f])
            if (!Map.LineOfSight(was + new Vector3(0, 0, h), new Vector3(now.X, now.Y, was.Z + h)))
            {
                now = new Vector3(p.Position, now.Z);
                f.Velocity = new Vector3(0, 0, f.Velocity.Z);
                break;
            }
        if (f.Velocity.Z > 0 && !Map.LineOfSight(new Vector3(now.X, now.Y, was.Z + 1.7f), new Vector3(now.X, now.Y, now.Z + 1.8f)))
        {
            now.Z = was.Z;
            f.Velocity.Z = 0;
        }
        if (f.Velocity.Z < 0 && nav.Floor(new Vector3(now.X, now.Y, was.Z), out _, out Vector3 floor, across: 0.35f, below: was.Z - now.Z + 0.1f, above: 0.05f))
        {
            Land(p, f, floor, nav);
            return;
        }
        // Down where nobody walks: put back at the take-off's height on the nearest floor, as a game's own bounds would.
        if (now.Z < f.From - 40f || Now - f.Since > 20f)
        {
            FlightsLost++;
            Land(p, f, nav.Snap(new Vector3(now.X, now.Y, f.From), 60f, out Vector3 back) ? back : was, nav);
            return;
        }
        Put(p, now, f);
    }

    private static void Put(SimPlayer p, Vector3 at, SimFlight f)
    {
        p.Distance += Vector2.Distance(p.Position, new Vector2(at.X, at.Y));
        p.Position = new Vector2(at.X, at.Y);
        p.Z = at.Z;
        p.Velocity = new Vector2(f.Velocity.X, f.Velocity.Y);
    }

    private void Land(SimPlayer p, SimFlight f, Vector3 floor, NavMap nav)
    {
        Put(p, floor, f);
        ClimbedByMoves += MathF.Max(0, floor.Z - f.From);
        p.FallSpeed = 0;
        p.Polygon = nav.Floor(floor, out long polygon, out _) ? polygon : 0;
        p.Flight = null;
    }
}
