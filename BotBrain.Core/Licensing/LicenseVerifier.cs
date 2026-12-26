using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BotBrain.Core.Licensing;

/// <summary>
/// Reads a license key and checks who signed it, with nothing but the public key below: no network, ever.
/// <para>A key is <c>LIC1-&lt;payload&gt;.&lt;signature&gt;</c>, both base64url. The payload is JSON (<c>v</c>, <c>id</c>, <c>t</c>, <c>to</c>,
/// <c>iat</c>, perhaps <c>exp</c>); the signature is ECDSA P-256 over SHA-256 of everything before the dot, 64 bytes.</para>
/// </summary>
public static class LicenseVerifier
{
    /// <summary>The longest name on a license.</summary>
    public const int MaxNameLength = 64;
    private const int MaxKeyLength = 4096;

    /// <summary>For trying things out. Its private half is not secret enough to sell anything with.</summary>
    private const string DevelopmentPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEKIG4QOs1cgaW2d3I2oXSrCOV0jpC
        x0DQvW6AMHM7thrDfljiV01xemYFrVt/wkDKxCaZDqAmiBhNzzkECerL9g==
        -----END PUBLIC KEY-----
        """;

    // TODO(release): replace with offline-generated production public key before first paid release
    // ("keygen init" in tools/license-keygen prints the lines to put here).
    /// <summary>The key licenses are checked with.</summary>
    public static readonly string PublicKeyPem = DevelopmentPublicKeyPem;

    /// <summary>Whether this build still checks licenses with the development key.</summary>
    public static bool IsDevelopmentPublicKey => PublicKeyPem == DevelopmentPublicKeyPem;

    /// <summary>Checks a key against this build's public key. Never throws: what is wrong is in the answer.</summary>
    public static LicenseInfo Verify(string key) => Verify(key, PublicKeyPem);

    /// <inheritdoc cref="Verify(string)"/>
    public static LicenseInfo Verify(string key, string publicKeyPem, DateOnly? now = null)
    {
        // A key out of a mail comes with line breaks, spaces and invisible characters in it.
        string clean = Clean(key);
        if (clean.Length == 0)
            return Bad("no key was given");
        string[] prefixes = [ProductBrand.LicenseKeyPrefix, .. ProductBrand.LegacyLicenseKeyPrefixes];
        if (prefixes.FirstOrDefault(p => clean.StartsWith(p + "-", StringComparison.Ordinal)) is not { } prefix)
            return Bad($"a license key begins with {ProductBrand.LicenseKeyPrefix}-");
        int dot = clean.IndexOf('.');
        if (clean.Length > MaxKeyLength || dot < 0 || dot != clean.LastIndexOf('.')
            || Decode(clean.AsSpan(prefix.Length + 1, dot - prefix.Length - 1)) is not { Length: > 0 } payload || Decode(clean.AsSpan(dot + 1)) is not { Length: 64 } signature)
            return Bad("the key is not complete: copy all of it, from " + ProductBrand.LicenseKeyPrefix + "- to the end");

        try
        {
            using ECDsa signer = ECDsa.Create();
            signer.ImportFromPem(publicKeyPem);
            if (!signer.VerifyData(Encoding.ASCII.GetBytes(clean[..dot]), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return Bad("the key's signature does not match: a character may have been lost or changed on the way", LicenseStatus.InvalidSignature);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            return Bad("this build cannot check signatures: " + e.Message, LicenseStatus.InvalidSignature);
        }
        return Read(payload, now ?? DateOnly.FromDateTime(DateTime.UtcNow));
    }

    private static LicenseInfo Read(byte[] payload, DateOnly today)
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(payload);
            JsonElement root = json.RootElement;
            if (root.GetProperty("v").GetInt32() != 1)
                return Bad("the key is of a newer kind: it needs a newer version of this program");
            LicenseInfo info = new()
            {
                Status = LicenseStatus.Valid,
                LicenseId = Label(root.GetProperty("id").GetString()),
                Tier = root.GetProperty("t").GetString() switch
                {
                    "personal" => LicenseTier.Personal,
                    "supporter" => LicenseTier.Supporter,
                    "commercial" => LicenseTier.Commercial,
                    string other => throw new FormatException("there is no license called " + Label(other)),
                    null => throw new FormatException("the key does not say what license it is"),
                },
                LicensedTo = Label(root.GetProperty("to").GetString()),
                IssuedDate = Day(root.GetProperty("iat")),
                ExpiresDate = root.TryGetProperty("exp", out JsonElement exp) ? Day(exp) : null,
            };
            return info.ExpiresDate < today ? info with { Status = LicenseStatus.Expired, ErrorDetail = $"the license ended on {info.ExpiresDate:yyyy-MM-dd}" } : info;
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            return Bad(e is FormatException ? e.Message : "the key cannot be read");
        }

        static DateOnly Day(JsonElement e) => DateOnly.TryParseExact(e.GetString(), "yyyy-MM-dd", out DateOnly d) ? d : throw new FormatException("the key has a date that is none");
    }

    /// <summary>A name as it may be shown on a line of its own: no control characters, not too long.</summary>
    public static string Label(string? text)
    {
        StringBuilder clean = new();
        foreach (Rune r in (text ?? "").EnumerateRunes())
        {
            // Nor the characters that turn the direction of writing round, or cannot be seen.
            if (Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
                continue;
            if (clean.Length + r.Utf16SequenceLength > MaxNameLength)
                break;
            clean.Append(r);
        }
        return clean.ToString().Trim();
    }

    /// <summary>A key as it was made, out of one as it was pasted.</summary>
    public static string Clean(string? key) =>
        string.Concat((key ?? "").Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format));

    private static byte[]? Decode(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return null;
        try
        {
            return Base64Url.DecodeFromChars(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static LicenseInfo Bad(string detail, LicenseStatus status = LicenseStatus.InvalidFormat) => new() { Status = status, ErrorDetail = detail };
}
