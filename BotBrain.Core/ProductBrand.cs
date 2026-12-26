namespace BotBrain.Core;

/// <summary>
/// What the product is called and where to reach its makers: every name a person sees comes from here.
/// <para>To rename it: (1) change the constants below and put the old values in the <c>Legacy</c> lists, so that settings and license keys
/// people have go on working; (2) change <c>DEFAULT_BRAND</c> at the top of the scripts in <c>viewer/index.html</c> and
/// <c>viewer/3d.html</c>, which is only for recordings opened with no program running.</para>
/// </summary>
public static class ProductBrand
{
    public const string DisplayName = "BotBrain";
    /// <summary>The name in lower case, for folders and files.</summary>
    public const string Slug = "botbrain";
    public const string LicensorName = "The BotBrain Authors";

    // TODO(rebrand): set final checkout URL
    private const string DefaultPurchaseUrl = "https://example.invalid/botbrain/license";
    // TODO(rebrand): set final address for studios
    private const string DefaultCommercialUrl = "https://example.invalid/botbrain/commercial";

    public const string LicenseEnvVar = "BOTBRAIN_LICENSE_KEY";
    /// <summary>What <see cref="LicenseEnvVar"/> was called before.</summary>
    public static readonly string[] LegacyLicenseEnvVars = [];
    /// <summary>What a license key begins with. No product's name, so that a new name leaves every key as it is.</summary>
    public const string LicenseKeyPrefix = "LIC1";
    public static readonly string[] LegacyLicenseKeyPrefixes = [];
    /// <summary>Folders the settings were in under earlier names.</summary>
    public static readonly string[] LegacyConfigDirectoryNames = [];

    /// <summary>Where licenses are sold. <c>BOTBRAIN_PURCHASE_URL</c> replaces it, to try a shop out.</summary>
    public static string PurchaseUrl => WebAddress(Environment.GetEnvironmentVariable("BOTBRAIN_PURCHASE_URL")) ?? DefaultPurchaseUrl;
    /// <summary>For studios and other companies. <c>BOTBRAIN_COMMERCIAL_URL</c> replaces it.</summary>
    public static string CommercialUrl => WebAddress(Environment.GetEnvironmentVariable("BOTBRAIN_COMMERCIAL_URL")) ?? DefaultCommercialUrl;

    /// <summary>This build's version, as it was given when it was packed.</summary>
    public static string Version { get; } =
        (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(ProductBrand).Assembly)?.InformationalVersion ?? "0").Split('+')[0];

    /// <summary>The settings folder's name: by the product's name on Windows, in lower case elsewhere.</summary>
    public static string ConfigDirectoryName => OperatingSystem.IsWindows() ? DisplayName : Slug;

    /// <summary>The license key in the environment, or null.</summary>
    public static string? ResolveLicenseKeyFromEnvironment() => FirstSet([LicenseEnvVar, .. LegacyLicenseEnvVars], Environment.GetEnvironmentVariable);

    /// <summary>Where a settings file is: in today's folder, or in one from before if it is only there; today's when it is nowhere yet.</summary>
    public static string ResolveConfigFile(string fileName) => ResolveConfigFile(fileName, ConfigRoot(), [ConfigDirectoryName, .. LegacyConfigDirectoryNames]);

    internal static string? FirstSet(IEnumerable<string> names, Func<string, string?> read) =>
        names.Select(read).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    internal static string ResolveConfigFile(string fileName, string root, IReadOnlyList<string> folders)
    {
        string[] places = [.. folders.Select(f => Path.Combine(root, f, fileName))];
        return places.FirstOrDefault(File.Exists) ?? places[0];
    }

    /// <summary><c>%AppData%</c> on Windows, <c>~/.config</c> elsewhere, on macOS too (.NET would say Application Support there).</summary>
    internal static string ConfigRoot()
    {
        if (OperatingSystem.IsWindows())
            return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { } own && Path.IsPathRooted(own)
            ? own
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
    }

    private static string? WebAddress(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out Uri? u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? u.AbsoluteUri : null;
}
