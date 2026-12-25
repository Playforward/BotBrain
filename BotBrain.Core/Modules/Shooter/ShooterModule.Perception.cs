using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    /// <summary>Being hit tells you roughly which way it came from, not where the shooter is.</summary>
    internal void OnDamage(ref EventRecord e)
    {
        NoteWounded(e.B, e.A); // the hit marker: worth finishing (ShooterModule.Race.cs)
        if (!_entityIndex.TryGetValue(e.A, out int victim) || _agentOfEntity[victim] < 0)
            return;
        Agent a = _agents[_agentOfEntity[victim]];
        if (e.B == 0)
            return;
        // Remembered even on the killing blow, so its death knows who did it.
        a.Combat.LastAttacker = e.B;
        a.Combat.LastAttackedAt = _now;
        // Relationship web (MindSystem.Relations.cs): the last few
        // seconds of damage name the helpers of a kill (the assist), kept
        // even on the killing blow.
        a.Social.RecentDamage[a.Social.RecentDamageIndex++ % RecentDamageSlots] = (e.B, _now);
        Mind.RememberReloadMistake(a); // memory (MindSystem.Memory.cs): hit while reloading in the open tops up earlier for a while
        if (!a.Alive)
            return;
        // Shot at its spot by someone it cannot see: the spot is found out; move.
        if (a.Camping.There && FindTrack(a, e.B) is int seen && (seen < 0 || a.Perception.Tracks[seen].State != TrackState.Visible))
            Ctx.EndCamp(a, burned: true);
        Vector2 position = PositionOf(victim);
        // A Holder hit at its post gives the spot up at once: the next draw
        // is a band inward, not the same lane (
        // ).
        if (a.Mind.Cast == CastKind.Holder && a.Objectives.Role == Role.Defender)
        {
            a.Objectives.HasPost = false;
            a.Objectives.PostUntil = 0;
            a.Objectives.PostFallBack = 1;
            a.NeedsDecision = true;
        }
        // K3 mistake (2026-11-29): a rookie sometimes does not react to being shot for a beat.
        bool numb = !Ctx.K3Off && a.SimRng.NextFloat() < MathF.Min(0.4f, 0.12f * a.Mind.MistakeRate);
        if (numb)
            Stats.Mistakes++;
        float distance = Ctx.ByGun(25f);
        bool known = _entityIndex.TryGetValue(e.B, out int attacker);
        // A teammate's bullet stings the friendship (MindSystem.Relations.cs), and it
        // is no enemy (2026-12-15, friendly fire): a look at the friend, no
        // alert sending the team that way, no cover from it.
        if (known && _entities[attacker].Team == _entities[victim].Team && attacker != victim)
        {
            Mind.RelateFriendlyFire(a, attacker);
            Stats.FriendlyHits++;
            if (!numb)
                Senses.LookToward(a, new Vector3(PositionOf(attacker), _entities[attacker].Z + ChestHeight));
            return;
        }
        if (known)
            distance = Vector2.Distance(position, PositionOf(attacker));
        distance = Math.Clamp(distance * a.SimRng.Range(0.6f, 1.4f), 5f, Senses.GuessCap);
        float bearing = MathF.Atan2(e.Y, e.X) + a.SimRng.Gaussian() * 0.25f;
        Vector2 guess = position + new Vector2(MathF.Cos(bearing), MathF.Sin(bearing)) * distance;
        if (known && !numb)
            Senses.NoteFiredOn(a, e.B);
        Alert(a, e.B, guess);
        // The red marker: turn to it, and it rattles like the closest of near misses.
        Vector3 from = known
            ? new Vector3(PositionOf(attacker), _entities[attacker].Z + EyeHeight)
            : new Vector3(guess, _entities[victim].Z + EyeHeight);
        bool sees = FindTrack(a, e.B) is int t && t >= 0 && a.Perception.Tracks[t].State == TrackState.Visible;
        if (!sees && !numb)
            Senses.LookToward(a, new Vector3(guess, from.Z - EyeHeight + ChestHeight));
        Vector2 toSrc = Flat(from) - position;
        if (toSrc.LengthSquared() > 1f)
        {
            Vector2 fwd = new(MathF.Cos(_entities[victim].Yaw), MathF.Sin(_entities[victim].Yaw));
            if (Vector2.Dot(Vector2.Normalize(toSrc), fwd) < -0.35f)
                a.Perception.LastRearThreatAt = _now;
        }
        if (a.Camping.There || a.Objectives.BackHold)
            a.Camping.OverwatchHit = true;
        // Soft cover is NOT bullet cover: taking hits inside a bush breaks immediately for solid hard cover.
        if (_map.Concealment is { Count: > 0 } cm && !a.Combat.HasCover && !a.Objectives.Interacting)
        {
            float z = _entities[victim].Z;
            bool inBush = cm.ConcealmentAt(new Vector3(position, z + ConcealT.CrouchChestHeight)) >= 0.25f
                || cm.ConcealmentAt(new Vector3(position, z + ConcealT.ProneChestHeight)) >= 0.25f;
            if (inBush)
            {
                if (a.Camping.There)
                    Ctx.EndCamp(a, burned: true);
                a.Objectives.HasPost = false;
                if (TakeCoverFrom(a, from, e.B, fromBush: true))
                    SetGoal(a, Goal.Cover);
            }
        }
        AddSuppression(a, SuppressionPerShot, from, sees, e.B);
        if (known && !numb)
            HitFromAfar(a, e.B, from, sees); // PerceptionSystem.UnderFire.cs
    }

    /// <summary>
    /// The kill feed: the killer saw the kill land, so it takes a short,
    /// persona-scaled beat before moving on — reload if the magazine is low,
    /// glance round, then go (Execute). Calmer players stand longer.
    /// </summary>
    internal void OnKill(ref EventRecord e)
    {
        if (e.B == 0 || !_entityIndex.TryGetValue(e.B, out int killer) || !_entityIndex.TryGetValue(e.A, out int victim))
            return;
        byte killerTeam = _entities[killer].Team;
        if (!Ctx.Hostile[killerTeam * 256 + _entities[victim].Team])
            return;
        ReportFlow(killerTeam, new Vector2(_entities[victim].X, _entities[victim].Y), _entities[victim].Z, FlowT.KillWeight);
        CountKillForWinning(killerTeam, _entities[victim].Team); // who is winning (ShooterModule.Pushes.cs)
        OnSiteKillCue(killerTeam, new Vector2(_entities[victim].X, _entities[victim].Y));
        Ctx.Deaths++; // how long people live (WorldContext.Rulers.cs)
        Ctx.MatchKills[killerTeam]++; // the whole match's scoreboard (MindSystem.Agendas.cs)
        Mind.Rubberneck(new Vector3(_entities[victim].X, _entities[victim].Y, _entities[victim].Z), _entities[victim].Team, anyTeam: false); // MindSystem.Tells.cs
        Mind.RecordEntityKill(e.B, e.A);
        Mind.TrackKillStats(e.B, e.A, killer, victim);
        Mind.RelateSavior(e.B, killer, victim, killerTeam);
        if (_agentOfEntity[killer] < 0)
            return;
        Agent a = _agents[_agentOfEntity[killer]];
        if (!a.Alive)
            return;
        if (a.Vehicle.Mode == ControlMode.Turret)
            Stats.GunKills++;
        a.Social.RageQuitDeaths = 0;
        a.Social.LastKillOrStartAt = _now;
        Mind.MoodKill(a); // moods (MindSystem.Moods.cs): a kill breaks a tilt, 2 confident, 3+ OnFire
        Mind.QuestKill(a, _entities[victim].Id); // ShooterModule.SideQuests.cs
        Mind.PlanKill(a, _entities[victim].Id); // the one it was after (ShooterModule.Plans.cs)
        Mind.AgendaKill(a, _entities[victim].Id); // a grudge settled (MindSystem.Agendas.cs)
        float angerBefore = a.Mind.EdgeOf(_entities[victim].Id, RelationKind.Anger);
        Mind.FeelKill(a, angerBefore); // feelings (MindSystem.Feelings.cs)
        if (angerBefore >= 0.6f)
        {
            Mind.MoodNemesisPayback(a);
            a.Social.NemesisLongRangeKills = 0;
            a.Social.NemesisVehicleKills = 0;
        }
        a.Combat.PostKillUntil = a.Mind.IsOnFire
            ? _now + a.SimRng.Range(0.10f, 0.25f)
            : _now + (a.SimRng.Range(0.7f, 1.1f) + (1f - a.Mind.Aggression) * a.SimRng.Range(0.6f, 1.4f)) * PaceT.Beats;
        if (a.Camping.There || a.Objectives.BackHold)
            a.Camping.OverwatchKills++;
        Mind.RememberGoodKill(a); // memory (MindSystem.Memory.cs): the spot it won at becomes a good place
        // Relationship web (MindSystem.Relations.cs): killing them back
        // settles the anger; a helper made the play together; so did a
        // teammate fighting an enemy of the same side right alongside.
        Mind.RelateKill(a, victim, a.Team, _entities[victim].Team);
        Mind.TryStartNemesisTaunt(a, victim, angerBefore);
    }

    /// <summary>Gunfire nearby is heard, with a poor idea of where it was.</summary>
    internal void OnShot(ref EventRecord e)
    {
        if (!_entityIndex.TryGetValue(e.A, out int shooter))
            return;
        Ctx.ShotAt[shooter] = _now;
        int shooterAgentIndex = _agentOfEntity[shooter];
        if (shooterAgentIndex >= 0 && _entities[shooter].HeldItem != 0
            && Ctx.Items.TryGetValue(_entities[shooter].HeldItem, out ItemSpec? firedItem)
            && (firedItem.RecoilPitchDeg > 0f || firedItem.RecoilYawDeg > 0f))
        {
            Agent shooterAgent = _agents[shooterAgentIndex];
            shooterAgent.Combat.RecoilKickPitch = MathF.Min(0.35f, shooterAgent.Combat.RecoilKickPitch + firedItem.RecoilPitchDeg * (MathF.PI / 180f));
            shooterAgent.Combat.RecoilKickYaw = Math.Clamp(shooterAgent.Combat.RecoilKickYaw + firedItem.RecoilYawDeg * (MathF.PI / 180f) * shooterAgent.SimRng.Gaussian(), -0.25f, 0.25f);
            shooterAgent.Combat.RecoilShots++;
            shooterAgent.Combat.RecoilLastShotAt = _now;
            shooterAgent.Combat.RecoilRecoverS = firedItem.RecoilRecoverS > 0f ? firedItem.RecoilRecoverS : 0.25f;
        }
        CheckNearMisses(ref e, shooter);
        byte team = _entities[shooter].Team;
        Vector2 source = new(e.X, e.Y);
        NoteSiteFire(team, source); // 2026-11-24: the enemy firing near an objective ends its quiet
        // A suppressed shot (spec 6.3, 2026-12-11: Value in (0, 1) is the share of a plain shot's
        // reach; 0 or absent is full) is heard only that much as far, from no distance, and shows on
        // no minimap [guess]. Every body before it sends 0, so nothing changes for them.
        float loudness = e.Value is > 0f and < 1f ? e.Value : 1f;
        if (loudness >= 1f)
        {
            NoteMinimap(e.A, team, source); // N4: a teammate near enough sees it on the map
            HearFarGunfire(team, source, e.Z - EyeHeight);
        }
        int count = Ctx.QueryNear(source, _tuning.Perception.HearRange * loudness);
        for (int i = 0; i < count; i++)
        {
            int agentIndex = _agentOfEntity[Ctx.Near[i]];
            if (agentIndex < 0)
                continue;
            Agent a = _agents[agentIndex];
            if (!a.Alive || !Ctx.Hostile[a.Team * 256 + team] || a.Goal == Goal.Engage && (!SeeT.UnderFire || SeesAnyone(a)))
                continue;
            if (_map.Concealment is { Count: > 0 } cm)
            {
                ref EntityRecord me = ref _entities[a.EntityIndex];
                Vector2 to = source - new Vector2(me.X, me.Y);
                float dist = to.Length();
                if (dist <= ConcealT.BushSuppressRangeM && dist > 0.5f)
                {
                    float cos = (to.X * MathF.Cos(me.Yaw) + to.Y * MathF.Sin(me.Yaw)) / dist;
                    if (cos >= MathF.Cos(a.Hands.FovHalfAngleRad))
                    {
                        Vector3 eye3 = new(me.X, me.Y, me.Z + EyeHeight);
                        Vector3 targetPt = new(source, e.Z);
                        if (Nav.MapLineOfSight(eye3, targetPt) && cm.RayTransmittance(eye3, targetPt) < ConcealT.OpaqueThreshold)
                        {
                            int existing = FindTrack(a, e.A);
                            if (existing < 0 || a.Perception.Tracks[existing].State != TrackState.Visible)
                            {
                                Vector2 jitter = new(
                                    a.Mind.Own("bush_shot_x", -0.6f, 0.6f, (int)_tick),
                                    a.Mind.Own("bush_shot_y", -0.6f, 0.6f, (int)_tick));
                                Alert(a, e.A, source + jitter);
                                int slot = FindTrack(a, e.A);
                                if (slot >= 0)
                                    a.Perception.Tracks[slot].ConcealedLost = true;
                                continue;
                            }
                        }
                    }
                }
            }
            if (a.SimRng.NextFloat() > Senses.HearChance(Ctx.K3Off ? 0.25f : 0.12f + 0.38f * a.Mind.Savvy, Vector2.Distance(source, PositionOf(a.EntityIndex)))) // K3: rookies often do not turn to gunfire (was a flat 0.25) [guess]
                continue;
            a.Social.QuietSince = _now; // moods (MindSystem.Moods.cs): shots heard, the quiet is over
            Alert(a, e.A, source + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * 8f);
        }
    }

    /// <summary>Remember a guessed position for someone not currently in view.</summary>
    internal void Alert(Agent a, uint entity, Vector2 guess)
    {
        int slot = FindTrack(a, entity);
        if (slot >= 0 && a.Perception.Tracks[slot].State != TrackState.Lost)
            return; // already looking at them
        if (slot < 0)
        {
            slot = PerceptionSystem.AllocateTrack(a, float.MaxValue);
            if (slot < 0)
                return;
        }
        a.Perception.Tracks[slot] = new Track
        {
            State = TrackState.Lost,
            Entity = entity,
            Position = guess,
            Height = _map.HasGround ? _map.GroundAt(guess) : _entities[a.EntityIndex].Z,
            SeenAt = _now,
            Distance = Vector2.Distance(guess, PositionOf(a.EntityIndex)),
        };
        a.NeedsDecision = true;
        a.Social.QuietSince = _now; // moods (MindSystem.Moods.cs): something is believed, the quiet is over
        AddContact(a.Team, guess, seen: false, height: a.Perception.Tracks[slot].Height, by: a);
        Stats.Alerts++;
    }
}
