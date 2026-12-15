using BotBrain.Protocol;

namespace BotBrain.Sandbox;

internal sealed partial class Simulation
{
    public void ApplyChoice(ChoiceReply reply)
    {
        if (reply.Kind == "spawn_point")
        {
            ApplySpawnChoice(reply); // SimSupply.cs
            return;
        }
        if ((Gear is null && Profile is null) || reply.Kind != "loadout" || reply.Slot >= _bots.Count)
            return;
        if (Gear is not null)
            Gear.ChoicesAnswered++;
        else
            Profile!.ChoicesAnswered++;
        _bots[reply.Slot].Loadout = reply.Option;
    }

    public void OfferFirstLoadouts()
    {
        if (Gear is null && Profile is null)
            return;
        foreach (SimPlayer p in _bots)
            OfferLoadout(p);
    }

    public void EquipStanding()
    {
        if (Profile is not null)
        {
            foreach (SimPlayer p in _bots)
                if (p.Alive && p.Loadout >= 0 && p.Loadout != p.Gun)
                {
                    Profile.GunLives[p.Gun]--;
                    TakeGun(p, p.Loadout);
                }
            return;
        }
        if (Gear is null)
            return;
        foreach (SimPlayer p in _bots)
        {
            if (!p.Alive)
                continue;
            if (p.Worn >= 0)
                Gear.LoadoutLives[p.Worn]--;
            Gear.Equip(p);
        }
    }

    private void OfferLoadout(SimPlayer p)
    {
        if (Gear is null)
        {
            PendingChoices.Add(Profile!.Choice(p.Slot, p.Loadout));
            Profile.ChoicesSent++;
            return;
        }
        PendingChoices.Add(Gear.Choice(p));
        Gear.ChoicesSent++;
    }

    private void TakeGun(SimPlayer p, int gun)
    {
        p.Gun = gun;
        Profile!.GunLives[gun]++;
        p.Ammo = Profile.File.Guns[gun].Item.Mag;
        p.Reserve = Profile.File.Guns[gun].Item.Mag * Profile.File.Guns[gun].ReserveMags;
        p.BurstLeft = 0;
        p.ReloadTimer = 0;
    }
}
