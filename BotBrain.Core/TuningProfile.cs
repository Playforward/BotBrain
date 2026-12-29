using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BotBrain.Core;

/// <summary>
/// Externalized behavior tuning profile (M6), serializable as snake_case JSON
/// with optional per-title overrides under <c>titles.&lt;manifest.title&gt;</c>.
/// Defaults reproduce the original behaviour identically.
/// </summary>
public sealed class TuningProfile
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = false,
    };

    public PerceptionTuning Perception { get; set; } = new();
    public CombatTuning Combat { get; set; } = new();
    public MotorTuning Motor { get; set; } = new();
    public ObjectiveTuning Objectives { get; set; } = new();
    public GearTuning Gear { get; set; } = new();
    public DrivingTuning Driving { get; set; } = new();
    public SocialTuning Social { get; set; } = new();
    public ArchetypeTuning Archetypes { get; set; } = new();
    public LoadoutTuning Loadouts { get; set; } = new();
    /// <summary>The four individuality layers: sessions, agendas, hands, startles.</summary>
    public IndividualityTuning Individuality { get; set; } = new();
    /// <summary>What a side wants done, and who goes. All [guess].</summary>
    public TeamPlannerTuning TeamPlanner { get; set; } = new();
    /// <summary>Runtime dynamic nav barriers and obstacles. All [guess].</summary>
    public NavigationTuning Navigation { get; set; } = new();
    /// <summary>Full human match-lifecycle choices and phase transitions. All [guess].</summary>
    public LifecycleTuning Lifecycle { get; set; } = new();
    /// <summary>Team enemy-flow awareness, smart gaze sweep, and marksman overwatch. All [guess].</summary>
    public FlowTuning Flow { get; set; } = new();
    /// <summary>Attack commitment under fire: stick interact, push cues, assault advance, and cover-the-planter. All [guess].</summary>
    public CommitTuning Commit { get; set; } = new();
    /// <summary>Vertical and non-walk traversal: canopy steering, ladders, vaults, swimming. All [guess].</summary>
    public TraversalTuning Traversal { get; set; } = new();
    /// <summary>Soft concealment &amp; foliage occlusion: Beer-Lambert transmittance, posture heights, breakthroughs, and bush suppression. All [guess].</summary>
    public ConcealmentTuning Concealment { get; set; } = new();
    /// <summary>Non-verbal tactical pings and callouts: outbound cooldowns, anti-spam bubbles, responder caps, and human priority. All [guess].</summary>
    public CalloutTuning Callouts { get; set; } = new();
    /// <summary>How fast the game is played: sprinting, reactions, spreading out (PaceTuning.cs). The defaults change nothing. All [guess].</summary>
    public PaceTuning Pace { get; set; } = new();
    /// <summary>A match won by a score, and what the scoreboard does to a side (RaceTuning.cs). All [guess].</summary>
    public RaceTuning Race { get; set; } = new();
    /// <summary>What the brain's distances and times were set against, so a smaller game gets smaller ones (RulerTuning.cs).</summary>
    public RulerTuning Rulers { get; set; } = new();
    /// <summary>Floors over each other, and people in the air (WorldContext.Height.cs).</summary>
    public HeightTuning Height { get; set; } = new();
    /// <summary>The game's special moves (NavigationSystem.Moves.cs).</summary>
    public MovesTuning Moves { get; set; } = new();
    public RacingTuning Racing { get; set; } = new();
    public FlyingTuning Flying { get; set; } = new();
    /// <summary>Things carried on foot (RaceTuning.cs). All [guess].</summary>
    public HandCarryTuning HandCarry { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Titles { get; set; }

    public static TuningProfile Load(string? path, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new TuningProfile();
        string json = File.ReadAllText(path, Encoding.UTF8);
        return LoadFromJson(json, title);
    }

    public static TuningProfile LoadFromJson(string json, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new TuningProfile();
        JsonNode? root = JsonNode.Parse(
            json,
            new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (root is not JsonObject rootObj)
            return new TuningProfile();

        JsonObject? titlesObj = null;
        string? titlesKey = FindKey(rootObj, "titles");
        if (titlesKey is not null)
        {
            titlesObj = rootObj[titlesKey] as JsonObject;
            rootObj.Remove(titlesKey);
        }

        HashSet<string> own = [];
        if (!string.IsNullOrWhiteSpace(title) && titlesObj is not null)
        {
            string? titleKey = FindKey(titlesObj, title);
            if (titleKey is not null && titlesObj[titleKey] is JsonObject overrideObj)
            {
                MergeObjects(rootObj, overrideObj);
                NamePaths(overrideObj, "", own);
            }
        }

        TuningProfile profile = rootObj.Deserialize<TuningProfile>(JsonOptions) ?? new TuningProfile();
        profile.Perception ??= new PerceptionTuning();
        profile.Combat ??= new CombatTuning();
        profile.Motor ??= new MotorTuning();
        profile.Objectives ??= new ObjectiveTuning();
        profile.Gear ??= new GearTuning();
        profile.Driving ??= new DrivingTuning();
        profile.Social ??= new SocialTuning();
        profile.Archetypes ??= new ArchetypeTuning();
        profile.Loadouts ??= new LoadoutTuning();
        profile.Individuality ??= new IndividualityTuning();
        profile.Individuality.Session ??= new SessionTuning();
        profile.Individuality.Agenda ??= new AgendaTuning();
        profile.Individuality.Hands ??= new HandsTuning();
        profile.Individuality.Tells ??= new TellsTuning();
        profile.Individuality.Feelings ??= new FeelingsTuning();
        profile.Individuality.Plans ??= new PlansTuning();
        profile.Navigation ??= new NavigationTuning();
        profile.Lifecycle ??= new LifecycleTuning();
        profile.Flow ??= new FlowTuning();
        profile.Commit ??= new CommitTuning();
        profile.Traversal ??= new TraversalTuning();
        profile.Concealment ??= new ConcealmentTuning();
        profile.Callouts ??= new CalloutTuning();
        profile.Pace ??= new PaceTuning();
        profile.Race ??= new RaceTuning();
        profile.HandCarry ??= new HandCarryTuning();
        profile.Rulers ??= new RulerTuning();
        profile.Height ??= new HeightTuning();
        profile.Moves ??= new MovesTuning();
        profile.Titles = null;
        profile._ownPaths = own;
        return profile;
    }

    /// <summary>The settings this game gave a value of its own, as "section.setting": those are already right for it.</summary>
    private HashSet<string> _ownPaths = [];

    private static void NamePaths(JsonObject at, string prefix, HashSet<string> paths)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in at)
        {
            string path = prefix + kv.Key.ToLowerInvariant();
            if (kv.Value is JsonObject child)
                NamePaths(child, path + ".", paths);
            else
                paths.Add(path);
        }
    }

    /// <summary>A copy with every setting marked <see cref="ScalesWithAttribute"/> times its ruler's scale, but for those the game set for itself.</summary>
    internal TuningProfile ScaledBy(Func<Ruler, float> scale)
    {
        TuningProfile copy = JsonSerializer.Deserialize<TuningProfile>(JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions), JsonOptions)!;
        copy._ownPaths = _ownPaths;
        ScaleMarked(copy, "", scale);
        return copy;
    }

    private void ScaleMarked(object section, string prefix, Func<Ruler, float> scale)
    {
        foreach (PropertyInfo p in section.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            string path = prefix + JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name).ToLowerInvariant();
            if (p.GetCustomAttribute<ScalesWithAttribute>() is { } marked)
            {
                if (!_ownPaths.Contains(path))
                    p.SetValue(section, (float)p.GetValue(section)! * scale(marked.Ruler));
            }
            else if (p.PropertyType.Namespace == typeof(TuningProfile).Namespace && p.PropertyType.IsClass && p.GetValue(section) is { } child)
                ScaleMarked(child, path + ".", scale);
        }
    }

    public string ComputeHash()
    {
        Dictionary<string, JsonElement>? saved = Titles;
        Titles = null;
        try
        {
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
            byte[] digest = SHA256.HashData(utf8);
            return Convert.ToHexStringLower(digest.AsSpan(0, 8));
        }
        finally
        {
            Titles = saved;
        }
    }

    private static string? FindKey(JsonObject obj, string target)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            if (string.Equals(kv.Key, target, StringComparison.OrdinalIgnoreCase))
                return kv.Key;
        }
        return null;
    }

    internal static void MergeObjects(JsonObject target, JsonObject overlay)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in overlay)
        {
            string? existingKey = FindKey(target, kv.Key);
            if (kv.Value is JsonObject overlayChild
                && existingKey is not null
                && target[existingKey] is JsonObject targetChild)
            {
                MergeObjects(targetChild, overlayChild);
                continue;
            }
            if (existingKey is not null && !string.Equals(existingKey, kv.Key, StringComparison.Ordinal))
                target.Remove(existingKey);
            target[kv.Key] = kv.Value?.DeepClone();
        }
    }
}

