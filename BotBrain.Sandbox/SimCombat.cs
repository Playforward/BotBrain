using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

internal sealed partial class Simulation
{
    public const float BurstGapS = 0.08f;
    private readonly List<(SimPlayer Victim, float Amount)> _pelletHits = [];

    public void StrikeLanded(Vector3 at, float radius, byte team) => Interacts?.Demolition?.StrikeLanded(at, radius, team, _actEvents);

    public void Hurt(SimPlayer victim, SimPlayer by, float amount) => Damage(victim, by, amount);

    public void HurtVehicle(SandboxVehicles.SimVehicle v, float amount, SimPlayer by) => Vehicles?.Hurt(v, amount, by, _actEvents, Damage);

    private void Weapon(SimPlayer p)
    {
        p.FireCooldown -= Dt;
        GunSpread spread = Profile is null ? GunSpread.Rifle : Profile.Spreads[p.Gun];
        p.Spread = spread.Settle(p.Spread, p.Velocity.Length() / FootMove.WalkMS, Dt);
        if (ExtendedVerbs && p.SwapBusyTimer > 0)
            return;
        if (ExtendedVerbs && (p.Held & BitSwapWeapon) != 0 && p.SwapCooldown <= 0)
        {
            p.UsingSidearm = !p.UsingSidearm;
            p.SwapBusyTimer = 0.45f;
            p.SwapCooldown = 0.9f;
            p.ReloadTimer = 0;
            p.BurstLeft = 0;
            p.WeaponSwaps++;
            return;
        }
        if (ExtendedVerbs && (p.Held & BitMelee) != 0 && p.MeleeCooldown <= 0)
        {
            p.MeleeCooldown = 0.9f;
            p.Melees++;
            Vector2 fwd = new(MathF.Cos(p.Yaw), MathF.Sin(p.Yaw));
            SimPlayer? best = null;
            float bestDist = 2.4f;
            foreach (SimPlayer q in Players)
            {
                if (!q.Alive || q.Team == p.Team || q == p)
                    continue;
                Vector2 d = q.Position - p.Position;
                float dist = d.Length();
                if (dist > bestDist || dist < 1e-4f)
                    continue;
                if (Vector2.Dot(d / dist, fwd) > 0.65f && MathF.Abs(q.Z - p.Z) < 1.8f)
                {
                    bestDist = dist;
                    best = q;
                }
            }
            if (best is not null)
            {
                p.Hits++;
                Damage(best, p, 60f);
            }
            return;
        }
        int magazine = p.UsingSidearm ? 12 : Profile is null ? Magazine : Profile.File.Guns[p.Gun].Item.Mag;
        if (Gear is not null && Now < p.BusyUntil)
            return;
        if (Gear is not null && Gear.Launcher(p, Now, Map, Players, (p.Held & BitFire) != 0))
            return;
        if (p.ReloadTimer > 0)
        {
            p.ReloadTimer -= Dt;
            if (p.ReloadTimer <= 0)
            {
                if (p.UsingSidearm)
                {
                    int take = Math.Min(magazine - p.SidearmAmmo, p.SidearmReserve);
                    p.SidearmAmmo += take;
                    p.SidearmReserve -= take;
                }
                else
                {
                    int take = Math.Min(magazine - p.Ammo, p.Reserve);
                    p.Ammo += take;
                    p.Reserve -= take;
                }
            }
            return;
        }
        int currentAmmo = p.UsingSidearm ? p.SidearmAmmo : p.Ammo;
        int currentReserve = p.UsingSidearm ? p.SidearmReserve : p.Reserve;
        if ((p.Held & BitReload) != 0 && currentAmmo < magazine && currentReserve > 0)
        {
            p.ReloadTimer = p.UsingSidearm ? 1.6f : Profile is null ? 2.4f : Profile.File.Guns[p.Gun].Item.ReloadS;
            p.BurstLeft = 0;
            return;
        }
        if (Profile is not null && !p.UsingSidearm)
        {
            if (((p.Held & BitFire) != 0 || p.BurstLeft > 0) && p.FireCooldown <= 0 && p.Ammo > 0 && !p.Sprinting)
                FireProfiled(p);
            return;
        }
        if ((p.Held & BitFire) != 0 && p.FireCooldown <= 0 && currentAmmo > 0 && !p.Sprinting)
            Fire(p);
    }

