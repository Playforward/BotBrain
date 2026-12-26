using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Personal space. People do not walk through each other
/// or stand inside each other: they sidestep someone in the way, pass on
/// their usual side, and shuffle off when crowded. Before this, a bot spent
/// 9% of a match over objectives inside another player (whole sides following one
/// route to one stand spot). Spots chosen to stand at — objective posts and
/// cover — are not taken twice, so the defenders of one objective stand
/// apart instead of in a ball.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>Anyone closer than this, metres, is given way to.</summary>
    internal const float BodySpace = 1.5f;
    /// <summary>Closer than this behind a teammate going the same way, metres, a bot does not sprint (no tailgating).</summary>
    internal const float TailGap = 4f;
    /// <summary>A teammate's post within this, metres, is theirs (Post).</summary>
    private const float PostSpacing = 4f;
    /// <summary>A teammate's cover spot within this, metres, is theirs (FindCover).</summary>
    private const float CoverSpacing = 1.2f;
    /// <summary>On the way in to an objective, nobody follows a teammate closer than 8 to 12 m, by player [guess].</summary>
    internal static float FollowGap(Agent a) => 8f + 4f * a.Mind.Own("follow_gap", 0f, 1f);

    /// <summary>On the way in to the objective it is sent to take, still well out from it.</summary>
    internal bool OnTheWayIn(Agent a, Vector2 position) =>
        a.Goal == Goal.Objective && PlaysSite(a) && StanceOf(a.Objectives.Site, a.Team) == Stance.Take && !a.Objectives.Interacting
        && Vector2.DistanceSquared(position, _sites[a.Objectives.Site].Stand) > Ctx.BySite(_sites[a.Objectives.Site], 25f) * Ctx.BySite(_sites[a.Objectives.Site], 25f);

    /// <summary>
    /// Applies the push after the skill has said what the feet do. Moving, it
    /// bends the way (lightly in a fight, so the strafing stays the bot's);
    /// standing and crowded, it takes a slow step aside. A bot working an
    /// objective holds its spot: the others give way to it. Never pushes off
    /// the floor.
    /// </summary>
    internal void ApplyBodySpace(Agent a, ref EntityRecord me, Vector2 position)
    {
        // Behind a teammate going the same way: jog, and the gap opens.
        if (a.Nav.Tailgating && a.Goal != Goal.Engage && a.Intent.Speed > 0 && PaceT.Overtakes)
        {
            // A quick game: round them on its own side instead (PaceTuning.Overtakes).
            if (a.Intent.Move.LengthSquared() > 0.01f)
            {
                Vector2 on = Vector2.Normalize(a.Intent.Move);
                float past = a.Mind.PassingSide != 0 ? a.Mind.PassingSide : (a.Slot & 1) == 0 ? 1f : -1f;
                Vector2 round = Vector2.Normalize(on + new Vector2(-on.Y, on.X) * (0.45f * past));
                if (Nav.MapOnFloor(new Vector3(position + round * 2f, me.Z)))
                    a.Intent.Move = round;
            }
        }
        else if (a.Nav.Tailgating && a.Goal != Goal.Engage && a.Intent.Speed > 0)
        {
            a.Intent.Sprint = false;
            a.Intent.Speed = MathF.Min(a.Intent.Speed, Math.Clamp(0.85f + a.Nav.PaceDrift, 0.5f, 1f));
        }
        // On the way in, inside its following gap: it drops
        // back and steps out of their line, to its own passing side, rather
        // than walk in their footsteps [guess: how much].
        if (a.Nav.Following && a.Goal == Goal.Objective && a.Intent.Speed > 0 && a.Intent.Move.LengthSquared() > 0.01f)
        {
            a.Intent.Sprint = false;
            a.Intent.Speed = MathF.Min(a.Intent.Speed, Math.Clamp(0.5f + a.Nav.PaceDrift, 0.35f, 0.7f));
            float side = a.Mind.PassingSide != 0 ? a.Mind.PassingSide : (a.Slot & 1) == 0 ? 1f : -1f;
            Vector2 move = Vector2.Normalize(a.Intent.Move);
            Vector2 aside = Vector2.Normalize(move + new Vector2(-move.Y, move.X) * (0.8f * side));
            if (Nav.MapOnFloor(new Vector3(position + aside * 1.5f, me.Z)))
                a.Intent.Move = aside;
        }
        float push = a.Nav.Space.Length();
        if (push < 0.05f || a.Intent.Interact || a.Objectives.Interacting)
            return;
        bool moving = a.Intent.Speed > 0 && a.Intent.Move.LengthSquared() > 0.01f;
        // Nearly there, and others stand where it is going: here will do. Pressing on, it jostled to and fro with them.
        if (moving && push >= 0.45f && a.Goal == Goal.Objective && a.Nav.HasSteer && Vector2.DistanceSquared(position, a.Nav.Steer) < 2f * 2f
            && Vector2.Dot(Vector2.Normalize(a.Intent.Move), a.Nav.Space / push) < -0.3f)
        {
            a.Intent.Move = default;
            a.Intent.Speed = 0;
            a.Intent.Sprint = false;
            a.Nav.StuckReference = position;
            a.Nav.StuckCheckAt = _now + 1;
            return;
        }
        Vector2 direction;
        if (moving)
        {
            float strength = a.Goal == Goal.Engage ? 0.8f : 1.3f;
            Vector2 blended = a.Intent.Move + a.Nav.Space * strength;
            if (blended.LengthSquared() < 1e-4f)
                return;
            direction = Vector2.Normalize(blended);
            // A wall on that side: half the push, which still opens a gap.
            if (!Nav.MapOnFloor(new Vector3(position + direction * 1f, me.Z)))
                direction = Vector2.Normalize(a.Intent.Move + a.Nav.Space * (strength * 0.4f));
        }
        else
        {
            // Someone under about 0.8 m: shuffle off, slowly (a step, not a walk).
            if (push < 0.45f)
                return;
            direction = a.Nav.Space / push;
        }
        // 2026-11-24: tried sliding a blocked give-way along the
        // wall (both branches, then standing only) — both benches made the
        // Objective stucks worse (386 → 533 → 574, seed 1): a sideways step
        // out of the crowd's way walks the holder off its post and the crowd
        // across itself. The give-way stays as it was.
        if (!Nav.MapOnFloor(new Vector3(position + direction * 1f, me.Z)))
            return;
        a.Intent.Move = direction;
        a.Trace.LastMoveSource = MoveSource.PersonalSpace;
        if (!moving)
        {
            a.Intent.Speed = 0.2f;
            a.Intent.Sprint = false;
            a.Nav.StuckReference = position;
            a.Nav.StuckCheckAt = _now + 1;
        }
    }

    /// <summary>
    /// The last word on a step: never into a one-way pocket (floor the main
    /// ground drops into with no way back, <see cref="GridMap.InOneWayPocket"/>).
    /// Routes never go there, but the wander, a corner cut, a shove or
    /// footwork could step off the edge, and the bot then stood there for the
    /// rest of the match (2026-12-14, sandbox seeds 1 and 2). A player keeps
    /// back from a drop they can't climb out of: the step turns along the
    /// edge, or stops. A bot already in one moves freely.
    /// </summary>
    internal void KeepOffPockets(Agent a, Vector2 position)
    {
        if (a.Intent.Speed <= 0f || a.Intent.Move.LengthSquared() < 1e-4f || _map.InOneWayPocket(position))
            return;
        Vector2 move = a.Intent.Move;
        if (!StepsIntoPocket(position, move))
            return;
        Stats.PocketVetoes++;
        float angle = MathF.Atan2(move.Y, move.X), length = move.Length();
        foreach (float turn in PocketTurns)
        {
            Vector2 aside = new Vector2(MathF.Cos(angle + turn), MathF.Sin(angle + turn)) * length;
            if (!StepsIntoPocket(position, aside) && !_map.IsBlocked(position + Vector2.Normalize(aside)))
            {
                a.Intent.Move = aside;
                return;
            }
        }
        a.Intent.Move = default;
        a.Intent.Speed = 0f;
        a.Intent.Sprint = false;
    }

    private static readonly float[] PocketTurns = [0.5f, -0.5f, 1.0f, -1.0f, 1.57f, -1.57f];

    /// <summary>Whether a step that way puts the body in a pocket within the next stride (0.6 and 1.2 m) [guess: reach].</summary>
    private bool StepsIntoPocket(Vector2 position, Vector2 move)
    {
        Vector2 d = Vector2.Normalize(move);
        return _map.InOneWayPocket(position + d * 0.6f) || _map.InOneWayPocket(position + d * 1.2f);
    }

    /// <summary>Whether a teammate already holds, or is on the way to, a post near this spot; or a vehicle stands on it.</summary>
    private bool PostTaken(Agent a, Vector2 candidate) => PostTaken(a, candidate, PostSpacing) || InVehicleHull(candidate);

    /// <summary>
    /// Whether a body standing here would be inside a ground vehicle's hull (its
    /// manifest length and width, plus half a metre): bodies are kept out of hulls
    /// (2026-12-05, live: a bot guarding a parked transport stood inside it, unseen).
    /// </summary>
    private bool InVehicleHull(Vector2 p)
    {
        foreach (VehicleState v in _vehicleList)
        {
            if (v.EntityIndex < 0 || v.Class.Spec.Drive is not { } drive || !Ctx.VehicleAlive(v))
                continue;
            ref Protocol.EntityRecord e = ref _entities[v.EntityIndex];
            Vector2 d = p - new Vector2(e.X, e.Y), f = new(MathF.Cos(e.Yaw), MathF.Sin(e.Yaw)), r = new(f.Y, -f.X);
            if (MathF.Abs(Vector2.Dot(d, f)) < drive.LengthM / 2 + 0.5f && MathF.Abs(Vector2.Dot(d, r)) < drive.WidthM / 2 + 0.5f)
                return true;
        }
        return false;
    }

    /// <summary>As above, at a given spacing: the on-objective band's crowd stands tighter than the ordinary post (2026-11-24) [guess].</summary>
    private bool PostTaken(Agent a, Vector2 candidate, float spacing)
    {
        foreach (Agent other in _agents)
        {
            if (other == a || !other.Alive || other.Team != a.Team || !other.Objectives.HasPost || other.Goal is not (Goal.Objective or Goal.Guard))
                continue;
            if (Vector2.DistanceSquared(other.Objectives.PostPoint, candidate) < spacing * spacing)
                return true;
        }
        return false;
    }

    /// <summary>Whether a living teammate holds, or is running to, a cover spot near this one.</summary>
    private bool CoverTaken(Agent a, Vector2 candidate)
    {
        foreach (Agent other in _agents)
        {
            if (other == a || !other.Alive || other.Team != a.Team || !other.Combat.HasCover)
                continue;
            if (Vector2.DistanceSquared(new Vector2(other.Combat.CoverPoint.X, other.Combat.CoverPoint.Y), candidate) < CoverSpacing * CoverSpacing)
                return true;
        }
        return false;
    }
}
