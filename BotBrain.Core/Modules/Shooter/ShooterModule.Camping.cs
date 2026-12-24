using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Campers: players who find a spot with a long view over where the enemy
/// comes from, and wait there. Spots are the map's vantage points (the map
/// tool finds them); a map without any falls back to its interest points.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>The map has no vantage points, so the interest points stand in (and are the roam points, index for index).</summary>
    private bool _campOnInterest;
    /// <summary>For each team, the direction to watch from each spot.</summary>
    private readonly Dictionary<byte, float[]> _campWatch = [];
    /// <summary>For each team, how open each spot's watch line is at long range, 0..1 (Marksman vantage, 2026-11-28).</summary>
    private readonly Dictionary<byte, float[]> _campSight = [];

    internal bool EnsureCampPoints()
    {
        if (Ctx.CampPoints is null)
        {
            // No spot inside a one-way pocket: a bot routed there could not walk out (2026-12-14).
            Ctx.CampPoints = [.. _map.PointsOf(MapPointKind.Vantage).Where(p => !_map.InOneWayPocket(p.Position))];
            if (Ctx.CampPoints.Length == 0)
            {
                Ctx.CampPoints = [.. _map.PointsOf(MapPointKind.Interest).Where(p => !_map.InOneWayPocket(p.Position))]; // the roam points, index for index
                _campOnInterest = Nav.EnsureRoamFields();
            }
        }
        return Ctx.CampPoints.Length > 0;
    }

    /// <summary>
    /// The way to face from each spot, for one team: of 24 directions, the one
    /// that sees most open ground 10 to 50 m out, leaning toward the enemy's
    /// side. Worked out once per team, about 400 rays.
    /// </summary>
    internal float[] WatchFor(byte team)
    {
        if (_campWatch.TryGetValue(team, out float[]? watch))
            return watch;
        Vector2 enemy = default;
        int enemies = 0;
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            if (p.Team != team && Ctx.Hostile[team * 256 + p.Team])
            {
                enemy += p.Position;
                enemies++;
            }
        }
        watch = new float[Ctx.CampPoints!.Length];
        ReadOnlySpan<float> reach = [10f, 20f, 35f, 50f];
        for (int i = 0; i < watch.Length; i++)
        {
            Vector2 at = Ctx.CampPoints[i].Position;
            float ground = _map.OnMesh ? _map.PointAt(Ctx.CampPoints[i]).Z : _map.HasGround ? _map.GroundAt(at) : 0;
            Vector3 eye = new(at, ground + EyeHeight);
            Vector2 toEnemy = enemies > 0 && Vector2.DistanceSquared(enemy / enemies, at) > 1f ? Vector2.Normalize(enemy / enemies - at) : Vector2.Zero;
            float best = -1, bestYaw = 0;
            for (int k = 0; k < 24; k++)
            {
                float yaw = k * MathF.PI / 12;
                Vector2 dir = new(MathF.Cos(yaw), MathF.Sin(yaw));
                int open = 0;
                foreach (float r in reach)
                {
                    Vector2 p = at + dir * Scaled(r);
                    float z;
                    if (_map.OnMesh)
                    {
                        // Any floor out there, the street below a balcony included.
                        if (!_map.Nav!.Floor(new Vector3(p, ground), out _, out Vector3 floor, across: 1f, below: 12f, above: 3f))
                            continue;
                        z = floor.Z + ChestHeight;
                    }
                    else
                    {
                        if (_map.IsBlocked(p))
                            continue;
                        z = _map.HasGround ? _map.GroundAt(p) + ChestHeight : eye.Z;
                    }
                    if (Nav.MapLineOfSight(eye, new Vector3(p, z)))
                        open++;
                }
                float score = open * (1.2f + Vector2.Dot(dir, toEnemy));
                if (score > best)
                {
                    best = score;
                    bestYaw = yaw;
                }
            }
            watch[i] = bestYaw;
        }
        _campWatch[team] = watch;
        return watch;
    }

    /// <summary>
    /// How long and open the view is from each spot along its team's watch
    /// direction (2026-11-28, Marksman vantage): clear lines at 40, 60, 80 and
    /// 100 m, on the watch yaw and 12 degrees either side, as a share of those
    /// 12 rays. Reuses <see cref="WatchFor"/>'s direction rather than a new ray
    /// system, is worked out once per team and only when a Marksman first asks
    /// (so a match with none pays nothing), 12 rays a spot. The distances and
    /// the spread are [guess].
    /// </summary>
    private float[] SightFor(byte team)
    {
        if (_campSight.TryGetValue(team, out float[]? sight))
            return sight;
        float[] watch = WatchFor(team);
        sight = new float[watch.Length];
        ReadOnlySpan<float> reach = [40f, 60f, 80f, 100f];
        ReadOnlySpan<float> spread = [-0.21f, 0f, 0.21f];
        for (int i = 0; i < sight.Length; i++)
        {
            Vector2 at = Ctx.CampPoints![i].Position;
            float ground = _map.OnMesh ? _map.PointAt(Ctx.CampPoints[i]).Z : _map.HasGround ? _map.GroundAt(at) : 0;
            Vector3 eye = new(at, ground + EyeHeight);
            int open = 0;
            foreach (float off in spread)
            {
                Vector2 dir = new(MathF.Cos(watch[i] + off), MathF.Sin(watch[i] + off));
                foreach (float r in reach)
                {
                    Vector2 p = at + dir * Scaled(r);
                    float z;
                    if (_map.OnMesh)
                    {
                        if (!_map.Nav!.Floor(new Vector3(p, ground), out _, out Vector3 floor, across: 1f, below: 12f, above: 3f))
                            continue;
                        z = floor.Z + ChestHeight;
                    }
                    else
                    {
                        if (_map.IsBlocked(p))
                            continue;
                        z = _map.HasGround ? _map.GroundAt(p) + ChestHeight : eye.Z;
                    }
                    if (Nav.MapLineOfSight(eye, new Vector3(p, z)))
                        open++;
                }
            }
            sight[i] = open / 12f;
        }
        _campSight[team] = sight;
        return sight;
    }

    /// <summary>
    /// Maybe settle somewhere to camp: by the persona's <c>Camper</c> chance,
    /// not straight after leaving a spot, at a spot no teammate holds, near
    /// the bot's front line and not too far away.
    /// </summary>
    private void ConsiderCamping(Agent a, Vector2 position)
    {
        // Attackers mostly keep moving; a few still settle somewhere to cover the push.
        float camper = a.Objectives.Role == Role.Attacker ? a.Mind.Camper * 0.4f : a.Mind.Camper;
        // A Holder lives at its lane's vantage (
        // ); it settles there far more readily than the average defender.
        if (a.Mind.Cast == CastKind.Holder)
            camper = MathF.Max(camper, 0.55f);
        if (a.Mind.IsSulky)
            camper = MathF.Min(0.95f, camper * 1.6f);
        if (a.Plan.Kind == PlanKind.HoldSpot)
            camper = MathF.Max(camper, 0.85f); // what it set out to do (ShooterModule.Plans.cs)
        if (a.Camping.Spot >= 0 || _now < a.Camping.CooldownUntil || a.SimRng.NextFloat() >= camper || !EnsureCampPoints())
            return;
        if (_zones.Length > 0 && (uint)a.Objectives.Zone >= (uint)_zones.Length)
            return; // not yet told which objective to play
        int[] held = Ctx.HeldBy(a.Team);
        Vector2 home = default, away = default;
        int homes = 0, aways = 0;
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            if (p.Team == a.Team)
            {
                home += p.Position;
                homes++;
            }
            else if (Ctx.Hostile[a.Team * 256 + p.Team])
            {
                away += p.Position;
                aways++;
            }
        }
        Vector2 axis = homes > 0 && aways > 0 ? away / aways - home / homes : Vector2.Zero;
        Span<float> weight = Ctx.CampPoints!.Length <= 128 ? stackalloc float[Ctx.CampPoints.Length] : new float[Ctx.CampPoints.Length];
        float total = 0;
        // A Marksman sits back from the objective with a long open view toward
        // the approach, instead of beside it (2026-11-28). Everyone else is
        // exactly as before: none of this runs for them.
        bool marksman = a.Gear?.Kit.Role == KitRole.Marksman;
        float[]? sight = marksman ? SightFor(a.Team) : null;
        // Where it likes to sit from the objective: 0.6 of its gun's preferred range, 30-55 m [guess].
        float sitBack = marksman ? Math.Clamp(0.6f * a.Gear!.Kit.PreferredRange, Ctx.ByGun(a, 30f), Ctx.ByGun(a, 55f)) : 0f;
        for (int i = 0; i < Ctx.CampPoints.Length; i++)
        {
            weight[i] = 0;
            if (held[i] >= 0 || (i == a.Camping.Avoid && _now < a.Camping.AvoidUntil) || !Nav.InPlayArea(a.Team, Ctx.CampPoints[i].Position))
                continue;
            Vector2 at = Ctx.CampPoints[i].Position;
            float front = axis.LengthSquared() > 1f ? Vector2.Dot(at - home / homes, axis) / axis.LengthSquared() : 0.5f;
            // Campers hang a little behind the line they would otherwise roam to.
            float f = (front - (a.Mind.FrontLine - 0.15f)) / 0.25f;
            float distance = Vector2.Distance(position, at);
            weight[i] = MathF.Exp(-f * f) / (1f + distance / Scaled(80f));
            // This bot's own windows: a stable per-spot bias, so the map's
            // vantage points all see use instead of one third of them.
            weight[i] *= MindFrame.Affinity(a.Mind.Seed, i, a.Mind.CampSector);
            // high_ground: a bot with the quirk fancies a spot
            // that stands well above what surrounds it.
            if (a.Mind.Has("high_ground") && CampPerched()[i])
                weight[i] *= HighGroundWeight;
            // Memory within the match (MindSystem.Memory.cs): this
            // bot's death spots and earned good places tilt its camp choice
            // the way they tilt its roam choice.
            weight[i] *= a.Mind.MemoryFactor(at);
            // Interest points were not chosen for their view: at least keep to the ones on the way between the sides.
            if (_campOnInterest)
                weight[i] *= LayoutFor(a.Team).Route[i];
            // With objectives to play, a camper watches over the one it was sent to.
            if (_zones.Length > 0 && (uint)a.Objectives.Zone < (uint)_zones.Length)
            {
                float z = Vector2.Distance(at, _zones[a.Objectives.Zone].Position) / (_zones[a.Objectives.Zone].Radius + Scaled(25f));
                if (marksman)
                {
                    // Off the objective: a wide ring at its sit-back distance beyond the zone edge [guess].
                    float beyond = MathF.Max(0f, Vector2.Distance(at, _zones[a.Objectives.Zone].Position) - _zones[a.Objectives.Zone].Radius);
                    z = (beyond - sitBack) / Scaled(45f);
                }
                weight[i] *= MathF.Exp(-z * z);
            }
            else if (PlaysSite(a))
            {
                float z = Vector2.Distance(at, _sites[a.Objectives.Site].Stand) / Scaled(35f);
                if (marksman)
                    z = (Vector2.Distance(at, _sites[a.Objectives.Site].Stand) - sitBack) / Scaled(45f);
                weight[i] *= MathF.Exp(-z * z);
            }
            // Attacking/defending marksmen also score visible enemy flow at 60–150 m and cover toward flow.
            if (marksman)
            {
                float ow = OverwatchSpotScore(a, _map.PointAt(Ctx.CampPoints[i]), PlaysSite(a) ? _sites[a.Objectives.Site].Position : null);
                weight[i] *= ow;
            }
            else if (_map.Concealment is { Count: > 0 })
            {
                float cBonus = ConcealmentSpotBonus(a, _map.PointAt(Ctx.CampPoints[i]), WatchFor(a.Team)[i]);
                if (cBonus > 0f)
                    weight[i] *= 1f + cBonus;
            }
            // The open sight line toward the approach: a closed spot keeps a fifth of its pull [guess].
            if (sight is not null)
            {
                float v = 0.2f + 0.8f * sight[i];
                weight[i] *= v * v;
            }
            total += weight[i];
        }
        if (total <= 0)
            return;
        float pick = a.SimRng.NextFloat() * total;
        int spot = Ctx.CampPoints.Length - 1;
        for (int i = 0; i < Ctx.CampPoints.Length; i++)
        {
            pick -= weight[i];
            if (pick <= 0 && weight[i] > 0)
            {
                spot = i;
                break;
            }
        }
        // Opening trickle (2026-11-18): a cap on how many
        // bots may hold a camp spot at once, ramping with the match clock
        // (2 at the start, +1 every 8 s), so the opening's camps trickle in
        // instead of piling up. Measured on sver 600 s: 16–17 bots camped at
        // once in the first 30 s, 76 events on 12 spots (seed 2: 65). A
        // per-bot first-camp delay — the plan's first suggestion —
        // cleaned the opening but cost 25–37% of all camps (delaying every
        // first camp costs each camper a camp cycle in a fixed-length
        // match); the cap trickles the same cohort in over the first minute
        // and a half (measured opening peak 3–4, was 16–17) at −15% of
        // total, inside the baseline's own seed-to-seed spread. A camper
        // the cap holds back re-rolls at its next roam arrival, ~15 s
        // later, and camps as soon as the cap allows. The cap is far above
        // the steady-state 4–8 campers after the first two minutes, so
        // steady state is untouched. The gate sits after both of the
        // skill's draws, so every bot's own random stream is drawn exactly
        // as before and only an early camper's camp moves.
        int camping = 0;
        foreach (Agent other in _agents)
            if (other != a && other.Alive && other.Camping.Spot >= 0)
                camping++;
        if (camping >= 2 + (int)(_now / 8))
            return;
        held[spot] = a.Slot;
        a.Camping.Spot = spot;
        a.Camping.There = false;
        a.Camping.StaySet = false;
        a.Camping.Until = _now + 60; // to get there; the stay is set on arrival
        Vector3 spotEye = _map.PointAt(Ctx.CampPoints[spot]) + new Vector3(0f, 0f, EyeHeight);
        float minR = marksman ? FlowT.OverwatchMinM : 0f;
        float maxR = AgentFlowReach(a);
        a.Camping.Watch = _flowTeams.TryGetValue(a.Team, out TeamFlowGrid? fg) && fg.ReportCount > 0
            && FlowBearing(a.Team, spotEye, minR, maxR, out float campFlowYaw, out float str) && str > 0.05f
            ? campFlowYaw : WatchFor(a.Team)[spot];
        a.Camping.OverwatchKills = 0;
        a.Camping.OverwatchHit = false;
        a.Camping.OverwatchRescoreAt = _now + FlowT.OverwatchRescoreS;
        a.Camping.OverwatchLastBearing = a.Camping.Watch;
        a.Nav.HuntFlow = null;
        a.Nav.Path.Clear();
        a.Nav.HasSteer = false;
        a.Nav.StuckRun = 0;
        a.NeedsDecision = true;
        Stats.Camps++;
        Ctx.RecordCamp(a);
    }

    /// <summary>How much an agent wants to stay camping, compared like the other goals in Decide.</summary>
    private float CampScore(Agent a)
    {
        if (a.Camping.Spot < 0)
            return 0;
        if (_now >= a.Camping.Until)
        {
            Ctx.EndCamp(a);
            return 0;
        }
        // A long primary likes a vantage; a close one does not sit still.
        float kit = a.Gear?.Kit.Camp ?? 1f;
        float sulky = a.Mind.IsSulky ? 1.7f : 1f;
        return (0.55f + 0.35f * a.Mind.Camper) * (a.Goal == Goal.Camp ? 1.15f : 1f) * kit * sulky;
    }

    /// <summary>Whether the agent is sitting at its spot right now (and should fight from it, not advance).</summary>
    private bool Camping(Agent a, Vector2 position) =>
        a.Camping.Spot >= 0 && a.Camping.There && Vector2.DistanceSquared(position, Ctx.CampPoints![a.Camping.Spot].Position) < 9f;

    /// <summary>
    /// The direction from <paramref name="from"/> to where the team last
    /// knows an enemy to be (its freshest contact), if it knows one. Camp
    /// watch directions prefer this over the spot's default: a player
    /// watches a lane something might come down, not a compass bearing.
    /// </summary>
    private bool ContactBearing(byte team, Vector2 from, out float yaw)
    {
        double freshest = 0;
        Vector2 at = default;
        bool found = false;
        foreach (Contact c in Ctx.Contacts)
        {
            if (c.Team != team || c.At <= freshest)
                continue;
            freshest = c.At;
            at = c.Position;
            found = true;
        }
        yaw = 0;
        if (!found)
            return false;
        Vector2 to = at - from;
        yaw = to.LengthSquared() > 1f ? MathF.Atan2(to.Y, to.X) : 0;
        return true;
    }

    /// <summary>
    /// The camp skill: get to the spot, then stand there facing the watch
    /// direction, looking about within it and now and then over a shoulder.
    /// </summary>
    internal void Camp(Agent a, ref EntityRecord me, Vector2 position)
    {
        if ((uint)a.Camping.Spot >= (uint)(Ctx.CampPoints?.Length ?? 0))
        {
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            LookAround(a, ref me, position);
            return;
        }
        Vector2 spot = Ctx.CampPoints![a.Camping.Spot].Position;
        // Pulled away by a fight: walk back to the spot.
        if (a.Camping.There && Vector2.DistanceSquared(position, spot) > 3f * 3f)
        {
            a.Camping.There = false;
            a.Nav.HasSteer = false;
        }
        if (!a.Camping.There)
        {
            // On the mesh a spot may be upstairs: standing under it is not being at it.
            bool level = !_map.OnMesh || MathF.Abs(me.Z - _map.PointAt(Ctx.CampPoints[a.Camping.Spot]).Z) < 1.5f;
            if (level && Vector2.DistanceSquared(position, spot) < 1.5f * 1.5f)
            {
                a.Camping.There = true;
                if (!a.Camping.StaySet)
                {
                    a.Camping.StaySet = true;
                    a.Camping.Until = _now + a.SimRng.Range(40f, 120f) * (0.5f + a.Mind.Camper);
                }
                a.Camping.LookUntil = 0;
                a.Camping.SawAt = _now;
                a.Camping.ReLooked = false;
                // Aim down live enemy flow when reports exist, else last contact, else spot's default.
                float minR = a.Gear?.Kit.Role == KitRole.Marksman ? FlowT.OverwatchMinM : 0f;
                float reach = AgentFlowReach(a);
                if (_flowTeams.TryGetValue(a.Team, out TeamFlowGrid? fg) && fg.ReportCount > 0
                    && FlowBearing(a.Team, new Vector3(spot, me.Z + EyeHeight), minR, reach, out float fy, out float str) && str > 0.05f)
                    a.Camping.Watch = fy;
                else if (ContactBearing(a.Team, spot, out float yaw))
                    a.Camping.Watch = WrapAngle(yaw + a.SimRng.Gaussian() * 0.2f);
                a.Camping.OverwatchLastBearing = a.Camping.Watch;
            }
            else
            {
                Travel(a, ref me, position);
                return;
            }
        }
        // Camp patience: how long a player sits somewhere that shows nothing
        // is personality (restless players give up sooner). One re-look
        // toward where the team last met the enemy; still nothing after
        // that, the spot is given up and the player moves on.
        if (a.Camping.There)
        {
            // Smart repositioning: shift perch after 2–3 kills from here or when hit/pinned, never mid-duel.
            int shiftKills = Math.Max(1, (int)MathF.Round(a.Mind.Own("ow_shift_kills", FlowT.OverwatchShiftKillsMin, FlowT.OverwatchShiftKillsMax)));
            if (a.Goal != Goal.Engage && (a.Camping.OverwatchKills >= shiftKills || a.Camping.OverwatchHit))
            {
                Ctx.EndCamp(a, burned: a.Camping.OverwatchHit);
                return;
            }
            if (_now >= a.Camping.OverwatchRescoreAt)
            {
                a.Camping.OverwatchRescoreAt = _now + FlowT.OverwatchRescoreS;
                float minR = a.Gear?.Kit.Role == KitRole.Marksman ? FlowT.OverwatchMinM : 0f;
                if (_flowTeams.TryGetValue(a.Team, out TeamFlowGrid? fg) && fg.ReportCount > 0
                    && FlowBearing(a.Team, new Vector3(position, me.Z + EyeHeight), minR, AgentFlowReach(a), out float fy, out float str) && str > 0.08f
                    && MathF.Abs(WrapAngle(fy - a.Camping.OverwatchLastBearing)) > FlowT.OverwatchShiftDeg * (MathF.PI / 180f))
                {
                    a.Camping.Watch = fy;
                    a.Camping.OverwatchLastBearing = fy;
                    a.Camping.LookUntil = 0;
                }
            }
            bool sawSomething = false;
            for (int t = 0; t < MaxTracks; t++)
            {
                if (a.Perception.Tracks[t].State == TrackState.Visible)
                {
                    sawSomething = true;
                    break;
                }
            }
            if (sawSomething)
            {
                a.Camping.SawAt = _now;
                a.Camping.ReLooked = false;
            }
            else
            {
                // Restless players (low Camper) sit something out in about
                // half a minute; the patient ones hang on for a couple of
                // minutes before the spot is given up.
                float patience = (20f + 45f * a.Mind.Camper) * a.Mind.MoodCampPatienceMult;
                if (_now - a.Camping.SawAt >= patience)
                {
                    if (!a.Camping.ReLooked)
                    {
                        a.Camping.ReLooked = true;
                        a.Camping.SawAt = _now;
                        if (ContactBearing(a.Team, position, out float yaw))
                            a.Camping.Watch = WrapAngle(yaw + a.SimRng.Gaussian() * 0.2f);
                        else
                            a.Camping.Watch = WrapAngle(a.Camping.Watch + a.SimRng.Range(-1f, 1f));
                        a.Camping.LookUntil = 0;
                    }
                    else
                    {
                        Ctx.EndCamp(a);
                        return;
                    }
                }
            }
        }
        float minRange = a.Gear?.Kit.Role == KitRole.Marksman ? FlowT.OverwatchMinM : 0f;
        float maxRange = AgentFlowReach(a);
        if (_now >= a.Camping.LookUntil)
        {
            _ = a.SimRng.NextFloat();
            float campFallback = WrapAngle(a.Camping.Watch + Math.Clamp(a.SimRng.Gaussian() * 0.45f * a.Mind.ScanHabit, -0.9f, 0.9f));
            a.Camping.Look = PickFlowGlance(a, ref me, position, a.Camping.Watch, minRange, maxRange, fallbackYaw: campFallback);
            a.Camping.LookUntil = _now + a.SimRng.Range(1.2f, 3.5f);
            // From a spot with a long view the eyes are on the ground it
            // watches: down from a roof, up a hill.
            a.Nav.ScanPitch = ScanPitchFor(a, position, me.Z, a.Camping.Look, 25f);
        }
        a.Perception.WatchingHotLane = true;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Camping.Look, a.Nav.ScanPitch);
        // Drifted off the spot (pushed, or after a fight): step back onto it.
        // Unless something stands on the last of it: then here will do.
        if (Vector2.DistanceSquared(position, spot) > 0.6f * 0.6f && Nav.StepOpen(position, me.Z, Vector2.Normalize(spot - position), a.Team))
        {
            a.Intent.Move = Vector2.Normalize(spot - position);
            a.Intent.Speed = 0.5f;
        }
        else if (a.Camping.There)
            ApplyOverwatchStance(a, position, me.Z, a.Camping.Watch);
    }

    internal float OverwatchSpotScore(Agent a, Vector3 groundPos, Vector2? attackObjective = null)
    {
        FlowTuning ft = FlowT;
        Vector3 standEye = groundPos + new Vector3(0f, 0f, EyeHeight);
        Span<float> sectors = stackalloc float[FlowSectors];
        bool hasFlow = FlowView(a.Team, standEye, ft.OverwatchMinM, ft.OverwatchMaxM, sectors);
        float flowSum = 0f, bestW = 0f;
        int bestSec = 0;
        if (hasFlow)
        {
            for (int k = 0; k < FlowSectors; k++)
            {
                flowSum += sectors[k];
                if (sectors[k] > bestW)
                {
                    bestW = sectors[k];
                    bestSec = k;
                }
            }
        }
        float score = 0.25f + MathF.Min(3f, flowSum * 1.5f);
        float checkYaw = YawOfSector(bestSec);

        // Role-aware: attacking marksman overwatch checks line of sight over the target objective or its defence.
        if (attackObjective is { } objPos && a.Objectives.Role == Role.Attacker)
        {
            Vector3 objTarget = new(objPos, ((uint)a.Objectives.Site < (uint)_sites.Length ? _sites[a.Objectives.Site].StandZ : groundPos.Z) + EyeHeight);
            if (Nav.MapLineOfSight(standEye, objTarget))
                score *= 1.5f;
            if (!hasFlow)
                checkYaw = MathF.Atan2(objPos.Y - groundPos.Y, objPos.X - groundPos.X);
        }

        // Cover toward flow: low chest blocked within CoverRayM while higher eye clears -> duck-and-peek cover.
        Vector3 dir = new(MathF.Cos(checkYaw), MathF.Sin(checkYaw), 0f);
        Vector3 crouchEye = groundPos + new Vector3(0f, 0f, EyeHeight * ft.CrouchEyeRatio);
        Vector3 proneEye = groundPos + new Vector3(0f, 0f, EyeHeight * ft.ProneEyeRatio);
        bool standClear = Nav.MapLineOfSight(standEye, standEye + dir * ft.CoverRayM);
        bool proneClear = Nav.MapLineOfSight(proneEye, proneEye + dir * ft.CoverRayM);
        if (standClear && !proneClear)
            score *= 1.35f; // waist/chest cover facing the lane

        if (crouchEye != standEye && !hasFlow && Nav.MapLineOfSight(crouchEye, crouchEye + dir * 20f))
            score *= 1.15f;

        // Avoid perches lying directly inside heavy enemy habit traffic.
        float localHabit = FlowHabitHeat(a.Team, new Vector2(groundPos.X, groundPos.Y));
        score /= 1f + 0.8f * localHabit;
        score *= 1f + ConcealmentSpotBonus(a, groundPos, checkYaw);
        return MathF.Max(0.1f, score);
    }

    internal float ConcealmentSpotBonus(Agent a, Vector3 groundPos, float lookYaw)
    {
        if (_map.Concealment is not { Count: > 0 } cm)
            return 0f;
        bool eligible = a.Gear?.Kit.Role == KitRole.Marksman
            || a.Mind.Archetype is PlayArchetype.Camper or PlayArchetype.Flanker
            || a.Mind.Camper >= 0.55f;
        if (!eligible)
            return 0f;
        ConcealmentTuning ct = ConcealT;
        float cover = MathF.Max(
            cm.ConcealmentAt(groundPos + new Vector3(0f, 0f, ct.CrouchChestHeight)),
            cm.ConcealmentAt(groundPos + new Vector3(0f, 0f, ct.ProneChestHeight)));
        if (cover < 0.25f)
            return 0f;
        Vector3 dir = new(MathF.Cos(lookYaw), MathF.Sin(lookYaw), 0f);
        Vector3 crouchHead = groundPos + new Vector3(0f, 0f, ct.CrouchHeadHeight);
        Vector3 standEye = groundPos + new Vector3(0f, 0f, EyeHeight);
        float outwardT = MathF.Max(
            cm.RayTransmittance(crouchHead, crouchHead + dir * ct.OutwardProbeM),
            cm.RayTransmittance(standEye, standEye + dir * ct.OutwardProbeM));
        if (outwardT < ct.OutwardMinTransmittance)
            return 0f;
        return Math.Clamp(ct.ConcealmentBonus * cover * outwardT, 0f, ct.ConcealmentBonus);
    }

    internal void ApplyOverwatchStance(Agent a, Vector2 position, float z, float lookYaw, Vector3? sightTarget = null)
    {
        FlowTuning ft = FlowT;
        float probeDist = a.Gear?.Kit.Role == KitRole.Marksman ? 40f : 15f;
        Vector2 dir2 = new(MathF.Cos(lookYaw), MathF.Sin(lookYaw));
        Vector2 probeXY = position + dir2 * probeDist;
        Vector3 farTarget = sightTarget ?? new Vector3(
            probeXY.X,
            probeXY.Y,
            (_map.HasGround ? _map.GroundAt(probeXY) : z) + ChestHeight);
        Vector3 standEye = new(position, z + EyeHeight);
        bool standSeesFar = Nav.MapLineOfSight(standEye, farTarget);
        Vector2 nearXY = position + dir2 * ft.CoverRayM;
        Vector3 nearTarget = new(nearXY.X, nearXY.Y, (_map.HasGround ? _map.GroundAt(nearXY) : z) + EyeHeight * ft.CrouchEyeRatio);
        Vector3 checkTarget = standSeesFar ? farTarget : nearTarget;

        bool proneRole = Ctx.BitProne != 0 && (a.Gear?.Kit.Role == KitRole.Marksman || a.Mind.Camper >= 0.7f);
        if (proneRole)
        {
            Vector3 proneEye = new(position, z + EyeHeight * ft.ProneEyeRatio);
            if (Nav.MapLineOfSight(proneEye, checkTarget))
            {
                a.Intent.Prone = true;
                return;
            }
        }
        if (Ctx.BitCrouch != 0 && (a.Gear?.Kit.Role == KitRole.Marksman || a.Mind.Camper >= 0.5f || a.Mind.PatienceTrait > 0f || a.Mind.DisciplineTrait > 0.3f))
        {
            Vector3 crouchEye = new(position, z + EyeHeight * ft.CrouchEyeRatio);
            if (Nav.MapLineOfSight(crouchEye, checkTarget))
                a.Intent.Crouch = true;
        }
    }
}
