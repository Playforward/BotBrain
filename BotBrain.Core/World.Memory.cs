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
public sealed partial class World
{
    /// <summary>One remembered place, and how fresh and strong it is.</summary>
    internal struct PlaceNote
    {
        public Vector2 Position;
        /// <summary>When it was last earned: the note fades from here and expires a <see cref="Life"/> later.</summary>
        public double At;
        /// <summary>How many times the place went well (good notes only), capped.</summary>
        public float Strength;
        /// <summary>Death and mistake notes: it happened in the open, crossing ground with no cover either side.</summary>
        public bool Open;
        /// <summary>How long the note lives, seconds, from <see cref="At"/>.</summary>
        public float Life;
    }

    // ---- Death spots. [guess sizes: 5 places, ~3 minutes, reach 15 m.] ----
    internal const int MaxDeathNotes = 5;
    /// <summary>A roam or camp point within this distance of a remembered death is the one affected, metres.</summary>
    private float DeathSpotReach => Scaled(15f);
    /// <summary>How long a plain death spot is remembered, seconds (~3 minutes).</summary>
    private float DeathSpotLife => ByMatch(180f);
    /// <summary>How fast the memory fades inside its life, seconds (an exp time constant; e⁻³ by expiry).</summary>
    private float DeathSpotFade => ByMatch(60f);
    /// <summary>The cap on how much the death memories may move a point's weight either way.</summary>
    private const float DeathSpotFloor = 0.6f, DeathSpotCeil = 1.3f;
    /// <summary>How deep a maximally timid bot's avoidance cuts at full strength (the plain, the open-crossing one) [guess].</summary>
    private const float DeathSpotTimidCut = 0.35f, DeathSpotOpenCut = 0.5f;
    /// <summary>How big a maximally bold bot's contest bonus is at full strength [guess] — well under the revenge hunt's pull.</summary>
    private const float DeathSpotBoldBonus = 0.3f;

    // ---- Good places (habits that form). [guess sizes: 4 places, ~5 minutes, ×2.4 cap.] ----
    internal const int MaxGoodNotes = 4;
    /// <summary>A kill earned at a point makes points within this of the spot pull, metres [guess: the plan's ~10; at 20 the pull smears over every point around the spot, at 15 it lands on the spot's own point].</summary>
    private float GoodSpotReach => Scaled(15f);
    /// <summary>How long a good place is remembered, seconds (~5 minutes).</summary>
    private float GoodSpotLife => ByMatch(300f);
    /// <summary>How fast a good place's pull fades inside its life, seconds.</summary>
    private float GoodSpotFade => ByMatch(120f);
    /// <summary>The pull of one success at full strength; three successes (the cap) reach <see cref="GoodSpotCeil"/> fresh [guess: raised from the plan's ×1.8 cap — the reach stays at 15 m, so the pull lands on few picks and must be felt when it lands; still well under favourite_spot's ×6].</summary>
    private const float GoodSpotStep = 0.9f, GoodSpotCeil = 2.4f, GoodSpotStrengthMax = 3f;
    /// <summary>Survived a fight at the camp this long ago, and it counts as one that went well, seconds [guess].</summary>
    private float GoodCampFightWindow => ByLife(90f);

    // ---- Caught reloading in the open. [guess sizes: ~2 minutes, +2–4 rounds.] ----
    /// <summary>A hit this long after a reload intent began counts as a hit during it, seconds.</summary>
    private const double ReloadDuringSeconds = 2.5;
    /// <summary>How long the lesson lasts, seconds (~2 minutes).</summary>
    private double ReloadWarySeconds => ByLife(120);
    /// <summary>Rounds added to the top-up threshold: two, and two more at the top of Discipline [guess].</summary>
    private const float ReloadWaryBonus = 2f;

    /// <summary>Two remembered places this close are the same place, metres.</summary>
    private float NoteMerge => Scaled(12f);
    /// <summary>Being this rattled counts as heavily suppressed (the model tops out at 10, pins from 4), metres per shot aside.</summary>
    private const float OpenMistakeSuppression = 8f;
    /// <summary>Crossing means moving: this fast, m/s.</summary>
    private const float CrossingSpeed = 2f;

