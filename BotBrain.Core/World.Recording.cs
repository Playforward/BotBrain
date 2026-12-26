using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Writes a match to a file as the brain lived it, for the replay viewer
/// (<c>viewer/index.html</c>): everything the body reported, and for each
/// agent what it believed, what it was trying to do and what its hands did.
/// Nothing here depends on the game: any body's match records the same way.
/// <para>The file is one gzip stream (all numbers little-endian):</para>
/// <code>
/// "BBRC", u32 version (1)
/// u32 length, header as JSON
/// width * height bytes: the map from above, 0 = not walkable, 1..255 = ground height
/// blocks until the end, each: u8 kind, u32 length, payload
///   1 agent       JSON: slot, team, name, squad, party, lone_wolf, persona
///                 (since 2026-12-11 also session, session_matches, agenda, grind, hand, familiarity,
///                 cadence, clan_stack: the individuality layers as seated)
///   2 objectives  JSON: the OBJECTIVES message as received
///   3 frame       u32 tick, u32 time ms,
///                 u16 n, n entities of 29 bytes:
///                   u32 id, u8 kind, u8 team, u16 flags, f32 x y z, f32 yaw, f32 pitch, u8 health
///                 u16 n, n agents:
///                   u16 slot, u32 entity, u8 goal, u8 tier, u32 target entity,
///                   i16 move x, move y, look x, look y, u32 held, u16 ammo,
///                   f32 steer x y, f32 destination x y, f32 look point x y z  (NaN = none),
///                   u8 n, n tracks of 17 bytes: u32 entity, u8 state, f32 x y, f32 seconds since seen
///   4 events      u32 tick, u16 n, n event records as on the wire (29 bytes)
///   5 contacts    JSON: tick, contacts [{team, x, y, age}]: where each team believes
///                 the enemy has lately been; written when it changes, at most once a second
///   6 hunt        JSON: tick, slot, reason (Revenge, Gunfire), x, y, via [x, y] or null:
///                 an agent set off after an enemy believed to be at x, y, round the side by via
///   7 camp        JSON: tick, slot, x, y, watch (radians): an agent set off to camp at x, y, facing watch
///   8 role        JSON: tick, slot, role (Seeker, Defender, Attacker), site (objective id or -1), x, y:
///                 an agent's role, and the objective it now plays (written when either changes)
///   9 floors      width * height bytes, once after the header, on a map with a navigation mesh:
///                 the lowest floor under each cell where it lies 2 m or more below the top floor
///                 the map from above shows (same height scale; 0 = no second floor)
///  10 mood        JSON: tick, slot, mood (WarmUp, Confident, Reckless, Sulky, Bored, Steady), cause:
///                 a bot's mood changed (MindSystem.Moods.cs); written only when it changes, a handful
///                 of blocks per bot per match
///  11 edge        JSON: tick, slot, about (entity id), kind ("friend", "anger" or "respect"), value:
///                 one directed edge of one bot's relationship web (MindSystem.Relations.cs) moved by
///                 at least 0.05 since the value last written — slot's edge about the entity the id
///                 names (a person has no slot, so edges are keyed by entity id). Written only on
///                 changes, at most 4 a minute per bot; the viewer rebuilds the web's ebb and flow
///                 from the changes, no snapshot is sent
///  12 gear        JSON: tick, slot, what ("loadout", "use" or "fire"); for a loadout: items (manifest ids)
///                 and label; for a use: item (manifest id), target (entity id, 0 none), x, y, z
///                 (absent for none); "fire" is a raised launcher's trigger, at the point it lined up on.
///                 Gear's effects show in the events block too: explosion (A thrower, C item), revive.
///                 The header's items list (the manifest's) says what each id is
///                 (ShooterModule.Gear.cs)
///  13 lead        JSON: a squad's order, a platoon order or a strike (ShooterModule.Leaders.cs)
///  14 player      JSON: entity, name, account_id, team: metadata for a non-bot player (M5)
///  15 thought     JSON tick, agents [...]: for each living bot
///                 its goal, the rule that settled its last decision (why) and how long ago (decided_s),
///                 every option's score when it weighed them (scores), what it believes about the
///                 players it tracks (tracks: entity, state, awareness 0..1, seen_s), the rest of its route
///                 (path, [x, y, z] points, and via: path, flow or none), its stuck count, suppression
///                 (on the block's own scale: suppression_max, pinned at suppression_pinned),
///                 mood, role and objective, hunt, where its eyes and feet are told to go from (gaze, move),
///                 ammo and seat; session (SessionCondition, e.g. "Tired") and agenda (MatchAgenda,
///                 e.g. "GrudgeHunter"), hand (AimHandStyle), and while one runs a session_note ("distracted
///                 pause", "checking the scoreboard") and an agenda_note (a grudge, a late-match collapse).
///                 Twice a second, while the match is recorded to a file or watched live
///                 (LiveInspector.cs); not written while neither
///  16 individual  JSON: tick, slot, what, value, note: an individuality event (MindSystem.Session.cs,
///                 MindSystem.Agendas.cs, MindSystem.Tells.cs) — "seated" (value: the session; note: night, agenda,
///                 hands, map familiarity), "pause"/"pause_end", "startle" (value: the teammate's entity),
///                 "panic", "grudge"/"grudge_end", "collapse" (value: the response), "left" (value: the reason)
///  17 barriers    JSON: tick, barriers (optional initial SpaceSpec.Barriers), states, obstacles (NavigationSystem.Barriers.cs)
///  18 lifecycle   JSON: tick, phase ("live", "lobby", "scoreboard", "post_match") (MindSystem.Lifecycle.cs)
///  19 flow        JSON: tick, cell_m, teams [{team, cells [[x, y, heat], ...]}] (ShooterModule.Flow.cs, every 5 s)
///  20 traversal   JSON: tick, links {ladders, vaults} once; or rows (NavigationSystem.Traversal.cs)
///  21 callouts    JSON: tick, dir ("in"|"out"), kind, caller, slot, target, x, y, z, scope, responders (CalloutSystem.cs)
///  22 concealment JSON: tick, volumes [{s, k, x, y, z, hx, hy, hz, yaw, d}] emitted once at match start
///  23 playareas   JSON: areas [{team, outline [[x, y], ...]}] (NavigationSystem.PlayAreas.cs), once at match start
/// Readers skip block kinds they do not know, so these leave version 1 readable.
/// </code>
/// </summary>
public sealed partial class World
{

