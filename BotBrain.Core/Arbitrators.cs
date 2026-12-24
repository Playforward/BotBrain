using System.Numerics;

namespace BotBrain.Core;

internal enum GazePriority : byte
{
    None = 0,
    IdleWatch = 1,
    QuirkGlance = 2,
    TaskLook = 3,
    SocialGesture = 4,
    ActiveAction = 5,
    CombatAim = 6,
    EmergencyThreat = 7,
}

internal enum GazeSource : byte
{
    None,
    IdleWatch,
    SpawnLook,
    QuirkLookBack,
    TaskLook,
    SocialGesture,
    GearAction,
    CombatAim,
    ThreatLook,
    /// <summary>Individuality (MindSystem.Session.cs, MindSystem.Tells.cs): a half-AFK stand, a startle double-take, a look at an ally's death.</summary>
    Distracted,
    Startle,
    Rubberneck,
    CalloutGlance,
}

internal enum MovePriority : byte
{
    None = 0,
    TaskMove = 1,
    PauseBeat = 2,
    CombatFootwork = 3,
    ActiveAction = 4,
    StrikeDodge = 5,
}

internal enum MoveSource : byte
{
    None,
    TaskMove,
    SpawnBeat,
    PostKill,
    WingmanWait,
    SocialGesture,
    CombatFootwork,
    GearBusy,
    GrenadeDodge,
    StrikeDodge,
    PersonalSpace,
    /// <summary>Individuality: a distracted pause or a scoreboard look; a newbie's orienting beat at an objective.</summary>
    Distracted,
    Orienting,
}

internal struct GazeArbitrator
{
    public GazePriority WinningPriority;
    public GazeSource WinningSource;
    public bool HasLook;
    public Vector3 LookPoint;
    public float LookYawRate;
    public float LookPitchRate;
    public bool SuppressSprint;

    public void Submit(GazePriority priority, GazeSource source, Vector3 point, float yawRate = 0f, bool suppressSprint = false, float pitchRate = 0f)
    {
        if (priority < WinningPriority)
            return;
        WinningPriority = priority;
        WinningSource = source;
        HasLook = true;
        LookPoint = point;
        LookYawRate = yawRate;
        LookPitchRate = pitchRate;
        SuppressSprint = suppressSprint;
    }

    public readonly void ApplyTo(ref Intent intent, Agent a)
    {
        if (HasLook)
        {
            intent.HasLook = true;
            intent.LookPoint = LookPoint;
            intent.LookYawRate = LookYawRate;
            intent.LookPitchRate = LookPitchRate;
            if (SuppressSprint)
                intent.Sprint = false;
        }
        a.Trace.LastGazeSource = WinningSource;
    }
}

internal struct MovementArbitrator
{
    public MovePriority WinningPriority;
    public MoveSource WinningSource;
    public Vector2 Move;
    public float Speed;
    public bool Sprint;
    public bool CancelInteract;
    public bool ResetStuck;

    public void Submit(MovePriority priority, MoveSource source, Vector2 move, float speed, bool sprint, bool cancelInteract = false, bool resetStuck = false)
    {
        if (priority < WinningPriority)
            return;
        if (priority == WinningPriority)
        {
            CancelInteract |= cancelInteract;
            ResetStuck |= resetStuck;
        }
        else
        {
            CancelInteract = cancelInteract;
            ResetStuck = resetStuck;
        }
        WinningPriority = priority;
        WinningSource = source;
        Move = move;
        Speed = speed;
        Sprint = sprint;
    }

    public readonly void ApplyTo(ref Intent intent, Agent a, Vector2 position, double now)
    {
        if (WinningPriority != MovePriority.None)
        {
            intent.Move = Move;
            intent.Speed = Speed;
            intent.Sprint = Sprint;
            if (CancelInteract)
                intent.Interact = false;
            if (ResetStuck)
            {
                a.Nav.StuckReference = position;
                a.Nav.StuckCheckAt = now + 1;
            }
        }
        a.Trace.LastMoveSource = WinningSource;
    }
}
