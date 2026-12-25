using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// What a frame says of players and things besides where they are (V2-H): mana, gold and shields, what has been done to them and wears
/// off, and what they cannot use again yet. For whichever kind of game has such things; one with none pays for none of it.
/// </summary>
internal sealed partial class WorldContext
{
    /// <summary>The game as it describes itself. A module reads its own part of it once (as ManifestIntake.cs does for the brain's own kinds).</summary>
    internal readonly Manifest Game;
    /// <summary>To tell a player's mind what happened to it, for modules the brain did not make itself.</summary>
    internal IPlayerMind Mind = null!; // the world makes it, and says so itself
    /// <summary>The ground of a map package; and that of a course seen from the side, or of a track, where that is all the game has.</summary>
    internal ISpatialNavigator Ground = null!;
    internal readonly SideScroll25DNavigator? Course;
    internal readonly TrackNavigator? Track;

    private readonly Dictionary<ulong, (float Now, float Most)> _resources = [];
    private readonly Dictionary<ulong, (float Until, float Intensity, uint Tick)> _statuses = [];
    private readonly Dictionary<ulong, (float Until, uint Tick)> _cooldowns = [];
    private readonly List<ulong> _old = [];
    private double _sweepAt;

    private static ulong Key(uint entity, uint what) => (ulong)entity << 16 | what;

    internal void TakePools(ObserveFrame frame)
    {
        for (int i = 0; i < frame.ResourceCount; i++)
            _resources[Key(frame.Resources[i].EntityId, (uint)frame.Resources[i].Kind)] = (frame.Resources[i].Current, frame.Resources[i].Max);
        for (int i = 0; i < frame.StatusCount; i++)
            _statuses[Key(frame.Statuses[i].EntityId, (uint)frame.Statuses[i].Kind)] = (frame.Statuses[i].RemainingS, frame.Statuses[i].Intensity, Tick);
        for (int i = 0; i < frame.CooldownCount; i++)
            _cooldowns[Key(frame.Cooldowns[i].EntityId, frame.Cooldowns[i].CapabilityId)] = (frame.Cooldowns[i].RemainingS, Tick);
        if (Now < _sweepAt || _resources.Count + _statuses.Count + _cooldowns.Count == 0)
            return;
        _sweepAt = Now + 10; // whoever has left the match, and what is long over
        Forget(_resources, static (_, _) => true);
        Forget(_statuses, (_, s) => s.Tick == Tick);
        Forget(_cooldowns, (_, c) => c.Tick == Tick);
    }

    private void Forget<T>(Dictionary<ulong, T> kept, Func<ulong, T, bool> still)
    {
        _old.Clear();
        foreach ((ulong key, T value) in kept)
            if (!EntityIndex.ContainsKey((uint)(key >> 16)) || !still(key, value))
                _old.Add(key);
        foreach (ulong key in _old)
            kept.Remove(key);
    }

    /// <summary>How much of something an entity has, as last told; NaN when the game never said.</summary>
    internal float ResourceOf(uint entity, ResourceKind kind) => _resources.TryGetValue(Key(entity, (uint)kind), out (float Now, float Most) r) ? r.Now : float.NaN;

    /// <summary>The same as a share of the most it can have; 1 when the game never said, or there is no most.</summary>
    internal float ResourceShare(uint entity, ResourceKind kind) =>
        _resources.TryGetValue(Key(entity, (uint)kind), out (float Now, float Most) r) && r.Most > 0 && float.IsFinite(r.Most) ? Math.Clamp(r.Now / r.Most, 0f, 1f) : 1f;

    /// <summary>Whether something is on an entity now: one that is not in the frame is over.</summary>
    internal bool Has(uint entity, StatusKind kind) => _statuses.TryGetValue(Key(entity, (uint)kind), out (float Until, float Intensity, uint Tick) s) && s.Tick == Tick;

    /// <summary>For how long yet, s: 0 when it is not on it, NaN when the game does not say.</summary>
    internal float StatusLeft(uint entity, StatusKind kind) => _statuses.TryGetValue(Key(entity, (uint)kind), out (float Until, float Intensity, uint Tick) s) && s.Tick == Tick ? s.Until : 0f;

    internal float StatusStrength(uint entity, StatusKind kind) => _statuses.TryGetValue(Key(entity, (uint)kind), out (float Until, float Intensity, uint Tick) s) && s.Tick == Tick ? s.Intensity : 0f;

    /// <summary>How long until an entity can use a kit entry again, s: one that is not in the frame is ready.</summary>
    internal float CooldownLeft(uint entity, int kitEntry) => _cooldowns.TryGetValue(Key(entity, (uint)kitEntry), out (float Until, uint Tick) c) && c.Tick == Tick ? c.Until : 0f;

    /// <summary>Whether an entity was in the last frame: one the game leaves out is out of its side's sight.</summary>
    internal bool InFrame(int index) => EntitySeenTick[index] == Tick;

    /// <summary>Where an entity is, with its height.</summary>
    internal Vector3 PlaceOf(int index) => new(Entities[index].X, Entities[index].Y, Entities[index].Z);

    /// <summary>
    /// Whether a place is on a player's screen, in a mode whose screen shows so much of the world round it
    /// (<see cref="ControlContract.ViewM"/>): <paramref name="share"/> is how far out to its edge, 0 to 1. True for a mode that does not say.
    /// </summary>
    internal bool OnScreen(Agent a, Vector3 at, out float share)
    {
        share = 0;
        if (a.EntityIndex < 0 || Controls.ContractOf(a.ModeId) is not { ViewM: { Length: >= 2 } view } mode)
            return true;
        ref EntityRecord me = ref Entities[a.EntityIndex];
        float dx = at.X - me.X, dy = mode.PerceptionMode == PerceptionModes.Screen25D ? at.Z - me.Z : at.Y - me.Y;
        if (mode.PerceptionMode != PerceptionModes.Screen25D && mode.Aiming != AimingKinds.GroundCursor2D)
        {
            // The camera turns with the player: to the side, and ahead or behind.
            float c = MathF.Cos(me.Yaw), s = MathF.Sin(me.Yaw);
            (dx, dy) = (dx * s - dy * c, dx * c + dy * s);
        }
        share = MathF.Max(MathF.Abs(dx) / MathF.Max(0.1f, view[0]), MathF.Abs(dy) / MathF.Max(0.1f, view[1]));
        return share <= 1f;
    }
}