public sealed class PerceptionTuning
{
    public float ViewRange { get; set; } = 120f;
    public float HearRange { get; set; } = 60f;
    public float CloseSense { get; set; } = 5f;
    public float LoudSense { get; set; } = 10f;
    public float CloseThreatRange { get; set; } = 8f;
    public float CloseThreatMult { get; set; } = 0.4f;
    public float AwarenessHalfLife { get; set; } = 1.5f;
    public float OutOfViewHalfLife { get; set; } = 0.25f;
    public float AwarenessFloor { get; set; } = 0.02f;
    public float FootstepRange { get; set; } = 15f;
    public float MinimapRange { get; set; } = 65f;
    /// <summary>Fire gives its shooter away, near figures are made out sooner, and ground where the side is falling is minded (PerceptionSystem.UnderFire.cs). Off: as before it.</summary>
    public bool UnderFire { get; set; } = true;
    /// <summary>Within this, metres, standing still or being off to one side hides less, by up to NearEase [guess].</summary>
    public float NearM { get; set; } = 30f;
    public float NearEase { get; set; } = 0.75f;
    /// <summary>How long a hit or a near miss marks its shooter, seconds, and how hard they then are to make out (1 is a plain reaction) [guess].</summary>
    public float FiredOnS { get; set; } = 5f;
    public float FiredOnNotice { get; set; } = 0.7f;
    /// <summary>Gunfire within this turns more heads the nearer it is, metres [guess].</summary>
    public float NearFireM { get; set; } = 35f;
    /// <summary>The farthest a shooter who has given themselves away can be seen, metres [guess].</summary>
    public float FarSight { get; set; } = 260f;
    /// <summary>How fast the memory of where the side has been falling fades, seconds [guess].</summary>
    public float FallFadeS { get; set; } = 30f;
}

public sealed class CombatTuning
{
    public float SuppressionPerShot { get; set; } = 4f;
    public float SuppressionDrain { get; set; } = 2f;
    public float SuppressionMax { get; set; } = 10f;
    public float SuppressionPinned { get; set; } = 4f;
    public float SuppressionRecovered { get; set; } = 1f;
    [ScalesWith(Ruler.Gun)]
    public float HolderEngageRange { get; set; } = 45f;
    public float EngageHoldBase { get; set; } = 2f;
    public float EngageHoldAggression { get; set; } = 2.5f;
}

public sealed class MotorTuning
{
    public float PaceSigma { get; set; } = 0.08f;
    public float PaceTau { get; set; } = 3f;
    public float StepDriftSigma { get; set; } = 0.25f;
    public float StepDriftTau { get; set; } = 2.5f;
}

public sealed class ObjectiveTuning
{
    public int SquadSize { get; set; } = 8;
    public float FrontShare { get; set; } = 0.67f;
    public float GuardShare { get; set; } = 0.22f;
    [ScalesWith(Ruler.Map)]
    public float FrontDepth { get; set; } = 40f;
    public float FrontMinValue { get; set; } = 0.5f;
    public float GuardMinValue { get; set; } = 0.3f;
    public float HoldInner { get; set; } = 3f;
    public float HoldOuter { get; set; } = 12f;
    public float HolderDefuse { get; set; } = 3f;
    /// <summary>
    /// Off: a gate or roadblock the enemy has put up again draws attackers from 120 m whether or not it stands in their way, and any
    /// gate close by takes one off an objective it could be at (live, 2026-12-27: a quarter of the attackers' time went on charges).
    /// </summary>
    public bool GatesOnlyInTheWay { get; set; } = true;
    /// <summary>[guess] A gate is in the way only if the walk round it is this much longer than through it, metres. 0: whenever it stands on the straight line, more or less.</summary>
    [ScalesWith(Ruler.Map)]
    public float GateDetourM { get; set; } = 20f;
    /// <summary>A quiet objective lends spare defenders to one that is being lost (ShooterModule.Lending.cs). Off plays as before 2026-12-28.</summary>
    public bool LendDefenders { get; set; } = true;
    /// <summary>[guess] How many stay behind; the most of the rest that is away at once; and how far they go, metres on foot.</summary>
    public int LendGarrison { get; set; } = 3;
    public float LendShare { get; set; } = 0.67f;
    public float LendReachM { get; set; } = 250f;
}

public sealed class GearTuning
{
    public double JobMemoryS { get; set; } = 12.0;
    /// <summary>Off: a launcher is fired whoever of its own side is in the rocket's way (live, 2026-12-27: it hit their own vehicles).</summary>
    public bool RocketsMindFriends { get; set; } = true;
    /// <summary>Off: a launcher is fired at a point whatever wall stands before it.</summary>
    public bool RocketsMindWalls { get; set; } = true;
    [ScalesWith(Ruler.Map)]
    public float DownedKnownM { get; set; } = 40f;
    [ScalesWith(Ruler.Map)]
    public float SquadDownedKnownM { get; set; } = 70f;
    /// <summary>
    /// A downed teammate this near, with no enemy known to stand over the body, is a rescue to see through (2026-12-27: in a
    /// live match 42 of 562 were got up): worth this much more to who has the kit, a rescue begun kept this hard, and the
    /// shooting round it, which there always is where somebody has just been shot, keeps no more than this share away.
    /// Off plays as before.
    /// </summary>
    public bool SureRescues { get; set; } = true;
    [ScalesWith(Ruler.Map)]
    public float SureRescueM { get; set; } = 25f;
    public float SureRescueWorth { get; set; } = 1.5f;
    public float SureRescueKeep { get; set; } = 3f;
    public float SureRescueNerve { get; set; } = 0.7f;
    /// <summary>With an enemy in sight, a rescue is only seen through while they are at least this far off, and it has not been hit for so long, seconds.</summary>
    [ScalesWith(Ruler.Gun)]
    public float SureRescueClearM { get; set; } = 20f;
    public float SureRescueUnhitS { get; set; } = 2f;
    /// <summary>Smoke over a body in the enemy's view before going to it: how often, by nobody and by a smoker by habit on top.</summary>
    public float RescueSmoke { get; set; } = 0.3f;
    public float RescueSmokeHabit { get; set; } = 0.5f;
    /// <summary>A throw's miss, metres (one standard deviation) a metre of range, for a middling player [guess; 0.07 until 2026-12-22]; and how much less a point of Skill makes it.</summary>
    public float ThrowScatter { get; set; } = 0.115f;
    public float ThrowSkill { get; set; } = 0.03f;
    /// <summary>Added to the share of health a bot patches itself up below, and the share of its waiting for quiet it keeps (2026-12-22, from playtests: bots "should heal a bit more") [guess].</summary>
    public float HealSooner { get; set; } = 0.13f;
    public float HealWait { get; set; } = 0.7f;
    /// <summary>How much more a kit with something to patch oneself up is picked at a spawn (1.15 until 2026-12-22: live, two in three who stayed hurt had none) [guess].</summary>
    public float HealKitPull { get; set; } = 1.7f;
    /// <summary>Behind cover and not hit for a moment, anyone this savvy heals there with the fight still on [guess; was veterans only, 0.45].</summary>
    public float TuckedSavvy { get; set; } = 0.15f;
    /// <summary>
    /// Getting into a vehicle of its side that heals or refills whoever is aboard (2026-12-28), when hurt or short of
    /// ammunition [guess at every number]. Off: only by chance, for its gun or a ride.
    /// </summary>
    public bool RefillAboard { get; set; } = true;
    /// <summary>The share of health a middling player goes below for it, how far it walks to be healed, and how far to duck in with an enemy in sight, below which health.</summary>
    public float RefillBelow { get; set; } = 0.55f;
    [ScalesWith(Ruler.Map)]
    public float RefillWalkM { get; set; } = 55f;
    [ScalesWith(Ruler.Map)]
    public float DuckInM { get; set; } = 15f;
    public float DuckInBelow { get; set; } = 0.35f;
    /// <summary>A teammate with a healing kit this near will see to it: it does not walk off to be healed.</summary>
    [ScalesWith(Ruler.Map)]
    public float HealerNearM { get; set; } = 15f;
    /// <summary>It stays until its health is up to this share and its ammunition is full, or for so long at the most, seconds.</summary>
    public float RefilledAt { get; set; } = 0.95f;
    public float RefillMostS { get; set; } = 12f;
}

