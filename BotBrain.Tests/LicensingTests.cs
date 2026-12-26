using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Core.Licensing;
using BotBrain.Host;
using LicenseKeygen;

namespace BotBrain.Tests;

public sealed class LicensingTests : IDisposable
{
    private static readonly (string Private, string Public) s_pair = Keygen.NewPair();
    private static readonly DateOnly s_day = new(2026, 1, 2);
    private readonly string _folder = Directory.CreateTempSubdirectory("bb-license-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static string Key(LicenseTier tier = LicenseTier.Supporter, string to = "Alex", DateOnly? expires = null, string? prefix = null) =>
        Keygen.Mint(s_pair.Private, tier, to, "2026-0001", s_day, expires, prefix);
    private static LicenseInfo Check(string key, DateOnly? now = null) => LicenseVerifier.Verify(key, s_pair.Public, now);

    [Theory]
    [InlineData(LicenseTier.Personal)]
    [InlineData(LicenseTier.Supporter)]
    [InlineData(LicenseTier.Commercial)]
    public void A_key_that_was_made_is_good(LicenseTier tier)
    {
        string key = Key(tier, "Indie Stüdio \"LLC\" 工房");
        Assert.Matches("^LIC1-[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]{86}$", key);
        LicenseInfo info = Check(key);
        Assert.Equal(new LicenseInfo { Status = LicenseStatus.Valid, Tier = tier, LicenseId = "2026-0001", LicensedTo = "Indie Stüdio \"LLC\" 工房", IssuedDate = s_day }, info);
        Assert.True(info.IsLicensed);
    }

    [Fact]
    public void Pasted_out_of_a_mail()
    {
        string key = Key();
        Assert.True(Check($"  \r\n{key[..20]}\r\n  {key[20..60]}\n\t{key[60..]} \u200B\uFEFF\n").IsLicensed);
    }

    [Fact]
    public void A_changed_key_is_not_good()
    {
        string key = Key();
        int dot = key.IndexOf('.');
        // Every place in it, not one: none may slip through as good.
        for (int i = "LIC1-".Length; i < key.Length; i++)
        {
            if (i == dot)
                continue;
            string changed = key[..i] + (key[i] == 'A' ? 'B' : 'A') + key[(i + 1)..];
            LicenseStatus status = Check(changed).Status;
            // The last letter of either part holds bits that stand for nothing; a letter wrong there may not even be base64.
            if (i == dot - 1 || i == key.Length - 1)
                Assert.Contains(status, (LicenseStatus[])[LicenseStatus.InvalidSignature, LicenseStatus.InvalidFormat]);
            else
                Assert.Equal(LicenseStatus.InvalidSignature, status);
        }
        Assert.Equal(LicenseStatus.InvalidSignature, LicenseVerifier.Verify(key, Keygen.NewPair().Public).Status);
        Assert.Equal(LicenseStatus.InvalidSignature, LicenseVerifier.Verify(key).Status);       // this build's own key did not sign it
        Assert.Equal(LicenseStatus.InvalidSignature, LicenseVerifier.Verify(key, "no key at all").Status);
    }

    [Fact]
    public void What_it_begins_with_is_signed_too()
    {
        // Were "LIC2" another kind of key one day, one of these could not be passed off as it, nor the other way round.
        Assert.Equal(LicenseStatus.InvalidSignature, Check("LIC1" + Key(prefix: "LIC2")[4..]).Status);
        Assert.Equal(LicenseStatus.InvalidFormat, Check(Key(prefix: "LIC2")).Status);
    }

    [Fact]
    public void Some_end_and_most_do_not()
    {
        string key = Key(expires: new(2026, 6, 30));
        Assert.Equal(LicenseStatus.Valid, Check(key, new(2026, 6, 30)).Status);
        LicenseInfo after = Check(key, new(2026, 7, 1));
        Assert.Equal((LicenseStatus.Expired, "the license ended on 2026-06-30", "Alex"), (after.Status, after.ErrorDetail, after.LicensedTo));
        Assert.Equal(LicenseStatus.Valid, Check(Key(), new(2999, 1, 1)).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("hello")]
    [InlineData("LIC1-")]
    [InlineData("LIC1-.")]
    [InlineData("LIC1-abc")]
    [InlineData("LIC1-abc.def")]
    [InlineData("LIC1-a b c.!!!")]
    [InlineData("LIC1-YQ.YQ.YQ")]
    [InlineData("lic1-YQ.YQ")]
    [InlineData("BB1-YQ.YQ")]
    [InlineData("\0\u0001\ud800")]
    public void Anything_else_is_refused_quietly(string? text)
    {
        LicenseInfo info = Check(text!);
        Assert.Equal(LicenseStatus.InvalidFormat, info.Status);
        Assert.False(string.IsNullOrEmpty(info.ErrorDetail));
    }

    [Fact]
    public void Noise_never_throws()
    {
        Random random = new(5);
        byte[] bytes = new byte[300];
        for (int i = 0; i < 2000; i++)
        {
            random.NextBytes(bytes);
            string text = i % 2 == 0 ? Encoding.Latin1.GetString(bytes) : "LIC1-" + Convert.ToBase64String(bytes, 0, random.Next(200)).TrimEnd('=') + "." + Convert.ToBase64String(bytes, 0, 64).TrimEnd('=');
            Assert.False(Check(text).IsLicensed);
        }
        Assert.False(Check("LIC1-" + new string('A', 5_000_000) + ".A").IsLicensed);
    }

    [Theory]
    [InlineData("""{"v":2,"id":"1","t":"personal","to":"A","iat":"2026-01-01"}""", "newer version")]
    [InlineData("""{"v":1,"id":"1","t":"emperor","to":"A","iat":"2026-01-01"}""", "no license called emperor")]
    [InlineData("""{"v":1,"id":"1","t":"personal","to":"A","iat":"yesterday"}""", "a date that is none")]
    [InlineData("""{"v":1,"id":"1","t":"personal","iat":"2026-01-01"}""", "cannot be read")]
    [InlineData("""[1]""", "cannot be read")]
    [InlineData("""{"v":1""", "cannot be read")]
    public void Signed_but_senseless(string payload, string problem)
    {
        string signed = "LIC1-" + System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));
        using System.Security.Cryptography.ECDsa signer = System.Security.Cryptography.ECDsa.Create();
        signer.ImportFromPem(s_pair.Private);
        LicenseInfo info = Check(signed + "." + System.Buffers.Text.Base64Url.EncodeToString(signer.SignData(Encoding.ASCII.GetBytes(signed), System.Security.Cryptography.HashAlgorithmName.SHA256)));
        Assert.Equal(LicenseStatus.InvalidFormat, info.Status);
        Assert.Contains(problem, info.ErrorDetail);
    }

