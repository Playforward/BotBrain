using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// The cast lean of, a small axis on
/// top of the six styles: the patient Holder, the committed Rusher and the
/// ratio-protecting Stat-padder, with most bots Regular. It is a lean, not a
/// cage — a Rusher can be an anchor's style, and the role/kit still speak.
/// </summary>
public enum CastKind : byte
{
    Regular,
    /// <summary>Long life by never taking a bad fight: a post, a lane, early cover, mines on the way in.</summary>
    Holder,
    /// <summary>Commits every life and dies for it: the drive is the point.</summary>
    Rusher,
    /// <summary>Plays the ratio: hangs back, covers the objective from outside, will not push.</summary>
    StatPadder,
}

/// <summary>
/// How a player's thumbs work the pad (individuality, layer 1):
/// drawn from the persona's own keyed hash (<see cref="Persona.AimHandOf"/>),
/// so no older trait moves. Shares are a [guess] (HandsTuning.Shares).
/// </summary>
public enum AimHandStyle : byte
{
    /// <summary>Steady thumb, classic console burst control: the brain's aim as it always was.</summary>
    MeasuredTracker,
    /// <summary>Lets the right stick go soft near the target and drags the crosshair across with strafing.</summary>
    LeftStickAimer,
    /// <summary>High sensitivity: a fast whip that carries past the target and comes back.</summary>
    HighSensOverflicker,
    /// <summary>Fine when calm; ambushed up close, holds the trigger down and sprays.</summary>
    PanicSprayer,
}

/// <summary>
/// Play-Personas: 10 sharp behavioral corners replacing the old gray Gaussian styles.
/// </summary>
public enum PlayArchetype : byte
{
    Rusher,
    Duelist,
    Camper,
    Flanker,
    Medic,
    Breacher,
    Gearhead,
    Menace,
    Casual,
    Wildcard,
}

/// <summary>What a player wants out of this match (individuality, layer 3).</summary>
public enum MatchAgenda : byte
{
    /// <summary>Plays the objective and the role: the default.</summary>
    PlayToWin,
    /// <summary>Grinding a self-set challenge (<see cref="GrindFocus"/>), even at some risk.</summary>
    ChallengeGrinder,
    /// <summary>New and lost: sticks to the crowd, keeps off side ways, hesitates at objectives.</summary>
    LostNewbie,
    /// <summary>Killed from cover or the side, goes back for that killer for several lives.</summary>
    GrudgeHunter,
    /// <summary>Holds a long lane and duels whoever holds the other end of it.</summary>
    BacklineDuelist,
    /// <summary>Lives in vehicles: takes them, keeps them, ferries people.</summary>
    VehicleDevotee,
    /// <summary>Protects the ratio: backs off early, never solo-plants.</summary>
    StatProtector,
    /// <summary>Hanging out: skirmishes, goofy flanks, ignores orders.</summary>
    JustVibing,
    /// <summary>Wants to top the board: goes where the fighting is.</summary>
    TopScorer,
    /// <summary>Plays to win and thinks about it: takes objectives properly, one after another, and hears orders.</summary>
    Strategist,
    /// <summary>Lives up by the enemy's spawn.</summary>
    Raider,
    /// <summary>Keeps round its objective and runs down whoever comes sniffing.</summary>
    Watchdog,
    /// <summary>Mends whatever its side has lost.</summary>
    Fixer,
    /// <summary>Goes about with one teammate.</summary>
    Sidekick,
}

/// <summary>A challenge grinder's self-set focus.</summary>
public enum GrindFocus : byte
{
    None,
    Medic,
    Repair,
    Explosives,
    /// <summary>Kills with one kind of weapon (<see cref="Agent.WantState.GrindTag"/>: sidearm, sniper, melee …).</summary>
    Weapon,
    Headshots,
    LongRange,
    Vehicles,
    Turrets,
    /// <summary>Planting or defusing charges.</summary>
    Objective,
    /// <summary>Kills or assists of any kind.</summary>
    Fighting,
}

/// <summary>How a bot on a side losing late reacts (the scoreboard collapse).</summary>
public enum CollapseResponse : byte
{
    None,
    /// <summary>Veterans who play to win: one last hard push.</summary>
    DesperatePush,
    /// <summary>Ratio protectors: back to safe cover near spawn.</summary>
    PullBack,
    /// <summary>The bored and the wild: grenades and close-quarters chaos.</summary>
    Chaos,
}