/// <summary>
/// Custom loadouts, shopping and looks (Loadouts/, 2026-12-11). Every value is
/// a [guess] at how people shopped and built, until live records say otherwise.
/// </summary>
public sealed class LoadoutTuning
{
    /// <summary>A player's own taste for one item over another of the same kind, ± this.</summary>
    public float Jitter { get; set; } = 0.20f;
    /// <summary>The same for casual and wildcard players, whose picks wander more.</summary>
    public float WideJitter { get; set; } = 0.40f;
    /// <summary>What an item's power tier (0..1) adds to its appeal: newly unlocked gear feels better.</summary>
    public float PowerTierBonus { get; set; } = 0.35f;
    /// <summary>Most a well-used item's kills add (familiarity keeps a favourite gun in hand).</summary>
    public float FamiliarityMax { get; set; } = 0.30f;
    /// <summary>A new build replaces a working saved one only if this much better (share of its value).</summary>
    public float StickinessMargin { get; set; } = 0.12f;
    /// <summary>Chance between matches to rebuild a slot out of boredom anyway.</summary>
    public float BoredomChance { get; set; } = 0.05f;
    /// <summary>How many levels ahead a player looks for a dream item to save for.</summary>
    public int SavingsLookaheadLevels { get; set; } = 3;
    /// <summary>While saving, only items at least this share of the dream item's value are bought.</summary>
    public float SavingsValueRatio { get; set; } = 0.85f;
    /// <summary>Items below this value are not worth buying at all.</summary>
    public float MinPurchaseValue { get; set; } = 0.30f;
    /// <summary>Chance a non-purist shows off a newly earned cosmetic (show-offs always do).</summary>
    public float FlexChance { get; set; } = 0.70f;
    /// <summary>How many best items per category the builder weighs (plus the cheapest).</summary>
    public int TopCandidates { get; set; } = 4;
    /// <summary>
    /// Chance a player grinding a challenge tonight (MindSystem.Agendas.cs
    /// GrindFocus) opens the match on the saved slot that serves it best
    /// rather than the signature slot [guess]. Only the preferred slot moves:
    /// what is built in each slot is unchanged.
    /// </summary>
    public float GrindSlotChance { get; set; } = 0.75f;
}

public sealed class DrivingTuning
{
    public uint DriveJobMaxWaitTicks { get; set; } = 150;
    public double DriveJobMaxWallSeconds { get; set; } = 5.0;
    /// <summary>Off: nobody drives in a match without objectives, no boost or handbrake, and a driver's own gun stays silent.</summary>
    public bool OwnReasons { get; set; } = true;
    /// <summary>Off: a driver leaves its vehicle wherever it gives up, a narrow way or not, and nobody on foot goes round a hull (VehicleRacingModule.Clearing.cs).</summary>
    public bool ClearTheWay { get; set; } = true;
    /// <summary>
    /// Off: a crew sits on in a vehicle that goes nowhere while there is a fight anywhere within its gun's reach, and one driver
    /// after another tries the same hull in the same corner (VehicleRacingModule.Wedged.cs; live, 2026-12-27: 5.8 bot-hours of a match).
    /// </summary>
    public bool LeaveTheParked { get; set; } = true;
    /// <summary>[guess] How long a gunner with nothing to shoot at stays at a parked vehicle's gun, seconds, by who it is; and in one that is wedged.</summary>
    public float ParkedQuietS { get; set; } = 12f;
    public float ParkedQuietMostS { get; set; } = 25f;
    public float WedgedQuietS { get; set; } = 3f;
    public float WedgedQuietMostS { get; set; } = 6f;
    /// <summary>[guess] A vehicle with a driver that has not got a length further for this long is going nowhere, however it shuffles, seconds.</summary>
    public float NowhereS { get; set; } = 15f;
    /// <summary>[guess] Given up at one place this often, nobody takes a vehicle for so long, seconds: the least, and up to so much more.</summary>
    public int WedgedAfter { get; set; } = 2;
    public float WedgedS { get; set; } = 45f;
    public float WedgedMoreS { get; set; } = 45f;
    /// <summary>[guess] How far ahead a driver steers, in seconds at the vehicle's top speed; never less than 14 m.</summary>
    public float SteerAheadS { get; set; } = 0.7f;
    /// <summary>[guess] How old news of an enemy may be for an armed driver or pilot to go after it, seconds.</summary>
    public float NewsS { get; set; } = 25f;
    /// <summary>[guess] An unarmed driver on the way to a fight stops this far short of it, metres.</summary>
    [ScalesWith(Ruler.Map)]
    public float ShortOfM { get; set; } = 35f;
    /// <summary>[guess] How far from a goal on land a boat may lie to it, metres.</summary>
    [ScalesWith(Ruler.Map)]
    public float ShoreReachM { get; set; } = 90f;
}

/// <summary>Racing round checkpoints (VehicleRacingModule.Racing.cs). All [guess].</summary>
public sealed class RacingTuning
{
    public bool Enabled { get; set; } = true;
    /// <summary>The share of the corner speed the car can hold that the slowest and the quickest hands use.</summary>
    public float SlowPace { get; set; } = 0.8f;
    public float QuickPace { get; set; } = 0.98f;
    /// <summary>The share of the brakes a driver plans its braking with.</summary>
    public float BrakeShare { get; set; } = 0.8f;
    /// <summary>The chance of braking late for one bend: careful and skilled, and wild and clumsy; twice that with somebody right behind.</summary>
    public float LeastMistake { get; set; } = 0.01f;
    public float MostMistake { get; set; } = 0.12f;
    /// <summary>Reaction to the start, seconds.</summary>
    public float StartMinS { get; set; } = 0.18f;
    public float StartMaxS { get; set; } = 0.55f;
    /// <summary>A side pull for a game that gives none, m/s².</summary>
    public float UsualGripMs2 { get; set; } = 7f;
    /// <summary>Half the width of a gate that does not say how wide it is, metres.</summary>
    public float UsualGateM { get; set; } = 8f;
}

/// <summary>Flying (FlightModule.Flying.cs). All [guess].</summary>
public sealed class FlyingTuning
{
    public bool Enabled { get; set; } = true;
    /// <summary>How far over everything one flies, in lengths of the aircraft: the boldest and the most careful.</summary>
    public float LowLengths { get; set; } = 1.2f;
    public float HighLengths { get; set; } = 3.5f;
    /// <summary>Metres along that a metre up is worth when choosing the way.</summary>
    public float ClimbCost { get; set; } = 3f;
    /// <summary>An attack is broken off within this share of the gun's reach (one that hovers), or this many seconds from hitting (a wing).</summary>
    public float BreakShare { get; set; } = 0.25f;
    public float BreakS { get; set; } = 1.8f;
    /// <summary>Under this share of its health it leaves the fight.</summary>
    public float RetreatBelow { get; set; } = 0.3f;
}

public sealed class TeamPlannerTuning
{
    /// <summary>A side shares its players out over what it wants done (Mind/TeamPlanner.cs, V2-J). Off: each picks for itself, as before.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>How many of those asked do as they like: loners, those here for the fun of it, and the least dutiful of the rest (the most dutiful never).</summary>
    public float IgnoreLoner { get; set; } = 0.6f;
    public float IgnoreVibing { get; set; } = 0.6f;
    public float IgnoreMost { get; set; } = 0.45f;
    /// <summary>How long somebody goes along before it is asked again, and does as it likes before it is, seconds (0.7 to 1.3 of it, by player).</summary>
    public float AlongS { get; set; } = 90f;
    public float OwnWayS { get; set; } = 60f;
    /// <summary>Nobody is called away from what it was sent to for this long, but for what cannot wait.</summary>
    public float StayS { get; set; } = 30f;
    /// <summary>How far over or under its share a place may be before anybody is moved, and how many parties are moved a second to one place.</summary>
    public float Slack { get; set; } = 0.25f;
    public int MovesAtOnce { get; set; } = 1;
    /// <summary>A place this far off counts half as much as one at its feet.</summary>
    [ScalesWith(Ruler.Map)]
    public float NearM { get; set; } = 150f;
    /// <summary>How much more a place counts with all its squad sent there.</summary>
    public float SquadTogether { get; set; } = 0.5f;
}

public sealed class SocialTuning
{
    public float PartyStartChance { get; set; } = 0.18f;
    public float LoneWolfObedience { get; set; } = 0.45f;
    public float LoneWolfSpace { get; set; } = 2.6f;
    public float EntityEvictSeconds { get; set; } = 5f;
    public double EntityEvictInterval { get; set; } = 1.0;
    public CompanyTuning Company { get; set; } = new();
    /// <summary>
    /// Friends keep together on the way and split up at an objective they fight over: one goes in, one goes round, one covers
    /// (SocialGroupSystem.cs, V2-D). Off: they stay by their lead there too, as before. Needs <see cref="CompanyTuning.Enabled"/>.
    /// </summary>
    public bool AsymmetricRoles { get; set; } = true;
}

