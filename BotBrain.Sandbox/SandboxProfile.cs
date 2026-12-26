using BotBrain.BodyKit;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// A game's numbers for the sandbox, from a <c>--profile</c> file: how players
/// turn and run, how much health they have and how it comes back, how long a
/// respawn takes, and the guns they carry. The sandbox's movement, shooting
/// and damage then play at that game's pace, so the brain is tried against
/// that game's time-to-kill, ranges and speeds instead of the sandbox's own.
/// Every number in a profile is marked in its note as read from the game's
/// data or a guess. Without the option the sandbox plays exactly as before.
/// <code>
/// { "game": "my-game", "note": "...",
///   "look": LookSpec, "move": MoveSpec,          // for the manifest; move is the reference body's
///   "respawn_s": 2, "regen": { "delay_s": 7, "per_s": 2 },   // regen null: none
///   "bodies": [ { "label": "tough", "health": 180, "speed": 1.0, "share": 1 }, ... ],
///   "guns": [ { "item": ItemSheet, "label": "rifle", "damage": 35, "head": 1.5, "pellets": 1,
///               "full_damage_m": 25, "half_damage_m": 25, "max_m": 150, "cone_deg": [1, 6],
///               "burst": 0, "reserve_mags": 4, "share": 1 }, ... ] }
/// </code>
/// Each life a player gets a body by share. Each gun is offered to the brain
/// as a loadout of its own at every spawn (as a person picks on the deploy
/// screen) and the bot carries the one picked; people, and a bot before its
/// first pick, get a gun by share. The brain is told every gun as an item and
/// which one each player holds.
/// </summary>
internal sealed class SandboxProfile
{
    public sealed class ProfileFile
    {
        public string Game { get; set; } = "";
        public string Note { get; set; } = "";
        public LookSpec? Look { get; set; }
        public MoveSpec? Move { get; set; }
        public float RespawnS { get; set; } = 5f;
        public RegenSpec? Regen { get; set; }
        public List<BodySpec> Bodies { get; set; } = [];
        public List<GunSpec> Guns { get; set; } = [];
    }

    public sealed class RegenSpec
    {
        /// <summary>Seconds without damage before health comes back, and how much a second.</summary>
        public float DelayS { get; set; } = 5f;
        public float PerS { get; set; } = 20f;
    }

    public sealed class BodySpec
    {
        public string Label { get; set; } = "";
        public float Health { get; set; } = 100f;
        /// <summary>Running and sprinting speed as a share of the manifest's (the reference body's).</summary>
        public float Speed { get; set; } = 1f;
        public float Share { get; set; } = 1f;
    }

    public sealed class GunSpec
    {
        /// <summary>The gun as the manifest declares it (id, class, fire, mag, reload, rate, range).</summary>
        public ItemSheet Item { get; set; } = new();
        public string Label { get; set; } = "";
        /// <summary>Damage of one pellet at full strength, and the head's multiplier.</summary>
        public float Damage { get; set; } = 25f;
        public float Head { get; set; } = 2f;
        public int Pellets { get; set; } = 1;
        /// <summary>Full damage out to <see cref="FullDamageM"/>; past it, half again as far drops it to half, and so on down to a quarter.</summary>
        public float FullDamageM { get; set; } = 1000f;
        public float HalfDamageM { get; set; } = 1000f;
        public float MaxM { get; set; } = 150f;
        /// <summary>Full width of the shot cone at rest and fully spread, degrees, while aiming.</summary>
        public float[] ConeDeg { get; set; } = [1.6f, 2.6f];
        /// <summary>Rounds a trigger pull fires (0: as long as it is held, the item's fire mode decides).</summary>
        public int Burst { get; set; }
        public int ReserveMags { get; set; } = 5;
        public float Share { get; set; } = 1f;
    }

