using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What one player on a course is in the middle of.</summary>
internal sealed class Runner
{
    /// <summary>The leap it is on its way to, or in; where it means to come down.</summary>
    public CourseLink? Link;
    public bool InAir, SecondDone;
    public int LandOn = -1;
    public float LandX;
    /// <summary>How far from the best spot it leaps this time, m, and how much of its reach it trusts.</summary>
    public float OffM, Trusts;
    public double JumpUntil, JumpReadyAt, ShiftReadyAt, HookUntil, LastPlayed = double.NegativeInfinity;

    /// <summary>The hazard it stands before, since when, and what it has made of the turn that hazard is taking.</summary>
    public uint Hazard;
    public double WaitsSince;
    public int TurnSeen = -1, TurnMet;
    public bool Gambles, Goes;

    /// <summary>What it has set its heart on: a plate, a thing to pick up, a thing to drag, somebody to grab.</summary>
    public uint Plate, Prize, Block, Friend;
    public double PlateSince, PrizeUntil, GrabUntil, NextPrankAt, NextHopAt;
    /// <summary>Things it tried for and let be, until when.</summary>
    public readonly Dictionary<uint, double> LetBe = [];

    /// <summary>Where it was when it last got on, and when.</summary>
    public float GotTo;
    public double GotOnAt;
    public string Note = "";
}

/// <summary>
/// Running, leaping and helping one another along a course seen from the side (V2-I): gaps and moving platforms, things that hurt by turns,
/// doors that take two to open, and what lies off the way. It reads a player through <see cref="MindFrame"/> alone: the patient wait for
/// their moment, the impulsive chance it, and whoever was burnt once waits longer the next time.
/// <para>Platformer25DModule.Travel.cs has the way there, .Hazards.cs what hurts, .Coop.cs the plates, doors and pranks. All numbers [guess].</para>
/// </summary>
internal sealed partial class Platformer25DModule : IGenreModule
{
    internal const int GoalFinish = 1, GoalPlate = 2, GoalPrize = 3, GoalBlock = 4, GoalPrank = 5;

    public string Id => "platformer";
    public bool EveryTick => true;

    public bool Matches(Manifest manifest) => manifest.Space.Course is not null && manifest.Controls.Exists(IsCourse);
    private static bool IsCourse(ControlContract c) => c.Locomotion == Locomotions.SideScroll;
    public bool OwnsControlMode(byte modeId, in ControlContract contract) => IsCourse(contract);
    public bool PlaysGoal(string wireKind) => wireKind == GoalKinds.TraversalFinish;
    public object? CreateAgentState(Agent a) => new Runner();

    /// <summary>What each mode's buttons and leaps come to, by its number.</summary>
    private sealed record Hands(uint Jump, uint Grab, uint Hook, uint In, uint Out, CourseLegs Legs);

    private readonly Hands?[] _hands = new Hands?[256];
    private readonly Dictionary<int, ThingSpec> _things = [];
    private TraversalFinishGoal? _finish;
    private float _grabReach;
    private bool _read;

    private void Read(WorldContext ctx)
    {
        _read = true;
        foreach (ControlContract c in ctx.Game.Controls)
        {
            if (!IsCourse(c))
                continue;
            string hook = c.Moves?.Find(v => v.Kind == MoveKinds.Pull)?.Action ?? "";
            _hands[c.ModeId] = new Hands(WorldContext.BitOf(c, "jump"), WorldContext.BitOf(c, "grab"), WorldContext.BitOf(c, hook),
                WorldContext.BitOf(c, "layer_in"), WorldContext.BitOf(c, "layer_out"), CourseLegs.Of(c, ctx.Game.Space.GravityMS2));
        }
        foreach (ThingSpec t in ctx.Game.Things ?? [])
            _things[t.Id] = t;
        _grabReach = ctx.Game.KitCatalog.Find(k => k.Delivery.Kind == DeliveryKinds.GrabHold)?.Delivery.ReachM ?? 0;
    }

