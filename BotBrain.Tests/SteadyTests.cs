using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>What the feet and the sight do to the aim (ShooterModule.Steady.cs): a range where only they differ.</summary>
public sealed class SteadyTests
{
    internal enum Feet { Still, Strafe }

    /// <summary>Hits a shot of <paramref name="people"/> personas at a dummy that stands, with their feet, and whether they may raise the gun, decided for them.</summary>
    internal static (int Shots, int Hits) Range(float distance, Feet feet, bool sight, TuningProfile? tuning = null, int people = 40, float seconds = 12, float targetSway = 0f)
    {
        int shots = 0, hits = 0;
        for (int n = 1; n <= people; n++)
        {
            Simulation sim = new(MapGenerator.Generate(5, 160, buildings: false), (ulong)n) { ExtendedVerbs = true };
            Vector2 at = new(20, 80), there = new(20 + distance, 80);
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, at, yaw: 0), target = sim.AddPlayer(PlayerKind.Dummy, 1, there);
            World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = true, Seed = (ulong)n * 77, Tuning = tuning ?? new() });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            Agent a = world.Agents[0];
            ObserveFrame observe = new();
            ActFrame act = new();
            for (int t = 0; t < seconds * Simulation.TickHz; t++)
            {
                bot.Health = target.Health = 100;
                bot.Ammo = Math.Max(bot.Ammo, 20);
                target.Position = there + new Vector2(0, targetSway * MathF.Sin(t * 1.5f / Simulation.TickHz));
                sim.Step();
                sim.FillObserve(observe);
                a.Combat.LastAttackedAt = world.Now; // under fire, so that nobody holds it for the distance
                world.Tick(observe, act);
                for (int i = 0; i < act.Count; i++)
                {
                    ref ActRecord r = ref act.Records[i];
                    float side = feet == Feet.Still ? 0 : (t / 45 % 2 == 0 ? 1 : -1);
                    r.Axis0 = (short)(side * 32767);
                    r.Axis1 = 0;
                    if (!sight)
                        r.Held &= ~world.Mind.AimBit;
                }
                sim.ApplyAct(act);
            }
            shots += bot.Shots;
            hits += bot.Hits;
        }
        return (shots, hits);
    }

    private static float Rate((int Shots, int Hits) t) => t.Hits / (float)Math.Max(1, t.Shots);

    /// <summary>Standing with the gun up is the best shot there is; on the move, and from the hip, far worse at a distance.</summary>
    [Fact]
    public void Standing_and_aimed_hits_best_and_the_hip_hits_little_far_off()
    {
        var still = Range(25, Feet.Still, true, people: 24);
        var strafe = Range(25, Feet.Strafe, true, people: 24);
        var hip = Range(25, Feet.Still, false, people: 24);
        var hipMoving = Range(25, Feet.Strafe, false, people: 24);
        string text = $"aimed still {still}, strafing {strafe}, hip still {hip}, strafing {hipMoving}";
        Assert.True(still.Shots > 200 && strafe.Shots > 200, text);
        Assert.True(Rate(still) > 0.75f, text);
        Assert.True(Rate(strafe) < 0.65f * Rate(still), text);
        Assert.True(Rate(hip) < 0.65f * Rate(still), text);
        Assert.True(Rate(hipMoving) < Rate(hip), text);
        // Most know better than to fire a long shot from the hip at all.
        Assert.True(hip.Shots < 0.5f * still.Shots, text);
    }

    /// <summary>Close up the hip will do.</summary>
    [Fact]
    public void Close_up_the_hip_hits_as_well_as_the_sight()
    {
        var aimed = Range(8, Feet.Still, true, people: 16);
        var hip = Range(8, Feet.Still, false, people: 16);
        Assert.True(Rate(hip) > 0.85f * Rate(aimed), $"hip {hip}, aimed {aimed}");
    }

    /// <summary>Through a scope the feet matter most, and off, nothing of this is there.</summary>
    [Fact]
    public void A_scope_on_the_move_is_worse_than_a_plain_sight_and_off_they_are_the_same()
    {
        TuningProfile scope = new(), off = new();
        scope.Individuality.Steadiness.MoveRad = scope.Individuality.Steadiness.MoveScopedRad;
        off.Individuality.Steadiness.Enabled = false;
        var plain = Range(25, Feet.Strafe, true, people: 24);
        var scoped = Range(25, Feet.Strafe, true, scope, people: 24);
        var old = Range(25, Feet.Strafe, true, off, people: 24);
        string text = $"plain {plain}, scoped {scoped}, off {old}";
        Assert.True(Rate(scoped) < Rate(plain), text);
        Assert.True(Rate(plain) < 0.8f * Rate(old), text);
    }
}
