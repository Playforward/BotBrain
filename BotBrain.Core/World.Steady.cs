using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// How steady the hands are. The game's gun may well be exact through a sight
/// whatever the feet do; the person holding it is not. Walking shakes the aim,
/// through a scope most of all; it settles a moment after stopping; from the
/// hip nobody hits much far off. So the ones who know stop for a long shot and
/// have the gun up first, and the ones who do not run and miss.
/// </summary>
public sealed partial class World
{
    private SteadinessTuning SteadyT => _tuning.Individuality.Steadiness;
    private bool SteadyOn => IndividualityOn && SteadyT.Enabled;

    /// <summary>With its long gun in hand: a scope.</summary>
    private static bool Scoped(Agent a) => a.Gear is { Kit.Role: KitRole.Marksman } && !a.UsingSidearm;

    /// <summary>One step of the hands on foot in a fight: how unsteady they are now (radians), and where that has the aim.</summary>
    private void StepSteadiness(Agent a, ref EntityRecord me)
    {
        ref SteadyState s = ref a.Steady;
        float dt = (float)(_now - s.At);
        bool fresh = dt > 1f || dt < 0;
        s.At = _now;
        bool scoped = Scoped(a), up = _bitAim == 0 || (me.Flags & EntityFlags.Aiming) != 0;
        if (!up || fresh)
            s.UpSince = up ? _now : 0;
        else if (s.UpSince <= 0)
            s.UpSince = _now;
        float raised = up ? Math.Clamp((float)(_now - s.UpSince) / SteadyT.RaiseS, 0f, 1f) : 0f;
        float pace = Math.Clamp(MathF.Sqrt(me.Vx * me.Vx + me.Vy * me.Vy) / SteadyT.RunMS, 0f, 1.3f);
        float still = MathF.Max(0f, 1f - 2f * pace);
        float low = (me.Flags & EntityFlags.Prone) != 0 ? 0.55f : (me.Flags & EntityFlags.Crouched) != 0 ? 0.8f : 1f;
        float hip = (scoped ? SteadyT.HipScopedRad : SteadyT.HipRad) + SteadyT.HipMoveRad * pace;
        float sight = (scoped ? SteadyT.MoveScopedRad : SteadyT.MoveRad) * pace;
        float want = (hip + (sight - hip) * raised) * (1f + (low - 1f) * still) * Math.Clamp(1.2f - 0.3f * a.P.Skill, 0.45f, 1.9f);
        if (fresh)
        {
            s.Rad = want;
            s.Sway = new Vector2(FlowGaussian(a), FlowGaussian(a));
            return;
        }
        // Shaken at once, steady again only after a moment: longer for a scope and for unsure hands.
        float tau = want > s.Rad ? 0.08f : Math.Clamp(0.32f - 0.08f * a.P.Skill, 0.12f, 0.55f) * (scoped ? 1.4f : 1f);
        s.Rad += (want - s.Rad) * (1f - MathF.Exp(-dt / tau));
        float keep = MathF.Exp(-dt / 0.28f);
        s.Sway = s.Sway * keep + new Vector2(FlowGaussian(a), FlowGaussian(a)) * MathF.Sqrt(1f - keep * keep);
    }

    /// <summary>The share of its standing misjudgement that counts now: less with the feet planted and the gun up.</summary>
    private float BiasShare(Agent a) => !SteadyOn ? 1f : SteadyT.StillBias + SteadyT.MoveBias * Math.Clamp(a.Steady.Rad / SteadyT.MoveRad, 0f, 1f);

    /// <summary>Whether it knows better than to pull now: a long shot waits for the gun to be up and, through a scope, for the feet to stop. The hasty do not wait.</summary>
    private bool WaitsForSteady(Agent a, float distance)
    {
        if (!SteadyOn || _bitAim == 0 || distance < SteadyT.LongM || a.Ammo <= 0)
            return false;
        bool scoped = Scoped(a);
        float patience = 0.55f * a.P.BurstDiscipline + 0.25f * a.P.Discipline + 0.12f * a.P.Skill + 0.2f;
        // Its own line: the same player is hasty all night, a little more or less so by the life.
        if (patience < PersonaHash.Float(a.P.Seed, "steady_wait", 0.1f, scoped ? 0.35f : 0.55f, a.Lives))
            return false;
        bool ready = a.Steady.UpSince > 0 && _now - a.Steady.UpSince >= SteadyT.RaiseS;
        return !ready || scoped && a.Steady.Rad > SteadyT.MoveScopedRad * 0.35f;
    }

    /// <summary>
    /// Whether it stands still for this shot: at someone far enough off, gun up, a burst at a time, with a few steps
    /// between. A marksman nearly always, and longer; others by their discipline; nobody while pushing or shot to pieces.
    /// </summary>
    private bool PlantsFeet(Agent a, float distance, bool seesShot)
    {
        if (!SteadyOn || distance < (Scoped(a) ? SteadyT.LongM * 0.7f : SteadyT.PlantM * PersonaHash.Float(a.P.Seed, "plant_from", 0.75f, 1.35f)))
            return false;
        ref SteadyState s = ref a.Steady;
        if (_now < s.PlantUntil)
            return true;
        if (!seesShot || _now < s.NextPlantAt)
            return false;
        bool scoped = Scoped(a);
        float chance = scoped ? 0.92f : Math.Clamp(0.25f + 0.45f * a.P.Discipline + 0.12f * a.P.Skill - 0.25f * MathF.Max(0f, a.P.Boldness), 0.08f, 0.85f);
        if (_now - a.LastAttackedAt < 0.8)
            chance *= 0.35f + 0.5f * a.P.Nerve; // under fire most keep moving
        if (IndivFloat(a) >= chance)
        {
            s.NextPlantAt = _now + IndivRange(a, 0.6f, 1.4f);
            return false;
        }
        s.PlantUntil = _now + (scoped ? IndivRange(a, 1.4f, 3f) : IndivRange(a, 0.7f, 1.6f));
        s.NextPlantAt = s.PlantUntil + IndivRange(a, 0.4f, 1.3f);
        Stats.Plants++;
        return true;
    }
}

/// <summary>The hands' state in a fight (World.Steady.cs).</summary>
internal struct SteadyState
{
    public double At, UpSince, PlantUntil, NextPlantAt;
    public float Rad;
    public Vector2 Sway;
}