/// <summary>Friends of one party go about together (ShooterModule.Company.cs). All [guess]; metres and seconds.</summary>
public sealed class CompanyTuning
{
    /// <summary>Off: a party is the loose leans of SocialGroupSystem.cs only.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>How near is near enough: each bot has its own between these.</summary>
    public float NearMinM { get; set; } = 6f;
    public float NearMaxM { get; set; } = 12f;
    /// <summary>How much further than that a friend gets before it goes after them; and how far off counts as together once both have a place at one objective.</summary>
    public float SlackM { get; set; } = 8f;
    public float SettledM { get; set; } = 24f;
    /// <summary>Further off than this it does not go after them, but to the objective they play.</summary>
    [ScalesWith(Ruler.Map)]
    public float ReachM { get; set; } = 120f;
    /// <summary>How much more a spawn by a friend is worth (or by where a friend who is waiting too has picked): up to this many times over, less the further off.</summary>
    public float SpawnTogether { get; set; } = 8f;
    /// <summary>A job of its own (a repair, a charge, a gun, a spot to sit) further than this from its friend keeps only this share of its pull.</summary>
    [ScalesWith(Ruler.Map)]
    public float JobM { get; set; } = 40f;
    public float JobAwayShare { get; set; } = 0.35f;
    /// <summary>The one in front eases off for a friend no further behind than this, stops for them this long, and not again for this long.</summary>
    [ScalesWith(Ruler.Map)]
    public float WaitReachM { get; set; } = 50f;
    public float WaitS { get; set; } = 3.5f;
    public float WaitEveryS { get; set; } = 12f;
}

public sealed class ArchetypeTuning
{
    public float CoverDriveBase { get; set; } = 0.25f;
    public float DecisionHysteresis { get; set; } = 1.0f;
    /// <summary>[guess] Intra-archetype latent spread (Gaussian sigma); tighter than legacy 0.95 so corners stay crisp.</summary>
    public float StyleSpread { get; set; } = 0.40f;
    /// <summary>Optional relative population weights keyed by archetype name (e.g. "rusher", "camper"). Null uses built-in shares.</summary>
    public Dictionary<string, float>? Shares { get; set; }
}


/// <summary>
/// The four layers of human individuality: who a player
/// is tonight (<see cref="SessionTuning"/>), what they want this match
/// (<see cref="AgendaTuning"/>), their hands on the pad (<see cref="HandsTuning"/>)
/// and split-second tells (<see cref="TellsTuning"/>). Every number is a
/// [guess] until live matches say otherwise.
/// </summary>
public sealed class IndividualityTuning
{
    /// <summary>Off reproduces the brain as it was before the individuality layers (every layer neutral).</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Who a player is comes from one profile of twelve traits (<see cref="PlayerProfile"/>), and what it is there for is a motive any
    /// game has, with a job of the kind of game's on top (V2-C). Off: some seventy traits drawn one by one, and one goal of fourteen, as before.
    /// </summary>
    public bool UnifiedProfile { get; set; } = true;
    /// <summary>
    /// A player's feelings and its mood are one thing (EmotionEngine.cs, V2-D). Off: moods and feelings each go by the same events
    /// on their own and both weigh in, as before. Without <see cref="FeelingsTuning.Enabled"/> it is as if this were off.
    /// </summary>
    public bool UnifiedEmotions { get; set; } = true;
    /// <summary>
    /// A player keeps its way of fighting, the range it fights at and its ways across the map from life to life, and one chain of rules
    /// moves its feet in a fight (ShooterModule.Footwork.cs, V2-E). Off: a way is drawn for each enemy, and five rules take turns.
    /// </summary>
    public bool StickySignatures { get; set; } = true;
    /// <summary>Newcomers play as such, those who rush finish it close up, and nobody hits well on the run (ShooterModule.Tiers.cs, V2-E). Off: skill is in the hands and the savvy only.</summary>
    public bool SkillTierHabits { get; set; } = true;
    /// <summary>How a player thinks (<see cref="PlayerProfile.Focus"/>, Duel, Tempo, Pressure) decides what it does (ShooterModule.Thinking.cs, V2-E). Off: it only shows.</summary>
    public bool CognitiveExecution { get; set; } = true;
    /// <summary>Each takes in what its screen says in its own time, and reloads by its own habit (ShooterModule.Timing.cs, V2-E). Off: everybody within the same two seconds.</summary>
    public bool DesyncedTiming { get; set; } = true;
    /// <summary>Each player goes by what it saw, heard and was told of the enemy itself (Mind/PrivateBeliefSystem.cs, V2-F). Off: by all its side knows.</summary>
    public bool PrivateBeliefs { get; set; } = true;
    /// <summary>Eight places a player remembers of the match, good and bad (Mind/EpisodicMemorySystem.cs, V2-F). Off: five bad and four good ones, that fade in minutes.</summary>
    public bool EpisodicMemory { get; set; } = true;
    /// <summary>Things of its own it takes into its head for a minute (Mind/SideQuestSystem.cs, V2-F). Off: none.</summary>
    public bool SideQuests { get; set; } = true;
    /// <summary>What a regular takes from one night to the next: places it liked, and what strong bonds do (Mind/MindSystem.Chemistry.cs, V2-F). Off: bonds as before, no places.</summary>
    public bool RosterMemory { get; set; } = true;
    public SessionTuning Session { get; set; } = new();
    public AgendaTuning Agenda { get; set; } = new();
    public HandsTuning Hands { get; set; } = new();
    public TellsTuning Tells { get; set; } = new();
    public FeelingsTuning Feelings { get; set; } = new();
    public PlansTuning Plans { get; set; } = new();
    public RoutesTuning Routes { get; set; } = new();
    public GunsTuning Guns { get; set; } = new();
    public SteadinessTuning Steadiness { get; set; } = new();
}

/// <summary>How the feet and the sights tell on the aim (ShooterModule.Steady.cs). All [guess]; angles are one standard deviation, radians.</summary>
public sealed class SteadinessTuning
{
    /// <summary>Off: the hands are as steady at a run as standing, and from the hip as through the sight.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Sights up, at a full run: with an ordinary sight, and through a scope.</summary>
    public float MoveRad { get; set; } = 0.022f;
    public float MoveScopedRad { get; set; } = 0.05f;
    /// <summary>From the hip standing still: an ordinary gun, a scoped one; and what a full run adds.</summary>
    public float HipRad { get; set; } = 0.012f;
    public float HipScopedRad { get; set; } = 0.035f;
    public float HipMoveRad { get; set; } = 0.012f;
    /// <summary>The speed of a full run, m/s, and how long the gun takes to come up, seconds.</summary>
    public float RunMS { get; set; } = 3.2f;
    public float RaiseS { get; set; } = 0.25f;
    /// <summary>From this far a shot is a long one, worth waiting for the sight; and about how far off someone is worth standing still for, metres.</summary>
    [ScalesWith(Ruler.Gun)]
    public float LongM { get; set; } = 20f;
    [ScalesWith(Ruler.Gun)]
    public float PlantM { get; set; } = 28f;
    /// <summary>What is left of its standing misjudgement of where they are, feet planted and gun up; and what a run adds back.</summary>
    public float StillBias { get; set; } = 0.45f;
    public float MoveBias { get; set; } = 0.75f;
}

/// <summary>Fixed guns that guard nothing are left alone or left again, by personality (VehicleRacingModule.Guns.cs). All [guess].</summary>
public sealed class GunsTuning
{
    /// <summary>Off: any fight within a gun's reach, seen from it or not, keeps its gunner there.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>A gun with an objective still in play this near guards it, metres.</summary>
    public float NearM { get; set; } = 100f;
    /// <summary>How long nearly everyone sits at such a gun with nothing to do, seconds; a camper up to 45 more.</summary>
    public float IdleS { get; set; } = 8f;
    /// <summary>How long an enemy met before the gun counts as work, seconds; one this near counts wherever it stands, metres.</summary>
    public float WorkS { get; set; } = 12f;
    public float CloseM { get; set; } = 40f;
    /// <summary>What is left of the wish to take such a gun with nothing before it, for one who never camps (a camper: all of it).</summary>
    public float IdleTake { get; set; } = 0.15f;
    /// <summary>A structure this near a fixed gun is that gun's post, metres; and what is left of the wish to blow up or mend a post that guards nothing.</summary>
    public float PostM { get; set; } = 15f;
    public float IdleWork { get; set; } = 0.02f;
    /// <summary>What engineers at heart, and those out to do just that, keep of it on top.</summary>
    public float IdleKeen { get; set; } = 0.3f;
}

/// <summary>Everybody's own way across the map, and the line before the objective (NavigationSystem.Routes.cs). All [guess].</summary>
public sealed class RoutesTuning
{
    /// <summary>Off: everyone going to one place takes the one shortest way, and attackers head straight for their objective.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Scales how far from the shortest way everyone strays.</summary>
    public float Stray { get; set; } = 1f;
    /// <summary>How much a teammate having lately gone that way counts against it, and how fast that is forgotten, seconds.</summary>
    public float Crowd { get; set; } = 1f;
    public float CrowdFadeS { get; set; } = 40f;
    /// <summary>The widest a walker swings off a long straight, about, metres.</summary>
    public float BendM { get; set; } = 5f;
    /// <summary>A walk longer than this is walked its own way, and within the second of its end the usual steering takes over, metres.</summary>
    [ScalesWith(Ruler.Map)]
    public float FromM { get; set; } = 45f;
    [ScalesWith(Ruler.Map)]
    public float HandOverM { get; set; } = 18f;
    /// <summary>Whether attackers fight at the valuable structures before their objective first, and from what value (0 to 1) one counts.</summary>
    public bool FirstLine { get; set; } = true;
    public float LineValue { get; set; } = 0.85f;
    /// <summary>How long, over the match, a player spends at that line at most before it goes on regardless, seconds.</summary>
    public float LineMinS { get; set; } = 60f;
    public float LineMaxS { get; set; } = 200f;
    /// <summary>How much more an attacker wants its objective while a vehicle is on its way to it.</summary>
    public float CarriedPull { get; set; } = 1.5f;
    /// <summary>How much further out than usual the restless and the bold among those holding a structure go to meet the enemy, metres.</summary>
    [ScalesWith(Ruler.Map)]
    public float SortieM { get; set; } = 16f;
}

