using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

public enum MatchPhase : byte
{
    Live = 0,
    Lobby = 1,
    Scoreboard = 2,
    PostMatch = 3,
}

/// <summary>What the body tells of besides who is where: the goals, what happened, and the phase the match is in.</summary>
public sealed partial class World
{
    /// <summary>The match's goals, all of them; a kind this brain has no play for is left alone and named in <see cref="SkippedGoals"/>.</summary>
    public void SetGoals(GoalsMessage goals)
    {
        Ctx.RecordJson(BlockObjectives, goals);
        ObjectivesMessage message = ObjectivesMessage.Of(goals.Goals);
        SkippedGoals = [.. message.Skipped.Where(kind => !Ctx.Modules.Any(m => m.PlaysGoal(kind)))];
        long start = Stopwatch.GetTimestamp();
        Nav.WaysLayout++; // fields being worked out are for the last ones (NavigationSystem.Barriers.cs)
        List<Zone> zones = [];
        foreach (ObjectiveInfo info in message.Objectives)
        {
            if (info.Primitive == "hold_zone")
                zones.Add(new Zone { Id = info.Id, Position = new Vector2(info.X, info.Y), Height = info.Z, Radius = info.Radius, Owner = info.OwnerTeam });
        }
        _zones = [.. zones];
        Ctx.MeasureMatch(message); // how long it lasts (WorldContext.Rulers.cs)
        foreach (IGenreModule m in Ctx.Modules)
            m.OnGoals(Ctx, goals.Goals);
        Stats.FlowFieldMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    /// <summary>The kinds of goal the body last sent that this brain does not play.</summary>
    public IReadOnlyList<string> SkippedGoals { get; private set; } = [];

    /// <summary>Things that happen at an instant: being hit, hearing gunfire, objectives changing hands.</summary>
    public void OnEvents(EventBatch batch)
    {
        Ctx.RecordEvents(batch);
        // A bullet that hit is the hit, not also a near miss (ShooterModule.Suppression.cs).
        Shooter.HitThisBatch.Clear();
        for (int i = 0; i < batch.Count; i++)
        {
            if (batch.Events[i].Kind == EventKind.Damage && batch.Events[i].B != 0)
                Shooter.HitThisBatch.Add(ShooterModule.HitKey(batch.Events[i].A, batch.Events[i].B));
        }
        for (int i = 0; i < batch.Count; i++)
        {
            try
            {
                OnEvent(ref batch.Events[i]);
            }
            catch (Exception fault)
            {
                // One event gone wrong is lost, not the match: it used to end the link, and every bot with it.
                Stats.Faults++;
                Ctx.LastFault = $"event {batch.Events[i].Kind} from {batch.Events[i].A}: {fault}";
            }
        }
    }

    private void OnEvent(ref EventRecord e)
    {
        switch (e.Kind)
        {
            case EventKind.Score:
                Ctx.TeamScores[(byte)e.A] = e.Value;
                break;
            case EventKind.Carries:
                Nav.OnCarries(e);
                break;
            case EventKind.Callout:
                Callouts.OnCalloutEvent(ref e);
                break;
        }
        foreach (IGenreModule m in Ctx.Modules)
            m.OnEvent(Ctx, e);
    }

    public MatchPhase CurrentPhase => Ctx.Phase;

    /// <summary>A PHASE message from the body ("downed", "lobby", "live", "scoreboard", "post_match").</summary>
    public void OnPhase(PhaseMessage phase)
    {
        switch (phase.Phase)
        {
            case "downed":
                Shooter.OnDownedPhase(phase);
                return;
            case "lobby":
                Mind.PartyVotes.Clear();
                Mind.PartyRematch.Clear();
                SetMatchPhase(MatchPhase.Lobby, phase.Phase);
                return;
            case "scoreboard":
                SetMatchPhase(MatchPhase.Scoreboard, phase.Phase);
                return;
            case "post_match":
                Mind.PartyVotes.Clear();
                Mind.PartyRematch.Clear();
                SetMatchPhase(MatchPhase.PostMatch, phase.Phase);
                return;
            case "live":
                SetMatchPhase(MatchPhase.Live, phase.Phase);
                return;
        }
    }

    private void SetMatchPhase(MatchPhase next, string wirePhase)
    {
        if (Ctx.Phase != next)
        {
            Ctx.Phase = next;
            Stats.PhaseTransitions++;
            Ctx.RecordJson(BlockLifecycle, new { tick = _tick, phase = wirePhase });
        }
        if (next == MatchPhase.Live)
            ResumeFromPhase();
        else
            SuspendForPhase();
    }

    private void SuspendForPhase()
    {
        foreach (Agent a in _agents)
        {
            a.Intent = default;
            a.Objectives.Interacting = false;
            a.Nav.StuckCheckAt = 0;
            a.Nav.StuckRun = 0;
            a.Nav.SidestepUntil = 0;
            a.Vehicle.DriveStuckSince = double.NaN;
            a.Vehicle.DriveBestAt = double.NaN;
            a.Motor.SentNeutral = false;
            a.Motor.FireWanted = false;
            a.Motor.FireHeld = false;
            if (a.Vehicle.DriveJob is { } pending)
            {
                if (pending.IsFaulted)
                    _ = pending.Exception;
                else if (!pending.IsCompleted)
                    _ = pending.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                a.Vehicle.DriveJob = null;
            }
        }
    }

    private void ResumeFromPhase()
    {
        foreach (Agent a in _agents)
        {
            a.Nav.StuckCheckAt = _now + 1;
            a.Nav.StuckRun = 0;
            a.Vehicle.DriveStuckSince = double.NaN;
            a.Vehicle.DriveBestAt = double.NaN;
            a.NeedsDecision = true;
            a.Nav.HasSteer = false;
            a.Motor.SentNeutral = false;
        }
    }
}
