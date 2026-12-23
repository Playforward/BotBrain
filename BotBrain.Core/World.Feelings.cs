using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Feelings: three running levels per bot (anger, fear, pride), each 0 to 1,
/// raised by what happens to it and fading at its own pace. The moods
/// (World.Moods.cs) are the rare, named states two quick deaths or kills
/// bring; these run under them all match, so the same death leaves one bot
/// furious, one shaken and one untouched.
/// <para>What a bot feels depends on its temperament, worked out from its
/// persona (<see cref="Temperament"/>), not on what happened alone. What it
/// does about it: enough of a push or of a fright moves its way of attacking
/// and defending one step (a camper that snaps comes out; a rusher that has
/// had enough hangs back), and its chases, hunts, camps, ducks and pace lean
/// with it. Everything here is [guess] and goes neutral with
/// <c>individuality.feelings.enabled</c> or <c>individuality.enabled</c> off.</para>
/// <para>Draws are keyed hashes only, never SimRng: feelings change nothing
/// in another bot's random stream.</para>
/// </summary>
public sealed partial class World
{
    private FeelingsTuning FeelT => _tuning.Individuality.Feelings;
    private bool FeelingsOn => IndividualityOn && FeelT.Enabled;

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
        if (a.Temper.FadeS <= 0)
            a.Temper = TemperamentOf(a.P);
        float dt = (float)(_now - a.FeltAt);
        a.FeltAt = _now;
        if (dt <= 0)
            return;
        float keep = MathF.Pow(0.5f, dt / a.Temper.FadeS);
        a.Anger *= keep;
        a.Fear *= keep;
        a.Pride *= keep;
    }

    /// <summary>Something happened: the amounts are before temperament (negative ones, relief, are taken as they are).</summary>
    private void Feel(Agent a, string cause, float anger = 0, float fear = 0, float pride = 0)
    {
        if (!FeelingsOn)
            return;
        FadeFeelings(a);
        static float Add(float level, float amount, float gain) =>
            Math.Clamp(level + (amount > 0 ? amount * gain * (1f - 0.5f * level) : amount), 0f, 1f);
        a.Anger = Add(a.Anger, anger, a.Temper.Anger);
        a.Fear = Add(a.Fear, fear, a.Temper.Fear);
        a.Pride = Add(a.Pride, pride, a.Temper.Pride);
        SettleFeltShift(a, cause);
    }

    internal void FeelForTest(Agent a, float anger = 0, float fear = 0, float pride = 0) => Feel(a, "test", anger, fear, pride);

    /// <summary>Which way it is being pushed right now: above 0 forward, below 0 back, about -1 to 1.</summary>
    internal float FeltDrive(Agent a) => !FeelingsOn ? 0f
        : Math.Clamp(a.Anger * a.Temper.AngerLean + 0.8f * a.Pride - 1.1f * a.Fear, -1f, 1f);

    /// <summary>
    /// The step a strong feeling moves it by: taken at
    /// <see cref="FeelingsTuning.ShiftAt"/>, kept until the push has faded to
    /// <see cref="FeelingsTuning.ShiftEndAt"/>, so it does not flicker.
    /// </summary>
    private void SettleFeltShift(Agent a, string cause)
    {
        float drive = FeltDrive(a);
        int shift = a.FeltShift;
        if (drive >= FeelT.ShiftAt)
            shift = 1;
        else if (drive <= -FeelT.ShiftAt)
            shift = -1;
        else if (shift != 0 && drive * shift < FeelT.ShiftEndAt)
            shift = 0;
        if (shift == a.FeltShift)
            return;
        a.FeltShift = shift;
        a.BackHold = false;
        a.HasPost = false;
        a.NeedsDecision = true;
        if (shift > 0)
            Stats.FeltForward++;
        else if (shift < 0)
            Stats.FeltBack++;
        RecordIndividual(a, "feeling", shift > 0 ? "pushes" : shift < 0 ? "shrinks back" : "settled",
            $"{cause} (anger {a.Anger:F2}, fear {a.Fear:F2}, pride {a.Pride:F2})");
    }

    /// <summary>Once a decision: fades, and lets a spent push go.</summary>
    private void FeelingsReview(Agent a)
    {
        if (!FeelingsOn)
            return;
        FadeFeelings(a);
        SettleFeltShift(a, "faded");
    }

    /// <summary>How it attacks right now: its own manner (<see cref="MannerOf"/>), one step on or back while a feeling is strong.</summary>
    internal AttackManner MannerNow(Agent a)
    {
        AttackManner own = GoalManner(a, MannerOf(a.P));
        if (a.FeltShift == 0 || !FeelingsOn)
            return own;
        return a.FeltShift > 0
            ? own == AttackManner.HangBack ? AttackManner.Middle : AttackManner.Rush
            : own == AttackManner.Rush ? AttackManner.Middle : AttackManner.HangBack;
    }

    /// <summary>Which band it defends in right now: its own, one out when it is up for it, one in when it is shaken. A Holder keeps its lane whatever it feels.</summary>
    internal PostBand BandNow(Agent a)
    {
        PostBand own = GoalBand(a, BandOf(a.P));
        if (a.FeltShift == 0 || !FeelingsOn || a.P.Cast == CastKind.Holder)
            return own;
        return a.FeltShift > 0 ? BandOutward(own) : BandInward(own);
    }

    // ---- What happens to it. ----

    /// <summary>Its own death. Killed again by the same player, or moments after spawning, stings more; those who saw it fall feel it too.</summary>
    private void FeelDeath(Agent a)
    {
        if (!FeelingsOn || a.EntityIndex < 0)
            return;
        bool known = a.LastAttacker != 0 && _now - a.LastAttackedAt <= 4;
        float again = known ? EdgeOf(a, a.LastAttacker, RelationKind.Anger) : 0f;
        float quick = _now - a.SpawnedAt < QuickDeathLife ? 0.12f : 0f;
        Feel(a, "died", anger: 0.2f + quick + 0.3f * again, fear: 0.09f + 0.5f * quick, pride: -0.6f * a.Pride);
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

    private void FeelKill(Agent a, float angerAtThem) =>
        Feel(a, angerAtThem >= 0.6f ? "got them back" : "a kill",
            anger: -(0.35f + 0.5f * angerAtThem) * a.Anger, fear: -0.4f * a.Fear, pride: 0.27f + 0.25f * angerAtThem);

    /// <summary>Fire close by, in the suppression's own amount.</summary>
    private void FeelFire(Agent a, float amount) =>
        Feel(a, "under fire", fear: 0.07f * amount / MathF.Max(0.1f, _tuning.Combat.SuppressionMax));

    /// <summary>An objective changed hands: the side that lost it stews, the side that took it swells; most of all those who were playing it.</summary>
    private void FeelObjective(int site, int was, int owner)
    {
        if (!FeelingsOn)
            return;
        foreach (Agent a in _agents)
        {
            float mine = a.Site == site ? 1f : 0.35f;
            if (a.Team == owner)
                Feel(a, "took an objective", anger: -0.3f * a.Anger, fear: -0.4f * mine * a.Fear, pride: 0.3f * mine);
            else if (a.Team == was)
                Feel(a, "lost an objective", anger: 0.25f * mine, pride: -0.5f * mine * a.Pride);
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
    private float Taste(Agent a, string what, float spread, int index = 0) => !FeelingsOn ? 1f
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
        own += a.Agenda switch
        {
            MatchAgenda.JustVibing => 0.25f,
            MatchAgenda.LostNewbie => 0.2f,
            MatchAgenda.GrudgeHunter => 0.1f,
            MatchAgenda.PlayToWin => -0.15f,
            _ => 0f,
        };
        own += (a.LoneWolf ? 0.3f : 0f) + (a.Mood == Mood.Bored ? 0.25f : 0f) + (a.P.Cast == CastKind.Holder ? -0.4f : 0f)
            + 0.3f * (0.5f - a.P.Obedience) + PersonaHash.Float(a.P.Seed, "independence", -0.12f, 0.12f);
        return Math.Clamp(own, 0f, 0.8f);
    }

    /// <summary>
    /// Whether enough of its side is on its objective without it: a player
    /// goes its own way when the others have it in hand, not when it is one
    /// of the few there. Counts the living who are walking there, standing
    /// there or fighting near it.
    /// </summary>
    internal bool CrewHasIt(Agent a) => CrewHasIt(a, 1f);

    /// <summary>The same, with a smaller crew asked for: calling someone back takes a real shortage, not one death.</summary>
    private bool CrewHasIt(Agent a, float share)
    {
        if (!PlaysSite(a))
            return true;
        int sent = 0, on = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || o.Team != a.Team || o.Site != a.Site || o.Role is not (Role.Defender or Role.Attacker))
                continue;
            sent++;
            if (o.Alive && o.EntityIndex >= 0 && _now >= o.ErrandUntil
                && (o.Goal is Goal.Objective or Goal.Guard
                    || Vector2.DistanceSquared(PositionOf(o.EntityIndex), _sites[a.Site].Stand) < BySite(_sites[a.Site], 50f) * BySite(_sites[a.Site], 50f)))
                on++;
        }
        return on >= FeelT.CrewAtLeast * share && on >= FeelT.CrewShare * share * sent;
    }

    /// <summary>
    /// Whether a bot with an objective is off on its own business right now:
    /// it roams (its favourite spots, its lanes, its stops) instead of walking
    /// there. Begun only on a far and quiet walk to an objective nobody is
    /// taking off its side, never against an order it heeds, and by no more
    /// than <see cref="FeelingsTuning.ErrandTeamShare"/> of a side at once, and only while others have the
    /// objective in hand (<see cref="CrewHasIt"/>);
    /// over when its time is up or a claim has to be stopped.
    /// </summary>
    private bool OnOwnErrand(Agent a, Vector2 position)
    {
        if (!FeelingsOn || !PlaysSite(a) || _zones.Length > 0)
            return false;
        if (CompanyLead(a) is { } lead) // off when its friend is off (World.Company.cs)
            a.ErrandUntil = lead.ErrandUntil > _now && CrewHasIt(a) ? lead.ErrandUntil : 0;
        if (_now < a.ErrandUntil)
        {
            if (StanceOf(a.Site, a.Team) != Stance.Stop && OrderedSiteFor(a) < 0 && !Pushing(a))
                return true;
            a.ErrandUntil = 0;
            return false;
        }
        if (_now < a.ErrandThinkAt || !WalksOwnWay(a, position) || CompanyLead(a) is not null)
            return false;
        a.ErrandThinkAt = _now + IndivRange(a, 10f, 22f);
        if (!CrewHasIt(a))
            return false;
        // One who likes to sit and wait looks for its spot now, on the way: a spot by
        // the objective it was sent to, so it still plays it, its own way. Without
        // this only an arrival at a roam point asked, and a bot with an objective never roams.
        if (a.P.Camper >= FeelT.CamperAt)
        {
            ConsiderCamping(a, position);
            return false;
        }
        if (IndivFloat(a) >= Independence(a) || OrderedSiteFor(a) >= 0 || !EnsureRoamFields())
            return false;
        int side = 0, away = 0;
        foreach (Agent o in _agents)
        {
            if (o.Team != a.Team)
                continue;
            side++;
            if (_now < o.ErrandUntil)
                away++;
        }
        if (away + 1 > FeelT.ErrandTeamShare * side)
            return false;
        float length = IndivRange(a, FeelT.ErrandMinS, FeelT.ErrandMaxS);
        a.ErrandUntil = _now + length;
        a.ErrandThinkAt = a.ErrandUntil + IndivRange(a, 30f, 70f);
        a.RoamTarget = -1;
        Stats.OwnErrands++;
        RecordIndividual(a, "own_business", $"{length:F0} s", $"independence {Independence(a):F2}");
        return true;
    }

    /// <summary>
    /// How much of a hunt far from its objective is left to a bot with one:
    /// 0.35 for most, more for those who play for the fights.
    /// </summary>
    private float FarHuntShare(Agent a) => !FeelingsOn || !CrewHasIt(a) ? 0.35f : a.P.Archetype switch
    {
        PlayArchetype.Menace => 0.9f,
        PlayArchetype.Duelist or PlayArchetype.Flanker => 0.75f,
        PlayArchetype.Rusher or PlayArchetype.Wildcard => 0.55f,
        PlayArchetype.Breacher or PlayArchetype.Medic => 0.2f,
        _ => 0.35f,
    };

    // ---- The walk to work. ----

    /// <summary>
    /// Whether a walk to an objective is far enough out, and quiet enough, to
    /// be walked its own way: its pace, its line, a stop to look about. Near
    /// the objective, under fire, with an enemy about, on a push, or with a
    /// claim to stop, everyone goes straight there at full speed.
    /// </summary>
    internal bool WalksOwnWay(Agent a, Vector2 position) =>
        FeelingsOn && a.Goal == Goal.Objective && PlaysSite(a)
        && Vector2.DistanceSquared(position, _sites[a.Site].Stand) > FeelT.OwnWalkFromM * FeelT.OwnWalkFromM
        && StanceOf(a.Site, a.Team) != Stance.Stop && _sites[a.Site].Carry == 0
        && a.Suppression <= 0 && !Pushing(a) && !InSmokeSurge(a, position)
        && !BelievedEnemyNear(a, position, Scaled(45f), a.P.MemorySeconds);

    /// <summary>Its pace on that walk: half way to its own roaming pace, quicker when it is up for it, slower when it is not.</summary>
    private float OwnWalkPace(Agent a) =>
        Math.Clamp(0.5f + 0.5f * a.P.SpeedMult + a.PaceDrift + 0.08f * FeltDrive(a),
            a.Role == Role.Attacker ? MathF.Max(0.9f, FeelT.OwnWalkSlowest) : FeelT.OwnWalkSlowest, 1f);

    /// <summary>
    /// Its line on that walk: a lean to its own side of the shared way, so a
    /// team spreads over the ground instead of walking one another's
    /// footsteps, plus its wander and, for those with the habits, the walls
    /// and the weave. Never off the floor.
    /// </summary>
    private Vector2 OwnWalkLine(Agent a, Vector2 position, float z, Vector2 direction)
    {
        Vector2 right = new(direction.Y, -direction.X);
        float side = PersonaHash.Float(a.P.Seed, "walk_side", -1f, 1f, a.Lives);
        Vector2 lean = right * side * (a.OwnWay.Count > 0 ? 0.4f : 1f) * FeelT.OwnWalkLean + 0.7f * a.WanderVec;
        if (_now >= a.OwnWanderAt)
        {
            a.OwnWanderAt = _now + IndivRange(a, 1.5f, 4f);
            a.WanderVec += new Vector2(IndivRange(a, -1f, 1f), IndivRange(a, -1f, 1f)) * a.P.Wander * 0.8f;
            float length = a.WanderVec.Length();
            if (length > a.P.Wander)
                a.WanderVec *= a.P.Wander / length;
        }
        bool hugs = a.P.Has("wall_hugger"), weaves = a.P.Has("zigzag_open");
        if ((hugs || weaves) && _now >= a.WanderSampleAt)
        {
            a.WanderSampleAt = _now + a.P.RepathTau;
            SampleSides(a, position, z, direction);
        }
        if (hugs && a.WallSide != 0)
            lean += right * a.WallSide * MathF.Min(0.4f, 2.5f * a.P.Wander);
        if (weaves && a.ZigOpen)
        {
            a.ZigPhase = (a.ZigPhase + 2 * MathF.PI * _tickDt / PersonaHash.Float(a.P.Seed, "quirk_peek_period", 2f, 3.5f)) % (2 * MathF.PI);
            lean += right * MathF.Sin(a.ZigPhase) * PersonaHash.Float(a.P.Seed, "quirk_peek_reach", 9f, 16f) / 18f;
        }
        Vector2 own = Vector2.Normalize(direction + lean);
        return MapOnFloor(new Vector3(position + own * 2f, z)) ? own : direction;
    }

    /// <summary>A stop to look about on that walk, as often and as long as it rests elsewhere: drawn with the glances.</summary>
    private void MaybeStopOnTheWay(Agent a)
    {
        if (a.PauseTravelled < 30f || IndivFloat(a) >= FeelT.OwnWalkStopShare * a.P.RestRate * (0.5f + a.P.ScanHabit) * MoodPauseMult(a))
            return;
        a.RoamPauseUntil = _now + Math.Clamp(a.P.RestLength * MoodRestMult(a) * IndivRange(a, 0.5f, 1.5f), 0.4f, 3f);
        a.PauseTravelled = 0;
        Stats.OwnWalkStops++;
    }

    /// <summary>
    /// How far out a player leaves the shared way for its own way in: those
    /// who like the long way round, flank or play alone, much earlier.
    /// </summary>
    private float WayInFromFor(Agent a)
    {
        if (!FeelingsOn)
            return WayInSteerFrom;
        float early = PersonaHash.Unit(a.P.Seed, "way_in_early");
        if (a.LoneWolf || a.P.Archetype == PlayArchetype.Flanker)
            early = 0.5f + 0.5f * early;
        return WayInSteerFrom + FeelT.OwnWayInExtraM * early * early;
    }
}