    /// <summary>The file this match is being recorded to, or null.</summary>
    public string? RecordingPath => Ctx.Recorder.RecordingPath;

    /// <summary>Why recording stopped or never started, or null.</summary>
    public string? RecordingError => Ctx.Recorder.RecordingError;

    /// <summary>What a bot is doing, in the words of the kind of game it plays; for a sandbox's own log.</summary>
    public string DoingOf(int slot) => Ctx.AgentBySlot[slot] is { } a && a.Doing.ModuleId is { Length: > 0 } kind && ModuleCalled(kind)?.Says(Ctx, a) is { } says ? says : "";

    /// <summary>A track as the viewer draws it: the middle of the road and how wide it is, and the quick way round for the first kind of car there is.</summary>
    private static object TrackForTheViewer(TrackNavigator track, Manifest manifest)
    {
        RacingLine line = track.For(manifest.Controls.Find(ControlIntake.Drives)?.Drive ?? new DriveSpec()).Line;
        static float[] Round(params float[] v) => [.. v.Select(f => MathF.Round(f, 2))];
        return new
        {
            closed = track.Closed,
            centre = track.Middle.Select((m, i) => Round(m.X, m.Y, m.Z, track.Half[i])),
            line = track.Middle.Select((_, i) => line.At(i, line.Offset[i])).Select(p => Round(p.X, p.Y)),
        };
    }

