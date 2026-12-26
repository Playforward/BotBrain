using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace BotBrain.Tests;

/// <summary>
/// The brain knows no game (AGENTS.md, rule 3): what every game shares names none, not in its code, not in a comment. A measurement stays with
/// its number and its date; which game and level it was taken in belongs in <c>iteration/</c> or with that game's body.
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
        if (Path.GetFileName(file) == "Persona.cs" && Regex.IsMatch(text, @"^\s*(""\w+"",?\s*)+$"))
            return [];
        return Names.Matches(text).Select(m => m.Value);
    }

    private static string Here([CallerFilePath] string path = "") => path;
}
