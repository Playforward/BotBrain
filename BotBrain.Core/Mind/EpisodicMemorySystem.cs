using System.Numerics;
using System.Runtime.CompilerServices;

namespace BotBrain.Core;

/// <summary>A place where something happened to a player this match, and how it went.</summary>
internal struct MemorySpot
{
    public Vector3 At;
    /// <summary>Well (above 0) or badly (below): one for each time.</summary>
    public float Valence;
    public byte Kills;
    public byte Deaths;
    public double LastAt;

    /// <summary>It has won there more than once, or died there more than once: one more thing happening elsewhere does not make it forget.</summary>
    public readonly bool Lasting => Kills >= 2 || Deaths >= 2;
    /// <summary>A place to stay out of: it died there again and again, and seldom got anything for it.</summary>
    public readonly bool Trap => Deaths >= 2 && Valence < 0;
}

/// <summary>The eight places a player remembers of a match, in its own state; copied whole into a route search.</summary>
internal struct MemoryRing
{
    public const int Slots = 8;

    [InlineArray(Slots)]
    internal struct Eight
    {
        private MemorySpot _first;
    }

    public Eight Held;
    public int Count;
}

/// <summary>What a player knows that others of its side do not: what it believes of the enemy, and what happened to it where. Outlives a life.</summary>
internal struct KnowState
{
    public BeliefRing Beliefs;
    public double GlanceAt, TellAt;
    public MemoryRing Spots;
    /// <summary>The players it has nodded to at a spawn, last, and when; and when it next looks for one to nod to (0: not this life).</summary>
    public uint NoddedTo;
    public double NoddedAt = double.NegativeInfinity;
    public double NodAt;

    public KnowState() { }
}

/// <summary>
/// What happened to each player where (V2-F, part 2; <c>individuality.episodic_memory</c>): one list of eight places, good and bad, in
/// place of the five bad and four good ones of MindSystem.Memory.cs. A place that went well twice draws it back; one it died at twice costs it
/// a long way round, whatever the others of its side make of the same place. All sizes [guess].
/// </summary>
internal sealed partial class MindSystem
{
    internal bool EpisodesOn => IndividualityOn && _tuning.Individuality.EpisodicMemory;

    private float SpotMerge => Scaled(12f);
    /// <summary>How fast an episode pales, seconds to a third; a lasting place never pales below <see cref="LastingShare"/>.</summary>
    private float EpisodeFade => Ctx.ByMatch(150f);
    private const float LastingShare = 0.6f;
    /// <summary>What is left of a trap's pull as somewhere to go.</summary>
    private const float TrapPull = 0.45f;

    /// <summary>
    /// Something happened to it at a place. Near a place it remembers, it is that place's; else it takes a free slot, else that of the place
    /// that meant least (the older of two), never a lasting one's: with eight of those, one more thing is not remembered at all.
    /// </summary>
    internal void RememberSpot(Agent a, Vector3 at, float valence, int kills = 0, int deaths = 0)
    {
        ref MemoryRing ring = ref a.Knows.Spots;
        Span<MemorySpot> held = ring.Held;
        int slot = -1, least = -1;
        float nearest = SpotMerge * SpotMerge;
        for (int i = 0; i < ring.Count; i++)
        {
            float d2 = Ctx.ApartSquared(Flat(held[i].At), held[i].At.Z, Flat(at), at.Z);
            if (d2 < nearest)
                (slot, nearest) = (i, d2);
            if (!held[i].Lasting && (least < 0 || MathF.Abs(held[i].Valence) < MathF.Abs(held[least].Valence)
                || MathF.Abs(held[i].Valence) == MathF.Abs(held[least].Valence) && held[i].LastAt < held[least].LastAt))
                least = i;
        }
        Stats.Episodes++;
        if (slot < 0)
        {
            if (ring.Count < MemoryRing.Slots)
                slot = ring.Count++;
            else if (least >= 0)
                slot = least;
            else
            {
                Stats.EpisodesLost++;
                return;
            }
            held[slot] = new MemorySpot { At = at };
        }
        ref MemorySpot s = ref held[slot];
        s.At = Vector3.Lerp(s.At, at, 0.3f);
        s.Valence += valence;
        s.Kills = (byte)Math.Min(byte.MaxValue, s.Kills + kills);
        s.Deaths = (byte)Math.Min(byte.MaxValue, s.Deaths + deaths);
        s.LastAt = _now;
    }

    private void RememberHere(Agent a, float valence, int kills = 0, int deaths = 0)
    {
        ref Protocol.EntityRecord me = ref _entities[a.EntityIndex];
        RememberSpot(a, new Vector3(me.X, me.Y, me.Z), valence, kills, deaths);
    }

    private float Vividness(in MemorySpot s) => MathF.Max(s.Lasting ? LastingShare : 0f, MathF.Exp(-(float)(_now - s.LastAt) / EpisodeFade));

    /// <summary>
    /// What its memories make of a place to roam or camp at, as a factor on its weight. Good places draw everyone. Bad ones put off the timid and
    /// draw the bold, as before; a trap puts off everyone but those who rush, and those too stubborn or spiteful to learn.
    /// </summary>
    private float EpisodeFactor(Agent a, Vector2 at)
    {
        ref MemoryRing ring = ref a.Knows.Spots;
        if (ring.Count == 0)
            return 1f;
        ReadOnlySpan<MemorySpot> held = ring.Held;
        bool rush = MannerNow(a) == AttackManner.Rush, learns = !rush && LearnsFromTraps(a);
        float timid = rush ? 0f : Math.Clamp(-a.P.Boldness, 0f, 1.5f) / 1.5f, bold = Math.Clamp(a.P.Boldness, 0f, 1.5f) / 1.5f;
        float bad = 1f, good = 1f, trap = 1f;
        for (int i = 0; i < ring.Count; i++)
        {
            if (Vector2.DistanceSquared(Flat(held[i].At), at) > GoodSpotReach * GoodSpotReach)
                continue;
            float vivid = Vividness(held[i]);
            if (held[i].Trap && learns)
                trap = MathF.Min(trap, 1f - (1f - TrapPull) * vivid);
            else if (held[i].Valence < 0)
                bad *= (1f - DeathSpotTimidCut * timid * vivid) * (1f + DeathSpotBoldBonus * bold * vivid);
            else
                good *= 1f + GoodSpotStep * MathF.Min(held[i].Valence, GoodSpotStrengthMax) * vivid;
        }
        return Math.Clamp(bad, DeathSpotFloor, DeathSpotCeil) * MathF.Min(good, GoodSpotCeil) * trap;
    }

    /// <summary>Whether dying somewhere twice teaches it anything: not the stubborn and the spiteful, who go back to show them.</summary>
    internal static bool LearnsFromTraps(Agent a) => a.Char.Stubborn < 0.75f && a.Char.Spiteful < 0.8f;

    /// <summary>How it remembers a place, -1 badly to +1 well.</summary>
    internal float ValenceAt(Agent a, Vector3 at)
    {
        if (!EpisodesOn)
            return 0f;
        float sum = 0f;
        ReadOnlySpan<MemorySpot> held = a.Knows.Spots.Held;
        for (int i = 0; i < a.Knows.Spots.Count; i++)
            if (Ctx.ApartSquared(Flat(held[i].At), held[i].At.Z, Flat(at), at.Z) < GoodSpotReach * GoodSpotReach)
                sum += held[i].Valence * Vividness(held[i]);
        return Math.Clamp(sum / GoodSpotStrengthMax, -1f, 1f);
    }
}
