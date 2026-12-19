using VardyParty.Linux.Services;
using Xunit;

namespace VardyParty.Linux.Tests;

public class LinuxRenderPolicyTests
{
    [Fact]
    public void ReduceMotion_Wsl_DefaultsOn()
    {
        // Arrange
        // Act
        var reduce = LinuxRenderPolicy.ReduceMotion(isWsl: true, _ => null);

        // Assert
        Assert.True(reduce);
    }

    [Fact]
    public void ReduceMotion_NativeLinux_DefaultsOff()
    {
        // Arrange
        // Act
        var reduce = LinuxRenderPolicy.ReduceMotion(isWsl: false, _ => null);

        // Assert
        Assert.False(reduce);
    }

    [Theory]
    [InlineData("0", true, false)]
    [InlineData("false", true, false)]
    [InlineData("1", false, true)]
    [InlineData("TRUE", false, true)]
    public void ReduceMotion_ExplicitEnv_BeatsHostDefault(string value, bool isWsl, bool expected)
    {
        // Arrange
        string? Env(string name) => name == LinuxRenderPolicy.ReduceMotionEnv ? value : null;

        // Act
        var reduce = LinuxRenderPolicy.ReduceMotion(isWsl, Env);

        // Assert
        Assert.Equal(expected, reduce);
    }

    [Theory]
    [InlineData("")]
    [InlineData("maybe")]
    public void ReduceMotion_UnrecognisedEnv_FallsBackToHostDefault(string value)
    {
        // Arrange
        string? Env(string name) => value;

        // Act
        var wsl = LinuxRenderPolicy.ReduceMotion(isWsl: true, Env);
        var native = LinuxRenderPolicy.ReduceMotion(isWsl: false, Env);

        // Assert
        Assert.True(wsl);
        Assert.False(native);
    }
}
