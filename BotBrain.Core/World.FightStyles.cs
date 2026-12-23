using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>How a player goes about one fight.</summary>
public enum FightStyle : byte
{
    /// <summary>At its gun's range, stepping to the side now and then.</summary>
    Plain,
    /// <summary>Straight at them.</summary>
    Charge,
    /// <summary>Plants its feet, crouches, and lets them come.</summary>
    HoldAngle,
    /// <summary>Never still: quick short strafes, a jump up close.</summary>
    Dance,
    /// <summary>Shoots, falls back out of it, comes again.</summary>
    Bait,
    /// <summary>Backs off all over the place with the trigger held.</summary>
    Panic,
    /// <summary>Shoots on the run and keeps going where it was going.</summary>
    RunPast,
    /// <summary>Not seen yet: closes in quietly before it opens up.</summary>
    Stalk,
}

/// <summary>
/// The feet of a fight, by who is fighting (World.Skills.cs Engage has the aim,
/// the trigger and the special cases). Each player has two or three ways it
/// likes; one is picked for each new enemy, by its character
/// (<see cref="Character"/>), how it feels, how hurt it is and how far off they
/// are, so the same player is recognisable without being a machine about it.
/// Draws are keyed hashes. All sizes [guess]. Off with
/// <c>individuality.plans.enabled</c>.
/// </summary>
public sealed partial class World
{
    internal const int FightStyles = 8;

    /// <summary>How much this player leans to each way of fighting, against this enemy, feeling as it does.</summary>
    internal void FightWants(Agent a, float distance, bool hurt, bool unseen, Span<float> w)
    {
        Character c = a.Char;
        float drive = FeltDrive(a), fear = FeelingsOn ? a.Fear : 0f;
        bool fresh = a.Agenda == MatchAgenda.LostNewbie || a.P.Skill < -1f;
        w[(int)FightStyle.Plain] = 0.35f;
        w[(int)FightStyle.Charge] = 1.3f * c.Closeness * c.Closeness * (a.P.Archetype == PlayArchetype.Rusher ? 1.8f : 1f) * MathF.Exp(0.8f * drive) * (hurt ? 0.4f : 1f) * (distance > ByGun(a, 45f) ? 0.4f : 1f);
        w[(int)FightStyle.HoldAngle] = 1.1f * (1f - c.Footwork) * (1.2f - c.Closeness) * (a.P.Archetype == PlayArchetype.Camper ? 1.8f : 1f) * (distance < ByGun(a, 8f) ? 0.4f : 1f);
        w[(int)FightStyle.Dance] = 1.3f * c.Footwork * c.Footwork * (distance > ByGun(a, 40f) ? 0.4f : 1f);
        w[(int)FightStyle.Bait] = 1.1f * c.Sly * (1.1f - c.Closeness) * (hurt ? 1.8f : 1f);
        w[(int)FightStyle.Panic] = ((fresh ? 0.5f : 0.05f) + 0.9f * fear * (1f - a.P.Nerve)) * (distance < ByGun(a, 25f) ? 1f : 0.3f);
        w[(int)FightStyle.RunPast] = PlaysSite(a) && StanceOf(a.Site, a.Team) is Stance.Take or Stance.Stop && distance > 12f
            ? 0.8f * c.Dutiful * (1.2f - c.Greedy) : 0f;
        // At something it is there to take, giving ground or sitting tight takes nothing.
        if (PlaysSite(a) && a.Plan == PlanKind.Take && StanceOf(a.Site, a.Team) is Stance.Take or Stance.Stop)
        {
            w[(int)FightStyle.HoldAngle] *= 0.5f;
            w[(int)FightStyle.Bait] *= 0.5f;
        }
        w[(int)FightStyle.Stalk] = unseen && distance > ByGun(a, 18f) && distance < ByGun(a, 60f) ? 1.4f * c.Sly * (0.4f + c.Closeness) : 0f;
        for (int i = 0; i < FightStyles; i++)
            w[i] *= MathF.Exp(0.7f * PersonaHash.Float(a.P.Seed, "fight_style", -1f, 1f, i));
    }

    /// <summary>The way it fights this one: picked when the fight starts, and again if the fight goes on long or it is badly hurt.</summary>
    private FightStyle FightNow(Agent a, ref EntityRecord me, ref Track track, float distance)
    {
        bool hurt = me.Health != 255 && me.Health < 0.4f * 254;
        if (a.StyleEntity == a.TargetEntity && _now < a.StyleUntil && hurt == a.StyleHurt)
            return a.Style;
        bool unseen = _now - a.LastAttackedAt > 4 && a.Suppression <= 0
            && MathF.Abs(WrapAngle(MathF.Atan2(PositionOf(a.EntityIndex).Y - track.Position.Y, PositionOf(a.EntityIndex).X - track.Position.X) - FacingOf(track.Entity))) > 1f;
        Span<float> w = stackalloc float[FightStyles];
        FightWants(a, distance, hurt, unseen, w);
        float total = 0;
        foreach (float x in w)
            total += x * x; // squared: what it likes best it mostly does
        float roll = IndivFloat(a) * total;
        FightStyle pick = FightStyle.Plain;
        for (int i = 0; i < w.Length; i++)
        {
            roll -= w[i] * w[i];
            if (roll < 0)
            {
                pick = (FightStyle)i;
                break;
            }
        }
        a.Style = pick;
        a.StyleHurt = hurt;
        a.StyleEntity = a.TargetEntity;
        a.StyleSince = _now;
        a.StyleUntil = _now + (pick == FightStyle.Stalk ? 3.5f : IndivRange(a, 5f, 10f));
        a.StyleFlipAt = 0;
        a.StyleBack = false;
        Stats.FightStyles[(int)pick]++;
        return pick;
    }

