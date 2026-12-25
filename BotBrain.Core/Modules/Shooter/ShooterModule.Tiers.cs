using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// What skill changes besides the hands (V2-E, part 2; <c>individuality.skill_tier_habits</c>): a newcomer walks slowly, stops at blind
/// corners, sprays when surprised and stays by the others (<see cref="MindFrame.Newcomer"/>); those who rush finish it once they are
/// close; and nobody shoots well on the run, however good. All sizes [guess].
/// </summary>
internal sealed partial class ShooterModule
{
    private bool TiersOn => IndividualityOn && _tuning.Individuality.SkillTierHabits;

    /// <summary>One who rushes and has got there: no more looking for an angle, no stepping back.</summary>
    private bool CommitsClose(Agent a, float distance) =>
        TiersOn && a.Mind.Rushes && a.Ammo > 0 && distance < Ctx.ByGun(a, 15f) && a.Gear?.Kit.Role != KitRole.Marksman;

    /// <summary>Whether it is at them now and stays at them, unless it is shot to pieces.</summary>
    private bool SeesItThrough(Agent a, float nearest) =>
        CommitsClose(a, nearest) && (_entities[a.EntityIndex].Health is 255 or >= 64);

    /// <summary>A newcomer's walk: slow, and hardly ever a sprint. Not when it is called in, catching up, or going along with a friend.</summary>
    private void NewcomerPace(Agent a, bool hurried)
    {
        if (!TiersOn || !a.Mind.Newcomer || hurried || a.Mind.CompanyLead is not null || a.Intent.Speed <= 0
            || a.Goal is not (Goal.Roam or Goal.Hunt or Goal.GoZone or Goal.Objective or Goal.Camp or Goal.Investigate)) // it runs to somebody who is down like everybody
            return;
        a.Intent.Speed = MathF.Min(a.Intent.Speed, Math.Clamp(a.Mind.Own("newcomer_pace", 0.55f, 0.72f) + a.Nav.PaceDrift, 0.45f, 0.8f));
        if (_now - a.Combat.LastAttackedAt > 3)
            a.Intent.Sprint = false; // shot at, it does run
        Stats.NewcomerTicks++;
    }

    /// <summary>
    /// How much sooner than others it goes to help: whoever shoots badly can still pick somebody up, and mostly knows it. Not the few
    /// who only think of themselves.
    /// </summary>
    private float HelpsSooner(Agent a) => TiersOn && a.Mind.Skill <= -0.5f ? 1f + 1.2f * a.Mind.TeamFocus : 1f;

    /// <summary>
    /// How much more the feet shake the aim on the move than they did, for everybody alike. In proportion, and no least amount: with one, good
    /// hands shook like poor ones and won 66% of duels instead of 79% (sims/v2e-2026-12-24).
    /// </summary>
    private const float MovingSwayMore = 1.8f;
    /// <summary>The share of a full run from which it counts as moving.</summary>
    private const float MovingFrom = 0.4f;

    private float HandsOnTheMove(float hands, float pace) =>
        TiersOn && pace > MovingFrom ? hands * MovingSwayMore : hands;
}