    private void Fire(SimPlayer p)
    {
        if (p.UsingSidearm)
        {
            p.SidearmAmmo--;
            p.FireCooldown = 0.20f;
        }
        else
        {
            p.Ammo--;
            p.FireCooldown = 0.1f;
        }
        p.Shots++;
        p.FiredThisTick = true;
        Vector2 off = GunSpread.Rifle.Scatter(p.Spread, _rng.NextFloat(), _rng.NextFloat());
        if (p.Aiming)
            off *= 0.55f;
        else if (p.Prone)
            off *= 0.65f;
        else if (p.Crouched)
            off *= 0.80f;
        p.Spread = MathF.Min(1f, p.Spread + GunSpread.Rifle.PerShot);
        float maxRange = p.UsingSidearm ? 40f : 150f;
        SimPlayer? hit = Trace(p, p.Yaw + off.X, p.Pitch + off.Y, maxRange, out float hitHeight, out _);
        Events.Add(new EventRecord { Kind = EventKind.Shot, A = p.Id, X = p.Position.X, Y = p.Position.Y, Z = p.Z + EyeOf(p) });
        if (hit is not null)
        {
            p.Hits++;
            float dmg = p.UsingSidearm ? 22f : 25f;
            if (hit.Alive)
                Damage(hit, p, hitHeight > HeadOf(hit) ? dmg * 2f : dmg);
            else
                DamageDowned(hit, dmg); // a body on the ground: adds up to the finishing threshold
        }
        if (ExtendedVerbs)
        {
            float pitchDeg = p.UsingSidearm ? 0.25f : RifleRecoilPitchDeg;
            float yawDeg = p.UsingSidearm ? 0.10f : RifleRecoilYawDeg;
            p.Pitch += pitchDeg * (MathF.PI / 180f);
            p.Yaw += _rng.Gaussian() * yawDeg * (MathF.PI / 180f);
        }
        else
        {
            p.Pitch += 0.006f;
            p.Yaw += _rng.Gaussian() * 0.003f;
        }
    }

    private SimPlayer? Trace(SimPlayer p, float yaw, float pitch, float range, out float hitHeight, out float distance)
    {
        Vector2 direction = new(MathF.Cos(yaw), MathF.Sin(yaw));
        float slope = MathF.Tan(pitch);
        float reach;
        if (Map.Mesh is { } mesh)
        {
            Vector3 aim = Vector3.Normalize(new Vector3(direction, slope));
            float hitAt = mesh.Raycast(new Vector3(p.Position, p.Z + EyeOf(p)), aim, range);
            reach = hitAt * MathF.Sqrt(aim.X * aim.X + aim.Y * aim.Y);
        }
        else
        {
            reach = Map.Raycast(p.Position, direction, range);
        }
        SimPlayer? hit = null;
        hitHeight = 0;
        foreach (SimPlayer q in Players)
        {
            // The downed lie on the ground and can still be shot: damage while down finishes them (the reference game).
            if (!(q.Alive || q.Downed) || q.Team == p.Team || SandboxVehicles.Enclosed(q))
                continue;
            Vector2 d = q.Position - p.Position;
            float along = Vector2.Dot(d, direction);
            if (along <= 0 || along >= reach || d.LengthSquared() - along * along > GridMap.AgentRadius * GridMap.AgentRadius)
                continue;
            float height = p.Z + EyeOf(p) + slope * along - q.Z;
            if (height < 0 || height > (q.Downed ? DownedBodyHeight : TallOf(q)))
                continue;
            reach = along;
            hit = q;
            hitHeight = height;
        }
        distance = reach;
        return hit;
    }

    private void FireProfiled(SimPlayer p)
    {
        SandboxProfile profile = Profile!;
        SandboxProfile.GunSpec gun = profile.File.Guns[p.Gun];
        GunSpread spread = profile.Spreads[p.Gun];
        p.Ammo--;
        p.Shots++;
        profile.GunShots[p.Gun]++;
        p.FiredThisTick = true;
        float interval = 1f / MathF.Max(0.1f, gun.Item.RoundsPerS);
        if (gun.Burst > 1)
        {
            if (p.BurstLeft == 0)
                p.BurstLeft = gun.Burst;
            p.BurstLeft--;
            p.FireCooldown = p.BurstLeft > 0 ? BurstGapS : MathF.Max(BurstGapS, gun.Burst * interval - (gun.Burst - 1) * BurstGapS);
        }
        else
            p.FireCooldown = interval;
        _pelletHits.Clear();
        for (int i = 0; i < Math.Max(1, gun.Pellets); i++)
        {
            Vector2 off = spread.Scatter(p.Spread, _rng.NextFloat(), _rng.NextFloat());
            SimPlayer? hit = Trace(p, p.Yaw + off.X, p.Pitch + off.Y, gun.MaxM, out float height, out float distance);
            if (hit is null)
                continue;
            float amount = SandboxProfile.DamageAt(gun, distance) * (height > HeadOf(hit) ? gun.Head : 1f);
            int at = _pelletHits.FindIndex(h => h.Victim == hit);
            if (at < 0)
                _pelletHits.Add((hit, amount));
            else
                _pelletHits[at] = (hit, _pelletHits[at].Amount + amount);
        }
        p.Spread = MathF.Min(1f, p.Spread + spread.PerShot);
        Events.Add(new EventRecord { Kind = EventKind.Shot, A = p.Id, X = p.Position.X, Y = p.Position.Y, Z = p.Z + EyeOf(p) });
        if (_pelletHits.Count > 0)
        {
            p.Hits++;
            profile.GunHits[p.Gun]++;
        }
        foreach ((SimPlayer victim, float amount) in _pelletHits)
            if (victim.Alive)
                Damage(victim, p, amount);
            else if (victim.Downed)
                DamageDowned(victim, amount);
        p.Pitch += 0.006f;
        p.Yaw += _rng.Gaussian() * 0.003f;
    }

