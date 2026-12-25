using Snapwell.Core.Settings;

namespace Snapwell.Core.Tests.Settings;

public sealed class SettingsLaunchOptionsTests
{
    [Fact]
    public void NoArgumentsOpenTheNormalWindowWithSingleInstance()
    {
        var options = SettingsLaunchOptions.Parse([]);

        Assert.False(options.IsSetup);
        Assert.False(options.IsSmokeTest);
        Assert.True(options.ShouldAcquireSingleInstance);
    }

    [Fact]
    public void SetupKeepsSingleInstance()
    {
        var options = SettingsLaunchOptions.Parse(["--setup"]);

        Assert.True(options.IsSetup);
        Assert.False(options.IsSmokeTest);
        Assert.True(options.ShouldAcquireSingleInstance);
    }

    [Fact]
    public void SmokeTestSkipsSingleInstance()
    {
        var options = SettingsLaunchOptions.Parse(["--smoke-test"]);

        Assert.False(options.IsSetup);
        Assert.True(options.IsSmokeTest);
        Assert.False(options.ShouldAcquireSingleInstance);
    }

    [Theory]
    [InlineData("--setup", "--smoke-test")]
    [InlineData("--smoke-test", "--setup")]
    public void BothArgumentsAreReportedAndSmokeTestSkipsSingleInstance(string first, string second)
    {
        var options = SettingsLaunchOptions.Parse([first, second]);

        Assert.True(options.IsSetup);
        Assert.True(options.IsSmokeTest);
        Assert.False(options.ShouldAcquireSingleInstance);
    }

    /// <summary>知らない引数と大文字小文字の違う引数は、引数なしと同じに扱う。</summary>
    [Theory]
    [InlineData("--unknown")]
    [InlineData("--Setup")]
    [InlineData("--SETUP")]
    [InlineData("--Smoke-Test")]
    [InlineData("--SMOKE-TEST")]
    [InlineData("setup")]
    [InlineData("--smoke-test=1")]
    public void UnknownAndDifferentlyCasedArgumentsAreIgnored(string argument)
    {
        var options = SettingsLaunchOptions.Parse([argument]);

        Assert.Equal(new SettingsLaunchOptions(false, false), options);
    }
}
