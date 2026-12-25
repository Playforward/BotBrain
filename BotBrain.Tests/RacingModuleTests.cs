using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;
using Car = BotBrain.Sandbox.RacingArena.Car;

namespace BotBrain.Tests;

/// <summary>Racing where the track is the whole of the game (V2-K): the quick way round, the other cars, what is spent and spared, and what a bend teaches.</summary>
public sealed class RacingModuleTests(ITestOutputHelper output)
{
    // ---- The thin slice

    [Fact]
    public void RacingThinSliceTest()
    {
        for (ulong seed = 1; seed <= 5; seed++)
        {
            using RacingArena arena = new(RacePlan.Oval(), seed);
            arena.Play(120);
            output.WriteLine($"seed {seed}: " + arena.Summary());
            Assert.True(arena.AllThere, arena.Summary());
            Assert.Equal(0, arena.World.Stats.Faults);
            Assert.All(arena.Cars, c => Assert.Equal(2, c.LapS.Count));
        }
    }

    [Fact]
    public void Only_its_own_kind_of_game_plays_a_track()
    {
        using RacingArena arena = new(RacePlan.Oval(), 1);
        Assert.Equal(["race"], arena.World.Ctx.Modules.Select(m => m.Id));
        Assert.Null(arena.World.Mind.JobFor);
        Assert.Empty(arena.World.SkippedGoals);
        Assert.Equal("race", arena.World.Ctx.ModuleOfMode[RacingArena.Mode]!.Id);
    }

    /// <summary>The same wheel in a game that has a level round its track: that is driving as it was, and no business of this module's.</summary>
    [Fact]
    public void A_track_beside_a_map_leaves_driving_as_it_was()
    {
        using RacingArena arena = new(RacePlan.Oval(), 1);
        Manifest both = Json.Decode<Manifest>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(arena.Manifest, Json.Options));
        both.Space.Map = new MapRef { Id = "town", Hash = "0" };
        World world = new(2, both, new GridMap("town", 64, 64, 1f, new byte[4096], []), new BrainOptions { Seed = 1 });
        Assert.DoesNotContain("race", world.Ctx.Modules.Select(m => m.Id));
        Assert.Contains("vehicles", world.Ctx.Modules.Select(m => m.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void It_races_over_a_real_link_with_no_map_package(bool buttons)
    {
        using WireLink link = new(new GridMap("other", 8, 8, 1f, new byte[64], []), new BrainOptions { Seed = 3, ForceFullFidelity = true });
        RacePlan plan = RacePlan.Oval();
        plan.Buttons = buttons;
        using RacingArena arena = new(plan, 3);
        Welcome welcome = link.Hello(arena.Manifest);
        Assert.True(welcome.MapLoaded, string.Join("; ", welcome.Errors ?? []));
        Assert.Contains("control_mode:car", welcome.Accepted);
        Assert.Contains("goal:course_race", welcome.Accepted);
        Assert.DoesNotContain(welcome.Rejected, r => r.StartsWith("perception:"));
        link.Frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = [.. arena.Cars.Select(c => new SeatInfo { Slot = c.Slot, Team = c.Team })] });
        link.Frames.WriteJson(MessageType.Objectives, arena.Goals());
        bool told = false;
        for (int t = 0; t < 120 * RacingArena.Hz && !arena.AllThere; t++)
        {
            if (!told && arena.Now > RacingArena.LightsS)
            {
                told = true; // the arena's own events go to its own world
                link.Frames.WriteJson(MessageType.Objectives, arena.Goals());
            }
            arena.Step((seen, act) =>
            {
                ActFrame answer = link.Play(seen);
                (act.Count, act.Records) = (answer.Count, answer.Records);
            });
        }
        Assert.True(arena.AllThere, arena.Summary());
    }