/// <summary>What players want from a match, the plans they make for it, and how they fight (ShooterModule.Plans.cs, ShooterModule.FightStyles.cs). All [guess].</summary>
public sealed class PlansTuning
{
    /// <summary>Off: the older eight agendas, no plans, nobody walks round an objective, and one way of fighting.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Base weights of what a player wants from the match, in <c>MatchAgenda</c>'s order (used instead of the agenda's own while this is on).</summary>
    public float[] GoalWeights { get; set; } = [0.18f, 0.12f, 0.07f, 0.08f, 0.07f, 0.05f, 0.08f, 0.09f, 0.12f, 0.08f, 0.07f, 0.09f, 0.06f, 0.07f];
    /// <summary>How long a plan lasts, seconds, before the stubbornness of the player.</summary>
    public float MinS { get; set; } = 60f;
    public float MaxS { get; set; } = 150f;
    /// <summary>The most of a side away from its objectives on plans of their own at once, and what is left of the objective's pull for them.</summary>
    public float AwayShare { get; set; } = 0.32f;
    public float AwayObjective { get; set; } = 0.3f;
    /// <summary>Plans where the objective is a zone to stand in (ShooterModule.ZonePlans.cs), and how much of a side may be off the zone on one.</summary>
    public bool Zones { get; set; } = true;
    public float ZoneAwayShare { get; set; } = 0.5f;
    /// <summary>The most of an objective's defenders walking round it at once.</summary>
    public float PatrolShare { get; set; } = 0.6f;
}

/// <summary>Feelings, tastes and the walk to work (MindSystem.Feelings.cs). All [guess].</summary>
public sealed class FeelingsTuning
{
    /// <summary>Off: no feelings, no tastes, and everyone walks to an objective alike.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>A push or a fright this strong (0 to 1) moves the way it attacks and defends one step, until it fades to the second.</summary>
    public float ShiftAt { get; set; } = 0.45f;
    public float ShiftEndAt { get; set; } = 0.2f;
    /// <summary>A teammate falling this close is felt, metres.</summary>
    public float WitnessM { get; set; } = 15f;
    /// <summary>How far apart tastes in what to do, and in which objective, put two players.</summary>
    public float TasteSpread { get; set; } = 0.5f;
    public float SiteTasteSpread { get; set; } = 0.3f;
    /// <summary>Further than this from its objective a quiet walk is walked its own way, metres.</summary>
    [ScalesWith(Ruler.Map)]
    public float OwnWalkFromM { get; set; } = 35f;
    public float OwnWalkSlowest { get; set; } = 0.78f;
    /// <summary>The most a walk leans to the player's own side of the shared way, as a share of the way on.</summary>
    public float OwnWalkLean { get; set; } = 0.35f;
    /// <summary>Base chance, per glance, of a stop to look about on that walk.</summary>
    public float OwnWalkStopShare { get; set; } = 0.06f;
    /// <summary>A while off the objective on its own business: how much of a side at once, and how long, seconds.</summary>
    public float ErrandTeamShare { get; set; } = 0.14f;
    public float ErrandMinS { get; set; } = 30f;
    public float ErrandMaxS { get; set; } = 75f;
    /// <summary>Going its own way (an errand, a spot to sit, a far hunt) waits until this many others, and this share of those sent, are on its objective.</summary>
    public int CrewAtLeast { get; set; } = 4;
    public float CrewShare { get; set; } = 0.5f;
    /// <summary>A bot at least this much of a camper (0 to 1) looks for a spot to sit on its way to an objective.</summary>
    public float CamperAt { get; set; } = 0.5f;
    /// <summary>The most further out than usual a player takes its own way in, metres.</summary>
    [ScalesWith(Ruler.Map)]
    public float OwnWayInExtraM { get; set; } = 40f;
}

/// <summary>Layer 2: how a player feels tonight (SessionState.cs, MindSystem.Session.cs). All [guess].</summary>
public sealed class SessionTuning
{
    /// <summary>A player unseen this long has logged off; their next visit is a new night, minutes.</summary>
    public float IdleTimeoutMin { get; set; } = 45f;
    /// <summary>Base draw weights: Steady, LockedIn, Tired, AlreadyTilted, Distracted, Chilling.</summary>
    public float[] Weights { get; set; } = [0.40f, 0.12f, 0.08f, 0.08f, 0.12f, 0.20f];
    /// <summary>How long a night has already run when a player first shows up, at most, minutes (a returning regular may be 90 min in).</summary>
    public float MaxStartAgeMin { get; set; } = 120f;
    /// <summary>A match is about this long for the night's clock, minutes.</summary>
    public float MatchMinutes { get; set; } = 15f;
    /// <summary>After this many matches in a night, tiredness starts to creep in.</summary>
    public int FatigueOnsetMatches { get; set; } = 4;
    /// <summary>Chance per match past the onset of drifting into Tired.</summary>
    public float FatigueChancePerMatch { get; set; } = 0.22f;
    /// <summary>Chance per match of any other drift (a tilt fading, a second wind, getting distracted).</summary>
    public float DriftChance { get; set; } = 0.18f;
    /// <summary>Chance a tired player past the onset logs off at a death ("logged_off_tired"), per death.</summary>
    public float TiredLeaveChance { get; set; } = 0.04f;
    /// <summary>At most one voluntary leave a team in this long, seconds.</summary>
    public float LeaveSpacingS { get; set; } = 120f;
    /// <summary>Tired: extra reaction before noticing, seconds (drawn between the two).</summary>
    public float TiredReactionMinS { get; set; } = 0.08f;
    public float TiredReactionMaxS { get; set; } = 0.16f;
    /// <summary>Tired: the aim's judging error is this much wider.</summary>
    public float TiredAimNoiseMult { get; set; } = 1.20f;
    /// <summary>LockedIn: notices this much faster and judges the aim this much tighter.</summary>
    public float LockedInNoticeMult { get; set; } = 0.90f;
    public float LockedInAimNoiseMult { get; set; } = 0.88f;
    /// <summary>LockedIn: objective pull multiplier; Chilling: its own (lower).</summary>
    public float LockedInObjectiveMult { get; set; } = 1.15f;
    public float ChillingObjectiveMult { get; set; } = 0.85f;
    /// <summary>Chilling: roam pauses this much more often and longer.</summary>
    public float ChillingPauseMult { get; set; } = 1.30f;
    /// <summary>Distracted pause: how often at most, seconds between, and how long, seconds.</summary>
    public float DistractedEveryS { get; set; } = 75f;
    public float DistractedMinS { get; set; } = 4f;
    public float DistractedMaxS { get; set; } = 12f;
    /// <summary>Hit or shot at within this long, no distracted pause, seconds.</summary>
    public float DistractedQuietS { get; set; } = 8f;
}

/// <summary>Layer 3: what a player wants this match (MindSystem.Agendas.cs). All [guess].</summary>
public sealed class AgendaTuning
{
    /// <summary>Base weights: PlayToWin, ChallengeGrinder, LostNewbie, GrudgeHunter, BacklineDuelist, VehicleDevotee, StatProtector, JustVibing.</summary>
    public float[] Weights { get; set; } = [0.40f, 0.08f, 0.06f, 0.10f, 0.08f, 0.06f, 0.10f, 0.12f];
    /// <summary>A grudge hunter goes back for its killer for this many lives (drawn between).</summary>
    public int GrudgeLivesMin { get; set; } = 3;
    public int GrudgeLivesMax { get; set; } = 5;
    /// <summary>The score deficit (0..1 of the objective state, or kill share) that counts as trailing decisively.</summary>
    public float CollapseDeficit { get; set; } = 0.35f;
    /// <summary>The collapse only starts this far into the match, seconds.</summary>
    [ScalesWith(Ruler.Match)]
    public float CollapseAfterS { get; set; } = 480f;
    /// <summary>A tilted player on a collapsing side quits at a death with this chance ("rage_quit").</summary>
    public float CollapseQuitChance { get; set; } = 0.05f;
    /// <summary>Leader cadence: how much sooner a hyperactive leader thinks, and how much later a distracted one.</summary>
    public float HyperactiveLeadMult { get; set; } = 0.6f;
    public float DistractedLeadMult { get; set; } = 1.8f;
}