    public void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals)
    {
        if (!_read)
            Read(ctx);
        _finish = goals.OfType<TraversalFinishGoal>().FirstOrDefault(g => !g.Locked);
        _groups = null; // which plates open which door is worked out again
    }

    public void OnEvent(WorldContext ctx, in EventRecord ev) { }

    private SideScroll25DNavigator Course(WorldContext ctx) => ctx.Course!; // Matches saw to it

    private Vector3 SizeOf(in EntityRecord e)
    {
        float[]? s = _things.GetValueOrDefault(e.Appearance)?.SizeM;
        return s is { Length: >= 3 } ? new Vector3(s[0], s[1], s[2]) : new Vector3(s is { Length: > 0 } ? s[0] : 0.5f);
    }

    private static bool Alive(in EntityRecord e) => (e.Flags & EntityFlags.Alive) != 0;

    // ---- What it could do ----

    public void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates)
    {
        if (_finish is not { } finish || _hands[a.ModeId] is not { } can)
            return;
        Runner r = (Runner)ctx.StateOf(a, this)!;
        Look(ctx);
        Vector3 at = ctx.PlaceOf(a.EntityIndex);
        bool races = mind.Motivation is MatchMotivation.PlayToWin or MatchMotivation.TopScorer;
        candidates.Add(new Candidate(Id, GoalFinish, races ? 0.62f : 0.5f));
        if (PlateFor(ctx, a, r, mind, at, can) is var plate && plate != 0)
        {
            r.PlateSince = r.Plate == plate ? r.PlateSince : ctx.Now;
            r.Plate = plate;
            candidates.Add(new Candidate(Id, GoalPlate, 0.85f, PriorityTiers.Urgent));
        }
        else
            r.Plate = 0;
        r.Block = r.Plate != 0 && a.Alive ? BlockFor(ctx, a, r, at, can) : 0;
        if (r.Block != 0)
            candidates.Add(new Candidate(Id, GoalBlock, 1f, PriorityTiers.Urgent));
        if (PrizeFor(ctx, a, r, mind, at, can, races) is (> 0 and var score, var prize))
        {
            if (r.Prize != prize)
                (r.Prize, r.PrizeUntil) = (prize, ctx.Now + 6 + 8 * mind.Stubbornness);
            candidates.Add(new Candidate(Id, GoalPrize, score));
        }
        else
            r.Prize = 0;
        if (FriendToGrab(ctx, a, r, mind, at) is var friend && friend != 0)
        {
            r.Friend = friend;
            candidates.Add(new Candidate(Id, GoalPrank, 0.95f));
        }
    }

    /// <summary>
    /// A thing worth leaving the way for: how much it wants such things against how far off it is. Only what is on its screen; and nothing it
    /// gave up on a while ago.
    /// </summary>
    private (float Score, uint Id) PrizeFor(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Vector3 at, Hands can, bool races)
    {
        float wants = 0.6f * mind.Greed + 0.4f * mind.Curiosity - (races ? 0.12f : 0f);
        if (r.Prize != 0 && ctx.Now > r.PrizeUntil)
            r.LetBe[r.Prize] = ctx.Now + 60;
        SideScroll25DNavigator course = Course(ctx);
        int here = course.Below(at);
        if (wants < 0.45f || here < 0)
            return default;
        float best = 0;
        uint which = 0;
        foreach (int i in _prizes)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            Vector3 there = ctx.PlaceOf(i);
            if (!Alive(e) || !ctx.OnScreen(a, there, out _) || r.LetBe.TryGetValue(e.Id, out double until) && ctx.Now < until)
                continue;
            int on = course.Below(there);
            float away = course.ToGoS(here, at.X, on, there.X, can.Legs);
            if (on < 0 || there.Z - course.TopAt(on, there.X) > can.Legs.RiseM + 1f || !float.IsFinite(away) || course.Next(on, FinishOn(course), can.Legs) is null && on != FinishOn(course))
                continue; // out of reach, or no way on from there
            float score = Math.Clamp(0.35f + 0.6f * wants - 0.03f * away * (1.5f - wants) + (e.Id == r.Prize ? 0.05f : 0f), 0f, 0.8f);
            if (score > best)
                (best, which) = (score, e.Id);
        }
        return (best, which);
    }

    private int FinishOn(SideScroll25DNavigator course) => course.Below(new Vector3(_finish!.X, _finish.Y, _finish.Z + 0.5f));

    // ---- What it does ----

    public void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act)
    {
        if (_finish is not { } finish || _hands[a.ModeId] is not { } can)
            return;
        Runner r = (Runner)ctx.StateOf(a, this)!;
        Look(ctx);
        ref EntityRecord me = ref ctx.Entities[a.EntityIndex];
        Vector3 at = ctx.PlaceOf(a.EntityIndex);
        if (ctx.Now - r.LastPlayed > 0.5)
        {
            // Back from the last checkpoint, or only just here.
            (r.Link, r.InAir, r.Hazard, r.LandOn, r.GotTo, r.GotOnAt, r.JumpUntil, r.HookUntil) = (null, false, 0, -1, at.X, ctx.Now, 0, 0);
            Misjudge(a, r, mind);
        }
        r.LastPlayed = ctx.Now;
        if (ctx.Has(me.Id, StatusKind.Grabbed))
        {
            r.Note = "held by somebody";
            act.Held = ctx.Now >= r.JumpReadyAt ? Press(ctx, r, can.Jump) : 0; // wriggles
            return;
        }
        a.Nav.HasSteer = true;
        switch (winner.GoalId)
        {
            case GoalPlate when r.Plate != 0 && ctx.EntityIndex.TryGetValue(r.Plate, out int p):
                StandOnPlate(ctx, a, r, mind, can, at, p, ref act);
                break;
            case GoalBlock when r.Block != 0 && ctx.EntityIndex.TryGetValue(r.Block, out int b) && ctx.EntityIndex.TryGetValue(r.Plate, out int onto):
                DragBlock(ctx, a, r, mind, can, at, b, onto, ref act);
                break;
            case GoalPrize when r.Prize != 0 && ctx.EntityIndex.TryGetValue(r.Prize, out int prize):
                r.Note = "after something off the way";
                Vector3 there = ctx.PlaceOf(prize);
                if (Travel(ctx, a, r, mind, can, at, there, ref act) && there.Z - at.Z > 0.6f && !r.InAir)
                    act.Held |= Press(ctx, r, can.Jump); // right under it
                break;
            case GoalPrank when r.Friend != 0 && ctx.EntityIndex.TryGetValue(r.Friend, out int friend):
                GrabFriend(ctx, r, can, at, ctx.PlaceOf(friend), ref act);
                break;
            default:
                r.Note = ShutBefore(ctx, at) ? "at a shut door" : "to the finish";
                if (Travel(ctx, a, r, mind, can, at, new Vector3(finish.X, finish.Y, finish.Z), ref act))
                {
                    r.Note = "there";
                    Hop(ctx, a, r, can, ref act);
                }
                break;
        }
        a.Nav.Steer = new Vector2(at.X + act.Axis0 / 32767f * can.Legs.RunMS, at.Y);
    }

    public string? Says(WorldContext ctx, Agent a) => ctx.StateOf(a, this) is Runner { Note.Length: > 0 } r ? r.Note : null;

    /// <summary>A press of a button: down for a few frames, and up again before the next.</summary>
    private static uint Press(WorldContext ctx, Runner r, uint button)
    {
        if (ctx.Now < r.JumpUntil)
            return button;
        if (ctx.Now < r.JumpReadyAt)
            return 0;
        (r.JumpUntil, r.JumpReadyAt) = (ctx.Now + 0.06, ctx.Now + 0.14);
        return button;
    }

    /// <summary>Hops now and then, for want of anything better to do.</summary>
    private static void Hop(WorldContext ctx, Agent a, Runner r, Hands can, ref ActRecord act)
    {
        if (ctx.Now < r.JumpUntil)
            act.Held |= can.Jump;
        else if (ctx.Now >= r.NextHopAt)
        {
            r.NextHopAt = ctx.Now + a.SimRng.Range(0.8f, 4f);
            act.Held |= Press(ctx, r, can.Jump);
        }
    }

    /// <summary>How well it judges its next leap: where it leaves, and how far it thinks it gets.</summary>
    private static void Misjudge(Agent a, Runner r, in MindFrame mind)
    {
        float clumsy = Math.Clamp(0.5f - 0.2f * mind.Skill, 0.1f, 1f);
        r.OffM = Math.Clamp(a.SimRng.Gaussian() * 0.12f * clumsy, -0.25f, 0.25f);
        r.Trusts = Math.Clamp(0.90f + 0.06f * (mind.RiskAppetite - 0.5f) - 0.04f * clumsy, 0.8f, 0.95f);
    }
}