    // ---- Whole races

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Eight_race_and_the_able_are_quicker(bool sprint)
    {
        List<Car> all = [];
        List<(double Skill, double Lap)> drivers = [];
        for (ulong seed = 1; seed <= 10; seed++)
        {
            using RacingArena arena = new(sprint ? RacePlan.Sprint() : RacePlan.Circuit(), seed);
            arena.Play(sprint ? 200 : 300);
            all.AddRange(arena.Cars);
            foreach (Car c in arena.Cars.Where(c => c.LapS.Count > 0))
                drivers.Add((arena.World.Agents[c.Slot].P.Skill, c.MeanLap));
            Assert.Equal(0, arena.World.Stats.Faults);
        }
        double rho = Spearman([.. drivers.Select(d => d.Skill)], [.. drivers.Select(d => -d.Lap)]);
        output.WriteLine($"{all.Count(c => !double.IsNaN(c.FinishedAt))} of {all.Count} finished; skill against lap time {rho:F2}; still at most {all.Max(c => c.LongestStill):F1} s; "
            + $"per car {all.Average(c => c.Offs):F1} off, {all.Average(c => c.Walls):F1} walls, {all.Average(c => c.Spins):F1} spins, {all.Average(c => c.Knocks):F1} knocks; back within {all.SelectMany(c => c.BackS).DefaultIfEmpty().Max():F1} s");
        Assert.True(all.Count(c => !double.IsNaN(c.FinishedAt)) >= 0.95 * all.Count);
        Assert.True(all.Max(c => c.LongestStill) < 10);
        Assert.Equal(0, all.Sum(c => c.BadPresses));
        Assert.True(rho >= 0.45, $"skill against lap time {rho:F2}");
    }

    private static double Spearman(double[] a, double[] b)
    {
        static double[] Ranks(double[] v)
        {
            int[] order = [.. Enumerable.Range(0, v.Length).OrderBy(i => v[i])];
            double[] rank = new double[v.Length];
            for (int k = 0; k < order.Length; k++)
                rank[order[k]] = k;
            return rank;
        }
        double[] x = Ranks(a), y = Ranks(b);
        double mx = x.Average(), my = y.Average();
        return x.Zip(y, (p, q) => (p - mx) * (q - my)).Sum() / Math.Sqrt(x.Sum(p => (p - mx) * (p - mx)) * y.Sum(q => (q - my) * (q - my)));
    }

    // ---- Different people

    private static ulong[] Bold(int n) => People.Like((in MindFrame m) => m.Aggression > 0.75f && m.DuelMentality == DuelMentality.EgoDuelist, n);
    private static ulong[] Cautious(int n) => People.Like((in MindFrame m) => m.Patience > 0.75f && m.DuelMentality == DuelMentality.Pragmatist, n);

    /// <summary>Four of each on one grid, race after race; whose are which.</summary>
    private static (List<Car> Bold, List<Car> Cautious) Mixed(int races, ulong seed, ulong[] bold, ulong[] cautious)
    {
        (List<Car> A, List<Car> B) all = ([], []);
        for (int g = 0; g < races; g++)
        {
            ulong[] people = [.. Enumerable.Range(0, 8).Select(i => i % 2 == 0 ? bold[(4 * g + i / 2) % bold.Length] : cautious[(4 * g + i / 2) % cautious.Length])];
            using RacingArena arena = new(RacePlan.Circuit(), seed + (ulong)g, people: people);
            arena.Play(300);
            Assert.Equal(0, arena.World.Stats.Faults);
            all.A.AddRange(arena.Cars.Where(c => c.Slot % 2 == 0));
            all.B.AddRange(arena.Cars.Where(c => c.Slot % 2 == 1));
        }
        return all;
    }

