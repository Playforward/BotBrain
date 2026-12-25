using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

// Where the protocol ends and the brain begins (V2-A). A manifest and its goals are read here once, into the flat rows the
// brain's own code goes by: that code asks for a number a thousand times a second and should not care how the wire groups them.
// Nothing here decides anything, and nothing else in the brain reads KitEntrySpec, ControlContract or a GoalSpec's fields.

/// <summary>A kit entry as the brain keeps it: a gun (<see cref="Use"/> null), a piece of gear, or what lies about to be stood at.</summary>
internal sealed class ItemSpec
{
    public int Id;
    public string Class = "";
    /// <summary>"throw", "aim_fire", "self", "ally", "place", "structure" or "passive"; null for a gun.</summary>
    public string? Use;
    /// <summary>What gear does, with "blast" for damage: what is thrown, fired or laid is taken to go off, whether or not the game says how wide. Null for a gun.</summary>
    public List<string>? Effects;
    public List<string>? Targets;
    public int Mag, Count, MaxPlaced;
    public float ReloadS, RoundsPerS, CooldownS, UseS, EffectS, HealShare;
    public float[] RangeM = [];
    public float ProjectileMS, BlastM, BlastHalfM, AreaM, ReachM, FuseS, ThrowMS, LoftDeg;
    public float RecoilPitchDeg, RecoilYawDeg, RecoilRecoverS;

    public static ItemSpec Of(KitEntrySpec k)
    {
        DeliverySpec d = k.Delivery;
        ResourceCostSpec r = k.Resource;
        bool gun = k.SlotKind == SlotKinds.Weapon;
        return new ItemSpec
        {
            Id = k.Id, Class = k.Class, Use = gun ? null : UseOf(d.Kind),
            Effects = gun || k.Effects.Count == 0 ? null : [.. k.Effects.Select(e => e.Kind == EffectKinds.Damage ? "blast" : e.Kind)],
            Targets = k.Effects.Find(e => e.Targets is not null)?.Targets,
            Mag = r.Mag, Count = r.Count, MaxPlaced = r.MaxPlaced, ReloadS = r.ReloadS, RoundsPerS = r.RoundsPerS, CooldownS = r.CooldownS,
            UseS = d.CastS, EffectS = k.Effects.Count > 0 ? k.Effects.Max(e => e.DurationS) : 0, HealShare = k.Effect(EffectKinds.Heal)?.Share ?? 0,
            RangeM = d.RangeM, ProjectileMS = d.ProjectileMS, BlastM = d.BlastM, BlastHalfM = d.BlastHalfM, AreaM = d.AreaM, ReachM = d.ReachM,
            FuseS = d.FuseS, ThrowMS = d.ThrowMS, LoftDeg = d.LoftDeg,
            RecoilPitchDeg = r.RecoilPitchDeg, RecoilYawDeg = r.RecoilYawDeg, RecoilRecoverS = r.RecoilRecoverS,
        };
    }

    /// <summary>The ways of using gear this brain has hands for; null for one it has not.</summary>
    private static string? UseOf(string delivery) => delivery switch
    {
        DeliveryKinds.ArcThrow => "throw",
        DeliveryKinds.Hitscan or DeliveryKinds.Projectile => "aim_fire",
        DeliveryKinds.Self => "self",
        DeliveryKinds.Ally => "ally",
        DeliveryKinds.Place => "place",
        DeliveryKinds.Structure => "structure",
        DeliveryKinds.Passive => "passive",
        _ => null,
    };
}

/// <summary>A leader's ability as the brain keeps it.</summary>
internal sealed class AbilitySpec
{
    public int Id, Rank;
    /// <summary>"order", "reveal" or "strike", or a word of the game's that this brain has no use for; and what it names, "objective", "entity" or "point".</summary>
    public string Effect = "", Target = "";
    public List<string>? Targets;
    public List<int>? Teams;
    public float CooldownS, DelayS, DurationS, RadiusM, Damage;
    public string? Label;

    public static AbilitySpec Of(KitEntrySpec k)
    {
        LeaderSpec l = k.Leader!; // Manifest.Problems saw to it
        EffectSpec? effect = k.Effect(EffectKinds.Order) ?? k.Effect(EffectKinds.Reveal) ?? k.Effect(EffectKinds.Damage) ?? k.Effects.FirstOrDefault();
        return new AbilitySpec
        {
            Id = k.Id, Rank = l.Rank, Effect = effect?.Kind == EffectKinds.Damage ? "strike" : effect?.Kind ?? "", Target = l.Target,
            Targets = effect?.Targets, Teams = l.Teams, CooldownS = k.Resource.CooldownS, DelayS = l.DelayS, DurationS = effect?.DurationS ?? 0,
            RadiusM = l.RadiusM, Damage = l.Damage, Label = k.Label,
        };
    }
}