/// <summary>What a player is set on for the next minute or two, on the way to what it wants from the match.</summary>
public enum PlanKind : byte
{
    None,
    /// <summary>Take (or stop them taking) the objective it plays, and stay with it until it is done.</summary>
    Take,
    /// <summary>Keep moving round its objective, looking for whoever is sniffing about.</summary>
    Patrol,
    /// <summary>Get one particular player: usually whoever keeps killing it.</summary>
    HuntPlayer,
    /// <summary>Fight up by the enemy's spawn.</summary>
    Raid,
    /// <summary>Wherever the fighting is.</summary>
    Prowl,
    /// <summary>Mend what its side has lost.</summary>
    Fix,
    /// <summary>Blow up something of theirs.</summary>
    Wreck,
    /// <summary>Go where one teammate goes.</summary>
    StickWith,
    /// <summary>Find a good spot and sit in it.</summary>
    HoldSpot,
    /// <summary>Have a look round.</summary>
    Wander,
    /// <summary>In a match won by kills: hold the busy part of the map, moving about in it (ShooterModule.Race.cs).</summary>
    HoldArea,
    /// <summary>Catch them on their way back from their spawn (ShooterModule.Race.cs).</summary>
    CutOff,
}

/// <summary>
/// What a player is there for, in any game (V2-C): the eight that make sense in a shooter, a race, a lane game or a course. What it does
/// about it is the kind of game's to say (<see cref="JobLean"/>).
/// </summary>
public enum MatchMotivation : byte { PlayToWin, TopScorer, ChallengeGrinder, GrudgeHunter, StatProtector, LostNewbie, Sidekick, JustVibing }

/// <summary>What it takes in when there is a lot going on: the one thing before it, or everything a little.</summary>
public enum FocusStyle : byte { TunnelVision, Balanced, Scanner }

/// <summary>How it goes about a duel: has to win it, or leaves when that is wiser.</summary>
public enum DuelMentality : byte { EgoDuelist, Balanced, Pragmatist }

/// <summary>When it goes in: ahead of the others, or once they have drawn the fire.</summary>
public enum PushTempo : byte { EntryFragger, Balanced, Baiter }

/// <summary>What being under pressure does to it.</summary>
public enum PressureResponse : byte { Impulsive, Balanced, Deliberate }

/// <summary>What it does with ammunition, cooldowns and the like.</summary>
public enum ResourceHabit : byte { Compulsive, Normal, Forgetful }

/// <summary>What it is among its friends right now.</summary>
public enum PartyRole : byte
{
    /// <summary>Not in a party.</summary>
    Solo,
    /// <summary>In one, and going its own way or being followed.</summary>
    Member,
    /// <summary>In one, and going along with one of them.</summary>
    Follower,
    /// <summary>At the fight with its friends (V2-D): goes in first.</summary>
    Point,
    /// <summary>At the fight with its friends: goes round.</summary>
    Flanker,
    /// <summary>At the fight with its friends: covers from further back.</summary>
    Overwatch,
    /// <summary>At the fight with its friends: stays by whoever leads.</summary>
    Support,
}

/// <summary>What its side has asked of it. Nobody asks yet (a later order).</summary>
public readonly record struct TeamAssignment(int GoalId, Vector3 At, float Weight);

/// <summary>Something of its own it has set itself to. Nothing does yet (a later order).</summary>
public readonly record struct SideQuestView(string Kind, Vector3? At, float Drive);

/// <summary>What a player may take into its head on the side (Mind/SideQuestSystem.cs).</summary>
internal enum SideQuestKind : byte
{
    None,
    /// <summary>Killed twice by the same player: wide round to their side, the last of it slowly, and wait for them there.</summary>
    SneakyRevenge,
    /// <summary>A vehicle standing empty on a long walk: a ride.</summary>
    JoyrideImpulse,
    /// <summary>The back of somebody who has not seen it: nearer, without a shot, until it cannot miss.</summary>
    OpportunisticBackstab,
    /// <summary>Killed twice at its own spawn: into a corner by it, and wait for them to do it again.</summary>
    CornerAmbush,
}

internal enum SideQuestStage : byte { Setup, Execute, Complete, Abandon }
