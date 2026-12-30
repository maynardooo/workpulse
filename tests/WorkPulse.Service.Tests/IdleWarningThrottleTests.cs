using WorkPulse.Agent;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// WP-AGENT-012: warning idle di-throttle — pertama + tiap ke-30,
/// mengikuti pola LiveStateReporter sisi Service. Tanpa ini, satu
/// Warning ditulis tiap iterasi loop (~1 detik) selama idle.
/// </summary>
public sealed class IdleWarningThrottleTests
{
    [Fact]
    public void ShouldLog_FirstOccurrence_ReturnsTrue()
    {
        var throttle = new IdleWarningThrottle();

        Assert.True(throttle.ShouldLog());
        Assert.Equal(1, throttle.Count);
    }

    [Fact]
    public void ShouldLog_SecondToTwentyNinthOccurrence_ReturnsFalse()
    {
        var throttle = new IdleWarningThrottle();
        Assert.True(throttle.ShouldLog());

        for (var i = 2; i <= 29; i++)
        {
            Assert.False(throttle.ShouldLog(), $"Kemunculan ke-{i} tidak boleh me-log warning.");
        }
        Assert.Equal(29, throttle.Count);
    }

    [Fact]
    public void ShouldLog_EveryThirtiethOccurrence_ReturnsTrue()
    {
        var throttle = new IdleWarningThrottle();

        for (var i = 1; i <= 29; i++)
        {
            throttle.ShouldLog();
        }

        Assert.True(throttle.ShouldLog()); // ke-30
        Assert.False(throttle.ShouldLog()); // ke-31
        Assert.Equal(31, throttle.Count);

        for (var i = 32; i <= 59; i++)
        {
            Assert.False(throttle.ShouldLog(), $"Kemunculan ke-{i} tidak boleh me-log warning.");
        }
        Assert.True(throttle.ShouldLog()); // ke-60
    }
}
