using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>One of the game's special moves, as this match has it: its shape, its button, and what one must carry.</summary>
internal sealed record MoveDef(MoveShape Shape, uint Bit, int Item, float CooldownS, float SpeedMult, float DurationS);

/// <summary>What one agent is doing with a special move.</summary>
internal sealed class MoveMind
{
    public enum Phase : byte { None, Approach, RunUp, InAir }

    public Phase Now;
    public MoveLink Link;
    public int LinkIndex = -1;
    public double Since, PressedAt, SecondAt, LookAt;
    public bool LeftGround;
    /// <summary>When each move can be done again, and what it carries besides its loadout (<see cref="EventKind.Carries"/>).</summary>
    public double[] ReadyAt = [];
    public readonly HashSet<int> Carries = [];
    /// <summary>Links that went wrong for it, and until when it leaves them alone.</summary>
    public readonly Dictionary<int, double> LeaveAlone = [];

    public void Reset()
    {
        Now = Phase.None;
        LinkIndex = -1;
        LeftGround = false;
    }
}

/// <summary>
/// The game's special moves (<see cref="Manifest.Moves"/>): up, over, across and down by a button. The way there is
/// planned on foot as ever; along it a player who carries the thing notices where it would save them the stairs, and
/// takes it: lines up, runs, presses, steers in the air and lands. The brain knows leaps, pulls, glides and bursts by
/// their numbers only; what they are called and look like is the game's.
/// </summary>
public sealed partial class World
{
    private MovesTuning MovesT => _tuning.Moves;
    private MoveDef[] _moves = [];
    internal int MoveCount => _moves.Length;
    /// <summary>For each of the map's move names, which of <see cref="_moves"/> it is; -1 none.</summary>
    private int[] _moveOfName = [];
    private int[] _moveMisses = [];
    private float _sprintMs = 6.5f;

    private void InitMoves(Manifest manifest, ControlModeSpec? mode)
    {
        if (!MovesT.Enabled || mode is null || manifest.Moves is not { Count: > 0 } listed)
            return;
        _sprintMs = MathF.Max(1f, mode.Move.SprintMS);
        _moves = [.. listed.Select(m => Define(m, mode)).OfType<MoveDef>()];
        if (_map.Moves is not { } places)
            return;
        _moveOfName = [.. places.Moves.Select(name => Array.FindIndex(_moves, d => d.Shape.Id == name))];
        _moveMisses = new int[places.Links.Count];
    }

    /// <summary>A listed move the body has a button for; null for one it has not, or of a kind this brain does not know.</summary>
    private MoveDef? Define(MoveVerb m, ControlModeSpec mode)
    {
        uint bit = BitOf(mode, m.Action.Length > 0 ? m.Action : m.Id);
        if (bit == 0 || !Enum.TryParse(m.Kind, ignoreCase: true, out MoveKind kind))
            return null;
        MoveShape shape = new(m.Id, kind)
        {
            Up = m.UpMS, SecondUp = m.SecondUpMS, Gravity = m.GravityMS2 > 0 ? m.GravityMS2 : mode.Move.GravityMS2 > 0 ? mode.Move.GravityMS2 : EarthGravity,
            Run = m.RunMS, AirAccel = m.AirAccelMS2, AirMax = m.AirMaxMS, Reach = m.ReachM, Rise = m.RiseM, Speed = m.SpeedMS, Sink = m.SinkMS,
        };
        return new MoveDef(shape, bit, m.Item ?? 0, m.CooldownS, m.SpeedMult, m.DurationS);
    }

    /// <summary>The body says an agent has something on it, or has it no longer.</summary>
    private void OnCarries(in EventRecord e)
    {
        if (!_entityIndex.TryGetValue(e.A, out int i) || _agentOfEntity[i] is not (>= 0 and var ai))
            return;
        if (e.Value > 0)
            _agents[ai].Moves.Carries.Add((int)e.C);
        else
            _agents[ai].Moves.Carries.Remove((int)e.C);
    }

    private bool CanDo(Agent a, int move)
    {
        MoveDef d = _moves[move];
        MoveMind m = a.Moves;
        if (m.ReadyAt.Length != _moves.Length)
            m.ReadyAt = new double[_moves.Length];
        return _now >= m.ReadyAt[move] && (d.Item == 0 || m.Carries.Contains(d.Item)
            || a.Gear is { } g && g.Loadout >= 0 && g.Loadout < g.Offered.Count && g.Offered[g.Loadout].Items.Contains(d.Item));
    }