/// <summary>Layer 1 hands and map knowledge (Persona.AimHand, World.Familiarity). All [guess].</summary>
public sealed class HandsTuning
{
    /// <summary>Population shares: MeasuredTracker, LeftStickAimer, HighSensOverflicker, PanicSprayer.</summary>
    public float[] Shares { get; set; } = [0.55f, 0.15f, 0.18f, 0.12f];
    /// <summary>LeftStickAimer: look gain once within this angle of the target, and the strafe weave's share of the move stick.</summary>
    public float LeftStickNearRad { get; set; } = 0.06f;
    public float LeftStickLookGain { get; set; } = 0.6f;
    public float LeftStickWeave { get; set; } = 0.35f;
    /// <summary>HighSensOverflicker: a whip this much faster on a big turn, and the share past the target it carries.</summary>
    public float OverflickWhipMult { get; set; } = 1.25f;
    public float OverflickOvershoot { get; set; } = 0.12f;
    /// <summary>PanicSprayer: an ambush closer than this, metres, seen for under this long, seconds, sets off the panic.</summary>
    public float PanicRangeM { get; set; } = 8f;
    public float PanicFreshS { get; set; } = 0.8f;
    public float PanicAimNoiseMult { get; set; } = 1.6f;
    /// <summary>Map familiarity's lean on the persona's skill, and what a career's matches add (capped at this many).</summary>
    public float FamiliaritySkillWeight { get; set; } = 0.12f;
    public int FamiliarityMatchesCap { get; set; } = 60;
}

/// <summary>Layer 4 split-second tells (MindSystem.Tells.cs). All [guess].</summary>
public sealed class TellsTuning
{
    /// <summary>A teammate this close, closing this fast, out of nowhere startles.</summary>
    public float StartleRangeM { get; set; } = 6f;
    public float StartleClosingMS { get; set; } = 2.5f;
    /// <summary>Base chance of a startle double-take, before composure and tonight's condition.</summary>
    public float StartleChance { get; set; } = 0.35f;
    /// <summary>Where the game has friendly fire: the share of startles that let off a reflex shot, before composure [guess].</summary>
    public float StartleShotChance { get; set; } = 0.12f;
    public float StartleMinS { get; set; } = 0.15f;
    public float StartleMaxS { get; set; } = 0.24f;
    /// <summary>A quiet travel leg longer than this, seconds, gets fidgets.</summary>
    public float FidgetQuietS { get; set; } = 10f;
    /// <summary>Chance per glance refresh on a quiet leg of an aim-button tap.</summary>
    public float FidgetChance { get; set; } = 0.04f;
    /// <summary>An ally death or blast this close draws a look, metres, with this chance.</summary>
    [ScalesWith(Ruler.Map)]
    public float RubberneckRangeM { get; set; } = 40f;
    public float RubberneckChance { get; set; } = 0.45f;
    /// <summary>Chance per quiet minute in cover of a 2–3 s "checking the scoreboard" stand.</summary>
    public float ScoreboardChance { get; set; } = 0.25f;
    /// <summary>Low-composure throws scatter this much wider.</summary>
    public float ShakyThrowMult { get; set; } = 1.25f;
    /// <summary>Chance a party with a clan tag is a clan stack of 3–6 (at most one a team).</summary>
    public float ClanStackChance { get; set; } = 0.35f;
    /// <summary>A clan stack's mates count as this good a friend for rescues (a party's own seed is 0.7).</summary>
    public float ClanStackFriend { get; set; } = 0.9f;
}

/// <summary>Runtime nav barrier and dynamic obstacle routing parameters. All [guess].</summary>
public sealed class NavigationTuning
{
    public float BreachableCostM { get; set; } = 200f;
    public float BarrierReplanRadiusM { get; set; } = 25f;
    public uint UrgentDriveRerouteTicks { get; set; } = 6;
    /// <summary>Getting off a roof or any floor with no way on (ShooterModule.Stranded.cs); off plays as before 2026-12-27.</summary>
    public bool StrandedRescue { get; set; } = true;
    /// <summary>This long with no way on, and it makes for the nearest place it can get down to; this long still on the spot, and it gives up there and comes back in. Seconds.</summary>
    public float StrandedEscapeS { get; set; } = 4f;
    public float StrandedRedeployS { get; set; } = 15f;
    /// <summary>How far such a place may be, metres.</summary>
    public float StrandedReachM { get; set; } = 25f;
    /// <summary>
    /// Whoever is walking is not turned round for nothing (2026-12-28): not by its own way coming half a second late, nor by
    /// going back to the job it has just left or leaving the one it has just begun, unless that is urgent. Off: a fifth less
    /// turning round in the sandbox, nothing in full matches with real bodies (0.68 -> 0.64 and 0.70 -> 0.74 a minute).
    /// </summary>
    public bool KeepsItsWay { get; set; }
    /// <summary>Somebody walking sees a parked hull ahead and goes round it, and is not first held up against it (VehicleRacingModule.Clearing.cs, 2026-12-28).</summary>
    public bool MindsHulls { get; set; } = true;
    /// <summary>[guess] How long a job just begun is kept, and how long one just left is left alone, seconds; each player's own, 0.7 to 1.4 of it.</summary>
    public float JobKeepS { get; set; } = 10f;
    public float JobLeftS { get; set; } = 20f;
    /// <summary>[guess] What a thing to do is worth, of its full worth, when the way to it leads back the way it is coming from.</summary>
    public float TurnRoundWorth { get; set; } = 0.35f;
    /// <summary>Not pacing to and fro and not going round in circles (NavigationSystem.Circling.cs); off by default: over eight paired matches it made no fewer loops (2026-12-27).</summary>
    public bool StopCircling { get; set; }
    /// <summary>After going round in a loop it keeps to what it is on this long, and leaves that way in alone this long. Seconds.</summary>
    public float CirclingSettleS { get; set; } = 8f;
    /// <summary>A second loop within this of the last, seconds, is broken; one alone is only somebody turning round.</summary>
    public float CirclingAgainS { get; set; } = 10f;
    public float CirclingAvoidS { get; set; } = 12f;
    /// <summary>What something behind its back is worth while it walks the other way, of its full worth; and that within <see cref="TurnBackAgainS"/> of having turned back once already.</summary>
    public float TurnBackWorth { get; set; } = 0.8f;
    public float TurnBackAgainWorth { get; set; } = 0.55f;
    public float TurnBackAgainS { get; set; } = 10f;
}

/// <summary>Universal spawn choice, vote, ready, and rematch parameters. All [guess].</summary>
public sealed class LifecycleTuning
{
    public float SpawnDefaultWeight { get; set; } = 3f;
    public float SpawnVehicleDevoteeMult { get; set; } = 3.5f;
    public float SpawnContestedCautiousMult { get; set; } = 0.08f;
    public float SpawnObjectiveProximityBoost { get; set; } = 1.5f;
    public float SpawnPartyProximityBoost { get; set; } = 0.8f;
    public float SpawnSquadProximityBoost { get; set; } = 0.35f;
    public float VoteRepeatPenalty { get; set; } = 0.35f;
    public float VotePartyBoost { get; set; } = 4.5f;
    public float VoteDelayMinS { get; set; } = 1.0f;
    public float VoteDelayMaxS { get; set; } = 6.0f;
    public float ReadyDelayMinS { get; set; } = 1.0f;
    public float ReadyDelayMaxS { get; set; } = 8.0f;
    public float RematchDelayMinS { get; set; } = 1.0f;
    public float RematchDelayMaxS { get; set; } = 8.0f;
    public float RematchBaseDeclineChance { get; set; } = 0.08f;
    public float RematchTiredDeclineBonus { get; set; } = 0.55f;
    public float RematchTiltedDeclineBonus { get; set; } = 0.40f;
    public float RematchPartyFollowBoost { get; set; } = 0.45f;
}

