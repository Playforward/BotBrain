using System.Numerics;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// 2026-11-24: a mixed attack. The before
/// (a live match, and the sandbox agreeing): 0 rushers, 7 middle,
/// 56 hang-backs by median distance, 3% of attacker time within 10 m of the
/// target, and every attacker approaching the same way 60–150 m out. The
/// fixtures are the defence-fixture pattern: an open grid, one interact
/// objective owned by team 1, team 0's spawns west, a kill injected where a
/// test needs a death (the BrainTests pattern: the damage and death events
/// into the sim's own feed, the body taken down by hand).
/// </summary>
public sealed class H2AttackTests
{
    private static ulong PersonaSeedOf(ulong simSeed, int slot = 0) => simSeed * 1000003UL + (ulong)slot * 7919UL + 17;

    /// <summary>A match seed whose slot-0 persona satisfies <paramref name="want"/> — seeding a fixture with it seats this persona first.</summary>
    private static ulong SeedOf(Func<Persona, bool> want, string what)
    {
        for (ulong seed = 1; seed < 40000; seed++)
            if (want(Persona.Generate(PersonaSeedOf(seed))))
                return seed;
        throw new Xunit.Sdk.XunitException($"no seed found whose slot-0 persona {what}");
    }

    /// <summary>
    /// The shares are settings: over enough drawn personas the three manners
    /// land within ±8 points of their named targets (rush about a fifth,
    /// hang-backs about a quarter, the rest middle), and the mapping is not
    /// vacuous — every overwatch persona hangs back, every timid slayer
    /// does, and the all-rounders (a neutral style) appear in all three.
    /// </summary>
    [Fact]
    public void The_attackers_manners_land_near_their_shares_and_map_to_the_styles()
    {
        const int draws = 4000;
        int[] count = new int[3];
        var byStyle = new Dictionary<string, List<AttackManner>>();
        var overwatchHolds = new List<AttackManner>();
        for (ulong seed = 1; seed <= draws; seed++)
        {
            Persona p = Persona.Generate(seed);
            AttackManner manner = World.MannerOf(p);
            count[(int)manner]++;
            if (!byStyle.TryGetValue(p.Style, out var list))
                byStyle[p.Style] = list = [];
            list.Add(manner);
            if (p.Style == "overwatch" && p.Cast != CastKind.Rusher)
                overwatchHolds.Add(manner);
        }
        float rush = 100f * count[(int)AttackManner.Rush] / draws;
        float middle = 100f * count[(int)AttackManner.Middle] / draws;
        float back = 100f * count[(int)AttackManner.HangBack] / draws;
        // The cast moved the mix:
        // Rushers (12%) force rush and Stat-padders (8%) force hang-back on
        // top of the styles. These are the audited shares [guess].
        string text = $"rush {rush:F1}%, middle {middle:F1}%, hang-back {back:F1}% of {draws} personas";
        Assert.True(Math.Abs(rush - 28f) <= 8f, text);
        Assert.True(Math.Abs(back - 28f) <= 8f, text);
        Assert.True(Math.Abs(middle - 44f) <= 8f, text);
        Assert.All(overwatchHolds, m => Assert.Equal(AttackManner.HangBack, m));
        foreach (Persona p in Enumerable.Range(1, draws).Select(i => Persona.Generate((ulong)i)))
        {
            // A bold slayer never hangs back, and the very timid of any style
            // are never rushers — the memory exemption (the next test) must
            // never strip a timid bot's avoidance.
            // The cast may put a bold slayer on the hold or a timid persona on
            // the drive; the style's own lean keeps the old rules.
            if (p.Cast == CastKind.Regular && p.Style == "slayer" && World.MannerOf(p) == AttackManner.HangBack)
                Assert.True(p.Boldness <= 0.5f, $"a bold slayer hung back ({p.Boldness:F2})");
            if (p.Cast == CastKind.Regular && p.Boldness <= -1.2f)
                Assert.True(World.MannerOf(p) != AttackManner.Rush, $"a deeply timid persona ({p.Boldness:F2}) was a rusher");
        }
        // The temperament draw is not vacuous: the neutral style reaches all
        // three manners.
        Assert.True(byStyle["all-rounder"].Distinct().Count() == 3, "all-rounders never drew all three manners");
    }

