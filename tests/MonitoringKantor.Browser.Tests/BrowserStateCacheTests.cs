using Xunit;

namespace MonitoringKantor.Browser.Tests;

public sealed class BrowserStateCacheTests
{
    [Fact]
    public void Cache_MenolakDuplikatDanMenerimaSesiBaru()
    {
        var cache = new BrowserStateCache();
        Assert.True(cache.Apply(TestSnapshots.Create(sequence: 2)));
        Assert.False(cache.Apply(TestSnapshots.Create(sequence: 2)));
        Assert.False(cache.Apply(TestSnapshots.Create(sequence: 1)));
        Assert.True(cache.Apply(TestSnapshots.Create(sequence: 1) with { SessionId = "session-baru" }));
        Assert.Equal("session-baru", cache.Get(BrowserKind.Chrome)!.SessionId);
    }

    [Fact]
    public void Cache_MengeluarkanSnapshotSetelahTtl()
    {
        var time = new FakeTimeProvider();
        var cache = new BrowserStateCache(time);
        cache.Apply(TestSnapshots.Create());
        time.Advance(BrowserProtocol.SnapshotLifetime - TimeSpan.FromTicks(1));
        Assert.NotNull(cache.Get(BrowserKind.Chrome));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Null(cache.Get(BrowserKind.Chrome));
    }

    [Fact]
    public void Cache_MemisahkanBrowserDanClearSaatRestart()
    {
        var cache = new BrowserStateCache();
        cache.Apply(TestSnapshots.Create(BrowserKind.Chrome));
        cache.Apply(TestSnapshots.Create(BrowserKind.Edge));
        Assert.Equal(2, cache.GetAllFresh().Count);
        cache.Remove(BrowserKind.Chrome);
        Assert.Null(cache.Get(BrowserKind.Chrome));
        Assert.NotNull(cache.Get(BrowserKind.Edge));
        cache.Clear();
        Assert.Empty(cache.GetAllFresh());
    }

    [Fact]
    public async Task Cache_SequenceTertinggiMenangSaatApplyParalel()
    {
        var cache = new BrowserStateCache();
        await Parallel.ForAsync(1, 501, async (value, _) =>
        {
            await Task.Yield();
            cache.Apply(TestSnapshots.Create(sequence: value));
        });
        Assert.Equal(500, cache.Get(BrowserKind.Chrome)!.Sequence);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }
}
