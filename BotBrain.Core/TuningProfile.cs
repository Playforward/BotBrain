using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BotBrain.Core;

/// <summary>
/// Externalized behavior tuning profile (M6), serializable as snake_case JSON
/// with optional per-title overrides under <c>titles.&lt;manifest.title&gt;</c>.
/// Defaults reproduce the Phase 1 behavior identically.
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
    /// <summary>The 4-layer individuality work order (2026-12-10): sessions, agendas, hands, startles.</summary>
    public IndividualityTuning Individuality { get; set; } = new();
    /// <summary>Runtime dynamic nav barriers and obstacles (WO-2026-12-14). All [guess].</summary>
    public NavigationTuning Navigation { get; set; } = new();
    /// <summary>Full human match-lifecycle choices and phase transitions (WO-2026-12-14). All [guess].</summary>
    public LifecycleTuning Lifecycle { get; set; } = new();
    /// <summary>Team enemy-flow awareness, smart gaze sweep, and marksman overwatch (WO-2026-12-15). All [guess].</summary>
    public FlowTuning Flow { get; set; } = new();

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

        if (!string.IsNullOrWhiteSpace(title) && titlesObj is not null)
        {
            string? titleKey = FindKey(titlesObj, title);
            if (titleKey is not null && titlesObj[titleKey] is JsonObject overrideObj)
                MergeObjects(rootObj, overrideObj);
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
        profile.Navigation ??= new NavigationTuning();
        profile.Lifecycle ??= new LifecycleTuning();
        profile.Flow ??= new FlowTuning();
        profile.Titles = null;
        return profile;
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

    private static void MergeObjects(JsonObject target, JsonObject overlay)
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
}

public sealed class CombatTuning
{
    public float SuppressionPerShot { get; set; } = 4f;
    public float SuppressionDrain { get; set; } = 2f;
    public float SuppressionMax { get; set; } = 10f;
    public float SuppressionPinned { get; set; } = 4f;
    public float SuppressionRecovered { get; set; } = 1f;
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
    public float FrontDepth { get; set; } = 40f;
    public float FrontMinValue { get; set; } = 0.5f;
    public float GuardMinValue { get; set; } = 0.3f;
    public float HoldInner { get; set; } = 3f;
    public float HoldOuter { get; set; } = 12f;
    public float HolderDefuse { get; set; } = 3f;
}

public sealed class GearTuning
{
    public double JobMemoryS { get; set; } = 12.0;
    public float DownedKnownM { get; set; } = 40f;
    public float SquadDownedKnownM { get; set; } = 70f;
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
    /// Chance a player grinding a challenge tonight (World.Agendas.cs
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
}

public sealed class SocialTuning
{
    public float PartyStartChance { get; set; } = 0.18f;
    public float LoneWolfObedience { get; set; } = 0.45f;
    public float LoneWolfSpace { get; set; } = 2.6f;
    public float EntityEvictSeconds { get; set; } = 5f;
    public double EntityEvictInterval { get; set; } = 1.0;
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
/// The 4-layer human individuality work order (WO-2026-12-10): who a player
/// is tonight (<see cref="SessionTuning"/>), what they want this match
/// (<see cref="AgendaTuning"/>), their hands on the pad (<see cref="HandsTuning"/>)
/// and split-second tells (<see cref="TellsTuning"/>). Every number is a
/// [guess] until live matches say otherwise (Rule 7).
/// </summary>
public sealed class IndividualityTuning
{
    /// <summary>Off reproduces the brain as it was before the work order (every layer neutral).</summary>
    public bool Enabled { get; set; } = true;
    public SessionTuning Session { get; set; } = new();
    public AgendaTuning Agenda { get; set; } = new();
    public HandsTuning Hands { get; set; } = new();
    public TellsTuning Tells { get; set; } = new();
}

/// <summary>Layer 2: how a player feels tonight (SessionState.cs, World.Session.cs). All [guess].</summary>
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

/// <summary>Layer 3: what a player wants this match (World.Agendas.cs). All [guess].</summary>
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

/// <summary>Layer 4 split-second tells (World.Tells.cs). All [guess].</summary>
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

/// <summary>Team enemy-flow picture, smart sweep, and marksman overwatch parameters (WO-2026-12-15). All [guess].</summary>
public sealed class FlowTuning
{
    public float CellM { get; set; } = 8f;
    public float RecentHalfLifeS { get; set; } = 45f;
    public float HabitHalfLifeS { get; set; } = 240f;
    public float SeenWeight { get; set; } = 1.0f;
    public float HeardWeight { get; set; } = 0.5f;
    public float SensorWeight { get; set; } = 0.7f;
    public float DeathWeight { get; set; } = 1.0f;
    public float KillWeight { get; set; } = 0.5f;
    public float PriorWeight { get; set; } = 0.2f;
    public float ObjectiveFlipDampenRadiusM { get; set; } = 65f;
    public float ObjectiveFlipDampenFactor { get; set; } = 0.15f;
    public float CacheTtlS { get; set; } = 5f;
    public float CacheZStepM { get; set; } = 3f;
    public int MaxFlowRebuildsPerTick { get; set; } = 8;
    public float RecordIntervalS { get; set; } = 5f;
    public float DefaultReachMinM { get; set; } = 60f;
    public float DefaultReachMaxM { get; set; } = 150f;
    public float MarksmanReachMult { get; set; } = 2f;
    public float MarksmanReachMaxM { get; set; } = 150f;
    public float WallClearanceM { get; set; } = 3f;
    public float GlanceSaccadeRad { get; set; } = 0.15f;
    public float RearMateRadiusM { get; set; } = 25f;
    public float RearThreatWindowS { get; set; } = 10f;
    public float ChecksBehindMinS { get; set; } = 10f;
    public float ChecksBehindMaxS { get; set; } = 25f;
    public float RubberneckCooldownS { get; set; } = 6f;
    public float OverwatchMinM { get; set; } = 60f;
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