    /// <summary>After everything else has had its say about the feet: the move under way, or one worth starting.</summary>
    private void RunMoves(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (_moves.Length == 0)
            return;
        MoveMind m = a.Moves;
        Vector3 feet = new(position, me.Z);
        if (m.Now != MoveMind.Phase.None)
        {
            StepMove(a, m, ref me, feet);
            return;
        }
        if (_now < m.LookAt || (me.Flags & (EntityFlags.Airborne | EntityFlags.Climbing | EntityFlags.Swimming)) != 0)
            return;
        m.LookAt = _now + MovesT.LookEveryS * IndivRange(a, 0.6f, 1.6f);
        if (a.Goal is Goal.Engage or Goal.Cover or Goal.Gun || a.Intent.Interact || a.Intent.Speed < 0.3f || SeesAnyone(a))
            return;
        if (!StartMove(a, m, feet))
            ConsiderBurst(a, m, ref me, position);
    }

    /// <summary>Looks for a move that starts near here and saves enough of the way still to go.</summary>
    private bool StartMove(Agent a, MoveMind m, Vector3 feet)
    {
        if (_map.Moves is not { } places || !WayLeft(a, feet, out float left))
            return false;
        // Somebody who lives for it takes every short cut; others only the ones that save a walk.
        float fond = PersonaHash.Float(a.P.Seed, "special_moves", 0f, 1f);
        float need = MovesT.LeastSavedM + (MovesT.MostSavedM - MovesT.LeastSavedM) * (1f - fond) * (1f - 0.5f * a.P.Savvy);
        int best = -1;
        float most = need;
        int walks = MovesT.WalksPerLook;
        Vector3? goal = EndOfWay(a);
        foreach (int i in places.Near(feet, MovesT.NoticeM))
        {
            MoveLink link = places.Links[i];
            int move = _moveOfName[link.Move];
            if (move < 0 || _moveMisses[i] >= MovesT.MissesToGiveUp || !CanDo(a, move) || MathF.Abs(link.From.Z - feet.Z) > HeightT.StoreyM * 0.5f
                || (m.LeaveAlone.TryGetValue(i, out double until) && _now < until))
                continue;
            float saved = left - Vector3.Distance(feet, link.From) - _moves[move].Shape.Seconds(link.From, link.To) * _sprintMs;
            if (!WayLeft(a, link.To, out float after))
            {
                // It leads off the way: how far from there, if it could be worth it at all.
                if (goal is not { } to || saved - Vector3.Distance(link.To, to) <= most || walks-- <= 0 || _map.Nav is not { } nav)
                    continue;
                after = nav.WalkLength(link.To, to);
            }
            saved -= after;
            if (saved > most && MapClearPath(feet, link.From, a.Team))
            {
                most = saved;
                best = i;
            }
        }
        if (best < 0)
            return false;
        m.Link = places.Links[best];
        m.LinkIndex = best;
        m.Now = MoveMind.Phase.Approach;
        m.Since = _now;
        m.LeftGround = false;
        Stats.MovesTried++;
        return true;
    }

    /// <summary>Where the way an agent is on ends; null when it follows a field instead (which knows every distance itself).</summary>
    private static Vector3? EndOfWay(Agent a) => a.OwnWay.Count > a.OwnWayIndex ? a.OwnWay[^1] : a.Path.Count > a.PathIndex ? a.Path[^1] : null;

    /// <summary>How far it still is from a place to where this agent is going, by the route it is on; false when it is on none that passes there.</summary>
    private bool WayLeft(Agent a, Vector3 from, out float left)
    {
        left = 0;
        List<Vector3> way = a.OwnWay.Count > a.OwnWayIndex ? a.OwnWay : a.Path;
        int index = ReferenceEquals(way, a.Path) ? a.PathIndex : a.OwnWayIndex;
        if (way.Count <= index)
        {
            FlowField? field = a.Goal == Goal.Hunt ? a.HuntFlow ?? a.Flow : a.Flow;
            left = field?.DistanceFrom(from) ?? float.PositiveInfinity;
            return float.IsFinite(left);
        }
        // The nearest point of the way, from its far end back: a floor away is not near (World.Height.cs).
        float near = OffWayM * OffWayM, after = 0;
        bool found = false;
        for (int k = way.Count - 1; k >= index; k--)
        {
            Vector3 start = k > index ? way[k - 1] : from, end = way[k];
            Vector2 along = Flat(end) - Flat(start);
            float t = along.LengthSquared() > 1e-4f ? Math.Clamp(Vector2.Dot(Flat(from) - Flat(start), along) / along.LengthSquared(), 0, 1) : 1;
            Vector3 at = k > index ? Vector3.Lerp(start, end, t) : end;
            float apart = ApartSquared(Flat(from), from.Z, Flat(at), at.Z);
            if (k == index && Vector3.DistanceSquared(from, end) < OnWayM * OnWayM || apart < near)
            {
                near = MathF.Min(near, apart);
                left = after + Vector3.Distance(at, end) + MathF.Sqrt(apart);
                found = true;
            }
            after += Vector3.Distance(start, end);
        }
        return found;
    }

