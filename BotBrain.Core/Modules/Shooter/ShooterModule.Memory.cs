using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Memory and adaptation within a match (
/// the "no moods or habits over time" second half). A player's later
/// lives differ from its first, in the direction its temperament sets:
///
/// <list type="number">
/// <item><b>Death spots</b> — it remembers where it died (the last ~5 places,
/// three minutes of memory). At roam and camp scoring a point near a
/// remembered death gets a bold bot (Boldness &gt; 0) a mild bonus — it goes
/// back to contest its ground, stacking additively with, and much smaller
/// than, the existing revenge hunt — and a timid bot a penalty that fades
/// with the memory. Sized so a timid bot's avoidance shows in its picks
/// without ever making a region unreachable (the factor is capped at
/// ×0.6 / ×1.3).</item>
/// <item><b>Habits form</b> — a spot that went well is kept (~4 places) with
/// a strength that rises on success and fades over ~5 minutes, and biases
/// the same point weights the way <c>favourite_spot</c> does — but earned in
/// this match, on top of the persona's habits. A "went well" is a kill the
/// bot earned (the spot it fought from and won at; the plan's literal
/// reading — the victim falling within ~10 m of a point the bot had chosen —
/// fired twice in a 600 s wild match, because by the time a fight starts the
/// bot's roam target has moved on), or a camp that survived a fight there.
/// The pull reaches 15 m around the spot, one success ×1.9, capped at ×2.4
/// so a fixed favourite (×6) still beats it. This is the "later lives
/// differ" engine: the first life has no good places; by the third it has
/// two or three.</item>
/// <item><b>Repeated mistakes, generalised</b> — beyond the camp-death
/// avoidance that already existed, (a) dying or being heavily suppressed
/// while crossing OPEN ground detours that place for ~90 s (a death-note
/// flagged <c>open</c>, a stronger timid penalty), and (b) being caught
/// reloading outside cover and hit during it makes the bot top its magazine
/// up a little earlier for the next two minutes (a higher top-up threshold,
/// scaled by Discipline).</item>
/// </list>
///
/// <para>The nemesis half of the plan is deliberately deferred to the
/// later relationship web and is not built here. No new recording block: the
/// effects are measured from the existing roam/camp/goal/hunt blocks and
/// positions. Everything is event-driven — deaths, kills, camp ends,
/// suppression, hits during a reload — with per-note timestamps for decay;
/// nothing scans per tick. Persona is never written. Fixed-size per-agent
/// lists (5 death notes, 4 good notes), all of which survive
/// <c>ResetForSpawn</c> on purpose: they are the player's memory of the
/// match, not one life's. Sizes marked [guess].</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>
    /// A camp given up unburned (ShooterModule.Camping.cs <c>EndCamp</c>) where a
    /// fight happened recently: the spot went well — the bot was shot at
    /// there and walked away. Called before the spot is cleared.
    /// </summary>
    internal void RememberGoodCamp(Agent a, bool burned)
    {
        if (burned || a.Camping.Spot < 0 || !a.Camping.There || _now - a.Combat.ShotAtAt > GoodCampFightWindow)
            return;
        // A camper that died on its way back is not a survivor.
        if ((_entities[a.EntityIndex].Flags & EntityFlags.Alive) == 0)
            return;
        if (!EnsureCampPoints())
            return;
        Mind.AddGoodNote(a, Ctx.CampPoints![a.Camping.Spot].Position);
    }

    /// <summary>Survived a fight at the camp this long ago, and it counts as one that went well, seconds [guess].</summary>
    internal float GoodCampFightWindow => Ctx.ByLife(90f);
    /// <summary>Rounds added to the top-up threshold: two, and two more at the top of Discipline [guess].</summary>
    internal const float ReloadWaryBonus = 2f;
    /// <summary>Being this rattled counts as heavily suppressed (the model tops out at 10, pins from 4), metres per shot aside.</summary>
    internal const float OpenMistakeSuppression = 8f;
}