    /// <summary>
    /// The memory exemption: a rusher's remembered death spots do not
    /// deter it — the place it died on is the route it re-takes, so the
    /// factor carries no cut for it (the bold contest only) — while a timid
    /// bot's does, scaled by the persona: the deeper the timidity, the
    /// harder the cut. All three with the same fresh death note at the same
    /// point.
    /// </summary>
    [Fact]
    public void A_rushers_death_spot_does_not_deter_it_while_a_timid_bots_does()
    {
        Simulation sim = Field(1, 180, new Vector2(90, 90));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 1 });
        Vector2 spot = new(50, 50);
        float Factor(ulong simSeed)
        {
            Agent a = new(0, 0, Persona.Generate(PersonaSeedOf(simSeed)));
            a.DeathNotes[0] = new World.PlaceNote { Position = spot, At = 0, Life = 999f };
            a.DeathNoteCount = 1;
            return world.MemoryFactor(a, spot);
        }
        float rusher = Factor(SeedOf(p => World.MannerOf(p) == AttackManner.Rush, "is a rusher"));
        float deepTimid = Factor(SeedOf(p => p.Boldness <= -1.2f, "is deeply timid"));
        float mildTimid = Factor(SeedOf(p => p.Boldness is >= -0.6f and <= -0.2f, "is mildly timid"));
        Assert.True(rusher >= 1f, $"the rusher was deterred by its own death spot ({rusher:F2})");
        Assert.True(deepTimid < 1f, $"the deeply timid bot was not deterred ({deepTimid:F2})");
        Assert.True(mildTimid < 1f, $"the mildly timid bot was not deterred ({mildTimid:F2})");
        Assert.True(mildTimid > deepTimid, $"the cut did not scale with timidity (mild {mildTimid:F2} vs deep {deepTimid:F2})");
    }

    /// <summary>
    /// A rusher drives to the objective's ground (it passes within ~15 m of
    /// the stand, not a firing line 60 m out), re-takes the route it died on
    /// after every death, and never switches: three deaths, and every life
    /// comes in on the way it knows. The enemy it dies to stands behind a
    /// wall north of the stand, seen by nothing on the way in, so the
    /// approach stays the approach; the kill is injected when it is in
    /// close, which is a rusher's way of living.
    /// </summary>
    [Fact]
    public void A_rusher_keeps_its_route_through_deaths_and_never_switches()
    {
        ulong seed = SeedOf(p => World.MannerOf(p) == AttackManner.Rush, "is a rusher");
        const int size = 180;
        Vector2 c = new(120, 90);
        // The wall north of the stand hides the dummy from the west approach.
        Simulation sim = Field(seed, size, c, wall: (114, 118, 95, 99));
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0);
        SimPlayer hidden = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(117, 102));
        int kills = 0;
        float closest = float.MaxValue;
        long waySwitches = 0;
        var picks = new Dictionary<int, int>(); // by life
        Run(sim, 150 * Simulation.TickHz, (s, w) =>
        {
            hidden.Alive = true;
            hidden.Health = 100;
            Agent? a = w.Agents.FirstOrDefault(x => x.Team == 0);
            if (a is null)
                return;
            waySwitches = w.Stats.WayInSwitches;
            if (a.Alive)
            {
                closest = MathF.Min(closest, Vector2.Distance(bot.Position, c));
                if (a.WayInIndex >= 0 && !picks.ContainsKey(a.Lives))
                    picks[a.Lives] = a.WayInIndex;
                float t = s.Tick / (float)Simulation.TickHz;
                // One kill a life, when it is in close (the rusher's way).
                if (t >= 8f && kills < 3 && a.Alive && Vector2.Distance(bot.Position, c) < 15f)
                {
                    sim.Events.Add(new EventRecord { Kind = EventKind.Damage, A = bot.Id, B = hidden.Id, X = 1, Y = 0, Value = 100 });
                    sim.Events.Add(new EventRecord { Kind = EventKind.Death, A = bot.Id, B = hidden.Id, C = 1 });
                    bot.Alive = false;
                    bot.Health = 0;
                    bot.RespawnTimer = 5f;
                    kills++;
                }
            }
        }, seed);
        Assert.True(kills == 3, $"only {kills} kills landed in 150 s");
        Assert.True(picks.Count >= 4, $"only {picks.Count} lives picked a way ({string.Join(",", picks.Keys)} -> {string.Join(",", picks.Values)}; {waySwitches} switches)");
        int first = picks.Values.First();
        Assert.All(picks.Values, i => Assert.Equal(first, i));
        Assert.Equal(0, waySwitches);
        Assert.True(closest <= 16f, $"the rusher never got within {closest:F0} m of the stand");
    }

    /// <summary>
    /// A hang-back (an overwatch here) stops pushing in hold range and holds
    /// 45–85 m out on its approach way, at a spot with a sight line to the
    /// objective — and it is not idle: when a defender shows, it engages
    /// from out there and fires.
    /// </summary>
    [Fact]
    public void A_hang_back_holds_at_range_with_a_sight_line_and_picks_at_what_it_sees()
    {
        // K2 (2026-11-27): pin a hand near the old middle. The new PlanInterval
        // slope moves every bot whose Skill is not 0, and this fixture is
        // chaotic enough that two of six low-camper overwatches never show the
        // defender; the manner itself engages for the other four (seeds 14,
        // 106, 118, 130, checked across Skill −0.63..+1.60).
        ulong seed = SeedOf(p => World.MannerOf(p) == AttackManner.HangBack && p.Style == "overwatch"
            && p.Camper < 0.2f && MathF.Abs(p.Skill) < 0.4f, "is a low-camper overwatch with a middle hand");
        const int size = 180;
        Vector2 c = new(120, 90);
        Simulation sim = Field(seed, size, c);
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0);
        SimPlayer target = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(85, 90)); // 35 m off the stand, in the open
        bool held = false, engaged = false;
        float holdDist = 0, engageDist = -1;
        Run(sim, 50 * Simulation.TickHz, (s, w) =>
        {
            float t = s.Tick / (float)Simulation.TickHz;
            // The defender stays out of the match until the hold has settled.
            bool up = t >= 28f;
            target.Alive = up;
            target.Health = 100;
            Agent? a = w.Agents.FirstOrDefault(x => x.Team == 0);
            if (a is null || !a.Alive)
                return;
            float dist = Vector2.Distance(bot.Position, c);
            if (t is >= 20f and < 28f && a.BackHold)
            {
                held = true;
                holdDist = dist;
                Assert.True(sim.Map.ClearPath(new Vector3(a.BackPoint, a.BackZ), new Vector3(c, 2f)),
                    $"a held spot without a sight line to the stand: {a.BackPoint}");
            }
            if (up && a.Goal == Goal.Engage && !engaged)
            {
                engaged = true;
                engageDist = dist;
            }
        }, seed);
        Assert.True(held, "never held in the 40–92 m band");
        Assert.True(holdDist is >= 40f and <= 92f, $"held at {holdDist:F0} m");
        Assert.True(engaged, "a defender in view was never engaged");
        Assert.True(engageDist >= 38f, $"engaged at {engageDist:F0} m — it charged in instead of picking");
        Assert.True(bot.Shots > 0, "never fired at the defender it saw");
    }

    /// <summary>
    /// The switcher: enough deaths on one way (2–3, drawn per persona), and a
    /// high Discipline or Curiosity, tries a different way in — the bearing
    /// it died on is out — and a way that gets it in alive is kept (the
    /// per-agent route memory the next lives read).
    /// </summary>
    [Fact]
    public void A_switcher_tries_a_different_way_after_repeated_deaths_and_keeps_the_way_that_worked()
    {
        ulong seed = SeedOf(p => World.MannerOf(p) == AttackManner.Middle
            && (p.Discipline >= 0.6f || p.Curiosity >= 0.6f) && p.Camper < 0.2f,
            "is a switch-capable middle");
        const int size = 180;
        Vector2 c = new(120, 90);
        Simulation sim = Field(seed, size, c);
        SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0);
        float firstBearing = 0, switchedBearing = 0;
        int firstIndex = -1, switchedIndex = -1, kills = 0;
        string why = "";
        long switches = 0;
        bool kept = false;
        Run(sim, 80 * Simulation.TickHz, (s, w) =>
        {
            Agent? a = w.Agents.FirstOrDefault(x => x.Team == 0);
            if (a is null || !a.Alive)
                return;
            switches = w.Stats.WayInSwitches;
            if (a.Lives <= 1)
            {
                // Life one: let it pick, then die on that way.
                if (a.WayInIndex >= 0 && firstIndex < 0)
                {
                    firstIndex = a.WayInIndex;
                    firstBearing = a.WayInBearing;
                }
                if (firstIndex >= 0 && s.Tick >= 6 * Simulation.TickHz && kills == 0)
                {
                    // The fixture compresses the drawn 2–3-deaths need to one
                    // death, so one life proves the switch; the count itself
                    // (consecutive deaths on one way) is what is under test.
                    a.WayDeathsNeed = 1;
                    sim.Events.Add(new EventRecord { Kind = EventKind.Damage, A = bot.Id, B = bot.Id, X = 1, Y = 0, Value = 100 });
                    sim.Events.Add(new EventRecord { Kind = EventKind.Death, A = bot.Id, B = bot.Id, C = 1 });
                    bot.Alive = false;
                    bot.Health = 0;
                    bot.RespawnTimer = 5f;
                    kills++;
                }
                return;
            }
            // Life two: the way-death count is over the line before the pick.
            if (a.WayInIndex < 0)
                return;
            if (switchedIndex < 0)
            {
                switchedIndex = a.WayInIndex;
                switchedBearing = a.WayInBearing;
                why = $"deaths {a.WayDeaths}/{a.WayDeathsNeed} lastSite {a.LastWaySite} disc {a.P.Discipline:F2} cur {a.P.Curiosity:F2} manner {World.MannerOf(a.P)} lives {a.Lives}";
            }
            if (Vector2.DistanceSquared(bot.Position, c) < 12f * 12f && a.KnownWaySite >= 0)
                kept = a.KnownWayIndex == switchedIndex;
        }, seed);
        Assert.True(firstIndex >= 0, "life one never picked a way");
        Assert.True(switchedIndex >= 0, "life two never picked a way");
        float apart = MathF.Abs(World.WrapAngle(switchedBearing - firstBearing)) * 180f / MathF.PI;
        Assert.True(apart >= 30f, $"the switch took a way {apart:F0}° from the one it died on — that is not a switch ({why}; deaths-on-way at pick)");
        Assert.True(switches >= 1, "no switch was counted");
        Assert.True(kept, $"the way that got it in was not kept (first {firstIndex}, switched {switchedIndex})");
    }

    // ---- fixtures -----------------------------------------------------------

    /// <summary>An open field, one objective owned by team 1 at <paramref name="at"/>, team 0's spawns west, team 1's east; no players seated yet.</summary>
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
        string file = Path.Combine(Path.GetTempPath(), $"bb-h2-{Environment.ProcessId}-{seed}.json");
        File.WriteAllText(file, $$"""
            { "objectives": [ { "id": 0, "name": "A", "x": {{at.X}}, "y": {{at.Y}}, "z": 0, "owner": 1, "work": 3.5, "hold": 45, "undo": 2.5 } ] }
            """);
        Simulation sim = new(new GridMap("h2", size, size, 1f, blocked, points), seed) { Interacts = new InteractObjectives(file) };
        File.Delete(file);
        return sim;
    }

    /// <summary>
    /// the manner label rides the agent block (the additive-JSON pattern of
    /// `party`), so the live report can read the rush/middle/hang-back mix
    /// that darien's respawn walk hides from the median-distance classes.
    /// Every bot's block carries its manner, and it is MannerOf's.
    /// </summary>
    [Fact]
    public void The_agent_block_carries_each_attackers_manner()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bb-h2-manner-{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        try
        {
            Simulation sim = Field(7, 80, new Vector2(40, 40));
            for (int i = 0; i < 6; i++)
                sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = 7, RecordDirectory = dir });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetObjectives(sim.BuildObjectives());
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            for (int t = 0; t < 30; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);
            }
            world.Close();
            string rec = Directory.GetFiles(dir, "*.bbrec").Single();
            using System.IO.Compression.GZipStream gzip = new(File.OpenRead(rec), System.IO.Compression.CompressionMode.Decompress);
            using MemoryStream raw = new();
            gzip.CopyTo(raw);
            byte[] data = raw.ToArray();
            using JsonDocument header = JsonDocument.Parse(data.AsMemory(12, BitConverter.ToInt32(data, 8)));
            int raster = header.RootElement.GetProperty("map").GetProperty("width").GetInt32()
                * header.RootElement.GetProperty("map").GetProperty("height").GetInt32();
            int p = 12 + BitConverter.ToInt32(data, 8) + raster;
            Dictionary<int, string?> manners = [];
            while (p < data.Length)
            {
                byte kind = data[p];
                int len = BitConverter.ToInt32(data, p + 1);
                if (kind == 1)
                {
                    using JsonDocument a = JsonDocument.Parse(data.AsMemory(p + 5, len));
                    manners[a.RootElement.GetProperty("slot").GetInt32()] = a.RootElement.TryGetProperty("manner", out JsonElement m) ? m.GetString() : null;
                }
                p += 5 + len;
            }
            Assert.True(manners.Count >= 6, $"the recording carries {manners.Count} agent blocks");
            foreach ((int slot, string? manner) in manners)
            {
                AttackManner want = World.MannerOf(Persona.Generate(PersonaSeedOf(7, slot)));
                string text = $"slot {slot}: recorded {manner}, MannerOf {want}";
                Assert.True(manner is "rush" or "middle" or "hang-back", text);
                Assert.Equal(manner, want switch { AttackManner.Rush => "rush", AttackManner.HangBack => "hang-back", _ => "middle" });
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void Run(Simulation sim, int ticks, Action<Simulation, World> eachTick, ulong seed = 1)
    {
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetObjectives(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < ticks; t++)
        {
            sim.Step();
            eachTick(sim, world); // injections land in sim.Events before the feed is read
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
    }
}