    private void StepMove(Agent a, MoveMind m, ref EntityRecord me, Vector3 feet)
    {
        MoveDef d = _moves[_moveOfName[m.Link.Move]];
        Vector2 across = Flat(m.Link.To) - Flat(m.Link.From);
        Vector2 way = across.LengthSquared() > 1e-4f ? Vector2.Normalize(across) : new Vector2(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        // Nobody stands still to be told off for it by the stuck checks while lining up.
        a.StuckReference = Flat(feet);
        a.StuckCheckAt = _now + 1;
        if (m.Now == MoveMind.Phase.InAir)
        {
            FlyMove(a, m, d, ref me, feet);
            return;
        }
        // Somebody turned up, or it takes too long: never mind.
        if (_now - m.Since > MovesT.TryS || (SeesAnyone(a) && _now - m.Since > 0.3))
        {
            if (_now - m.Since > MovesT.TryS)
                Missed(a, m);
            m.Reset();
            return;
        }
        Vector2 at = Flat(feet), start = Flat(m.Link.From);
        float past = Vector2.Dot(at - start, way), aside = MathF.Abs((at.X - start.X) * way.Y - (at.Y - start.Y) * way.X);
        ref Intent want = ref a.Intent;
        want.Aim = want.Crouch = want.Prone = want.Reload = false;
        bool runs = d.Shape.Kind == MoveKind.Glide || d.Shape.WantsRun(across.Length(), d.Shape.Seconds(m.Link.From, m.Link.To));
        if (m.Now == MoveMind.Phase.Approach)
        {
            // Taken at a run, it needs a few steps back first, unless already coming that way.
            Vector2 mark = runs ? start - way * MovesT.RunUpM : start;
            bool lined = runs ? past < -1f && aside < 0.5f : Vector2.Distance(at, start) < 0.5f;
            if (!lined && Vector2.Distance(at, mark) > 0.6f)
            {
                want.Move = Vector2.Normalize(mark - at);
                want.Speed = 1f;
                LookAlong(ref want, m.Link.To, me);
                return;
            }
            m.Now = MoveMind.Phase.RunUp;
        }
        want.Move = past < 0.1f && Vector2.Distance(at, start) > 0.3f ? Vector2.Normalize(start + way * 0.5f - at) : way;
        want.Speed = runs || Vector2.Distance(at, start) > 0.4f ? 1f : 0f;
        want.Sprint = runs;
        Vector3 aim = d.Shape.Kind == MoveKind.Pull ? m.Link.To + new Vector3(0, 0, 0.3f) : m.Link.To + new Vector3(0, 0, EyeHeight);
        want.HasLook = true;
        want.LookPoint = aim;
        if (past < -0.35f)
            return;
        if (!runs && new Vector2(me.Vx, me.Vy).LengthSquared() > StandingMs * StandingMs)
            return; // still carried on by the way there
        if (!runs && !LooksAt(me, aim, d.Shape.Kind == MoveKind.Pull ? HookAimRad : LeapAimRad))
            return;
        m.Now = MoveMind.Phase.InAir;
        m.PressedAt = _now;
        // The second press at the top of the arc, or as near it as this player's timing is.
        m.SecondAt = d.Shape.SecondUp > 0 ? _now + d.Shape.TopAt * IndivRange(a, 0.8f, 1.15f) : 0;
        m.ReadyAt[_moveOfName[m.Link.Move]] = _now + d.CooldownS;
        want.Special |= d.Bit;
    }

    /// <summary>Slower than this is standing, for a jump that is not taken at a run, m/s.</summary>
    private const float StandingMs = 1f;
    /// <summary>[guess] So near the next corner, or the line of the way, is on the way: a few steps, whatever the game.</summary>
    private const float OnWayM = 7f, OffWayM = 4f;
    /// <summary>[guess] How nearly one must look at the ledge to throw a hook, and along the way to jump, radians.</summary>
    private const float HookAimRad = 0.08f, LeapAimRad = 0.5f;
    /// <summary>[guess] How long a button is held for a press, and how long after it the feet must have left the ground, seconds.</summary>
    private const double PressS = 0.12, OffGroundS = 0.8;

    private void FlyMove(Agent a, MoveMind m, MoveDef d, ref EntityRecord me, Vector3 feet)
    {
        double since = _now - m.PressedAt;
        bool airborne = (me.Flags & EntityFlags.Airborne) != 0;
        m.LeftGround |= airborne;
        ref Intent want = ref a.Intent;
        // A glider is held open; anything else is a press, and the second one of a double jump.
        if (since < PressS || d.Shape.Kind == MoveKind.Glide || (m.SecondAt > 0 && _now >= m.SecondAt && _now < m.SecondAt + PressS))
            want.Special |= d.Bit;
        if ((!airborne && m.LeftGround) || (!m.LeftGround && since > OffGroundS) || since > MovesT.TryS + d.Shape.Seconds(m.Link.From, m.Link.To))
        {
            bool there = ApartSquared(Flat(feet), feet.Z, Flat(m.Link.To), m.Link.To.Z) < 3f * 3f;
            if (there)
                Stats.MovesLanded++;
            else
                Missed(a, m);
            m.Reset();
            // Wherever that was, the way on starts from here.
            a.Path.Clear();
            a.OwnWay.Clear();
            a.OwnWayIndex = 0;
            a.HasSteer = false;
            a.NeedsDecision = true;
            return;
        }
        // In the air the stick asks for a speed: the one that is over the landing as the feet come down to it.
        Vector2 to = Flat(m.Link.To) - Flat(feet), speed = to / MathF.Max(0.15f, d.Shape.Seconds(m.Link.From, m.Link.To) - (float)since);
        float top = MathF.Max(1f, d.Shape.Kind == MoveKind.Leap ? MathF.Max(d.Shape.AirMax, d.Shape.Run) : d.Shape.Speed);
        want.Move = speed.LengthSquared() > 0.01f ? Vector2.Normalize(speed) : default;
        want.Speed = Math.Clamp(speed.Length() / top, 0f, 1f);
        want.Crouch = want.Prone = false;
        if (a.Goal != Goal.Engage)
            LookAlong(ref want, m.Link.To, me);
    }

    private void Missed(Agent a, MoveMind m)
    {
        Stats.MovesMissed++;
        if (m.LinkIndex < 0)
            return;
        _moveMisses[m.LinkIndex]++;
        m.LeaveAlone[m.LinkIndex] = _now + MovesT.LeaveAloneS;
    }

    private void LookAlong(ref Intent want, Vector3 to, in EntityRecord me)
    {
        want.HasLook = true;
        want.LookPoint = new Vector3(to.X, to.Y, MathF.Max(to.Z, me.Z) + EyeHeight);
    }

    private bool LooksAt(in EntityRecord me, Vector3 at, float within)
    {
        Vector3 d = at - new Vector3(me.X, me.Y, me.Z + EyeHeight);
        return MathF.Abs(WrapAngle(MathF.Atan2(d.Y, d.X) - me.Yaw)) < within
            && (within >= LeapAimRad || MathF.Abs(MathF.Atan2(d.Z, MathF.Sqrt(d.X * d.X + d.Y * d.Y)) - me.Pitch) < within);
    }

    /// <summary>A dash along open ground: sprinting anyway, straight ahead for as long as it lasts, and nobody about.</summary>
    private void ConsiderBurst(Agent a, MoveMind m, ref EntityRecord me, Vector2 position)
    {
        if (!a.Intent.Sprint || !a.HasSteer)
            return;
        for (int k = 0; k < _moves.Length; k++)
        {
            MoveDef d = _moves[k];
            if (d.Shape.Kind != MoveKind.Burst || !CanDo(a, k))
                continue;
            float length = _sprintMs * MathF.Max(1f, d.SpeedMult) * d.DurationS;
            Vector2 ahead = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw)), to = a.Steer - position;
            if (Vector2.Dot(Vector2.Normalize(a.Intent.Move), ahead) < 0.95f || to.Length() < 0.5f * length
                || !MapClearPath(new Vector3(position, me.Z), new Vector3(position + ahead * length, me.Z), a.Team))
                continue;
            if (IndivFloat(a) > PersonaHash.Float(a.P.Seed, "special_moves", 0.15f, 0.9f))
                continue; // did not think of it
            a.Intent.Special |= d.Bit;
            m.ReadyAt[k] = _now + d.CooldownS + d.DurationS;
            Stats.MoveBursts++;
            return;
        }
    }
}
