using MonitoringKantor.Agent;
using Xunit;

namespace MonitoringKantor.Agent.Tests;

public sealed class AgentConfigurationTests
{
    [Fact]
    public void DebugOutput_HanyaTersediaSesuaiKonfigurasi()
    {
#if DEBUG
        Assert.True(AgentBuildInfo.DebugOutputAvailable);
#else
        Assert.False(AgentBuildInfo.DebugOutputAvailable);
#endif
    }

#if DEBUG
    [Fact]
    public void DebugOptions_DefaultThresholdLimaBelasMenit()
    {
        var options = AgentDebugOptions.Parse(["--debug-output"]);
        Assert.Equal(15, options.Monitoring.IdleThresholdMinutes);
        Assert.EndsWith(Path.Combine("MonitoringKantor", "Debug"), options.OutputDirectory);
    }

    [Fact]
    public void DebugOptions_ThresholdDapatDitimpa()
    {
        var options = AgentDebugOptions.Parse(["--debug-output", "--idle-threshold-minutes", "5"]);
        Assert.Equal(5, options.Monitoring.IdleThresholdMinutes);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("abc")]
    [InlineData("-1")]
    public void DebugOptions_MenolakThresholdTidakValid(string value) =>
        Assert.Throws<ArgumentException>(() => AgentDebugOptions.Parse(["--debug-output", "--idle-threshold-minutes", value]));
#endif
}
