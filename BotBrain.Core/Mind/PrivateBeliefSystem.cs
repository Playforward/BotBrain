using System.Numerics;
using System.Runtime.CompilerServices;

namespace BotBrain.Core;

/// <summary>How a player came to believe something.</summary>
internal enum BeliefSource : byte
{
    /// <summary>It saw or heard it itself, or was killed from there.</summary>
    Direct,
    /// <summary>Somebody told it: a friend it plays with, or a spot called out near it.</summary>
    Callout,
    /// <summary>A dot on its map, when it happened to look.</summary>
    MinimapGlance,
}

/// <summary>One place a player believes to be dangerous.</summary>
internal struct PrivateBelief
{
    public Vector3 At;
    public float Danger;
    public double LearnedAt;
    public BeliefSource Source;
}

/// <summary>What one player believes, eight places and no more: it lies in the player's own state and is copied whole into a route search.</summary>
internal struct BeliefRing
{
    public const int Slots = 8;

    [InlineArray(Slots)]
    internal struct Eight
    {
        private PrivateBelief _first;
    }

    public Eight Held;
    public int Count;
}

/// <summary>
/// What each player knows of the enemy for itself (V2-F, part 1; <c>individuality.private_beliefs</c>). Two of one side thirty metres apart
/// have seen, heard and been told different things, and go about it differently. The side's shared picture (WorldContext.Roaming.cs
/// Contacts) is still there for what a side decides as one; a player reads its own through <see cref="MindFrame.HeatAt"/>.
/// All sizes [guess].
/// </summary>
internal sealed partial class MindSystem
{
    internal bool BeliefsOn => IndividualityOn && _tuning.Individuality.PrivateBeliefs;

    /// <summary>Two reports this near each other are of one place; and how fast one stops mattering when room is needed, seconds to a third.</summary>
    private float BeliefMerge => Scaled(10f);
    private float BeliefSalienceFade => Ctx.ByLife(20f);

    /// <summary>What a thing is worth by how it was learned: 1 for an enemy seen.</summary>
    private const float SeenDanger = 1f, HeardDanger = 0.6f, KilledFromDanger = 1.5f, ToldDanger = 0.75f, GlancedDanger = 0.6f;
    /// <summary>A friend is told of the same fight at most this often, seconds.</summary>
    private const double TellEvery = 3;
    /// <summary>A dot fades off the map in this long, seconds.</summary>
    private const double DotLasts = 4;

    /// <summary>It learns that a place is dangerous: a place it knows already is made fresh; with all eight taken, the one that matters least by now goes.</summary>
    internal void Learn(Agent a, Vector3 at, float danger, BeliefSource source)
    {
        if (!BeliefsOn || !float.IsFinite(at.X) || !float.IsFinite(at.Y))
            return;
        Stats.Beliefs[(int)source]++;
        ref BeliefRing ring = ref a.Knows.Beliefs;
        Span<PrivateBelief> held = ring.Held;
        int slot = -1, least = -1;
        float nearest = BeliefMerge * BeliefMerge, lowest = float.MaxValue;
        for (int i = 0; i < ring.Count; i++)
        {
            float d2 = Ctx.ApartSquared(Flat(held[i].At), held[i].At.Z, Flat(at), at.Z), salience = Salience(held[i]);
            if (d2 < nearest)
                (slot, nearest) = (i, d2);
            if (salience < lowest)
                (least, lowest) = (i, salience);
        }
        if (slot >= 0)
        {
            ref PrivateBelief b = ref held[slot];
            // The worse of the two, counting what has worn off the old one.
            float worn = Salience(b);
            if (danger >= worn)
                (b.At, b.Source) = (at, source);
            b.Danger = MathF.Max(worn, danger);
            b.LearnedAt = _now;
            return;
        }
        if (ring.Count < BeliefRing.Slots)
            slot = ring.Count++;
        else
        {
            slot = least;
            Stats.BeliefsDropped++;
        }
        held[slot] = new PrivateBelief { At = at, Danger = danger, LearnedAt = _now, Source = source };
    }

    private float Salience(in PrivateBelief b) => b.Danger * MathF.Exp(-(float)(_now - b.LearnedAt) / BeliefSalienceFade);

    /// <summary>It met the enemy itself. The friends it goes about with hear of it, now and then.</summary>
    public void Met(Agent a, Vector3 at, bool seen, bool killed = false)
    {
        if (!BeliefsOn)
            return;
        Learn(a, at, killed ? KilledFromDanger : seen ? SeenDanger : HeardDanger, BeliefSource.Direct);
        if (a.Social.Party < 0 || a.Social.LoneWolf || _now < a.Knows.TellAt || PartyOf(a) is not { } party)
            return;
        a.Knows.TellAt = _now + TellEvery;
        foreach (Agent m in party.Members)
            if (m != a && m.Team == a.Team)
                Learn(m, at, ToldDanger, BeliefSource.Callout);
    }