    [Fact]
    public void A_name_stays_on_its_line()
    {
        Assert.Equal("Alextwo", LicenseVerifier.Label("Alex\r\n\u001b\u202Etwo"));
        Assert.Equal(64, LicenseVerifier.Label(new string('x', 100)).Length);
        Assert.Equal(63, LicenseVerifier.Label(new string('x', 63) + "😀").Length);      // not half of a character
        Assert.Throws<FormatException>(() => Key(to: "\n"));
    }

    // ---------- where the key comes from ----------

    [Fact]
    public void The_command_line_then_the_environment_then_the_folder()
    {
        string arg = Key(to: "arg"), env = Key(to: "env"), kept = Key(to: "kept"), file = Path.Combine(_folder, "given.txt"), config = Path.Combine(_folder, "settings", "license.key");
        File.WriteAllText(file, Key(to: "given") + "\n");
        string Found(string? key, string? path, string? environment)
        {
            LicenseInfo i = LicenseLoader.Load(key, path, s_pair.Public, environment, config);
            return $"{i.Source} {i.LicensedTo ?? i.Status.ToString()}";
        }
        Assert.Equal("none Unlicensed", Found(null, null, null));
        Assert.Equal(LicenseInfo.Unlicensed, LicenseLoader.Load(null, null, s_pair.Public, "", config));
        LicenseLoader.SaveTo(config, kept);
        Assert.Equal("file kept", Found(null, null, null));
        Assert.Equal("env env", Found(null, " ", env));
        Assert.Equal("arg given", Found(null, file, env));
        Assert.Equal("arg arg", Found(arg, file, env));
        // One that is no good is said to be, not passed over.
        Assert.Equal("env InvalidFormat", Found(null, null, "nonsense"));
        Assert.Equal("arg InvalidFormat", Found(null, Path.Combine(_folder, "none.txt"), env));
        File.WriteAllText(config, "\n");
        Assert.Equal("none Unlicensed", Found(null, null, null));
    }

