using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Which rule moves the feet in a fight.</summary>
internal enum FeetBy : byte { None, Range, Style, Marksman, Plant, Advance, Knife, Dry, Edge }

/// <summary>
/// A player's own way in a fight, the same tonight and next week (V2-E, part 1; <c>individuality.sticky_signatures</c>).
/// <para>Of the ways to fight (ShooterModule.FightStyles.cs) one is its first and one its second. It fights by the first wherever
/// that makes any sense, by the second where it does not, and only now and then by something else. The range it likes is its own too,
/// also with a gun in its hands that everybody carries.</para>
/// <para><see cref="ComputeFightMove"/> is the one place that says where the feet go: the first rule that applies has them, and a rule
/// that holds them for a while (feet planted, closing in) holds them until it is done.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    private bool SignaturesOn => IndividualityOn && _tuning.Individuality.StickySignatures;

    /// <summary>[guess] How often it fights its first way, and its first or second.</summary>
    private const float FirstShare = 0.72f, SecondShare = 0.92f;

    /// <summary>The two ways of fighting that are this player's, whoever is in front of it.</summary>
    internal (FightStyle First, FightStyle Second) OwnStyles(Agent a)
    {
        MindFrame c = a.Mind;
        Span<float> w = stackalloc float[FightStyles];
        w[(int)FightStyle.Plain] = 0.35f;
        w[(int)FightStyle.Charge] = 1.3f * c.Closeness * c.Closeness * (c.Archetype == PlayArchetype.Rusher ? 1.8f : 1f);
        w[(int)FightStyle.HoldAngle] = 1.1f * (1f - c.Footwork) * (1.2f - c.Closeness) * (c.Archetype == PlayArchetype.Camper ? 1.8f : 1f);
        w[(int)FightStyle.Dance] = 1.3f * c.Footwork * c.Footwork;
        w[(int)FightStyle.Bait] = 1.1f * c.Sly * (1.1f - c.Closeness);
        w[(int)FightStyle.Panic] = c.Skill < -1f ? 0.5f : 0.05f;
        w[(int)FightStyle.RunPast] = 0.6f * c.TeamFocus * (1.2f - c.Greed);
        w[(int)FightStyle.Stalk] = 1.2f * c.Sly * (0.4f + c.Closeness);
        int first = 0, second = -1;
        for (int i = 0; i < w.Length; i++)
        {
            w[i] *= MathF.Exp(0.7f * c.Own("fight_style", -1f, 1f, i));
            // Running past and creeping up take an occasion: never the first.
            if ((FightStyle)i is not (FightStyle.RunPast or FightStyle.Stalk) && w[i] > w[first])
                first = i;
        }
        for (int i = 0; i < w.Length; i++)
            if (i != first && (second < 0 || w[i] > w[second]))
                second = i;
        return ((FightStyle)first, (FightStyle)second);
    }

    /// <summary>Whether this way of fighting makes any sense here.</summary>
    private bool Fits(Agent a, FightStyle style, float distance, bool hurt, ReadOnlySpan<float> wants) => style switch
    {
        FightStyle.Charge => distance <= Ctx.ByGun(a, 45f) && (!hurt || a.Mind.FeltDrive > 0.2f) && a.Mind.FeltDrive > -0.5f,
        FightStyle.Dance => distance <= Ctx.ByGun(a, 40f),
        FightStyle.HoldAngle => distance >= Ctx.ByGun(a, 8f) && !Taking(a),
        FightStyle.Bait => !Taking(a),
        FightStyle.Panic => distance < Ctx.ByGun(a, 25f),
        FightStyle.RunPast or FightStyle.Stalk => wants[(int)style] > 0f,
        _ => true,
    };

    /// <summary>At something it is there to take: sitting tight or giving ground takes nothing.</summary>
    private bool Taking(Agent a) => PlaysSite(a) && a.Plan.Kind == PlanKind.Take && StanceOf(a.Objectives.Site, a.Team) is Stance.Take or Stance.Stop;

    /// <summary>Its own way for this fight, or null for one drawn as everybody's are.</summary>
    private FightStyle? OwnStyleNow(Agent a, float distance, bool hurt, ReadOnlySpan<float> wants)
    {
        (FightStyle first, FightStyle second) = OwnStyles(a);
        float roll = Ctx.IndivFloat(a);
        if (roll >= SecondShare)
            return null;
        if (roll >= FirstShare)
            (first, second) = (second, first);
        return Fits(a, first, distance, hurt, wants) ? first : Fits(a, second, distance, hurt, wants) ? second : null;
    }

    /// <summary>The range this player fights at with this gun: the gun's, nearer for those who like it close.</summary>
    private float OwnRange(Agent a, float gun, bool marksman) => !SignaturesOn ? gun
        : gun * (marksman ? a.Mind.Own("own_range", 0.9f, 1.15f) : (1.3f - 0.6f * a.Mind.Closeness) * a.Mind.Own("own_range", 0.88f, 1.12f));

    /// <summary>What a fight is like for the feet.</summary>
    private readonly record struct FightGround(Vector2 Position, Vector2 Forward, Vector2 Right, float Distance, float Preferred,
        bool Camping, bool Marksman, bool KnifeReach, bool Advance, bool SeesShot);

    /// <summary>How far under the distance it plants its feet from they have to come before planted feet move again, as a share.</summary>
    private const float PlantLetGo = 0.6f;

    /// <summary>
    /// Where the feet go in a fight and how hard the stick is pushed (0: as hard as it usually does). One chain, the first that applies:
    /// the edge it peeks from, an empty gun, the knife, going in, feet planted for a long shot, a marksman's distance, its own way of
    /// fighting, and else its range.
    /// </summary>
    private Vector2 ComputeFightMove(Agent a, ref EntityRecord me, ref Track track, in FightGround g, out float pressure)
    {
        pressure = 0f;
        if (a.Combat.HasCover && a.Combat.CoverPeeking)
        {
            FeetTo(a, FeetBy.Edge);
            Vector2 edge = new Vector2(a.Combat.CoverPeekPoint.X, a.Combat.CoverPeekPoint.Y) - g.Position;
            return edge.LengthSquared() > 0.5f ? Vector2.Normalize(edge) * 0.6f : default;
        }
        Vector2 strafe = g.Right * a.Combat.StrafeDirection;
        if (a.Ammo == 0 && a.Reserve > 0 && !a.Combat.UsingSidearm)
        {
            FeetTo(a, FeetBy.Dry);
            float side = a.Combat.StrafeDirection != 0 ? a.Combat.StrafeDirection : (a.Slot & 1) == 0 ? 1f : -1f;
            return Nav.MapOnFloor(new Vector3(g.Position - g.Forward * 1.2f, me.Z)) ? -g.Forward * 0.8f + g.Right * side * 0.6f : g.Right * side;
        }
        if (g.KnifeReach && a.Ammo > 0)
        {
            FeetTo(a, FeetBy.Knife);
            return g.Forward * 0.4f;
        }
        if (a.Mind.KnifeGrind && g.Distance < KnifeRushM)
        {
            FeetTo(a, FeetBy.Knife);
            return g.Forward;
        }
        if (g.Advance && TowardSite(a, g.Position, me.Z) is { } on)
        {
            FeetTo(a, FeetBy.Advance);
            return strafe * (Ctx.Pushing(a) || a.Mind.MannerNow == AttackManner.Rush ? 0.25f : 0.35f) + on * CommitT.AssaultAdvanceBias;
        }
        bool ownWay = Mind.PlansOn && !g.Camping && !g.Marksman && !g.KnifeReach && !a.Mind.KnifeGrind && !a.Combat.HasCover && !Finishing(a, track);
        FightStyle style = ownWay ? FightNow(a, ref me, ref track, g.Distance) : FightStyle.Plain;
        if (Plants(a, g, style))
        {
            FeetTo(a, FeetBy.Plant);
            return default;
        }
        // Its range: closing in from well beyond it until it is there, a little ground given right up close.
        a.Style.Closing = !g.Camping && g.Distance > g.Preferred * (a.Style.Closing ? 1f : 1.12f);
        Vector2 move = strafe * 0.9f;
        if (a.Style.Closing)
            move += g.Forward * 0.8f * a.Mind.MoodPushMult * a.Mind.RespectCautionMult(track.Entity);
        else if (g.Distance < a.Mind.Own("gives_ground", 3.5f, 7f) && !g.KnifeReach && !g.Advance)
            move -= g.Forward * 0.6f;
        if (g.Marksman)
        {
            FeetTo(a, FeetBy.Marksman);
            return g.Distance < g.Preferred * 0.55f && !g.Camping ? move - g.Forward : move;
        }
        if (PlaysSite(a) && StanceOf(a.Objectives.Site, a.Team) == Stance.Take)
        {
            float near = Ctx.BySite(_sites[a.Objectives.Site], 25f);
            if (Vector2.DistanceSquared(track.Position, _sites[a.Objectives.Site].Position) < near * near)
                move += g.Forward * 0.5f; // fights its way in to what it is there to take
        }
        FeetTo(a, style == FightStyle.Plain ? FeetBy.Range : FeetBy.Style);
        if (style != FightStyle.Plain)
            StyleFeet(a, ref me, ref track, g.Position, g.Forward, g.Right, g.Distance, g.Preferred, ref move, ref pressure);
        return move;
    }

    private void FeetTo(Agent a, FeetBy by)
    {
        if (a.Style.By == by)
            return;
        (a.Style.By, a.Style.BySince) = (by, _now);
        Stats.FeetChanges++;
    }

    /// <summary>
    /// Whether its feet stay where they are for a long shot. Whoever goes at them, dances or runs past does not; and feet once planted stay
    /// for as long as they were planted for, unless the enemy has come a good deal closer.
    /// </summary>
    private bool Plants(Agent a, in FightGround g, FightStyle style)
    {
        if (Ctx.Pushing(a) || g.Advance || style is FightStyle.Charge or FightStyle.Dance or FightStyle.RunPast or FightStyle.Panic)
            return false;
        if (_now < a.Combat.Steady.PlantUntil && a.Style.By == FeetBy.Plant)
            return g.Distance > PlantLetGo * SteadyT.LongM;
        return PlantsFeet(a, g.Distance, g.SeesShot);
    }

    /// <summary>The way on to the objective it is taking; null when it stands on it.</summary>
    private Vector2? TowardSite(Agent a, Vector2 position, float z)
    {
        ref Site s = ref _sites[a.Objectives.Site];
        if (Vector2.DistanceSquared(position, s.Stand) <= s.Radius * s.Radius)
            return null;
        Vector2 to = Nav.SiteFlow(a.Objectives.Site, a.Team).SteerPoint(new Vector3(position, z)) - position;
        if (to.LengthSquared() < 0.04f)
            to = s.Stand - position;
        if (to.LengthSquared() <= 0.01f)
            return null;
        Stats.AssaultAdvanceTicks++;
        return Vector2.Normalize(to);
    }
}