/// <summary>Team enemy-flow picture, smart sweep, and marksman overwatch parameters. All [guess].</summary>
public sealed class FlowTuning
{
    public float CellM { get; set; } = 8f;
    public float RecentHalfLifeS { get; set; } = 45f;
    [ScalesWith(Ruler.Match)]
    public float HabitHalfLifeS { get; set; } = 240f;
    public float SeenWeight { get; set; } = 1.0f;
    public float HeardWeight { get; set; } = 0.5f;
    public float SensorWeight { get; set; } = 0.7f;
    public float DeathWeight { get; set; } = 1.0f;
    public float KillWeight { get; set; } = 0.5f;
    public float PriorWeight { get; set; } = 0.2f;
    [ScalesWith(Ruler.Map)]
    public float ObjectiveFlipDampenRadiusM { get; set; } = 65f;
    public float ObjectiveFlipDampenFactor { get; set; } = 0.15f;
    public float CacheTtlS { get; set; } = 5f;
    public float CacheZStepM { get; set; } = 3f;
    public int MaxFlowRebuildsPerTick { get; set; } = 8;
    public float RecordIntervalS { get; set; } = 5f;
    [ScalesWith(Ruler.Gun)]
    public float DefaultReachMinM { get; set; } = 60f;
    public float DefaultReachMaxM { get; set; } = 150f;
    public float MarksmanReachMult { get; set; } = 2f;
    public float MarksmanReachMaxM { get; set; } = 150f;
    public float WallClearanceM { get; set; } = 3f;
    public float GlanceSaccadeRad { get; set; } = 0.15f;
    [ScalesWith(Ruler.Map)]
    public float RearMateRadiusM { get; set; } = 25f;
    public float RearThreatWindowS { get; set; } = 10f;
    public float ChecksBehindMinS { get; set; } = 10f;
    public float ChecksBehindMaxS { get; set; } = 25f;
    public float RubberneckCooldownS { get; set; } = 6f;
    [ScalesWith(Ruler.Map)]
    public float OverwatchMinM { get; set; } = 60f;
    [ScalesWith(Ruler.Map)]
    public float OverwatchMaxM { get; set; } = 150f;
    public float OverwatchRescoreS { get; set; } = 45f;
    public float OverwatchShiftDeg { get; set; } = 60f;
    public float CrouchEyeRatio { get; set; } = 0.68f;
    public float ProneEyeRatio { get; set; } = 0.25f;
    public float CoverRayM { get; set; } = 3f;
    public int OverwatchShiftKillsMin { get; set; } = 2;
    public int OverwatchShiftKillsMax { get; set; } = 3;
    public float MountStallTimeoutS { get; set; } = 8f;
    public float MountBanS { get; set; } = 30f;
    public float MountProgressDeltaM { get; set; } = 1.5f;
}

/// <summary>Attack commitment under fire: stick plant/defuse, broadened push cues, assault advance, and planter cover. All [guess].</summary>
public sealed class CommitTuning
{
    /// <summary>A bot at work on an objective or a charge finishes it before it fights (2026-12-29); off: it lets go as the Stick* numbers below say, and a charge at once.</summary>
    public bool FinishWork { get; set; } = true;
    // Stick interact under distant fire & refusal guard
    public float StickBailRangeM { get; set; } = 12f;
    public float StickBailRangeBoldDeltaM { get; set; } = 1.5f;
    public float StickBailRangeMinM { get; set; } = 9f;
    public float StickBailRangeMaxM { get; set; } = 18f;
    public float StickRecentHitWindowS { get; set; } = 1.2f;
    public float StickBailHealth { get; set; } = 0.55f;
    [ScalesWith(Ruler.Map)]
    public float StickCoverRadiusM { get; set; } = 12f;
    public int RefuseDistinctWorkers { get; set; } = 2;
    public float RefuseWindowS { get; set; } = 60f;

    // Broadened push cues & coordinated wave entry
    [ScalesWith(Ruler.Map)]
    public float CueAreaM { get; set; } = 18f;
    [ScalesWith(Ruler.Map)]
    public float CueHearM { get; set; } = 80f;
    public float SelfThrowFollowBase { get; set; } = 0.75f;
    public float SelfThrowFollowBold { get; set; } = 0.20f;
    [ScalesWith(Ruler.Map)]
    public float KillCueSiteRadiusM { get; set; } = 20f;
    [ScalesWith(Ruler.Map)]
    public float KillCueHearM { get; set; } = 45f;
    public int WaveMinStaged { get; set; } = 3;
    [ScalesWith(Ruler.Map)]
    public float WaveStagedMinM { get; set; } = 12f;
    [ScalesWith(Ruler.Map)]
    public float WaveStagedMaxM { get; set; } = 60f;
    [ScalesWith(Ruler.Map)]
    public float WaveInsideClearM { get; set; } = 10f;
    public float WaveStallS { get; set; } = 6f;
    public float WaveCooldownS { get; set; } = 25f;
    public int WavePusherMin { get; set; } = 2;
    public int WavePusherMax { get; set; } = 4;
    /// <summary>
    /// A blast or a cloud of smoke at an objective is no use to one alone (2026-12-27: two in three went unused live). When
    /// fewer than this many of those waiting within <see cref="PushTogetherM"/> of it would go in of themselves, the most
    /// willing go with them. 0, everyone for themselves, is the default: over eight paired matches no more blasts were followed
    /// up, and the attackers did a fifth to three fifths less work at their objectives.
    /// </summary>
    public int PushTogether { get; set; }
    public int PushTogetherSmoke { get; set; }
    /// <summary>Behind a rocket as well, though it was most likely meant for a gun or a vehicle; not only behind what is thrown by hand.</summary>
    public bool PushBehindRockets { get; set; }
    [ScalesWith(Ruler.Map)]
    public float PushTogetherM { get; set; } = 45f;
    [ScalesWith(Ruler.Map)]
    public float SmokeSurgeRadiusM { get; set; } = 25f;
    [ScalesWith(Ruler.Map)]
    public float SmokeSurgeBehindM { get; set; } = 10f;
    public float PushMinS { get; set; } = 6f;
    public float PushMaxS { get; set; } = 14f;
    public float PushSpeedMps { get; set; } = 3.5f;
    public float PushPadS { get; set; } = 3f;
    public float PushBreakOffHealth { get; set; } = 0.30f;
    public float PushSprintStopM { get; set; } = 4f;

    // Assault advance, cover-the-planter & low-Skill support rail
    [ScalesWith(Ruler.Map)]
    public float AssaultEngageRadiusM { get; set; } = 45f;
    public float AssaultAdvanceBias { get; set; } = 1.25f;
    [ScalesWith(Ruler.Map)]
    public float AssaultBypassSiteDistM { get; set; } = 15f;
    [ScalesWith(Ruler.Map)]
    public float AssaultBypassSideDistM { get; set; } = 20f;
    [ScalesWith(Ruler.Map)]
    public float CoverPlanterRangeM { get; set; } = 15f;
    public int CoverPlanterMax { get; set; } = 2;
    public float CoverPlanterInnerM { get; set; } = 4f;
    public float CoverPlanterOuterM { get; set; } = 9f;
    public float LowSkillSitePullBonus { get; set; } = 0.25f;
    public float LowSkillPushBonus { get; set; } = 0.15f;
}

/// <summary>
/// Vertical and non-walk traversal: route
/// costs of the typed navigation areas, canopy landing-zone choice, ladder
/// queueing and bail-out, vaulting, swimming. All [guess].
/// </summary>
public sealed class TraversalTuning
{
    // Route costs: a route's length through an area is multiplied by its cost (NavMap.*Area).
    public float DropCost { get; set; } = 1.2f;
    public float JumpCost { get; set; } = 1.6f;
    public float VaultCost { get; set; } = 1.4f;
    public float LadderCost { get; set; } = 2.4f;
    public float SwimCost { get; set; } = 3.2f;
    /// <summary>Off: no route uses a ladder (a map's ladders are left to people).</summary>
    public bool AllowLadders { get; set; } = true;
    /// <summary>Off: no route swims.</summary>
    public bool AllowSwimming { get; set; } = true;

    // Canopy (RunParachute).
    /// <summary>Glide over descent when the game gives neither speed: the landing footprint's radius is this times the height above the floor.</summary>
    public float FallbackGlideRatio { get; set; } = 1.15f;
    /// <summary>Descent rate assumed when the game gives none and the body reports no fall speed, m/s.</summary>
    public float FallbackDescentMS { get; set; } = 5.5f;
    /// <summary>How often a chosen landing zone is looked at again (0.5 Hz), and how much worse its score must get to be dropped for a new one.</summary>
    public float LzReviewS { get; set; } = 2f;
    public float LzCompromisedDrop { get; set; } = 1.5f;
    /// <summary>How far from the objective a rusher or breacher, a marksman or overwatch, and anyone else likes to land, m (min, max).</summary>
    [ScalesWith(Ruler.Map)]
    public float RusherLandMinM { get; set; } = 15f;
    [ScalesWith(Ruler.Map)]
    public float RusherLandMaxM { get; set; } = 30f;
    [ScalesWith(Ruler.Map)]
    public float MarksmanLandMinM { get; set; } = 45f;
    [ScalesWith(Ruler.Map)]
    public float MarksmanLandMaxM { get; set; } = 80f;
    [ScalesWith(Ruler.Map)]
    public float DefaultLandMinM { get; set; } = 20f;
    [ScalesWith(Ruler.Map)]
    public float DefaultLandMaxM { get; set; } = 45f;
    /// <summary>Hard cover within this of a landing zone counts for it, m.</summary>
    public float LzCoverRadiusM { get; set; } = 8f;
    /// <summary>Score weights: the team's enemy-flow heat there, each known enemy that sees it, cover beside it, the role's distance, a support's mates near, steering effort per metre.</summary>
    public float LzHeatWeight { get; set; } = 3f;
    public float LzSeenWeight { get; set; } = 2.5f;
    public float LzCoverBonus { get; set; } = 1.5f;
    public float LzRoleWeight { get; set; } = 1f;
    public float LzMatesWeight { get; set; } = 1f;
    public float LzSteerCostPerM { get; set; } = 0.01f;
    /// <summary>Known enemies further than this from a landing zone do not count against it, m.</summary>
    [ScalesWith(Ruler.Map)]
    public float LzEnemyRangeM { get; set; } = 120f;
    /// <summary>In the last seconds before touchdown it turns to where the enemy is likely to be.</summary>
    public float LandReadyS { get; set; } = 2f;

