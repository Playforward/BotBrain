using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// The rulers: what a distance, a time or a head count is a share of, so that a
/// number set for one game means the same in another. "A long shot" is a share
/// of what the rifles reach, "a fight worth going to" of the ground there is,
/// "a grudge that has cooled" of how long people live. Each ruler is 1 in a
/// match as big as the numbers were set for and less in a smaller one
/// (<see cref="RulerTuning"/> says how big that is); never more, as nothing
/// here was set for a bigger one.
/// <para>What does not belong here: a person's reach, a blast, how far a
/// footstep carries (the same everywhere, or the game says), and how far a
/// search looks before it gives up (that is about the search).</para>
/// </summary>
internal sealed partial class WorldContext
{
    private RulerTuning RulerT => Tuning.Rulers;

    /// <summary>[guess] The least each shrinks to. Below this a "far" fight is in the next room, a "long" shot across a table, and a mood is over before it shows.</summary>
    private const float LeastMapScale = 0.45f, LeastGunScale = 0.35f, LeastTimeScale = 0.25f;

    private float _mapScale = 1f, _gunScale = 1f, _lifeScale = 1f, _matchScale = 1f, _sideScale = 1f;
    internal float MapScale => _mapScale;
    internal float GunScale => _gunScale;
    internal float LifeScale => _lifeScale;
    internal float MatchScale => _matchScale;
    internal float SideScale => _sideScale;

    /// <summary>A distance about the ground, set on a full-sized map, for this one.</summary>
    internal float Scaled(float metres) => metres * _mapScale;

    /// <summary>A distance about shooting, set for a rifle good to the reference, for this game's rifles; in somebody's own fight, <see cref="ByGun(Agent, float)"/>.</summary>
    internal float ByGun(float metres) => metres * _gunScale;

    /// <summary>A distance from an objective: what lies past its own edge shrinks with the map, the objective does not.</summary>
    internal float BySite(in Site s, float metres) => Beyond(s.Radius, metres);
    internal float Beyond(float edge, float metres) => _mapScale >= 1f || metres <= edge ? metres : edge + Scaled(metres - edge);

    /// <summary>A time about a life or two: moods, what is fresh, who is about.</summary>
    internal float ByLife(float seconds) => seconds * _lifeScale;

    /// <summary>A time about the match: what is remembered of it, what only starts once it is well under way.</summary>
    internal float ByMatch(float seconds) => seconds * _matchScale;

    /// <summary>A head count, set for a big side, for these: at least one.</summary>
    internal int BySide(int heads) => Math.Max(1, (int)MathF.Round(heads * _sideScale));

    /// <summary>The five rulers as they stand, for a report: 1 is as big as the numbers were set for.</summary>
    public string RulerReport => $"  rulers     map {_mapScale:F2}, guns {_gunScale:F2}, lives {_lifeScale:F2}, match {_matchScale:F2}, sides {_sideScale:F2}";

    private static float Shrink(float measured, float reference, float least) =>
        reference > 0 && measured > 0 ? Math.Clamp(measured / reference, least, 1f) : 1f;

    /// <summary>What is known before the match: the ground and the guns.</summary>
    internal void MeasureGame()
    {
        _mapScale = Shrink(GroundSpan(), Tuning.Pace.MapReferenceM, LeastMapScale);
        _gunScale = Shrink(RifleReach(), RulerT.RifleReferenceM, LeastGunScale);
        ScaleSettings();
    }

    /// <summary>The ground in play is what the interest points span: the package's own edges take in backdrops nobody walks on. 0: too few to say.</summary>
    private float GroundSpan()
    {
        Vector2 low = new(float.MaxValue), high = new(float.MinValue);
        int count = 0;
        foreach (MapPoint p in Map.PointsOf(MapPointKind.Interest))
        {
            low = Vector2.Min(low, p.Position);
            high = Vector2.Max(high, p.Position);
            count++;
        }
        return count >= 4 ? Vector2.Distance(low, high) : 0;
    }

