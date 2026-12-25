using System.Numerics;
using System.Text.Json;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>A place that went well for a regular on one level.</summary>
public readonly record struct FavoriteSpot(float X, float Y, float Z);

/// <summary>Where a regular did well on a level it played: its two best places.</summary>
public sealed record MapFavorite(string Map, IReadOnlyList<FavoriteSpot> Spots);

/// <summary>
/// What a regular takes from one night to the next (V2-F, part 4; <c>individuality.roster_memory</c>): the two places it did best at on each of
/// the last eight levels, and how it is with those it knows. The bonds themselves were kept before (MindSystem.Relations.cs); here is what a
/// strong one does. It is company, never skill: nothing of how somebody plays is kept or copied. All sizes [guess].
/// </summary>
internal sealed partial class MindSystem
{
    internal bool RosterMemoryOn => IndividualityOn && _tuning.Individuality.RosterMemory;

    /// <summary>From here on two know each other well, or have a score to settle.</summary>
    internal const float StrongBond = 0.45f;
    internal const int FavoriteMaps = 8, FavoriteSpots = 2;

    private static float Rivalry(in RelationEdge e) => MathF.Min(1f, e.Anger + 0.5f * e.Respect);

    internal float RivalryWith(Agent a, uint entity)
    {
        int i = EdgeIndex(a, entity);
        return i < 0 ? 0f : Rivalry(a.Social.Edges[i]);
    }

    /// <summary>Whether it is good friends with somebody, where that counts for more than before.</summary>
    internal bool GoodFriends(Agent a, uint entity) => RosterMemoryOn && EdgeOf(a, entity, RelationKind.Friend) >= StrongBond;

    // ---- Places it liked ----

    /// <summary>A regular comes to a level it knows: the places it did well at the last time are good places from the start.</summary>
    internal void SeedFavorites(Agent a, IReadOnlyList<MapFavorite>? known)
    {
        if (!RosterMemoryOn || known is null)
            return;
        foreach (MapFavorite m in known)
        {
            if (m.Map != _map.Id)
                continue;
            // Two are written; a roster somebody has edited may hold more.
            foreach (FavoriteSpot s in m.Spots.Take(FavoriteSpots))
            {
                if (!EpisodesOn && a.Social.GoodNoteCount >= a.Social.GoodNotes.Length)
                    return;
                Stats.FavoritesKnown++;
                if (EpisodesOn)
                    RememberSpot(a, new Vector3(s.X, s.Y, s.Z), 2f, kills: 2);
                else
                    a.Social.GoodNotes[a.Social.GoodNoteCount++] = new PlaceNote { Position = new Vector2(s.X, s.Y), At = _now, Strength = 2f, Life = GoodSpotLife };
            }
        }
    }

    /// <summary>Its two best places here, for the roster; null when nothing went well.</summary>
    private MapFavorite? FavoritesOf(Agent a)
    {
        List<(float Worth, FavoriteSpot At)> good = [];
        if (EpisodesOn)
        {
            for (int i = 0; i < a.Knows.Spots.Count; i++)
                if (a.Knows.Spots.Held[i] is { Valence: > 0 } s && float.IsFinite(s.At.Z))
                    good.Add((s.Valence, new FavoriteSpot(MathF.Round(s.At.X, 1), MathF.Round(s.At.Y, 1), MathF.Round(s.At.Z, 1))));
        }
        else
        {
            for (int i = 0; i < a.Social.GoodNoteCount; i++)
                if (a.Social.GoodNotes[i] is var n)
                    good.Add((n.Strength, new FavoriteSpot(MathF.Round(n.Position.X, 1), MathF.Round(n.Position.Y, 1), _map.HasGround ? MathF.Round(_map.GroundAt(n.Position), 1) : 0f)));
        }
        return good.Count == 0 ? null : new MapFavorite(_map.Id, [.. good.OrderByDescending(g => g.Worth).Take(FavoriteSpots).Select(g => g.At)]);
    }

    private readonly List<(string Account, MapFavorite Favorite)> _favorites = [];

    /// <summary>It leaves, or the match is over: its best places here go to the roster with the rest.</summary>
    private void KeepFavorites(Agent a)
    {
        if (RosterMemoryOn && !string.IsNullOrEmpty(a.Social.AccountId) && FavoritesOf(a) is { } f)
            _favorites.Add((a.Social.AccountId, f));
    }

    // ---- A nod at the spawn ----

    private const float NodReach = 7.5f;
    /// <summary>The same two nod to each other at most this often, seconds.</summary>
    private double NodAgain => Ctx.ByMatch(180f);

    public void MayNodAtSpawn(Agent a)
    {
        if (RosterMemoryOn)
            a.Knows.NodAt = _now + Ctx.IndivRange(a, 0.8f, 3f);
    }

    /// <summary>
    /// Up again, and somebody it knows well stands by it: a friend, or an old rival who is on its side tonight. A crouch or two at them; a
    /// person gets one more often than another bot does.
    /// </summary>
    private void NodAtSpawn(Agent a, Vector2 position)
    {
        if (a.Knows.NodAt <= 0 || _now < a.Knows.NodAt)
            return;
        a.Knows.NodAt = 0;
        if (a.Social.Gesture != GestureKind.None || GestureBlocked(a))
            return;
        int count = Ctx.QueryNear(position, NodReach);
        for (int i = 0; i < count; i++)
        {
            ref EntityRecord e = ref _entities[Ctx.Near[i]];
            if (e.Id == a.EntityId || e.Team != a.Team || e.Kind != EntityKind.Player || (e.Flags & EntityFlags.Alive) == 0
                || e.Id == a.Knows.NoddedTo && _now - a.Knows.NoddedAt < NodAgain)
                continue;
            bool friend = EdgeOf(a, e.Id, RelationKind.Friend) >= StrongBond;
            if (!friend && !(a.Social.SeededEntities.Contains(e.Id) && RivalryWith(a, e.Id) >= StrongBond))
                continue;
            if (Ctx.IndivFloat(a) >= ((e.Flags & EntityFlags.Human) != 0 ? 0.75f : 0.2f))
                continue;
            (a.Knows.NoddedTo, a.Knows.NoddedAt) = (e.Id, _now);
            a.Social.Gesture = GestureKind.ThankYou;
            a.Social.GestureTarget = e.Id;
            a.Social.GesturePoint = new Vector3(e.X, e.Y, e.Z + EyeHeight);
            a.Social.GestureStartedAt = _now;
            a.Social.GestureUntil = _now + Ctx.IndivRange(a, friend ? 0.4f : 0.7f, friend ? 0.7f : 1.1f);
            a.Social.GestureShootGround = false;
            Stats.SpawnNods++;
            RecordIndividual(a, "nod", friend ? "friend" : "rival");
            return;
        }
    }
}
