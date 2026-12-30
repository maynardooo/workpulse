using WorkPulse.Server.Auth;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Tes unit PairingVerifyRateLimiter (M-1): batas 5 kode salah per IP per
/// 15 menit, lalu kunci sementara. Kadaluarsa jendela tidak dites di sini
/// (pelacak memakai jam sistem langsung, sama seperti pelacak login —
/// LoginRateLimitTests juga tidak mengetesnya).
/// </summary>
public class PairingVerifyRateLimiterTests
{
    [Fact]
    public void Baru_TidakTerkunci()
    {
        var limiter = new PairingVerifyRateLimiter();
        Assert.False(limiter.IsLocked("10.0.0.1"));
    }

    [Fact]
    public void EmpatGagal_BelumTerkunci_LimaGagal_Terkunci()
    {
        var limiter = new PairingVerifyRateLimiter();
        for (var i = 0; i < 4; i++)
            limiter.RecordFailure("10.0.0.1");
        Assert.False(limiter.IsLocked("10.0.0.1"));
        limiter.RecordFailure("10.0.0.1");
        Assert.True(limiter.IsLocked("10.0.0.1"));
    }

    [Fact]
    public void IpLain_TidakIkutTerkunci()
    {
        var limiter = new PairingVerifyRateLimiter();
        for (var i = 0; i < 5; i++)
            limiter.RecordFailure("10.0.0.1");
        Assert.True(limiter.IsLocked("10.0.0.1"));
        Assert.False(limiter.IsLocked("10.0.0.2"));
    }

    [Fact]
    public void ResetFailures_MembukaKunci()
    {
        var limiter = new PairingVerifyRateLimiter();
        for (var i = 0; i < 5; i++)
            limiter.RecordFailure("10.0.0.1");
        Assert.True(limiter.IsLocked("10.0.0.1"));
        limiter.ResetFailures("10.0.0.1");
        Assert.False(limiter.IsLocked("10.0.0.1"));
    }

    [Fact]
    public void LockedRetryAfterSeconds_DalamJendela()
    {
        var limiter = new PairingVerifyRateLimiter();
        for (var i = 0; i < 5; i++)
            limiter.RecordFailure("10.0.0.1");
        var retryAfter = limiter.LockedRetryAfterSeconds("10.0.0.1");
        Assert.InRange(retryAfter, 1, 900);
    }
}
