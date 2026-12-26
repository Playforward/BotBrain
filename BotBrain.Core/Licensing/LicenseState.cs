using System.Text.Json;

namespace BotBrain.Core.Licensing;

/// <summary>The license as it is now: a key may be entered while the program runs. Read from any thread.</summary>
/// <param name="now">What was found at the start.</param>
/// <param name="publicKeyPem">What keys are checked with; null: this build's own.</param>
/// <param name="keep">Keeps a good key for the next start; null: it is only good until then.</param>
public sealed class LicenseState(LicenseInfo now, string? publicKeyPem = null, Action<string>? keep = null)
{
    private volatile LicenseInfo _now = now;

    public LicenseInfo Current => _now;

    /// <summary>What <see cref="LicenseLoader"/> finds, and keeps what is entered later.</summary>
    public static LicenseState FromSettings(string? key = null, string? file = null) => new(LicenseLoader.Load(key, file), null, k => LicenseLoader.SaveToConfigFile(k));

    /// <summary>
    /// Takes a key, if it is good. A bad one changes nothing. <paramref name="kept"/> is false when it could not be kept for the next start.
    /// </summary>
    public LicenseInfo Activate(string key, out bool kept)
    {
        kept = false;
        LicenseInfo found = LicenseVerifier.Verify(key, publicKeyPem ?? LicenseVerifier.PublicKeyPem);
        if (!found.IsLicensed)
            return found;
        try
        {
            keep?.Invoke(LicenseVerifier.Clean(key));
            kept = keep is not null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return _now = found with { Source = kept ? "file" : "none" };
    }

    /// <summary>What <c>GET /license</c> answers. Never the key itself.</summary>
    internal byte[] ToJson(bool? kept = null)
    {
        LicenseInfo l = _now;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            product = ProductBrand.DisplayName,
            licensed = l.IsLicensed,
            status = JsonNamingPolicy.KebabCaseLower.ConvertName(l.Status.ToString()),
            tier = l.Tier?.ToString().ToLowerInvariant(),
            licensedTo = l.LicensedTo,
            issuedDate = l.IssuedDate?.ToString("yyyy-MM-dd"),
            purchaseUrl = ProductBrand.PurchaseUrl,
            commercialUrl = ProductBrand.CommercialUrl,
            canActivate = true,
            kept,
        }, s_json);
    }

    private static readonly JsonSerializerOptions s_json = new();
}