    private void StartRecording(Manifest manifest)
    {
        if (string.IsNullOrEmpty(Ctx.Options.RecordDirectory) && Ctx.Options.Live is null)
            return;
        (byte[] raster, byte[]? lower, float low, float high) = MapFromAbove();
        ControlContract? mode = Ctx.Controls.Contract(ControlMode.FootShooter);
        byte[] header = JsonSerializer.SerializeToUtf8Bytes(new
        {
            protocol = manifest.Protocol,
            title = manifest.Title,
            build = manifest.Build,
            body_kind = manifest.BodyKind,
            tick_hz = Ctx.TickHz,
            world_id = Ctx.Id,
            started_utc = DateTime.UtcNow.ToString("o"),
            seed = Ctx.Options.Seed,
            tuning_hash = TuningHash,
            actions = mode?.Actions ?? [],
            controls = manifest.Controls,
            kit_catalog = manifest.KitCatalog,
            goal_kinds = manifest.GoalKinds,
            course = Ctx.Course is null ? null : manifest.Space.Course,
            track = Ctx.Track is null ? null : TrackForTheViewer(Ctx.Track, manifest),
            look = mode?.Look,
            move = mode?.Move,
            goals = Enum.GetNames<Goal>(),
            track_states = Enum.GetNames<TrackState>(),
            tiers = Enum.GetNames<Tier>(),
            map = new
            {
                id = _map.Id,
                hash = _map.Hash(),
                width = _map.Width,
                height = _map.Height,
                cell = _map.CellSize,
                origin_x = _map.Origin.X,
                origin_y = _map.Origin.Y,
                ground_low = low,
                ground_high = high,
                points = _map.Points.Select(p => new { kind = p.Kind.ToString(), team = p.Team, id = p.Id, x = p.Position.X, y = p.Position.Y, z = _map.PointAt(p).Z, radius = p.Radius }),
                floors = lower is not null,
            },
        }, Json.Options);
        Ctx.Recorder.Start(
            Ctx.Options.RecordDirectory,
            header,
            raster,
            lower,
            MatchRecorder.SanitizeFilePart(manifest.Title),
            MatchRecorder.SanitizeFilePart(_map.Id),
            Ctx.Id,
            Ctx.Options.Live,
            Ctx.Options.OpenRecording);
        RecordConcealment();
    }

    private void RecordConcealment()
    {
        if (!Ctx.Recorder.IsActive || _map.Concealment is not { Count: > 0 } cm)
            return;
        static float R2(float v) => MathF.Round(v, 2);
        List<object> volumes = new(cm.Count);
        foreach (ConcealmentVolume v in cm.Volumes)
        {
            volumes.Add(new
            {
                s = (byte)v.Shape,
                k = (byte)v.Kind,
                x = R2(v.Center.X),
                y = R2(v.Center.Y),
                z = R2(v.Center.Z),
                hx = R2(v.HalfExtents.X),
                hy = R2(v.HalfExtents.Y),
                hz = R2(v.HalfExtents.Z),
                yaw = MathF.Round(v.Yaw, 3),
                d = R2(v.Density),
            });
        }
        Ctx.RecordJson(MatchRecorder.BlockConcealment, new { tick = _tick, volumes });
    }

    private double _thoughtsAt;

    /// <summary>
    /// The thought block (kind 15): what every living bot is thinking, twice a second, into the
    /// recording file and to live viewers. Skipped while there is neither (no file, nobody watching).
    /// </summary>
    private void RecordThoughts()
    {
        if (!Ctx.Recorder.WantsThoughts || _now < _thoughtsAt)
            return;
        _thoughtsAt = _now + 0.5;
        Utf8JsonWriter w = Ctx.Recorder.StartJson();
        w.WriteStartObject();
        w.WriteNumber("tick"u8, _tick);
        // The suppression scale (tuning): a bot at or over "pinned" stays in cover.
        w.WriteNumber("suppression_max"u8, _tuning.Combat.SuppressionMax);
        w.WriteNumber("suppression_pinned"u8, _tuning.Combat.SuppressionPinned);
        w.WriteStartArray("agents"u8);
        foreach (Agent a in _agents)
            if (a.Alive && a.EntityIndex >= 0)
                RecordThought(w, a);
        w.WriteEndArray();
        w.WriteEndObject();
        Ctx.Recorder.EndJson(MatchRecorder.BlockThought);
    }

