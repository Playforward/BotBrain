using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace BotBrain.Tests;

/// <summary>
/// The brain knows no game: what every game shares names none, not in its code, not in a comment. A measurement stays with
/// its number and its date; which game and level it was taken in belongs with that game's body. Nor does anything else in this repository
/// name a game, a console, an emulator or a game's server: <see cref="Nothing_public_names_a_game_or_a_server"/>.
/// </summary>
public sealed class GameAgnosticTests(ITestOutputHelper output)
{
    private static readonly string[] Shared = ["BotBrain.Protocol", "BotBrain.Maps", "BotBrain.BodyKit", "BotBrain.Core"];

    /// <summary>Titles and consoles, then levels, sides, modes and words of one game. As they are written: "suppression" is what fire does to people.</summary>
    private static readonly Regex Names = new(
        @"\bMAG\b|\bGCI\b|Gotham|Impostors|Far ?Cry|\bFC[1-6]\b|\bGTA\b|Grand Theft|Killzone|Uncharted|\bResistance\b|League of Legends|\bDota\b|Counter-?Strike"
        + @"|Call of Duty|Battlefield|\bHalo\b|Fortnite|\bSmite\b|Forza|Gran Turismo|RPCS3|\bPS[345]\b|\bXbox\b"
        + @"|\b(?i:sver)\b|\bValor\b|\bRaven\b|(?i:cosmodrome)|\bBaku\b|Unalaska|(?i:kennicott)|(?i:remote_comms)|\bDarien\b|\bVoz\b|\bPanama\b|\bSubpen\b|\bCanal\b|\bAsylum\b|Syr Darya"
        + @"|\bSabotage\b|\bDomination\b|\bAcquisition\b|\bEscalation\b|\bInterdiction\b|\bFRAGOs?\b|\bOIC\b|\b(?i:uplinks?)\b",
        RegexOptions.Compiled);