    /// <summary>The way an enemy in plain view is turned, as anyone looking at them can see.</summary>
    private float FacingOf(uint entity) => _entityIndex.TryGetValue(entity, out int i) ? _entities[i].Yaw : 0f;

    /// <summary>
    /// What its way of fighting does with the feet, over what the fight had them
    /// doing. <paramref name="pressure"/> is how hard the stick is pushed.
    /// </summary>
    private void StyleFeet(Agent a, ref EntityRecord me, ref Track track, Vector2 position, Vector2 forward, Vector2 right, float distance, float preferred,
        ref Vector2 move, ref float pressure)
    {
        FightStyle style = FightNow(a, ref me, ref track, distance);
        if (style == FightStyle.Plain)
            return;
        if (_now >= a.StyleFlipAt)
        {
            a.StyleSide = IndivFloat(a) < (style == FightStyle.Panic ? 0.5f : 0.3f) ? a.StyleSide : -a.StyleSide;
            if (a.StyleSide == 0)
                a.StyleSide = IndivFloat(a) < 0.5f ? -1 : 1;
            a.StyleFlipAt = _now + (style switch
            {
                FightStyle.Dance => IndivRange(a, 0.25f, 0.65f) * (1.3f - 0.5f * a.Char.Footwork),
                FightStyle.Panic => IndivRange(a, 0.2f, 0.7f),
                _ => IndivRange(a, 0.6f, 1.6f),
            });
        }
        if (!MapOnFloor(new Vector3(position + right * a.StyleSide * 1.2f, me.Z)))
            a.StyleSide = -a.StyleSide;
        Vector2 side = right * a.StyleSide;
        switch (style)
        {
            case FightStyle.Charge:
                move = distance > 3f ? forward + side * 0.35f : side * 0.8f;
                pressure = 1f;
                break;
            case FightStyle.HoldAngle:
                // A step only when they are nearly on top of it, or it is out of its gun's reach.
                move = distance < 6f ? -forward * 0.6f : distance > 1.6f * preferred ? forward * 0.5f : default;
                if (_bitCrouch != 0 && distance > 10f && move == default)
                    a.Intent.Crouch = true;
                break;
            case FightStyle.Dance:
                move = side + forward * (distance > preferred ? 0.45f : distance < 6f ? -0.35f : 0f);
                pressure = 1f;
                if (_bitJump != 0 && distance < ByGun(a, 14f) && _now >= a.JumpPeekCooldownUntil && (a.Char.Footwork > 0.7f || PaceT.FightHopS > 0))
                {
                    a.JumpUntil = _now + 0.12;
                    a.JumpPeekCooldownUntil = _now + (PaceT.FightHopS > 0 ? IndivRange(a, 0.5f, 1.6f) * PaceT.FightHopS * (1.4f - 0.6f * a.Char.Footwork) : IndivRange(a, 3f, 8f));
                }
                break;
            case FightStyle.Bait:
                // A few seconds of shooting, a few of giving ground.
                if (_now >= a.StyleTurnAt || a.StyleTurnAt > _now + 4)
                {
                    a.StyleBack = !a.StyleBack;
                    a.StyleTurnAt = _now + (a.StyleBack ? IndivRange(a, 0.9f, 1.8f) : IndivRange(a, 1.2f, 2.6f));
                }
                move = a.StyleBack ? -forward * 0.9f + side * 0.5f : side * 0.6f + (distance > 1.3f * preferred ? forward * 0.5f : default);
                break;
            case FightStyle.Panic:
                move = -forward * 0.7f + side * 0.9f;
                pressure = 1f;
                break;
            case FightStyle.RunPast when PlaysSite(a):
                Vector2 on = SiteFlow(a.Site, a.Team).SteerPoint(new Vector3(position, me.Z)) - position;
                if (on.LengthSquared() > 0.04f)
                    move = Vector2.Normalize(on) + side * 0.15f;
                pressure = 1f;
                break;
            case FightStyle.Stalk:
                bool spotted = _now - a.LastAttackedAt < 1 || a.Suppression > 0;
                if (spotted || distance < ByGun(a, 14f))
                {
                    a.StyleUntil = 0; // now it opens up, its own way
                    break;
                }
                move = forward;
                pressure = 0.55f;
                a.Intent.Fire = false;
                break;
        }
    }

    /// <summary>
    /// Whether it lets an enemy a long way off be, and gets on with what it is
    /// doing: not one who is shooting at it, not one it is already fighting. The
    /// greedy hardly ever do, the dutiful with a job on often.
    /// </summary>
    private bool LetsThemBe(Agent a, ref Track track)
    {
        if (!PlansOn || track.Distance < ByGun(a, 45f) || track.Entity == a.TargetEntity && a.Goal == Goal.Engage || _now - a.LastAttackedAt < 5 || a.Suppression > 0
            || a.CampSpot >= 0 || a.Gear?.Kit.Role == KitRole.Marksman || track.Entity == a.PlanEntity || Finishing(a, track))
            return false;
        bool busy = a.Plan is PlanKind.Take or PlanKind.Fix or PlanKind.Wreck or PlanKind.Raid || a.Goal is Goal.Repair or Goal.Charge or Goal.Assist;
        float be = (busy ? 0.45f : 0.12f) * (1.3f - a.Char.Greedy) * (0.5f + a.Char.Dutiful) * Math.Clamp((track.Distance - 30f) / 40f, 0.4f, 1.3f);
        // One mind about each of them for a few seconds.
        return PersonaHash.Unit(a.P.Seed ^ track.Entity, "lets_be", (int)(_now / 8)) < be;
    }
}
