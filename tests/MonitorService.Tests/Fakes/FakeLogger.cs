using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace MonitoringKantor.Service.Tests.Fakes;

/// <summary>
/// Fake logger minimal untuk unit test yang tidak perlu memverifikasi log.
/// </summary>
/// <typeparam name="T">Kategori logger.</typeparam>
public sealed class FakeLogger<T> : ILogger<T>, ILogger
{
    [SuppressMessage("Trimming", "IL2026", Justification = "Fake logger test helper.")]
    [SuppressMessage("Trimming", "IL3050", Justification = "Fake logger test helper.")]
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => false;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string>? formatter) { }

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new NullScope();
        private NullScope() { }
        public void Dispose() { }
    }
}
