using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WorkPulse.Agent.Ipc;
using WorkPulse.Core.Serialization;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using Xunit;

namespace WorkPulse.Service.Tests;

// AgentCommandServer + AgentLauncher Windows-only (atribut platform);
// test ini memakai pipe bernama .NET yang jalan di Linux juga, tanpa API
// Windows — hanya konstruksi + protokol yang diuji.
#pragma warning disable CA1416

/// <summary>
/// Pengujian jalur perintah shutdown Agent (H-C2): Service mengirim
/// perintah shutdown ke pipe perintah MILIK Agent
/// (<c>WorkPulse.Agent.Cmd.{SessionId}</c>), bukan ke pipe Service sendiri.
/// Sebelum perbaikan, AgentLauncher connect sebagai client ke pipe
/// <c>WorkPulse.Agent.{SessionId}</c> milik Service — pesan jatuh ke
/// <c>default:</c> handler → ArgumentException → selalu TerminateProcess.
/// Tes di sini memakai pipe bernama .NET asli (jalan di Linux) agar
/// interoperabilitas kedua ujung terbukti, bukan hanya fake.
/// </summary>
public sealed class AgentCommandTests
{
    private const string DellUserSid = "S-1-5-21-2052957248-3151081838-3901093504-1001";

    private sealed record TestCommandResponse
    {
        public int ProtocolVersion { get; init; }
        public string Type { get; init; } = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public bool Accepted { get; init; }
        public string? ErrorCode { get; init; }
        public string? ErrorMessage { get; init; }
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (read == 0)
                throw new EndOfStreamException("EOF saat membaca dari pipe.");
            totalRead += read;
        }
    }

    private static string CommandJson(int protocolVersion, string type, string sessionId)
        => JsonSerializer.Serialize(
            new { protocol_version = protocolVersion, type, session_id = sessionId },
            AgentProtocolJsonOptions.Options);

    private static async Task<TestCommandResponse> SendCommandAsync(string pipeName, string json, CancellationToken cancellationToken = default)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try
            {
                await client.ConnectAsync(2000, cancellationToken);
                break;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                if (DateTime.UtcNow >= deadline)
                    throw;
                await Task.Delay(100, cancellationToken);
            }
        }

        var payload = Encoding.UTF8.GetBytes(json);
        await client.WriteAsync(BitConverter.GetBytes(payload.Length), cancellationToken);
        await client.WriteAsync(payload, cancellationToken);
        await client.FlushAsync(cancellationToken);

        var lengthBuffer = new byte[4];
        await ReadExactAsync(client, lengthBuffer, cancellationToken);
        var length = BitConverter.ToInt32(lengthBuffer, 0);
        var responseBuffer = new byte[length];
        await ReadExactAsync(client, responseBuffer, cancellationToken);
        return JsonSerializer.Deserialize<TestCommandResponse>(responseBuffer, AgentProtocolJsonOptions.Options)!;
    }

    private static async Task<AgentCommandServer> StartServerAsync(int sessionId, TaskCompletionSource shutdownReceived)
    {
        var server = new AgentCommandServer(
            sessionId,
            () =>
            {
                shutdownReceived.TrySetResult();
                return Task.CompletedTask;
            },
            DellUserSid);
        await server.RunAsync();
        return server;
    }

    /// <summary>
    /// H-C2: nama pipe perintah sama di kedua ujung, dan BERBEDA dari pipe
    /// Service (WorkPulse.Agent.{SessionId}) — inilah inti perbaikannya.
    /// </summary>
    [Fact]
    public void CommandPipeName_MatchesOnBothSides_AndDiffersFromServicePipe()
    {
        Assert.Equal("WorkPulse.Agent.Cmd.2", AgentCommandServer.CommandPipeName(2));
        Assert.Equal(AgentCommandServer.CommandPipeName(2), AgentLauncher.CommandPipeName(2));
        Assert.NotEqual("WorkPulse.Agent.2", AgentLauncher.CommandPipeName(2));
    }

    /// <summary>
    /// H-C2: perintah shutdown yang valid sampai ke handler Agent (callback
    /// dipanggil) dan dibalas shutdown_ack — bukan ArgumentException/default.
    /// </summary>
    [Fact]
    public async Task ShutdownCommand_ReachesAgentHandler_AndIsAcked()
    {
        var shutdownReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(4242, shutdownReceived);

        var response = await SendCommandAsync(
            AgentCommandServer.CommandPipeName(4242),
            CommandJson(1, "shutdown", "4242"));

        Assert.True(response.Accepted);
        Assert.Equal("shutdown_ack", response.Type);
        Assert.True(
            await Task.WhenAny(shutdownReceived.Task, Task.Delay(30000)) == shutdownReceived.Task,
            "Callback shutdown Agent tidak dipanggil.");
    }

    /// <summary>
    /// H-C2: tipe perintah yang tidak dikenal ditolak, callback tidak dipanggil.
    /// </summary>
    [Fact]
    public async Task UnknownCommandType_IsRejected_WithoutCallback()
    {
        var shutdownReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(4243, shutdownReceived);

        var response = await SendCommandAsync(
            AgentCommandServer.CommandPipeName(4243),
            CommandJson(1, "restart", "4243"));

        Assert.False(response.Accepted);
        Assert.Equal("unsupported_message_type", response.ErrorCode);
        Assert.False(shutdownReceived.Task.IsCompleted);
    }

    /// <summary>
    /// H-C2: perintah dengan session_id yang salah ditolak — Agent hanya
    /// menerima perintah untuk sesinya sendiri.
    /// </summary>
    [Fact]
    public async Task WrongSessionId_IsRejected_WithoutCallback()
    {
        var shutdownReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(4244, shutdownReceived);

        var response = await SendCommandAsync(
            AgentCommandServer.CommandPipeName(4244),
            CommandJson(1, "shutdown", "9999"));

        Assert.False(response.Accepted);
        Assert.Equal("session_mismatch", response.ErrorCode);
        Assert.False(shutdownReceived.Task.IsCompleted);
    }

    /// <summary>
    /// H-C2: versi protokol yang tidak didukung ditolak.
    /// </summary>
    [Fact]
    public async Task UnsupportedProtocolVersion_IsRejected()
    {
        var shutdownReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(4245, shutdownReceived);

        var response = await SendCommandAsync(
            AgentCommandServer.CommandPipeName(4245),
            CommandJson(2, "shutdown", "4245"));

        Assert.False(response.Accepted);
        Assert.Equal("unsupported_protocol_version", response.ErrorCode);
        Assert.False(shutdownReceived.Task.IsCompleted);
    }

    /// <summary>
    /// H-C2 (sisi Service): SendShutdownViaPipeAsync milik AgentLauncher
    /// benar-benar sampai ke AgentCommandServer dan callback dipanggil —
    /// ujung-ke-ujung dengan objek produksi, bukan fake.
    /// </summary>
    [Fact]
    public async Task LauncherSendShutdown_ReachesRealAgentCommandServer()
    {
        var shutdownReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(4246, shutdownReceived);

        var launcher = new AgentLauncher(
            NullLogger<AgentLauncher>.Instance,
            Options.Create(new ServiceOptions()),
            Options.Create(new AgentLaunchOptions()));

        var sent = await launcher.SendShutdownViaPipeAsync(
            AgentLauncher.CommandPipeName(4246), 4246, 1234, CancellationToken.None);

        Assert.True(sent);
        Assert.True(
            await Task.WhenAny(shutdownReceived.Task, Task.Delay(30000)) == shutdownReceived.Task,
            "Callback shutdown Agent tidak dipanggil oleh pengiriman launcher.");
    }

    /// <summary>
    /// H-C2 (sisi Service): session_id yang dikirim launcher adalah ID SESI —
    /// bila salah, Agent menolak dan launcher melaporkan gagal (false),
    /// sehingga StopAgentAsync jatuh ke fallback TerminateProcess.
    /// </summary>
    [Fact]
    public async Task LauncherSendShutdown_WithWrongSessionId_ReturnsFalse()
    {
        var shutdownReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartServerAsync(4247, shutdownReceived);

        var launcher = new AgentLauncher(
            NullLogger<AgentLauncher>.Instance,
            Options.Create(new ServiceOptions()),
            Options.Create(new AgentLaunchOptions()));

        var sent = await launcher.SendShutdownViaPipeAsync(
            AgentLauncher.CommandPipeName(4247), 9999, 1234, CancellationToken.None);

        Assert.False(sent);
        Assert.False(shutdownReceived.Task.IsCompleted);
    }

    /// <summary>
    /// H-C2 (sisi Service): pipe perintah tidak ada → false, tanpa melempar —
    /// StopAgentAsync harus lanjut ke fallback, bukan crash.
    /// </summary>
    [Fact]
    public async Task LauncherSendShutdown_NoPipe_ReturnsFalseWithoutThrowing()
    {
        var launcher = new AgentLauncher(
            NullLogger<AgentLauncher>.Instance,
            Options.Create(new ServiceOptions()),
            Options.Create(new AgentLaunchOptions()));

        var sent = await launcher.SendShutdownViaPipeAsync(
            AgentLauncher.CommandPipeName(4299), 4299, 1234, CancellationToken.None);

        Assert.False(sent);
    }

    /// <summary>
    /// H-C2: ACL pipe perintah sama kebijakannya dengan pipe Service —
    /// tepat 3 ACE Allow, tanpa Everyone/Anonymous.
    /// </summary>
    [Fact]
    public void BuildPipeAccessRules_HasExactlyThreeAllowEntries()
    {
        var rules = AgentCommandServer.BuildPipeAccessRules(DellUserSid);

        Assert.Equal(3, rules.Count);

        Assert.Equal("S-1-5-18", rules[0].Sid);
        Assert.Equal(PipeAccessRights.FullControl, rules[0].Rights);

        Assert.Equal("S-1-5-32-544", rules[1].Sid);
        Assert.Equal(PipeAccessRights.FullControl, rules[1].Rights);

        Assert.Equal(DellUserSid, rules[2].Sid);
        Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, rules[2].Rights);
    }

    [Fact]
    public void BuildPipeAccessRules_HasNoEveryoneOrAnonymousEntry()
    {
        var rules = AgentCommandServer.BuildPipeAccessRules(DellUserSid);
        var sids = rules.Select(rule => rule.Sid).ToList();

        Assert.DoesNotContain("S-1-1-0", sids);
        Assert.DoesNotContain("S-1-5-7", sids);
    }
}

#pragma warning restore CA1416
