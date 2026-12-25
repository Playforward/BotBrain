using System.IO.Compression;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;
using Body = BotBrain.Sandbox.Platformer25DArena.Body;

namespace BotBrain.Tests;

/// <summary>A course seen from the side (V2-I): leaps, what hurts by turns, doors for two, and different people at the same flame.</summary>
public sealed class Platformer25DTests(ITestOutputHelper output)
{
    // ---- The thin slice

    [Fact]
    public void PlatformerThinSliceTest()
    {
        for (ulong seed = 1; seed <= 5; seed++)
        {
            using Platformer25DArena arena = new(CoursePlan.ThinSlice(), 2, seed);
            arena.Play(60);
            output.WriteLine($"seed {seed}: " + arena.Summary());
            Assert.True(arena.AllThere, arena.Summary());
            Assert.Equal(0, arena.World.Stats.Faults);
            Assert.All(arena.Bodies, b => Assert.Contains(b.Crossings, c => c.Lived));
        }
    }

    [Fact]
    public void Only_its_own_kind_of_game_plays_a_course()
    {
        using Platformer25DArena arena = new(CoursePlan.ThinSlice(), 1, 1);
        Assert.Equal(["platformer"], arena.World.Ctx.Modules.Select(m => m.Id));
        Assert.Null(arena.World.Mind.JobFor);
        Assert.Empty(arena.World.SkippedGoals);
        Assert.Equal("platformer", arena.World.Ctx.ModuleOfMode[Platformer25DArena.Mode]!.Id);
    }