    /// <summary>A spot called out within its earshot.</summary>
    public void WasTold(Agent a, Vector3 at) => Learn(a, at, ToldDanger, BeliefSource.Callout);

    /// <summary>
    /// A look at the map in the corner, each in its own time: those slow to take in their screen, and newcomers, seldom. It learns of the
    /// gunfire marked there about it, not of what its side knows elsewhere.
    /// </summary>
    public void GlanceAtMap(Agent a, Vector2 position)
    {
        if (!BeliefsOn || Ctx.K3Off || _now < a.Knows.GlanceAt)
            return;
        a.Knows.GlanceAt = _now + (1.5f + 1.2f * (a.P.Profile?.HudAttentionDelayS ?? 2f)) * (1.5f - 0.8f * a.P.Savvy) * Ctx.IndivRange(a, 0.7f, 1.3f);
        foreach (WorldContext.Contact c in Ctx.Contacts)
            if (c.Team == a.Team && c.Fire > 0 && _now - c.At < DotLasts && Vector2.DistanceSquared(c.Position, position) < Ctx.MinimapRange * Ctx.MinimapRange)
                Learn(a, new Vector3(c.Position, c.Z), GlancedDanger, BeliefSource.MinimapGlance);
    }

    /// <summary>Before it comes back in it has the whole map before it: the three places that look worst stay with it.</summary>
    public void LookAtSpawnMap(Agent a)
    {
        if (!BeliefsOn)
            return;
        double before = double.MaxValue;
        for (int n = 0; n < 3; n++)
        {
            int freshest = -1;
            for (int i = 0; i < Ctx.Contacts.Count; i++)
            {
                WorldContext.Contact c = Ctx.Contacts[i];
                if (c.Team == a.Team && c.At < before && _now - c.At < Ctx.ContactFade && (freshest < 0 || c.At > Ctx.Contacts[freshest].At))
                    freshest = i;
            }
            if (freshest < 0)
                return;
            before = Ctx.Contacts[freshest].At;
            Learn(a, new Vector3(Ctx.Contacts[freshest].Position, Ctx.Contacts[freshest].Z), GlancedDanger, BeliefSource.MinimapGlance);
        }
    }

    /// <summary>How much what it believes warns of a place, as the side's own reports would (WorldContext.HeatAt): 0 for nothing, up to 2.</summary>
    internal float DangerAt(Agent a, Vector2 at, float z = float.NaN)
    {
        float heat = 0, reach2 = Ctx.ContactReach * Ctx.ContactReach;
        ReadOnlySpan<PrivateBelief> held = a.Knows.Beliefs.Held;
        for (int i = 0; i < a.Knows.Beliefs.Count; i++)
            heat += held[i].Danger * MathF.Exp(-(float)(_now - held[i].LearnedAt) / Ctx.ContactFade - Ctx.ApartSquared(Flat(held[i].At), held[i].At.Z, at, z) / reach2);
        return MathF.Min(heat, 2f);
    }

    /// <summary>Whether it believes an enemy was within <paramref name="reach"/> of a place in the last <paramref name="seconds"/>.</summary>
    internal bool BelievesEnemyBy(Agent a, Vector2 at, float reach, float seconds, float z = float.NaN)
    {
        ReadOnlySpan<PrivateBelief> held = a.Knows.Beliefs.Held;
        for (int i = 0; i < a.Knows.Beliefs.Count; i++)
            if (_now - held[i].LearnedAt <= seconds && Ctx.ApartSquared(Flat(held[i].At), held[i].At.Z, at, z) < reach * reach)
                return true;
        return false;
    }

    internal bool WorstBelief(Agent a, Vector2 from, float least, float most, float falls, out Vector3 at)
    {
        at = default;
        float best = 0.02f;
        ReadOnlySpan<PrivateBelief> held = a.Knows.Beliefs.Held;
        for (int i = 0; i < a.Knows.Beliefs.Count; i++)
        {
            float far = Vector2.Distance(Flat(held[i].At), from);
            if (far < least || far > most)
                continue;
            float hot = held[i].Danger * MathF.Exp(-(float)(_now - held[i].LearnedAt) / Ctx.ContactFade) / (1f + far / falls) * (0.5f + Ctx.IndivFloat(a));
            if (hot > best)
                (best, at) = (hot, held[i].At);
        }
        return at != default;
    }

    internal Vector2? FreshestBelief(Agent a, Vector2 from, float least, float most, float seconds)
    {
        Vector2? at = null;
        double latest = _now - seconds;
        ReadOnlySpan<PrivateBelief> held = a.Knows.Beliefs.Held;
        for (int i = 0; i < a.Knows.Beliefs.Count; i++)
        {
            float d2 = Vector2.DistanceSquared(Flat(held[i].At), from);
            if (held[i].LearnedAt > latest && d2 > least * least && d2 < most * most)
                (latest, at) = (held[i].LearnedAt, Flat(held[i].At));
        }
        return at;
    }
}
