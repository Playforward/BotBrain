using System.Numerics;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    public bool FeelingsOn => IndividualityOn && FeelT.Enabled;

    /// <summary>How strongly a persona takes things, and what its anger does to it.</summary>
    internal readonly record struct Temperament(float Anger, float Fear, float Pride, float FadeS, float AngerLean);

    /// <summary>
    /// Temperament from the persona: hot-headed ones anger, nervy ones scare,
    /// bold ones swell with a kill; the composed get over it sooner. Which way
    /// anger pushes follows the split the tilt uses: a low-Composure player
    /// charges, a composed one goes cold and gives less.
    /// </summary>
    internal static Temperament TemperamentOf(Persona p)
    {
        float Own(string name) => MathF.Exp(PersonaHash.Float(p.Seed, name, -0.5f, 0.5f));
        return new Temperament(
            Math.Clamp((0.9f - 0.4f * p.Composure + 0.8f * (p.Aggression - 0.55f)) * Own("feel_anger"), 0.15f, 2f),
            Math.Clamp((0.25f + 1.4f * (1f - p.Nerve) - 0.15f * p.Boldness) * Own("feel_fear"), 0.1f, 2f),
            Math.Clamp((0.9f + 0.3f * p.Boldness) * Own("feel_pride"), 0.2f, 2f),
            PersonaHash.Float(p.Seed, "feel_fade", 18f, 50f) * MathF.Exp(-0.25f * Math.Clamp(p.Composure, -1.5f, 1.5f)),
            p.Composure < 0 ? 1f : -0.35f);
    }

    /// <summary>Fades what it felt since it was last looked at.</summary>
    private void FadeFeelings(Agent a)
    {
        if (a.Felt.Temper.FadeS <= 0)
            a.Felt.Temper = TemperOf(a);
        float dt = (float)(_now - a.Felt.At);
        a.Felt.At = _now;
        if (dt <= 0)
            return;
        float keep = MathF.Pow(0.5f, dt / a.Felt.Temper.FadeS);
        a.Felt.Anger *= keep;
        a.Felt.Fear *= keep;
        a.Felt.Pride *= keep;
    }

    /// <summary>Something happened: the amounts are before temperament (negative ones, relief, are taken as they are).</summary>
    public void Feel(Agent a, string cause, float anger = 0, float fear = 0, float pride = 0)
    {
        if (!FeelingsOn)
            return;
        FadeFeelings(a);
        static float Add(float level, float amount, float gain) =>
            Math.Clamp(level + (amount > 0 ? amount * gain * (1f - 0.5f * level) : amount), 0f, 1f);
        a.Felt.Anger = Add(a.Felt.Anger, anger, a.Felt.Temper.Anger);
        a.Felt.Fear = Add(a.Felt.Fear, fear, a.Felt.Temper.Fear);
        a.Felt.Pride = Add(a.Felt.Pride, pride, a.Felt.Temper.Pride);
        SettleFeltShift(a, cause);
        if (EmotionsOn)
            SettleMood(a, cause); // EmotionEngine.cs
    }

    internal void FeelForTest(Agent a, float anger = 0, float fear = 0, float pride = 0) => Feel(a, "test", anger, fear, pride);

    /// <summary>Which way it is being pushed right now: above 0 forward, below 0 back, about -1 to 1.</summary>
    internal float FeltDrive(Agent a) => !FeelingsOn ? 0f
        : Math.Clamp(a.Felt.Anger * a.Felt.Temper.AngerLean + 0.8f * a.Felt.Pride - 1.1f * a.Felt.Fear, -1f, 1f);

    /// <summary>
    /// The step a strong feeling moves it by: taken at
    /// <see cref="FeelingsTuning.ShiftAt"/>, kept until the push has faded to
    /// <see cref="FeelingsTuning.ShiftEndAt"/>, so it does not flicker.
    /// </summary>
    private void SettleFeltShift(Agent a, string cause)
    {
        float drive = FeltDrive(a);
        int shift = a.Felt.Shift;
        if (drive >= FeelT.ShiftAt)
            shift = 1;
        else if (drive <= -FeelT.ShiftAt)
            shift = -1;
        else if (shift != 0 && drive * shift < FeelT.ShiftEndAt)
            shift = 0;
        if (shift == a.Felt.Shift)
            return;
        a.Felt.Shift = shift;
        a.Objectives.BackHold = false;
        a.Objectives.HasPost = false;
        a.NeedsDecision = true;
        if (shift > 0)
            Stats.FeltForward++;
        else if (shift < 0)
            Stats.FeltBack++;
        RecordIndividual(a, "feeling", shift > 0 ? "pushes" : shift < 0 ? "shrinks back" : "settled",
            $"{cause} (anger {a.Felt.Anger:F2}, fear {a.Felt.Fear:F2}, pride {a.Felt.Pride:F2})");
    }

    /// <summary>Once a decision: fades, and lets a spent push go.</summary>
    private void FeelingsReview(Agent a)
    {
        if (!FeelingsOn)
            return;
        FadeFeelings(a);
        SettleFeltShift(a, "faded");
        if (EmotionsOn)
            SettleMood(a, "faded");
    }

    /// <summary>How it attacks right now: its own manner (<see cref="MannerOf"/>), one step on or back while a feeling is strong.</summary>
    internal AttackManner MannerNow(Agent a)
    {
        AttackManner own = GoalManner(a, MannerOf(a.P));
        if (a.Felt.Shift == 0 || !FeelingsOn)
            return own;
        return a.Felt.Shift > 0
            ? own == AttackManner.HangBack ? AttackManner.Middle : AttackManner.Rush
            : own == AttackManner.Rush ? AttackManner.Middle : AttackManner.HangBack;
    }

    // ---- What happens to it. ----

    /// <summary>Its own death. Killed again by the same player, or moments after spawning, stings more; those who saw it fall feel it too.</summary>
    public void FeelDeath(Agent a)
    {
        if (!FeelingsOn || a.EntityIndex < 0)
            return;
        bool known = a.Combat.LastAttacker != 0 && _now - a.Combat.LastAttackedAt <= 4;
        float again = known ? EdgeOf(a, a.Combat.LastAttacker, RelationKind.Anger) : 0f;
        float quick = _now - a.Social.SpawnedAt < QuickDeathLife ? 0.12f : 0f;
        Feel(a, "died", anger: 0.2f + quick + 0.3f * again, fear: 0.09f + 0.5f * quick, pride: (EmotionsOn ? -0.8f : -0.6f) * a.Felt.Pride);
        Vector2 at = PositionOf(a.EntityIndex);
        foreach (Agent mate in _agents)
        {
            if (mate == a || !mate.Alive || mate.Team != a.Team || mate.EntityIndex < 0
                || Vector2.DistanceSquared(PositionOf(mate.EntityIndex), at) > FeelT.WitnessM * FeelT.WitnessM)
                continue;
            float friend = EdgeOf(mate, a.EntityId, RelationKind.Friend);
            Feel(mate, "saw a teammate fall", anger: 0.03f + 0.25f * friend, fear: 0.04f);
        }
    }

    public void FeelKill(Agent a, float angerAtThem) =>
        Feel(a, angerAtThem >= 0.6f ? "got them back" : "a kill",
            anger: -((EmotionsOn ? 0.45f : 0.35f) + 0.5f * angerAtThem) * a.Felt.Anger, fear: -0.4f * a.Felt.Fear,
            pride: (EmotionsOn ? 0.36f : 0.27f) + 0.25f * angerAtThem); // three soon after one another are a streak (EmotionEngine.cs)

    /// <summary>Fire close by, in the suppression's own amount.</summary>
    public void FeelFire(Agent a, float amount) =>
        Feel(a, "under fire", fear: 0.07f * amount / MathF.Max(0.1f, _tuning.Combat.SuppressionMax));

    /// <summary>An objective changed hands: the side that lost it stews, the side that took it swells; most of all those who were playing it.</summary>
    public void FeelObjective(int site, int was, int owner)
    {
        if (!FeelingsOn)
            return;
        foreach (Agent a in _agents)
        {
            float mine = a.Objectives.Site == site ? 1f : 0.35f;
            if (a.Team == owner)
                Feel(a, "took an objective", anger: -0.3f * a.Felt.Anger, fear: -0.4f * mine * a.Felt.Fear, pride: 0.3f * mine);
            else if (a.Team == was)
                Feel(a, "lost an objective", anger: 0.25f * mine, pride: -0.5f * mine * a.Felt.Pride);
        }
    }

    // ---- What the skills read. All 1 when nothing is felt. ----

    private float FeelPushMult(Agent a) => FeelingsOn ? MathF.Exp(0.45f * FeltDrive(a)) : 1f;
    private float FeelDuckMult(Agent a) => FeelingsOn ? Math.Clamp(1f + 0.35f * FeltDrive(a), 0.65f, 1.35f) : 1f;
    private float FeelCampMult(Agent a) => FeelingsOn ? MathF.Exp(-0.45f * FeltDrive(a)) : 1f;

    // ---- Tastes: what this player simply likes doing. ----

    /// <summary>
    /// A stable leaning per player and kind of thing to do, drawn from the
    /// persona seed: two players of one archetype weigh the same choice
    /// differently, every time. Centred on 1.
    /// </summary>
    internal float Taste(Agent a, string what, float spread, int index = 0) => !FeelingsOn ? 1f
        : MathF.Exp(spread * (PersonaHash.Float(a.P.Seed, what, -1f, 1f, index) + PersonaHash.Float(a.P.Seed, what, -1f, 1f, index + 4096)));

    // ---- Its own business: a while off the objective, by its own lights. ----

    /// <summary>
    /// How likely this player is to wander off when nothing presses, 0 to
    /// about 0.8: loners, flankers and those here for fun often, those who
    /// play for the team hardly ever.
    /// </summary>
    internal float Independence(Agent a)
    {
        float own = a.P.Archetype switch
        {
            PlayArchetype.Flanker => 0.4f,
            PlayArchetype.Casual or PlayArchetype.Menace => 0.32f,
            PlayArchetype.Wildcard or PlayArchetype.Duelist => 0.22f,
            PlayArchetype.Rusher => 0.05f,
            PlayArchetype.Camper or PlayArchetype.Gearhead => 0.05f,
            _ => -0.1f,
        };
        own += a.Wants.JobOnly ? 0f : a.Wants.Motive switch
        {
            MatchMotivation.JustVibing => 0.25f,
            MatchMotivation.LostNewbie => 0.2f,
            MatchMotivation.GrudgeHunter => 0.1f,
            MatchMotivation.PlayToWin => -0.15f,
            _ => 0f,
        };
        own += (a.Social.LoneWolf ? 0.3f : 0f) + (a.Social.Mood == Mood.Bored ? 0.25f : 0f) + (a.P.Cast == CastKind.Holder ? -0.4f : 0f)
            + 0.3f * (0.5f - a.P.Obedience) + PersonaHash.Float(a.P.Seed, "independence", -0.12f, 0.12f);
        return Math.Clamp(own, 0f, 0.8f);
    }

    /// <summary>Its pace on that walk: half way to its own roaming pace, quicker when it is up for it, slower when it is not.</summary>
    internal float OwnWalkPace(Agent a) =>
        Math.Clamp(0.5f + 0.5f * a.P.SpeedMult + a.Nav.PaceDrift + 0.08f * FeltDrive(a),
            a.Objectives.Role == Role.Attacker ? MathF.Max(0.9f, FeelT.OwnWalkSlowest) : FeelT.OwnWalkSlowest, 1f);

    /// <summary>
    /// Its line on that walk: a lean to its own side of the shared way, so a
    /// team spreads over the ground instead of walking one another's
    /// footsteps, plus its wander and, for those with the habits, the walls
    /// and the weave. Never off the floor.
    /// </summary>
    internal Vector2 OwnWalkLine(Agent a, Vector2 position, float z, Vector2 direction)
    {
        Vector2 right = new(direction.Y, -direction.X);
        float side = PersonaHash.Float(a.P.Seed, "walk_side", -1f, 1f, a.Spawn.Lives);
        Vector2 lean = right * side * (a.Way.Points.Count > 0 ? 0.4f : 1f) * FeelT.OwnWalkLean + 0.7f * a.Nav.WanderVec;
        if (_now >= a.Felt.OwnWanderAt)
        {
            a.Felt.OwnWanderAt = _now + IndivRange(a, 1.5f, 4f);
            a.Nav.WanderVec += new Vector2(IndivRange(a, -1f, 1f), IndivRange(a, -1f, 1f)) * a.P.Wander * 0.8f;
            float length = a.Nav.WanderVec.Length();
            if (length > a.P.Wander)
                a.Nav.WanderVec *= a.P.Wander / length;
        }
        bool hugs = a.P.Has("wall_hugger"), weaves = a.P.Has("zigzag_open");
        if ((hugs || weaves) && _now >= a.Quirk.WanderSampleAt)
        {
            a.Quirk.WanderSampleAt = _now + a.P.RepathTau;
            SampleSides(a, position, z, direction);
        }
        if (hugs && a.Quirk.WallSide != 0)
            lean += right * a.Quirk.WallSide * MathF.Min(0.4f, 2.5f * a.P.Wander);
        if (weaves && a.Quirk.ZigOpen)
        {
            a.Quirk.ZigPhase = (a.Quirk.ZigPhase + 2 * MathF.PI * Ctx.TickDt / PersonaHash.Float(a.P.Seed, "quirk_peek_period", 2f, 3.5f)) % (2 * MathF.PI);
            lean += right * MathF.Sin(a.Quirk.ZigPhase) * PersonaHash.Float(a.P.Seed, "quirk_peek_reach", 9f, 16f) / 18f;
        }
        Vector2 own = Vector2.Normalize(direction + lean);
        return Nav.MapOnFloor(new Vector3(position + own * 2f, z)) ? own : direction;
    }

    /// <summary>A stop to look about on that walk, as often and as long as it rests elsewhere: drawn with the glances.</summary>
    public void MaybeStopOnTheWay(Agent a)
    {
        if (a.Nav.PauseTravelled < 30f || Ctx.IndivFloat(a) >= FeelT.OwnWalkStopShare * a.P.RestRate * (0.5f + a.P.ScanHabit) * MoodPauseMult(a))
            return;
        a.Nav.RoamPauseUntil = _now + Math.Clamp(a.P.RestLength * MoodRestMult(a) * IndivRange(a, 0.5f, 1.5f), 0.4f, 3f);
        a.Nav.PauseTravelled = 0;
        Stats.OwnWalkStops++;
    }
}