    [Fact]
    public void A_kept_key_is_for_its_user_alone()
    {
        string config = Path.Combine(_folder, "settings", "license.key"), key = Key();
        LicenseLoader.SaveTo(config, "old one");
        LicenseLoader.SaveTo(config, $" {key[..30]}\n{key[30..]}");
        Assert.Equal(key, File.ReadAllText(config).Trim());
        Assert.Equal([config], Directory.GetFiles(Path.GetDirectoryName(config)!));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(config));
    }

    // ---------- while it runs ----------

    [Fact]
    public async Task A_key_entered_while_it_runs()
    {
        List<string> keptKeys = [];
        LicenseState state = new(LicenseInfo.Unlicensed, s_pair.Public, keptKeys.Add);
        using LiveInspector inspector = new(IPAddress.Loopback, 0) { License = state };
        using HttpClient http = new() { BaseAddress = new Uri($"http://127.0.0.1:{inspector.Start()}/") };
        CancellationToken stop = TestContext.Current.CancellationToken;
        async Task<(HttpStatusCode, JsonElement)> Send(HttpContent body, string? origin = null)
        {
            await body.LoadIntoBufferAsync(stop);
            using HttpRequestMessage post = new(HttpMethod.Post, "license") { Content = body };
            if (origin is not null)
                post.Headers.Add("Origin", origin);
            using HttpResponseMessage r = await http.SendAsync(post, stop);
            return (r.StatusCode, JsonDocument.Parse(await r.Content.ReadAsStringAsync(stop)).RootElement);
        }
        async Task<JsonElement> Now() => JsonDocument.Parse(await http.GetStringAsync("license", stop)).RootElement;

        JsonElement now = await Now();
        Assert.Equal(["product", "licensed", "status", "tier", "licensedTo", "issuedDate", "purchaseUrl", "commercialUrl", "canActivate", "kept"], now.EnumerateObject().Select(p => p.Name));
        Assert.Equal((false, "unlicensed", JsonValueKind.Null, true), (now.GetProperty("licensed").GetBoolean(), now.GetProperty("status").GetString(), now.GetProperty("tier").ValueKind, now.GetProperty("canActivate").GetBoolean()));
        // A web site that somebody has open may not read whose license it is.
        using (HttpResponseMessage r = await http.GetAsync("license", stop))
            Assert.False(r.Headers.Contains("Access-Control-Allow-Origin"));

        string key = Key(), tampered = key[..^10] + (key[^10] == 'A' ? 'B' : 'A') + key[^9..];
        (HttpStatusCode code, JsonElement said) = await Send(JsonContent.Create(new { key = tampered }));
        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Contains("signature", said.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(new StringContent("{", Encoding.UTF8, "application/json"))).Item1);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(JsonContent.Create(new { other = 1 }))).Item1);
        using (HttpResponseMessage r = await http.PostAsync("license", JsonContent.Create(new { key }), stop))     // in pieces, its length untold
            Assert.Equal(HttpStatusCode.LengthRequired, r.StatusCode);
        // What another site's page can send without asking first.
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(new StringContent(JsonSerializer.Serialize(new { key }), Encoding.UTF8, "text/plain"))).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(JsonContent.Create(new { key }), "https://elsewhere.example")).Item1);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(JsonContent.Create(new { key }), "null")).Item1);
        Assert.Equal(LicenseInfo.Unlicensed, state.Current);
        Assert.Empty(keptKeys);

        (code, said) = await Send(JsonContent.Create(new { key = key + "\n" }), http.BaseAddress!.GetLeftPart(UriPartial.Authority));
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.True(said.GetProperty("kept").GetBoolean());
        now = await Now();
        Assert.Equal((true, "valid", "supporter", "Alex", "2026-01-02"), (now.GetProperty("licensed").GetBoolean(), now.GetProperty("status").GetString(), now.GetProperty("tier").GetString(), now.GetProperty("licensedTo").GetString(), now.GetProperty("issuedDate").GetString()));
        Assert.DoesNotContain(key[..20], now.GetRawText());
        Assert.Equal([key], keptKeys);

        // A bad one later takes nothing away.
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(JsonContent.Create(new { key = "nonsense" }))).Item1);
        Assert.True((await Now()).GetProperty("licensed").GetBoolean());
        using (HttpResponseMessage other = await http.DeleteAsync("license", stop))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, other.StatusCode);
    }

    [Fact]
    public void A_key_that_cannot_be_kept_still_counts()
    {
        LicenseState state = new(LicenseInfo.Unlicensed, s_pair.Public, _ => throw new UnauthorizedAccessException());
        Assert.True(state.Activate(Key(), out bool kept).IsLicensed);
        Assert.False(kept);
        Assert.True(state.Current.IsLicensed);
    }

    // ---------- what is said ----------

    [Fact]
    public void Three_lines_without_one_and_thanks_with_one()
    {
        string[] lines = LicenseNotice.AtStart(LicenseInfo.Unlicensed).Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal(
        [
            $"[{ProductBrand.DisplayName}] Running unlicensed (all features unlocked on the honor system).",
            "Enjoying lifelike matches? Support development with a lifetime license:",
            $"{ProductBrand.PurchaseUrl}  (pass --license-key or set {ProductBrand.LicenseEnvVar})",
        ], lines);
        Assert.Equal($"Unlicensed copy — if this match felt great, support {ProductBrand.DisplayName}: {ProductBrand.PurchaseUrl}", LicenseNotice.AfterMatch(LicenseInfo.Unlicensed));

        LicenseInfo good = Check(Key());
        Assert.Equal($"[{ProductBrand.DisplayName}] Licensed to Alex (Supporter) — thank you for supporting development!", LicenseNotice.AtStart(good));
        Assert.Null(LicenseNotice.AfterMatch(good));

        string bad = LicenseNotice.AtStart(Check("nonsense"));
        Assert.Contains("license key could not be verified: a license key begins with LIC1-", bad);
        Assert.DoesNotContain('\n', bad);
    }

    [Fact]
    public void The_hosts_flags()
    {
        HostOptions options = HostOptions.Parse(["--license-key", "K", "--license-file", "F", "--check-license"], out _)!;
        Assert.Equal(("K", "F", true), (options.LicenseKey, options.LicenseFile, options.CheckLicense));
        Assert.StartsWith(ProductBrand.DisplayName, HostOptions.Usage);
        Assert.Contains(ProductBrand.LicenseEnvVar, HostOptions.Usage);
        Assert.Contains("good for: life", LicenseNotice.Status(Check(Key())));
        Assert.StartsWith("license: none", LicenseNotice.Status(LicenseInfo.Unlicensed));
    }

    /// <summary>The honor system is one: a license is shown and thanked for, and nothing else in the program looks at it.</summary>
    [Fact]
    public void Nothing_that_plays_asks_for_a_license()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, ".."));
        string[] may = ["LiveInspector.cs", "BrainServer.cs", "BrainOptions.cs", "ProductBrand.cs"];
        string[] asking = [.. Directory.EnumerateFiles(Path.Combine(root, "BotBrain.Core"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains("Licensing") && !may.Contains(Path.GetFileName(f)))
            .Where(f => File.ReadAllText(f).Contains("Licens", StringComparison.Ordinal))];
        Assert.Empty(asking);
        Assert.DoesNotContain("IsLicensed", File.ReadAllText(Path.Combine(root, "BotBrain.Core", "BrainServer.cs")));
    }

    // ---------- making keys ----------

    [Fact]
    public void The_keygen_from_a_shell()
    {
        string secret = Path.Combine(_folder, "a.private.pem"), open = Path.Combine(_folder, "a.pem");
        (int code, string said) = Run("init", "--out", secret, "--pub", open);
        Assert.Equal(0, code);
        Assert.Contains("public static readonly string PublicKeyPem", said);
        Assert.Contains(File.ReadLines(open).Skip(1).First(), said);
        Assert.DoesNotContain("PRIVATE", said);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(secret));
        // A second one does not take the first one's place.
        string before = File.ReadAllText(secret);
        Assert.Equal(2, Run("init", "--out", secret, "--pub", Path.Combine(_folder, "b.pem")).Code);
        Assert.Equal(before, File.ReadAllText(secret));

        (code, said) = Run("mint", "--key", secret, "--tier", "commercial", "--to", "Studio; rm -rf", "--exp", "2999-01-01", "--json");
        Assert.Equal(0, code);
        JsonElement made = JsonDocument.Parse(said).RootElement;
        Assert.Matches("^[0-9a-f]{8}$", made.GetProperty("id").GetString());
        string key = made.GetProperty("key").GetString()!;
        Assert.Equal(("commercial", "Studio; rm -rf", "2999-01-01"), (made.GetProperty("tier").GetString(), made.GetProperty("to").GetString(), made.GetProperty("expires").GetString()));
        (code, said) = Run("verify", "--pub", open, "--license", key);
        Assert.Equal(0, code);
        Assert.StartsWith("valid: Commercial, to Studio; rm -rf", said);
        Assert.Equal(1, Run("verify", "--pub", open, "--license", Key()).Code);
        Assert.Equal(key.Split('.').Length, Run("mint", "--key", secret, "--tier", "personal", "--to", "Alex").Said.Trim().Split('.').Length);
        foreach (string[] wrong in (string[][])[["mint", "--key", secret, "--tier", "gold", "--to", "A"], ["mint", "--key", secret, "--tier", "personal"], ["mint", "--exp", "soon"], ["what"], ["verify", "--pub"]])
            Assert.Equal(2, Run(wrong).Code);

        static (int Code, string Said) Run(params string[] args)
        {
            StringWriter to = new();
            return (Keygen.Run(args, to, TextWriter.Null), to.ToString());
        }
    }

    [Fact]
    public void No_private_key_and_no_keygen_goes_out()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, ".."));
        string ignored = File.ReadAllText(Path.Combine(root, ".gitignore"));
        Assert.All((string[])["*.private.pem", "license-private.pem", "tools/license-keygen/keys/"], line => Assert.Contains(line + "\n", ignored.ReplaceLineEndings("\n")));
        Assert.DoesNotContain("keygen", File.ReadAllText(Path.Combine(root, "tools", "package-release.sh")), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PRIVATE", LicenseVerifier.PublicKeyPem);
        // While it is the development key, the source says so where whoever packs a release will look.
        Assert.Equal(LicenseVerifier.IsDevelopmentPublicKey, File.ReadAllText(Path.Combine(root, "BotBrain.Core", "Licensing", "LicenseVerifier.cs")).Contains("PublicKeyPem = DevelopmentPublicKeyPem;"));
    }

    [Fact]
    public void The_terms_are_the_ones_they_are_said_to_be()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..")), terms = File.ReadAllText(Path.Combine(root, "LICENSE.txt")).ReplaceLineEndings("\n");
        Assert.Equal(["# Source First License 1.1", "## Acceptance", "## Copyright License", "## Limitations", "## Patents", "## Notices", "## Fair Use", "## No Other Rights", "## Termination", "## No Liability", "## Definitions"],
            terms.Split('\n').Where(l => l.StartsWith('#')));
        Assert.Contains("Notwithstanding the above, you may not remove or obscure any functionality in the software related to payment to the Licensor in any copy you distribute to others.", terms);
        // Whoever the licensor is, the same one in both places.
        string who = System.Text.RegularExpressions.Regex.Match(terms, @"\n(.+) \(the “Licensor”\) grants you").Groups[1].Value;
        Assert.NotEmpty(who);
        Assert.Contains($"The “Licensor” is the entity offering these terms, {who}.", terms);
        // And all else as its makers wrote it.
        Assert.Equal("5c930825522e5a7832fee2a0df5352b9046a1d73d24f1c35198ad60d2c5bf58f", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(terms.Replace(who, "LICENSOR")))));
        string pack = File.ReadAllText(Path.Combine(root, "tools", "package-release.sh"));
        Assert.All((string[])["LICENSE.txt", "LICENSING.md", "THIRD-PARTY-NOTICES.md"], f => { Assert.True(File.Exists(Path.Combine(root, f))); Assert.Contains($"$root/{f}", pack); });
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
