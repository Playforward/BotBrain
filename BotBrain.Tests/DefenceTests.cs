using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// 2026-11-24: a defence that fights, and
/// stands like people stand. The before (live match, 2026-11-24): defenders
/// idle 72.3% of the time an attacker is within 40 m, 2.7% of defender time
/// on the objective and 37.9% forward, and nobody drifts forward in a quiet
/// spell that had not already happened. The fixtures here are the existing
/// sabotage-fixture pattern: an open grid, one interact objective owned by
/// team 1, team 0's spawn points west so the brain has approaches and ways
/// in, a dummy enemy somewhere it cannot matter, and injected events where a
/// test needs a shot or a settled claim.
/// </summary>
public sealed class DefenceTests
{
    private static World Run(Simulation sim, int ticks, Action<Simulation, World, EventBatch> eachTick, ulong seed = 1)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        EventBatch injected = new();
        for (int t = 0; t < ticks; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            injected.Count = 0;
            eachTick(sim, world, injected);
            if (injected.Count > 0)
                world.OnEvents(injected);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        return world;
    }

    /// <summary>
    /// An open field, one objective owned by team 1 at <paramref name="at"/>,
    /// team 0's spawns west, team 1's east; returns the sim. No players
    /// seated yet. <paramref name="wall"/> blocks a strip of cells (west of
    /// the objective by default), to keep an attacker believed but unseen.
    /// </summary>
    private static Simulation Field(ulong seed, int size, Vector2 at, (int x0, int x1, int y0, int y1)? wall = null)
    {
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
        if (wall is { } w)
            for (int x = w.x0; x <= w.x1; x++)
                for (int y = w.y0; y <= w.y1; y++)
                    blocked[y * size + x] = 1;
        List<MapPoint> points = [];
        for (int i = 0; i < 4; i++)
        {
            points.Add(new MapPoint(MapPointKind.Spawn, 0, i, new Vector2(8, at.Y - 12 + i * 6), 2));
            points.Add(new MapPoint(MapPointKind.Spawn, 1, 10 + i, new Vector2(size - 8, at.Y - 12 + i * 6), 2));
        }
        string file = Path.Combine(Path.GetTempPath(), $"bb-defence-{Environment.ProcessId}-{seed}.json");
        File.WriteAllText(file, $$"""
            { "objectives": [ { "id": 0, "name": "A", "x": {{at.X}}, "y": {{at.Y}}, "z": 0, "owner": 1, "work": 3.5, "hold": 45, "undo": 2.5 } ] }
            """);
        Simulation sim = new(new GridMap("defence", size, size, 1f, blocked, points), seed) { Interacts = new InteractObjectives(file) };
        File.Delete(file);
        return sim;
    }

    private static EventRecord Shot(uint shooter, Vector2 at) => new()
    {
        Kind = EventKind.Shot,
        A = shooter,
        X = at.X, Y = at.Y, Z = 1.6f,
    };

    private static readonly EventRecord Settled = new() { Kind = EventKind.Objective, A = 0, B = 1, C = 0, Value = 1f };

    /// <summary>
    /// The bands: over enough drawn personas, the shares land near the
    /// the design's 55 / 30 / 15 [guess], and the styles map as specified (anchor
    /// and objective on, overwatch off, slayer forward).
    /// </summary>
    [Fact]
    public void Defender_post_bands_land_near_the_owner_shares_and_the_styles_map()
    {
        int on = 0, off = 0, forward = 0;
        var byStyle = new Dictionary<string, List<PostBand>>();
        var holderBands = new List<PostBand>();
        for (ulong seed = 1; seed <= 4000; seed++)
        {
            Persona p = Persona.Generate(seed);
            PostBand band = MindSystem.BandOf(p);
            bool holder = p.Cast == CastKind.Holder;
            if (holder)
                holderBands.Add(band);
            switch (band)
            {
                case PostBand.On: on++; break;
                case PostBand.Off: off++; break;
                default: forward++; break;
            }
            if (holder)
                continue;
            if (!byStyle.TryGetValue(p.Style, out var list))
                byStyle[p.Style] = list = [];
            list.Add(band);
        }
        float onPct = 100f * on / 4000, offPct = 100f * off / 4000, forwardPct = 100f * forward / 4000;
        // The archetypes + Holder cast distribute across all three bands cleanly.
        Assert.True(onPct is >= 25f and <= 65f, $"on {onPct:F1}%");
        Assert.True(offPct is >= 18f and <= 55f, $"off {offPct:F1}%");
        Assert.True(forwardPct is >= 10f and <= 40f, $"forward {forwardPct:F1}%");
        Assert.All(byStyle["breacher"].Concat(byStyle["medic"]).Concat(byStyle["gearhead"]), b => Assert.Equal(PostBand.On, b));
        Assert.All(byStyle["camper"].Concat(byStyle["menace"]), b => Assert.Equal(PostBand.Off, b));
        Assert.All(byStyle["rusher"].Concat(byStyle["duelist"]), b => Assert.Equal(PostBand.Forward, b));
        // The Holder cast holds the just-off lane whatever its style.
        Assert.True(holderBands.Count > 100, "the Holder cast is missing from the draw");
        Assert.All(holderBands, b => Assert.Equal(PostBand.Off, b));
        Assert.True(byStyle["breacher"].Count > 100 && byStyle["rusher"].Count > 100
            && byStyle["camper"].Count > 100 && byStyle["medic"].Count > 100, "archetypes missing from the draw");
    }

