using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>A place a team knows an enemy was: seen there, shot from there, or killed a teammate from there.</summary>
    internal struct Contact
    {
        public byte Team;
        public Vector2 Position;
        /// <summary>The height of the floor there; NaN when nobody said.</summary>
        public float Z;
        public double At;
        /// <summary>K3/N4: how many reports of enemy gunfire this place holds (the minimap); 0 for a place only seen.</summary>
        public float Fire;
    }
    /// <summary>How far a contact's pull reaches around it, metres.</summary>
    internal float ContactReach => Scaled(35f);
    /// <summary>How fast a contact goes cold (seconds to fall to a third), and when it is dropped.</summary>
    internal float ContactFade => ByLife(25f);

    internal readonly List<Contact> Contacts = [];

    /// <summary>How much the team's recent contacts pull toward a place: 0 for nothing known, up to 2.</summary>
    internal float HeatAt(byte team, Vector2 position, float z = float.NaN)
    {
        float heat = 0;
        foreach (Contact c in Contacts)
        {
            if (c.Team != team)
                continue;
            float age = (float)(Now - c.At);
            float d2 = ApartSquared(c.Position, c.Z, position, z);
            heat += MathF.Exp(-age / ContactFade - d2 / (ContactReach * ContactReach));
        }
        return MathF.Min(heat, 2f);
    }

    /// <summary>
    /// Whether the team believes an enemy has lately been near a place:
    /// a fresh contact within reach, metres. Players are careful where the
    /// fight has lately been (ShooterModule.Skills.cs Travel jogs there, not sprints).
    /// </summary>
    internal bool ContactNear(byte team, Vector2 position, float reach, float z = float.NaN)
    {
        foreach (Contact c in Contacts)
        {
            if (c.Team != team || Now - c.At > ContactFade)
                continue;
            if (ApartSquared(c.Position, c.Z, position, z) < reach * reach)
                return true;
        }
        return false;
    }
}