/// <summary>What the kit catalog comes to: what is held or carried, in its order, and what leaders have.</summary>
internal readonly record struct KitIntake(List<ItemSpec> Items, List<AbilitySpec> Abilities)
{
    public static KitIntake Of(Manifest manifest) => new(
        [.. manifest.KitCatalog.Where(k => k.SlotKind != SlotKinds.LeaderAbility).Select(ItemSpec.Of)],
        [.. manifest.KitCatalog.Where(k => k.SlotKind == SlotKinds.LeaderAbility).Select(AbilitySpec.Of)]);
}

/// <summary>
/// The game's control modes by the number it gave each, as the kinds this brain can play. One contract of a kind is played; a
/// second of the same kind only where its buttons are the same (a car and a boat), since a bot has one set of hands for each.
/// </summary>
internal sealed class ControlIntake
{
    /// <summary>What a mode the brain cannot play is to it: it sends nothing but a look.</summary>
    public const ControlMode Unplayable = (ControlMode)ControlContract.NoMode;

    private readonly ControlMode[] _kindOf = new ControlMode[256];
    private readonly Dictionary<string, ControlMode> _byName = [];
    private readonly Dictionary<ControlMode, ControlContract> _contracts = [];
    /// <summary>Every mode the game has, played or not, by its number.</summary>
    private readonly ControlContract?[] _byMode = new ControlContract?[256];
    /// <summary>The names of the modes it plays and of those it does not, for WELCOME.</summary>
    public readonly List<string> Played = [], NotPlayed = [];
    /// <summary>Modes played though their way of seeing is not one this brain has (it sees as through the player's own eyes), for WELCOME.</summary>
    public readonly List<string> OtherEyes = [];

    /// <param name="others">Kinds of game the host brought, whose modes are theirs to play.</param>
    public ControlIntake(Manifest manifest, IReadOnlyList<IGenreModule>? others = null)
    {
        Array.Fill(_kindOf, Unplayable);
        foreach (ControlContract c in manifest.Controls)
        {
            _byMode[c.ModeId] = c;
            if (others is not null && others.Any(m => m.OwnsControlMode(c.ModeId, c)))
            {
                Play(c);
                _playedElsewhere = true;
                continue;
            }
            ControlMode kind = KindOf(c);
            if (kind == Unplayable || (_contracts.TryGetValue(kind, out ControlContract? first) && !first.Actions.SequenceEqual(c.Actions)))
            {
                NotPlayed.Add(c.Name);
                continue;
            }
            _contracts.TryAdd(kind, c);
            _kindOf[c.ModeId] = kind;
            _byName[c.Name] = kind;
            Play(c);
        }

        void Play(ControlContract c)
        {
            Played.Add(c.Name);
            if (c.PerceptionMode is not (PerceptionModes.Fov3DLos or PerceptionModes.ThirdPersonLos or PerceptionModes.Screen25D or PerceptionModes.TrackRadar))
                OtherEyes.Add($"{c.Name}:{c.PerceptionMode}");
        }
    }

    private readonly bool _playedElsewhere;
    public bool Any => _contracts.Count > 0 || _playedElsewhere;

    /// <summary>Whether the brain's own kinds of game play any mode of this one, or one of the kind given.</summary>
    public static bool PlaysAny(Manifest manifest, ControlMode? kind = null) => manifest.Controls.Any(c => KindOf(c) is var k && k != Unplayable && (kind is null || k == kind)
        && !(k == ControlMode.Drive && TrackIntake.IsAll(manifest.Space)));

    /// <summary>Whether a mode is something with a wheel and pedals.</summary>
    public static bool Drives(ControlContract c) => KindOf(c) == ControlMode.Drive;

    public ControlContract? Contract(ControlMode kind) => _contracts.GetValueOrDefault(kind);

    /// <summary>What a player sees of the world in a mode: one of <see cref="PerceptionModes"/>.</summary>
    public string EyesOf(byte modeId) => _byMode[modeId]?.PerceptionMode ?? PerceptionModes.Fov3DLos;

    /// <summary>A mode by the number an agent's record gives it; null for one the game never told of.</summary>
    public ControlContract? ContractOf(byte modeId) => _byMode[modeId];

    /// <summary>The kind of a mode as an agent's record gives it.</summary>
    public ControlMode KindOf(ControlMode wire) => _kindOf[(byte)wire];

    /// <summary>The kind of a seat by the name of its mode; a seat whose mode is not played is one to sit in.</summary>
    public ControlMode KindOf(string name) => _byName.GetValueOrDefault(name, ControlMode.Ride);

