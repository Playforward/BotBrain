using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotBrain.Tests;

/// <summary>
/// The brain plays more than one game, so a distance written as so many metres is right for one of them. This counts
/// those left in the whole brain and fails when there are more than there were: give a new distance its ruler
/// (WorldContext.Rulers.cs: Scaled, ByGun, BySite), take it from the settings, or, where it is truly the same in every game
/// (a body's reach, how far a search looks), raise <see cref="Ceiling"/> and say why beside it in the code. The total counts,
/// so that code may move from file to file; fixed-distances.txt says where they were, to find the new one by.
/// </summary>
public sealed partial class FixedDistanceTests
{
    /// <summary>Shorter than this is about bodies and floors, metres.</summary>
    private const double Shortest = 8;
    /// <summary>All of them together, as it was before the brain was taken apart (V2-B). It goes down, not up.</summary>
    private const int Ceiling = 79;
    private static readonly string[] Rulers = ["Scaled", "ByGun", "ByHeldGun", "BySite", "Beyond", "ByLife", "ByMatch", "BySide"];

    private static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    [GeneratedRegex(@"(M|Range|Reach|Radius|Distance|Near|Far)$")]
    private static partial Regex DistanceName();

    [GeneratedRegex(@"[dD]ist|Length\(|LengthSquared|\bd2?\b ?[<>]|\w+Near\(|\w+Within\(")]
    private static partial Regex DistanceTalk();

    internal static int CountIn(string source)
    {
        int count = 0;
        foreach (LiteralExpressionSyntax l in CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<LiteralExpressionSyntax>())
        {
            if (!l.IsKind(SyntaxKind.NumericLiteralExpression) || l.Token.Value is not float metres || metres < Shortest)
                continue;
            if (l.Ancestors().OfType<InvocationExpressionSyntax>().Any(i => Rulers.Contains(i.Expression.ToString().Split('.')[^1])))
                continue;
            VariableDeclaratorSyntax? named = l.Ancestors().OfType<VariableDeclaratorSyntax>().FirstOrDefault();
            if (l.Ancestors().OfType<FieldDeclarationSyntax>().Any())
            {
                count += named is not null && DistanceName().IsMatch(named.Identifier.Text) ? 1 : 0;
                continue;
            }
            // The comparison or call the number stands in says what it is.
            SyntaxNode? about = l.Ancestors().FirstOrDefault(a => a is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.LessThanExpression
                or (int)SyntaxKind.LessThanOrEqualExpression or (int)SyntaxKind.GreaterThanExpression or (int)SyntaxKind.GreaterThanOrEqualExpression }
                or IsPatternExpressionSyntax or InvocationExpressionSyntax or StatementSyntax);
            count += about is not null and not StatementSyntax && DistanceTalk().IsMatch(about.ToString()) ? 1 : 0;
        }
        return count;
    }

    [Fact]
    public void The_brain_gains_no_distance_that_is_only_right_for_one_game()
    {
        string allowedPath = Path.Combine(Here(), "fixed-distances.txt"), core = Path.Combine(Here(), "..", "BotBrain.Core");
        SortedDictionary<string, int> now = new(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories))
        {
            string name = Path.GetRelativePath(core, file).Replace('\\', '/');
            if (!name.StartsWith("obj/") && !name.StartsWith("bin/") && !name.EndsWith("Tuning.cs") && name != "TuningProfile.cs" && CountIn(File.ReadAllText(file)) is > 0 and var n)
                now[name] = n;
        }
        if (Environment.GetEnvironmentVariable("WRITE_FIXED_DISTANCES") == "1")
            File.WriteAllLines(allowedPath, now.Select(f => $"{f.Value} {f.Key}"));
        Dictionary<string, int> allowed = File.ReadAllLines(allowedPath).Select(l => l.Split(' ', 2)).ToDictionary(p => p[1], p => int.Parse(p[0]));
        Assert.True(now.Count > 0, "found no source to look at");
        string[] grown = [.. now.Where(f => f.Value > allowed.GetValueOrDefault(f.Key)).Select(f => $"{f.Key}: {f.Value}, was {allowed.GetValueOrDefault(f.Key)}")];
        Assert.True(now.Values.Sum() <= Ceiling, $"{now.Values.Sum()} fixed distances, at most {Ceiling} (see the top of FixedDistanceTests.cs). More than there were in: " + string.Join("; ", grown));
    }

    [Theory]
    [InlineData("if (distance < 45f) Go();", 1)]
    [InlineData("if (distance < ByGun(45f)) Go();", 0)]
    [InlineData("if (distance < Ctx.ByGun(45f)) Go();", 0)]
    [InlineData("if (Vector2.DistanceSquared(a, b) < 30f * 30f) Go();", 2)]
    [InlineData("if (BelievedEnemyNear(a, at, 20f, 3f)) Go();", 1)]
    [InlineData("if (age > 45f) Go();", 0)]
    [InlineData("if (distance < 2f) Go();", 0)]
    public void It_knows_a_distance_when_it_sees_one(string line, int expected) => Assert.Equal(expected, CountIn($"class C {{ void M() {{ {line} }} }}"));
}