    /// <summary>A number as the recording has them: two places, 0 for one that is none.</summary>
    private static float R2(float v) => float.IsFinite(v) ? MathF.Round(v, 2) : 0;

    /// <summary>One bot's thoughts, written straight into the block (V2-G): the names and their order are the format. What is null is left out.</summary>
    private void RecordThought(Utf8JsonWriter w, Agent a)
    {
        void Text(ReadOnlySpan<byte> name, string? value)
        {
            if (value is not null)
                w.WriteString(name, value);
        }
        // Who it is, as it plays (V2-E): only where one of the four parts is on.
        IndividualityTuning who = _tuning.Individuality;
        bool ways = a.Tonight.Individual && (who.StickySignatures || who.SkillTierHabits || who.CognitiveExecution || who.DesyncedTiming);
        bool knows = a.Tonight.Individual && ((long)(_now * 2) + a.Slot) % 10 == 0;
        w.WriteStartObject();
        w.WriteNumber("slot"u8, a.Slot);
        if (ways)
        {
            w.WriteString("archetype"u8, Names.Of(a.P.Archetype));
            if (who.StickySignatures)
            {
                (FightStyle first, FightStyle second) = Shooter.OwnStyles(a);
                w.WriteString("primary_style"u8, Names.Of(first));
                w.WriteString("second_style"u8, Names.Of(second));
            }
            Text("cognitive_style"u8, a.Mind.ThinksLike);
            w.WriteString("party_role"u8, Names.Of(a.Mind.PartyRole));
            if (_now < a.Ways.NoteUntil)
                Text("ways_note"u8, a.Ways.Note);
        }
        w.WriteString("goal"u8, Names.Of(a.Goal));
        Text("why"u8, a.Trace.Why);
        if (a.Doing.ModuleId is { Length: > 0 } kind && ModuleCalled(kind)?.Says(Ctx, a) is { } says) // a kind of game with goals of its own (V2-H)
        {
            w.WriteString("module"u8, kind);
            w.WriteString("doing"u8, says);
        }
        w.WriteNumber("decided_s"u8, R2((float)(_now - a.Trace.DecidedAt)));
        if (a.Trace.ScoreCount > 0)
            RecordScores(w, a.Trace);
        w.WriteNumber("target"u8, a.TargetEntity);
        w.WriteStartArray("tracks"u8);
        for (int t = 0; t < a.Perception.Tracks.Length; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            if (track.State == TrackState.Free)
                continue;
            w.WriteStartObject();
            w.WriteNumber("entity"u8, track.Entity);
            w.WriteString("state"u8, Names.Of(track.State));
            w.WriteNumber("awareness"u8, R2(track.State == TrackState.Noticing ? track.Awareness : track.State == TrackState.Visible ? 1f : 0f));
            w.WriteNumber("seen_s"u8, R2((float)(_now - track.SeenAt)));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        bool ownWay = a.Way.Points.Count > 0;
        List<Vector3> route = a.Vehicle.Mode != ControlMode.FootShooter ? a.Vehicle.DrivePath : ownWay ? a.Way.Points : a.Nav.Path;
        int from = a.Vehicle.Mode == ControlMode.FootShooter ? Math.Clamp(ownWay ? a.Way.Index : a.Nav.PathIndex, 0, route.Count) : 0;
        w.WriteStartArray("path"u8);
        for (int i = from; i < route.Count && i < from + 40; i++)
        {
            w.WriteStartArray();
            w.WriteNumberValue(R2(route[i].X));
            w.WriteNumberValue(R2(route[i].Y));
            w.WriteNumberValue(R2(route[i].Z));
            w.WriteEndArray();
        }
        w.WriteEndArray();
        w.WriteString("via"u8, from < route.Count ? "path" : (a.Nav.HuntFlow ?? a.Nav.Flow) is not null ? "flow" : "none");
        w.WriteNumber("stuck"u8, a.Nav.StuckRun);
        w.WriteNumber("suppression"u8, R2(a.Combat.Suppression));
        w.WriteString("mood"u8, Names.Of(a.Social.Mood));
        w.WriteString("role"u8, Names.Of(a.Objectives.Role));
        w.WriteNumber("site"u8, (uint)a.Objectives.Site < (uint)_sites.Length ? _sites[a.Objectives.Site].Id : -1);
        w.WriteString("hunt"u8, Names.Of(a.Hunting.Reason));
        w.WriteString("gaze"u8, Names.Of(a.Trace.LastGazeSource));
        w.WriteString("move"u8, Names.Of(a.Trace.LastMoveSource));
        w.WriteNumber("ammo"u8, a.Ammo);
        w.WriteNumber("reserve"u8, a.Reserve);
        w.WriteString("seat"u8, Names.Of(a.Vehicle.Mode));
        w.WriteString("tier"u8, Names.Of(a.Tier));
        // The individuality layers: tonight's condition and this
        // match's agenda, with a note while a distracted pause, a scoreboard look,
        // a grudge or a late collapse runs (so a bot standing still reads as that, not stuck).
        if (a.Tonight.Individual)
        {
            w.WriteString("session"u8, Names.Of(a.Tonight.Session));
            w.WriteString("agenda"u8, Names.Of(a.Wants.Agenda));
            if (!a.Wants.JobOnly && a.Wants.Job is not null)
                w.WriteString("motivation"u8, Names.Of(a.Wants.Motive)); // what it is there for, under the job
        }
        Text("session_note"u8, a.Tonight.Note);
        Text("agenda_note"u8, a.Wants.Note);
        // What it is set on for now, and how it is fighting (ShooterModule.Plans.cs, ShooterModule.FightStyles.cs).
        if (a.Plan.Kind != PlanKind.None)
            w.WriteString("plan"u8, Names.Of(a.Plan.Kind));
        Text("plan_note"u8, a.Plan.Note);
        if (Mind.PlansOn && a.Goal == Goal.Engage)
            w.WriteString("fight"u8, Names.Of(a.Style.Kind));
        Text("callout_note"u8, a.Callout.Note);
        // Something of its own it is up to (Mind/SideQuestSystem.cs), and, every five seconds, what it knows for itself: places it believes the enemy at
        // (x, y, danger now, how it learned: 0 itself, 1 told, 2 off the map) and places it remembers (x, y, how it went, kills, deaths).
        if (a.Quest.Active)
            w.WriteString("quest"u8, Names.Of(a.Quest.Now.Kind) + " " + Names.Of(a.Quest.Now.Stage));
        if (_now < a.Quest.NoteUntil)
            Text("quest_note"u8, a.Quest.Note);
        if (a.Quest.Active)
        {
            w.WriteStartArray("quest_at"u8);
            w.WriteNumberValue(R2(a.Quest.Now.Waypoint.X));
            w.WriteNumberValue(R2(a.Quest.Now.Waypoint.Y));
            w.WriteEndArray();
        }
        // What its side has asked of it (Mind/TeamPlanner.cs): the goal's number and what for; or that it does as it likes.
        MindFrame mind = new(a);
        if (mind.TeamAssignment is { } asked)
        {
            w.WriteNumber("team_goal"u8, asked.GoalId);
            w.WriteString("team_role"u8, asked.IsFormalOrder ? "ordered: " + Names.Of(asked.RoleHint) : Names.Of(asked.RoleHint));
        }
        else if (a.Task.Asked > 0 && mind.GoesItsOwnWay)
            w.WriteString("team_role"u8, "does as it likes");
        if (knows && who.PrivateBeliefs)
            RecordBeliefs(w, a);
        if (knows && who.EpisodicMemory)
            RecordSpots(w, a);
        if (a.Social.PlaysPart != PartyRole.Solo)
            w.WriteString("part"u8, Names.Of(a.Social.PlaysPart)); // among its friends at a fight (ShooterModule.FriendRoles.cs)
        if (a.Tonight.Individual)
            w.WriteString("hand"u8, Names.Of(a.Tonight.Hand));
        // Feelings (MindSystem.Feelings.cs): how angry, scared and pleased with itself it is, and how it attacks because of it.
        if (a.Tonight.Individual && Mind.FeelingsOn)
        {
            w.WriteStartObject("feelings"u8);
            w.WriteNumber("anger"u8, R2(a.Felt.Anger));
            w.WriteNumber("fear"u8, R2(a.Felt.Fear));
            w.WriteNumber("pride"u8, R2(a.Felt.Pride));
            if (Mind.EmotionsOn)
                w.WriteNumber("restless"u8, R2(a.Felt.Restlessness));
            w.WriteNumber("shift"u8, a.Felt.Shift);
            w.WriteString("manner"u8, Names.Of(Mind.MannerNow(a)));
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    /// <summary>What it weighed up when it last decided: a goal weighed more than once, once, at its best.</summary>
    private static void RecordScores(Utf8JsonWriter w, DecisionTrace trace)
    {
        w.WriteStartObject("scores"u8);
        for (int i = 0; i < trace.ScoreCount; i++)
        {
            Goal goal = trace.ScoreGoals[i];
            bool written = false;
            for (int j = 0; j < i && !written; j++)
                written = trace.ScoreGoals[j] == goal;
            if (written)
                continue;
            float best = 0;
            for (int j = i; j < trace.ScoreCount; j++)
                if (trace.ScoreGoals[j] == goal)
                    best = MathF.Max(best, R2(trace.Scores[j]));
            w.WriteNumber(Names.Of(goal), best);
        }
        w.WriteEndObject();
    }

    private void RecordBeliefs(Utf8JsonWriter w, Agent a)
    {
        w.WriteStartArray("beliefs"u8);
        for (int i = 0; i < a.Knows.Beliefs.Count; i++)
        {
            PrivateBelief b = a.Knows.Beliefs.Held[i];
            float danger = b.Danger * MathF.Exp(-(float)(_now - b.LearnedAt) / Ctx.ContactFade);
            if (!(danger >= 0.05f))
                continue;
            w.WriteStartArray();
            w.WriteNumberValue(MathF.Round(b.At.X, 1));
            w.WriteNumberValue(MathF.Round(b.At.Y, 1));
            w.WriteNumberValue(MathF.Round(danger, 2));
            w.WriteNumberValue((float)b.Source);
            w.WriteEndArray();
        }
        w.WriteEndArray();
    }

    private static void RecordSpots(Utf8JsonWriter w, Agent a)
    {
        w.WriteStartArray("spots"u8);
        for (int i = 0; i < a.Knows.Spots.Count; i++)
        {
            MemorySpot s = a.Knows.Spots.Held[i];
            w.WriteStartArray();
            w.WriteNumberValue(MathF.Round(s.At.X, 1));
            w.WriteNumberValue(MathF.Round(s.At.Y, 1));
            w.WriteNumberValue(MathF.Round(s.Valence, 1));
            w.WriteNumberValue((float)s.Kills);
            w.WriteNumberValue((float)s.Deaths);
            w.WriteEndArray();
        }
        w.WriteEndArray();
    }

    /// <summary>The names of an enumeration's values, looked up without boxing the value.</summary>
    private static class Names
    {
        public static string Of<T>(T value) where T : struct, Enum => Table<T>.All.TryGetValue(value, out string? name) ? name : value.ToString();

        private static class Table<T> where T : struct, Enum
        {
            public static readonly Dictionary<T, string> All = Fill();

            private static Dictionary<T, string> Fill()
            {
                Dictionary<T, string> names = [];
                foreach (T value in Enum.GetValues<T>())
                    names[value] = value.ToString();
                return names;
            }
        }
    }

    /// <summary>One byte a cell: 0 where nobody can walk, otherwise the ground height spread over 1..255.</summary>
    private (byte[] Raster, byte[]? Lower, float Low, float High) MapFromAbove()
    {
        int cells = _map.Width * _map.Height;
        if (_map.Nav is { } nav)
        {
            // Every floor of the mesh: the top one from above, and where a lower one lies under it.
            (float[] top, float[] bottom, _) = nav.FloorsFromAbove(_map.Origin, _map.CellSize, _map.Width, _map.Height);
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (float z in top.Concat(bottom))
            {
                if (float.IsNaN(z))
                    continue;
                lo = MathF.Min(lo, z);
                hi = MathF.Max(hi, z);
            }
            if (lo > hi)
                lo = hi = 0;
            float k = hi - lo > 0.01f ? 254f / (hi - lo) : 0;
            byte[] upper = new byte[cells], under = new byte[cells];
            for (int i = 0; i < cells; i++)
            {
                if (float.IsNaN(top[i]))
                    continue;
                upper[i] = (byte)(1 + Math.Clamp((int)((top[i] - lo) * k), 0, 254));
                if (top[i] - bottom[i] >= 2f)
                    under[i] = (byte)(1 + Math.Clamp((int)((bottom[i] - lo) * k), 0, 254));
            }
            return (upper, under, lo, hi);
        }
        byte[] raster = new byte[cells];
        float low = float.MaxValue, high = float.MinValue;
        float[] ground = new float[cells];
        for (int cy = 0; cy < _map.Height; cy++)
        {
            for (int cx = 0; cx < _map.Width; cx++)
            {
                if (_map.IsBlockedCell(cx, cy))
                    continue;
                float g = _map.GroundAt(_map.CellCenter(cx, cy));
                ground[cy * _map.Width + cx] = g;
                low = MathF.Min(low, g);
                high = MathF.Max(high, g);
            }
        }
        if (low > high)
            low = high = 0;
        float scale = high - low > 0.01f ? 254f / (high - low) : 0;
        for (int cy = 0; cy < _map.Height; cy++)
        {
            for (int cx = 0; cx < _map.Width; cx++)
            {
                int i = cy * _map.Width + cx;
                if (!_map.IsBlockedCell(cx, cy))
                    raster[i] = (byte)(1 + Math.Clamp((int)((ground[i] - low) * scale), 0, 254));
            }
        }
        return (raster, null, low, high);
    }

    private void RecordFrame(ObserveFrame frame)
    {
        if (!Ctx.Recorder.ShouldRecordFrame(Ctx.Options.RecordEveryTicks, frame.EntityCount))
            return;

        int size = 5 + 8 + 2 + frame.EntityCount * 29 + 2 + _agents.Count * (48 + MaxTracks * 17);
        Span<byte> s = Ctx.Recorder.GetBuffer(size);
        s[0] = BlockFrame;
        int o = 5;
        BinaryPrimitives.WriteUInt32LittleEndian(s[o..], frame.Tick);
        BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 4)..], frame.TimeMs);
        BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 8)..], (ushort)frame.EntityCount);
        o += 10;
        for (int i = 0; i < frame.EntityCount; i++)
        {
            ref EntityRecord e = ref frame.Entities[i];
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], e.Id);
            s[o + 4] = (byte)e.Kind;
            s[o + 5] = e.Team;
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 6)..], (ushort)e.Flags);
            Put(s, o + 8, e.X);
            Put(s, o + 12, e.Y);
            Put(s, o + 16, e.Z);
            Put(s, o + 20, e.Yaw);
            Put(s, o + 24, e.Pitch);
            s[o + 28] = e.Health;
            o += 29;
        }

        int countAt = o, count = 0;
        o += 2;
        foreach (Agent a in _agents)
        {
            if (a.EntityIndex < 0)
                continue;
            count++;
            BinaryPrimitives.WriteUInt16LittleEndian(s[o..], (ushort)a.Slot);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 2)..], a.EntityId);
            s[o + 6] = (byte)(a.Alive ? a.Goal : Goal.None);
            s[o + 7] = (byte)a.Tier;
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 8)..], a.Alive && a.Goal is Goal.Engage or Goal.Investigate ? a.TargetEntity : 0);
            BinaryPrimitives.WriteInt16LittleEndian(s[(o + 12)..], a.Motor.Sent.Axis0);
            BinaryPrimitives.WriteInt16LittleEndian(s[(o + 14)..], a.Motor.Sent.Axis1);
            BinaryPrimitives.WriteInt16LittleEndian(s[(o + 16)..], a.Motor.Sent.Axis2);
            BinaryPrimitives.WriteInt16LittleEndian(s[(o + 18)..], a.Motor.Sent.Axis3);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 20)..], a.Motor.Sent.Held);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 24)..], (ushort)Math.Clamp(a.Ammo, 0, ushort.MaxValue));
            Vector2 none = new(float.NaN);
            Vector2 steer = a.Alive && a.Nav.HasSteer ? a.Nav.Steer : none;
            Vector2 destination = a.Alive ? DestinationOf(a) ?? none : none;
            Put(s, o + 26, steer.X);
            Put(s, o + 30, steer.Y);
            Put(s, o + 34, destination.X);
            Put(s, o + 38, destination.Y);
            bool looking = a.Alive && a.Intent.HasLook;
            Put(s, o + 42, looking ? a.Intent.LookPoint.X : float.NaN);
            Put(s, o + 46, looking ? a.Intent.LookPoint.Y : float.NaN);
            Put(s, o + 50, looking ? a.Intent.LookPoint.Z : float.NaN);
            int tracksAt = o + 54, tracks = 0;
            o += 55;
            for (int t = 0; a.Alive && t < a.Perception.Tracks.Length; t++)
            {
                ref Track track = ref a.Perception.Tracks[t];
                if (track.State == TrackState.Free)
                    continue;
                tracks++;
                BinaryPrimitives.WriteUInt32LittleEndian(s[o..], track.Entity);
                s[o + 4] = (byte)track.State;
                Put(s, o + 5, track.Position.X);
                Put(s, o + 9, track.Position.Y);
                Put(s, o + 13, (float)(_now - track.SeenAt));
                o += 17;
            }
            s[tracksAt] = (byte)tracks;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(s[countAt..], (ushort)count);
        BinaryPrimitives.WriteInt32LittleEndian(s[1..], o - 5);
        Ctx.Recorder.WriteBlock(o);
        Ctx.Recorder.FlushIfDue(_now);
    }

    /// <summary>Where an agent is headed, if its goal has a place.</summary>
    private Vector2? DestinationOf(Agent a)
    {
        switch (a.Goal)
        {
            case Goal.Engage or Goal.Investigate when a.TargetTrack >= 0 && a.Perception.Tracks[a.TargetTrack].State != TrackState.Free:
                return a.Perception.Tracks[a.TargetTrack].Position;
            case Goal.GoZone when (uint)a.Objectives.Zone < (uint)_zones.Length:
                return _zones[a.Objectives.Zone].Position;
            case Goal.Hold when a.Nav.HasHoldPoint:
                return a.Nav.HoldPoint;
            case Goal.Roam when (uint)a.Objectives.RoamTarget < (uint)_roamPoints.Length:
                return _roamPoints[a.Objectives.RoamTarget].Position;
            case Goal.Hunt when a.Hunting.Reason != HuntReason.None:
                return a.Hunting.Point;
            case Goal.Camp when a.Camping.Spot >= 0:
                return Ctx.CampPoints![a.Camping.Spot].Position;
            case Goal.Cover when a.Combat.HasCover:
                return new Vector2(a.Combat.CoverPoint.X, a.Combat.CoverPoint.Y);
            case Goal.Drive when a.Vehicle.HasDrivePark:
                return Flat(a.Vehicle.DrivePark);
            case Goal.Objective when (uint)a.Objectives.Site < (uint)_sites.Length:
                return a.Objectives.HasPost && !a.Objectives.Interacting ? a.Objectives.PostPoint : _sites[a.Objectives.Site].Stand;
            default:
                return null;
        }
    }

    private static void Put(Span<byte> s, int offset, float value) => BinaryPrimitives.WriteSingleLittleEndian(s[offset..], value);

    private void StopRecording(string? error) => Ctx.Recorder.Stop(error);

    /// <summary>Ends the match: cancels in-flight background jobs and finishes its recording, if it has one.</summary>
    public void Close()
    {
        if (!Ctx.Closed)
        {
            Ctx.Closed = true;
            Mind.FlushRoster();
            try
            {
                Ctx.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            Ctx.Cts.Dispose();
            if (Ctx.OwnsRoster)
                Ctx.Roster?.Dispose();
        }
        StopRecording(null);
    }
}