    private static ControlMode KindOf(ControlContract c) => c.Locomotion switch
    {
        Locomotions.Foot when c.Aiming == AimingKinds.Aim3D => ControlMode.FootShooter,
        Locomotions.Turret when c.Aiming == AimingKinds.Aim3D => ControlMode.Turret,
        Locomotions.Wheeled or Locomotions.Tracked or Locomotions.Water => ControlMode.Drive,
        Locomotions.Air => ControlMode.Fly,
        Locomotions.Ride => ControlMode.Ride,
        _ => Unplayable,
    };
}

/// <summary>A course seen from the side as the brain keeps it (<see cref="CourseSpec"/>).</summary>
internal static class CourseIntake
{
    public static SideScroll25DMap? Of(SpaceSpec space) => space.Course is not { PlanesY.Count: > 0, Platforms.Count: > 0 } c ? null : new SideScroll25DMap(
        c.PlanesY, c.Platforms.Select(p => new SideScroll25DMap.Platform(p.Id, p.Plane, [.. p.Top.Select(t => new Vector2(t[0], t[1]))], p.OneWay, p.Entity)),
        c.Starts.Select(s => new Vector3(s[0], c.PlanesY[Math.Clamp((int)s[1], 0, c.PlanesY.Count - 1)], s[2])), c.FallZ);
}

/// <summary>A track as the brain keeps it (<see cref="TrackSpec"/>).</summary>
internal static class TrackIntake
{
    /// <summary>
    /// The track is all the ground there is: whoever has a wheel is a racer and nothing else (V2-K). With a map package beside it the game
    /// has more to it than the track, and driving is what it is anywhere (Modules/Racing/).
    /// </summary>
    public static bool IsAll(SpaceSpec space) => space.Map is null && space.Track is { } t && t.Centre.Count(c => c is { Length: >= 2 }) >= (t.Closed ? 3 : 2);

    public static SplineTrackMap? Of(SpaceSpec space) => IsAll(space) ? new SplineTrackMap([.. space.Track!.Centre.Where(c => c is { Length: >= 2 })], space.Track.Closed) : null;
}

/// <summary>A goal as the brain keeps it: one row for all kinds.</summary>
internal sealed class ObjectiveInfo
{
    public int Id;
    /// <summary>"hold_zone", "interact", "carry", "score_race" or "checkpoints".</summary>
    public string Primitive = "";
    public float X, Y, Z, Radius, Progress;
    public int OwnerTeam = 255;
    public List<int> Requires = [];
    public uint AttachedEntity;
    public bool Locked, ByHand;
    public string? Tool;
    public float? Value, Target, TimeLeftS;
    public List<int>? Squads;
    public int? ForTeam, Laps;
    public List<float[]>? Points;

    /// <summary>Null for a kind this brain has no play for.</summary>
    public static ObjectiveInfo? Of(GoalSpec goal)
    {
        ObjectiveInfo? o = goal switch
        {
            CaptureZoneGoal => new() { Primitive = "hold_zone" },
            InteractTargetGoal g => new() { Primitive = "interact", Tool = g.Tool },
            CarryItemGoal g => new() { Primitive = "carry", AttachedEntity = g.AttachedEntity, ByHand = g.ByHand, ForTeam = g.ForTeam },
            ScoreRaceGoal g => new() { Primitive = "score_race", Target = g.Target, TimeLeftS = g.TimeLeftS },
            CourseRaceGoal g => new() { Primitive = "checkpoints", Points = g.Points, Laps = g.Laps, TimeLeftS = g.TimeLeftS },
            _ => null,
        };
        if (o is null)
            return null;
        (o.Id, o.Locked, o.Requires, o.Squads, o.Value) = (goal.Id, goal.Locked, goal.Requires, goal.Squads, goal.Value);
        if (goal is PlaceGoal p)
            (o.X, o.Y, o.Z, o.Radius, o.OwnerTeam, o.Progress) = (p.X, p.Y, p.Z, p.Radius, p.OwnerTeam, p.Progress);
        return o;
    }

    /// <summary>The goal kinds this brain plays.</summary>
    public static bool Plays(string kind) => kind is GoalKinds.CaptureZone or GoalKinds.InteractTarget or GoalKinds.CarryItem or GoalKinds.ScoreRace or GoalKinds.CourseRace;
}

/// <summary>All the goals of a message that the brain plays, in its order.</summary>
internal sealed class ObjectivesMessage
{
    public readonly List<ObjectiveInfo> Objectives = [];
    /// <summary>The kinds it left alone, each once.</summary>
    public readonly List<string> Skipped = [];

    public static ObjectivesMessage Of(IReadOnlyList<GoalSpec> goals)
    {
        ObjectivesMessage read = new();
        foreach (GoalSpec goal in goals)
            if (ObjectiveInfo.Of(goal) is { } o)
                read.Objectives.Add(o);
            else if (!read.Skipped.Contains(goal.WireKind))
                read.Skipped.Add(goal.WireKind);
        return read;
    }
}
