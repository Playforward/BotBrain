namespace BotBrain.Core;

/// <summary>Special moves (NavigationSystem.Moves.cs): when a jump, a hook, a glider or a dash is worth the button. All [guess].</summary>
public sealed class MovesTuning
{
    /// <summary>Off: whatever the game lists, nobody uses it to get about.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>How much walking, metres, the move must save somebody who loves it (less than nothing: they do it for the fun of it), and somebody who hardly thinks of it.</summary>
    [ScalesWith(Ruler.Map)]
    public float LeastSavedM { get; set; } = -4f;
    [ScalesWith(Ruler.Map)]
    public float MostSavedM { get; set; } = 18f;
    /// <summary>How many moves that leave the way it is on are walked out to the end in one look (each a route search).</summary>
    public int WalksPerLook { get; set; } = 3;
    /// <summary>How near the start of one somebody notices it, metres, and how often they look, seconds.</summary>
    [ScalesWith(Ruler.Map)]
    public float NoticeM { get; set; } = 16f;
    public float LookEveryS { get; set; } = 0.6f;
    /// <summary>The run-up before a move taken at a run, metres.</summary>
    public float RunUpM { get; set; } = 2.5f;
    /// <summary>How long one is tried for before it is given up, and left alone afterwards, seconds.</summary>
    public float TryS { get; set; } = 5f;
    public float LeaveAloneS { get; set; } = 25f;
    /// <summary>So many misses in a match, by anybody, and nobody tries that one again: the map or the numbers are wrong there.</summary>
    public int MissesToGiveUp { get; set; } = 3;
}
