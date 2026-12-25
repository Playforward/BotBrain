using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>One bot: who it is, its body as the game last said, and what each part of the brain keeps about it.</summary>
internal sealed class Agent(int slot, byte team, Persona persona)
{
    public readonly int Slot = slot;
    public readonly byte Team = team;
    public readonly Persona P = persona;
    /// <summary>Ladders, vaults, swimming and the canopy (NavigationSystem.Traversal.cs).</summary>
    public readonly TraversalMind Traversal = new();
    /// <summary>The game's special moves (NavigationSystem.Moves.cs).</summary>
    public readonly MoveMind Moves = new();
    public Rng PersonaRng = new(persona.Seed ^ 0x5157A1E5UL);
    public Rng SimRng = new(persona.Seed ^ 0xA5A5A5A5UL);
    /// <summary>What it is like beyond the persona's own traits (Character.cs).</summary>
    public Character Char;

    /// <summary>The mind it is one of; set where it is seated.</summary>
    internal MindSystem Self = null!;
    /// <summary>What a kind of game reads of its mind, and of its hands: all it does (V2-B).</summary>
    internal MindFrame Mind => new(this);
    internal PlayerHands Hands => new(this);

    public AimPostureState Posture = new();
    public DrawCounts Draws = new();
    public TonightState Tonight = new();
    public WantState Wants = new();
    public FeltState Felt = new();
    public PlanState Plan = new();
    public OwnWayState Way = new();
    public FirstLineState Line = new();
    public StyleState Style = new();
    public WaysState Ways = new();
    /// <summary>What it knows for itself: beliefs of the enemy, places it remembers (PrivateBeliefSystem.cs, EpisodicMemorySystem.cs); and what it is up to on the side (SideQuestSystem.cs).</summary>
    public KnowState Knows = new();
    public QuestState Quest = new();
    /// <summary>What its side has asked of it (TeamPlanner.cs).</summary>
    public TeamTaskState Task = new();
    public CarryState Carry = new();
    public TellState Tells = new();
    public SupplyState Supply = new();
    public HuntState Hunting = new();
    public CampState Camping = new();
    public SpawnState Spawn = new();
    public QuirkState Quirk = new();
    public WorkState Work = new();
    public CalloutState Callout = new();
    public DecisionTrace Trace = new();
    public PerceptionState Perception = new();
    public CombatState Combat = new();
    public NavState Nav = new();
    public ObjectiveState Objectives = new();
    public AgentVehicleState Vehicle = new();
    public SocialState Social = new();
    public MotorState Motor = new();
    public AgentBias Bias;
    /// <summary>What each genre module keeps about it, by the module's place in the match's list (IGenreModule.CreateAgentState).</summary>
    public object?[] ModuleStates = [];
    /// <summary>The control mode it is in, by the game's own number; and what it is doing, by the module that proposed it.</summary>
    internal byte ModeId = ControlContract.NoMode;
    internal Candidate Doing;
    public SocialBias SocialBias = SocialBias.Identity;

    // Body state, from OBSERVE.
    public uint EntityId;
    public int EntityIndex = -1;
    public bool Alive;
    public int Ammo, Reserve;

    public Tier Tier = Tier.Full;
    public double TierHoldUntil;

    // Goal.
    public Goal Goal;
    public int TargetTrack = -1;
    public uint TargetEntity;
    public bool NeedsDecision = true;

    public Intent Intent;

    /// <summary>Gear (ShooterModule.Gear.cs): null until the body offers a loadout, so a match without gear never touches it.</summary>
    public GearState? Gear;

    /// <summary>Forgets the drive (VehicleRacingModule.Driving.cs): out of the seat, or dead.</summary>
    public void ClearDrive() => Vehicle.ClearDrive();

    public void ResetForSpawn()
    {
        Doing = default;
        Perception.ResetForSpawn();
        Combat.ResetForSpawn();
        Nav.ResetForSpawn();
        Objectives.ResetForSpawn();
        Vehicle.ResetForSpawn();
        Social.ResetForSpawn();
        Motor.ResetForSpawn();
        Draws.ResetForSpawn();
        Tonight.ResetForSpawn();
        Plan.ResetForSpawn();
        Way.ResetForSpawn();
        Line.ResetForSpawn();
        Style.ResetForSpawn();
        Ways.ResetForSpawn();
        Tells.ResetForSpawn();
        Supply.ResetForSpawn();
        Hunting.ResetForSpawn();
        Camping.ResetForSpawn();
        Quirk.ResetForSpawn();
        Callout.ResetForSpawn();
        Trace.ResetForSpawn();

        Goal = Goal.None;
        TargetTrack = -1;
        NeedsDecision = true;
        Bias = default;
        Moves.Reset();
    }
}