    [Fact]
    public void The_bold_dive_and_burn_and_the_cautious_keep_out_of_trouble()
    {
        (List<Car> bold, List<Car> cautious) = Mixed(20, 300, Bold(40), Cautious(40));
        static double PerLap(List<Car> who, Func<Car, double> what) => who.Sum(what) / who.Sum(c => c.LapS.Count);
        double risksA = PerLap(bold, c => c.Dives + c.Drifts), risksB = PerLap(cautious, c => c.Dives + c.Drifts);
        double troubleA = PerLap(bold, c => c.Incidents), troubleB = PerLap(cautious, c => c.Incidents);
        double nitroA = bold.SelectMany(c => c.FirstNitro).Average(), nitroB = cautious.SelectMany(c => c.FirstNitro).Average();
        // The one being passed makes room too, each in its own way: so the same kind of rival for both.
        static double Room(List<Car> who, int kind) => who.SelectMany(c => c.ClearM.Where((_, i) => c.WentPast[i] % 2 == kind)).Average();
        double roomA = (Room(bold, 0) + Room(bold, 1)) / 2, roomB = (Room(cautious, 0) + Room(cautious, 1)) / 2;
        foreach ((string who, List<Car> cars) in new[] { ("bold", bold), ("cautious", cautious) })
            for (int lap = 0; lap < 3; lap++)
                output.WriteLine($"{who}, lap {lap + 1}: first nitro at " + string.Join(" ", cars.Where(c => c.FirstNitro.Count > lap).Select(c => c.FirstNitro[lap]).Order().Where((_, i) => i % 8 == 0).Select(f => $"{f:F2}")));
        output.WriteLine($"a lap: dives {PerLap(bold, c => c.Dives):F2} against {PerLap(cautious, c => c.Dives):F2}, drifts {PerLap(bold, c => c.Drifts):F2} against {PerLap(cautious, c => c.Drifts):F2}; "
            + $"off or into the wall {troubleA:F2} against {troubleB:F2}; first nitro {nitroA:P0} round against {nitroB:P0}; room beside another {roomA:F2} m ({bold.Sum(c => c.ClearM.Count)}; {Room(bold, 0):F2} past the bold, {Room(bold, 1):F2} past the cautious) against {roomB:F2} m ({cautious.Sum(c => c.ClearM.Count)}; {Room(cautious, 0):F2}, {Room(cautious, 1):F2}); "
            + $"hot spells {bold.Sum(c => c.HotSpells)} against {cautious.Sum(c => c.HotSpells)}; mean lap {bold.Average(c => c.MeanLap):F1} against {cautious.Average(c => c.MeanLap):F1} s");
        Assert.True(risksA >= 1.8 * risksB, $"dives and drifts a lap {risksA:F2} against {risksB:F2}");
        Assert.True(nitroB >= 1.5 * nitroA, $"first nitro {nitroA:F2} against {nitroB:F2} of the lap");
        Assert.True(troubleB <= 0.5 * troubleA, $"in trouble {troubleA:F2} against {troubleB:F2} a lap");
        Assert.True(roomB > 1.15 * roomA, $"room {roomA:F2} against {roomB:F2} m");
        Assert.Equal(0, bold.Concat(cautious).Sum(c => c.BadPresses));
    }

    [Fact]
    public void The_patient_let_it_cool_and_the_impulsive_do_not_look()
    {
        ulong[] patient = People.Like((in MindFrame m) => m.Patience > 0.75f && m.PressureResponse != PressureResponse.Impulsive, 24),
            rash = People.Like((in MindFrame m) => m.PressureResponse == PressureResponse.Impulsive && m.Patience < 0.4f, 24);
        (int hotP, int overP) = Alone(patient);
        (int hotR, int overR) = Alone(rash);
        output.WriteLine($"24 drivers, three laps each alone: over 92% hot {hotP} times against {hotR}, overheated {overP} against {overR}");
        Assert.True(hotR >= 10 && hotP <= 0.5 * hotR && overP < overR);

        static (int, int) Alone(ulong[] who)
        {
            (int hot, int over) = (0, 0);
            for (int i = 0; i < who.Length; i++)
            {
                RacePlan plan = RacePlan.Circuit();
                plan.Cars = 1;
                using RacingArena arena = new(plan, 500 + (ulong)i, people: [who[i]]);
                arena.Play(240);
                hot += arena.Cars[0].HotSpells;
                over += arena.Cars[0].Overheats;
            }
            return (hot, over);
        }
    }

