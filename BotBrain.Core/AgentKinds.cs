using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>How much effort an agent gets (spec section 8).</summary>
public enum Tier : byte
{
    Full,
    Reduced,
}

internal enum Goal : byte
{
    None,
    Engage,
    Investigate,
    GoZone,
    Hold,
    /// <summary>Nothing to capture: head for places where a fight is likely.</summary>
    Roam,
    /// <summary>Going after an enemy believed to be at a place: the one who killed it, or gunfire it heard.</summary>
    Hunt,
    /// <summary>Going to, or waiting at, a spot with a long view (see ShooterModule.Camping.cs).</summary>
    Camp,
    /// <summary>Playing an objective it stands at or works (see ShooterModule.Objectives.cs): attacking, defending, guarding a teammate at work.</summary>
    Objective,
    /// <summary>Pinned down by fire it cannot answer: out of the shooter's line of sight until it settles (see ShooterModule.Suppression.cs).</summary>
    Cover,
    /// <summary>Going to a downed or hurt teammate to revive or heal them with its gear (ShooterModule.Gear.cs).</summary>
    Assist,
    /// <summary>Going to, or repairing, one of its team's broken structures (ShooterModule.Gear.cs).</summary>
    Repair,
    /// <summary>Going to a vehicle or a fixed gun to get on it (VehicleRacingModule.Guns.cs).</summary>
    Mount,
    /// <summary>At a gun with nothing to shoot: watching its arc (a fight from the gun is Engage).</summary>
    Gun,
    /// <summary>In a seat with no gun: riding, or about to get out.</summary>
    Ride,
    /// <summary>At the wheel: waiting for passengers, driving to a spot short of the team's objective, or parked (VehicleRacingModule.Driving.cs).</summary>
    Drive,
    /// <summary>Going to an enemy structure to set a charge on it, or to its own armed one to pull the charge (ShooterModule.Armour.cs).</summary>
    Charge,
    /// <summary>Holding one of its side's structures: the front line, or another worth keeping (ShooterModule.Front.cs).</summary>
    Guard,
    /// <summary>Going to, or standing at, a resupply point to refill its ammunition (ShooterModule.Supply.cs).</summary>
    Resupply,
    /// <summary>Busy with a thing carried on foot: fetching it, bringing it home, going with or after whoever has it (ShooterModule.HandCarry.cs).</summary>
    Carry,
}

/// <summary>Where a driver is in its drive (VehicleRacingModule.Driving.cs).</summary>
internal enum DrivePhase : byte
{
    /// <summary>Not planned yet.</summary>
    None,
    /// <summary>Waiting a moment for passengers to climb in.</summary>
    Boarding,
    Going,
    /// <summary>Stopped where it meant to, or given up on the way.</summary>
    Parked,
    /// <summary>Backing out of a place too narrow for two (VehicleRacingModule.Clearing.cs).</summary>
    Backing,
}

/// <summary>What a player is in the match for (see ShooterModule.Objectives.cs).</summary>
internal enum Role : byte
{
    /// <summary>Not given one yet: the match has no objectives to play.</summary>
    None,
    /// <summary>Plays for kills and ignores the objectives.</summary>
    Seeker,
    /// <summary>Keeps the team's objectives.</summary>
    Defender,
    /// <summary>Takes the other side's objectives.</summary>
    Attacker,
}

/// <summary>Why an agent is hunting.</summary>
internal enum HuntReason : byte
{
    None,
    /// <summary>Back to where it was killed from.</summary>
    Revenge,
    /// <summary>Toward gunfire heard in the distance.</summary>
    Gunfire,
    /// <summary>After the killer of a party mate (SocialGroupSystem.cs).</summary>
    Avenge,
    /// <summary>Into launcher reach of an enemy vehicle its team has seen (ShooterModule.Armour.cs).</summary>
    Vehicle,
    /// <summary>To one of its side's objectives the enemy is taking: where the action is (ShooterModule.Pushes.cs).</summary>
    Flock,
    /// <summary>Its side is winning: right up to the losing side's spawn edge (ShooterModule.Pushes.cs).</summary>
    SpawnPress,
    /// <summary>Where its own plan takes it next (ShooterModule.Plans.cs).</summary>
    Plan,
    /// <summary>After the friend it goes about with (ShooterModule.Company.cs).</summary>
    Company,
    /// <summary>To the next place of a side-quest (ShooterModule.SideQuests.cs).</summary>
    SideQuest,
}

/// <summary>
/// Which of a defence's three standing bands a defender's post is drawn in
/// 2026-11-24: on the objective (a few
/// metres of it), just off it covering a way in, or forward on the
/// attackers' approaches. Replaces CloseCap/CloseSoft.
/// </summary>
internal enum PostBand : byte
{
    None,
    /// <summary>On the objective's ground, around the stand spot.</summary>
    On,
    /// <summary>Just off it, facing a way in.</summary>
    Off,
    /// <summary>Out toward the attackers' approaches.</summary>
    Forward,
}

/// <summary>
/// Which of the three attackers' manners a persona plays (
/// 2026-11-24): the mix the 2010 crowd was — a few
/// rushing the same way in again and again, some holding out and picking,
/// most fighting their way in.
/// </summary>
internal enum AttackManner : byte
{
    /// <summary>High Rush and bold: the route it knows is the point.</summary>
    Rush,
    /// <summary>Fights its way in as now, from a nearer way in.</summary>
    Middle,
    /// <summary>Overwatch and the timid slayers: holds out and picks.</summary>
    HangBack,
}

internal enum TrackState : byte
{
    Free,
    /// <summary>In view but not yet registered: the reaction time is running.</summary>
    Noticing,
    Visible,
    /// <summary>Remembered at its last known position.</summary>
    Lost,
}

/// <summary>What an agent believes about one other player.</summary>
internal struct Track
{
    public TrackState State;
    public uint Entity;
    public Vector2 Position, Velocity;
    /// <summary>Height of the ground they stand on.</summary>
    public float Height;
    /// <summary>How fast they were going up (+) or down, m/s, and whether they fall as things do (in the air, not on a ladder or a canopy).</summary>
    public float Rise;
    public bool Falls;
    public double SeenAt;
    /// <summary>
    /// While Noticing: continuous 0..1 detection progress updated each perception
    /// beat, per-sighting reaction jitter factor, and whether this is a
    /// re-acquisition from TrackState.Lost.
    /// </summary>
    public float Awareness, NoticeFactor, BestDifficulty;
    public bool Reacquiring;
    /// <summary>When the current unbroken stretch of being Visible began; firing waits on this.</summary>
    public double VisibleSince;
    public float Distance;
    public bool Touched;
    /// <summary>Lost behind opaque soft concealment while solid LOS stayed clear.</summary>
    public bool ConcealedLost;
}

/// <summary>What a skill wants the hands to do. The motor model decides how.</summary>
internal struct Intent
{
    public bool HasLook;
    public Vector3 LookPoint;
    /// <summary>How fast the look point is sweeping across the view, rad/s, for anticipation.</summary>
    public float LookYawRate;
    /// <summary>The same up and down, rad/s.</summary>
    public float LookPitchRate;
    public Vector2 Move;
    public float Speed;
    public bool Fire, Sprint, Reload, Interact, UseItem;
    public bool Aim, Crouch, Prone, Jump, Melee, SwapWeapon;
    /// <summary>Traversal presses: over low cover, onto a ladder.</summary>
    public bool Vault, Climb;
    /// <summary>The buttons of the game's special moves pressed this tick (NavigationSystem.Moves.cs), as they go on the wire.</summary>
    public uint Special;
}