    /// <summary>
    /// A death (World.Roaming.cs <c>OnAgentDied</c>): the place joins the
    /// death list, flagged when the bot was crossing open ground when it
    /// happened — the open crossings are the ones a timid route detours
    /// harder (the plan's mistake (a)).
    /// </summary>
    private void RememberDeath(Agent a)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 at = new(me.X, me.Y);
        bool open = me.Vx * me.Vx + me.Vy * me.Vy > CrossingSpeed * CrossingSpeed
            && OpenGroundAt(at, me.Z, new Vector2(me.Vx, me.Vy), a.Team);
        AddDeathNote(a, new PlaceNote { Position = at, At = _now, Open = open, Life = DeathSpotLife });
    }

    /// <summary>
    /// A kill the bot earned (World.Perception.cs <c>OnKill</c>): the spot
    /// it fought from and won at went well, and that is where a player goes
    /// back to. (The plan's literal reading — the victim falling
    /// within reach of a point the bot had *chosen* — measured 2 fires in a
    /// 600 s wild match: by the time a fight starts, the bot's roam target
    /// has usually moved on. The killer's own position is the chosen spot in
    /// every sense that matters; marked here so the deviation is visible.)
    /// </summary>
    private void RememberGoodKill(Agent a)
    {
        if (!EnsureRoamFields())
            return;
        AddGoodNote(a, PositionOf(a.EntityIndex));
    }

    /// <summary>
    /// A camp given up unburned (World.Camping.cs <c>EndCamp</c>) where a
    /// fight happened recently: the spot went well — the bot was shot at
    /// there and walked away. Called before the spot is cleared.
    /// </summary>
    private void RememberGoodCamp(Agent a, bool burned)
    {
        if (burned || a.CampSpot < 0 || !a.AtCamp || _now - a.ShotAtAt > GoodCampFightWindow)
            return;
        // A camper that died on its way back is not a survivor.
        if ((_entities[a.EntityIndex].Flags & EntityFlags.Alive) == 0)
            return;
        if (!EnsureCampPoints())
            return;
        AddGoodNote(a, _campPoints![a.CampSpot].Position);
    }

    /// <summary>
    /// Heavily suppressed while crossing open ground (World.Suppression.cs
    /// <c>AddSuppression</c>): not a death, but the same mistake — the place
    /// joins the death list as an open note with the shorter life, so the
    /// route detours it for a while even though the bot lived.
    /// </summary>
    private void RememberOpenMistake(Agent a)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 at = new(me.X, me.Y);
        if (me.Vx * me.Vx + me.Vy * me.Vy < CrossingSpeed * CrossingSpeed
            || !OpenGroundAt(at, me.Z, new Vector2(me.Vx, me.Vy), a.Team))
            return;
        AddDeathNote(a, new PlaceNote { Position = at, At = _now, Open = true, Life = DeathSpotLife / 2f });
    }

    /// <summary>
    /// Caught reloading outside cover and hit during it (World.Perception.cs
    /// <c>OnDamage</c>): for the next two minutes the bot tops up a little
    /// earlier (<see cref="TopUpRounds"/> in World.Skills.cs reads
    /// <c>ReloadWaryUntil</c>).
    /// </summary>
    private void RememberReloadMistake(Agent a)
    {
        if (_now - a.ReloadIntentAt > ReloadDuringSeconds || a.HasCover || a.Interacting)
            return;
        a.ReloadWaryUntil = _now + ReloadWarySeconds;
    }

    /// <summary>
    /// The weight a remembered place puts on a roam or camp point, applied
    /// multiplicatively in the point's weight: a timid bot's avoidance and a
    /// bold bot's contest of its death spots, and the pull of its earned
    /// good places, each fading with age, each capped. Internal for the
    /// rusher-exemption test (a rusher re-takes its death route; a timid bot does
    /// not).
    /// </summary>
    internal float MemoryFactor(Agent a, Vector2 at)
    {
        if (a.DeathNoteCount == 0 && a.GoodNoteCount == 0)
            return 1f;
        float death = 1f, good = 1f;
        float reach2 = DeathSpotReach * DeathSpotReach;
        float timid = Math.Clamp(-a.P.Boldness, 0f, 1.5f) / 1.5f;
        // 2026-11-24: the death-spot memory is persona-scaled, and the
        // rusher (high Rush and bold — MannerOf) is exempt outright: the
        // route it died on is the route it re-takes, death after death (the
        // plan's "both right and dumb"; stubbornness may become a
        // full trait later). The timid penalty stands for everyone else.
        if (MannerNow(a) == AttackManner.Rush)
            timid = 0f;
        float bold = Math.Clamp(a.P.Boldness, 0f, 1.5f) / 1.5f;
        for (int i = 0; i < a.DeathNoteCount; i++)
        {
            ref PlaceNote note = ref a.DeathNotes[i];
            double age = _now - note.At;
            if (age < 0 || age >= note.Life
                || Vector2.DistanceSquared(note.Position, at) > reach2)
                continue;
            float fade = MathF.Exp((float)(-age / DeathSpotFade));
            if (timid > 0)
                death *= 1f - (note.Open ? DeathSpotOpenCut : DeathSpotTimidCut) * timid * fade;
            if (bold > 0)
                death *= 1f + DeathSpotBoldBonus * bold * fade;
        }
        death = Math.Clamp(death, DeathSpotFloor, DeathSpotCeil);
        if (a.GoodNoteCount > 0)
        {
            reach2 = GoodSpotReach * GoodSpotReach;
            for (int i = 0; i < a.GoodNoteCount; i++)
            {
                ref PlaceNote note = ref a.GoodNotes[i];
                double age = _now - note.At;
                if (age < 0 || age >= note.Life
                    || Vector2.DistanceSquared(note.Position, at) > reach2)
                    continue;
                float fade = MathF.Exp((float)(-age / GoodSpotFade));
                good *= 1f + GoodSpotStep * MathF.Min(note.Strength, GoodSpotStrengthMax) * fade;
            }
            good = MathF.Min(good, GoodSpotCeil);
        }
        return death * good;
    }

    private void AddDeathNote(Agent a, PlaceNote note)
    {
        for (int i = 0; i < a.DeathNoteCount; i++)
        {
            ref PlaceNote held = ref a.DeathNotes[i];
            if (Vector2.DistanceSquared(held.Position, note.Position) > NoteMerge * NoteMerge)
                continue;
            // Same place: one memory, refreshed, keeping whichever flag and life is the stronger.
            held.Position = Vector2.Lerp(held.Position, note.Position, 0.3f);
            held.Open |= note.Open;
            held.Life = MathF.Max(held.Life, note.Life);
            held.At = _now;
            return;
        }
        if (a.DeathNoteCount < MaxDeathNotes)
        {
            a.DeathNotes[a.DeathNoteCount++] = note;
            return;
        }
        int oldest = 0;
        for (int i = 1; i < MaxDeathNotes; i++)
            if (a.DeathNotes[i].At < a.DeathNotes[oldest].At)
                oldest = i;
        a.DeathNotes[oldest] = note;
    }

    private void AddGoodNote(Agent a, Vector2 at)
    {
        for (int i = 0; i < a.GoodNoteCount; i++)
        {
            ref PlaceNote held = ref a.GoodNotes[i];
            if (Vector2.DistanceSquared(held.Position, at) > NoteMerge * NoteMerge)
                continue;
            held.Strength = MathF.Min(held.Strength + 1f, GoodSpotStrengthMax);
            held.At = _now;
            return;
        }
        PlaceNote note = new() { Position = at, At = _now, Strength = 1f, Life = GoodSpotLife };
        if (a.GoodNoteCount < MaxGoodNotes)
        {
            a.GoodNotes[a.GoodNoteCount++] = note;
            return;
        }
        int worst = 0;
        for (int i = 1; i < MaxGoodNotes; i++)
        {
            ref PlaceNote held = ref a.GoodNotes[i];
            ref PlaceNote w = ref a.GoodNotes[worst];
            if (held.Strength < w.Strength || (held.Strength == w.Strength && held.At < w.At))
                worst = i;
        }
        a.GoodNotes[worst] = note;
    }

    /// <summary>
    /// Whether a place is open ground in the direction of travel: nothing
    /// standable within 4 m to either side and clear at 8 m too — the same
    /// test <c>SampleSides</c> makes for zigzag_open, on the body's own
    /// heading (its velocity if it is moving, else where it faces).
    /// </summary>
    private bool OpenGroundAt(Vector2 at, float z, Vector2 heading, int team)
    {
        heading = heading.LengthSquared() > 0.01f ? Vector2.Normalize(heading)
            : Vector2.UnitX;
        Vector2 right = new(heading.Y, -heading.X);
        return MapStandable(new Vector3(at + right * 4f, z), team: team)
            && MapStandable(new Vector3(at - right * 4f, z), team: team)
            && MapStandable(new Vector3(at + right * 8f, z), team: team)
            && MapStandable(new Vector3(at - right * 8f, z), team: team);
    }
}
