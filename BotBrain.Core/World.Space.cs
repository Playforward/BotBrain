using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Personal space (cycle 04 item 1). People do not walk through each other
/// or stand inside each other: they sidestep someone in the way, pass on
/// their usual side, and shuffle off when crowded. Before this, a bot spent
/// 9% of a Sabotage match inside another player (whole sides following one
/// route to one stand spot). Spots chosen to stand at — objective posts and
/// cover — are not taken twice, so the defenders of one objective stand
/// apart instead of in a ball.
/// </summary>
public sealed partial class World
{
    /// <summary>Anyone closer than this, metres, is given way to.</summary>
    private const float BodySpace = 1.5f;
    /// <summary>Closer than this behind a teammate going the same way, metres, a bot does not sprint (no tailgating).</summary>
    private const float TailGap = 4f;
    /// <summary>A teammate's post within this, metres, is theirs (Post).</summary>
    private const float PostSpacing = 4f;
    /// <summary>A teammate's cover spot within this, metres, is theirs (FindCover).</summary>
    private const float CoverSpacing = 1.2f;

    /// <summary>
    /// Works out the give-way push from everyone within <see cref="BodySpace"/>
    /// on the same floor: away from each, stronger the closer, and to the
    /// bot's own passing side when they meet head on. Runs on the perception
    /// beat (every third or sixth tick), not every tick.
    /// </summary>
    private void UpdateBodySpace(Agent a)
    {
        a.Space = default;
        a.Tailgating = false;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 position = new(me.X, me.Y);
        Vector2 myVel = new(me.Vx, me.Vy);
        float mySpeed = myVel.Length();
        int count = QueryNear(position, TailGap);
        for (int i = 0; i < count; i++)
        {
            int index = _near[i];
            if (index == a.EntityIndex)
                continue;
            ref EntityRecord other = ref _entities[index];
            if (MathF.Abs(other.Z - me.Z) > 1.5f)
                continue; // another floor
            Vector2 off = position - new Vector2(other.X, other.Y);
            float distance = off.Length();
            // A teammate just ahead going the same way: no sprinting up their back.
            if (mySpeed > 1f && other.Team == me.Team && distance > 0.01f
                && Vector2.Dot(-off / distance, myVel / mySpeed) > 0.7f
                && Vector2.Dot(new Vector2(other.Vx, other.Vy), myVel) > 0.5f * mySpeed * mySpeed)
                a.Tailgating = true;
            if (distance >= BodySpace)
                continue;
            // Exactly on top of each other: split by slot so the two go opposite ways.
            Vector2 away = distance > 0.01f ? off / distance
                : new Vector2(MathF.Cos(a.Slot * 2.4f), MathF.Sin(a.Slot * 2.4f));
            float weight = (BodySpace - distance) / BodySpace;
            Vector2 theirVel = new(other.Vx, other.Vy);
            // Head on: both moving, toward each other. Pass on the bot's own side.
            if (Vector2.Dot(myVel, theirVel) < -0.5f && Vector2.Dot(-away, myVel) > 0.5f && a.P.PassingSide != 0)
                away = Vector2.Normalize(away * 0.4f + new Vector2(-away.Y, away.X) * a.P.PassingSide);
            a.Space += away * weight;
        }
    }

    /// <summary>
    /// Applies the push after the skill has said what the feet do. Moving, it
    /// bends the way (lightly in a fight, so the strafing stays the bot's);
    /// standing and crowded, it takes a slow step aside. A bot working an
    /// objective holds its spot: the others give way to it. Never pushes off
    /// the floor.
    /// </summary>
    private void ApplyBodySpace(Agent a, ref EntityRecord me, Vector2 position)
    {
        // Behind a teammate going the same way: jog, and the gap opens.
        if (a.Tailgating && a.Goal != Goal.Engage && a.Intent.Speed > 0)
        {
            a.Intent.Sprint = false;
            a.Intent.Speed = MathF.Min(a.Intent.Speed, Math.Clamp(0.85f + a.PaceDrift, 0.5f, 1f));
        }
        float push = a.Space.Length();
        if (push < 0.05f || a.Intent.Interact || a.Interacting)
            return;
        bool moving = a.Intent.Speed > 0 && a.Intent.Move.LengthSquared() > 0.01f;
        Vector2 direction;
        if (moving)
        {
            float strength = a.Goal == Goal.Engage ? 0.8f : 1.3f;
            Vector2 blended = a.Intent.Move + a.Space * strength;
            if (blended.LengthSquared() < 1e-4f)
                return;
            direction = Vector2.Normalize(blended);
            // A wall on that side: half the push, which still opens a gap.
            if (!_map.OnFloor(new Vector3(position + direction * 1f, me.Z)))
                direction = Vector2.Normalize(a.Intent.Move + a.Space * (strength * 0.4f));
        }
        else
        {
            // Someone under about 0.8 m: shuffle off, slowly (a step, not a walk).
            if (push < 0.45f)
                return;
            direction = a.Space / push;
        }
        if (!_map.OnFloor(new Vector3(position + direction * 1f, me.Z)))
            return;
        a.Intent.Move = direction;
        if (!moving)
        {
            a.Intent.Speed = 0.2f;
            a.Intent.Sprint = false;
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
        }
    }

    /// <summary>Whether a teammate already holds, or is on the way to, a post near this spot.</summary>
    private bool PostTaken(Agent a, Vector2 candidate)
    {
        foreach (Agent other in _agents)
        {
            if (other == a || !other.Alive || other.Team != a.Team || !other.HasPost || other.Goal != Goal.Objective)
                continue;
            if (Vector2.DistanceSquared(other.PostPoint, candidate) < PostSpacing * PostSpacing)
                return true;
        }
        return false;
    }

    /// <summary>Whether a living teammate holds, or is running to, a cover spot near this one.</summary>
    private bool CoverTaken(Agent a, Vector2 candidate)
    {
        foreach (Agent other in _agents)
        {
            if (other == a || !other.Alive || other.Team != a.Team || !other.HasCover)
                continue;
            if (Vector2.DistanceSquared(new Vector2(other.CoverPoint.X, other.CoverPoint.Y), candidate) < CoverSpacing * CoverSpacing)
                return true;
        }
        return false;
    }
}
