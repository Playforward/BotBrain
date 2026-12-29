using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    /// <summary>
    /// The round count below which a bot not in a fight wants a top-up: by
    /// its own habit (`ReloadHabit`, from running dry at about 4
    /// rounds to topping up at 26) and the situation (under recent fire, or
    /// with a believed enemy right there, only a really low magazine is worth
    /// stopping for) — not a fixed trigger.
    /// </summary>
    internal float TopUpRounds(Agent a)
    {
        bool uneasy = _now - a.Combat.LastAttackedAt < 3 || a.Combat.Suppression > 2
            || Ctx.BelievedEnemyNear(a, PositionOf(a.EntityIndex), Ctx.ByGun(a, 50f), 2f);
        float calm = CalmTopUp(a.Mind);
        // Memory (MindSystem.Memory.cs): caught reloading in the open and hit
        // during it, the bot tops up a little earlier for a while — the
        // threshold rises by a couple of rounds, more the more disciplined
        // the player (they keep the lesson) [guess].
        float wary = _now < a.Social.ReloadWaryUntil
            ? ReloadWaryBonus + ReloadWaryBonus * Math.Clamp(a.Mind.DisciplineTrait, 0f, 2f) / 2f : 0f;
        // K3: a veteran under cover tops up generously between fights; a rookie
        // reloads whenever the number says so, however hot it is [guess]. (2026-11-29 fixes: dropping the
        // rookie half moved their in-fight reload share 0.44 to 0.50 on seeds 1-2, inside the noise of
        // 14 bots, and flipped the party-company test by 0.1 m, so it stays.)
        if (HabitTopUp(a, calm) is { } habit) // ShooterModule.Timing.cs
            return MathF.Min(habit + wary, MagazineOf(a));
        if (StillPatchingUp(a) && MagazineOf(a) is > 0 and var full)
            return 0.9f * full;
        if (!Ctx.K3Off && a.Combat.HasCover && a.Mind.Savvy >= VeteranSavvy)
            return OfMagazine(a, MathF.Max(calm, 14f) + wary);
        if (!Ctx.K3Off && a.Mind.Savvy < 0.3f)
            uneasy = false;
        return OfMagazine(a, (uneasy ? MathF.Min(8f, calm) : calm) + wary);
    }

    /// <summary>
    /// Rounds as a player with this gun would count them: the points above are for a rifle's thirty, and a shotgun's six
    /// never reached them, so its owner held the reload, and did not sprint, with the magazine full (live 2026-12-23).
    /// </summary>
    private float OfMagazine(Agent a, float rounds)
    {
        int magazine = MagazineOf(a);
        if (magazine <= 0)
            return rounds;
        rounds = MathF.Min(rounds, magazine);
        return PaceT.TopUpShare > 0 ? MathF.Min(rounds, MathF.Max(1f, PaceT.TopUpShare * magazine)) : rounds;
    }

    /// <summary>What the gun in its hands holds, or 0 when the game does not say.</summary>
    private int MagazineOf(Agent a) =>
        a.EntityIndex >= 0 && !a.Combat.UsingSidearm && _entities[a.EntityIndex].HeldItem is var held and not 0
        && Ctx.Items.TryGetValue(held, out ItemSpec? gun) ? gun.Mag : 0;

    /// <summary>The top-up point of a calm bot, by its reload habit.</summary>
    internal static float CalmTopUp(MindFrame p) => 4f + 22f * p.ReloadHabit;

    /// <summary>
    /// The trigger at a mounted gun. A gun has no magazine to save and only
    /// its heat to watch, so people held it down and walked the rounds onto
    /// the target: "close enough" is wider than with a rifle (a metre and a
    /// half at the target, or 1.5 degrees, by the hand's slop [guess]), the
    /// fire carries on through a moment just off them (0.4 s, within 2.5
    /// times that [guess]), and the bursts are long, 1.5 to 4 s by
    /// discipline, with a short let-go between [guess]. The heat stop is the
    /// seated skill's (VehicleRacingModule.Guns.cs).
    /// </summary>
    private bool GunTrigger(Agent a, bool onTarget, bool hold, float yawError, float pitchError, float distance)
    {
        if (hold)
            return false;
        float window = MathF.Max(MathF.Atan2(1.5f, distance) * a.Hands.TriggerSlop, MathF.Max(a.Hands.TriggerFloor, GunTriggerFloor));
        bool near = onTarget || (MathF.Abs(yawError) < window && MathF.Abs(pitchError) < window);
        if (near)
            a.Vehicle.GunNearAt = _now;
        else if (_now - a.Vehicle.GunNearAt > GunSprayCarry || MathF.Abs(yawError) > 2.5f * window || MathF.Abs(pitchError) > 2.5f * window)
            return false; // slipped well off them: let go, don't spray the ground
        if (a.Combat.BurstEnd == 0)
            a.Combat.BurstEnd = _now + 1.5f + 2.5f * (1f - a.Hands.BurstDiscipline) * a.SimRng.Range(0.7f, 1.3f);
        else if (_now >= a.Combat.BurstEnd)
        {
            a.Combat.PauseUntil = _now + a.SimRng.Range(0.15f, 0.45f);
            a.Combat.BurstEnd = 0;
        }
        return _now >= a.Combat.PauseUntil;
    }

    /// <summary>At a gun: the narrowest "close enough" (radians), and how long the fire goes on after the aim slips off, seconds [guess, both].</summary>
    private const float GunTriggerFloor = 1.5f * MathF.PI / 180f, GunSprayCarry = 0.4f;

    /// <summary>Beyond this, metres, bursts are a few rounds with time to re-aim between.</summary>
    private float LongRange(Agent a) => Ctx.ByGun(a, 40f);

    private bool CanBushSuppress(Agent a, ref Track track) =>
        _map.Concealment is { Count: > 0 }
        && a.Vehicle.Mode == ControlMode.FootShooter
        && a.Ammo > 5
        && track.ConcealedLost
        && track.Distance <= ConcealT.BushSuppressRangeM
        && a.Gear?.Kit.Role != KitRole.Marksman
        && (a.Mind.Aggression >= ConcealT.BushSuppressMinAggression
            || a.Gear?.Kit.Role is KitRole.Brawler or KitRole.Breacher
            || a.Mind.Archetype is PlayArchetype.Menace or PlayArchetype.Rusher or PlayArchetype.Flanker);
    /// <summary>A turn onto a new target bigger than this (radians, about 10°) is a flick, and overshoots.</summary>
    private const float FlickAngle = 0.17f;
    /// <summary>Most a flick overshoots, radians (about 10°).</summary>
    private const float MaxOvershoot = 0.17f;
    /// <summary>Least turn rate of a flick until it crosses the target, as a share of the bot's own top.</summary>
    private const float FlickFloor = 0.25f;

    internal void Engage(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.TargetTrack < 0 || a.Perception.Tracks[a.TargetTrack].Entity != a.TargetEntity)
        {
            a.NeedsDecision = true;
            return;
        }
        ref Track track = ref a.Perception.Tracks[a.TargetTrack];
        if (track.State != TrackState.Visible)
        {
            // Lost sight mid-fight: the fight holds through a blink (Decide
            // commits) — the crosshair stays where they were last known and
            // the feet keep fighting; corner_suppressor / menace archetypes
            // lay suppressing bursts on the corner the target just ducked behind.
            a.NeedsDecision = true;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = new Vector3(track.Position, track.Height + Senses.LastAimHeight(a, track));
            if (a.Vehicle.Mode != ControlMode.FootShooter)
                return; // at a gun: the eyes only

            // Loose suppressive burst into opaque foliage at the last-seen flash/contact spot.
            if (CanBushSuppress(a, ref track))
            {
                if (a.Combat.BushSuppressEntity != track.Entity || a.Combat.BushSuppressUntil < track.SeenAt)
                {
                    a.Combat.BushSuppressEntity = track.Entity;
                    a.Combat.BushSuppressPoint = new Vector3(track.Position, track.Height + Senses.LastAimHeight(a, track));
                    float dur = a.Mind.Own("bush_suppress_dur", ConcealT.BushSuppressMinS, ConcealT.BushSuppressMaxS, ++a.Combat.BushSuppressBurstIdx);
                    a.Combat.BushSuppressUntil = track.SeenAt + dur;
                    Stats.ConcealmentSuppressBursts++;
                }
                if (_now < a.Combat.BushSuppressUntil)
                {
                    int step = (int)(_now / 0.35);
                    float scatterRad = ConcealT.BushSuppressScatterDeg * (MathF.PI / 180f);
                    float yawOff = a.Mind.Own("bush_yaw", -scatterRad, scatterRad, step);
                    float pitchOff = a.Mind.Own("bush_pitch", -scatterRad * 0.5f, scatterRad * 0.5f, step);
                    Vector2 toBush = new Vector2(a.Combat.BushSuppressPoint.X, a.Combat.BushSuppressPoint.Y) - position;
                    float bushDist = MathF.Max(1f, toBush.Length());
                    float baseYaw = MathF.Atan2(toBush.Y, toBush.X);
                    float aimYaw = baseYaw + yawOff;
                    Vector3 lookPt = new(
                        position.X + MathF.Cos(aimYaw) * bushDist,
                        position.Y + MathF.Sin(aimYaw) * bushDist,
                        a.Combat.BushSuppressPoint.Z + MathF.Sin(pitchOff) * bushDist);
                    a.Intent.HasLook = true;
                    a.Intent.LookPoint = lookPt;
                    if (Ctx.BitAim != 0 && bushDist >= Ctx.ByGun(a, 10f))
                        a.Intent.Aim = true;
                    float yawErr = MathF.Abs(WrapAngle(aimYaw - me.Yaw));
                    a.Intent.Fire = yawErr < 0.20f && ((int)(_now * 5.0) % 3) != 2;
                    return;
                }
            }

            bool suppressCorner = (a.Mind.HasSignature("corner_suppressor") || a.Mind.Archetype == PlayArchetype.Menace)
                && a.Ammo > 5 && _now - track.SeenAt <= 1.8 && track.Distance < Ctx.ByGun(a, 55f);
            if (suppressCorner)
            {
                if (a.Combat.CornerSuppressEntity != track.Entity)
                {
                    a.Combat.CornerSuppressEntity = track.Entity;
                    a.Combat.CornerSuppressUntil = track.SeenAt + a.SimRng.Range(1.0f, 2.0f);
                }
                if (_now < a.Combat.CornerSuppressUntil)
                {
                    if (Ctx.BitAim != 0 && track.Distance >= Ctx.ByGun(a, 10f))
                        a.Intent.Aim = true;
                    a.Intent.Fire = ((int)(_now * 5.0) % 3) != 2;
                    return;
                }
            }
            Vector2 toLast = track.Position - position;
            float lastRange = MathF.Max(0.5f, toLast.Length());
            Vector2 lastRight = new(toLast.Y / lastRange, -toLast.X / lastRange);
            Vector2 lastForward = toLast / lastRange;
            // Nobody keeps dodging at nothing: a blink is
            // fought through with the feet, but once they have been out of
            // sight for about a second the strafe stops. A pushy player
            // walks up toward where they were; the rest hold, eyes on it.
            if (_now - track.SeenAt > LostStrafeSeconds)
            {
                a.Combat.StrafeDirection = 0;
                if (lastRange > 4f && a.Mind.Aggression > PaceT.ChaseFrom)
                    FightMove(a, ref me, position, lastForward, lastRight, 0.4f + 0.2f * a.Mind.Aggression, canShoot: false);
                return;
            }
            if (_now >= a.Combat.StrafeUntil)
            {
                a.Combat.StrafeDirection = a.SimRng.NextFloat() > MathF.Max(PaceT.StrafeMin, a.Mind.StrafeHabit) ? 0 : a.SimRng.NextFloat() < 0.5f ? -1 : 1;
                a.Combat.StrafeUntil = _now + a.SimRng.Range(0.4f, 1.4f);
            }
            if (a.Combat.StrafeDirection != 0 && !Nav.MapOnFloor(new Vector3(position + lastRight * a.Combat.StrafeDirection * 1.2f, me.Z)))
                a.Combat.StrafeDirection = -a.Combat.StrafeDirection;
            if (a.Combat.StrafeDirection != 0)
                FightMove(a, ref me, position, lastRight * a.Combat.StrafeDirection, lastRight, FightPressure(a), canShoot: false);
            return;
        }

        // Aim where they are believed to be now, not where they were last seen.
        float aheadS = (float)(_now - track.SeenAt) + Ctx.ShotLeadS(a, me, track.Distance);
        Vector2 target = track.Position + track.Velocity * aheadS;
        Vector2 to = target - position;
        float distance = MathF.Max(0.5f, to.Length());
        Vector2 forward = to / distance;
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 relative = track.Velocity - new Vector2(me.Vx, me.Vy);
        // Where the agent believes the middle of them is: off by a little that
        // stays put (an angle, so it matters on a small, far figure) and is
        // walked in while the shots go out. Drawn anew for a new target, or
        // after a while away from this one.
        float rawError = WrapAngle(MathF.Atan2(to.Y, to.X) - me.Yaw);
        // The middle of the body in the posture it is in (PerceptionSystem.Posture.cs), and the share of a standing one that is.
        float chest = Senses.FollowAimHeight(a, track, a.Combat.AimBiasEntity != a.TargetEntity || _now - a.Combat.AimBiasAt > 2), upright = chest / ChestHeight;
        if (a.Combat.AimBiasEntity != a.TargetEntity || _now - a.Combat.AimBiasAt > 2)
        {
            // 2026-11-28 (first-shot trace): a new enemy does not inherit the
            // last one's burst pause; the pause is the rhythm of firing at the
            // old target. (The post-kill beat of uses other fields.)
            if (a.Combat.AimBiasEntity != a.TargetEntity)
                a.Combat.PauseUntil = a.Combat.BurstEnd = 0;
            a.Combat.AimBiasEntity = a.TargetEntity;
            a.Combat.AimBias = new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * a.Hands.AimBias;
            // A parachutist (ShooterModule.Finishing.cs): a slow figure drifting down the sky is hard to lead.
            if (ChuteTarget(a.TargetEntity))
            {
                a.Combat.AimBias *= ChuteAimSpread;
                Stats.ChuteTargets++;
            }
            // A flick onto someone well off to the side goes past them and
            // comes back: further the less skilled the hand.
            a.Combat.Overshoot = 0;
            a.Combat.OvershootCrossedAt = 0;
            // At a gun there is no throw: a heavy turret is swung round and
            // settled, and the gun's steep curve would turn a thumb's flick into
            // a swing far past the target.
            if (MathF.Abs(rawError) > FlickAngle && a.Vehicle.Mode != ControlMode.Turret)
            {
                float share = Math.Clamp(0.08f - 0.035f * a.Mind.Skill, 0.01f, 0.18f) * a.SimRng.Range(0.6f, 1.4f);
                a.Combat.Overshoot = MathF.Sign(rawError) * MathF.Min(MathF.Abs(rawError) * share, MaxOvershoot);
            }
            if (Ctx.BitJump != 0 && a.Mind.HasSignature("jump_peeker") && distance < Ctx.ByGun(a, 15f) && _now >= a.Combat.JumpPeekCooldownUntil)
            {
                a.Combat.JumpUntil = _now + 0.12;
                a.Combat.JumpPeekCooldownUntil = _now + 5.5;
            }
            // Their sideways motion is not known yet: it is read in over the next moments.
            a.Combat.LagYawRate = a.Combat.LagPitchRate = 0;
            a.Combat.LagAt = _now;
        }
        else if (a.Motor.FireHeld)
        {
            float walkIn = Math.Clamp(1.5f - 0.45f * a.Mind.Skill, 0.45f, 2.6f) * (ChuteTarget(a.TargetEntity) ? ChuteWalkInSlower : 1f);
            a.Combat.AimBias *= MathF.Exp(-(float)(_now - a.Combat.AimBiasAt) / walkIn);
        }
        a.Combat.AimBiasAt = _now;
        Vector2 error = a.Combat.AimBias;
        if (SteadyOn && a.Vehicle.Mode != ControlMode.Turret)
        {
            StepSteadiness(a, ref me);
            error = error * BiasShare(a) + a.Combat.Steady.Sway * a.Combat.Steady.Rad;
        }
        Vector2 aimAt = target + right * (error.X * distance);
        // A body on the ground (ShooterModule.Finishing.cs) is aimed at where it lies, not at a standing chest.
        float aimHeight = track.Height + Ctx.RisenBy(track, aheadS) + (Finishing(a, track) ? PerceptionSystem.DownedHeight : chest + Math.Clamp(a.Mind.Skill, -1.5f, 2f) * 0.08f * upright) + error.Y * distance
            + (a.Mind.HeadshotGrind && !Finishing(a, track) ? HeadOverChest * upright : 0f); // a headshot grinder aims for the head
        // The overshoot holds until the crosshair crosses them, then eases out.
        float overshoot = 0;
        if (a.Combat.Overshoot != 0)
        {
            float settle = Math.Clamp(0.12f - 0.035f * a.Mind.Skill, 0.045f, 0.22f);
            if (a.Combat.OvershootCrossedAt == 0 && MathF.Sign(rawError) != MathF.Sign(a.Combat.Overshoot))
                a.Combat.OvershootCrossedAt = _now;
            float since = a.Combat.OvershootCrossedAt == 0 ? 0 : (float)(_now - a.Combat.OvershootCrossedAt);
            overshoot = a.Combat.Overshoot * MathF.Exp(-since / settle);
            if (since > 4 * settle)
                a.Combat.Overshoot = 0;
        }
        Vector2 lookAt = aimAt;
        if (overshoot != 0)
        {
            Vector2 off = aimAt - position;
            float c = MathF.Cos(overshoot), s = MathF.Sin(overshoot);
            lookAt = position + new Vector2(off.X * c - off.Y * s, off.X * s + off.Y * c);
        }
        a.Intent.HasLook = true;
        // The motor looks from a standing eye: a bot that is down itself has to point the gun as much higher as it lies lower.
        float gunHeight = a.Vehicle.Mode == ControlMode.Turret ? EyeHeight : Ctx.Body.GunOf(me.Flags);
        a.Intent.LookPoint = new Vector3(lookAt, aimHeight + EyeHeight - gunHeight);
        // How fast they sweep across the view, read a beat late:
        // a strafer who turns back is overshot, then caught up with.
        float sweep = (to.X * relative.Y - to.Y * relative.X) / (distance * distance);
        float lag = Math.Clamp(0.16f - 0.04f * a.Mind.Skill, 0.06f, 0.26f);
        float elapsed = (float)Math.Min(0.25, _now - a.Combat.LagAt);
        a.Combat.LagYawRate += (sweep - a.Combat.LagYawRate) * (1f - MathF.Exp(-elapsed / lag));
        a.Combat.LagAt = _now;
        a.Intent.LookYawRate = a.Combat.LagYawRate;
        if (Ctx.HeightOn)
        {
            // Up and down the same way: somebody off a ledge or on a jump is followed, a beat late.
            float climb = (track.Rise - me.Vz) * distance / (distance * distance + (aimHeight - me.Z - gunHeight) * (aimHeight - me.Z - gunHeight));
            a.Combat.LagPitchRate += ((track.Rise == 0 ? 0 : climb) - a.Combat.LagPitchRate) * (1f - MathF.Exp(-elapsed / lag));
            a.Intent.LookPitchRate = a.Combat.LagPitchRate;
        }

        // On target is judged against that belief, and far away "close enough" is an angle, not the body.
        Vector2 toAim = aimAt - position;
        float yawError = WrapAngle(MathF.Atan2(toAim.Y, toAim.X) - me.Yaw);
        float pitchError = MathF.Atan2(aimHeight - (me.Z + gunHeight), distance) - me.Pitch;
        bool onTarget = MathF.Abs(yawError) < MathF.Max(MathF.Atan2(0.45f, distance) * a.Hands.TriggerSlop, a.Hands.TriggerFloor) * PaceT.TriggerEase
            && MathF.Abs(pitchError) < MathF.Max(MathF.Atan2(0.7f * MathF.Max(0.35f, upright), distance) * a.Hands.TriggerSlop, a.Hands.TriggerFloor) * PaceT.TriggerEase;
        // A camper fights from its spot: no closing in, and only the odd sidestep.
        bool camping = Camping(a, position);
        // The reaction is spent once, at notice (PerceptionSystem.Looking.cs): a
        // person who has just made someone out does not then wait a second
        // reaction before the gun comes up. What remains between Visible and
        // the first shot is the hands this bot already has — the turn
        // (ThumbSpeed), the settle (AimTimeConstant, AimNoise) and the
        // trigger (TriggerFloor/TriggerSlop). A camper that was watching the
        // spot has its hands there already, so the old "pre-aimed camp" is
        // now the starting position of the crosshair, not a shortened timer.
        // Too far to bother: close in first, unless dug in or already under fire.
        // At a gun (VehicleRacingModule.Guns.cs), the gun's own reach decides.
        bool onGun = a.Vehicle.Mode == ControlMode.Turret;
        bool hold = onGun ? distance > Vehicles.GunReach(Vehicles.GunOf(a)) : _now - a.Combat.LastAttackedAt > 4
            && (distance > Ctx.ByHeldGun(me, a.Mind.HoldFireRange) * (a.Mind.LongRangeGrind ? LongShotReach : 1f) && !camping || Ctx.OutOfGunReach(me, distance))
            && !(ChuteTarget(a.TargetEntity) && TakesChuteShot(a, distance)); // a sniper takes the chute (ShooterModule.Finishing.cs)
        bool sneaks = SneaksUp(a, position, track, distance); // ShooterModule.SideQuests.cs
        bool fire = onTarget && a.Ammo > 0 && !hold && !sneaks;
        if (fire && HoldForMate(a, me.Z + gunHeight, position, aimAt, aimHeight, distance))
            fire = false; // a friend in the way (ShooterModule.FriendlyFire.cs)
        bool seesShot = fire;
        if (fire && !onGun && WaitsForSteady(a, distance))
        {
            fire = false; // not from the hip, nor on the run (ShooterModule.Steady.cs)
            Stats.SteadyWaits++;
        }
        if (onGun)
        {
            a.Intent.Fire = GunTrigger(a, fire, hold, yawError, pitchError, distance);
            return; // a gun has no feet and never reloads
        }
        if (fire)
        {
            // Held trigger up close, bursts further out, a few rounds at a
            // time far away. (2026-11-18): the
            // close-range hold takes BurstDiscipline too — a 0-discipline
            // sprayer holds the trigger about 1.9 s, a 1.0 tapper about
            // 1.1 s — so fire% and ammo separate by bot at every range
            // (the mid band keeps its term; the far band already had one).
            // K2 (2026-11-26) adds the spray tail below for the low-skill
            // end; the population mean hold rises there, on purpose.
            if (a.Combat.BurstEnd == 0)
            {
                // K2 (2026-11-26): the bottom half of BurstDiscipline gets a
                // non-linear spray tail, so a Skill −2.3 bot holds the trigger
                // through a whole magazine at range while the middle still
                // bursts and the top taps. 0 at BurstDiscipline 0.5 and above;
                // the tail lengths are [guess] until K5.
                float bd = a.Hands.BurstDiscipline;
                float spray = MathF.Pow(MathF.Max(0f, 0.5f - bd) * 2f, 2f);
                a.Combat.BurstEnd = _now + (distance < Ctx.ByGun(a, 15f) ? 1.5f * (1.25f - 0.5f * bd) + 1.2f * spray
                    : distance < LongRange(a) ? 1.15f - 0.35f * bd + 1.2f * spray
                    : 0.12f + 0.25f * (1 - bd) + 2.6f * spray);
            }
            else if (_now >= a.Combat.BurstEnd)
            {
                a.Combat.PauseUntil = _now + (distance < LongRange(a) ? a.SimRng.Range(0.12f, 0.35f) : a.SimRng.Range(0.3f, 0.7f));
                a.Combat.BurstEnd = 0;
            }
            fire = _now >= a.Combat.PauseUntil;
        }
        a.Intent.Fire = fire;
        // Causal rookie mistake: reloading prematurely in the open with an enemy in sight [guess: <= 8 rounds];
        // veterans break to cover first (VeteranBreakOff).
        bool rookieOpenReload = !Ctx.K3Off && a.Mind.Savvy < 0.3f && a.Reserve > 0 && a.Ammo > 0 && distance > Ctx.ByGun(a, 8f)
            && a.Ammo <= (MagazineOf(a) is > 0 and var magazine ? MathF.Min(8f, 0.4f * magazine) : 8f);
        if (rookieOpenReload && !a.Intent.Reload)
            Stats.Mistakes++;
        a.Intent.Reload = a.Ammo == 0 || rookieOpenReload;
        if (SnapReloads(a)) // ShooterModule.Thinking.cs
        {
            a.Intent.Reload = true;
            a.Intent.Fire = false;
        }

        bool marksman = a.Gear is { } marksmanKit && marksmanKit.Kit.Role == KitRole.Marksman;

        // Swap to sidearm under pressure instead of dry-reloading in front of an enemy.
        bool swapSpecialist = a.Mind.HasSignature("pistol_swapper") || a.Mind.Archetype == PlayArchetype.Duelist;
        float swapRange = Ctx.ByGun(a, swapSpecialist ? 22f : 18f);
        if (Ctx.BitSwapWeapon != 0 && a.Ammo == 0 && !a.Combat.UsingSidearm && distance < swapRange && _now >= a.Combat.NextSwapAt)
        {
            a.Combat.NextSwapAt = _now + 1.5;
            float swapChance = swapSpecialist ? 0.95f : Math.Clamp(0.25f + 0.60f * a.Mind.Savvy, 0.15f, 0.90f);
            if (a.SimRng.NextFloat() < swapChance)
            {
                a.Combat.SwapWeaponUntil = _now + 0.12;
                a.Combat.NextSwapAt = _now + 2.0;
                a.Combat.UsingSidearm = true;
                a.Intent.Reload = false;
            }
        }
        if (_now < a.Combat.SwapWeaponUntil)
        {
            a.Intent.SwapWeapon = true;
            a.Intent.Fire = false;
            a.Intent.Reload = false;
        }

        // Melee strike at point-blank range.
        bool knifeReach = Ctx.BitMelee != 0 && distance < MeleeReach;
        if (knifeReach && MathF.Abs(yawError) < 0.7f)
        {
            if (_now < a.Combat.MeleeUntil)
            {
                a.Intent.Melee = true;
                a.Intent.Fire = false;
                a.Intent.Aim = false;
            }
            else if (_now >= a.Combat.NextMeleeAt)
            {
                a.Combat.NextMeleeAt = _now + 0.95;
                // [guess] Panic/close-quarters melee likelihood.
                if (a.Ammo == 0 || distance < 1.8f || a.SimRng.NextFloat() < Math.Clamp(0.35f + 0.25f * a.Mind.Aggression, 0.20f, 0.85f))
                {
                    a.Combat.MeleeUntil = _now + 0.14;
                    a.Intent.Melee = true;
                    a.Intent.Fire = false;
                    a.Intent.Aim = false;
                }
            }
        }

        if (_now >= a.Combat.StrafeUntil)
        {
            float habit = camping ? a.Mind.StrafeHabit * 0.3f : MathF.Max(PaceT.StrafeMin, a.Mind.StrafeHabit);
            a.Combat.StrafeDirection = a.SimRng.NextFloat() > habit ? 0 : a.SimRng.NextFloat() < 0.5f ? -1 : 1;
            a.Combat.StrafeUntil = _now + a.SimRng.Range(0.4f, 1.4f);
        }
        if (a.Combat.StrafeDirection != 0 && !Nav.MapOnFloor(new Vector3(position + right * a.Combat.StrafeDirection * 1.2f, me.Z)))
            a.Combat.StrafeDirection = -a.Combat.StrafeDirection;
        bool assaultAdvance = !camping && !marksman && AssaultAdvancing(a, position)
            && !(a.Ammo == 0 && a.Reserve > 0 && !a.Combat.UsingSidearm);
        // The kit profile may set the fight range: a long primary fights far, a close one close.
        float preferred = OwnRange(a, a.Gear is { } kit && kit.Kit.PreferredRange > 0f ? kit.Kit.PreferredRange : Ctx.ByGun(a, a.Mind.PreferredRange), marksman);
        float stylePressure = 0f;
        Vector2 move = SignaturesOn
            ? ComputeFightMove(a, ref me, ref track, new FightGround(position, forward, right, distance, preferred, camping, marksman, knifeReach, assaultAdvance, seesShot), out stylePressure)
            : FightMoveAsBefore(a, ref me, ref track, position, forward, right, distance, preferred, camping, marksman, knifeReach, assaultAdvance, seesShot, ref stylePressure);
        if (sneaks)
            (move, stylePressure, assaultAdvance) = (forward, 0.7f, false); // up behind them, not at a run
        if (a.Combat.HasCover && a.Combat.CoverPeeking)
        {
            if (move.LengthSquared() > 0.01f)
            {
                a.Intent.Move = Vector2.Normalize(move);
                a.Intent.Speed = 1;
            }
        }
        else if (move.LengthSquared() > 0.01f)
            FightMove(a, ref me, position, move, right,
                a.Ammo == 0 && !a.Combat.UsingSidearm ? 1f : assaultAdvance ? MathF.Max(FightPressure(a), 0.92f) : stylePressure > 0f ? stylePressure : FightPressure(a),
                canShoot: a.Ammo > 0 && !assaultAdvance);

        // ADS beyond hipfire range, when camping, or peeking cover (not while reloading/swapping/meleeing).
        if (Ctx.BitAim != 0 && a.Ammo > 0 && !a.Intent.Reload && !a.Intent.Melee && !a.Intent.SwapWeapon && !a.Intent.Sprint)
        {
            // [guess] Disciplined / skilled players ADS closer; bold hipfire further.
            float duelistTrim = (a.Mind.Archetype == PlayArchetype.Duelist || a.Mind.Skill > 1.2f) ? 3f : 0f;
            float hipRange = marksman ? 4f : Math.Clamp(12f - 2.5f * a.Mind.DisciplineTrait + 2.5f * a.Mind.BoldnessTrait - duelistTrim, 5f, 18f);
            a.Intent.Aim = distance >= hipRange || camping || (a.Combat.HasCover && a.Combat.CoverPeeking);
        }

        // drop_shotter signature: drops to crouch/prone in close-to-mid open duels.
        if (!a.Combat.HasCover && a.Ammo > 0 && distance < Ctx.ByGun(a, 18f) && (Ctx.BitProne != 0 || Ctx.BitCrouch != 0)
            && a.Mind.HasSignature("drop_shotter") && _now >= a.Combat.NextDropShotAt)
        {
            a.Combat.DropShotUntil = _now + a.SimRng.Range(1.2f, 2.2f);
            a.Combat.NextDropShotAt = _now + 5.0;
        }
        bool dropShotting = _now < a.Combat.DropShotUntil && !a.Intent.Melee && !a.Intent.Sprint;

        // Steady posture when drop-shotting, holding/camping, or long-range braced.
        if (dropShotting || ((camping || (distance > Ctx.ByGun(a, 25f) && a.Intent.Speed < 0.2f && a.Mind.DisciplineTrait > 0.2f))
            && !a.Intent.Melee && !a.Intent.Sprint))
        {
            if (Ctx.BitProne != 0 && (dropShotting || (marksman && distance > Ctx.ByGun(a, 35f))))
                a.Intent.Prone = true;
            else if (Ctx.BitCrouch != 0)
                a.Intent.Crouch = true;
        }
    }
    /// <summary>Where the feet went in a fight before V2-E: each rule over the last (<see cref="IndividualityTuning.StickySignatures"/> off).</summary>
    private Vector2 FightMoveAsBefore(Agent a, ref EntityRecord me, ref Track track, Vector2 position, Vector2 forward, Vector2 right, float distance, float preferred,
        bool camping, bool marksman, bool knifeReach, bool assaultAdvance, bool seesShot, ref float stylePressure)
    {
        Vector2 move = right * a.Combat.StrafeDirection * 0.9f;
        // At arm's length in a game with a knife: no circling strafe (it swung
        // the aim past them and kept the range at the knife's edge); a step in
        // for the strike instead (2026-12-14) [guess: how much].
        if (knifeReach && a.Ammo > 0)
            move = forward * 0.4f;
        else if (a.Mind.KnifeGrind && distance < KnifeRushM)
            move = forward; // grinding knife kills: in for the knife
        if (distance > preferred && !camping)
            // Relationship web (MindSystem.Relations.cs): against a
            // respected enemy the bot closes a little less, so it holds its
            // preferred range a touch further out.
            move += forward * 0.8f * a.Mind.MoodPushMult * a.Mind.RespectCautionMult(track.Entity);
        else if (distance < 6f && !knifeReach && !a.Mind.KnifeGrind && !assaultAdvance)
            // Inside 6 m it gives a little ground — but not at arm's length in
            // a game with a knife: there a person turns and strikes, and a
            // bot backing off while it turned never got the knife in
            // (2026-12-14; Close_quarters_enemy_triggers_melee_and_deals_damage).
            move -= forward * 0.6f;
        if (assaultAdvance)
        {
            ref Site s = ref _sites[a.Objectives.Site];
            if (Vector2.DistanceSquared(position, s.Stand) > s.Radius * s.Radius)
            {
                Vector2 steerPt = Nav.SiteFlow(a.Objectives.Site, a.Team).SteerPoint(new Vector3(position, me.Z));
                Vector2 toSite = steerPt - position;
                if (toSite.LengthSquared() < 0.04f)
                    toSite = s.Stand - position;
                if (toSite.LengthSquared() > 0.01f)
                {
                    Vector2 objDir = Vector2.Normalize(toSite);
                    float strafeWeight = (Ctx.Pushing(a) || a.Mind.MannerNow == AttackManner.Rush) ? 0.25f : 0.35f;
                    move = right * a.Combat.StrafeDirection * strafeWeight + objDir * CommitT.AssaultAdvanceBias;
                    Stats.AssaultAdvanceTicks++;
                }
            }
        }
        // Pushing an objective: a player whose fight is
        // at the thing it was sent to take fights its way in — a nudge
        // toward the objective while the target stands near it. Without it
        // the attacker holds its preferred range 20–40 m out for the whole
        // fight, dies there, respawns, and the last 20 m to the console
        // never happens (measured on one level:
        // team-0 attackers reached 24–44 m of C and not one of them the
        // console in 500 s, while the tree got 92 s within 9 m and
        // armed C at 350 s).
        else if (PlaysSite(a) && StanceOf(a.Objectives.Site, a.Team) == Stance.Take && !marksman
            && Vector2.DistanceSquared(track.Position, _sites[a.Objectives.Site].Position) < Ctx.BySite(_sites[a.Objectives.Site], 25f) * Ctx.BySite(_sites[a.Objectives.Site], 25f))
            move += forward * 0.5f;
        // Its own way of fighting (ShooterModule.FightStyles.cs), where nothing above has the feet already.
        if (Mind.PlansOn && !camping && !marksman && !assaultAdvance && !knifeReach && !a.Mind.KnifeGrind && !a.Combat.HasCover && !Finishing(a, track))
            StyleFeet(a, ref me, ref track, position, forward, right, distance, preferred, ref move, ref stylePressure);
        // A marksman keeps the gun's range: caught much closer than the
        // profile wants, it gives ground rather than brawl with a rifle. The
        // objective nudge above is skipped for it, or the two cancel
        // ([guess] the shares).
        if (marksman && distance < preferred * 0.55f && !camping)
            move -= forward * 1.0f;
        // Caught with an empty magazine: the gun is down, so
        // it gives ground and sidesteps while it reloads, not stand there.
        if (a.Ammo == 0 && a.Reserve > 0 && !a.Combat.UsingSidearm)
        {
            float side = a.Combat.StrafeDirection != 0 ? a.Combat.StrafeDirection : (a.Slot & 1) == 0 ? 1f : -1f;
            move = -forward * 0.8f + right * side * 0.6f;
            if (!Nav.MapOnFloor(new Vector3(position - forward * 1.2f, me.Z)))
                move = right * side;
        }
        // Feet planted for a long shot (ShooterModule.Steady.cs); not when it is pushing on, or has nothing in the gun.
        else if (!assaultAdvance && !knifeReach && !a.Mind.KnifeGrind && !Ctx.Pushing(a) && PlantsFeet(a, distance, seesShot))
            move = default;
        // Out on a peek from cover: it holds the edge it
        // stepped out to, no strafing or closing in; then ducks back.
        if (a.Combat.HasCover && a.Combat.CoverPeeking)
        {
            Vector2 edge = new Vector2(a.Combat.CoverPeekPoint.X, a.Combat.CoverPeekPoint.Y) - position;
            move = edge.LengthSquared() > 0.5f ? Vector2.Normalize(edge) * 0.6f : default;
        }
        return move;
    }

    /// <summary>How often an unchanged step is checked again, seconds.</summary>
    private const float StepRecheck = 0.25f;
    /// <summary>After this long with the enemy out of sight, seconds, the feet stop strafing [guess].</summary>
    private const float LostStrafeSeconds = 1.0f;
    /// <summary>The fight move angle's drift: spread (radians, about 14 degrees) and how slowly it wanders (s) [guess].</summary>
    private const float StepDriftSigma = 0.25f, StepDriftTau = 2.5f;

    /// <summary>How hard the thumb pushes in a fight: under full most of the time, drifting with the pace [guess].</summary>
    private float FightPressure(Agent a) =>
        Math.Clamp(0.72f + 0.2f * a.Mind.Aggression + 1.6f * a.Nav.PaceDrift, PaceT.FightPaceMin, 1f);

    /// <summary>
    /// Sets the fight's move: <paramref name="move"/> turned by the drifting
    /// angle, at <paramref name="pressure"/>; never into a blocked step. A
    /// blocked step is slid round (the strafe's side first), backed off from,
    /// or, for a bot that can shoot and is not pushy, simply stood on, and that
    /// answer is kept for a moment so the feet do not hunt.
    /// </summary>
    private void FightMove(Agent a, ref EntityRecord me, Vector2 position, Vector2 move, Vector2 right, float pressure, bool canShoot)
    {
        move = Ctx.NotUnderThem(a, me, position, move);
        float len = move.Length();
        if (len < 0.1f)
            return;
        Vector2 dir = Rotate(move / len, a.Nav.StepDrift);
        if (_now < a.Nav.StepFixUntil)
        {
            if (a.Nav.StepFix == default)
                return; // standing to shoot
            if (Nav.StepOpen(position, me.Z, a.Nav.StepFix, a.Team))
            {
                a.Intent.Move = a.Nav.StepFix;
                a.Intent.Speed = pressure;
                return;
            }
            a.Nav.StepFixUntil = 0;
        }
        bool open;
        if (_now < a.Nav.StepCheckAt && Vector2.Dot(dir, a.Nav.StepCheckDir) > 0.94f)
            open = a.Nav.StepCheckOpen;
        else
        {
            open = Nav.StepOpen(position, me.Z, dir, a.Team);
            a.Nav.StepCheckAt = _now + StepRecheck;
            a.Nav.StepCheckDir = dir;
            a.Nav.StepCheckOpen = open;
        }
        if (open)
        {
            a.Intent.Move = dir;
            a.Intent.Speed = pressure;
            return;
        }
        // Blocked. Stand and shoot, by persona: the steadier the player, the
        // likelier it just plants its feet when it has the shot.
        a.Nav.StepFixUntil = _now + a.SimRng.Range(0.6f, 1.4f);
        a.Nav.StepFix = default;
        if (canShoot && a.SimRng.NextFloat() < 0.65f - 0.5f * a.Mind.Aggression)
            return;
        float side = Vector2.Dot(dir, right) >= 0 ? 1f : -1f;
        if (a.Combat.StrafeDirection != 0)
            side = a.Combat.StrafeDirection;
        foreach (float turn in SlideTurns)
        {
            Vector2 c = Rotate(dir, side * turn);
            if (Nav.StepOpen(position, me.Z, c, a.Team))
            {
                a.Nav.StepFix = c;
                a.Intent.Move = c;
                a.Intent.Speed = pressure;
                return;
            }
        }
        // Nothing round it either way: stand (StepFix stays zero).
        a.Combat.StrafeDirection = 0;
    }

    /// <summary>The turns tried, in order, to get round a blocked fight step: the near side, the far side, back off (radians).</summary>
    private static readonly float[] SlideTurns = [-0.8f, 0.8f, -1.57f, 1.57f, 2.4f, -2.4f, 3.14f];

    internal void Travel(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (WaitsInHiding(a, ref me, position)) // ShooterModule.SideQuests.cs
            return;
        bool investigating = a.Goal == Goal.Investigate;
        // Where it expects an enemy at the end of this stretch: walks the last of it, eyes on that spot.
        Vector2? closingOn = investigating ? a.Nav.PathGoal : a.Goal == Goal.Hunt && !a.Hunting.HasVia && a.Hunting.Reason != HuntReason.Company ? a.Hunting.Point : null;
        if (!a.Nav.HasSteer || _now >= a.Nav.SteerRefreshAt || Vector2.DistanceSquared(position, a.Nav.Steer) < 1.44f)
        {
            if (a.Goal == Goal.Hunt)
            {
                if (!HuntSteer(a, position))
                {
                    a.NeedsDecision = true;
                    return;
                }
            }
            else if (a.Goal == Goal.Guard)
            {
                if (!a.Objectives.HasPost || !RouteTo(a, position, a.Objectives.PostPoint, a.Objectives.PostZ))
                {
                    // No way to that post: another is drawn; three in a row and the structure is left a while (ShooterModule.Front.cs).
                    a.Objectives.HasPost = false;
                    a.NeedsDecision = true;
                    if (++a.Objectives.HoldRouteFails >= 3)
                    {
                        a.Objectives.HoldRouteFails = 0;
                        a.Work.NoRouteSite = a.Objectives.HoldSite;
                        a.Work.NoRouteUntil = _now + 30;
                        a.Objectives.HoldSite = -1;
                        a.Objectives.HoldReviewAt = _now + 10;
                        SetGoal(a, Goal.None);
                    }
                    return;
                }
                a.Objectives.HoldRouteFails = 0;
            }
            else if (a.Goal == Goal.Camp)
            {
                if (a.Camping.Spot < 0 || !RouteTo(a, position, Ctx.CampPoints![a.Camping.Spot].Position, _map.PointAt(Ctx.CampPoints[a.Camping.Spot]).Z))
                {
                    Ctx.EndCamp(a);
                    return;
                }
            }
            else if (a.Goal == Goal.Repair)
            {
                if (!RepairSteer(a, position))
                {
                    SetGoal(a, Goal.None);
                    a.NeedsDecision = true;
                    return;
                }
            }
            else if (a.Goal == Goal.Mount)
            {
                if (!Vehicles.MountSteer(a, position))
                    return;
            }
            else if (a.Goal == Goal.Charge)
            {
                if (!ChargeSteer(a, position))
                {
                    EndCharge(a);
                    return;
                }
            }
            else if (a.Goal == Goal.Resupply)
            {
                if (!SupplySteer(a, position))
                {
                    EndSupply(a);
                    return;
                }
            }
            else if (a.Goal == Goal.Carry)
            {
                if (!CarrySteer(a, position))
                {
                    SetGoal(a, Goal.None);
                    a.NeedsDecision = true;
                    return;
                }
            }
            else if (a.Goal == Goal.Assist)
            {
                if (!AssistSteer(a, position))
                {
                    SetGoal(a, Goal.None);
                    a.NeedsDecision = true;
                    return;
                }
            }
            else if (investigating)
            {
                if (a.Nav.Path.Count == 0 || !FollowPath(a, position))
                {
                    // No route, or knocked off it: ask for a new one from here.
                    ForgetInvestigateRoute(a);
                    a.NeedsDecision = true;
                    return;
                }
                if (a.Nav.PathIndex == a.Nav.Path.Count - 1 && Vector2.DistanceSquared(position, a.Nav.Steer) < 4f)
                {
                    // Got there and nobody is here. Let it go.
                    if (a.TargetTrack >= 0 && a.Perception.Tracks[a.TargetTrack].State == TrackState.Lost)
                        a.Perception.Tracks[a.TargetTrack].State = TrackState.Free;
                    a.NeedsDecision = true;
                    return;
                }
            }
            else if (a.Goal == Goal.Objective && a.Line.There)
            {
                // To its place at the line before the objective (NavigationSystem.Routes.cs).
                if (!RouteTo(a, position, a.Line.Place, a.Line.PlaceZ))
                {
                    a.Line.Until = 0;
                    a.Nav.Steer = position;
                }
            }
            else if (a.Goal == Goal.Objective && OwnWayToSite(a, position, me.Z))
            {
                // Its own way there (NavigationSystem.Routes.cs).
            }
            else if (a.Goal == Goal.Objective && WayInSteer(a, position, me.Z))
            {
                // On its own way in: steered by the route there.
            }
            else if (a.Nav.Flow is not null)
            {
                // Its friend has moved on to somewhere else (ShooterModule.Company.cs).
                if (a.Goal == Goal.Roam && a.Mind.CompanyLead is { Goal: Goal.Roam, Objectives.RoamTarget: >= 0 } friend && friend.Objectives.RoamTarget != a.Objectives.RoamTarget
                    && !float.IsInfinity(Nav.RoamFlow(a.Team)[friend.Objectives.RoamTarget].DistanceFrom(new Vector3(position, me.Z))))
                    PickRoamTarget(a, position, own: false);
                a.Nav.Steer = a.Nav.Flow.SteerPoint(new Vector3(position, me.Z));
                if (a.Goal == Goal.Roam && Vector2.DistanceSquared(position, a.Nav.Flow.Target) < 6f * 6f)
                {
                    PickRoamTarget(a, position, own: true); // got there; somewhere else next
                    ConsiderCamping(a, position);
                }
            }
            a.Nav.HasSteer = true;
            EaseForCompany(a, position); // ShooterModule.Company.cs
            // Ambient company (SocialGroupSystem.cs): the drift toward a
            // distant living mate is read here, on the steering-refresh
            // cadence, never per tick. Chasing is excluded outright
            // (Investigate), and a hunt keeps its own last stretch — inside
            // HuntSearchRange of the believed position the hunt's destination
            // wins, the drift rides the leg only (measured in the wild:
            // bending the final approach too cost company and population
            // both). Everything else that reaches Travel is just travel:
            // Roam, GoZone, the Objective's walk (PlaySite stands to work
            // without Travel, so a worker is exempt), and fighting (Engage)
            // and cover never come here.
            a.Social.CompanyDrift = a.Goal == Goal.Investigate
                || a.Goal == Goal.Hunt
                    && Vector2.DistanceSquared(position, a.Hunting.Point) <= HuntSearchRange * HuntSearchRange
                ? default : a.Mind.PartyDrift(position);
            // Squadmates keep loosely near a leader whose order they follow (ShooterModule.Leaders.cs).
            if (a.Social.CompanyDrift == default && a.Goal != Goal.Investigate)
                a.Social.CompanyDrift = LeaderDrift(a, position);
            // How long a steering point is held before the next look: the
            // persona's repath delay (0.25–1.1 s). Slow repathers overshoot
            // corners.
            // Its own way (NavigationSystem.Routes.cs) keeps close to corners and is cheap to look at again.
            a.Nav.SteerRefreshAt = _now + (a.Way.Points.Count > 0 ? MathF.Min(a.Mind.RepathTau, 0.4f) : a.Mind.RepathTau);
            LookForCorner(a, ref me, position, closingOn is not null);
        }

        Vector2 to = a.Nav.Steer - position;
        float length = to.Length();
        // No way from here (the statues): the field gives
        // the bot's own spot as the way on when that spot has no route, such
        // as a body pressed into the foot of a ledge whose cell is the top's.
        // It used to stand there for minutes, eyes frozen, the stuck check
        // never reached. Step to the nearest spot beside it that has one.
        if (length < 0.05f)
        {
            a.Nav.NoWayAt = _now; // ShooterModule.Stranded.cs
            // With no such spot, its goal may have no route from here while
            // another has one: choose again (once a second).
            // A step off that has not freed it twice running is not tried
            // again: it re-decides instead (live: one bot stepped toward a
            // drop the mesh has no link down, 3,500 times, 800 stucks).
            if (a.Nav.StuckRun < 2 && WayOff(a, me.Z, position, out Vector2 off))
            {
                Stats.NoRouteSteps++;
                a.Nav.Steer = off;
                to = off - position;
                length = to.Length();
            }
            else if (a.Goal == Goal.Objective && PlaysSite(a))
            {
                // Attacker/defender standing still far short of an objective via flow: try A* path directly,
                // and if still unreachable mark this site temporarily skipped so Decide moves on cleanly.
                // No walk at all on the objective's own field from here (2026-12-21): a search finds none either.
                bool walk = float.IsFinite(Nav.SiteFlow(a.Objectives.Site, a.Team).DistanceFrom(Feet(a)));
                if (!walk)
                    Stats.RouteNoWalk++;
                if (walk && RouteTo(a, position, _sites[a.Objectives.Site].Stand, _sites[a.Objectives.Site].StandZ) && a.Nav.Path.Count > 0)
                {
                    FollowPath(a, position);
                    to = a.Nav.Steer - position;
                    length = to.Length();
                }
                else if (TryTaskBlockingBarrier(a, Feet(a), new Vector3(_sites[a.Objectives.Site].Stand, _sites[a.Objectives.Site].StandZ)))
                {
                    return;
                }
                else
                {
                    a.Objectives.NoRouteObjectiveSite = a.Objectives.Site;
                    a.Objectives.NoRouteObjectiveUntil = _now + 15.0;
                    Stats.ObjectiveNoRouteFallbacks++;
                    a.Nav.HasSteer = false;
                    a.NeedsDecision = true;
                }
            }
            else if (a.Goal == Goal.GoZone && (uint)a.Objectives.Zone < (uint)_zones.Length
                && TryTaskBlockingBarrier(a, Feet(a), new Vector3(_zones[a.Objectives.Zone].Position, _zones[a.Objectives.Zone].Height)))
            {
                return;
            }
            else if (_now >= a.Nav.NoWayDecideAt)
            {
                a.Nav.NoWayDecideAt = _now + 1;
                a.Nav.HasSteer = false;
                a.NeedsDecision = true;
            }
        }
        if (length < 0.05f)
            return;
        Vector2 direction = to / length;
        // Travel texture, Roam and Hunt only so nothing
        // here touches a fight: the bot's own pace, a heading wobble sized by
        // persona, a slowly wandering line, and soft spacing to a teammate
        // alongside (worked out once per decision, never per tick).
        bool textured = a.Goal is Goal.Roam or Goal.Hunt;
        // On the way to an objective only the soft spacing applies, not the
        // wandering texture: nobody dawdles on the way to work.
        if (a.Goal == Goal.Objective && a.Nav.SpacingBias.LengthSquared() > 0.001f)
        {
            Vector2 spaced = Vector2.Normalize(direction + a.Nav.SpacingBias * 0.5f);
            if (Nav.MapOnFloor(new Vector3(position + spaced * 2f, me.Z)))
                direction = spaced;
        }
        if (textured)
        {
            float dt = Ctx.TickDt;
            Vector2 raw = direction;
            Vector2 wander = Wandering(a);
            Vector2 right = new(direction.Y, -direction.X);
            // Quirks that lean on the wander itself, sampled on the
            // steering-refresh cadence, never per tick:
            // wall_hugger biases the wander toward the nearer wall, so the
            // bot skims wall lines and building edges; zigzag_open sways
            // deliberately on open ground (period and reach per bot, from
            // the persona seed) and walks normally in corridors.
            if ((a.Mind.Has("wall_hugger") || a.Mind.Has("zigzag_open")) && _now >= a.Quirk.WanderSampleAt)
            {
                a.Quirk.WanderSampleAt = _now + a.Mind.RepathTau;
                Mind.SampleSides(a, position, me.Z, direction);
            }
            if (a.Mind.Has("wall_hugger") && a.Quirk.WallSide != 0)
                wander += right * a.Quirk.WallSide * MathF.Min(0.5f, 2.5f * a.Mind.Wander);
            if (a.Mind.Has("zigzag_open") && a.Quirk.ZigOpen)
            {
                // The reach is drawn as metres of line either side of the
                // straight way; as a share of the steer direction that is
                // about reach / 12 [guess at the mapping]. Raised twice
                // (2026-11-18, repair): at 4–8 m the sway sat
                // inside the wander noise in the wild (carriers' sd 1.6–3.1
                // m, controls 2.2–3.6 m); the drawn 9–16 m reach over a
                // 2–3.5 s period measures the carriers' sway ~1.5× the
                // others' on open ground while the blind-corner machinery
                // still reads through it. Corridors are unchanged (the
                // ZigOpen test above, and the wall check below).
                float period = a.Mind.Own("quirk_peek_period", 2f, 3.5f);
                float reach = a.Mind.Own("quirk_peek_reach", 9f, 16f);
                a.Quirk.ZigPhase = (a.Quirk.ZigPhase + 2 * MathF.PI * dt / period) % (2 * MathF.PI);
                wander += right * MathF.Sin(a.Quirk.ZigPhase) * reach / 12f;
            }
            direction = Vector2.Normalize(direction + wander);
            if (a.Nav.SpacingBias.LengthSquared() > 0.001f)
                direction = Vector2.Normalize(direction + a.Nav.SpacingBias * 0.5f);
            float wobble = a.SimRng.Gaussian() * a.Hands.HeadingNoise * MathF.Sqrt(dt);
            float ca = MathF.Cos(wobble), sa = MathF.Sin(wobble);
            direction = new Vector2(direction.X * ca - direction.Y * sa, direction.X * sa + direction.Y * ca);
            // Texture never steers into a wall: if the blended direction has
            // no floor a step ahead, walk the plain way and let the wobble
            // live on open ground only.
            if (!Nav.MapOnFloor(new Vector3(position + direction * 2f, me.Z)))
                direction = raw;
        }
        // Ambient company drift (SocialGroupSystem.cs): a gentle lean
        // toward a distant living mate, blended after the wander so the road
        // still goes to the goal — a bend of at most PartyDriftLean of the
        // direction, never a retarget. Roam and Hunt get it inside the
        // texture above; GoZone and the Objective's walk get it here. Like
        // every texture term it never steers off the floor.
        bool ownWalk = WalksOwnWay(a, position);
        Vector2 way = direction; // the eyes stay on the way there while the feet drift off it
        if (ownWalk)
        {
            Stats.OwnWalkTicks++;
            // Its own line until the wedged-check says the way is tight.
            if (a.Nav.StuckRun == 0)
                direction = a.Mind.OwnWalkLine(position, me.Z, direction);
        }
        if (a.Social.CompanyDrift.LengthSquared() > 0.0001f)
        {
            Vector2 leaned = Vector2.Normalize(direction + a.Social.CompanyDrift);
            if (Nav.MapOnFloor(new Vector3(position + leaned * 2f, me.Z)))
                direction = leaned;
        }
        Mind.ApplyTagAlong(a, ref me, position, ref direction);
        // Sprint is a choice, not the default: near a believed
        // enemy, near where the team lately met one, while rattled, or walking
        // in to a camp spot, a player is careful — jog. Also a short pause now
        // and then on a quiet way, to look a corner or vantage over.
        // map_gazer: its stop is over — one sharp turn to a fresh
        // heading, and the next roam pick is biased that way.
        if (a.Quirk.GazerPause && a.Goal == Goal.Roam && _now >= a.Quirk.GazerUntil)
        {
            a.Quirk.GazerPause = false;
            a.Quirk.GazerTurnUntil = _now + 0.8;
            a.Nav.HasSteer = false;
            PickRoamTarget(a, position, own: true, new Vector2(MathF.Cos(a.Quirk.GazerTurnYaw), MathF.Sin(a.Quirk.GazerTurnYaw)));
        }
        bool pausing = (a.Goal == Goal.Roam || ownWalk) && _now < a.Nav.RoamPauseUntil;
        // 2026-11-24: the funnel beat (CheckStuck sets it) — standing is
        // not being stuck either.
        bool funnel = a.Goal == Goal.Objective && _now < a.Objectives.FunnelStandUntil;
        // wingman_waiter: pauses briefly when a teammate is close behind so pairs push together.
        if (a.Goal is Goal.Roam or Goal.GoZone or Goal.Objective && !pausing && !funnel
            && !a.Social.LoneWolf && a.Mind.HasSignature("wingman_waiter") && _now >= a.Combat.NextWingmanWaitAt
            && a.Combat.Suppression <= 0 && !SeesAnyone(a))
        {
            a.Combat.NextWingmanWaitAt = _now + 18.0;
            for (int i = 0; i < _agents.Count; i++)
            {
                Agent mate = _agents[i];
                if (mate == a || !mate.Alive || mate.EntityIndex < 0 || mate.Team != a.Team)
                    continue;
                Vector2 rel = PositionOf(mate.EntityIndex) - position;
                float d2 = rel.LengthSquared();
                if (d2 is >= 25f and <= 400f && Vector2.Dot(rel, direction) < -2f)
                {
                    a.Combat.WingmanWaitUntil = _now + a.SimRng.Range(1.5f, 2.8f);
                    break;
                }
            }
        }
        bool wingmanWait = _now < a.Combat.WingmanWaitUntil && !SeesAnyone(a);
        bool forFriends = _now < a.Social.CompanyWaitUntil && a.Social.CompanyEases && !SeesAnyone(a);
        bool blind = a.Nav.CornerAhead && !pausing && Vector2.DistanceSquared(position, a.Nav.CornerAt) < CornerReach * CornerReach;
        bool called = (TiersOn && a.Mind.Newcomer || blind && ThinksOn) && (Ctx.Pushing(a) || InSmokeSurge(a, position));
        bool atCorner = AtTheCorner(a, position, blind, called, out bool runsRound); // ShooterModule.Thinking.cs
        bool standing = pausing || funnel || wingmanWait || forFriends || atCorner;
        if (standing)
        {
            // Standing to look is not being stuck.
            a.Nav.StuckReference = position;
            a.Nav.StuckCheckAt = _now + 1;
        }
        else
            CheckStuck(a, position, ref direction);
        a.Intent.Move = standing ? default : direction;
        // The bot's own pace on its own wandering legs —
        // Roam, Hunt, GoZone, Investigate — where a population spans about
        // 2:1 from slowest to fastest. Objective and camp approaches keep
        // the body's full speed: nobody dawdles on the way to work. A sprint
        // pushes the stick all the way (below); players below 0.8 take one
        // only now and then (before, they never did).
        bool ownLegs = a.Goal is Goal.Roam or Goal.Hunt or Goal.Investigate or Goal.GoZone;
        // A thumb, not a cruise control: the stick's tilt
        // drifts slowly round the bot's own pace (SpeedMult stays its centre;
        // the drift is advanced in Execute).
        // The median bot spent 48% of its moving time within 0.15 m/s of one
        // speed, and the slowest 75–85% at exactly 3.2 m/s. Full-stick bots
        // stay mostly at the top, as people with the stick pushed do.
        a.Intent.Speed = standing ? 0 : ownLegs ? Math.Clamp(a.Hands.SpeedMult + a.Nav.PaceDrift, PaceT.OwnPaceMin, 1f) : ownWalk ? a.Mind.OwnWalkPace : 1f;
        bool catchingUp = a.Goal == Goal.Hunt && a.Hunting.Reason == HuntReason.Company;
        if (catchingUp && !standing)
            a.Intent.Speed = 1f;
        else if (a.Social.CompanyEases)
            a.Intent.Speed = MathF.Min(a.Intent.Speed, 0.75f);
        // 2026-11-24: a rusher on its drive does not jog the last
        // stretch because it believes an enemy is about: the dumb, proud
        // push is the point, and it dies a lot for it. Fire it is actually
        // under still slows it (the first term).
        bool pushingApproach = Ctx.Pushing(a) || InSmokeSurge(a, position) || AssaultAdvancing(a, position);
        bool careful = pushingApproach
            ? a.Goal == Goal.Camp || (!Ctx.Pushing(a) && !InSmokeSurge(a, position) && a.Combat.Suppression >= _tuning.Combat.SuppressionPinned)
            : a.Combat.Suppression > PaceT.CarefulSuppression
                || Ctx.BelievedEnemyNear(a, position, PaceT.CarefulEnemyM, a.Mind.MemorySeconds)
                || a.Mind.EnemyKnownNear(position, PaceT.CarefulContactM, me.Z)
                || a.Goal == Goal.Camp;
        // Slow walkers sprint too, now and then (4–5 bots a
        // match never sprinted): below 0.8 the burst start is a roll (below).
        a.Intent.Sprint = !careful && !standing && !a.Social.CompanyEases
            && (closingOn is not { } end || Vector2.DistanceSquared(position, end) > PaceT.CloseInM * PaceT.CloseInM);
        // A blind corner close ahead: off the sprint and
        // slower, the more careful the player, to look round it first.
        bool corner = a.Nav.CornerAhead && !pausing && Vector2.DistanceSquared(position, a.Nav.CornerAt) < CornerReach * CornerReach
            && !runsRound && (!PaceT.RunCorners || !a.Intent.Sprint || RecentContactNear(a.Team, a.Nav.CornerFar, Scaled(10f), 3f, me.Z));
        if (corner)
        {
            a.Intent.Sprint = false;
            a.Intent.Speed = MathF.Min(a.Intent.Speed, Math.Clamp(0.6f + 0.3f * a.Mind.Aggression + a.Nav.PaceDrift, PaceT.CornerMin, 1f)); // the thumb drifts here too
            if (a.Mind.Individual && a.Mind.Familiarity < 0.3f)
                a.Intent.Speed *= 0.85f; // a map it does not know: slower round a blind corner (MindSystem.Tells.cs) [guess]
            if (Ctx.BitJump != 0 && a.Mind.HasSignature("jump_peeker") && _now >= a.Combat.JumpPeekCooldownUntil
                && RecentContactNear(a.Team, a.Nav.CornerFar, Scaled(20f), Ctx.ByLife(12f), me.Z))
            {
                a.Combat.JumpUntil = _now + 0.12;
                a.Combat.JumpPeekCooldownUntil = _now + 5.5;
            }
        }
        // prefire_corners: a short burst just before a blind
        // corner whose far leg the team lately met an enemy behind — no
        // history there, no burst; and not below six rounds in the magazine.
        bool prefiring = false;
        if (corner && a.Mind.Has("prefire_corners") && a.Ammo >= 6
            && RecentContactNear(a.Team, a.Nav.CornerFar, PrefireContactReach, PrefireContactWindow, me.Z))
        {
            if (_now >= a.Quirk.NextPrefireAt)
            {
                a.Quirk.NextPrefireAt = _now + a.SimRng.Range(2.5f, 4f);
                a.Quirk.PrefireUntil = _now + a.SimRng.Range(0.2f, 0.45f); // a 2–4 round burst at the sandbox rifle's pace
            }
            prefiring = _now < a.Quirk.PrefireUntil;
        }
        if (prefiring)
            a.Intent.Fire = true;
        // A look behind on a long quiet run, at a jog (only when rear is open and clear).
        bool lookingBack = false;
        if (closingOn is null && !corner && !pausing && a.Goal is not Goal.Camp)
        {
            if (_now >= a.Nav.NextLookBackAt)
            {
                float dur = a.SimRng.Range(0.4f, 0.8f);
                float jitter = a.SimRng.Gaussian() * 0.35f;
                float next = a.SimRng.Range(8f, 20f) / (0.5f + a.Mind.ScanHabit);
                float fwdYaw = ownWalk ? MathF.Atan2(way.Y, way.X) : MathF.Atan2(direction.Y, direction.X);
                float rearYaw = WrapAngle(fwdYaw + MathF.PI + jitter);
                bool applied = IsRearOpen(a, position, fwdYaw) && Nav.WallClearAt(new Vector3(position, me.Z + EyeHeight), rearYaw, FlowT.WallClearanceM);
                if (applied)
                {
                    a.Nav.LookBackUntil = _now + dur;
                    a.Nav.LookBackYaw = rearYaw;
                }
                a.Nav.NextLookBackAt = (applied ? a.Nav.LookBackUntil : _now) + next;
            }
            lookingBack = _now < a.Nav.LookBackUntil;
            if (lookingBack)
                a.Intent.Sprint = false;
        }
        if (Creeps(a, position)) // ShooterModule.SideQuests.cs
        {
            a.Intent.Sprint = false;
            a.Intent.Speed = MathF.Min(a.Intent.Speed, 0.6f);
        }
        NewcomerPace(a, hurried: called || catchingUp); // ShooterModule.Tiers.cs
        // Sprinting in bursts: people let go of the stick now
        // and then; a sprint lasts a few seconds, then a short jog.
        if (a.Intent.Sprint)
        {
            if (_now < a.Nav.SprintRestUntil)
                a.Intent.Sprint = false;
            else if (a.Nav.SprintSince == 0 && ownLegs && a.Hands.SpeedMult < 0.8f
                && a.SimRng.NextFloat() >= 1f - (1f - (0.15f + 0.35f * a.Mind.Aggression)) * PaceT.SprintPassUp) // [guess] a slow walker's appetite
            {
                a.Nav.SprintRestUntil = _now + a.SimRng.Range(4f, 10f);
                a.Intent.Sprint = false;
            }
            else if (a.Nav.SprintSince == 0 && ownWalk && a.Hands.SpeedMult < 0.8f && Ctx.IndivFloat(a) >= 0.35f + 0.4f * a.Mind.Aggression)
            {
                a.Nav.SprintRestUntil = _now + IndivRange(a, 2f, 5f);
                a.Intent.Sprint = false;
            }
            else if (a.Nav.SprintSince == 0)
            {
                a.Nav.SprintSince = _now;
                a.Nav.SprintBurst = a.SimRng.Range(3f, 7f) * (0.8f + 0.4f * a.Mind.Aggression) * PaceT.SprintLength;
            }
            else if (_now - a.Nav.SprintSince > a.Nav.SprintBurst)
            {
                a.Nav.SprintRestUntil = _now + a.SimRng.Range(0.5f, 1.5f) * PaceT.SprintRest;
                a.Nav.SprintSince = 0;
                a.Intent.Sprint = false;
            }
        }
        else if (_now >= a.Nav.SprintRestUntil)
            a.Nav.SprintSince = 0;
        // A sprint is a stick pushed all the way.
        if (a.Intent.Sprint)
            a.Intent.Speed = 1f;
        // On the run in a quick game: a jump now and then, on open floor and going straight.
        if (PaceT.RunHopS > 0 && Ctx.BitJump != 0 && a.Intent.Sprint && !corner && a.Nav.StuckRun == 0 && _now >= a.Combat.JumpPeekCooldownUntil)
        {
            // The first one only starts the count: a team that has just spawned does not jump as one.
            if (a.Combat.JumpPeekCooldownUntil > 0 && length > 8f && Nav.MapClearPath(new Vector3(position, me.Z), new Vector3(position + direction * 7f, me.Z), team: a.Team))
                a.Combat.JumpUntil = _now + 0.12;
            a.Combat.JumpPeekCooldownUntil = _now + a.SimRng.Range(0.5f, 1.8f) * PaceT.RunHopS * (1.4f - 0.8f * a.Mind.Aggression);
        }

        // Eyes: mostly where the feet are going, with the odd glance to the side.
        if (_now >= a.Nav.NextGlanceAt)
        {
            a.Nav.GlanceOffset = a.SimRng.Gaussian() * 0.6f * a.Mind.ScanHabit * (a.Intent.Sprint ? 0.3f : 1f);
            a.Nav.GlanceUntil = _now + a.SimRng.Range(0.4f, 1.0f);
            a.Nav.NextGlanceAt = a.Nav.GlanceUntil + a.SimRng.Range(1.5f, 5f) / (0.5f + a.Mind.ScanHabit);
            // Eyes that use height: a glance is not level
            // either, and some go up to a place ahead that can see the bot.
            float ahead = ownWalk ? MathF.Atan2(way.Y, way.X) : MathF.Atan2(direction.Y, direction.X);
            a.Nav.GlancePitch = a.SimRng.Gaussian() * 0.04f;
            a.Nav.GlanceHigh = a.SimRng.NextFloat() < 0.35f * a.Mind.ScanHabit
                && HighGlance(a, position, me.Z, ahead, 1.2f, out a.Nav.GlancePoint);
            if (ownWalk)
                Mind.MaybeStopOnTheWay(a);
            if (a.Goal == Goal.Roam && !a.Quirk.GazerPause)
            {
                // A pause on a quiet way, and longer the further the bot has
                // walked since the last one ("wait longer after a long move",
                // Chen 2008's ON/OFF rhythm). Same single draw as before; the
                // pressure saturates so late-life bots are not parked. Not
                // while a map_gazer stare is on: the lottery used to
                // overwrite the stare's own pause mid-stop, cutting it to an
                // ordinary 1–2 s and taking the sharp turn with it (the
                // review's "one that did not turn after").
                // RestLength: how long the bot's pauses at roam
                // points run — bold bots rest too little, patient ones too
                // long. Per-life noise from LifeRng, never Rng. Wanderers
                // (item E) loiter longer: part of the "plays for
                // fun, takes the scenic route" signature.
                //  texture (2026-11-18): the chance itself is the
                // bot's own too — RestRate (0.6–1.6, drawn at seating)
                // scales it, so a patient bot stops at most arrivals and a
                // bold one pushes on for minutes. The multiplier sits on
                // the chance, not the length, and keeps its mean at 1, so
                // the population's stops/min median holds while the spread
                // across bots widens (the shared lottery alone had stops
                // uniform across bots).
                float loiter = a.Mind.Archetype == PlayArchetype.Casual ? 1.5f : 1f;
                if (a.SimRng.NextFloat() < a.Mind.RestRate * (0.05f + 0.1f * a.Mind.ScanHabit)
                    * (0.3f + MathF.Min(a.Nav.PauseTravelled, 100f) / 50f) * a.Mind.MoodPauseMult * PaceT.Stops)
                {
                    a.Nav.RoamPauseUntil = _now + Math.Clamp(a.SimRng.LogNormal(a.Mind.RestLength * a.Mind.MoodRestMult, 0.55f) * loiter, 0.4f, 8f);
                    a.Nav.PauseTravelled = 0;
                }
            }
        }
        // map_gazer (repaired 2026-11-18): its own schedule, about
        // one stop a minute, drawn per life (QuirkRng) and checked on the
        // travel cadence — not a prize inside the glance refresh and the
        // roam-pause lottery (measured in the wild: 0–1 stops in ~9 alive
        // minutes, because the once-a-minute intent sat behind a roll that
        // rarely paid). Quiet means nobody believed to be right there — a
        // fresh believed enemy within 20 m suppresses the stare; the team
        // contact term that used to sit beside it never opened on a 63-bot
        // map (measured: 3 fires in 300 s across 4 carriers even after it
        // was loosened to 12 m). The stop itself is unchanged: 2–4 s dead
        // still, eyes slightly down, then one sharp 60–120° turn to a fresh
        // heading.
        if (a.Mind.Has("map_gazer") && a.Goal == Goal.Roam && !a.Quirk.GazerPause
            && _now >= a.Quirk.NextGazerAt && !Ctx.BelievedEnemyNear(a, position, Scaled(15f), 2f))
        {
            a.Quirk.NextGazerAt = _now + MathF.Max(15f, -60f * MathF.Log(1f - a.SimRng.NextFloat()));
            a.Quirk.GazerPause = true;
            a.Quirk.GazerYaw = MathF.Atan2(direction.Y, direction.X);
            a.Quirk.GazerTurnYaw = WrapAngle(a.Quirk.GazerYaw
                + (a.SimRng.NextFloat() < 0.5f ? -1f : 1f) * a.SimRng.Range(1.05f, 2.1f));
            a.Quirk.GazerUntil = _now + a.SimRng.Range(2f, 4f);
            a.Nav.RoamPauseUntil = a.Quirk.GazerUntil;
            a.Nav.PauseTravelled = 0;
        }
        a.Nav.PauseTravelled += MathF.Sqrt(me.Vx * me.Vx + me.Vy * me.Vy) * Ctx.TickDt;
        // The way it came, for a look back once it stops.
        if (me.Vx * me.Vx + me.Vy * me.Vy > 1f)
        {
            a.Nav.CameFromYaw = MathF.Atan2(-me.Vy, -me.Vx);
            a.Nav.CameFromSet = true;
        }
        a.Intent.HasLook = true;
        if (PaceT.EyesAhead && a.Intent.Sprint)
        {
            // Flat out: the eyes on the way there, or the body stops sprinting (PaceTuning.EyesAhead).
            float on = MathF.Atan2(direction.Y, direction.X);
            a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, on, TravelPitch(a, ref me, position, on));
        }
        else if (closingOn is { } spot && Vector2.DistanceSquared(position, spot) < Scaled(20f) * Scaled(20f))
        {
            // Eyes on where they are believed to be, at that floor's height (upstairs is up).
            float floor = investigating && a.TargetTrack >= 0 ? a.Perception.Tracks[a.TargetTrack].Height
                : a.Goal == Goal.Hunt ? a.Hunting.Z : me.Z;
            a.Intent.LookPoint = new Vector3(spot, floor + ChestHeight);
        }
        else if (a.Quirk.GazerPause && _now < a.Quirk.GazerUntil)
        {
            // map_gazer: for the length of the stare the eyes sit
            // slightly down and still, whatever the glance machinery drew.
            a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Quirk.GazerYaw,
                Math.Clamp(a.Hands.EyeLine - 0.12f, -MaxGazePitch, MaxGazePitch));
        }
        else if (_now < a.Quirk.GazerTurnUntil)
        {
            // map_gazer: the one sharp turn it makes moving on.
            a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Quirk.GazerTurnYaw, a.Nav.GazePitch);
        }
        else if (lookingBack)
        {
            a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Nav.LookBackYaw, a.Hands.EyeLine);
        }
        else if (corner)
        {
            // Eyes round the corner before the feet: 10 m down the far leg.
            Vector2 leg = a.Nav.CornerFar - a.Nav.CornerAt;
            Vector2 down = leg.LengthSquared() > 0.01f ? a.Nav.CornerFar + Vector2.Normalize(leg) * 10f : a.Nav.CornerFar;
            Vector2 round = down - position;
            a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, MathF.Atan2(round.Y, round.X), a.Nav.GazePitch);
        }
        else if (_now < a.Nav.GlanceUntil && a.Nav.GlanceHigh)
        {
            a.Intent.LookPoint = a.Nav.GlancePoint;
        }
        else
        {
            bool glancing = _now < a.Nav.GlanceUntil;
            float heading = ownWalk ? MathF.Atan2(way.Y, way.X) : MathF.Atan2(direction.Y, direction.X);
            // K3/N4: a veteran's eyes rest where an enemy will appear — where fire was
            // heard from, the team's freshest contact — not on the road ahead.
            if (!glancing && PreAimLook(a, position, me.Z) is { } preAim)
            {
                a.Intent.LookPoint = preAim;
                return;
            }
            float pitch = TravelPitch(a, ref me, position, heading) + (glancing ? a.Nav.GlancePitch : 0);
            a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, heading + (glancing ? a.Nav.GlanceOffset : 0), pitch);
        }
    }

    /// <summary>A blind bend this close ahead, metres, is slowed for and looked round: a few steps, the same on any map.</summary>
    internal const float CornerReach = 8f;

    /// <summary>
    /// Whether the route bends sharply just ahead round something the bot
    /// cannot see past: the steering point is within
    /// <see cref="CornerReach"/>, the next leg turns by more than about 40°,
    /// and the far leg is out of sight from here. Then the corner is taken a
    /// step wide where the floor allows. Worked out when the steering point is
    /// refreshed, not every tick.
    /// </summary>
    private void LookForCorner(Agent a, ref EntityRecord me, Vector2 position, bool closing)
    {
        a.Nav.CornerAhead = false;
        if (closing)
            return;
        Vector2 legIn = a.Nav.Steer - position;
        float inLength = legIn.Length();
        if (inLength < 1f || inLength > CornerReach)
            return;
        Vector2 far;
        if (a.Way.Points.Count > 0 && a.Way.Index + 1 < a.Way.Points.Count)
            far = Flat(a.Way.Points[a.Way.Index + 1]);
        else if (a.Nav.Path.Count > 0 && a.Nav.PathIndex + 1 < a.Nav.Path.Count && a.Goal is Goal.Investigate or Goal.Hunt or Goal.Camp)
            far = Flat(a.Nav.Path[a.Nav.PathIndex + 1]);
        else if ((a.Goal == Goal.Hunt ? a.Nav.HuntFlow : a.Nav.Flow) is { } flow)
            far = flow.SteerPoint(new Vector3(a.Nav.Steer, me.Z));
        else
            return;
        Vector2 legOut = far - a.Nav.Steer;
        float outLength = legOut.Length();
        if (outLength < 2f)
            return;
        Vector2 inDir = legIn / inLength, outDir = legOut / outLength;
        if (Vector2.Dot(inDir, outDir) > 0.77f) // under about 40°
            return;
        if (Nav.MapLineOfSight(new Vector3(position, me.Z + EyeHeight), new Vector3(far, me.Z + EyeHeight)))
            return;
        a.Nav.CornerAhead = true;
        a.Nav.CornerAt = a.Nav.Steer;
        a.Nav.CornerFar = far;
        // A step wide of the inside of the bend, if that is open floor.
        Vector2 outward = inDir - outDir;
        if (outward.LengthSquared() > 1e-4f)
        {
            Vector2 wide = a.Nav.Steer + Vector2.Normalize(outward) * 0.8f;
            if (Nav.MapClearPath(new Vector3(position, me.Z), new Vector3(wide, me.Z), team: a.Team))
                a.Nav.Steer = wide;
        }
    }

    /// <summary>
    /// The wandering line: a slowly evolving offset on the
    /// steer direction, capped at the persona's <c>Wander</c>. Per-life
    /// execution noise — the same bot walks a different curve each life.
    /// </summary>
    private Vector2 Wandering(Agent a)
    {
        if (_now >= a.Nav.WanderNextAt)
        {
            a.Nav.WanderNextAt = _now + a.SimRng.Range(1.5f, 4f);
            a.Nav.WanderVec += new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * a.Mind.Wander * 0.5f;
            float cap = a.Mind.Wander, len = a.Nav.WanderVec.Length();
            if (len > cap)
                a.Nav.WanderVec *= cap / len;
        }
        return a.Nav.WanderVec;
    }

    /// <summary>
    /// Walks a stored route: drops waypoints already reached, skips ahead to
    /// the furthest of the next few that is a straight walk from here, and
    /// returns false when not even the next one is (pushed off the route), so
    /// the caller searches again from where the body really is.
    /// </summary>
    private bool FollowPath(Agent a, Vector2 position)
    {
        Vector3 feet = Feet(a);
        while (a.Nav.PathIndex < a.Nav.Path.Count - 1)
        {
            // Round the corner before it counts as passed: what lies behind it can be walked to from here, or it stands on it.
            // Taken as passed from 1.2 m off whatever lay between, it went back to the corner and round it in circles.
            float d2 = Vector2.DistanceSquared(position, Flat(a.Nav.Path[a.Nav.PathIndex]));
            if (d2 >= 0.09f && !(d2 < 1.44f && Nav.MapClearPath(feet, a.Nav.Path[a.Nav.PathIndex + 1], team: a.Team)))
                break;
            a.Nav.PathIndex++;
        }
        for (int k = Math.Min(a.Nav.Path.Count - 1, a.Nav.PathIndex + 3); k > a.Nav.PathIndex; k--)
        {
            if (Nav.MapClearPath(feet, a.Nav.Path[k], team: a.Team))
            {
                a.Nav.PathIndex = k;
                break;
            }
        }
        a.Nav.Steer = Flat(a.Nav.Path[a.Nav.PathIndex]);
        // Routes hug corners, so a body a little off the line still counts as on it: only its centre must see the waypoint.
        if (Nav.MapOpenLine(feet, a.Nav.Path[a.Nav.PathIndex]))
            return true;
        // Between the last corner and this one it is on the way, whatever a straight look says (a gate to open, an edge):
        // on. Going back to look again walked it to and fro on one spot.
        if (a.Nav.PathIndex > 0 && a.Nav.StuckRun == 0)
        {
            Vector2 from = Flat(a.Nav.Path[a.Nav.PathIndex - 1]), leg = a.Nav.Steer - from;
            float t = leg.LengthSquared() < 0.01f ? 1 : Math.Clamp(Vector2.Dot(position - from, leg) / leg.LengthSquared(), 0, 1);
            if (Vector2.DistanceSquared(position, from + leg * t) < 0.64f)
                return true;
        }
        // Off the way, out of sight of the next corner: a new search from here. Going back to the last corner to look
        // again had it walk to and fro between the two.
        if (a.Nav.PathIndex > 0 && Vector2.DistanceSquared(position, Flat(a.Nav.Path[a.Nav.PathIndex - 1])) < 0.25f && a.Nav.StuckRun == 0)
            return true; // it is at that corner: on, along the wall
        return false;
    }

    /// <summary>Makes the next decision search a new route for the investigation instead of keeping this one.</summary>
    private static void ForgetInvestigateRoute(Agent a)
    {
        a.Nav.Path.Clear();
        a.Nav.PathGoal = new Vector2(1e9f);
    }

    private static readonly Vector2[] WayOffDirections = Enumerable.Range(0, 16)
        .Select(i => new Vector2(MathF.Cos(i * MathF.PI / 8), MathF.Sin(i * MathF.PI / 8))).ToArray();

    /// <summary>
    /// A spot within 1.5 m from which the field this goal walks by has a
    /// route (the nearest to its end), for a bot standing where it has none
    /// . First choice is floor at the bot's own height,
    /// walked to straight (a bot pressed into a corner the route turns at).
    /// With none, a drop to lower floor beside it: a player stuck on a ledge
    /// with no way back up jumps down (e.g. a 1 m strip 5 m above the
    /// street). False when there is no field or no such spot; the caller
    /// then asks for a new decision (another goal may have a route from
    /// here). A true pocket of the map (floor with no way out) keeps it:
    ///  code-log.
    /// </summary>
    private bool WayOff(Agent a, float z, Vector2 position, out Vector2 off)
    {
        off = default;
        FlowField? field = a.Goal == Goal.Hunt ? a.Nav.HuntFlow ?? a.Nav.Flow : a.Nav.Flow;
        if (field is null)
            return false;
        for (int pass = 0; pass < 2; pass++)
        {
            bool drop = pass == 1;
            float best = float.PositiveInfinity;
            foreach (float reach in WayOffReaches)
            {
                foreach (Vector2 d in WayOffDirections)
                {
                    Vector2 p = position + d * reach;
                    if (!Nav.MapOnFloor(new Vector3(p, z)))
                        continue;
                    if (drop)
                    {
                        // Only on a grid that knows its ground: lower floor, never
                        // higher. On a mesh a body goes down only where the mesh
                        // has a drop link, and the field already routes by those.
                        if (_map.Nav is not null || !_map.HasGround || _map.GroundAt(p) > z - WayOffStep)
                            continue;
                    }
                    else if (_map.HasGround && MathF.Abs(_map.GroundAt(p) - z) > WayOffStep
                        || !Nav.MapClearPath(new Vector3(position, z), new Vector3(p, z), team: a.Team))
                        continue;
                    float distance = field.DistanceFrom(new Vector3(p, drop ? _map.GroundAt(p) : z));
                    if (distance < best)
                    {
                        best = distance;
                        off = p;
                    }
                }
                if (!float.IsPositiveInfinity(best))
                    return true;
            }
        }
        return false;
    }

    private static readonly float[] WayOffReaches = [0.75f, 1.5f, 3.0f];
    /// <summary>Within this, metres, a game with a <c>melee</c> action is at knife range [guess: the sandbox's 2.4 m swing].</summary>
    private const float MeleeReach = 2.4f;
    /// <summary>Challenge grinds (MindSystem.Challenges.cs): how much higher a headshot grinder aims, how much further a long-shot grinder fires, and within what a knife grinder rushes in (a run of a second or two, the same in any game) [guess].</summary>
    private const float HeadOverChest = 0.3f, LongShotReach = 1.8f, KnifeRushM = 10f;
    private const float PaceSigma = 0.08f, PaceTau = 3f; // [guess] the stick's drift: spread, and how slowly it wanders (s)
    private const float WayOffStep = 0.6f; // [guess] a step a body walks up without a jump

    /// <summary>[guess] A gap this long in trying to move means it stood still on purpose, seconds.</summary>
    private const double StuckGapS = 0.5;
    /// <summary>[guess] Having walked this far in the second it was not held up, metres.</summary>
    private const float StuckWalkM = 0.4f;

    /// <summary>
    /// No progress for a second means stuck on something: step sideways and
    /// pick a new line. A stored route is searched again from here; stuck three
    /// times running on the way to a guessed place, the agent gives up on it.
    /// </summary>
    internal void CheckStuck(Agent a, Vector2 position, ref Vector2 direction)
    {
        // It stood still in between (behind cover, at a post), and that was no being stuck: until 2026-12-22 the first
        // step out of cover counted as stuck against where it had stood, with a sidestep and a hop.
        ref NavState n = ref a.Nav;
        if (_now - a.Nav.StuckSeenAt > StuckGapS && a.Nav.StuckCheckAt > 0)
        {
            a.Nav.StuckReference = position;
            a.Nav.StuckCheckAt = _now + 1;
            n.StuckCircles = 0;
        }
        a.Nav.StuckSeenAt = _now;
        if (a.Nav.StuckCheckAt - _now > 0.99)
            n.StuckWalked = 0; // a look just begun
        else
            n.StuckWalked += MathF.Min(1f, Vector2.Distance(position, n.StuckLast));
        n.StuckLast = position;
        if (_now >= a.Nav.StuckCheckAt)
        {
            bool nowhere = a.Nav.StuckCheckAt > 0 && Vector2.DistanceSquared(position, a.Nav.StuckReference) < 0.25f;
            // Walked, and back where it was: once is turning round, which anyone does; again is going round in circles.
            bool walked = n.StuckWalked >= StuckWalkM;
            n.StuckCircles = nowhere && walked ? n.StuckCircles + 1 : 0;
            n.StuckWalked = 0;
            if (nowhere && (!walked || n.StuckCircles >= 2))
            {
                a.Nav.SidestepUntil = _now + 0.5;
                a.Nav.SidestepDirection = a.SimRng.NextFloat() < 0.5f ? -1 : 1;
                a.Nav.HasSteer = false;
                Stats.StuckEvents++;
                Stats.GoalStuck[(int)a.Goal]++;
                a.Nav.StuckRun++;
                Vehicles.HeldUpByHull(a, position, direction); // VehicleRacingModule.Clearing.cs
                PatrolStuck(a); // ShooterModule.Plans.cs
                if (Ctx.BitJump != 0 && a.Nav.StuckRun >= 1 && _now >= a.Combat.NextJumpAt)
                {
                    a.Combat.JumpUntil = _now + 0.12;
                    a.Combat.NextJumpAt = _now + 1.4;
                }
                if (a.Goal == Goal.Hunt)
                {
                    a.Nav.Path.Clear();
                    if (a.Nav.StuckRun >= 3)
                    {
                        a.Hunting.Reason = HuntReason.None;
                        a.NeedsDecision = true;
                    }
                }
                else if (a.Goal == Goal.Carry)
                    CarryStuck(a); // ShooterModule.HandCarry.cs
                else if (a.Goal == Goal.Camp)
                {
                    a.Nav.Path.Clear();
                    if (a.Nav.StuckRun >= 3)
                        Ctx.EndCamp(a);
                }
                else if (a.Goal == Goal.Investigate)
                {
                    ForgetInvestigateRoute(a);
                    if (a.Nav.StuckRun >= 3 && a.TargetTrack >= 0 && a.Perception.Tracks[a.TargetTrack].State == TrackState.Lost)
                        a.Perception.Tracks[a.TargetTrack].State = TrackState.Free;
                    a.NeedsDecision = true;
                }
                else if (a.Goal == Goal.Objective)
                {
                    // On its way in by a stored route: the route is kept while
                    // the next waypoint is a straight walk from the floor the
                    // feet are thought to be on (FollowPath), so a wrong floor
                    // or a teammate in the way kept it "on the route" while
                    // the body stood, and nothing searched it again (one live
                    // walker pushed at one corner on and off for 13 minutes).
                    // Search it again from where the body stands; stuck three
                    // times running, give that way in up and walk by the
                    // objective's own field, as a way in no route reaches is.
                    if (a.Objectives.HasWayIn && a.Nav.Path.Count > 0 && a.Nav.PathGoal == new Vector2(a.Objectives.WayIn.X, a.Objectives.WayIn.Y))
                    {
                        a.Nav.Path.Clear();
                        if (a.Nav.StuckRun >= 3)
                        {
                            a.Objectives.HasWayIn = false;
                            a.Nav.HuntFlow = null;
                        }
                    }
                    // 2026-11-24: the funnel — C's two stair heads, where
                    // the crossing bands meet every life, and rushers fighting
                    // at C grow it. the wedged-holder beat, extended to the
                    // way in: wedged twice while the crowd is pressing, the
                    // bot stands 2–5 s and lets the room open, instead of the
                    // sidestep churn that walked the crossing through itself.
                    if (a.Nav.StuckRun >= 2 && a.Nav.Space.Length() >= 0.5f)
                    {
                        a.Objectives.FunnelStandUntil = _now + a.SimRng.Range(FunnelStandMin, FunnelStandMax);
                        a.Nav.HasSteer = false;
                        Stats.FunnelStands++;
                    }
                }
                else if (a.Goal is Goal.Repair or Goal.Charge)
                    WorkTripStuck(a);
            }
            else
            {
                a.Nav.StuckRun = 0;
            }
            a.Nav.StuckReference = position;
            a.Nav.StuckCheckAt = _now + 1;
        }
        Vehicles.MindHulls(a, position, direction); // VehicleRacingModule.Clearing.cs
        if (VehicleRacingModule.AroundHulls(a, position, _now, ref direction))
            return;
        if (_now < a.Nav.SidestepUntil)
            direction = Vector2.Normalize(direction * 0.3f + new Vector2(-direction.Y, direction.X) * a.Nav.SidestepDirection);
    }

    internal void Hold(Agent a, ref EntityRecord me, Vector2 position)
    {
        ref Zone zone = ref _zones[a.Objectives.Zone];
        if (!a.Nav.HasHoldPoint || _now >= a.Nav.HoldUntil)
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                float angle = a.SimRng.Range(0, 2 * MathF.PI), radius = zone.Radius * 0.8f * MathF.Sqrt(a.SimRng.NextFloat());
                Vector2 candidate = zone.Position + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
                if (!Nav.MapStandable(new Vector3(candidate, zone.Height), team: a.Team))
                    continue;
                a.Nav.HoldPoint = candidate;
                a.Nav.HasHoldPoint = true;
                break;
            }
            a.Nav.HoldUntil = _now + a.SimRng.Range(3f, 9f);
        }
        if (a.Nav.HasHoldPoint)
        {
            Vector2 to = a.Nav.HoldPoint - position;
            float length = to.Length();
            if (length > 1f)
            {
                a.Intent.Move = to / length;
                a.Intent.Speed = Math.Clamp(0.7f + a.Nav.PaceDrift, 0.4f, 1f);
            }
            else if (!a.Intent.Sprint)
            {
                if (Ctx.BitProne != 0 && (a.Mind.Camper >= 0.7f || a.Gear?.Kit.Role == KitRole.Marksman))
                    a.Intent.Prone = true;
                else if (Ctx.BitCrouch != 0 && (a.Mind.PatienceTrait > 0f || a.Mind.DisciplineTrait > 0.3f))
                    a.Intent.Crouch = true;
            }
        }
        LookAround(a, ref me, position);
    }

    internal void LookAround(Agent a, ref EntityRecord me, Vector2 position)
    {
        float reach = AgentFlowReach(a);
        Vector3 eye = new(position, me.Z + EyeHeight);
        bool hasFlow = FlowBearing(a.Team, eye, 0f, reach, out float flowYaw, out float flowStr) && flowStr > 0.05f;
        if (_now >= a.Nav.ScanUntil)
        {
            if (a.Nav.ScanUntil == 0 && !hasFlow)
                a.Nav.ScanYaw = me.Yaw;
            float center = hasFlow ? flowYaw : a.Nav.ScanYaw;
            float random = WrapAngle(a.Nav.ScanYaw + a.SimRng.Gaussian() * 1.0f);
            float dwell = a.SimRng.Range(1f, 3f);
            a.Nav.ScanYaw = PickFlowGlance(a, ref me, position, center, 0f, reach, fallbackYaw: random, useMainRngForOpen: true);
            a.Nav.ScanUntil = _now + (0.6f + (dwell - 1f) * 0.95f) * (1.3f - 0.6f * a.Mind.ScanHabit);
            NewScanPitch(a, position, me.Z, 15f);
        }
        a.Perception.WatchingHotLane = hasFlow;
        Vector2 drift = Ctx.EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Nav.ScanYaw + drift.X, a.Nav.ScanPitch + drift.Y);
    }

    /// <summary>
    /// Getting oriented after a spawn: looks a little either
    /// side of the way the body came in facing, not the wide sweep of a bored
    /// player, then (in the beat's last moment) the skill's own look turns the
    /// eyes to the way out.
    /// </summary>
    internal Vector3 ComputeSpawnLook(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (_now >= a.Spawn.LookUntil)
        {
            a.Spawn.LookYaw = WrapAngle(a.Spawn.Yaw + a.SimRng.Gaussian() * 0.5f);
            a.Spawn.LookUntil = _now + a.SimRng.Range(0.5f, 1.2f);
            a.Spawn.LookPitch = ScanPitchFor(a, position, me.Z, a.Spawn.LookYaw, 15f);
        }
        return Ctx.LookAlong(position, me.Z, a.Spawn.LookYaw, a.Spawn.LookPitch);
    }

    /// <summary>
    /// The pitch of a new resting look along <c>ScanYaw</c> :
    /// the ground that way at the bot's own crosshair height — or, now and
    /// then, a high place nearby that can see it, which also turns the look.
    /// </summary>
    private void NewScanPitch(Agent a, Vector2 position, float z, float range)
    {
        if (a.SimRng.NextFloat() < 0.2f * a.Mind.ScanHabit
            && HighGlance(a, position, z, a.Nav.ScanYaw, 1.6f, out Vector3 high))
        {
            Vector2 to = new(high.X - position.X, high.Y - position.Y);
            a.Nav.ScanYaw = MathF.Atan2(to.Y, to.X);
            a.Nav.ScanPitch = Math.Clamp(MathF.Atan2(high.Z - (z + EyeHeight), MathF.Max(1f, to.Length())), -MaxGazePitch, MaxGazePitch);
            return;
        }
        a.Nav.ScanPitch = ScanPitchFor(a, position, z, a.Nav.ScanYaw, range);
    }

    /// <summary>The stick deflection that produces a turn rate, inverting the game's response curve.</summary>
    private float StickFor(float rate, float maxRate) => HumanMotor.StickFor(rate, maxRate, Vehicles.FootLook);
}
