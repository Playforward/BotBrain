using System.Numerics;

namespace BotBrain.BodyKit;

public enum UpAxis
{
    Y,
    Z,
}

public enum Handedness
{
    RightHanded,
    LeftHanded,
}

/// <summary>
/// Generalized coordinate and orientation adapter between a game engine's world
/// space and BotBrain's Z-up right-handed metre space (yaw = 0 along +X, CCW from above).
/// </summary>
public sealed class CoordSpace(
    UpAxis upAxis,
    Handedness handedness = Handedness.RightHanded,
    float unitsPerMetre = 1f,
    float forwardSign = 1f,
    float pitchSign = 1f)
{
    public static CoordSpace YUpMetres { get; } = new(UpAxis.Y, Handedness.RightHanded, 1f);
    public static CoordSpace YUpCentimetres { get; } = new(UpAxis.Y, Handedness.RightHanded, 100f);
    public static CoordSpace ZUpMetres { get; } = new(UpAxis.Z, Handedness.RightHanded, 1f);
    public static CoordSpace ZUpCentimetres { get; } = new(UpAxis.Z, Handedness.RightHanded, 100f);

    public UpAxis Up { get; } = upAxis;
    public Handedness Hand { get; } = handedness;
    public float UnitsPerMetre { get; } = unitsPerMetre > 0 ? unitsPerMetre
        : throw new ArgumentOutOfRangeException(nameof(unitsPerMetre));
    public float ForwardSign { get; } = forwardSign >= 0 ? 1f : -1f;
    public float PitchSign { get; } = pitchSign >= 0 ? 1f : -1f;

    private float YawSign => Hand == Handedness.RightHanded ? 1f : -1f;

    public Vector3 ToBrain(Vector3 game) => Up == UpAxis.Y
        ? new Vector3(game.X / UnitsPerMetre, ForwardSign * game.Z / UnitsPerMetre, game.Y / UnitsPerMetre)
        : new Vector3(game.X / UnitsPerMetre, ForwardSign * game.Y / UnitsPerMetre, game.Z / UnitsPerMetre);

    public Vector3 ToGame(Vector3 brain) => Up == UpAxis.Y
        ? new Vector3(brain.X * UnitsPerMetre, brain.Z * UnitsPerMetre, ForwardSign * brain.Y * UnitsPerMetre)
        : new Vector3(brain.X * UnitsPerMetre, ForwardSign * brain.Y * UnitsPerMetre, brain.Z * UnitsPerMetre);

    public Vector3 ToGame(Vector2 ground, float height) => ToGame(new Vector3(ground.X, ground.Y, height));

    public Vector3 DirectionToGame(Vector3 brain) => Up == UpAxis.Y
        ? new Vector3(brain.X, brain.Z, ForwardSign * brain.Y)
        : new Vector3(brain.X, ForwardSign * brain.Y, brain.Z);

    public Vector3 DirectionToBrain(Vector3 game) => Up == UpAxis.Y
        ? new Vector3(game.X, ForwardSign * game.Z, game.Y)
        : new Vector3(game.X, ForwardSign * game.Y, game.Z);

    public float BrainYaw(Quaternion gameRotation)
    {
        if (gameRotation.LengthSquared() < 1e-6f)
            return 0;
        Quaternion q = Quaternion.Normalize(gameRotation);
        if (Up == UpAxis.Y)
        {
            Vector3 fwd = Vector3.Transform(new Vector3(0, 0, ForwardSign), q);
            float fx = fwd.X;
            float fy = ForwardSign * fwd.Z * YawSign;
            if (fx * fx + fy * fy > 1e-6f)
                return FootBodyMotor.WrapAngle(MathF.Atan2(fy, fx));
            float t = 2f * MathF.Atan2(q.Y, q.W);
            return FootBodyMotor.WrapAngle(MathF.PI / 2f - t * YawSign);
        }
        else
        {
            Vector3 fwd = Vector3.Transform(Vector3.UnitX, q);
            float fx = fwd.X;
            float fy = ForwardSign * fwd.Y * YawSign;
            if (fx * fx + fy * fy > 1e-6f)
                return FootBodyMotor.WrapAngle(MathF.Atan2(fy, fx));
            float t = 2f * MathF.Atan2(q.Z, q.W);
            return FootBodyMotor.WrapAngle(t * YawSign);
        }
    }

    public float BrainPitch(Quaternion gameRotation)
    {
        if (gameRotation.LengthSquared() < 1e-6f)
            return 0;
        Quaternion q = Quaternion.Normalize(gameRotation);
        if (Up == UpAxis.Y)
        {
            Vector3 fwd = Vector3.Transform(new Vector3(0, 0, ForwardSign), q);
            return MathF.Asin(Math.Clamp(fwd.Y, -1f, 1f)) * PitchSign;
        }
        else
        {
            Vector3 fwd = Vector3.Transform(Vector3.UnitX, q);
            return MathF.Asin(Math.Clamp(fwd.Z, -1f, 1f)) * PitchSign;
        }
    }

    public Quaternion GameRotation(float brainYaw, float brainPitch = 0f)
    {
        if (Up == UpAxis.Y)
        {
            float t = (MathF.PI / 2f - brainYaw) * YawSign;
            Quaternion yaw = new(0, MathF.Sin(t / 2f), 0, MathF.Cos(t / 2f));
            if (brainPitch == 0f)
                return yaw;
            Quaternion pitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -brainPitch * PitchSign * ForwardSign);
            return Quaternion.Normalize(yaw * pitch);
        }
        else
        {
            float t = brainYaw * YawSign * ForwardSign;
            Quaternion yaw = new(0, 0, MathF.Sin(t / 2f), MathF.Cos(t / 2f));
            if (brainPitch == 0f)
                return yaw;
            Quaternion pitch = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -brainPitch * PitchSign);
            return Quaternion.Normalize(yaw * pitch);
        }
    }
}
