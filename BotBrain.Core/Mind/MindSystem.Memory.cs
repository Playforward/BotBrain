using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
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
    private float DeathSpotLife => Ctx.ByMatch(180f);
    /// <summary>How fast the memory fades inside its life, seconds (an exp time constant; e⁻³ by expiry).</summary>
    private float DeathSpotFade => Ctx.ByMatch(60f);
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
    private float GoodSpotLife => Ctx.ByMatch(300f);
    /// <summary>How fast a good place's pull fades inside its life, seconds.</summary>
    private float GoodSpotFade => Ctx.ByMatch(120f);
    /// <summary>The pull of one success at full strength; three successes (the cap) reach <see cref="GoodSpotCeil"/> fresh [guess: raised from the plan's ×1.8 cap — the reach stays at 15 m, so the pull lands on few picks and must be felt when it lands; still well under favourite_spot's ×6].</summary>
    private const float GoodSpotStep = 0.9f, GoodSpotCeil = 2.4f, GoodSpotStrengthMax = 3f;

    // ---- Caught reloading in the open. [guess sizes: ~2 minutes, +2–4 rounds.] ----
    /// <summary>A hit this long after a reload intent began counts as a hit during it, seconds.</summary>
    private const double ReloadDuringSeconds = 2.5;
    /// <summary>How long the lesson lasts, seconds (~2 minutes).</summary>
    private double ReloadWarySeconds => Ctx.ByLife(120);

    /// <summary>Two remembered places this close are the same place, metres.</summary>
    private float NoteMerge => Scaled(12f);
    /// <summary>Crossing means moving: this fast, m/s.</summary>
    private const float CrossingSpeed = 2f;

    /// <summary>
    /// A death (ShooterModule.Roaming.cs <c>OnAgentDied</c>): the place joins the
    /// death list, flagged when the bot was crossing open ground when it
    /// happened — the open crossings are the ones a timid route detours
    /// harder (the plan's mistake (a)).
    /// </summary>
    public void RememberDeath(Agent a)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 at = new(me.X, me.Y);
        bool open = me.Vx * me.Vx + me.Vy * me.Vy > CrossingSpeed * CrossingSpeed
            && OpenGroundAt(at, me.Z, new Vector2(me.Vx, me.Vy), a.Team);
        if (EpisodesOn)
            RememberHere(a, open ? -1.3f : -1f, deaths: 1);
        else
            AddDeathNote(a, new PlaceNote { Position = at, At = _now, Open = open, Life = DeathSpotLife });
    }

    /// <summary>
    /// A kill the bot earned (PerceptionSystem.Looking.cs <c>OnKill</c>): the spot
    /// it fought from and won at went well, and that is where a player goes
    /// back to. (The plan's literal reading — the victim falling
    /// within reach of a point the bot had *chosen* — measured 2 fires in a
    /// 600 s wild match: by the time a fight starts, the bot's roam target
    /// has usually moved on. The killer's own position is the chosen spot in
    /// every sense that matters; marked here so the deviation is visible.)
    /// </summary>
    public void RememberGoodKill(Agent a)
    {
        if (!Nav.EnsureRoamFields())
            return;
        if (EpisodesOn)
            RememberHere(a, 1f, kills: 1);
        else
            AddGoodNote(a, PositionOf(a.EntityIndex));
    }

    /// <summary>
    /// Heavily suppressed while crossing open ground (ShooterModule.Suppression.cs
    /// <c>AddSuppression</c>): not a death, but the same mistake — the place
    /// joins the death list as an open note with the shorter life, so the
    /// route detours it for a while even though the bot lived.
    /// </summary>
    public void RememberOpenMistake(Agent a)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 at = new(me.X, me.Y);
        if (me.Vx * me.Vx + me.Vy * me.Vy < CrossingSpeed * CrossingSpeed
            || !OpenGroundAt(at, me.Z, new Vector2(me.Vx, me.Vy), a.Team))
            return;
        if (EpisodesOn)
            RememberHere(a, -0.5f);
        else
            AddDeathNote(a, new PlaceNote { Position = at, At = _now, Open = true, Life = DeathSpotLife / 2f });
    }

    /// <summary>
    /// Caught reloading outside cover and hit during it (PerceptionSystem.Looking.cs
    /// <c>OnDamage</c>): for the next two minutes the bot tops up a little
    /// earlier (<see cref="ShooterModule.TopUpRounds"/> in ShooterModule.Skills.cs reads
    /// <c>ReloadWaryUntil</c>).
    /// </summary>
    public void RememberReloadMistake(Agent a)
    {
        if (_now - a.Social.ReloadIntentAt > ReloadDuringSeconds || a.Combat.HasCover || a.Objectives.Interacting)
            return;
        a.Social.ReloadWaryUntil = _now + ReloadWarySeconds;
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
        if (EpisodesOn)
            return EpisodeFactor(a, at);
        if (a.Social.DeathNoteCount == 0 && a.Social.GoodNoteCount == 0)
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
        for (int i = 0; i < a.Social.DeathNoteCount; i++)
        {
            ref PlaceNote note = ref a.Social.DeathNotes[i];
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
        if (a.Social.GoodNoteCount > 0)
        {
            reach2 = GoodSpotReach * GoodSpotReach;
            for (int i = 0; i < a.Social.GoodNoteCount; i++)
            {
                ref PlaceNote note = ref a.Social.GoodNotes[i];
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
        for (int i = 0; i < a.Social.DeathNoteCount; i++)
        {
            ref PlaceNote held = ref a.Social.DeathNotes[i];
            if (Vector2.DistanceSquared(held.Position, note.Position) > NoteMerge * NoteMerge)
                continue;
            // Same place: one memory, refreshed, keeping whichever flag and life is the stronger.
            held.Position = Vector2.Lerp(held.Position, note.Position, 0.3f);
            held.Open |= note.Open;
            held.Life = MathF.Max(held.Life, note.Life);
            held.At = _now;
            return;
        }
        if (a.Social.DeathNoteCount < MaxDeathNotes)
        {
            a.Social.DeathNotes[a.Social.DeathNoteCount++] = note;
            return;
        }
        int oldest = 0;
        for (int i = 1; i < MaxDeathNotes; i++)
            if (a.Social.DeathNotes[i].At < a.Social.DeathNotes[oldest].At)
                oldest = i;
        a.Social.DeathNotes[oldest] = note;
    }

    public void AddGoodNote(Agent a, Vector2 at)
    {
        if (EpisodesOn)
        {
            RememberSpot(a, new Vector3(at, _entities[a.EntityIndex].Z), 1f); // it held out there
            return;
        }
        for (int i = 0; i < a.Social.GoodNoteCount; i++)
        {
            ref PlaceNote held = ref a.Social.GoodNotes[i];
            if (Vector2.DistanceSquared(held.Position, at) > NoteMerge * NoteMerge)
                continue;
            held.Strength = MathF.Min(held.Strength + 1f, GoodSpotStrengthMax);
            held.At = _now;
            return;
        }
        PlaceNote note = new() { Position = at, At = _now, Strength = 1f, Life = GoodSpotLife };
        if (a.Social.GoodNoteCount < MaxGoodNotes)
        {
            a.Social.GoodNotes[a.Social.GoodNoteCount++] = note;
            return;
        }
        int worst = 0;
        for (int i = 1; i < MaxGoodNotes; i++)
        {
            ref PlaceNote held = ref a.Social.GoodNotes[i];
            ref PlaceNote w = ref a.Social.GoodNotes[worst];
            if (held.Strength < w.Strength || (held.Strength == w.Strength && held.At < w.At))
                worst = i;
        }
        a.Social.GoodNotes[worst] = note;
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
        return Nav.MapStandable(new Vector3(at + right * 4f, z), team: team)
            && Nav.MapStandable(new Vector3(at - right * 4f, z), team: team)
            && Nav.MapStandable(new Vector3(at + right * 8f, z), team: team)
            && Nav.MapStandable(new Vector3(at - right * 8f, z), team: team);
    }
}