    public readonly ProfileFile File;
    public readonly GunSpread[] Spreads;
    /// <summary>Per gun: lives it was carried, shots, hits, kills.</summary>
    public readonly int[] GunLives, GunShots, GunHits, GunKills;
    /// <summary>Per body: lives, kills, deaths.</summary>
    public readonly int[] BodyLives, BodyKills, BodyDeaths;
    public int ChoicesSent, ChoicesAnswered;
    private readonly List<ChoiceOption> _loadouts;

    public SandboxProfile(string path)
    {
        File = Json.Decode<ProfileFile>(System.IO.File.ReadAllBytes(path));
        if (File.Bodies.Count == 0 || File.Guns.Count == 0)
            throw new InvalidDataException($"{path}: a profile needs at least one body and one gun");
        if (File.Guns.Select(g => g.Item.Id).Distinct().Count() != File.Guns.Count)
            throw new InvalidDataException($"{path}: two guns share an item id");
        // A profile's cone is already the aimed one (players fire aiming), so no further aim scaling.
        Spreads = [.. File.Guns.Select(g => new GunSpread { ConeMin = g.ConeDeg[0], ConeMax = g.ConeDeg.Length > 1 ? g.ConeDeg[1] : g.ConeDeg[0], AimScale = 1f })];
        GunLives = new int[File.Guns.Count];
        GunShots = new int[File.Guns.Count];
        GunHits = new int[File.Guns.Count];
        GunKills = new int[File.Guns.Count];
        BodyLives = new int[File.Bodies.Count];
        BodyKills = new int[File.Bodies.Count];
        BodyDeaths = new int[File.Bodies.Count];
        _loadouts = [.. File.Guns.Select(g => new ChoiceOption { Items = [g.Item.Id], Label = g.Label })];
    }

    /// <summary>The loadout choice a seat is offered: one option a gun.</summary>
    public ChoiceMessage Choice(int slot, int current) => new() { Slot = slot, Kind = "loadout", Options = _loadouts, Current = current };

    /// <summary>An index by share, from one uniform draw.</summary>
    public static int Pick(IReadOnlyList<float> shares, float u)
    {
        float total = shares.Sum();
        float at = u * total;
        for (int i = 0; i < shares.Count; i++)
        {
            at -= shares[i];
            if (at < 0)
                return i;
        }
        return shares.Count - 1;
    }

    /// <summary>A pellet's damage at a distance: full to FullDamageM, then halving every HalfDamageM, never under a quarter.</summary>
    public static float DamageAt(GunSpec gun, float distance)
    {
        if (distance <= gun.FullDamageM)
            return gun.Damage;
        float halvings = (distance - gun.FullDamageM) / MathF.Max(0.01f, gun.HalfDamageM);
        return gun.Damage * MathF.Max(0.25f, MathF.Pow(0.5f, halvings));
    }

    public string Summary()
    {
        System.Text.StringBuilder s = new();
        s.Append($"  profile    {File.Game}: respawn {File.RespawnS:F1} s, regen " + (File.Regen is { } r ? $"{r.PerS:F1}/s after {r.DelayS:F1} s" : "none")
            + $", {ChoicesAnswered} of {ChoicesSent} gun choices answered");
        for (int i = 0; i < File.Bodies.Count; i++)
            s.Append($"\n    body {File.Bodies[i].Label,-10} {File.Bodies[i].Health,4:F0} hp x{File.Bodies[i].Speed:F2} speed: {BodyLives[i],4} lives, {BodyKills[i],4} kills, {BodyDeaths[i],4} deaths");
        for (int i = 0; i < File.Guns.Count; i++)
        {
            float hit = GunShots[i] > 0 ? 100f * GunHits[i] / GunShots[i] : 0;
            s.Append($"\n    gun  {File.Guns[i].Label,-14} {GunLives[i],4} lives, {GunShots[i],5} shots, {hit,5:F1}% hit, {GunKills[i],4} kills");
        }
        return s.ToString();
    }
}