    /// <summary>
    /// The arena sends a car round just past one bend on its first lap, by no fault of its driver's, who is alone on the track. The next time
    /// there it is on the brakes earlier than the same driver whom nothing happened to; with its memory switched off, it is not.
    /// </summary>
    [Fact]
    public void Who_spun_at_a_bend_brakes_earlier_there_the_next_time()
    {
        ulong[] people = [.. Enumerable.Range(1, 24).Select(i => (ulong)i * 15485863UL)];
        TuningProfile forgets = new();
        forgets.Individuality.EpisodicMemory = false;
        (double brakes, double entry) = Margin(null);
        (double without, double entryWithout) = Margin(forgets);
        output.WriteLine($"on the brakes {brakes:P0} further out after a spin there, in at {entry:P1} of the speed; with no memory {without:P0} and {entryWithout:P1}");
        Assert.True(brakes >= 0.10, $"{brakes:P0}");
        Assert.True(brakes > without + 0.07);

        (double Brakes, double Entry) Margin(TuningProfile? tuning)
        {
            List<double> further = [], speed = [];
            for (int i = 0; i < people.Length; i++)
            {
                RacingArena.Pass spun = Second(people[i], i, tuning, true), calm = Second(people[i], i, tuning, false);
                if (spun.BrakeM > 0 && calm.BrakeM > 0)
                {
                    further.Add(spun.BrakeM / calm.BrakeM - 1);
                    speed.Add(spun.EntryMS / calm.EntryMS);
                }
            }
            Assert.True(further.Count >= 18, $"only {further.Count} to go by");
            return (further.Average(), speed.Average());
        }

        static RacingArena.Pass Second(ulong who, int i, TuningProfile? tuning, bool spins)
        {
            RacePlan plan = RacePlan.Circuit(laps: 2);
            (plan.Cars, plan.Nitro, plan.Heat) = (1, false, false);
            using RacingArena arena = new(plan, 800 + (ulong)i, people: [who], tuning: tuning);
            Car car = arena.Cars[0];
            // The bends with a straight before them worth braking from.
            int[] hard = [.. Enumerable.Range(0, arena.BendsOf.Length).Where(b => arena.BendsOf[b].RadiusM < 40
                && (arena.BendsOf[b].ApexM - arena.BendsOf[(b + arena.BendsOf.Length - 1) % arena.BendsOf.Length].ApexM + arena.Track.LengthM) % arena.Track.LengthM > 110)];
            int bend = hard[i % hard.Length];
            bool done = !spins;
            while (!arena.AllThere && arena.Now < 200)
            {
                arena.Step((seen, act) => arena.World.Tick(seen, act));
                if (!done && car.LapS.Count == 0 && car.Bends.Count > 0 && car.Bends[^1].Bend == bend && car.AlongM > arena.BendsOf[bend].ApexM + 10)
                {
                    arena.Spin(car, 1);
                    done = true;
                }
            }
            Assert.True(done);
            return car.Bends.LastOrDefault(b => b.Bend == bend && b.Lap == 1);
        }
    }