    /// <summary>How far the game's ordinary rifle is good for: the middle one of them. 0: it has none, or does not say.</summary>
    private float RifleReach()
    {
        float[] reach = [.. ManifestItems
            .Where(i => i.Class == "rifle" && string.IsNullOrEmpty(i.Use) && i.RangeM.Length >= 2)
            .Select(i => i.RangeM[1]).Order()];
        return reach.Length == 0 ? 0 : reach[reach.Length / 2];
    }

    /// <summary>How far the gun in hand is good for, metres; 0 when the game does not say.</summary>
    private float HeldReach(in EntityRecord me) =>
        Items.TryGetValue(me.HeldItem, out ItemSpec? held) && held.RangeM is { Length: >= 2 } range ? range[1] : 0;

    /// <summary>A distance about shooting, for the gun in hand: one that outreaches this game's rifles gives up less of it, a sniper's none.</summary>
    internal float ByHeldGun(in EntityRecord me, float metres) =>
        _gunScale >= 1f ? metres : metres * Math.Clamp(HeldReach(me) / RulerT.RifleReferenceM, _gunScale, 1f);

    /// <summary>The same for a player's own fight, whatever it holds.</summary>
    internal float ByGun(Agent a, float metres) => a.EntityIndex >= 0 ? ByHeldGun(Entities[a.EntityIndex], metres) : ByGun(metres);

    /// <summary>Further off than the gun in hand is any use at, where the game's tuning minds that (<see cref="RulerTuning.FireReach"/>).</summary>
    internal bool OutOfGunReach(in EntityRecord me, float distance) =>
        RulerT.FireReach > 0 && HeldReach(me) is > 0 and var reach && distance > RulerT.FireReach * reach;

    // ---- What only the match tells. ----

    /// <summary>[guess] As many lives of the reference length as this are taken as lived before the first: a bloody first minute is not yet a fast game.</summary>
    private const float LivesAssumed = 20f;
    /// <summary>[guess] A side is counted from this many seconds in: they come in one by one.</summary>
    private const double SidesInAfterS = 30;
    private double _livedS;
    internal int Deaths, _biggestSide;

    /// <summary>Once a second: how long people live here, and how many they are.</summary>
    internal void UpdateRulers()
    {
        Span<int> side = stackalloc int[256];
        side.Clear();
        for (int i = 0; i < EntityCount; i++)
        {
            ref EntityRecord e = ref Entities[i];
            if (e.Kind != EntityKind.Player)
                continue;
            if ((e.Flags & EntityFlags.Alive) != 0)
                _livedS++;
            _biggestSide = Math.Max(_biggestSide, ++side[e.Team]);
        }
        float reference = RulerT.LifeReferenceS;
        _lifeScale = Shrink((float)((_livedS + LivesAssumed * reference) / (Deaths + LivesAssumed)), reference, LeastTimeScale);
        if (Now - StartedAt >= SidesInAfterS)
            _sideScale = Shrink(_biggestSide, RulerT.SideReference, 0f);
    }

    /// <summary>The clock came with the objectives: how long the whole match is.</summary>
    internal void MeasureMatch(ObjectivesMessage message)
    {
        float left = message.Objectives.Max(o => o.TimeLeftS) ?? 0;
        if (left <= 0)
            return;
        float scale = Shrink(left + (Started ? (float)(Now - StartedAt) : 0), RulerT.MatchReferenceS, LeastTimeScale);
        if (scale == _matchScale)
            return;
        _matchScale = scale;
        ScaleSettings();
    }

    /// <summary>The settings as they were read; <c>_tuning</c> is these with the marked ones scaled.</summary>
    private TuningProfile? _tuningAsRead;

    private void ScaleSettings()
    {
        _tuningAsRead ??= Tuning;
        Tuning = _tuningAsRead.Rulers.Settings && (_mapScale < 1f || _gunScale < 1f || _matchScale < 1f)
            ? _tuningAsRead.ScaledBy(r => r switch { Ruler.Map => _mapScale, Ruler.Gun => _gunScale, _ => _matchScale })
            : _tuningAsRead;
    }
}
