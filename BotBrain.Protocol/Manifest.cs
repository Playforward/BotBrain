namespace BotBrain.Protocol;

/// <summary>
/// What a body says about its game (docs/ATTACH-PROTOCOL.md section 5). Five parts, each of which a game fills in as far as it
/// has it: the <see cref="Space"/> it is played in, the <see cref="Controls"/> a player has, the <see cref="KitCatalog"/> of
/// what players carry and can do, the kinds of goal (<see cref="GoalKinds"/>, the goals themselves come in OBJECTIVES), and how
/// players <see cref="Progression">get on</see>. Everything the brain knows of a game is in here: it is never told its name for
/// anything but logs and tuning.
/// </summary>
public sealed class Manifest
{
    /// <summary>The one version there is: a brain turns away any other in its WELCOME.</summary>
    public const int ProtocolVersion = 1;

    public int Protocol { get; set; } = ProtocolVersion;
    public string Title { get; set; } = "";
    public string Build { get; set; } = "";
    public string BodyKind { get; set; } = "server_side";
    public int TickHz { get; set; } = 30;
    public string Truth { get; set; } = "full";
    public string LookOutput { get; set; } = "stick";
    /// <summary>What sort of game it is in the body's own words ("shooter", "racing", "moba", "platformer"), a hint only; absent: it goes by the rest.</summary>
    public List<string>? Genres { get; set; }

    /// <summary>Where it is played: the kinds of ground, the map, each side's area, gates, gravity.</summary>
    public SpaceSpec Space { get; set; } = new();
    /// <summary>The ways a player can be in control, each with its own number, buttons, handling and way of seeing.</summary>
    public List<ControlContract> Controls { get; set; } = [];
    /// <summary>Everything a player can use: guns, gear, abilities, leaders' abilities. Ids are unique across all of it.</summary>
    public List<KitEntrySpec> KitCatalog { get; set; } = [];
    /// <summary>Seconds after any strike before the same team's leaders may call another (a game-wide shared cooldown); 0 for none.</summary>
    public float StrikeSharedCooldownS { get; set; }
    /// <summary>The <see cref="Protocol.GoalKinds"/> this game may send, so that the brain can get ready before OBJECTIVES comes.</summary>
    public List<string> GoalKinds { get; set; } = [];
    /// <summary>
    /// Custom loadouts, unlocks and profile cosmetics (spec 5.4), or a shop during the match; null for a game whose bots only pick
    /// among the body's own kits. With it, the body may send <see cref="LoadoutStateMessage"/> for a seat and the brain answers
    /// with <see cref="LoadoutUpdateMessage"/>.
    /// </summary>
    public ProgressionSpec? Progression { get; set; }

    public TeamsSpec Teams { get; set; } = new();
    /// <summary>Vehicle classes, guns on them and fixed guns (agreed 2026-11-29); empty for a game without.</summary>
    public List<VehicleSpec> Vehicles { get; set; } = [];
    /// <summary>What there is about, besides people and vehicles, whose size or bite a player reckons with: hazards, switches, minions, towers. Null: nothing the game tells of.</summary>
    public List<ThingSpec>? Things { get; set; }
    public bool IdentityHidden { get; set; }
    public float? MinimapRangeM { get; set; }
    public float? FootstepRangeM { get; set; }
    /// <summary>Protocol features the body takes part in ("brain_seat_leave", "staggered_joins"); nothing to do with what players can do.</summary>
    public List<string> Capabilities { get; set; } = [];
    /// <summary>Optional snake_case <see cref="CalloutNames"/> supported by this game body; absent or empty emits zero <see cref="CommandKind.Callout"/> commands.</summary>
    public List<string>? Callouts { get; set; }

    /// <summary>
    /// What is wrong with it, in words for the body's author; empty when a brain can open it. The brain asks this at HELLO and
    /// answers with what it finds (<see cref="Welcome.Errors"/>); a body's own tests can ask first.
    /// </summary>
    public List<string> Problems()
    {
        List<string> wrong = [];
        if (Protocol != ProtocolVersion)
        {
            wrong.Add($"protocol {Protocol} is not spoken here: this brain speaks {ProtocolVersion}");
            return wrong; // the rest of another version means nothing
        }
        Dictionary<byte, string> modes = [];
        HashSet<string> names = [];
        foreach (ControlContract c in Controls)
        {
            if (c.ModeId == ControlContract.NoMode)
                wrong.Add($"control \"{c.Name}\": mode_id {ControlContract.NoMode} is kept for none, use 0 to {ControlContract.NoMode - 1}");
            if (c.Name.Length == 0)
                wrong.Add($"control {c.ModeId} has no name");
            else if (!names.Add(c.Name))
                wrong.Add($"two controls are named \"{c.Name}\"");
            if (!modes.TryAdd(c.ModeId, c.Name))
                wrong.Add($"controls \"{modes[c.ModeId]}\" and \"{c.Name}\" share mode_id {c.ModeId}");
        }
        Dictionary<ushort, KitEntrySpec> kit = [];
        foreach (KitEntrySpec k in KitCatalog)
        {
            if (k.Id == 0)
                wrong.Add($"kit entry {Describe(k)} has id 0, which means none");
            else if (!kit.TryAdd(k.Id, k))
                wrong.Add($"kit id {k.Id} is used twice, by {Describe(kit[k.Id])} and {Describe(k)}: items and abilities share one set of ids");
            if (k.SlotKind == SlotKinds.LeaderAbility && k.Leader is null)
                wrong.Add($"kit entry {k.Id} is a {SlotKinds.LeaderAbility} and says nothing under \"leader\"");
        }
        foreach (IGrouping<int, ThingSpec> same in (Things ?? []).GroupBy(t => t.Id).Where(g => g.Count() > 1))
            wrong.Add($"thing id {same.Key} is used {same.Count()} times");
        return wrong;

        static string Describe(KitEntrySpec k) => $"\"{k.Label ?? k.Class}\" ({k.SlotKind})";
    }
}

public sealed class TeamsSpec
{
    public List<int> Ids { get; set; } = [];
    /// <summary>Pairs of team ids that are hostile to each other.</summary>
    public List<int[]> Hostile { get; set; } = [];
    /// <summary>Squad size for grouping teams; absent/null defaults to 8 (or <c>objectives.squad_size</c> in tuning).</summary>
    public int? SquadSize { get; set; }
    /// <summary>
    /// The share of a hit's damage a teammate takes (0 none, 1 all), when the
    /// game lets teammates hurt each other (2026-12-15). Absent/null: the game
    /// does not say, and the brain plays as if teammates cannot be hurt.
    /// </summary>
    public float? FriendlyFireShare { get; set; }
}

/// <summary>A kind of thing (<see cref="Manifest.Things"/>): what the entity of it that a frame shows cannot say of itself.</summary>
public sealed class ThingSpec
{
    /// <summary>What an entity that is neither a player nor a vehicle has in <see cref="EntityRecord.Appearance"/>.</summary>
    public int Id { get; set; }
    /// <summary>The game's word for it: "spikes", "plate", "melee_minion". <see cref="EffectSpec.Targets"/> may name it.</summary>
    public string Class { get; set; } = "";
    /// <summary>How big it is about its entity's position, metres: [radius], or [half the length, half the width, half the height] turned by its yaw.</summary>
    public float[] SizeM { get; set; } = [];
    /// <summary>How far off it hurts, metres; 0: only what touches it.</summary>
    public float AttackRangeM { get; set; }
    /// <summary>The share of a player's full health one hit of it takes, 0 to 1; 0: it does no harm, or the game does not say.</summary>
    public float DamageShare { get; set; }
}
