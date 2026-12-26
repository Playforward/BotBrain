using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Core.Licensing;

namespace LicenseKeygen;

/// <summary>Makes license keys. <see cref="LicenseVerifier"/> says what is in one.</summary>
public static class Keygen
{
    public const string Usage = """
        keygen: makes the license keys the brain checks. Keep the private key off every server that does not need it.
          keygen init --out PRIVATE.pem --pub PUBLIC.pem
                 a new pair of keys, and the lines to put into LicenseVerifier.cs. Never writes over a file
          keygen mint --key PRIVATE.pem --tier personal|supporter|commercial --to "NAME" [--id ID] [--exp YYYY-MM-DD] [--json]
                 a license key. Without --exp it is good for life
          keygen verify --pub PUBLIC.pem --license KEY
                 what a key says, and whether it was signed with that pair (exit code 0) or not (1)
        """;

    /// <summary>A signed key.</summary>
    public static string Mint(string privateKeyPem, LicenseTier tier, string to, string id, DateOnly issued, DateOnly? expires = null, string? prefix = null)
    {
        string name = LicenseVerifier.Label(to), number = LicenseVerifier.Label(id);
        if (name.Length == 0 || number.Length == 0)
            throw new FormatException("a license needs a name and an id");
        using MemoryStream payload = new();
        using (Utf8JsonWriter json = new(payload, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            // Always in this order: the same license comes to the same bytes.
            json.WriteStartObject();
            json.WriteNumber("v", 1);
            json.WriteString("id", number);
            json.WriteString("t", tier.ToString().ToLowerInvariant());
            json.WriteString("to", name);
            json.WriteString("iat", issued.ToString("yyyy-MM-dd"));
            if (expires is { } end)
                json.WriteString("exp", end.ToString("yyyy-MM-dd"));
            json.WriteEndObject();
        }
        string signed = $"{prefix ?? ProductBrand.LicenseKeyPrefix}-{Base64Url.EncodeToString(payload.ToArray())}";
        using ECDsa signer = ECDsa.Create();
        signer.ImportFromPem(privateKeyPem);
        if (signer.KeySize != 256)
            throw new FormatException("the private key is not a P-256 key");
        return signed + "." + Base64Url.EncodeToString(signer.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    /// <summary>A new pair: the private key and the public one, as PEM.</summary>
    public static (string Private, string Public) NewPair()
    {
        using ECDsa pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (pair.ExportPkcs8PrivateKeyPem(), pair.ExportSubjectPublicKeyInfoPem());
    }

    public static int Run(string[] args, TextWriter say, TextWriter complain)
    {
        try
        {
            if (args is [] or ["--help"] or ["-h"])
            {
                say.WriteLine(Usage);
                return args.Length == 0 ? 2 : 0;
            }
            return args[0] switch
            {
                "init" => Init(Flags(args, "--out", "--pub"), say),
                "mint" => Mint(Flags(args, "--key", "--tier", "--to", "--id", "--exp", "--json"), say),
                "verify" => Verify(Flags(args, "--pub", "--license"), say),
                _ => throw new FormatException($"there is no \"{args[0]}\" (init, mint or verify)"),
            };
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            complain.WriteLine("keygen: " + e.Message);
            return 2;
        }
    }

    private static int Init(Dictionary<string, string> flags, TextWriter say)
    {
        string secret = Need(flags, "--out"), open = Need(flags, "--pub");
        (string privatePem, string publicPem) = NewPair();
        // A key that licenses were sold with must not be lost to a second "init".
        FileStreamOptions options = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        using (StreamWriter to = new(open, options))
            to.WriteLine(publicPem);
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (StreamWriter to = new(secret, options))
            to.WriteLine(privatePem);
        say.WriteLine($"""
            The private key is in {secret}: keep a copy somewhere safe, and never put it into a repository.
            For LicenseVerifier.cs, in place of "PublicKeyPem = DevelopmentPublicKeyPem;":

                public static readonly string PublicKeyPem = {"\"\"\""}
            {string.Join(Environment.NewLine, publicPem.Split('\n').Select(l => "        " + l.TrimEnd()))}
                    {"\"\"\""};
            """);
        return 0;
    }

    private static int Mint(Dictionary<string, string> flags, TextWriter say)
    {
        string named = Need(flags, "--tier");
        if (named is not ("personal" or "supporter" or "commercial"))
            throw new FormatException($"there is no tier \"{named}\" (personal, supporter or commercial)");
        LicenseTier tier = Enum.Parse<LicenseTier>(named, ignoreCase: true);
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        DateOnly? end = !flags.TryGetValue("--exp", out string? exp) ? null
            : DateOnly.TryParseExact(exp, "yyyy-MM-dd", out DateOnly day) ? day : throw new FormatException("--exp needs a date such as 2030-12-31");
        string id = flags.GetValueOrDefault("--id") ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)), to = Need(flags, "--to");
        string key = Mint(File.ReadAllText(Need(flags, "--key")), tier, to, id, today, end);
        say.WriteLine(!flags.ContainsKey("--json") ? key : JsonSerializer.Serialize(new
        {
            key,
            id = LicenseVerifier.Label(id),
            tier = named,
            to = LicenseVerifier.Label(to),
            issued = today.ToString("yyyy-MM-dd"),
            expires = end?.ToString("yyyy-MM-dd"),
        }));
        return 0;
    }

    private static int Verify(Dictionary<string, string> flags, TextWriter say)
    {
        LicenseInfo found = LicenseVerifier.Verify(Need(flags, "--license"), File.ReadAllText(Need(flags, "--pub")));
        say.WriteLine(found.Status == LicenseStatus.Valid
            ? $"valid: {found.Tier}, to {found.LicensedTo}, id {found.LicenseId}, issued {found.IssuedDate:yyyy-MM-dd}, {(found.ExpiresDate is { } end ? $"until {end:yyyy-MM-dd}" : "for life")}"
            : $"{found.Status}: {found.ErrorDetail}");
        return found.IsLicensed ? 0 : 1;
    }

    private static string Need(Dictionary<string, string> flags, string name) =>
        flags.TryGetValue(name, out string? value) && value.Length > 0 ? value : throw new FormatException($"{name} is missing");

    private static Dictionary<string, string> Flags(string[] args, params string[] known)
    {
        Dictionary<string, string> flags = [];
        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            if (!known.Contains(name))
                throw new FormatException($"{args[0]} has no {name}");
            flags[name] = name == "--json" ? "" : i + 1 < args.Length ? args[++i] : throw new FormatException($"{name} needs a value");
        }
        return flags;
    }
}
