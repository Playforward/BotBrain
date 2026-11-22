using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

public sealed partial class World
{
    /// <summary>
    /// What one agent can see right now. The body sent the truth about
    /// everyone; this is where an agent is denied most of it. An enemy must be
    /// inside the field of view and in line of sight, and even then is only
    /// registered after a reaction time.
    /// </summary>
    private void Perceive(Agent a)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 eye = new(me.X, me.Y);
        Vector3 eye3 = new(me.X, me.Y, me.Z + EyeHeight);
        Vector2 facing = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        float cosFov = MathF.Cos(a.P.FovHalfAngle);

        for (int t = 0; t < MaxTracks; t++)
            a.Tracks[t].Touched = false;

        int count = QueryNear(eye, ViewRange);
        for (int i = 0; i < count; i++)
        {
            int index = _near[i];
            if (index == a.EntityIndex)
                continue;
            ref EntityRecord other = ref _entities[index];
            if (!_hostile[a.Team * 256 + other.Team])
                continue;
            Vector2 to = new(other.X - eye.X, other.Y - eye.Y);
            float distance = to.Length();
            float cos = distance > 0.01f ? Vector2.Dot(to, facing) / distance : 1f;
            // Seen if the chest or, failing that, the head is in the open: someone behind low cover still shows.
            bool visible = (cos >= cosFov || distance < 3f)
                && (_map.LineOfSight(eye3, new Vector3(other.X, other.Y, other.Z + ChestHeight))
                    || _map.LineOfSight(eye3, new Vector3(other.X, other.Y, other.Z + EyeHeight - 0.05f)));

            int slot = FindTrack(a, other.Id);
            if (!visible)
            {
                if (slot >= 0)
                    LoseSight(ref a.Tracks[slot]);
                continue;
            }
            if (slot < 0)
            {
                slot = AllocateTrack(a, distance);
                if (slot < 0)
                    continue; // attention is full of nearer things
                float offCentre = MathF.Acos(Math.Clamp(cos, -1f, 1f));
                float delay = a.Rng.LogNormal(a.P.Reaction, 0.3f) * NoticeDifficulty(a, index, distance, offCentre)
                    * MoodNoticeMult(a);
                a.Tracks[slot] = new Track { State = TrackState.Noticing, Entity = other.Id, NoticeAt = _now + delay };
                // Spotted something: the getting-ready beat is over (cycle 03 item 1).
                a.SpawnReadyUntil = a.SpawnBeatUntil = 0;
            }
            ref Track track = ref a.Tracks[slot];
            track.Touched = true;
            track.Distance = distance;
            if (track.State == TrackState.Lost)
            {
                // Seen again where it was expected: quicker than a cold notice.
                track.State = TrackState.Noticing;
                track.NoticeAt = _now + a.Rng.LogNormal(a.P.Reaction, 0.3f) * 0.6f;
            }
            if (track.State == TrackState.Noticing && _now >= track.NoticeAt)
            {
                track.State = TrackState.Visible;
                track.VisibleSince = _now;
                a.NeedsDecision = true;
                a.QuietSince = _now; // moods (World.Moods.cs): first contact, the quiet is over
                Stats.Noticed++;
            }
            if (track.State == TrackState.Visible)
            {
                track.Position = new Vector2(other.X, other.Y);
                track.Height = other.Z;
                track.Velocity = new Vector2(other.Vx, other.Vy);
                track.SeenAt = _now;
            }
        }

        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State == TrackState.Free)
                continue;
            if (!track.Touched)
            {
                // Out of range, or dead. A death is seen or heard, so it is forgotten at once.
                bool dead = !_entityIndex.TryGetValue(track.Entity, out int index)
                    || (_entities[index].Flags & EntityFlags.Alive) == 0;
                if (dead)
                    track.State = TrackState.Free;
                else
                    LoseSight(ref track);
            }
            if (track.State == TrackState.Lost && _now - track.SeenAt > a.P.MemorySeconds)
                track.State = TrackState.Free;
        }
    }

    /// <summary>
    /// How many times longer than a plain reaction it takes to pick someone out.
    /// A person far away is a few pixels tall: twice as slow at the bot's
    /// <c>SpotDistance</c>, five times at double it. Off the centre of view it
    /// grows fast (twice at 26 degrees, five times at 52). Someone standing
    /// still is hard to see, crouched or prone harder; someone firing gives
    /// themselves away at almost any distance. The target has to stay in view
    /// the whole time, or noticing starts over.
    /// </summary>
    private float NoticeDifficulty(Agent a, int index, float distance, float offCentre)
    {
        ref EntityRecord other = ref _entities[index];
        float far = distance / a.P.SpotDistance;
        float size = 1f + far * far;
        float edge = 1f + offCentre * offCentre / (0.45f * 0.45f);
        float speed = MathF.Sqrt(other.Vx * other.Vx + other.Vy * other.Vy);
        float motion = speed < 0.3f ? 2.5f : speed < 3f ? 1.4f : 1f;
        if ((other.Flags & EntityFlags.Prone) != 0)
            motion *= 3f;
        else if ((other.Flags & EntityFlags.Crouched) != 0)
            motion *= 1.6f;
        if ((other.Flags & EntityFlags.Firing) != 0 || _now - _shotAt[index] < 1.0)
        {
            size = 1f + 0.3f * far * far;
            motion = 0.6f;
        }
        return size * edge * motion;
    }

    private void LoseSight(ref Track track)
    {
        if (track.State == TrackState.Visible)
            track.State = TrackState.Lost;
        else if (track.State == TrackState.Noticing)
            track.State = TrackState.Free; // looked away before it registered
    }

    private static int FindTrack(Agent a, uint entity)
    {
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Tracks[t].State != TrackState.Free && a.Tracks[t].Entity == entity)
                return t;
        }
        return -1;
    }

    /// <summary>A slot for something new: a free one, else the stalest memory, else the farthest thing if this is nearer.</summary>
    private static int AllocateTrack(Agent a, float distance)
    {
        int stalest = -1, farthest = -1;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State == TrackState.Free)
                return t;
            if (track.State == TrackState.Lost && (stalest < 0 || track.SeenAt < a.Tracks[stalest].SeenAt))
                stalest = t;
            if (farthest < 0 || track.Distance > a.Tracks[farthest].Distance)
                farthest = t;
        }
        if (stalest >= 0)
            return stalest;
        return a.Tracks[farthest].Distance > distance ? farthest : -1;
    }

    /// <summary>Things that happen at an instant: being hit, hearing gunfire, objectives changing hands.</summary>
    public void OnEvents(EventBatch batch)
    {
        RecordEvents(batch);
        // A bullet that hit is the hit, not also a near miss (World.Suppression.cs).
        _hitThisBatch.Clear();
        for (int i = 0; i < batch.Count; i++)
        {
            if (batch.Events[i].Kind == EventKind.Damage && batch.Events[i].B != 0)
                _hitThisBatch.Add(HitKey(batch.Events[i].A, batch.Events[i].B));
        }
        for (int i = 0; i < batch.Count; i++)
        {
            ref EventRecord e = ref batch.Events[i];
            switch (e.Kind)
            {
                case EventKind.Damage:
                    OnDamage(ref e);
                    break;
                case EventKind.Shot:
                    OnShot(ref e);
                    break;
                case EventKind.Death:
                    OnKill(ref e);
                    break;
                case EventKind.Objective:
                    OnObjective((int)e.A, (int)e.B, e.Value, (ObjectiveFlags)e.C);
                    break;
            }
        }
    }

    /// <summary>Being hit tells you roughly which way it came from, not where the shooter is.</summary>
    private void OnDamage(ref EventRecord e)
    {
        if (!_entityIndex.TryGetValue(e.A, out int victim) || _agentOfEntity[victim] < 0)
            return;
        Agent a = _agents[_agentOfEntity[victim]];
        if (e.B == 0)
            return;
        // Remembered even on the killing blow, so its death knows who did it.
        a.LastAttacker = e.B;
        a.LastAttackedAt = _now;
        // Relationship web (phase 5, World.Relations.cs): the last few
        // seconds of damage name the helpers of a kill (the assist), kept
        // even on the killing blow.
        a.RecentDamage[a.RecentDamageIndex++ % World.RecentDamageSlots] = (e.B, _now);
        RememberReloadMistake(a); // memory (World.Memory.cs): hit while reloading in the open tops up earlier for a while
        if (!a.Alive)
            return;
        // Shot at its spot by someone it cannot see: the spot is found out; move.
        if (a.AtCamp && FindTrack(a, e.B) is int seen && (seen < 0 || a.Tracks[seen].State != TrackState.Visible))
            EndCamp(a, burned: true);
        Vector2 position = PositionOf(victim);
        float distance = 25f;
        bool known = _entityIndex.TryGetValue(e.B, out int attacker);
        // A teammate's bullet stings the friendship (phase 5, World.Relations.cs).
        if (known && _entities[attacker].Team == _entities[victim].Team)
            RelateFriendlyFire(a, attacker);
        if (known)
            distance = Vector2.Distance(position, PositionOf(attacker));
        distance = Math.Clamp(distance * a.Rng.Range(0.6f, 1.4f), 5f, 80f);
        float bearing = MathF.Atan2(e.Y, e.X) + a.Rng.Gaussian() * 0.25f;
        Vector2 guess = position + new Vector2(MathF.Cos(bearing), MathF.Sin(bearing)) * distance;
        Alert(a, e.B, guess);
        // The red marker: turn to it, and it rattles like the closest of near misses.
        Vector3 from = known
            ? new Vector3(PositionOf(attacker), _entities[attacker].Z + EyeHeight)
            : new Vector3(guess, _entities[victim].Z + EyeHeight);
        bool sees = FindTrack(a, e.B) is int t && t >= 0 && a.Tracks[t].State == TrackState.Visible;
        if (!sees)
            LookToward(a, new Vector3(guess, from.Z - EyeHeight + ChestHeight));
        AddSuppression(a, SuppressionPerShot, from, sees, e.B);
    }

    /// <summary>
    /// The kill feed: the killer saw the kill land, so it takes a short,
    /// persona-scaled beat before moving on — reload if the magazine is low,
    /// glance round, then go (RunSkill). Calmer players stand longer.
    /// </summary>
    private void OnKill(ref EventRecord e)
    {
        if (e.B == 0 || !_entityIndex.TryGetValue(e.B, out int killer) || _agentOfEntity[killer] < 0
            || !_entityIndex.TryGetValue(e.A, out int victim))
            return;
        Agent a = _agents[_agentOfEntity[killer]];
        if (!a.Alive || !_hostile[a.Team * 256 + _entities[victim].Team])
            return;
        a.PostKillUntil = _now + a.Rng.Range(0.7f, 1.1f) + (1f - a.P.Aggression) * a.Rng.Range(0.6f, 1.4f);
        MoodKill(a); // moods (World.Moods.cs): a kill breaks a tilt, two quick ones make the bot push
        RememberGoodKill(a); // memory (World.Memory.cs): the spot it won at becomes a good place
        // Relationship web (phase 5, World.Relations.cs): killing them back
        // settles the anger; a helper made the play together; so did a
        // teammate fighting an enemy of the same side right alongside.
        RelateKill(a, victim, a.Team, _entities[victim].Team);
    }

    /// <summary>Gunfire nearby is heard, with a poor idea of where it was.</summary>
    private void OnShot(ref EventRecord e)
    {
        if (!_entityIndex.TryGetValue(e.A, out int shooter))
            return;
        _shotAt[shooter] = _now;
        CheckNearMisses(ref e, shooter);
        byte team = _entities[shooter].Team;
        Vector2 source = new(e.X, e.Y);
        HearFarGunfire(team, source, e.Z - EyeHeight);
        int count = QueryNear(source, HearRange);
        for (int i = 0; i < count; i++)
        {
            int agentIndex = _agentOfEntity[_near[i]];
            if (agentIndex < 0)
                continue;
            Agent a = _agents[agentIndex];
            if (!a.Alive || !_hostile[a.Team * 256 + team] || a.Goal == Goal.Engage || a.Rng.NextFloat() > 0.25f)
                continue;
            a.QuietSince = _now; // moods (World.Moods.cs): shots heard, the quiet is over
            Alert(a, e.A, source + new Vector2(a.Rng.Gaussian(), a.Rng.Gaussian()) * 8f);
        }
    }

    /// <summary>Remember a guessed position for someone not currently in view.</summary>
    private void Alert(Agent a, uint entity, Vector2 guess)
    {
        int slot = FindTrack(a, entity);
        if (slot >= 0 && a.Tracks[slot].State != TrackState.Lost)
            return; // already looking at them
        if (slot < 0)
        {
            slot = AllocateTrack(a, float.MaxValue);
            if (slot < 0)
                return;
        }
        a.Tracks[slot] = new Track
        {
            State = TrackState.Lost,
            Entity = entity,
            Position = guess,
            Height = _map.HasGround ? _map.GroundAt(guess) : _entities[a.EntityIndex].Z,
            SeenAt = _now,
            Distance = Vector2.Distance(guess, PositionOf(a.EntityIndex)),
        };
        a.NeedsDecision = true;
        a.QuietSince = _now; // moods (World.Moods.cs): something is believed, the quiet is over
        AddContact(a.Team, guess);
        Stats.Alerts++;
    }

    /// <summary>How far a sprinting enemy is heard, metres (cycle 06) [guess: no number from MAG].</summary>
    private const float FootstepRange = 15f;
    /// <summary>Share of that reach through a wall [guess].</summary>
    private const float FootstepThroughWall = 0.6f;

    /// <summary>
    /// Footsteps (cycle 06 item 3): an enemy sprinting close by is heard, as
    /// people with headsets hear them, and the bot turns to them after its
    /// reaction time, with an alert there. A sprint is the body's flag, or a
    /// speed past halfway between the game's walk and sprint (a body may flag
    /// only its own bots: MAG does). Persona-paced: 40–90% of a second's
    /// steps are noticed, by <c>ScanHabit</c>. Not while fighting, working an
    /// objective, or with them already in view.
    /// </summary>
    private void HearFootsteps(Agent a, float seconds)
    {
        if (a.Goal == Goal.Engage || a.Interacting || _now < a.NextFootstepAt)
            return;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 position = new(me.X, me.Y);
        Vector3 ear = new(position, me.Z + EyeHeight);
        Vector2 facing = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        // Chance to notice in this stretch, from a per-second chance of 0.4 to 0.9.
        float perSecond = 0.4f + 0.5f * (a.P.ScanHabit - 0.3f) / 0.7f;
        float chance = 1f - MathF.Pow(1f - Math.Clamp(perSecond, 0.05f, 0.95f), seconds);
        int count = QueryNear(position, FootstepRange);
        for (int i = 0; i < count; i++)
        {
            int index = _near[i];
            if (index == a.EntityIndex)
                continue;
            ref EntityRecord other = ref _entities[index];
            if (!_hostile[a.Team * 256 + other.Team] || MathF.Abs(other.Z - me.Z) > 4f)
                continue;
            bool sprinting = (other.Flags & EntityFlags.Sprinting) != 0
                || other.Vx * other.Vx + other.Vy * other.Vy > _sprintHeard * _sprintHeard;
            if (!sprinting)
                continue;
            Vector2 to = new(other.X - position.X, other.Y - position.Y);
            float distance = to.Length();
            // In view already: the eyes have it.
            if (distance > 0.1f && Vector2.Dot(to / distance, facing) > MathF.Cos(a.P.FovHalfAngle))
                continue;
            int seen = FindTrack(a, other.Id);
            // Seen already. (Still being noticed is not seen: someone right behind is
            // "in view" within 3 m but takes ages to notice, and the steps give them away.)
            if (seen >= 0 && a.Tracks[seen].State == TrackState.Visible)
                continue;
            if (distance > FootstepRange * FootstepThroughWall
                && !_map.LineOfSight(ear, new Vector3(other.X, other.Y, other.Z + EyeHeight)))
                continue;
            if (a.LifeRng.NextFloat() >= chance)
                continue;
            // Heard: roughly where, and the head turns there.
            Vector2 guess = new Vector2(other.X, other.Y) + new Vector2(a.LifeRng.Gaussian(), a.LifeRng.Gaussian()) * 1.5f;
            Alert(a, other.Id, guess);
            LookToward(a, new Vector3(guess, other.Z + ChestHeight));
            // Long enough to turn right round (the near-miss glance is shorter).
            a.ThreatLookUntil = Math.Max(a.ThreatLookUntil, a.ThreatLookFrom + 2.0);
            a.NextFootstepAt = _now + 2;
            return;
        }
    }
}
