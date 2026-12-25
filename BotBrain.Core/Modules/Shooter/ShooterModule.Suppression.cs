using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Being shot at. Shooters put up a HUD marker pointing at the fire: a hit,
/// a near miss, or a miss further off. People turn to it, and enough of it
/// pins them down. This file is that for the bots.
///
/// <para>Where the bullet went: the brain is told who fired and from where
/// (the shot event) and sees the shooter's aim (yaw and pitch in the frame).
/// The bullet is taken to fly straight along the aim. The body's scatter
/// is not known here, so a sprayed shot can land a little off this line.
/// A bullet that a wall stops before it reaches a bot is not a miss to that
/// bot. One that hit it (a damage event from the same shooter in the same
/// batch) is the hit, not also a near miss.</para>
///
/// <para>The model. It follows the suppression model of the Close Action
/// Environment wargame, as described by Millikan, Wong and Grieger,
/// "Suppression of Dismounted Soldiers", MODSIM 2013 (DSTO). Each enemy shot
/// landing near adds 4 to a level that tops out at 10 and drains 2 a second.
/// Once over a threshold, the chance of being pinned down is the level's
/// share of the top. Someone pinned down drops flat, or moves to the nearest
/// spot out of the enemy's line of sight. They recover when the level falls
/// to a tenth of the top. From US Army field trials (DTIC AD0519874):
/// suppression falls off linearly as the miss gets wider, and rises with
/// the volume of fire. Here the 4 is scaled by the miss distance and by the
/// bot's Nerve. A soldier's threshold is not a game player's, who respawns
/// and fights back more. So only the less aggressive take cover from a
/// shooter they can see, and the threshold is [guess].</para>
///
/// <para>Bodies that cannot crouch or go prone (MAG's today) only have the
/// move to cover; when none is in reach the bot stays and fights on.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>
    /// Miss distances from the body, metres: within the first is a near miss
    /// (the yellow marker), within the second a miss (the white one) [guess:
    /// the game's own distances are not known]. Suppression from a shot falls
    /// to nothing at MissReach.
    /// </summary>
    private const float NearMiss = 1.5f, Miss = 4f, MissReach = 5f;
    /// <summary>How far a bullet is followed, metres, and the body it can pass: its radius, from shin to head.</summary>
    private const float BulletRange = 150f, BodyRadius = 0.3f, BodyLow = 0.3f, BodyHigh = 1.7f;
    /// <summary>The CAEn tank: per shot, drained per second, the top, pinned down from, and recovered at.</summary>
    internal const float SuppressionPerShot = 4f, SuppressionDrain = 2f, SuppressionMax = 10f, SuppressionPinned = 4f, SuppressionRecovered = 1f;
    /// <summary>The longest a bot stays in cover, seconds, however rattled it is.</summary>
    private const float CoverMaxSeconds = 6f;
    /// <summary>Once settled, how long the peeks may take at most, seconds.</summary>
    private const float CoverPeekMaxSeconds = 10f;
    /// <summary>The shooter silent this long, seconds, and the bot leaves cover.</summary>
    private const float CoverQuietSeconds = 3f;
    /// <summary>Cover further than this from where it was pinned, metres, is run to facing the run.</summary>
    private const float CoverTurnRun = 3f;
    /// <summary>A visible enemy closer than this, metres, gets fought, cover or not.</summary>
    private const float CoverBreakRange = 10f;
    /// <summary>Under this Nerve a bot breaks for cover from a shooter it can see even when not losing [guess].</summary>
    private const float LowNerve = 0.4f;
    /// <summary>Teammates this close, metres, count as fighting beside it when it weighs whether it is outnumbered [guess].</summary>
    private const float BesideRange = 15f;
    /// <summary>How often a bot in cover checks that the enemies it sees cannot see it there, seconds.</summary>
    private const float CoverExposedRecheck = 0.3f;

    /// <summary>Two or more enemies in view for every one of its side fighting beside it, itself included [guess: 2 to 1].</summary>
    internal bool Outnumbered(Agent a)
    {
        int enemies = 0;
        for (int t = 0; t < MaxTracks; t++)
            if (a.Perception.Tracks[t].State == TrackState.Visible)
                enemies++;
        if (enemies < 2)
            return false;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        int side = 1;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (i == a.EntityIndex || Ctx.EntitySeenTick[i] != _tick || e.Kind != EntityKind.Player
                || e.Team != me.Team || (e.Flags & EntityFlags.Alive) == 0)
                continue;
            float dx = e.X - me.X, dy = e.Y - me.Y;
            if (dx * dx + dy * dy < BesideRange * BesideRange)
                side++;
        }
        return enemies >= 2 * side;
    }

    /// <summary>
    /// Whether an enemy it can see could see its chest where it is (
    /// item 2): cover that is not cover. Checked from each one's eyes.
    /// </summary>
    private bool Exposed(Agent a) => SeenFromAnyone(a, Feet(a) + new Vector3(0, 0, ChestHeight));

    /// <summary>Whether any enemy it can see could see this point from their eyes.</summary>
    private bool SeenFromAnyone(Agent a, Vector3 chest)
    {
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            if (track.State == TrackState.Visible
                && Nav.MapLineOfSight(new Vector3(track.Position, track.Height + EyeHeight), chest))
                return true;
        }
        return false;
    }

    internal readonly HashSet<ulong> HitThisBatch = [];

    internal static ulong HitKey(uint victim, uint attacker) => ((ulong)victim << 32) | attacker;

    /// <summary>Which of the shooter's enemies this shot passed close to, and how close.</summary>
    private void CheckNearMisses(ref EventRecord e, int shooter)
    {
        ref EntityRecord s = ref _entities[shooter];
        float flat = MathF.Cos(s.Pitch);
        Vector3 direction = new(MathF.Cos(s.Yaw) * flat, MathF.Sin(s.Yaw) * flat, MathF.Sin(s.Pitch));
        Vector3 muzzle = new(e.X, e.Y, e.Z);
        byte team = s.Team;
        uint shooterId = e.A;
        int count = Ctx.QueryNear(new Vector2(muzzle.X, muzzle.Y), BulletRange);
        for (int i = 0; i < count; i++)
        {
            int index = Ctx.Near[i];
            int agentIndex = _agentOfEntity[index];
            if (agentIndex < 0)
                continue;
            Agent a = _agents[agentIndex];
            if (!a.Alive || !Ctx.Hostile[a.Team * 256 + team])
                continue;
            ref EntityRecord body = ref _entities[index];
            Vector3 chest = new(body.X, body.Y, body.Z + ChestHeight);
            float along = Vector3.Dot(chest - muzzle, direction);
            if (along < 1f || along > BulletRange)
                continue; // behind the gun, or past where it is followed
            // The bullet's closest point to the body, and the body's closest point to that.
            Vector3 pass = muzzle + direction * along;
            Vector3 nearest = new(body.X, body.Y, Math.Clamp(pass.Z, body.Z + BodyLow, body.Z + BodyHigh));
            float miss = MathF.Max(0, Vector3.Distance(pass, nearest) - BodyRadius);
            if (miss > Miss || HitThisBatch.Contains(HitKey(body.Id, shooterId)))
                continue;
            if (!Nav.MapLineOfSight(muzzle, pass))
                continue; // a wall took it first
            FiredAt(a, shooterId, muzzle, miss);
        }
    }

    /// <summary>A bullet went past: the marker shows which way, and it rattles.</summary>
    private void FiredAt(Agent a, uint shooter, Vector3 from, float miss)
    {
        bool near = miss <= NearMiss;
        if (near)
            Stats.NearMisses++;
        else
            Stats.Misses++;
        int seen = FindTrack(a, shooter);
        bool sees = seen >= 0 && a.Perception.Tracks[seen].State == TrackState.Visible;
        // Someone working an objective keeps their head down on it: a near miss does not take them off it
        // (a hit still does, as before).
        if (!sees && !a.Objectives.Interacting)
        {
            // Most people look at a marker that close; a wider one is missed or ignored more often [guess].
            if (a.SimRng.NextFloat() < (near ? 0.95f : 0.6f))
            {
                Vector2 me = PositionOf(a.EntityIndex);
                Vector2 to = new Vector2(from.X, from.Y) - me;
                float distance = Math.Clamp(to.Length() * a.SimRng.Range(0.6f, 1.4f), 5f, Senses.GuessCap);
                float bearing = MathF.Atan2(to.Y, to.X) + a.SimRng.Gaussian() * (near ? 0.15f : 0.3f);
                Vector2 guess = me + new Vector2(MathF.Cos(bearing), MathF.Sin(bearing)) * distance;
                Senses.NoteFiredOn(a, shooter);
                Alert(a, shooter, guess);
                Senses.LookToward(a, new Vector3(guess, from.Z - EyeHeight + ChestHeight));
            }
            // A camper shot at from somewhere it cannot see has been found, as when hit.
            if (near && a.Camping.There)
                Ctx.EndCamp(a, burned: true);
        }
        AddSuppression(a, _tuning.Combat.SuppressionPerShot * (1 - miss / MissReach), from, sees, shooter);
    }

    /// <summary>
    /// Eyes to where the fire came from, whatever the feet are doing: not
    /// while fighting someone in view (the aim stays on them) or working an
    /// objective (head down on the job).
    /// </summary>
    private static void TurnToFire(Agent a, double now, ref GazeArbitrator gaze)
    {
        if (now < a.Perception.ThreatLookFrom || now >= a.Perception.ThreatLookUntil || a.Goal == Goal.Engage || a.Intent.Interact)
            return;
        gaze.Submit(GazePriority.EmergencyThreat, GazeSource.ThreatLook, a.Perception.ThreatPoint, suppressSprint: true);
    }

    internal void TurnToFire(Agent a, ref GazeArbitrator gaze)
    {
        TurnToFire(a, _now, ref gaze);
        if (Senses.FacesFireAnyway(a)) // PerceptionSystem.UnderFire.cs
        {
            a.Intent.Interact = false;
            gaze.Submit(GazePriority.EmergencyThreat, GazeSource.ThreatLook, a.Perception.ThreatPoint, suppressSprint: true);
        }
    }

    private void DrainSuppression(Agent a)
    {
        a.Combat.Suppression = MathF.Max(0, a.Combat.Suppression - _tuning.Combat.SuppressionDrain * (float)(_now - a.Combat.SuppressionAt));
        a.Combat.SuppressionAt = _now;
    }

    /// <summary>
    /// Adds to how rattled the bot is (scaled by its nerve), knocks its aim
    /// if it is fighting, and may pin it down: then it heads for the nearest
    /// spot the shooter cannot see.
    /// </summary>
    private void AddSuppression(Agent a, float amount, Vector3 from, bool sees, uint shooter)
    {
        if (amount <= 0)
            return;
        DrainSuppression(a);
        a.Combat.ShotAtAt = _now;
        amount *= 1.5f - a.Mind.Nerve;
        a.Combat.Suppression = MathF.Min(_tuning.Combat.SuppressionMax, a.Combat.Suppression + amount);
        Mind.FeelFire(a, amount); // feelings (MindSystem.Feelings.cs)
        // A flinch: where it believes its target's middle is gets knocked off a little.
        if (a.Goal == Goal.Engage)
            a.Combat.AimBias += new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * (a.Hands.AimBias * amount / _tuning.Combat.SuppressionPerShot);
        // Memory (MindSystem.Memory.cs): heavily suppressed while crossing open
        // ground is the same mistake as dying there — the place is remembered
        // with the shorter, open note.
        if (a.Combat.Suppression >= OpenMistakeSuppression && !a.Combat.HasCover)
            Mind.RememberOpenMistake(a);
        if (a.Combat.HasCover || a.Objectives.Interacting)
            return;
        byte health = _entities[a.EntityIndex].Health;
        if (Ctx.Pushing(a) && (health == 255 || health >= CommitT.PushBreakOffHealth * 254f))
            return;
        // The duck threshold scales with the bot's stable
        // propensity — except when it is already hurt: a bot losing the duel
        // ducks at the ordinary threshold whatever its temperament (the
        // temperament keeps showing in how often it goes and how soon it
        // leaves). Bold composed bots otherwise need more rattling before
        // they move; timid nervy ones duck at the first serious rattle. The
        // factor crosses 1.0 at CoverDrive 0.5, so the population mean stays
        // put; with Nerve's own hold on how much fire rattles (above) the
        // per-bot take-cover rate spans well over 3× p10 to p90, measured in
        // the repair sim.
        bool hurt = health < 255 && health < 254 * 0.5f; // 255 is "not known"
        // Mood (MindSystem.Moods.cs): the threshold scales with tilt at
        // consumption — a reckless bot needs more rattling before it moves,
        // a sulky one goes down sooner. CoverDrive itself is never written.
        if (a.Combat.Suppression < _tuning.Combat.SuppressionPinned * (hurt ? 1f : 1.35f - 0.75f * a.Combat.CoverDrive) * a.Mind.MoodDuckMult)
            return;
        if (a.SimRng.NextFloat() > a.Combat.Suppression / _tuning.Combat.SuppressionMax)
            return;
        // Pinned. A game player respawns, so is less careful than the soldiers
        // the model was made for: against a shooter it cannot see, about half
        // get out of the line of fire (the timid more); in a duel with one it
        // can, it mostly keeps shooting and ducks out when losing it (hurt)
        // [guess, both; with them bots spend 2-5% of a Suppression match in
        // cover and about 9% of a Sabotage one, 2026-11-18]. The leave chance
        // below scales with the same propensity: bold
        // composed bots go less often once rattled; timid nervy ones duck at
        // the first serious rattle. The factor crosses 1.0 at CoverDrive 0.5.
        float leaveScale = 0.45f + 1.1f * a.Combat.CoverDrive;
        float leave;
        if (!sees)
            leave = (0.8f - 0.6f * a.Mind.Aggression) * leaveScale;
        else
            leave = (1f - a.Mind.Aggression) * (hurt ? 0.8f : 0.25f * leaveScale);
        leave *= a.Mind.MoodLeaveMult; // moods (MindSystem.Moods.cs): reckless ducks less, sulky hides more
        if (a.SimRng.NextFloat() >= leave || _now < a.Combat.CoverSearchAt)
            return;
        // Shoot back first: measured on before
        // bench, 46-48% of deaths came while running for cover and 40% with
        // an enemy in view and no shot fired. A player who can see who is
        // shooting and has rounds in the gun answers; it breaks only when it
        // is losing (hurt, or outnumbered two to one) or has little nerve
        // [guess, both, until checked against the real game]. The
        // cover itself is never more than a few steps off: FindCover looks
        // 6.5 m out at most [guess: about 6 m].
        if (sees && a.Ammo > 0 && !hurt && a.Mind.Nerve >= LowNerve && !Outnumbered(a))
        {
            Stats.CoverAnswered++;
            return;
        }
        TakeCoverFrom(a, from, shooter);
    }

    /// <summary>
    /// Hide from <paramref name="from"/> in the nearest spot that breaks its
    /// line, and set up fighting from it. Extracted 2026-11-27 for the Holder
    /// cast, which breaks off hurt on its own rather than waiting to be
    /// pinned. False when no cover is in reach.
    /// </summary>
    private bool TakeCoverFrom(Agent a, Vector3 from, uint shooter, bool fromBush = false)
    {
        if (!FindCover(a, from, out Vector3 cover, fromBush))
        {
            // Nothing to hide behind here: it fights on, and does not look again for a moment.
            a.Combat.CoverSearchAt = _now + 1.5;
            Stats.CoverNone++;
            return false;
        }
        a.Combat.HasCover = true;
        a.Combat.CoverPoint = cover;
        a.Combat.CoverMinUntil = _now + a.SimRng.Range(1f, 2.5f);
        a.Combat.CoverUntil = _now + CoverMaxSeconds;
        // Fighting from it: who, where it stood, how many peeks.
        Vector3 pinnedAt = Feet(a);
        a.Combat.CoverShooter = shooter;
        a.Combat.CoverPeekPoint = pinnedAt;
        a.Combat.CoverPeeksLeft = 2 + a.SimRng.NextInt(3);
        a.Combat.CoverPeeking = false;
        a.Combat.CoverPhaseUntil = 0;
        a.Combat.CoverRunFacing = Vector2.Distance(new Vector2(cover.X, cover.Y), new Vector2(pinnedAt.X, pinnedAt.Y)) > CoverTurnRun;
        if (a.Perception.ThreatLookUntil < _now)
            a.Perception.ThreatPoint = new Vector3(from.X, from.Y, from.Z - EyeHeight + ChestHeight);
        a.NeedsDecision = true;
        Stats.CoverTaken++;
        return true;
    }

    /// <summary>
    /// The Holder does not trade a
    /// losing duel: hurt with an enemy in sight, it breaks to cover early.
    /// Only the Holder cast, only defending.
    /// </summary>
    internal bool HolderBreakOff(Agent a, Vector3 from, uint shooter, float nearest)
    {
        if (a.Mind.Cast != CastKind.Holder || a.Objectives.Role != Role.Defender || _now < a.Combat.CoverSearchAt)
            return false;
        byte health = _entities[a.EntityIndex].Health;
        if (health == 255 || health >= 0.75f * 254f || nearest > Ctx.ByGun(a, 70f))
            return false;
        if (!TakeCoverFrom(a, from, shooter))
            return false;
        SetGoal(a, Goal.Cover);
        return true;
    }

    /// <summary>
    /// The nearest spot within a few steps, on its own floor, that it can walk
    /// straight to and the shooter cannot see its chest from, not toward the
    /// shooter.
    /// </summary>
    private bool FindCover(Agent a, Vector3 from, out Vector3 cover, bool fromBush = false)
    {
        cover = default;
        Vector3 feet = Feet(a);
        Vector2 me = new(feet.X, feet.Y);
        Vector2 away = me - new Vector2(from.X, from.Y);
        away = away.LengthSquared() > 0.01f ? Vector2.Normalize(away) : Vector2.UnitX;
        ReadOnlySpan<float> rings = fromBush
            ? [1.5f, 3f, 4.5f, 6.5f, 9f, 12f]
            : [1.5f, 3f, 4.5f, 6.5f];
        float turn = a.SimRng.Range(0f, MathF.PI / 6);
        foreach (float ring in rings)
        {
            for (int k = 0; k < 12; k++)
            {
                float angle = turn + k * MathF.PI / 6;
                Vector2 step = new(MathF.Cos(angle), MathF.Sin(angle));
                if (Vector2.Dot(step, away) < -0.3f)
                    continue;
                Vector2 at = me + step * ring;
                // A spot a teammate holds or is running to is theirs.
                if (CoverTaken(a, at))
                    continue;
                Vector3 spot = new(at, _map.FloorHeight(at, feet.Z));
                if (MathF.Abs(spot.Z - feet.Z) > 1.5f || !Nav.MapOnFloor(spot))
                    continue;
                if (Nav.MapLineOfSight(from, spot + new Vector3(0, 0, ChestHeight)) || !Nav.MapClearPath(feet, spot, team: a.Team))
                    continue;
                // Hidden from the others it can see as well, not just the one
                // shooting: cover from one of four is a spot
                // in the open, left again as soon as it is reached.
                if (SeenFromAnyone(a, spot + new Vector3(0, 0, ChestHeight)))
                    continue;
                cover = spot;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether a bot in cover stays there. Until it has settled it hides.
    /// Then, instead of just leaving, it fights from it:
    /// 2 to 4 peeks, each a step back out to where it was pinned, and a duck
    /// back. It leaves once the peeks are spent, when the shooter has been
    /// quiet for <see cref="CoverQuietSeconds"/>, when someone is right on it,
    /// or at the cap: <see cref="CoverMaxSeconds"/> to settle, then
    /// <see cref="CoverPeekMaxSeconds"/> for the peeks.
    /// </summary>
    private bool StayInCover(Agent a)
    {
        DrainSuppression(a);
        bool settled = _now >= a.Combat.CoverMinUntil && a.Combat.Suppression <= _tuning.Combat.SuppressionRecovered;
        bool closeEnemy = false;
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Perception.Tracks[t].State == TrackState.Visible && a.Perception.Tracks[t].Distance < CoverBreakRange)
                closeEnemy = true;
        }
        if (closeEnemy || _now >= a.Combat.CoverUntil && !StillPatchingUp(a))
            return LeaveCover(a);
        if (LeavesTheEdge(a)) // ShooterModule.Thinking.cs
        {
            a.Combat.CoverPeeking = false;
            a.Combat.CoverPhaseUntil = _now + a.SimRng.Range(0.8f, 2f);
            a.NeedsDecision = true;
            return true;
        }
        // Got there and it is no cover from someone it can see (another
        // shooter, or the spot was judged from the wrong place): nobody stands
        // in the open waiting to be safe. It fights.
        if (!a.Combat.CoverPeeking && _now >= a.Combat.CoverExposedCheckAt
            && Vector2.DistanceSquared(PositionOf(a.EntityIndex), new Vector2(a.Combat.CoverPoint.X, a.Combat.CoverPoint.Y)) < 0.8f * 0.8f)
        {
            a.Combat.CoverExposedCheckAt = _now + CoverExposedRecheck;
            if (Exposed(a))
            {
                Stats.CoverExposed++;
                return LeaveCover(a);
            }
        }
        // A spot that is not working (the fire still arrives well after the
        // bot got down) is no place to cower: it fights back from it.
        bool failing = _now >= a.Combat.CoverMinUntil + 1.5 && _now - a.Combat.ShotAtAt < 1;
        if (!settled && !failing && !a.Combat.CoverPeeking && a.Combat.CoverPhaseUntil == 0)
            return true; // still hiding
        if (StillPatchingUp(a))
            return true;
        if (_now < a.Combat.CoverPhaseUntil)
            return true; // out on a peek, or ducked back between peeks
        if (a.Combat.CoverPeeking)
        {
            // Someone in sight it has not had time to shoot at yet: a moment longer, once.
            if (!a.Combat.CoverPeekExtended && SeesAnyone(a))
            {
                a.Combat.CoverPeekExtended = true;
                a.Combat.CoverPhaseUntil = _now + 1;
                return true;
            }
            // The peek is over: back down behind it.
            a.Combat.CoverPeeking = false;
            a.Combat.CoverPhaseUntil = _now + a.SimRng.Range(0.8f, 2f);
            a.NeedsDecision = true;
            return true;
        }
        if (a.Combat.CoverPeeksLeft <= 0 || ShooterQuiet(a))
            return LeaveCover(a);
        // Hammered again while ducked: it stays down until that eases, unless
        // the fire is still reaching it there (then hiding is not working).
        if (a.Combat.CoverPhaseUntil != 0 && a.Combat.Suppression > _tuning.Combat.SuppressionPinned && !failing)
            return true;
        // Out for a look.
        if (a.Combat.CoverPhaseUntil == 0)
            a.Combat.CoverUntil = _now + CoverPeekMaxSeconds;
        a.Combat.CoverPeeksLeft--;
        a.Combat.CoverPeeking = true;
        a.Combat.CoverPeekExtended = false;
        a.Combat.CoverPhaseUntil = _now + a.SimRng.Range(1.5f, 2.5f);
        a.NeedsDecision = true;
        return true;
    }

    private static bool LeaveCover(Agent a)
    {
        a.Combat.HasCover = false;
        a.Combat.CoverPeeking = false;
        return false;
    }

    /// <summary>The one who pinned it has not fired, nor hit it, for a few seconds.</summary>
    private bool ShooterQuiet(Agent a)
    {
        double fired = a.Combat.CoverShooter != 0 && _entityIndex.TryGetValue(a.Combat.CoverShooter, out int index)
            ? Ctx.ShotAt[index] : double.NegativeInfinity;
        return _now - fired > CoverQuietSeconds && _now - a.Combat.LastAttackedAt > CoverQuietSeconds;
    }

    /// <summary>
    /// To the spot, then down behind it, eyes back toward the fire; then the
    /// peeks: a step back out to where it was pinned, eyes
    /// on the fire (a shooter it sees there is fought, Decide), and back.
    /// A long run there is made facing the run: it turns first, taking only
    /// a short step while turning. A step or two is made facing the fire.
    /// </summary>
    internal void TakeCover(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!a.Combat.HasCover || !StayInCover(a))
        {
            a.NeedsDecision = true;
            return;
        }
        Vector3 spot = a.Combat.CoverPeeking ? a.Combat.CoverPeekPoint : a.Combat.CoverPoint;
        Vector2 to = new Vector2(spot.X, spot.Y) - position;
        float distance = to.Length();
        a.Intent.HasLook = true;
        a.Intent.LookPoint = a.Perception.ThreatPoint;
        if (!a.Combat.CoverPeeking && Ctx.BitCrouch != 0)
            a.Intent.Crouch = true;
        if (distance <= 0.5f)
            return;
        Vector2 direction = to / distance;
        // The last of it is wall (it stands off the edge of what can be walked): here is behind it as well as there.
        if (distance < 1.2f && !Nav.StepOpen(position, me.Z, direction, a.Team) && !Nav.MapClearPath(new Vector3(position, me.Z), new Vector3(spot.X, spot.Y, me.Z), team: a.Team))
            return;
        CheckStuck(a, position, ref direction);
        if (a.Nav.StuckRun >= 2)
        {
            LeaveCover(a); // cannot get there: forget it
            a.NeedsDecision = true;
        }
        a.Intent.Move = direction;
        bool firstRun = !a.Combat.CoverPeeking && a.Combat.CoverPhaseUntil == 0;
        if (firstRun && a.Combat.CoverRunFacing && distance > 1.5f)
        {
            // Turn, then run: until it faces within about 60° of the way, only a short step.
            float facing = MathF.Abs(WrapAngle(MathF.Atan2(direction.Y, direction.X) - me.Yaw));
            a.Intent.Speed = facing < 1.05f ? 1f : 0.3f;
            a.Intent.Sprint = facing < 1.05f && distance > 2.5f;
            a.Intent.LookPoint = new Vector3(position + direction * 10f, me.Z + EyeHeight - 0.1f);
            return;
        }
        // A step or two, out to peek or back to duck: facing the fire, not at a run.
        a.Intent.Speed = a.Combat.CoverPeeking ? 0.6f : 0.45f;
        a.Intent.Sprint = false;
    }
}
