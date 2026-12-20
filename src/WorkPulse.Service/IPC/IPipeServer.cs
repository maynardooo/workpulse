using System.IO.Pipelines;

namespace WorkPulse.Service.IPC;

/// <summary>
/// Abstraksi server pipe untuk menerima pesan dari Agen.
/// </summary>
public interface IPipeServer : IDisposable, IAsyncDisposable
{
    string PipeName { get; }
    Task RunAsync(CancellationToken cancellationToken = default);
    void EnsurePipeForSession(string sessionId, string userSid);
    void RemovePipeForSession(string sessionId);
}