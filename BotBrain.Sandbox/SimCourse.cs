using System.Numerics;
using System.Text.Json;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// A race round checkpoints (<c>--course F</c>): <c>{ "points": [[x, y, z, half width], ...], "laps": 3, "countdown_s": 3 }</c>.
/// The body keeps the count, as a racing game does, tells it with checkpoint events, and lets everybody go when the
/// countdown is over.
/// </summary>
internal sealed partial class Simulation
{
    public sealed class CourseFile
    {
        public List<float[]> Points { get; set; } = [];
        public int Laps { get; set; }
        public float CountdownS { get; set; } = 3;
        /// <summary>Whether the body tells who has passed what; otherwise the brain counts for itself.</summary>
        public bool Tells { get; set; } = true;
    }

    public sealed class Racer
    {
        public int Passed;
        public float FinishedAt = float.NaN;
        public readonly List<float> LapTimes = [];
        public float LapFrom;
    }

    private const int CourseId = 920;
    public CourseFile? Race { get; private set; }
    public readonly Dictionary<uint, Racer> Racers = [];
    /// <summary>Changes of who is in front of whom, start to finish.</summary>
    public int Overtakes;
    private List<uint> _order = [];
    private bool _raceOn;

    public void SetCourse(string path) => Race = JsonSerializer.Deserialize<CourseFile>(File.ReadAllBytes(path), Json.Options);
    public void SetCourse(CourseFile race) => Race = race;

    private int ToPass => Race is null ? 0 : Math.Max(1, Race.Laps) * Race.Points.Count;

    private IEnumerable<ObjectiveInfo> CourseObjectives()
    {
        if (Race is not null)
            yield return new ObjectiveInfo { Id = CourseId, Primitive = "checkpoints", Points = Race.Points, Laps = Race.Laps, Locked = !_raceOn };
    }

    private void StepCourse()
    {
        if (Race is null)
            return;
        if (!_raceOn && Now >= Race.CountdownS)
        {
            _raceOn = true;
            Events.Add(new EventRecord { Kind = EventKind.Objective, A = CourseId, B = 255 });
        }
        foreach (SimPlayer p in Players)
        {
            if (p.Vehicle is not { } v || p.Seat != v.DriverSeat || !p.Alive)
                continue;
            if (!Racers.TryGetValue(p.Id, out Racer? r))
                Racers[p.Id] = r = new Racer { LapFrom = Race.CountdownS };
            if (r.Passed >= ToPass)
                continue;
            float[] gate = Race.Points[r.Passed % Race.Points.Count];
            if (Vector2.Distance(p.Position, new Vector2(gate[0], gate[1])) > gate[3])
                continue;
            r.Passed++;
            if (r.Passed % Race.Points.Count == 0)
            {
                r.LapTimes.Add(Now - r.LapFrom);
                r.LapFrom = Now;
            }
            if (r.Passed == ToPass)
                r.FinishedAt = Now - Race.CountdownS;
            if (Race.Tells)
                Events.Add(new EventRecord { Kind = EventKind.Checkpoint, A = p.Id, B = (uint)r.Passed, C = CourseId });
        }
        if (Tick % TickHz != 0)
            return;
        List<uint> order = [.. Racers.OrderByDescending(r => r.Value.Passed).ThenBy(r => float.IsNaN(r.Value.FinishedAt) ? float.MaxValue : r.Value.FinishedAt).ThenBy(r => ToGate(r.Key, r.Value)).Select(r => r.Key)];
        for (int i = 0; i < order.Count; i++)
            for (int j = i + 1; j < order.Count; j++)
                if (_order.IndexOf(order[i]) is int was and >= 0 && _order.IndexOf(order[j]) is int other and >= 0 && was > other)
                    Overtakes++;
        _order = order;
    }

    private float ToGate(uint id, Racer r)
    {
        float[] gate = Race!.Points[r.Passed % Race.Points.Count];
        return Players.Find(p => p.Id == id) is { } p ? Vector2.Distance(p.Position, new Vector2(gate[0], gate[1])) : float.MaxValue;
    }

    private string CourseSummary()
    {
        List<float> times = [.. Racers.Values.Where(r => !float.IsNaN(r.FinishedAt)).Select(r => r.FinishedAt).Order()];
        List<float> laps = [.. Racers.Values.SelectMany(r => r.LapTimes.Skip(1)).Order()];
        return $"  race       {times.Count} of {Racers.Count} finished" + (times.Count > 0 ? $", first {times[0]:F1} s, last {times[^1]:F1} s" : "")
            + (laps.Count > 0 ? $"; flying laps {laps[0]:F1} to {laps[^1]:F1} s, middle {laps[laps.Count / 2]:F1}" : "") + $"; {Overtakes} changes of place";
    }
}
