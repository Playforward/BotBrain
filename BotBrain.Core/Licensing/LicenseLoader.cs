namespace BotBrain.Core.Licensing;

/// <summary>Finds the license key of this copy: on the command line, in the environment, or in the settings folder, in that order.</summary>
public static class LicenseLoader
{
    public const string FileName = "license.key";

    /// <summary>The first key there is, checked. A key that is no good is not passed over for the next: whoever set it wants to know.</summary>
    public static LicenseInfo Load(string? key = null, string? file = null, string? publicKeyPem = null) =>
        Load(key, file, publicKeyPem ?? LicenseVerifier.PublicKeyPem, ProductBrand.ResolveLicenseKeyFromEnvironment(), ProductBrand.ResolveConfigFile(FileName));

    internal static LicenseInfo Load(string? key, string? file, string publicKeyPem, string? environment, string configFile)
    {
        if (!string.IsNullOrWhiteSpace(key))
            return LicenseVerifier.Verify(key, publicKeyPem) with { Source = "arg" };
        if (!string.IsNullOrWhiteSpace(file))
            return FromFile(file) with { Source = "arg" };
        if (!string.IsNullOrWhiteSpace(environment))
            return LicenseVerifier.Verify(environment, publicKeyPem) with { Source = "env" };
        if (!File.Exists(configFile))
            return LicenseInfo.Unlicensed;
        LicenseInfo kept = FromFile(configFile);
        return kept.Status == LicenseStatus.Unlicensed ? kept : kept with { Source = "file" };

        LicenseInfo FromFile(string path)
        {
            try
            {
                using StreamReader reader = new(path);
                char[] text = new char[16 * 1024];
                string found = new(text, 0, reader.ReadBlock(text));
                return path == configFile && string.IsNullOrWhiteSpace(found) ? LicenseInfo.Unlicensed : LicenseVerifier.Verify(found, publicKeyPem);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return new LicenseInfo { Status = LicenseStatus.InvalidFormat, ErrorDetail = $"{path} cannot be read: {e.Message}" };
            }
        }
    }

    /// <summary>Keeps a key for the next start, for this user's eyes only. Returns the file.</summary>
    public static string SaveToConfigFile(string key) =>
        SaveTo(Path.Combine(ProductBrand.ConfigRoot(), ProductBrand.ConfigDirectoryName, FileName), key);

    internal static string SaveTo(string file, string key)
    {
        string folder = Path.GetDirectoryName(file)!, part = file + "." + Environment.ProcessId + ".part";
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(folder);
        else
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        FileStreamOptions options = new() { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (StreamWriter to = new(part, options))
                to.WriteLine(LicenseVerifier.Clean(key));
            File.Move(part, file, overwrite: true);
        }
        finally
        {
            File.Delete(part);
        }
        return file;
    }
}
