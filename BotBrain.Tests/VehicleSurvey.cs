using System.Collections.Concurrent;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>The vehicle scenarios over many seeds, for numbers rather than a pass: <c>VEHICLE_SURVEY=12 dotnet BotBrain.Tests.dll -class BotBrain.Tests.VehicleSurvey -showliveoutput</c>.</summary>
public sealed class VehicleSurvey
{
    [Fact]
    public void Over_many_seeds()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("VEHICLE_SURVEY"), out int seeds))
            return;
        GridMap track = VehicleArenas.Track(), town = VehicleArenas.Town(), lake = VehicleArenas.Lake();
        ConcurrentDictionary<string, ConcurrentBag<float>> all = [];
        void Note(string what, float value) => all.GetOrAdd(what, _ => []).Add(value);
        List<Action> runs = [];
        for (int k = 1; k <= seeds; k++)
        {
            ulong seed = (ulong)k;
            runs.Add(() =>
            {
                (Simulation s, World w) = VehicleArenas.Play(track, VehicleArenas.Grid(8), 8, 160, seed, VehicleArenas.Course(3));
                List<(float Craft, float Time)> done = [.. s.Players.Where(p => !float.IsNaN(s.Racers[p.Id].FinishedAt)).Select(p => (VehicleRacingModule.RaceCraftForTest(w.Agents[p.Slot]), s.Racers[p.Id].FinishedAt))];
                Note("race: finished of 8", done.Count);
                Note("race: winner s", done.Min(d => d.Time));
                Note("race: last s behind", done.Max(d => d.Time) - done.Min(d => d.Time));
                Note("race: places changed", s.Overtakes);
                Note("race: best lap s", s.Racers.Values.SelectMany(r => r.LapTimes.Skip(1)).Min());
                Note("race: went back for a gate", w.Stats.RaceBacks);
                Note("race: skill against finishing (rank correlation)", Rank([.. done.Select(d => d.Craft)], [.. done.Select(d => -d.Time)]));
            });
            foreach ((string what, int cls, GridMap map, int each, float west, float east, float apart) in new[] { ("cars", 1, town, 4, 60f, 640f, 14f), ("boats", 2, lake, 3, 80f, 320f, 16f), ("gunships", 3, town, 3, 40f, 660f, 40f), ("fighters", 4, town, 3, 40f, 660f, 40f) })
                runs.Add(() =>
                {
                    float[] still = [0, 0];
                    (Simulation s, _) = VehicleArenas.Play(map, VehicleArenas.Rows(cls, each, west, east, map == lake ? 200 : 350, apart), 2 * each, 150, seed, each: (sim, _) =>
                    {
                        foreach (SandboxVehicles.SimVehicle v in sim.Vehicles!.All.Where(v => v.Alive && v.Seats[0] is not null && v.Motion is not null))
                            still[MathF.Abs(v.Motion!.Speed) < 0.5f ? 1 : 0]++;
                    });
                    SandboxVehicles f = s.Vehicles!;
                    bool flies = cls >= 3;
                    Note($"{what}: speed m/s", flies ? f.FlownMeters / f.FlownSeconds : f.DrivenMeters / f.DrivenSeconds);
                    Note($"{what}: shot down or wrecked", f.DestroyedOf.Sum() - f.Crashes);
                    Note($"{what}: gun hits", f.GunVehicleHits);
                    if (flies)
                        Note($"{what}: crashed", f.Crashes);
                    else
                        Note($"{what}: standing %", 100 * still[1] / (still[0] + still[1]));
                });
        }
        Parallel.ForEach(runs, new ParallelOptions { MaxDegreeOfParallelism = 12 }, run => run());
        foreach ((string what, ConcurrentBag<float> v) in all.OrderBy(a => a.Key))
            Console.WriteLine($"SURVEY {what,-50} mean {v.Average(),7:F2}  from {v.Min():F2} to {v.Max():F2}  n {v.Count}");
    }

    private static float Rank(float[] a, float[] b)
    {
        static float[] Ranks(float[] x) => [.. x.Select(v => (float)x.Count(u => u < v))];
        (float[] p, float[] q) = (Ranks(a), Ranks(b));
        float mp = p.Average(), mq = q.Average();
        return p.Zip(q, (x, y) => (x - mp) * (y - mq)).Sum() / MathF.Max(1e-3f, MathF.Sqrt(p.Sum(x => (x - mp) * (x - mp)) * q.Sum(y => (y - mq) * (y - mq))));
    }
}