    /// <summary>How high a body lying on the ground stands, metres [guess].</summary>
    private const float DownedBodyHeight = 0.6f;

    /// <summary>Finished off (the reference game): damage to the downed adds up, and at the finishing threshold they die for good (no revive), as when they bleed out.</summary>
    private void DamageDowned(SimPlayer victim, float amount)
    {
        if (Gear?.File.Downed is not { } rules)
            return;
        victim.DownDamage += amount;
        if (victim.DownDamage >= rules.FinishDamage && victim.BleedAt > Now)
        {
            victim.BleedAt = Now;
            FinishedOff++;
        }
    }

    /// <summary>The downed finished off by gunfire.</summary>
    public int FinishedOff;

    private void Damage(SimPlayer victim, SimPlayer attacker, float amount)
    {
        victim.Health -= amount;
        victim.SinceDamage = 0;
        Vector2 toward = attacker.Position - victim.Position;
        if (toward.LengthSquared() > 1e-6f)
            toward = Vector2.Normalize(toward);
        Events.Add(new EventRecord { Kind = EventKind.Damage, A = victim.Id, B = attacker.Id, X = toward.X, Y = toward.Y, Value = amount });
        if (victim.Health > 0)
            return;
        victim.Alive = false;
        SandboxVehicles.Vacate(victim);
        victim.RespawnTimer = Profile?.File.RespawnS ?? 5f;
        victim.Deaths++;
        if (Profile is not null)
        {
            Profile.BodyDeaths[victim.Body]++;
            if (attacker.Gun >= 0)
            {
                Profile.GunKills[attacker.Gun]++;
                Profile.BodyKills[attacker.Body]++;
            }
        }
        victim.HealLeft = 0;
        bool down = Gear?.File.Downed is { } rules && amount < rules.FinishDamage;
        if (down)
        {
            victim.Downed = true;
            victim.BleedAt = Now + Gear!.File.Downed!.BleedS;
            victim.DownDamage = 0;
            Gear.Downs++;
            if (victim.Kind == PlayerKind.Bot)
            {
                int team = Math.Min((int)victim.Team, _nextWave.Length - 1);
                PendingPhases.Add(new PhaseMessage { Phase = "downed", Slot = victim.Slot, RespawnInS = Waves is null ? null : MathF.Max(0, _nextWave[team] - Now) });
            }
        }
        else if ((Gear is not null || Profile is not null) && victim.Kind == PlayerKind.Bot)
            OfferLoadout(victim);
        if (!down)
            OfferSpawn(victim); // SimSupply.cs
        attacker.Kills++;
        Events.Add(new EventRecord { Kind = EventKind.Death, A = victim.Id, B = attacker.Id, C = 1 });
    }

    /// <summary>Players who gave up on their feet, stranded with no way on, and came back in.</summary>
    public int GaveUpStanding { get; private set; }

    /// <summary>A player on its feet gives up: out by its own hand, and back in with the next spawn.</summary>
    private void GiveUpStanding(SimPlayer p)
    {
        GaveUpStanding++;
        p.Alive = false;
        p.Velocity = default;
        SandboxVehicles.Vacate(p);
        p.RespawnTimer = Profile?.File.RespawnS ?? 5f;
        p.Deaths++;
        OfferSpawn(p); // SimSupply.cs
        Events.Add(new EventRecord { Kind = EventKind.Death, A = p.Id, B = p.Id, C = 0 });
    }
}
