namespace BotBrain.Core.Licensing;

/// <summary>
/// What a program says of its license: a few lines when it starts, one after a match, never during one. Nobody waits for it, and with a
/// license there is only the thanks.
/// </summary>
public static class LicenseNotice
{
    public static string AtStart(LicenseInfo license) => license.Status switch
    {
        LicenseStatus.Valid => $"[{ProductBrand.DisplayName}] Licensed to {license.LicensedTo} ({license.Tier}) — thank you for supporting development!",
        LicenseStatus.Unlicensed => $"""
            [{ProductBrand.DisplayName}] Running unlicensed (all features unlocked on the honor system).
              Enjoying lifelike matches? Support development with a lifetime license:
              {ProductBrand.PurchaseUrl}  (pass --license-key or set {ProductBrand.LicenseEnvVar})
            """,
        _ => $"[{ProductBrand.DisplayName}] license key could not be verified: {license.ErrorDetail} (all features stay unlocked)",
    };

    /// <summary>The line under a finished match's report, or null.</summary>
    public static string? AfterMatch(LicenseInfo license) =>
        license.IsLicensed ? null : $"Unlicensed copy — if this match felt great, support {ProductBrand.DisplayName}: {ProductBrand.PurchaseUrl}";

    /// <summary>What <c>--check-license</c> prints.</summary>
    public static string Status(LicenseInfo license)
    {
        List<string> lines =
        [
            license.Status switch
            {
                LicenseStatus.Valid => "license: valid",
                LicenseStatus.Unlicensed => "license: none (all features are unlocked all the same)",
                LicenseStatus.Expired => "license: expired",
                _ => "license: not valid",
            },
        ];
        if (license.Tier is { } tier)
            lines.AddRange([$"  tier:     {tier}", $"  to:       {license.LicensedTo}", $"  id:       {license.LicenseId}", $"  issued:   {license.IssuedDate:yyyy-MM-dd}",
                $"  good for: {(license.ExpiresDate is { } end ? $"until {end:yyyy-MM-dd}" : "life")}"]);
        if (license.Status != LicenseStatus.Unlicensed)
            lines.Add($"  from:     {license.Source switch { "arg" => "the command line", "env" => "the environment", "file" => "the settings folder", _ => "nowhere" }}");
        if (license.ErrorDetail is { } wrong)
            lines.Add($"  problem:  {wrong}");
        if (LicenseVerifier.IsDevelopmentPublicKey)
            lines.Add("  This build checks licenses with the development key.");
        return string.Join(Environment.NewLine, lines);
    }
}
