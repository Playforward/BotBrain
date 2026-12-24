using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class PerceptionSystem
{
    /// <summary>
    /// Works out the give-way push from everyone within <see cref="ShooterModule.BodySpace"/>
    /// on the same floor: away from each, stronger the closer, and to the
    /// bot's own passing side when they meet head on. Runs on the perception
    /// beat (every third or sixth tick), not every tick.
    /// </summary>
    internal void UpdateBodySpace(Agent a)
    {
        a.Nav.Space = default;
        a.Nav.Tailgating = false;
        a.Nav.Following = false;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 position = new(me.X, me.Y);
        Vector2 myVel = new(me.Vx, me.Vy);
        float mySpeed = myVel.Length();
        float follow = Shooter.OnTheWayIn(a, position) ? ShooterModule.FollowGap(a) : 0f;
        int count = Ctx.QueryNear(position, MathF.Max(ShooterModule.TailGap, follow));
        for (int i = 0; i < count; i++)
        {
            int index = Ctx.Near[i];
            if (index == a.EntityIndex)
                continue;
            ref EntityRecord other = ref _entities[index];
            if (MathF.Abs(other.Z - me.Z) > 1.5f)
                continue; // another floor
            Vector2 off = position - new Vector2(other.X, other.Y);
            float distance = off.Length();
            // A teammate just ahead going the same way: no sprinting up their back;
            // on the way in to an objective, not in their footsteps either.
            if (mySpeed > 1f && other.Team == me.Team && distance > 0.01f
                && Vector2.Dot(-off / distance, myVel / mySpeed) > 0.7f
                && Vector2.Dot(new Vector2(other.Vx, other.Vy), myVel) > 0.5f * mySpeed * mySpeed)
            {
                if (distance < ShooterModule.TailGap)
                    a.Nav.Tailgating = true;
                if (distance < follow)
                    a.Nav.Following = true;
            }
            if (distance >= ShooterModule.BodySpace)
                continue;
            // The enemy it is fighting is not given way to: at arm's length a
            // person turns and fights (2026-12-14). Everyone else still is.
            if (a.Goal == Goal.Engage && other.Id == a.TargetEntity)
                continue;
            // Exactly on top of each other: split by slot so the two go opposite ways.
            Vector2 away = distance > 0.01f ? off / distance
                : new Vector2(MathF.Cos(a.Slot * 2.4f), MathF.Sin(a.Slot * 2.4f));
            float weight = (ShooterModule.BodySpace - distance) / ShooterModule.BodySpace;
            Vector2 theirVel = new(other.Vx, other.Vy);
            // Head on: both moving, toward each other. Pass on the bot's own side.
            if (Vector2.Dot(myVel, theirVel) < -0.5f && Vector2.Dot(-away, myVel) > 0.5f && a.P.PassingSide != 0)
                away = Vector2.Normalize(away * 0.4f + new Vector2(-away.Y, away.X) * a.P.PassingSide);
            a.Nav.Space += away * weight;
        }
    }
}