    // ---- Getting going again

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Whoever_is_round_or_off_is_racing_again_within_six_seconds(bool reset)
    {
        int slow = 0, all = 0;
        double longest = 0;
        for (int i = 0; i < 40; i++)
        {
            RacePlan plan = RacePlan.Circuit(laps: 1);
            (plan.Cars, plan.Reset) = (1, reset);
            using RacingArena arena = new(plan, 900 + (ulong)i);
            Car car = arena.Cars[0];
            arena.Play(5, untilAllThere: false);
            float at = 90 + 38 * i;
            switch (i % 4)
            {
                case 0: arena.Put(car, at, i % 8 == 0 ? 0.5f : -0.5f, MathF.PI); break; // facing back the way it came
                case 1: arena.Put(car, at, i % 8 == 1 ? 1.75f : -1.75f, i % 8 == 1 ? 1.4f : -1.4f); break; // in the gravel, its nose to the wall
                case 2: arena.Put(car, at, i % 8 == 2 ? 1.6f : -1.6f, i % 8 == 2 ? -2.6f : 2.6f); break; // in the gravel, half round
                default: arena.Spin(car, i % 8 == 3 ? 1 : -1); break; // sent round as it goes
            }
            double from = arena.Now;
            bool Rolling() => MathF.Abs(car.Off) <= arena.HalfAt(car) && MathF.Abs(arena.Turned(car)) < 0.8f && car.V.Length() > 0.1f * RacingArena.Top;
            arena.Play(0.3, untilAllThere: false);
            while (!Rolling() && arena.Now - from < 15)
                arena.Play(0.05, untilAllThere: false);
            double took = arena.Now - from;
            all++;
            longest = Math.Max(longest, took);
            if (took > 6)
            {
                slow++;
                output.WriteLine($"trial {i}: {took:F1} s, now off {car.Off:F1}, turned {arena.Turned(car):F1}, at {car.V.Length():F1} m/s, {car.Resets} resets");
            }
        }
        output.WriteLine($"{all - slow} of {all} within 6 s, the longest {longest:F1} s");
        Assert.Equal(0, slow);
    }

    // ---- Racing for a side