    [Fact]
    public void It_plays_over_a_real_link_with_no_map_package()
    {
        using WireLink link = new(new GridMap("other", 8, 8, 1f, new byte[64], []), new BrainOptions { Seed = 3, ForceFullFidelity = true });
        using Platformer25DArena arena = new(CoursePlan.ThinSlice(), 2, 3);
        Welcome welcome = link.Hello(arena.Manifest);
        Assert.True(welcome.MapLoaded, string.Join("; ", welcome.Errors ?? []));
        Assert.Contains("control_mode:runner", welcome.Accepted);
        Assert.Contains("goal:traversal_finish", welcome.Accepted);
        Assert.DoesNotContain(welcome.Rejected, r => r.StartsWith("perception:"));
        link.Frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }, new SeatInfo { Slot = 1, Team = 0 }] });
        link.Frames.WriteJson(MessageType.Objectives, arena.Goals());
        for (int t = 0; t < 40 * Platformer25DArena.Hz && !arena.AllThere; t++)
            arena.Step((seen, act) =>
            {
                ActFrame answer = link.Play(seen);
                (act.Count, act.Records) = (answer.Count, answer.Records);
            });
        Assert.True(arena.AllThere, arena.Summary());
    }

    // ---- The whole course

    [Fact]
    public void Four_get_through_the_whole_course_every_time()
    {
        for (ulong seed = 1; seed <= 6; seed++)
        {
            using Platformer25DArena arena = new(CoursePlan.Full(), 4, seed);
            arena.Play(90);
            output.WriteLine($"seed {seed}: " + arena.Summary());
            Assert.True(arena.AllThere, $"seed {seed}: " + arena.Summary());
            Assert.Equal(0, arena.World.Stats.Faults);
            Assert.All(arena.Bodies, b => Assert.True(b.LongestStill < 15, $"seed {seed}, slot {b.Slot} stood {b.LongestStill:F0} s"));
        }
    }

    // ---- Different people

    private static List<Body> AtTheFlames(ulong[] people, TuningProfile? tuning = null)
    {
        List<Body> all = [];
        for (int i = 0; i < people.Length; i++)
        {
            CoursePlan plan = CoursePlan.Flames(4);
            plan.PhaseS = 0.41f * i; // not everybody comes to them at the same moment
            using Platformer25DArena arena = new(plan, 1, 100 + (ulong)i, people: [people[i]], tuning: tuning);
            arena.Play(120);
            all.AddRange(arena.Bodies);
        }
        return all;
    }

    [Fact]
    public void The_patient_live_and_the_impulsive_learn()
    {
        List<Body> patient = AtTheFlames(People.Like((in MindFrame m) => m.Patience > 0.75f, 20)),
            rash = AtTheFlames(People.Like((in MindFrame m) => m.Patience < 0.25f && m.PressureResponse == PressureResponse.Impulsive, 20));
        static float Lived(List<Body> who) => (float)who.Sum(b => b.Crossings.Count(c => c.Lived)) / who.Sum(b => b.Crossings.Count);
        static float Early(List<Body> who) => (float)who.Sum(b => b.Crossings.Count(c => c.Early)) / who.Sum(b => b.Crossings.Count);
        output.WriteLine($"patient: {patient.Sum(b => b.Crossings.Count)} crossings, lived {Lived(patient):P0}, early {Early(patient):P0}; rash: {rash.Sum(b => b.Crossings.Count)}, lived {Lived(rash):P0}, early {Early(rash):P0}");
        foreach (Body b in rash.Take(12))
            output.WriteLine("rash: " + string.Join("  ", b.Crossings.Select(c => $"f{c.Hazard} life {c.Life} waited {c.WaitedS:F2}{(c.Early ? " early" : "")}{(c.Lived ? "" : " died")}")));
        Assert.True(Lived(patient) >= 0.85f);
        Assert.True(Early(rash) >= 2 * Early(patient) && Early(rash) > 0.1f, $"early: rash {Early(rash):P0}, patient {Early(patient):P0}");

        // The same people at the same flame, before and after it killed them once.
        List<(double Before, double After)> burnt = [];
        foreach (Body b in rash)
            for (int f = 0; f < 4; f++)
            {
                var tries = b.Crossings.Where(c => c.Hazard == f).ToList();
                if (tries.Count > 1 && !tries[0].Lived)
                    burnt.Add((tries[0].WaitedS, tries[1].WaitedS));
            }
        output.WriteLine($"{burnt.Count} burnt: waited {burnt.Average(w => w.Before):F2} s before, {burnt.Average(w => w.After):F2} s after");
        Assert.True(burnt.Count >= 8, $"only {burnt.Count} died and came back");
        Assert.True(burnt.Average(w => w.After) >= 1.3 * burnt.Average(w => w.Before));
    }

    /// <summary>However careful, nobody stands before a flame for good, waiting for more time than it ever gives.</summary>
    [Fact]
    public void The_most_careful_get_past_a_flame_too()
    {
        ulong[] people = People.Like((in MindFrame m) => m.Patience > 0.85f && m.PressureResponse == PressureResponse.Deliberate, 40);
        for (int i = 0; i < people.Length; i++)
        {
            CoursePlan plan = CoursePlan.Flames(4);
            plan.PhaseS = 0.41f * i;
            using Platformer25DArena arena = new(plan, 1, 700 + (ulong)i, people: [people[i]]);
            arena.Play(90);
            Assert.True(arena.AllThere, $"{i}: " + arena.Summary());
        }
    }

    [Fact]
    public void A_door_for_two_opens_every_time()
    {
        for (ulong seed = 1; seed <= 10; seed++)
        {
            using Platformer25DArena arena = new(CoursePlan.DoorForTwo(block: false), 2, seed);
            arena.Play(90);
            Assert.True(arena.AllThere && arena.OpenedAt.Count == 1, $"seed {seed}: " + arena.Summary());
        }
    }

    [Fact]
    public void Whoever_is_alone_drags_something_onto_the_other_plate()
    {
        for (ulong seed = 200; seed < 212; seed++)
        {
            using Platformer25DArena arena = new(CoursePlan.DoorForTwo(block: true), 1, seed);
            arena.Play(90);
            Assert.True(arena.AllThere && arena.BlockDrags > 0, $"seed {seed}: " + arena.Summary());
        }
    }

    [Fact]
    public void Those_who_want_things_go_off_the_way_for_them()
    {
        static int Picked(ulong[] people)
        {
            int sum = 0;
            for (int i = 0; i < people.Length; i++)
            {
                using Platformer25DArena arena = new(CoursePlan.Prizes_(), 1, 200 + (ulong)i, people: [people[i]]);
                arena.Play(90);
                Assert.True(arena.AllThere, arena.Summary());
                sum += arena.Bodies[0].Prizes;
            }
            return sum;
        }
        int keen = Picked(People.Like((in MindFrame m) => m.Greed > 0.75f && m.Curiosity > 0.75f, 12)), not = Picked(People.Like((in MindFrame m) => m.Greed < 0.25f, 12));
        output.WriteLine($"picked up: keen {keen}, not {not}");
        Assert.True(keen >= 2 * Math.Max(1, not), $"keen {keen}, not {not}");
    }

    // ---- What it sees, and what is written down

    [Fact]
    public void It_sees_what_is_on_the_screen_and_no_more()
    {
        using Platformer25DArena arena = new(CoursePlan.ThinSlice(), 1, 1);
        arena.Play(0.1);
        Agent a = arena.World.Agents[0];
        Vector3 at = arena.World.Ctx.PlaceOf(a.EntityIndex);
        Assert.True(arena.World.Ctx.OnScreen(a, at + new Vector3(13.5f, 3, 0), out _)); // the depth behind hides nothing
        Assert.False(arena.World.Ctx.OnScreen(a, at + new Vector3(14.5f, 0, 0), out _));
        Assert.False(arena.World.Ctx.OnScreen(a, at + new Vector3(0, 0, 8.5f), out _));
    }

    [Fact]
    public void The_recording_is_whole_and_says_what_they_do()
    {
        string folder = Directory.CreateTempSubdirectory("course").FullName;
        try
        {
            string path;
            CoursePlan plan = CoursePlan.ThinSlice();
            plan.PhaseS = 2.2f; // it is on when they come
            using (Platformer25DArena arena = new(plan, 2, 1, record: folder))
            {
                arena.Play(30);
                path = arena.World.RecordingPath!;
            }
            using GZipStream unzip = new(File.OpenRead(path), CompressionMode.Decompress);
            using MemoryStream all = new();
            unzip.CopyTo(all);
            string text = System.Text.Encoding.UTF8.GetString(all.ToArray());
            Assert.StartsWith("BBRC", text);
            Assert.Contains("\"module\":\"platformer\"", text);
            Assert.Contains("waiting for it to stop", text);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    // ---- Leaps

    [Fact]
    public void A_leap_is_the_games_own()
    {
        CourseLegs legs = new(4.5f, 5, 9, 7.5f, 22, 6, 4, 10);
        Assert.Equal(1.84f, legs.RiseM, 0.01f);
        Assert.Equal(3.12f, legs.SecondRiseM, 0.01f);
        Assert.Equal(0.82f, legs.AirS(0, twice: false), 0.01f);
        Assert.Equal(0, legs.AirS(2, twice: false));
        SideScroll25DMap.Platform P(int id, int plane, float left, float right, float z) => new(id, plane, [new(left, z), new(right, z)], false, 0);
        SideScroll25DNavigator course = new(new SideScroll25DMap([0, 1.5f], [P(1, 0, 0, 10, 1), P(2, 0, 12.5f, 20, 1), P(3, 0, 24.3f, 30, 1), P(4, 1, 28, 40, 1), P(5, 0, 50, 60, 1)], [new(1, 0, 1)], -8));
        Assert.Equal(CourseStep.Leap, course.Next(0, 1, legs)!.Value.Step);
        Assert.Equal(CourseStep.DoubleLeap, course.Next(1, 3, legs)!.Value.Step);
        Assert.Equal(CourseStep.ChangePlane, course.Next(2, 3, legs)!.Value.Step);
        Assert.Null(course.Next(0, 4, legs)); // nothing leaps ten metres
        Assert.True(course.ToGoS(0, 1, 3, 35, legs) is > 5 and < 15);
    }
}
