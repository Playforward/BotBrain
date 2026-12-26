using Xunit;

namespace BotBrain.Tests;

public class BrainWarmupTests
{
    [Fact]
    public void Getting_ready_plays_a_match_and_leaves_nothing_behind()
    {
        string folder = AppContext.BaseDirectory;
        HashSet<string> before = [.. Directory.EnumerateFiles(folder)];
        (int ticks, int faults, float walked, int shots) = BotBrain.Core.BrainWarmup.Play(double.PositiveInfinity);
        Assert.Equal(BotBrain.Core.BrainWarmup.Ticks, ticks);
        Assert.Equal(0, faults);
        Assert.True(walked > 20, $"they walked {walked:F0} m between them");
        Assert.True(shots > 0, "nobody fired");
        Assert.DoesNotContain(Directory.EnumerateFiles(folder), f => !before.Contains(f));
    }

    [Fact]
    public void All_of_it_says_nothing_and_does_play()
    {
        TextWriter own = Console.Out, ownError = Console.Error;
        StringWriter said = new();
        Console.SetOut(said);
        Console.SetError(said);
        try
        {
            Assert.True(BotBrain.Core.BrainWarmup.Run() > 0);
        }
        finally
        {
            Console.SetOut(own);
            Console.SetError(ownError);
        }
        Assert.Equal("", said.ToString());
        Assert.True(BotBrain.Core.BrainWarmup.TicksPlayed >= BotBrain.Core.BrainWarmup.AtLeast, $"{BotBrain.Core.BrainWarmup.TicksPlayed} ticks played in the time it has");
    }
}