    // Ladders (RunLadder).
    /// <summary>Climbers on one ladder going one way at once, and the vertical gap a second keeps from the first, m.</summary>
    public int LadderMaxClimbers { get; set; } = 2;
    public float LadderSpacingM { get; set; } = 2.2f;
    /// <summary>How long a bot waits at a busy ladder before giving it up, s; and how long it stays off it then.</summary>
    public float LadderWaitMaxS { get; set; } = 4f;
    public float LadderAvoidS { get; set; } = 20f;
    /// <summary>How near its foot a busy ladder is queued for, m.</summary>
    public float LadderQueueM { get; set; } = 2.5f;
    /// <summary>Hit on a ladder this near its foot, or below this share of health, it lets go and seeks cover.</summary>
    public float LadderBailNearFootM { get; set; } = 2.5f;
    public float LadderBailHealth { get; set; } = 0.45f;
    /// <summary>How long after letting go it keeps off ladders, s.</summary>
    public float LadderBailCooldownS { get; set; } = 6f;
    /// <summary>Climb speed assumed when the game gives none, m/s.</summary>
    public float FallbackClimbMS { get; set; } = 2.2f;

    // Vaulting (ConsiderVault).
    /// <summary>A vault is taken from this near its start, facing within this of its way across.</summary>
    public float VaultReachM { get; set; } = 1.3f;
    public float VaultFacingDeg { get; set; } = 35f;
    /// <summary>The least time between two vault presses, and how long after one the aim and prone stay off, s.</summary>
    public float VaultCooldownS { get; set; } = 1.5f;
    public float VaultBusyS { get; set; } = 0.9f;
    /// <summary>A cautious bot holds behind low cover whose far side has at least this much enemy-flow heat, up to this long, before it goes over.</summary>
    public float VaultHotHeat { get; set; } = 0.6f;
    public float VaultHesitateMaxS { get; set; } = 3f;

    // Swimming (RunSwim).
    /// <summary>Hit within this long, a swimmer makes for the nearest shore it can reach within this far, m.</summary>
    public float SwimUnderFireS { get; set; } = 3f;
    public float SwimShoreSearchM { get; set; } = 25f;
    /// <summary>Swim speed assumed when the game gives none, m/s.</summary>
    public float FallbackSwimMS { get; set; } = 2.4f;

    /// <summary>How often the traversal block (20) is written to a recording, s.</summary>
    public float RecordIntervalS { get; set; } = 1f;
}

/// <summary>
/// Soft concealment and foliage occlusion: optical transmittance thresholds,
/// posture sample heights, close/muzzle/sprint/callout breakthroughs, bush suppression, and
/// tactical foliage preference. All [guess].
/// </summary>
public sealed class ConcealmentTuning
{
    public float OpaqueThreshold { get; set; } = 0.15f;
    public float CloseRevealM { get; set; } = 4.5f;
    public float MuzzleRevealS { get; set; } = 1.4f;
    public float MuzzleMinTransmittance { get; set; } = 0.65f;
    public float MoveSpeedMps { get; set; } = 2.2f;
    public float MoveOpticalScale { get; set; } = 0.55f;
    public float SpottedMinTransmittance { get; set; } = 0.30f;
    public float SpottedWindowS { get; set; } = 8.0f;
    public float PartialClampMin { get; set; } = 0.20f;
    public float ProneChestHeight { get; set; } = 0.35f;
    public float CrouchChestHeight { get; set; } = 0.85f;
    public float CrouchHeadHeight { get; set; } = 1.05f;
    [ScalesWith(Ruler.Gun)]
    public float BushSuppressRangeM { get; set; } = 45f;
    public float BushSuppressMinS { get; set; } = 1.5f;
    public float BushSuppressMaxS { get; set; } = 3.0f;
    public float BushSuppressScatterDeg { get; set; } = 3.5f;
    public float BushSuppressMinAggression { get; set; } = 0.40f;
    public float ConcealmentBonus { get; set; } = 0.45f;
    public float OutwardMinTransmittance { get; set; } = 0.45f;
    public float OutwardProbeM { get; set; } = 20f;
}

/// <summary>
/// Non-verbal tactical callouts and pings: outbound anti-spam cooldowns and triggers,
/// inbound responder caps, reaction delays, human priority weighting, pickup pauses, and relation boosts. All [guess].
/// </summary>
public sealed class CalloutTuning
{
    public float CooldownMinS { get; set; } = 8f;
    public float CooldownMaxS { get; set; } = 16f;
    public float SpotDedupS { get; set; } = 10f;
    [ScalesWith(Ruler.Map)]
    public float BubbleRadiusM { get; set; } = 35f;
    public float BubbleIntervalS { get; set; } = 4f;
    public float SpotAwarenessMin { get; set; } = 0.75f;
    [ScalesWith(Ruler.Gun)]
    public float SpotSniperMinM { get; set; } = 40f;
    [ScalesWith(Ruler.Map)]
    public float SpotFlankMinM { get; set; } = 20f;
    public float SpotPointBlankM { get; set; } = 10f;
    public float NeedHealBelow { get; set; } = 0.45f;
    [ScalesWith(Ruler.Map)]
    public float NeedHealRangeM { get; set; } = 30f;
    public float NeedReviveDelayMinS { get; set; } = 1.2f;
    public float NeedReviveDelayMaxS { get; set; } = 3.0f;
    [ScalesWith(Ruler.Map)]
    public float NeedReviveRangeM { get; set; } = 45f;
    public float NeedRepairVehicleBelow { get; set; } = 0.65f;
    [ScalesWith(Ruler.Map)]
    public float NeedRepairRangeM { get; set; } = 40f;
    [ScalesWith(Ruler.Map)]
    public float NeedAmmoRangeM { get; set; } = 25f;
    [ScalesWith(Ruler.Map)]
    public float NeedPickupObjectiveMinM { get; set; } = 70f;
    [ScalesWith(Ruler.Map)]
    public float NeedPickupTransportRangeM { get; set; } = 40f;
    public float ThanksDelayMinS { get; set; } = 0.6f;
    public float ThanksDelayMaxS { get; set; } = 1.6f;
    public float ThanksHealDelta { get; set; } = 0.20f;
    public float ThanksChanceHuman { get; set; } = 0.85f;
    public float ThanksChanceBot { get; set; } = 0.60f;

    public float HumanPriority { get; set; } = 1.6f;
    public float ReactionDelayMinS { get; set; } = 0.35f;
    public float ReactionDelayMaxS { get; set; } = 1.1f;
    public int MaxRequestResponders { get; set; } = 2;
    public int MaxMarkResponders { get; set; } = 3;
    public float SpotTtlS { get; set; } = 10f;
    [ScalesWith(Ruler.Map)]
    public float SpotGlanceRangeM { get; set; } = 65f;
    public float SpotGlanceDurationS { get; set; } = 1.8f;
    public float SpotFlowWeight { get; set; } = 2.4f;
    public float SpotRelocateToleranceM { get; set; } = 8f;
    public float SpotNoticeMult { get; set; } = 0.55f;
    [ScalesWith(Ruler.Map)]
    public float HealReviveRangeM { get; set; } = 50f;
    public float HealReviveTtlS { get; set; } = 14f;
    public float AssistBoost { get; set; } = 2.6f;
    public float AssistOverflowDampen { get; set; } = 0.12f;
    [ScalesWith(Ruler.Map)]
    public float RepairRangeM { get; set; } = 45f;
    public float RepairTtlS { get; set; } = 16f;
    public float RepairBoost { get; set; } = 2.8f;
    public float RepairOverflowDampen { get; set; } = 0.18f;
    [ScalesWith(Ruler.Map)]
    public float PickupRangeM { get; set; } = 55f;
    public float PickupPauseMinS { get; set; } = 4.5f;
    public float PickupPauseMaxS { get; set; } = 7.0f;
    public float PickupAbortDamage { get; set; } = 25f;
    public float PickupAbortHealthBelow { get; set; } = 0.45f;
    [ScalesWith(Ruler.Map)]
    public float AmmoRangeM { get; set; } = 35f;
    public float AmmoTtlS { get; set; } = 14f;
    [ScalesWith(Ruler.Map)]
    public float MarkRangeM { get; set; } = 65f;
    public float MarkTtlMinS { get; set; } = 15f;
    public float MarkTtlMaxS { get; set; } = 25f;
    public float MarkScoreBoost { get; set; } = 1.15f;
    public float ThanksFriend { get; set; } = 0.08f;
    public float ThanksRespect { get; set; } = 0.05f;
    public float AnswerFriend { get; set; } = 0.10f;
    public float AnswerRespect { get; set; } = 0.04f;
    public float ThanksNodChance { get; set; } = 0.45f;
}