    [Fact]
    public void Nothing_every_game_shares_names_one()
    {
        string root = Path.Combine(Path.GetDirectoryName(Here())!, "..");
        List<string> named = [];
        int files = 0;
        foreach (string project in Shared)
        {
            string from = Path.GetFullPath(Path.Combine(root, project));
            string[] sources = [.. Directory.EnumerateFiles(from, "*.cs", SearchOption.AllDirectories).Concat(Directory.EnumerateFiles(from, "*.csproj"))
                .Where(f => !Path.GetRelativePath(from, f).Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin"))];
            Assert.NotEmpty(sources);
            files += sources.Length;
            foreach (string file in sources)
            {
                string at = Path.GetRelativePath(from, file);
                named.AddRange(In(at, at).Select(n => $"{project}/{at}: the file's own name, {n}"));
                int line = 0;
                foreach (string text in File.ReadLines(file))
                {
                    line++;
                    named.AddRange(In(at, text).Select(n => $"{project}/{at}:{line}: {n}"));
                }
            }
        }
        output.WriteLine($"{files} files");
        Assert.True(named.Count == 0, $"{named.Count} names of games:\n" + string.Join('\n', named));
    }

    /// <summary>
    /// Games, sides, publishers, consoles, emulators, and the servers that bodies live in. Short ones and common words only as they are
    /// written: a "mag" is a magazine, a falcon and a raven are birds.
    /// </summary>
    private static readonly Regex Outside = new(
        @"(?<![A-Za-z0-9])(MAG|SVER|EA|PS[2345]|GTA|GCI|DMCA|EBOOT)(?![A-Za-z])|\b(Valor|Raven|Resistance|Dolphin|Sony)\b|(?i:\bmag_[a-z]\w*|Plugin\.M\w+)"
        + @"|(?i:Far ?Cry|Uncharted|Killzone|Grand Theft|Gotham|PlayStation|RPCS3|PCSX2|Ubisoft|Rockstar|Server ?App\b|serverapp-selfhost|Playforward|Medius|Quazal|PARAM\.SFO)"
        + @"|(?i:\bsver\b|cosmodrome|kennicott|remote_comms|\bdarien\b|Unalaska|Syr Darya)|\b(Baku|Voz|Subpen)\b|/home/|\biteration/\w"
        // One game's own files and code.
        + @"|\bBotGame\b|\bFRAGOs?\b|Gci[A-Z]|MagGame|NetMessage[A-Z]|\.zpr\b|\bgametype_\d|\bmag-[a-z]+-|\btitle\.json",
        RegexOptions.Compiled);

    [Fact]
    public void Nothing_public_names_a_game_or_a_server()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, ".."));
        string[] files = [.. Public(root)];
        Assert.True(files.Length > 200 && files.Contains("README.md") && files.Contains("viewer/index.html"), $"{files.Length} files");
        List<string> named = [];
        foreach (string file in files)
        {
            if (Outside.Match(file) is { Success: true } own)
                named.Add($"{file}: its own name, {own.Value}");
            int line = 0;
            foreach (string text in File.ReadLines(Path.Combine(root, file)))
            {
                line++;
                if (!IsNameList(file, text) && Outside.Match(text) is { Success: true } m)
                    named.Add($"{file}:{line}: {m.Value}");
            }
        }
        output.WriteLine($"{files.Length} files");
        Assert.True(named.Count == 0, $"{named.Count} names:\n" + string.Join('\n', named));
    }

    /// <summary>What is in the repository, or would be: Git's own list, else (an archive, no Git) what is in its folders.</summary>
    private static IEnumerable<string> Public(string root)
    {
        string[] all = [];
        try
        {
            using System.Diagnostics.Process git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", ["-C", root, "ls-files", "-co", "--exclude-standard", "-z"])
                { RedirectStandardOutput = true, RedirectStandardError = true })!;
            all = git.StandardOutput.ReadToEnd().Split('\0', StringSplitOptions.RemoveEmptyEntries);
            git.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception) { }
        if (all.Length == 0)
            all = [.. Directory.EnumerateDirectories(root).Where(d => Path.GetFileName(d) is "docs" or "viewer" or "tools" || Path.GetFileName(d).StartsWith("BotBrain.", StringComparison.Ordinal))
                .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)).Concat(Directory.EnumerateFiles(root, "*.md"))
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Where(f => !f.Contains("/bin/") && !f.Contains("/obj/") && !f.EndsWith("map-folders.json") && f is not ("AGENTS.md" or "CLAUDE.md"))];
        string[] text = [".cs", ".csproj", ".slnx", ".props", ".md", ".html", ".py", ".sh", ".json", ".txt", ".yml"];
        // This file is the list of the names itself.
        return all.Where(f => !f.StartsWith("maps/", StringComparison.Ordinal) && text.Contains(Path.GetExtension(f)) && !f.EndsWith("GameAgnosticTests.cs", StringComparison.Ordinal) && File.Exists(Path.Combine(root, f)));
    }

    /// <summary>Whether a line names a game, for other tests.</summary>
    internal static bool NamesOne(string text) => Names.IsMatch(text) || Outside.IsMatch(text);

    [Theory]
    [InlineData("Gear.cs", "// as MAG's medics do", "MAG")]
    [InlineData("Gear.cs", "/// (measured on sver, seed 2)", "sver")]
    [InlineData("Gear.cs", "string level = \"Raven\";", "Raven")]
    [InlineData("Mind/Persona.cs", "        \"Ranger\", \"Fox\", \"Raven\",", null)] // what people call themselves
    [InlineData("Mind/Persona.cs", "/// the Raven side's personas", "Raven")]
    [InlineData("Gear.cs", "public int Mag { get; set; } // rounds in one", null)]
    [InlineData("Gear.cs", "// suppression drains; a magazine; a canal", null)]
    public void It_knows_a_name_when_it_sees_one(string file, string text, string? name) => Assert.Equal(name is null ? [] : [name], In(file, text));

    /// <summary>The names in a line. The words people make their own names of are only words, in that one list.</summary>
    private static IEnumerable<string> In(string file, string text)
    {
        return IsNameList(file, text) ? [] : Names.Matches(text).Select(m => m.Value);
    }

    private static bool IsNameList(string file, string text) => Path.GetFileName(file) == "Persona.cs" && Regex.IsMatch(text, @"^\s*(""\w+"",?\s*)+$");

    private static string Here([CallerFilePath] string path = "") => path;
}