    [Fact]
    public void A_side_races_for_whoever_of_it_lies_best()
    {
        int covers = 0, tows = 0, asked = 0, leads = 0, rounds = 0;
        double helped = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            RacePlan plan = RacePlan.Circuit(laps: 2);
            plan.PerTeam = 4;
            using RacingArena arena = new(plan, seed);
            WorldContext ctx = arena.World.Ctx;
            SplineRacingModule race = (SplineRacingModule)ctx.Modules[0];
            while (!arena.AllThere && arena.Now < 240)
            {
                arena.Play(1);
                if (arena.Now < 8 || arena.Cars.Any(c => !double.IsNaN(c.FinishedAt)))
                    continue;
                foreach (byte team in (byte[])[0, 1])
                {
                    RaceCar lead = race.LeadOf(ctx, team)!;
                    // The module looked a tick ago: within a car's length either may be called the first.
                    double first = arena.Cars.Where(c => c.Team == team).Max(c => c.Total);
                    Assert.True(arena.Cars.Single(c => c.Entity == lead.Id).Total > first - RacingArena.Long);
                    rounds++;
                    foreach (Agent a in arena.World.Agents.Where(a => a.Team == team))
                    {
                        TeamAssignment? job = new MindFrame(a).TeamAssignment;
                        if (a.EntityId == lead.Id)
                        {
                            leads += job is null ? 1 : 0; // it is what the others are for
                            continue;
                        }
                        asked += job is not null ? 1 : 0;
                        covers += job?.GoalId == SplineRacingModule.SlotCover ? 1 : 0;
                        tows += job?.GoalId == SplineRacingModule.SlotTow ? 1 : 0;
                        helped += a.Doing.GoalId is SplineRacingModule.GoalCover || a.Doing.GoalId == SplineRacingModule.GoalTow && job is not null ? 1 : 0;
                    }
                }
            }
            Assert.True(arena.AllThere, arena.Summary());
            Assert.Equal(0, arena.World.Stats.Faults);
        }
        output.WriteLine($"{rounds} looks at a side: {covers} covering, {tows} giving a tow, {asked} of {3 * rounds} asked, the best placed left alone {leads} times; {helped / (3 * rounds):P0} of the time a mate is at it");
        Assert.True(asked > 0.6 * 3 * rounds && covers > 0.5 * rounds && tows > 0.5 * rounds);
        Assert.True(leads > 0.8 * rounds);
        Assert.True(helped > 0.05 * 3 * rounds);
    }

    [Fact]
    public void Everybody_for_himself_has_nobody_to_help()
    {
        using RacingArena arena = new(RacePlan.Circuit(laps: 1), 4);
        arena.Play(40, untilAllThere: false);
        Assert.All(arena.World.Agents, a => Assert.Null(new MindFrame(a).TeamAssignment));
    }

    /// <summary>Whoever sends somebody off the road is not forgotten.</summary>
    [Fact]
    public void A_shove_off_the_road_makes_a_rival()
    {
        RacePlan plan = RacePlan.Oval();
        plan.Cars = 2;
        using RacingArena arena = new(plan, 6);
        arena.Play(9, untilAllThere: false);
        (Car victim, Car rammer) = arena.Cars[0].Total > arena.Cars[1].Total ? (arena.Cars[0], arena.Cars[1]) : (arena.Cars[1], arena.Cars[0]);
        Agent a = arena.World.Agents[victim.Slot];
        Assert.Equal(0, new MindFrame(a).EdgeOf(rammer.Entity, WorldContext.RelationKind.Anger));
        EventBatch bump = new();
        bump.Add(new EventRecord { Kind = EventKind.Damage, A = victim.Entity, B = rammer.Entity, X = 1, Value = 25 });
        arena.World.OnEvents(bump);
        Assert.True(new MindFrame(a).Anger > 0);
        arena.Spin(victim, 1);
        arena.Play(2, untilAllThere: false);
        Assert.True(new MindFrame(a).EdgeOf(rammer.Entity, WorldContext.RelationKind.Anger) > 0);
    }

    // ---- What it leaves behind

    [Fact]
    public void A_race_is_recorded_with_its_track()
    {
        string dir = Directory.CreateTempSubdirectory("race-rec").FullName;
        string path;
        using (RacingArena arena = new(RacePlan.Circuit(laps: 1), 2, record: dir))
        {
            arena.Play(20, untilAllThere: false);
            path = arena.World.RecordingPath!;
        }
        using MemoryStream whole = new();
        using (GZipStream zip = new(File.OpenRead(path), CompressionMode.Decompress))
            zip.CopyTo(whole);
        string text = System.Text.Encoding.UTF8.GetString(whole.ToArray());
        Assert.Contains("\"track\":{\"closed\":true", text);
        Assert.Contains("\"module\":\"race\"", text);
        Directory.Delete(dir, true);
    }

    /// <summary>Who a player is does not hang on what is played: the same account in a car, in a lane, on a course and with a gun.</summary>
    [Fact]
    public void The_same_people_race_as_play_the_other_three_kinds()
    {
        ulong[] seeds = [.. Enumerable.Range(1, 4).Select(i => (ulong)i * 7919)];
        RacePlan plan = RacePlan.Oval();
        plan.Cars = 4;
        using RacingArena race = new(plan, 1, people: seeds);
        using MobaArena lanes = new(new MobaPlan { PerSide = 4 }, 1, people: [seeds, seeds]);
        using Platformer25DArena course = new(CoursePlan.ThinSlice(), 4, 1, people: seeds);
        MobaModuleTests.TestWorld shooter = new(seeds);
        for (int i = 0; i < 4; i++)
        {
            string at = System.Text.Json.JsonSerializer.Serialize(race.World.Agents[i].P.Profile);
            Assert.Equal(at, System.Text.Json.JsonSerializer.Serialize(lanes.Worlds[0]!.Agents[i].P.Profile));
            Assert.Equal(at, System.Text.Json.JsonSerializer.Serialize(course.World.Agents[i].P.Profile));
            Assert.Equal(at, System.Text.Json.JsonSerializer.Serialize(shooter.World.Agents[i].P.Profile));
        }
    }
}
