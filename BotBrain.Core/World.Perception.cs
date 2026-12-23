using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

public sealed partial class World
{
    private ConcealmentTuning ConcealT => _tuning.Concealment;

    /// <summary>
    /// One enemy in view range as an agent's eyes found it this beat, before
    /// anything is decided about it (<see cref="Look"/>).
    /// </summary>
    internal struct Sighting
    {
        public int Index;
        public float Distance, Cos, Concealment;
        public bool Close, Heard, AtWork, InView, Visible, SolidVisible;
    }

    [ThreadStatic] private static int[]? t_near;

    /// <summary>
    /// The enemies in an agent's view range, in the order the spatial grid
    /// lists them, with whether each is in view and in line of sight: the
    /// costly part of <see cref="Perceive"/>, the sight rays. Reads the world
    /// and the map only (no randomness, no state written but the buffer), so
    /// it may run on any thread.
    /// </summary>
    internal int Look(Agent a, ref Sighting[]? into)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector2 eye = new(me.X, me.Y);
        Vector3 eye3 = new(me.X, me.Y, me.Z + EyeHeight);
        Vector2 facing = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        float cosFov = MathF.Cos(a.P.FovHalfAngle);
        int[] near = t_near is { } buffer && buffer.Length >= _near.Length ? buffer : t_near = new int[_near.Length];
        int count = QueryNear(eye, _tuning.Perception.ViewRange, near);
        int far = FarShooter(a, eye); // World.UnderFire.cs
        if (into is null || into.Length < count + 1)
            into = new Sighting[Math.Max(count + 1, 16)];
        int found = 0;
        for (int i = 0; i < (far >= 0 ? count + 1 : count); i++)
        {
            int index = i < count ? near[i] : far;
            if (index == a.EntityIndex)
                continue;
            ref EntityRecord other = ref _entities[index];
            if (!_hostile[a.Team * 256 + other.Team])
                continue;
            Vector2 to = new(other.X - eye.X, other.Y - eye.Y);
            float distance = to.Length();
            float cos = distance > 0.01f ? Vector2.Dot(to, facing) / distance : 1f;
            // Close quarters: someone within a few metres
            // moving, firing or touching is heard or felt whichever way the
            // bot faces. An enemy at work on an objective near it is
            // the one thing everyone there watches: noticed whichever way.
            bool close = distance < _tuning.Perception.CloseSense;
            bool heard = distance < _tuning.Perception.LoudSense && Audible(ref other, index, distance);
            bool atWork = !close && WorkingNear(ref other, eye);
            bool inView = cos >= cosFov || distance < 3f || heard || atWork;
            // Seen if the chest or, failing that, the head is in the open: someone behind low cover still shows.
            bool visible = false, solidVisible = false;
            float concealment = 1f;
            if (inView)
            {
                ConcealmentTuning ct = ConcealT;
                float chestH = ChestHeight, headH = EyeHeight - 0.05f;
                if ((other.Flags & EntityFlags.Prone) != 0)
                    chestH = headH = ct.ProneChestHeight;
                else if ((other.Flags & EntityFlags.Crouched) != 0)
                {
                    chestH = ct.CrouchChestHeight;
                    headH = ct.CrouchHeadHeight;
                }
                if (_map.Concealment is not { Count: > 0 } cm)
                {
                    visible = MapLineOfSight(eye3, new Vector3(other.X, other.Y, other.Z + chestH))
                        || (headH != chestH && MapLineOfSight(eye3, new Vector3(other.X, other.Y, other.Z + headH)));
                    solidVisible = visible;
                }
                else
                {
                    Vector3 chestPt = new(other.X, other.Y, other.Z + chestH);
                    bool chestSolid = MapLineOfSight(eye3, chestPt);
                    bool headSolid = headH != chestH && MapLineOfSight(eye3, new Vector3(other.X, other.Y, other.Z + headH));
                    solidVisible = chestSolid || headSolid;
                    if (solidVisible)
                    {
                        float chestT = chestSolid ? cm.RayTransmittance(eye3, chestPt) : 0f;
                        float headT = headSolid ? cm.RayTransmittance(eye3, new Vector3(other.X, other.Y, other.Z + headH)) : 0f;
                        concealment = MathF.Max(chestT, headT);
                        visible = true;
                    }
                }
            }
            into[found++] = new Sighting
            {
                Index = index,
                Distance = distance,
                Cos = cos,
                Concealment = concealment,
                Close = close,
                Heard = heard,
                AtWork = atWork,
                InView = inView,
                Visible = visible,
                SolidVisible = solidVisible,
            };
        }
        return found;
    }

    /// <summary>
    /// What one agent can see right now. The body sent the truth about
    /// everyone; this is where an agent is denied most of it. An enemy must be
    /// inside the field of view and in line of sight, and even then is only
    /// registered once its continuous awareness accumulator reaches 1. The sight
    /// rays were cast already, by <see cref="Look"/>; this takes its sightings in order.
    /// </summary>
    internal void Perceive(Agent a, ReadOnlySpan<Sighting> sightings, float dt)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector3 eye3 = new(me.X, me.Y, me.Z + EyeHeight);
        float cosFov = MathF.Cos(a.P.FovHalfAngle);

        for (int t = 0; t < MaxTracks; t++)
            a.Tracks[t].Touched = false;

        foreach (Sighting seen in sightings)
        {
            int index = seen.Index;
            ref EntityRecord other = ref _entities[index];
            float distance = seen.Distance, cos = seen.Cos;
            bool close = seen.Close, heard = seen.Heard, atWork = seen.AtWork, visible = seen.Visible;
            // Smoke and a flash (World.Gear.Throw.cs): smoke thins the view
            // rather than walling it off; always clear without gear.
            float clearness = visible ? GearSight(a, eye3, new Vector3(other.X, other.Y, other.Z + ChestHeight)) : 0f;
            bool muzzleBroke = false;
            float foliageClearness = visible ? FoliageSight(a, ref other, index, seen, out muzzleBroke) : 0f;
            bool foliageBlocked = visible && _map.Concealment is { Count: > 0 } && foliageClearness < ConcealT.OpaqueThreshold;
            if (foliageBlocked)
            {
                Stats.ConcealmentBlockedLooks++;
                visible = false;
            }
            else
            {
                visible &= clearness > 0;
            }

            int slot = FindTrack(a, other.Id);
            if (!visible)
            {
                if (slot >= 0)
                {
                    bool wasVisible = a.Tracks[slot].State == TrackState.Visible;
                    a.Tracks[slot].Touched = true;
                    LoseSight(ref a.Tracks[slot], dt, seen.InView);
                    if (foliageBlocked && wasVisible && seen.SolidVisible && a.Tracks[slot].State == TrackState.Lost)
                        a.Tracks[slot].ConcealedLost = true;
                    else if (!foliageBlocked && a.Tracks[slot].State != TrackState.Visible)
                        a.Tracks[slot].ConcealedLost = false;
                }
                continue;
            }
            if (muzzleBroke && (slot < 0 || a.Tracks[slot].State != TrackState.Visible))
                Stats.ConcealmentMuzzleBreaks++;
            bool fresh = false;
            if (slot < 0)
            {
                slot = AllocateTrack(a, distance);
                if (slot < 0)
                    continue; // attention is full of nearer things
                a.Tracks[slot] = new Track
                {
                    State = TrackState.Noticing,
                    Entity = other.Id,
                    Awareness = 0f,
                    NoticeFactor = a.SimRng.LogNormal(1f, 0.3f),
                    BestDifficulty = float.MaxValue,
                    Reacquiring = false,
                };
                fresh = true;
                // Spotted something: the getting-ready beat is over.
                a.SpawnReadyUntil = a.SpawnBeatUntil = 0;
            }
            ref Track track = ref a.Tracks[slot];
            track.Touched = true;
            track.Distance = distance;
            if (track.State == TrackState.Lost)
            {
                // Seen again where it was expected: quicker than a cold notice.
                track.State = TrackState.Noticing;
                track.Awareness = 0f;
                track.NoticeFactor = a.SimRng.LogNormal(1f, 0.3f) * 0.6f;
                track.BestDifficulty = float.MaxValue;
                track.Reacquiring = true;
                fresh = true;
            }
            if (track.State == TrackState.Noticing)
            {
                float offCentre = MathF.Acos(Math.Clamp(cos, -1f, 1f));
                // K3 (2026-11-29): veterans notice sooner, rookies later [guess: x0.75 to x1.35].
                float difficulty = NoticeDifficulty(a, index, distance, offCentre) * a.P.NoticeScale;
                // Out of the field of view, it is the ears (or a bump) that
                // tell, or the objective's own pull: not the
                // corner of the eye, whose term would make someone right
                // behind take tens of seconds [guess at the caps].
                if (atWork)
                    difficulty = MathF.Min(difficulty, WorkNotice);
                else if (heard && cos < cosFov)
                    difficulty = MathF.Min(difficulty, HeardNotice);
                else if (close && cos < cosFov)
                    difficulty = MathF.Min(difficulty, StillCloseNotice);
                difficulty = EasedNotice(a, other.Id, difficulty, distance); // World.UnderFire.cs
                if (track.Reacquiring)
                    difficulty = MathF.Min(difficulty, 1f);
                // Close-threat reflex [guess]: an enemy firing or sprinting within CloseThreatRange
                // in front ramps awareness rapidly (sub-250 ms for average skill), on foot and in turrets.
                bool firing = (other.Flags & EntityFlags.Firing) != 0 || _now - _shotAt[index] < 1.0;
                bool sprinting = (other.Flags & EntityFlags.Sprinting) != 0
                    || other.Vx * other.Vx + other.Vy * other.Vy > _sprintHeard * _sprintHeard;
                if (distance <= _tuning.Perception.CloseThreatRange && cos >= cosFov && (firing || sprinting))
                    difficulty *= _tuning.Perception.CloseThreatMult;
                track.BestDifficulty = MathF.Min(track.BestDifficulty, difficulty);
                // A figure half lost in smoke or light foliage takes longer to make out [guess].
                float smokeMult = 1f + 2f * (1f - clearness);
                float foliageMult = foliageClearness < 0.95f ? 1f / Math.Clamp(foliageClearness, ConcealT.PartialClampMin, 1f) : 1f;
                float spotMult = IsActiveSpottedTarget(a.Team, other.Id, new Vector2(other.X, other.Y)) ? _tuning.Callouts.SpotNoticeMult : 1f;
                float noticeTime = MathF.Max(0.01f, a.P.Reaction * PaceT.Reaction * track.NoticeFactor * track.BestDifficulty * MoodNoticeMult(a) * smokeMult * foliageMult * spotMult);
                if (!fresh)
                    track.Awareness = MathF.Min(1f, track.Awareness + dt / noticeTime);
                if (track.Awareness >= 1f)
                {
                    track.State = TrackState.Visible;
                    track.Awareness = 1f;
                    track.BestDifficulty = 0f;
                    track.Reacquiring = false;
                    track.ConcealedLost = false;
                    track.VisibleSince = _now;
                    a.NeedsDecision = true;
                    a.QuietSince = _now; // moods (World.Moods.cs): first contact, the quiet is over
                    Stats.Noticed++;
                }
            }
            if (track.State == TrackState.Visible)
            {
                track.ConcealedLost = false;
                track.Position = new Vector2(other.X, other.Y);
                track.Rise = RiseOf(other, track);
                track.Falls = (other.Flags & (EntityFlags.Climbing | EntityFlags.Parachuting)) == 0;
                track.Height = other.Z;
                track.Velocity = new Vector2(other.Vx, other.Vy);
                track.SeenAt = _now;
            }
        }

        KeepFinishTrack(a); // the downed enemy being finished is not in the grid of the living (World.Finishing.cs)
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
                {
                    track.State = TrackState.Free;
                    track.Awareness = 0f;
                    track.BestDifficulty = 0f;
                }
                else
                    LoseSight(ref track, dt, inView: false);
            }
            if (track.State == TrackState.Lost && _now - track.SeenAt > a.P.MemorySeconds)
            {
                track.State = TrackState.Free;
                track.Awareness = 0f;
            }
        }
        if (_recorder.IsActive)
            CountCloseSight(a, eye3); // diagnostic only: costs a sight ray or two, so only in recorded matches
    }

    /// <summary>
    /// A diagnostic, no behaviour, run only in recorded matches
    /// (2026-11-24): for the nearest
    /// enemy within 15 m, is something seen, and if not, is that enemy in the
    /// open (map line of sight to chest or head) or behind a wall. The live
    /// report counts distance only, so walls are in its "sees no one".
    /// </summary>
    private void CountCloseSight(Agent a, Vector3 eye3)
    {
        int nearest = -1;
        float best = 15f * 15f;
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord o = ref _entities[i];
            if (_entitySeenTick[i] != _tick || o.Kind != EntityKind.Player || (o.Flags & EntityFlags.Alive) == 0 || !_hostile[a.Team * 256 + o.Team])
                continue;
            float d2 = (o.X - eye3.X) * (o.X - eye3.X) + (o.Y - eye3.Y) * (o.Y - eye3.Y);
            if (d2 < best)
            {
                best = d2;
                nearest = i;
            }
        }
        if (nearest < 0)
            return;
        Stats.CloseChecks++;
        if (SeesAnyone(a))
        {
            Stats.CloseSeeing++;
            return;
        }
        ref EntityRecord e = ref _entities[nearest];
        bool open = MapLineOfSight(eye3, new Vector3(e.X, e.Y, e.Z + ChestHeight))
            || MapLineOfSight(eye3, new Vector3(e.X, e.Y, e.Z + EyeHeight - 0.05f));
        if (!open)
            Stats.CloseWalled++;
        else if (FindTrack(a, e.Id) is int t and >= 0 && a.Tracks[t].State == TrackState.Noticing)
            Stats.CloseNoticing++;
        else if (GearSight(a, eye3, new Vector3(e.X, e.Y, e.Z + ChestHeight)) <= 0)
            Stats.CloseSmoked++;
        else
        {
            ref EntityRecord me = ref _entities[a.EntityIndex];
            Vector2 to = Vector2.Normalize(new Vector2(e.X - me.X, e.Y - me.Y) + new Vector2(1e-4f, 0));
            if (Vector2.Dot(to, new Vector2(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw))) < MathF.Cos(a.P.FovHalfAngle))
                Stats.CloseOutOfView++;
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
        // Someone at an objective stands out almost as much as someone firing:
        // it is the one place everyone watches, and the game marks what happens
        // there (2026-11-23: attackers guarding A never noticed a defender
        // standing still on it, retaking it, 9 m away). [guess]
        else if (AtObjective(ref other))
        {
            size = 1f + 0.3f * far * far;
            motion = MathF.Min(motion, 1.4f); // standing still there reads as walking, not as a statue
        }
        return size * edge * motion;
    }

    // ---- Close quarters and the objective's pull  ----
    // In every live recording, bots with an enemy within 15 m saw no one
    // 70-97% of the time; within 5 m, 95%. Without smoke the cause is the
    // field of view: nothing told a bot of someone right beside or behind
    // it, and an enemy working the console a bot was guarding went unseen
    // unless it happened to look.

    /// <summary>Within this, metres, an enemy can be heard or felt in any direction [guess].</summary>
    internal const float CloseSense = 5f;
    /// <summary>Within this, metres, an enemy running or firing is heard in any direction [guess: footsteps and gunfire at close range].</summary>
    internal const float LoudSense = 10f;
    /// <summary>Running, m/s: louder footsteps than a walk [guess].</summary>
    private const float LoudSpeed = 3f;
    /// <summary>Within this, metres, an enemy is bumped into, still or not [guess].</summary>
    private const float TouchRange = 1.5f;
    /// <summary>An enemy at an objective is noticed in any direction from within this of it, metres [guess].</summary>
    internal const float WorkWatch = 25f;
    /// <summary>Caps on how hard noticing is: an enemy at work on an objective; one heard or bumped; one standing still close by out of view [guess, all three].</summary>
    private const float WorkNotice = 0.6f, HeardNotice = 1.5f, StillCloseNotice = 3f;
    /// <summary>Close-threat reflex [guess]: an enemy firing or sprinting within this range in front accelerates awareness by CloseThreatMult.</summary>
    private const float CloseThreatRange = 8f, CloseThreatMult = 0.4f;
    /// <summary>Smooth awareness decay while Noticing [guess]: half-life when LOS is occluded inside FOV, faster half-life when out of FOV, and floor below which the slot frees.</summary>
    private const float AwarenessHalfLife = 1.5f, OutOfViewHalfLife = 0.25f, AwarenessFloor = 0.02f;

    /// <summary>
    /// Whether an enemy makes itself known without being looked at: close
    /// enough to touch; firing or just fired, or running, within
    /// <see cref="LoudSense"/>; moving at all within <see cref="CloseSense"/>.
    /// </summary>
    private bool Audible(ref EntityRecord other, int index, float distance)
    {
        if (distance < TouchRange)
            return true;
        if ((other.Flags & EntityFlags.Firing) != 0 || _now - _shotAt[index] < 1.0)
            return true;
        float speed2 = other.Vx * other.Vx + other.Vy * other.Vy;
        return speed2 > LoudSpeed * LoudSpeed || distance < _tuning.Perception.CloseSense && speed2 > 1f;
    }

    /// <summary>Whether an enemy is at an objective (within its reach, give or take a step) that this eye is within <see cref="WorkWatch"/> of.</summary>
    private bool WorkingNear(ref EntityRecord other, Vector2 eye)
    {
        foreach (ref Site s in _sites.AsSpan())
        {
            if (MathF.Abs(other.Z - s.Height) < 3.5f
                && Vector2.DistanceSquared(new Vector2(other.X, other.Y), s.Position) < (s.Radius + 1.5f) * (s.Radius + 1.5f)
                && Vector2.DistanceSquared(eye, s.Position) < WorkWatch * WorkWatch)
                return true;
        }
        return false;
    }

    /// <summary>Whether a player is at an objective: within reach of it, give or take a step.</summary>
    private bool AtObjective(ref EntityRecord other)
    {
        foreach (ref Site s in _sites.AsSpan())
        {
            if (MathF.Abs(other.Z - s.Height) < 3.5f
                && Vector2.DistanceSquared(new Vector2(other.X, other.Y), s.Position) < (s.Radius + 1.5f) * (s.Radius + 1.5f))
                return true;
        }
        return false;
    }

    private void LoseSight(ref Track track, float dt, bool inView)
    {
        if (track.State == TrackState.Visible)
        {
            track.State = TrackState.Lost;
            track.Awareness = 0f;
            track.BestDifficulty = 0f;
        }
        else if (track.State == TrackState.Noticing)
        {
            track.BestDifficulty = float.MaxValue;
            float halfLife = inView ? _tuning.Perception.AwarenessHalfLife : _tuning.Perception.OutOfViewHalfLife;
            track.Awareness *= MathF.Pow(0.5f, dt / halfLife);
            if (track.Awareness < _tuning.Perception.AwarenessFloor)
            {
                track.Awareness = 0f;
                track.BestDifficulty = 0f;
                track.ConcealedLost = false;
                track.State = TrackState.Free;
            }
        }
    }

    private float FoliageSight(Agent a, ref EntityRecord other, int index, Sighting seen, out bool muzzleBroke)
    {
        muzzleBroke = false;
        if (_map.Concealment is not { Count: > 0 })
            return 1f;
        ConcealmentTuning ct = ConcealT;
        float rawT = seen.Concealment;
        float t = rawT;

        if (t < 1f && other.Vx * other.Vx + other.Vy * other.Vy > ct.MoveSpeedMps * ct.MoveSpeedMps)
            t = MathF.Pow(MathF.Max(t, 1e-4f), ct.MoveOpticalScale);

        if ((other.Flags & EntityFlags.Firing) != 0 || _now - _shotAt[index] < ct.MuzzleRevealS)
        {
            if (t < ct.MuzzleMinTransmittance)
                t = ct.MuzzleMinTransmittance;
            if (rawT < ct.OpaqueThreshold)
                muzzleBroke = true;
        }

        if (a.Squad >= 0 && (uint)a.Squad < (uint)_squads.Count)
        {
            LeadOrder order = OrderOf(_squads[a.Squad]);
            if (order.Active && _now - order.At <= ct.SpottedWindowS)
            {
                bool pinged = (order.Kind == OrderKinds.Entity && order.Entity == other.Id)
                    || (order.Kind == OrderKinds.Point && Vector2.DistanceSquared(order.Point, new Vector2(other.X, other.Y)) <= 8f * 8f);
                if (pinged)
                    t = MathF.Max(t, ct.SpottedMinTransmittance);
            }
        }

        if (seen.Distance < ct.CloseRevealM)
            t = MathF.Max(t, Math.Clamp(1f - seen.Distance / ct.CloseRevealM, 0f, 1f));

        return t;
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
        // K3: a rookie keeps fewer enemies in mind (2 slots), a veteran all 4 [guess].
        for (int t = 0; t < a.P.TrackSlots; t++)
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
                    if (!OnVehicleDamage(ref e)) // a hit on a vehicle is the gunner's to weigh (World.Guns.cs)
                        OnDamage(ref e);
                    break;
                case EventKind.Shot:
                    OnShot(ref e);
                    break;
                case EventKind.Death:
                    OnKill(ref e);
                    break;
                case EventKind.Score:
                    _teamScores[(byte)e.A] = e.Value;
                    break;
                case EventKind.Objective:
                    OnObjective((int)e.A, (int)e.B, e.Value, (ObjectiveFlags)e.C);
                    break;
                case EventKind.Revive:
                    OnRevive(ref e);
                    break;
                case EventKind.Explosion:
                    OnGearExplosion(ref e);
                    Rubberneck(new Vector3(e.X, e.Y, e.Z), 0, anyTeam: true); // a look at the blast (World.Tells.cs)
                    OnPushCue(ref e); // a teammate's grenade into the objective (World.Pushes.cs)
                    break;
                case EventKind.Carries:
                    OnCarries(e);
                    break;
                case EventKind.Checkpoint:
                    OnCheckpoint(ref e); // World.Racing.cs
                    break;
                case EventKind.Unit:
                    OnUnit(ref e); // leadership (World.Leaders.cs)
                    break;
                case EventKind.Order:
                    OnOrderEvent(ref e);
                    break;
                case EventKind.Strike:
                    OnStrikeEvent(ref e);
                    break;
                case EventKind.Callout:
                    OnCalloutEvent(ref e);
                    break;
            }
        }
    }

    /// <summary>Being hit tells you roughly which way it came from, not where the shooter is.</summary>
    private void OnDamage(ref EventRecord e)
    {
        NoteWounded(e.B, e.A); // the hit marker: worth finishing (World.Race.cs)
        if (!_entityIndex.TryGetValue(e.A, out int victim) || _agentOfEntity[victim] < 0)
            return;
        Agent a = _agents[_agentOfEntity[victim]];
        if (e.B == 0)
            return;
        // Remembered even on the killing blow, so its death knows who did it.
        a.LastAttacker = e.B;
        a.LastAttackedAt = _now;
        // Relationship web (World.Relations.cs): the last few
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
        // A Holder hit at its post gives the spot up at once: the next draw
        // is a band inward, not the same lane (
        // ).
        if (a.P.Cast == CastKind.Holder && a.Role == Role.Defender)
        {
            a.HasPost = false;
            a.PostUntil = 0;
            a.PostFallBack = 1;
            a.NeedsDecision = true;
        }
        // K3 mistake (2026-11-29): a rookie sometimes does not react to being shot for a beat.
        bool numb = !_k3Off && a.SimRng.NextFloat() < MathF.Min(0.4f, 0.12f * a.P.MistakeRate);
        if (numb)
            Stats.Mistakes++;
        float distance = ByGun(25f);
        bool known = _entityIndex.TryGetValue(e.B, out int attacker);
        // A teammate's bullet stings the friendship (World.Relations.cs), and it
        // is no enemy (2026-12-15, friendly fire): a look at the friend, no
        // alert sending the team that way, no cover from it.
        if (known && _entities[attacker].Team == _entities[victim].Team && attacker != victim)
        {
            RelateFriendlyFire(a, attacker);
            Stats.FriendlyHits++;
            if (!numb)
                LookToward(a, new Vector3(PositionOf(attacker), _entities[attacker].Z + ChestHeight));
            return;
        }
        if (known)
            distance = Vector2.Distance(position, PositionOf(attacker));
        distance = Math.Clamp(distance * a.SimRng.Range(0.6f, 1.4f), 5f, GuessCap);
        float bearing = MathF.Atan2(e.Y, e.X) + a.SimRng.Gaussian() * 0.25f;
        Vector2 guess = position + new Vector2(MathF.Cos(bearing), MathF.Sin(bearing)) * distance;
        if (known && !numb)
            NoteFiredOn(a, e.B);
        Alert(a, e.B, guess);
        // The red marker: turn to it, and it rattles like the closest of near misses.
        Vector3 from = known
            ? new Vector3(PositionOf(attacker), _entities[attacker].Z + EyeHeight)
            : new Vector3(guess, _entities[victim].Z + EyeHeight);
        bool sees = FindTrack(a, e.B) is int t && t >= 0 && a.Tracks[t].State == TrackState.Visible;
        if (!sees && !numb)
            LookToward(a, new Vector3(guess, from.Z - EyeHeight + ChestHeight));
        Vector2 toSrc = Flat(from) - position;
        if (toSrc.LengthSquared() > 1f)
        {
            Vector2 fwd = new(MathF.Cos(_entities[victim].Yaw), MathF.Sin(_entities[victim].Yaw));
            if (Vector2.Dot(Vector2.Normalize(toSrc), fwd) < -0.35f)
                a.LastRearThreatAt = _now;
        }
        if (a.AtCamp || a.BackHold)
            a.OverwatchHit = true;
        // Soft cover is NOT bullet cover: taking hits inside a bush breaks immediately for solid hard cover.
        if (_map.Concealment is { Count: > 0 } cm && !a.HasCover && !a.Interacting)
        {
            float z = _entities[victim].Z;
            bool inBush = cm.ConcealmentAt(new Vector3(position, z + ConcealT.CrouchChestHeight)) >= 0.25f
                || cm.ConcealmentAt(new Vector3(position, z + ConcealT.ProneChestHeight)) >= 0.25f;
            if (inBush)
            {
                if (a.AtCamp)
                    EndCamp(a, burned: true);
                a.HasPost = false;
                if (TakeCoverFrom(a, from, e.B, fromBush: true))
                    SetGoal(a, Goal.Cover);
            }
        }
        AddSuppression(a, SuppressionPerShot, from, sees, e.B);
        if (known && !numb)
            HitFromAfar(a, e.B, from, sees); // World.UnderFire.cs
    }

    /// <summary>
    /// The kill feed: the killer saw the kill land, so it takes a short,
    /// persona-scaled beat before moving on — reload if the magazine is low,
    /// glance round, then go (RunSkill). Calmer players stand longer.
    /// </summary>
    private void OnKill(ref EventRecord e)
    {
        if (e.B == 0 || !_entityIndex.TryGetValue(e.B, out int killer) || !_entityIndex.TryGetValue(e.A, out int victim))
            return;
        byte killerTeam = _entities[killer].Team;
        if (!_hostile[killerTeam * 256 + _entities[victim].Team])
            return;
        ReportFlow(killerTeam, new Vector2(_entities[victim].X, _entities[victim].Y), _entities[victim].Z, FlowT.KillWeight);
        CountKillForWinning(killerTeam, _entities[victim].Team); // who is winning (World.Pushes.cs)
        OnSiteKillCue(killerTeam, new Vector2(_entities[victim].X, _entities[victim].Y));
        _deaths++; // how long people live (World.Rulers.cs)
        _matchKills[killerTeam]++; // the whole match's scoreboard (World.Agendas.cs)
        Rubberneck(new Vector3(_entities[victim].X, _entities[victim].Y, _entities[victim].Z), _entities[victim].Team, anyTeam: false); // World.Tells.cs
        RecordEntityKill(e.B, e.A);
        TrackKillStats(e.B, e.A, killer, victim);
        RelateSavior(e.B, killer, victim, killerTeam);
        if (_agentOfEntity[killer] < 0)
            return;
        Agent a = _agents[_agentOfEntity[killer]];
        if (!a.Alive)
            return;
        if (a.Mode == ControlMode.Turret)
            Stats.GunKills++;
        a.RageQuitDeaths = 0;
        a.LastKillOrStartAt = _now;
        MoodKill(a); // moods (World.Moods.cs): a kill breaks a tilt, 2 confident, 3+ OnFire
        PlanKill(a, _entities[victim].Id); // the one it was after (World.Plans.cs)
        AgendaKill(a, _entities[victim].Id); // a grudge settled (World.Agendas.cs)
        float angerBefore = EdgeOf(a, _entities[victim].Id, RelationKind.Anger);
        FeelKill(a, angerBefore); // feelings (World.Feelings.cs)
        if (angerBefore >= 0.6f)
        {
            MoodNemesisPayback(a);
            a.NemesisLongRangeKills = 0;
            a.NemesisVehicleKills = 0;
        }
        a.PostKillUntil = a.Mood == Mood.OnFire
            ? _now + a.SimRng.Range(0.10f, 0.25f)
            : _now + (a.SimRng.Range(0.7f, 1.1f) + (1f - a.P.Aggression) * a.SimRng.Range(0.6f, 1.4f)) * PaceT.Beats;
        if (a.AtCamp || a.BackHold)
            a.OverwatchKills++;
        RememberGoodKill(a); // memory (World.Memory.cs): the spot it won at becomes a good place
        // Relationship web (World.Relations.cs): killing them back
        // settles the anger; a helper made the play together; so did a
        // teammate fighting an enemy of the same side right alongside.
        RelateKill(a, victim, a.Team, _entities[victim].Team);
        TryStartNemesisTaunt(a, victim, angerBefore);
    }

    /// <summary>Gunfire nearby is heard, with a poor idea of where it was.</summary>
    private void OnShot(ref EventRecord e)
    {
        if (!_entityIndex.TryGetValue(e.A, out int shooter))
            return;
        _shotAt[shooter] = _now;
        int shooterAgentIndex = _agentOfEntity[shooter];
        if (shooterAgentIndex >= 0 && _entities[shooter].HeldItem != 0
            && _items.TryGetValue(_entities[shooter].HeldItem, out ItemSpec? firedItem)
            && (firedItem.RecoilPitchDeg > 0f || firedItem.RecoilYawDeg > 0f))
        {
            Agent shooterAgent = _agents[shooterAgentIndex];
            shooterAgent.RecoilKickPitch = MathF.Min(0.35f, shooterAgent.RecoilKickPitch + firedItem.RecoilPitchDeg * (MathF.PI / 180f));
            shooterAgent.RecoilKickYaw = Math.Clamp(shooterAgent.RecoilKickYaw + firedItem.RecoilYawDeg * (MathF.PI / 180f) * shooterAgent.SimRng.Gaussian(), -0.25f, 0.25f);
            shooterAgent.RecoilShots++;
            shooterAgent.RecoilLastShotAt = _now;
            shooterAgent.RecoilRecoverS = firedItem.RecoilRecoverS > 0f ? firedItem.RecoilRecoverS : 0.25f;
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
        int count = QueryNear(source, _tuning.Perception.HearRange * loudness);
        for (int i = 0; i < count; i++)
        {
            int agentIndex = _agentOfEntity[_near[i]];
            if (agentIndex < 0)
                continue;
            Agent a = _agents[agentIndex];
            if (!a.Alive || !_hostile[a.Team * 256 + team] || a.Goal == Goal.Engage && (!SeeT.UnderFire || SeesAnyone(a)))
                continue;
            if (_map.Concealment is { Count: > 0 } cm)
            {
                ref EntityRecord me = ref _entities[a.EntityIndex];
                Vector2 to = source - new Vector2(me.X, me.Y);
                float dist = to.Length();
                if (dist <= ConcealT.BushSuppressRangeM && dist > 0.5f)
                {
                    float cos = (to.X * MathF.Cos(me.Yaw) + to.Y * MathF.Sin(me.Yaw)) / dist;
                    if (cos >= MathF.Cos(a.P.FovHalfAngle))
                    {
                        Vector3 eye3 = new(me.X, me.Y, me.Z + EyeHeight);
                        Vector3 targetPt = new(source, e.Z);
                        if (MapLineOfSight(eye3, targetPt) && cm.RayTransmittance(eye3, targetPt) < ConcealT.OpaqueThreshold)
                        {
                            int existing = FindTrack(a, e.A);
                            if (existing < 0 || a.Tracks[existing].State != TrackState.Visible)
                            {
                                Vector2 jitter = new(
                                    PersonaHash.Float(a.P.Seed, "bush_shot_x", -0.6f, 0.6f, (int)_tick),
                                    PersonaHash.Float(a.P.Seed, "bush_shot_y", -0.6f, 0.6f, (int)_tick));
                                Alert(a, e.A, source + jitter);
                                int slot = FindTrack(a, e.A);
                                if (slot >= 0)
                                    a.Tracks[slot].ConcealedLost = true;
                                continue;
                            }
                        }
                    }
                }
            }
            if (a.SimRng.NextFloat() > HearChance(_k3Off ? 0.25f : 0.12f + 0.38f * a.P.Savvy, Vector2.Distance(source, PositionOf(a.EntityIndex)))) // K3: rookies often do not turn to gunfire (was a flat 0.25) [guess]
                continue;
            a.QuietSince = _now; // moods (World.Moods.cs): shots heard, the quiet is over
            Alert(a, e.A, source + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * 8f);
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
        AddContact(a.Team, guess, seen: false, height: a.Tracks[slot].Height);
        Stats.Alerts++;
    }

    /// <summary>How far a sprinting enemy is heard, metres [guess: no number from MAG].</summary>
    private const float FootstepRange = 15f;
    /// <summary>Share of that reach through a wall [guess].</summary>
    private const float FootstepThroughWall = 0.6f;

    /// <summary>
    /// Footsteps: an enemy sprinting close by is heard, as
    /// people with headsets hear them, and the bot turns to them after its
    /// reaction time, with an alert there. A sprint is the body's flag, or a
    /// speed past halfway between the game's walk and sprint (a body may flag
    /// only its own bots: MAG does). Persona-paced: 40–90% of a second's
    /// steps are noticed, by <c>ScanHabit</c>. Not while fighting, working an
    /// objective, or with them already in view.
    /// </summary>
    internal void HearFootsteps(Agent a, float seconds)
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
        int count = QueryNear(position, _footstepRange);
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
            if (distance > _footstepRange * FootstepThroughWall
                && !MapLineOfSight(ear, new Vector3(other.X, other.Y, other.Z + EyeHeight)))
                continue;
            if (a.SimRng.NextFloat() >= chance)
                continue;
            // Heard: roughly where, and the head turns there.
            Vector2 guess = new Vector2(other.X, other.Y) + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * 1.5f;
            a.LastRearThreatAt = _now;
            Alert(a, other.Id, guess);
            LookToward(a, new Vector3(guess, other.Z + ChestHeight));
            // Long enough to turn right round (the near-miss glance is shorter).
            a.ThreatLookUntil = Math.Max(a.ThreatLookUntil, a.ThreatLookFrom + 2.0);
            a.NextFootstepAt = _now + 2;
            return;
        }
    }
}
