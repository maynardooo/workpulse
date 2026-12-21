using System;
using System.Collections.Generic;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using WorkPulse.Agent;
using WorkPulse.Core.Collection;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian heartbeat (Anomaly 3).
/// Memverifikasi bahwa baris heartbeat muncul setiap 60 iterasi tanpa menunggu waktu nyata,
/// menggunakan IClock palsu. Kegagalan pencatatan heartbeat dicatat sebagai Error.
/// </summary>
public sealed class ObservationHeartbeatTests
{
    private sealed class TestSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset Now { get; set; }
        public TestClock(DateTimeOffset now) => Now = now;
    }

    /// <summary>
    /// Heartbeat harus ditulis tepat pada iterasi ke-60, tidak sebelumnya.
    /// Tidak menunggu waktu nyata — IClock palsu digunakan.
    /// </summary>
    [Fact]
    public void Heartbeat_WritesEvery60Iterations()
    {
        var sink = new TestSink();
        var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var heartbeat = new ObservationHeartbeat(logger, clock);

        for (int i = 1; i <= 60; i++)
            heartbeat.Tick();

        Assert.Single(sink.Events);
        var msg = Render(sink.Events[0]);
        Assert.Equal(LogEventLevel.Information, sink.Events[0].Level);
        Assert.Contains("heartbeat OK", msg);
    }

    /// <summary>
    /// Sebelum iterasi ke-60 tidak boleh ada heartbeat.
    /// </summary>
    [Fact]
    public void Heartbeat_NotWrittenBefore60Iterations()
    {
        var sink = new TestSink();
        var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var heartbeat = new ObservationHeartbeat(logger, clock);

        for (int i = 1; i < 60; i++)
            heartbeat.Tick();

        Assert.Empty(sink.Events);
    }

    /// <summary>
    /// Heartbeat ditulis berulang setiap 60 iterasi (60, 120, 180, dst.).
    /// </summary>
    [Fact]
    public void Heartbeat_WrittenEvery60IterationsRepeatedly()
    {
        var sink = new TestSink();
        var logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Sink(sink)
            .CreateLogger();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var heartbeat = new ObservationHeartbeat(logger, clock);

        for (int i = 1; i <= 120; i++)
            heartbeat.Tick();

        Assert.Equal(2, sink.Events.Count);
    }

    /// <summary>
    /// Kegagalan pencatatan heartbeat (logger/sink melempar) harus ditangkap
    /// dan dicatat sebagai Error, tidak dibiarkan meluasi sebagai exception tak tertangani.
    /// </summary>
    [Fact]
    public void Heartbeat_LogsErrorWhenInformationWriteFails()
    {
        var logger = new ThrowingLogger();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.FromHours(7)));
        var heartbeat = new ObservationHeartbeat(logger, clock);

        // Sanity: ThrowingLogger.Information(string, object?) benar-benar melempar
        Assert.Throws<InvalidOperationException>(() => logger.Information("tpl {0}", (object)"val"));

        for (int i = 1; i <= 60; i++)
            heartbeat.Tick();

        // Information throw → catch block memanggil Error → ErrorLogged harus true
        Assert.True(logger.ErrorLogged, "Catch block harus mencatat Error saat Information gagal");
    }

    private static string Render(LogEvent evt)
    {
        return evt.MessageTemplate.Render(evt.Properties);
    }

    /// <summary>
    /// Serilog.ILogger wrapper yang melempar exception saat
    /// <c>Information(string, object?)</c> dipanggil, sehingga memicu catch block
    /// di <see cref="ObservationHeartbeat"/>. Serilog.Logger menangkap exception
    /// dari sink secara internal, sehingga tidak dapat digunakan untuk menguji
    /// catch block — wrapper manual diperlukan.
    /// </summary>
    private sealed class ThrowingLogger : Serilog.ILogger
    {
        public bool ErrorLogged { get; private set; }

        #region Debug
        public void Debug(string messageTemplate) { }
        public void Debug(string messageTemplate, object? propertyValue) { }
        public void Debug(string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Debug(string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Debug(string messageTemplate, params object?[]? propertyValues) { }
        public void Debug(Exception? exception, string messageTemplate) { }
        public void Debug(Exception? exception, string messageTemplate, object? propertyValue) { }
        public void Debug(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Debug(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Debug(Exception? exception, string messageTemplate, params object?[]? propertyValues) { }
        public void Debug<T>(Exception? exception, string messageTemplate, T propertyValue) { }
        public void Debug<T>(string messageTemplate, T propertyValue) { }
        #endregion

        #region Information
        public void Information(string messageTemplate) { }
        public void Information(string messageTemplate, object? propertyValue) => throw new InvalidOperationException("Logger gagal saat Information");
        public void Information(string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Information(string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Information(string messageTemplate, params object?[]? propertyValues) { }
        public void Information(Exception? exception, string messageTemplate) { }
        public void Information(Exception? exception, string messageTemplate, object? propertyValue) { }
        public void Information(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Information(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Information(Exception? exception, string messageTemplate, params object?[]? propertyValues) { }
        public void Information<T>(Exception? exception, string messageTemplate, T propertyValue) { }
        public void Information<T>(string messageTemplate, T propertyValue) => throw new InvalidOperationException("Logger gagal saat Information");
        #endregion

        #region Warning
        public void Warning(string messageTemplate) { }
        public void Warning(string messageTemplate, object? propertyValue) { }
        public void Warning(string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Warning(string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Warning(string messageTemplate, params object?[]? propertyValues) { }
        public void Warning(Exception? exception, string messageTemplate) { }
        public void Warning(Exception? exception, string messageTemplate, object? propertyValue) { }
        public void Warning(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Warning(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Warning(Exception? exception, string messageTemplate, params object?[]? propertyValues) { }
        public void Warning<T>(Exception? exception, string messageTemplate, T propertyValue) { }
        public void Warning<T>(string messageTemplate, T propertyValue) { }
        #endregion

        #region Error
        public void Error(string messageTemplate) { }
        public void Error(string messageTemplate, object? propertyValue) { }
        public void Error(string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Error(string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Error(string messageTemplate, params object?[]? propertyValues) { }
        public void Error(Exception? exception, string messageTemplate) => ErrorLogged = true;
        public void Error(Exception? exception, string messageTemplate, object? propertyValue) { }
        public void Error(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Error(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Error(Exception? exception, string messageTemplate, params object?[]? propertyValues) { }
        public void Error<T>(Exception? exception, string messageTemplate, T propertyValue) { }
        public void Error<T>(string messageTemplate, T propertyValue) { }
        #endregion

        #region Fatal
        public void Fatal(string messageTemplate) { }
        public void Fatal(string messageTemplate, object? propertyValue) { }
        public void Fatal(string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Fatal(string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Fatal(string messageTemplate, params object?[]? propertyValues) { }
        public void Fatal(Exception? exception, string messageTemplate) { }
        public void Fatal(Exception? exception, string messageTemplate, object? propertyValue) { }
        public void Fatal(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1) { }
        public void Fatal(Exception? exception, string messageTemplate, object? propertyValue0, object? propertyValue1, object? propertyValue2) { }
        public void Fatal(Exception? exception, string messageTemplate, params object?[]? propertyValues) { }
        public void Fatal<T>(Exception? exception, string messageTemplate, T propertyValue) { }
        public void Fatal<T>(string messageTemplate, T propertyValue) { }
        #endregion

        public Serilog.ILogger ForContext<T>() => this;
        public Serilog.ILogger ForContext(string propertyName, object? value, bool destructureObjects = false) => this;
        public Serilog.ILogger ForContext(params Serilog.Core.Enrichers.PropertyEnricher[] propertyEnrichers) => this;
        public void Write(LogEvent logEvent) { }
        public void Dispose() { }
    }
}