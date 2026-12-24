using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What nearly every part asks for all the time, by its short name. The rest is asked of <see cref="Ctx"/>.</summary>
public abstract partial class BrainPart
{
    private protected AgendaTuning AgendaT => Ctx.AgendaT;
    private protected CalloutTuning CalloutT => Ctx.CalloutT;
    private protected float ChestHeight => Ctx.ChestHeight;
    private protected CommitTuning CommitT => Ctx.CommitT;
    private protected CompanyTuning CompanyT => Ctx.CompanyT;
    private protected ConcealmentTuning ConcealT => Ctx.ConcealT;
    private protected DrivingTuning DriveT => Ctx.DriveT;
    private protected float EyeHeight => Ctx.EyeHeight;
    private protected FeelingsTuning FeelT => Ctx.FeelT;
    private protected FlowTuning FlowT => Ctx.FlowT;
    private protected FlyingTuning FlyT => Ctx.FlyT;
    private protected GunsTuning GunT => Ctx.GunT;
    private protected HandCarryTuning HandCarryT => Ctx.HandCarryT;
    private protected HeightTuning HeightT => Ctx.HeightT;
    private protected bool IndividualityOn => Ctx.IndividualityOn;
    private protected MovesTuning MovesT => Ctx.MovesT;
    private protected PaceTuning PaceT => Ctx.PaceT;
    private protected PlansTuning PlanT => Ctx.PlanT;
    private protected RaceTuning RaceT => Ctx.RaceT;
    private protected RacingTuning RacingT => Ctx.RacingT;
    private protected RoutesTuning RouteT => Ctx.RouteT;
    private protected PerceptionTuning SeeT => Ctx.SeeT;
    private protected SessionTuning SessionT => Ctx.SessionT;
    private protected BrainStats Stats => Ctx.Stats;
    private protected SteadinessTuning SteadyT => Ctx.SteadyT;
    private protected TellsTuning TellsT => Ctx.TellsT;
    private protected TraversalTuning TraversalT => Ctx.TraversalT;
    private protected int[] _agentOfEntity => Ctx.AgentOfEntity;
    private protected List<Agent> _agents => Ctx.Agents;
    private protected EntityRecord[] _entities => Ctx.Entities;
    private protected Dictionary<uint, int> _entityIndex => Ctx.EntityIndex;
    private protected GridMap _map => Ctx.Map;
    private protected ref double _now => ref Ctx.Now;
    private protected ref RepairSiteState[] _repairs => ref Ctx.Repairs;
    private protected ref MapPoint[] _roamPoints => ref Ctx.RoamPoints;
    private protected ref Site[] _sites => ref Ctx.Sites;
    private protected List<Squad> _squads => Ctx.Squads;
    private protected ref uint _tick => ref Ctx.Tick;
    private protected ref TuningProfile _tuning => ref Ctx.Tuning;
    private protected List<VehicleState> _vehicleList => Ctx.VehicleList;
    private protected ref Zone[] _zones => ref Ctx.Zones;
    private protected Vector3 Feet(Agent a) => Ctx.Feet(a);
    private protected float IndivRange(Agent a, float low, float high) => Ctx.IndivRange(a, low, high);
    private protected bool PlaysSite(Agent a) => Ctx.PlaysSite(a);
    private protected Vector2 PositionOf(int entityIndex) => Ctx.PositionOf(entityIndex);
    private protected float Scaled(float metres) => Ctx.Scaled(metres);
    private protected void SetGoal(Agent a, Goal next) => Ctx.SetGoal(a, next);
    private protected Stance StanceOf(int site, byte team) => Ctx.StanceOf(site, team);
    private protected Vector3 VehicleAt(VehicleState v) => Ctx.VehicleAt(v);
}
