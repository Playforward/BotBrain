namespace BotBrain.Core.Licensing;

public enum LicenseStatus
{
    Unlicensed,
    Valid,
    InvalidFormat,
    InvalidSignature,
    Expired,
}

/// <summary>
/// What is known of the license this copy runs under. It is only ever shown: nothing in the program is off, slower or smaller without
/// one, and nothing may ask it before doing its work.
/// </summary>
public sealed record LicenseInfo
{
    public static readonly LicenseInfo Unlicensed = new();

    public LicenseStatus Status { get; init; } = LicenseStatus.Unlicensed;
    public LicenseTier? Tier { get; init; }
    public string? LicenseId { get; init; }
    public string? LicensedTo { get; init; }
    public DateOnly? IssuedDate { get; init; }
    /// <summary>The last day it is good for. Null: for good.</summary>
    public DateOnly? ExpiresDate { get; init; }
    /// <summary>Where the key came from: <c>arg</c>, <c>env</c>, <c>file</c> or <c>none</c>.</summary>
    public string Source { get; init; } = "none";
    /// <summary>What is wrong with the key, for the person who entered it.</summary>
    public string? ErrorDetail { get; init; }

    public bool IsLicensed => Status == LicenseStatus.Valid;
}
