using System.Net;
using System.Text.Json;
using BotBrain.Core;

namespace BotBrain.Tests;

public class ProductBrandTests
{
    [Fact]
    public void Todays_variable_is_asked_before_the_ones_from_before()
    {
        Dictionary<string, string?> set = new() { ["OLD_KEY"] = "old", ["OLDER_KEY"] = "older" };
        string? Key() => ProductBrand.FirstSet(["NEW_KEY", "OLD_KEY", "OLDER_KEY"], set.GetValueOrDefault);
        Assert.Equal("old", Key());
        set["NEW_KEY"] = "  ";      // set to nothing is not set
        Assert.Equal("old", Key());
        set["NEW_KEY"] = "new";
        Assert.Equal("new", Key());
        set.Clear();
        Assert.Null(Key());
    }

    [Fact]
    public void Settings_from_under_an_earlier_name_are_found()
    {
        string root = Directory.CreateTempSubdirectory("bb-brand-").FullName;
        try
        {
            string Found() => Path.GetRelativePath(root, ProductBrand.ResolveConfigFile("license.key", root, ["new", "old"]));
            Assert.Equal(Path.Combine("new", "license.key"), Found());      // nowhere yet: where it would go
            Directory.CreateDirectory(Path.Combine(root, "old"));
            File.WriteAllText(Path.Combine(root, "old", "license.key"), "x");
            Assert.Equal(Path.Combine("old", "license.key"), Found());
            Directory.CreateDirectory(Path.Combine(root, "new"));
            File.WriteAllText(Path.Combine(root, "new", "license.key"), "x");
            Assert.Equal(Path.Combine("new", "license.key"), Found());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void The_settings_folder_goes_by_the_products_name()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? ProductBrand.DisplayName : ProductBrand.Slug, ProductBrand.ConfigDirectoryName);
        Assert.Equal(ProductBrand.Slug, ProductBrand.DisplayName.ToLowerInvariant().Replace(" ", "-"));
        Assert.True(Path.IsPathRooted(ProductBrand.ConfigRoot()));
        Assert.DoesNotContain(ProductBrand.Slug, ProductBrand.LicenseKeyPrefix, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('+', ProductBrand.Version);
    }

    [Fact]
    public async Task The_inspector_says_what_program_it_is()
    {
        using LiveInspector inspector = new(IPAddress.Loopback, 0);
        using HttpClient http = new() { BaseAddress = new Uri($"http://127.0.0.1:{inspector.Start()}/") };
        JsonElement info = JsonDocument.Parse(await http.GetStringAsync("info", TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(["product", "slug", "version", "purchaseUrl", "commercialUrl"], info.EnumerateObject().Select(p => p.Name));
        Assert.Equal((ProductBrand.DisplayName, ProductBrand.Slug, ProductBrand.Version), (info.GetProperty("product").GetString(), info.GetProperty("slug").GetString(), info.GetProperty("version").GetString()));
        Assert.StartsWith("https://", info.GetProperty("purchaseUrl").GetString());
    }

    [Fact]
    public void Both_viewers_hold_the_same_shared_scripts()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "viewer"));
        string flat = File.ReadAllText(Path.Combine(root, "index.html")), solid = File.ReadAllText(Path.Combine(root, "3d.html"));
        foreach (string part in (string[])["deck", "support"])
            Assert.Equal(Part(flat, part), Part(solid, part));
        // The name is written once in each, for when no program is there to say it.
        foreach (string page in (string[])[flat, solid])
            Assert.Contains($"const DEFAULT_BRAND = '{ProductBrand.DisplayName}';", page);

        static string Part(string page, string name)
        {
            int from = page.IndexOf($"//<{name}>", StringComparison.Ordinal), to = page.IndexOf($"//</{name}>", StringComparison.Ordinal);
            Assert.True(from > 0 && to > from, name);
            return page[from..to];
        }
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