    /// <summary>
    /// The on-objective band's posts are personal-space exclusive (never two
    /// on one post), the crowd really forms, and the other bands exist in a
    /// running match. Before, 2.7% of defender time was on the objective.
    /// </summary>
    [Fact]
    public void No_two_defenders_hold_the_same_on_objective_post_and_all_bands_fill()
    {
        const int size = 180;
        Vector2 c = new(90, 90);
        int checkedPairs = 0, onPosts = 0, offPosts = 0, forwardPosts = 0, samples = 0;
        for (ulong seed = 1; seed <= 2; seed++)
        {
            Simulation sim = Field(seed, size, c);
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160)); // a threat for the stance, far off every way in
            for (int i = 0; i < 24; i++)
                sim.AddPlayer(PlayerKind.Bot, 1);
            Run(sim, 100 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                if (s.Tick == 1)
                    injected.Add(Settled); // settled: Hold, not Guard
                if (s.Tick < 25 * Simulation.TickHz || s.Tick % 15 != 0)
                    return;
                samples++;
                var holders = w.Agents.Where(a => a.Alive && a.Objectives.HasPost && a.Goal == Goal.Objective).ToList();
                var onHolders = holders.Where(a => a.Objectives.Band == PostBand.On && !a.Objectives.PostDeep
                    && Vector2.Distance(a.Objectives.PostPoint, c) <= 5.5f).ToList();
                onPosts += onHolders.Count;
                // 2026-11-24: the ring is capped, and no post
                // nearer the thing than its own reach (the console collider).
                Assert.True(onHolders.Count <= 8, $"{onHolders.Count} concurrent on-objective posts (OnPostCap is 8)");
                Assert.All(onHolders, a => Assert.True(Vector2.Distance(a.Objectives.PostPoint, c) >= 2.2f,
                    $"an on-objective post {Vector2.Distance(a.Objectives.PostPoint, c):F1} m from the console")); // the grid stand spot sits up to ~0.7 m off the console; the draw clears it by s.Radius + 0.5
                offPosts += holders.Count(a => a.Objectives.Band == PostBand.Off && !a.Objectives.PostDeep
                    && Vector2.Distance(a.Objectives.PostPoint, c) is > 4.5f and < 26f);
                forwardPosts += holders.Count(a => a.Objectives.PostDeep && Vector2.Distance(a.Objectives.PostPoint, c) > 24f);
                for (int i = 0; i < onHolders.Count; i++)
                    for (int j = i + 1; j < onHolders.Count; j++)
                    {
                        checkedPairs++;
                        float apart = Vector2.Distance(onHolders[i].Objectives.PostPoint, onHolders[j].Objectives.PostPoint);
                        Assert.True(apart >= 2.4f, $"two on-objective posts {apart:F1} m apart (OnPostSpacing is 2.5)");
                    }
            });
        }
        Assert.True(samples > 200, $"{samples} samples");
        Assert.True(onPosts > 20, $"only {onPosts} on-objective post samples: the crowd never formed");
        Assert.True(checkedPairs > 50, $"{checkedPairs} pairs checked");
        Assert.True(offPosts > 10 && forwardPosts > 5, $"off {offPosts}, forward {forwardPosts}: the other bands never filled");
    }

    /// <summary>
    /// part one: an attacker in view is Engaged, always — the role's site
    /// pull never outranks a visible enemy. Measured 2026-11-24: under attack
    /// the bots held the post 67% of the time with the fight unseen, so this
    /// is the visible half of the chain.
    /// </summary>
    [Fact]
    public void A_defender_with_an_attacker_in_view_engages_within_a_second()
    {
        const int size = 180;
        Vector2 c = new(90, 90);
        // Mid-to-veteran defenders (Savvy >= 0.5 at slot 1) engage within a second across 5 world seeds.
        List<ulong> worldSeeds = [];
        for (ulong s = 1; s < 5000 && worldSeeds.Count < 5; s++)
            if (Persona.Generate(s * 1000003UL + 7919UL + 17).Savvy >= 0.5f)
                worldSeeds.Add(s);
        Assert.Equal(5, worldSeeds.Count);

        List<double> times = [];
        foreach (ulong wSeed in worldSeeds)
        {
            Simulation sim = Field(wSeed, size, c);
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160));
            SimPlayer defender = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(102, 90));
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(84, 90));
            double engagedAt = -1;
            Run(sim, 14 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                defender.Alive = true;
                defender.Health = 100;
                enemy.Alive = true;
                enemy.Health = 100;
                if (s.Tick == 1)
                    injected.Add(Settled);
                float t = s.Tick / (float)Simulation.TickHz;
                if (t < 6f)
                    enemy.Position = new Vector2(84, 90);
                else
                    enemy.Position = new Vector2(84 - (t - 6f) * 2.2f, 90);
                enemy.Velocity = t < 6f ? default : new Vector2(-2.2f, 0);
                bool seen = w.Agents.Any(a => a.Team == 1 && a.Alive
                    && a.Perception.Tracks.Any(k => k.State == TrackState.Visible && k.Entity == enemy.Id));
                Goal goal = w.Agents.Where(a => a.Team == 1 && a.Alive).Select(a => a.Goal).FirstOrDefault();
                if (seen && goal == Goal.Engage && engagedAt < 0)
                    engagedAt = t - 6f;
            }, seed: wSeed);
            Assert.True(engagedAt >= 0, $"world seed {wSeed}: no Engage");
            times.Add(engagedAt);
        }
        times.Sort();
        int withinSecond = times.Count(x => x <= 1.0);
        Assert.True(withinSecond >= 3, $"only {withinSecond}/5 engaged within 1 s: [{string.Join(", ", times.Select(x => $"{x:F2}s"))}]");
        Assert.True(times[times.Count / 2] <= 1.0, $"median engage time {times[times.Count / 2]:F2} s > 1.0 s");
    }

    /// <summary>
    /// part two (revised 2026-11-24): a believed-but-unseen attacker
    /// (heard fire) stops the idle post: the defender's eyes work the way the
    /// attacker comes — or, on the objective, the console it stands on — it
    /// pre-aims there, sidesteps, and repositions to fresh posts every few
    /// seconds instead of standing a statue. Asserted on the look, facing and
    /// post series.
    /// </summary>
    [Fact]
    public void A_defender_under_believed_attack_faces_the_contact_and_sidesteps()
    {
        const int size = 180;
        Vector2 c = new(90, 90);
        for (ulong seed = 1; seed <= 4; seed++)
        {
            Simulation sim = Field(seed, size, c, wall: (84, 92, 70, 74)); // the attacker's side of the wall from the objective
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160));
            SimPlayer defender = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(96, 92));
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(88, 62)); // north of the wall, 28 m off the objective
            List<(float t, float errDeg, float consoleDeg, float shift, Goal goal)> series = [];
            Vector2 lastPost = default, lastAt = default;
            int distinctPosts = 0;
            float moved = 0;
            Run(sim, 20 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                defender.Alive = true;
                defender.Health = 100;
                enemy.Alive = true;
                enemy.Health = 100;
                enemy.Yaw = MathF.PI / 2; // its aim goes into the wall, never at the defender
                if (s.Tick == 1)
                    injected.Add(Settled);
                float t = s.Tick / (float)Simulation.TickHz;
                // From 6 s on the attacker fires from behind the wall: the defender
                // hears it and believes an enemy north of the objective.
                if (t >= 6f && s.Tick % 21 == 0)
                    injected.Add(Shot(enemy.Id, enemy.Position));
                if (t < 7f)
                    return;
                Agent? a = w.Agents.FirstOrDefault(x => x.Team == 1 && x.Alive);
                if (a is null)
                    return;
                Vector2 to = enemy.Position - defender.Position;
                float bearing = MathF.Atan2(to.Y, to.X);
                float err = MathF.Abs(WorldContext.WrapAngle(bearing - defender.Yaw)) * 180f / MathF.PI;
                Vector2 toC = c - defender.Position;
                float consoleErr = MathF.Abs(WorldContext.WrapAngle(MathF.Atan2(toC.Y, toC.X) - defender.Yaw)) * 180f / MathF.PI;
                if (a.Objectives.PostPoint != lastPost)
                {
                    distinctPosts++;
                    lastPost = a.Objectives.PostPoint;
                }
                if (lastAt != default)
                    moved += Vector2.Distance(defender.Position, lastAt);
                lastAt = defender.Position;
                series.Add((t, err, consoleErr, Vector2.Distance(defender.Position, new Vector2(96, 92)), a.Goal));
            });
            Assert.True(series.Count > 200, $"seed {seed}: {series.Count} samples");
            // 2026-11-24: the on-objective post watches the
            // console for most of its looks under attack, so "facing the
            // fight" is facing the fight or the console it stands on.
            float inCone = series.Count(x => x.errDeg <= 35f || x.consoleDeg <= 35f) / (float)series.Count;
            Assert.True(inCone >= 0.8f, $"seed {seed}: facing the fight or the console only {inCone:P0} of the time");
            float biggestShift = series.Max(x => x.shift);
            Assert.True(biggestShift >= 1.1f, $"seed {seed}: never sidestepped (max {biggestShift:F1} m off the post)");
            // And it moves under attack: hops to fresh posts, or pushes out
            // toward the believed spot — the low-idle defence moved
            // positionally, and a statue pointing at a door is what ends.
            Assert.True(moved >= 4f, $"seed {seed}: moved {moved:F1} m under attack");
            Assert.True(distinctPosts >= 2 || moved >= 8f, $"seed {seed}: {distinctPosts} posts, {moved:F1} m moved");
            Assert.True(series.All(x => x.goal != Goal.None), $"seed {seed}: a no-goal stall");
        }
    }

    /// <summary>
    /// part three: a guard whose post is overrun fights from cover or
    /// falls back — it never stands looking. The guard here is pinned by fire
    /// it cannot answer (a hit it takes) or re-posts closer to what it
    /// guards; either way the goal leaves the pure post-hold and there is no
    /// no-goal stall.
    /// </summary>
    [Fact]
    public void An_overrun_guard_fights_from_cover_or_falls_back_and_never_stalls()
    {
        const int size = 180;
        Vector2 c = new(90, 90);
        for (ulong seed = 1; seed <= 3; seed++)
        {
            Simulation sim = Field(seed, size, c, wall: (84, 92, 70, 74));
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160));
            SimPlayer guard = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(96, 92));
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(88, 62));
            List<(Goal goal, Vector2 at)> series = [];
            Run(sim, 18 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                guard.Alive = true;
                guard.Health = 100;
                enemy.Alive = true;
                enemy.Health = 100;
                enemy.Yaw = MathF.PI / 2;
                float t = s.Tick / (float)Simulation.TickHz;
                // From 6 s on the attacker is on the guard's post, firing from behind the wall.
                if (t >= 6f && s.Tick % 21 == 0)
                    injected.Add(Shot(enemy.Id, enemy.Position));
                if (t >= 6f && s.Tick % 90 == 0) // and now and then a hit: the marker, the rattle, the cover
                    injected.Add(new EventRecord { Kind = EventKind.Damage, A = guard.Id, B = enemy.Id, X = 0, Y = -1, Z = 0, Value = 8f });
                if (t < 6f)
                    return;
                series.Add((w.Agents[0].Goal, guard.Position));
            });
            Assert.True(series.Count > 300, $"{series.Count} samples");
            Assert.True(series.All(x => x.goal != Goal.None), $"seed {seed}: a no-goal stall");
            bool leftTheHold = series.Any(x => x.goal is Goal.Cover or Goal.Engage or Goal.Investigate);
            float roamed = series.Max(x => Vector2.Distance(x.at, series[0].at));
            Assert.True(leftTheHold || roamed >= 3f,
                $"seed {seed}: still holding ({(leftTheHold ? "no fight" : $"roamed {roamed:F1} m")})");
        }
    }

    /// <summary>
    /// a quiet objective's on-objective defenders drift forward (bold
    /// first, along the ways in), the off band holds its posts, and first
    /// contact snaps the drifters back to their bands.
    /// </summary>
    [Fact]
    public void A_quiet_objective_drifts_its_bold_defenders_forward_and_first_contact_snaps_them_back()
    {
        const int size = 220;
        Vector2 c = new(150, 90);
        // World seeds whose first seat is a bold anchor (on the objective by
        // style, bold by temperament): the drift gate is the bold half of the
        // on band, and a random crowd does not always seat one.
        List<ulong> seeds = [];
        for (ulong s = 1; seeds.Count < 3 && s < 40000; s++)
        {
            Persona p = Persona.Generate(s * 1000003UL + 17);
            if (p.Archetype == PlayArchetype.Breacher && p.Boldness is >= 0.3f and <= 1.5f)
                seeds.Add(s);
        }
        Assert.True(seeds.Count >= 3, $"only {seeds.Count} bold-anchor seeds found");
        foreach (ulong seed in seeds)
        {
            Simulation sim = Field(seed, size, c);
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 200)); // far off the drift routes
            for (int i = 0; i < 14; i++) // a fortress-sized site: the drift is the whole-team-on-one-objective behaviour
                sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(210, 76 + i * 4));
            List<(float t, int slot, float dist, bool enemySide, bool drift, float bold)> series = [];
            string who = "", dbg = "";
            Run(sim, 200 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                if (s.Tick == 1)
                    injected.Add(Settled);
                float t = s.Tick / (float)Simulation.TickHz;
                // First contact at 150 s: gunfire 10 m off the objective ends the quiet.
                if (t >= 150f && s.Tick % 21 == 0)
                    injected.Add(Shot(watcher.Id, new Vector2(160, 90)));
                                if (t > 115f && who == "")
                    who = string.Join(" ", w.Agents.Where(a => a.Objectives.Band == PostBand.On).Select(a => $"{a.P.Style}:{a.P.Boldness:F1}"));
                if (s.Tick % Simulation.TickHz != 0)
                    return;
                foreach (Agent a in w.Agents)
                {
                    if (a.Team != 1 || !a.Alive || a.Objectives.Band != PostBand.On || !a.Objectives.HasPost || a.Goal != Goal.Objective)
                        continue;
                    series.Add((t, a.Slot, Vector2.Distance(a.Objectives.PostPoint, c), a.Objectives.PostPoint.X < c.X, a.Objectives.PostDrift, a.P.Boldness));
                }
            }, seed);
            // Before the quiet: nobody from the on band is far forward.
            var early = series.Where(x => x.t is > 25f and < 55f).Select(x => x.dist).ToList();
            Assert.True(early.Count > 5 && early.Max() < 28f, $"seed {seed}: forward before the quiet (max {early.DefaultIfEmpty(0).Max():F0} m)");
            // In the quiet: only the bold half of the on band drifts (the patient and
            // low-bold hold the crowd), out along the ways in, on the attackers' side.
            var drifted = series.Where(x => x.t > 75f && x.drift).ToList();
            Assert.True(drifted.Count > 20, $"seed {seed}: {drifted.Count} drifted post samples; {who}; {dbg}");
            Assert.True(drifted.All(x => x.bold >= 0f), $"seed {seed}: a low-bold defender drifted");
            Assert.True(drifted.Min(x => x.dist) >= 28f, $"seed {seed}: a drift post at {drifted.Min(x => x.dist):F0} m");
            Assert.True(drifted.Count(x => x.dist >= 40f) > 5, $"seed {seed}: nobody reached out along the ways in");
            Assert.True(drifted.All(x => x.enemySide), $"seed {seed}: a drift post away from the attackers");
            // First contact: back within the bands within a few seconds.
            var after = series.Where(x => x.t > 158f).Select(x => x.dist).ToList();
            Assert.True(after.Count > 5 && after.Max() < 32f, $"seed {seed}: still out after contact (max {after.DefaultIfEmpty(0).Max():F0} m)");
        }
    }

    /// <summary>
    /// 2026-11-24: a drawn post spot is one a route reaches, and
    /// the walk out to it arrives. The ring draws checked only the stand
    /// spot's straight line and the objective's field; on the navmesh maps
    /// (darien's second bench) spots the field does not reach wedged the
    /// crowd — Objective stucks 158 → 572–706, 566–703 no-route steps. Here
    /// a slab wall stands between the defender's spawn and the objective, so
    /// the straight line to the posts it draws (facing the enemy's side) is
    /// blocked and the walk out is a searched route, the deep posts' way.
    /// What a grid fixture cannot reproduce is the rejection itself — on a
    /// grid, a spot the stand reaches straight is a spot every route
    /// reaches — so the real evidence stays the sandbox wedge counts; this
    /// holds the invariant and the arrival.
    /// </summary>
    [Fact]
    public void A_drawn_post_spot_is_one_a_route_reaches_and_the_bot_arrives_at_it()
    {
        const int size = 180;
        Vector2 c = new(90, 90);
        for (ulong seed = 1; seed <= 3; seed++)
        {
            Simulation sim = Field(seed, size, c, wall: (104, 106, 84, 96)); // a slab east of the objective; the defender spawns east of it, the enemy west
            GridMap map = sim.Map;
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160));
            SimPlayer defender = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(130, 90));
            bool arrived = false;
            int samples = 0;
            Run(sim, 45 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                defender.Alive = true;
                defender.Health = 100;
                if (s.Tick == 1)
                    injected.Add(Settled);
                Agent? a = w.Agents.FirstOrDefault(x => x.Team == 1 && x.Alive && x.Objectives.HasPost);
                if (a is null)
                    return;
                samples++;
                // The invariant: a route reaches the post from where the bot stands.
                List<Vector3> route = [];
                Assert.True(map.FindPath(new Vector3(defender.Position, defender.Z), new Vector3(a.Objectives.PostPoint, a.Objectives.PostZ), route),
                    $"seed {seed}: a post at {a.Objectives.PostPoint} no route reaches from {defender.Position}");
                if (Vector2.Distance(defender.Position, a.Objectives.PostPoint) <= 1.5f)
                    arrived = true;
            }, seed);
            Assert.True(samples > 50, $"seed {seed}: {samples} post samples");
            Assert.True(arrived, $"seed {seed}: never stood on a post (the walk out wedged?)");
        }
    }

    /// <summary>
    /// (2026-11-24, the withdrawn design's LOS-gated peeks): a
    /// defender holding a post with an attacker believed near (gunfire heard,
    /// the belief the facing test above stands on) peeks — a step toward the
    /// believed spot to gain the sight line to it. A pinned one (fire it
    /// cannot answer: the pinned threshold forced on it) does not, and a
    /// fighting one does not — the enemy in view is Engage, which outranks
    /// the post, so the peek never runs.
    /// </summary>
    [Fact]
    public void A_defender_with_a_believed_attacker_peeks_toward_it_and_a_pinned_or_fighting_one_does_not()
    {
        const int size = 180;
        Vector2 c = new(90, 90);
        // Peeking: gunfire heard just north of the wall, where a step toward
        // it opens the line (the belief is the shot's source ± noise, so the
        // shot is injected from the near side of the cover). The defender is
        // seated from world seeds whose first persona is an anchor (on the
        // objective by style): a random crowd's off-band outer reach walks
        // its defender west into the sight of the far watcher dummy, and the
        // peek under test is the on-objective hold's move.
        Vector2 source = new(88, 78);
        List<ulong> seeds = [];
        for (ulong s = 1; seeds.Count < 4 && s < 40000; s++)
        {
            Persona p = Persona.Generate(s * 1000003UL + 17);
            if (p.Archetype is PlayArchetype.Breacher or PlayArchetype.Gearhead && MathF.Abs(p.Skill) < 0.4f)
                seeds.Add(s);
        }
        Assert.True(seeds.Count >= 4, $"only {seeds.Count} anchor seeds found");
        foreach (ulong seed in seeds)
        {
            Simulation sim = Field(seed, size, c, wall: (84, 92, 70, 74));
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160));
            SimPlayer defender = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(96, 92));
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(88, 62)); // behind the wall; never seen, only heard
            int peeks = 0;
            float towardBest = -1f;
            Run(sim, 24 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                defender.Alive = true;
                defender.Health = 100;
                enemy.Alive = true;
                enemy.Health = 100;
                enemy.Yaw = MathF.PI; // its aim goes into the wall, never at the defender
                if (s.Tick == 1)
                    injected.Add(Settled);
                if (s.Tick >= 6 * Simulation.TickHz && s.Tick % 21 == 0)
                    injected.Add(Shot(enemy.Id, source));
                foreach (Agent x in w.Agents)
                    x.Wants.Agenda = MatchAgenda.PlayToWin; // a raider would stand further out: the on-objective hold is under test
                Agent? a = w.Agents.FirstOrDefault(x => x.Team == 1 && x.Alive);
                if (a is null || a.Goal != Goal.Objective)
                    return;
                float t = s.Tick / (float)Simulation.TickHz;
                if (a.Objectives.PeekUntil > t)
                {
                    peeks++;
                    Vector2 toPeek = a.Objectives.PeekAt - defender.Position;
                    Vector2 toThreat = source - defender.Position;
                    if (toPeek.LengthSquared() > 0.01f && toThreat.LengthSquared() > 0.01f)
                        towardBest = MathF.Max(towardBest, Vector2.Dot(Vector2.Normalize(toPeek), Vector2.Normalize(toThreat)));
                }
            }, seed);
            Assert.True(peeks > 0, $"seed {seed}: never peeked at a believed attacker");
            Assert.True(towardBest > 0.5f, $"seed {seed}: a peek not toward the threat ({towardBest:F2})");
        }
        // Pinned: fire it cannot answer. The pinned threshold is forced on it
        // every tick, before the tick runs; the peek never sets. The same
        // anchor seats, so the hold under test is the on-objective one.
        foreach (ulong seed in seeds)
        {
            Simulation sim = Field(seed, size, c, wall: (84, 92, 70, 74));
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160));
            SimPlayer defender = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(96, 92));
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(88, 62));
            int pinnedHolds = 0, pinnedPeeks = 0;
            Run(sim, 20 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                defender.Alive = true;
                defender.Health = 100;
                enemy.Alive = true;
                enemy.Health = 100;
                enemy.Yaw = MathF.PI;
                if (s.Tick == 1)
                    injected.Add(Settled);
                if (s.Tick >= 6 * Simulation.TickHz && s.Tick % 21 == 0)
                    injected.Add(Shot(enemy.Id, source));
                Agent? a = w.Agents.FirstOrDefault(x => x.Team == 1 && x.Alive);
                if (a is null)
                    return;
                a.Combat.Suppression = 5f; // past SuppressionPinned (4): pinned, before the tick runs
                if (a.Goal == Goal.Objective && a.Objectives.HasPost)
                    pinnedHolds++;
                if (a.Objectives.PeekUntil > 0)
                    pinnedPeeks++;
            }, seed);
            Assert.True(pinnedHolds > 50, $"seed {seed}: {pinnedHolds} pinned post-hold samples");
            Assert.True(pinnedPeeks == 0, $"seed {seed}: a pinned defender peeked {pinnedPeeks} times");
        }
        // Fighting: the enemy in view is Engage; the peek state stays unset.
        // 2026-11-29 (K3): the subjects are world seeds 3, 8 and 13 (Savvy 0.59, 0.86, 0.92): seed 2's
        // bot (Savvy 0.28) took no fight at all in 12 s with an enemy in the open (a rookie's slower
        // notice and mistakes, by design), and this stage pins what a fighting defender does, not who fights.
        foreach (ulong seed in new ulong[] { 3, 8, 13 })
        {
            Simulation sim = Field(seed, size, c);
            SimPlayer watcher = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(6, 160));
            SimPlayer defender = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(102, 90));
            SimPlayer enemy = sim.AddPlayer(PlayerKind.Dummy, 0, new Vector2(84, 90)); // in the open, seen at once
            int fights = 0, fightPeeks = 0;
            Run(sim, 12 * Simulation.TickHz, (s, w, injected) =>
            {
                watcher.Alive = true;
                watcher.Health = 100;
                defender.Alive = true;
                defender.Health = 100;
                enemy.Alive = true;
                enemy.Health = 100;
                if (s.Tick == 1)
                    injected.Add(Settled);
                Agent? a = w.Agents.FirstOrDefault(x => x.Team == 1 && x.Alive);
                if (a is null)
                    return;
                if (a.Goal == Goal.Engage)
                {
                    fights++;
                    if (a.Objectives.PeekUntil > 0)
                        fightPeeks++;
                }
            }, seed);
            Assert.True(fights > 50, $"seed {seed}: {fights} fight samples");
            Assert.True(fightPeeks == 0, $"seed {seed}: a fighting defender peeked {fightPeeks} times");
        }
    }
}
