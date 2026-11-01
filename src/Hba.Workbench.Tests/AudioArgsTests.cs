using Xunit;

namespace Hba.Workbench.Tests;

// audio_control argument validation (WB-0060).
public sealed class AudioArgsTests
{
    [Theory]
    [InlineData("play")]
    [InlineData("PAUSE")]
    [InlineData(" stop ")]
    [InlineData("state")]
    public void Valid_actions_are_normalised(string action)
    {
        var (act, err) = AudioArgs.Validate(action, null);
        Assert.Null(err);
        Assert.Equal(action.Trim().ToLowerInvariant(), act);
    }

    [Fact]
    public void Missing_action_is_refused()
    {
        Assert.Contains("'action' is required", AudioArgs.Validate(null, null).Error);
        Assert.Contains("'action' is required", AudioArgs.Validate("  ", null).Error);
    }

    [Fact]
    public void Unknown_action_names_the_valid_ones()
    {
        var (act, err) = AudioArgs.Validate("rewind", null);
        Assert.Null(act);
        Assert.Contains("play, pause, stop, seek, state", err);
    }

    [Fact]
    public void Seek_needs_a_position()
    {
        Assert.Contains("'positionSec' is required", AudioArgs.Validate("seek", null).Error);
        Assert.Null(AudioArgs.Validate("seek", 0).Error);
        Assert.Null(AudioArgs.Validate("seek", 12.5).Error);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Negative_or_non_finite_position_is_refused(double p)
    {
        Assert.Contains("'positionSec' must be", AudioArgs.Validate("seek", p).Error);
    }
}
