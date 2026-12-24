using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Serialization;

namespace WorkPulse.Agent.Ipc;

/// <summary>
/// Antrean offline untuk transisi state Agent → Service.
/// Transisi yang gagal terkirim disimpan ke file JSONL lokal (fsync per append)
/// dan dikirim ulang saat pipe tersambung lagi.
/// Survive restart Agent karena data tersimpan di file, bukan hanya memori.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TransitionQueue : IAsyncDisposable
{
    private readonly string _queueFilePath;
    private readonly object _gate = new();
    private readonly JsonSerializerOptions _jsonOptions = AgentProtocolJsonOptions.Options;
    private bool _disposed;

    public const string DefaultQueueDirectory = @"C:\ProgramData\WorkPulse\Queue";
    public const string DefaultQueueFileName = "agent-queue.jsonl";

    public TransitionQueue(string? queueDirectory = null, string? queueFileName = null)
    {
        var dir = queueDirectory ?? DefaultQueueDirectory;
        var fileName = queueFileName ?? DefaultQueueFileName;
        try { Directory.CreateDirectory(dir); }
        catch { dir = Path.Combine(Path.GetTempPath(), "WorkPulseQueue"); Directory.CreateDirectory(dir); }
        _queueFilePath = Path.Combine(dir, fileName);
    }

    public void Enqueue(StateTransition transition)
    {
        if (_disposed) return;
        var line = JsonSerializer.Serialize(transition, _jsonOptions);
        lock (_gate)
        {
            if (File.Exists(_queueFilePath))
            {
                var lastLine = GetLastLine();
                if (lastLine is not null)
                {
                    var last = JsonSerializer.Deserialize<StateTransition>(lastLine, _jsonOptions);
                    if (last is not null &&
                        last.State == transition.State &&
                        last.App == transition.App &&
                        last.Title == transition.Title)
                    {
                        var merged = last with { End = transition.End };
                        ReplaceLastLine(JsonSerializer.Serialize(merged, _jsonOptions));
                        return;
                    }
                }
            }
            AppendLine(line);
        }
    }

    public List<StateTransition> DequeueAll()
    {
        lock (_gate)
        {
            var result = new List<StateTransition>();
            if (!File.Exists(_queueFilePath)) return result;
            var lines = File.ReadAllLines(_queueFilePath);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var transition = JsonSerializer.Deserialize<StateTransition>(line, _jsonOptions);
                if (transition is not null) result.Add(transition);
            }
            try { File.WriteAllText(_queueFilePath, string.Empty); } catch { }
            return result;
        }
    }

    public bool HasItems()
    {
        lock (_gate)
        {
            if (!File.Exists(_queueFilePath)) return false;
            return new FileInfo(_queueFilePath).Length > 0;
        }
    }

    private string? GetLastLine()
    {
        try
        {
            using var fs = new FileStream(_queueFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return null;
            fs.Seek(-1, SeekOrigin.End);
            var position = fs.Position;
            var sb = new StringBuilder();
            while (position > 0)
            {
                position--;
                fs.Seek(position, SeekOrigin.Begin);
                var b = (byte)fs.ReadByte();
                if (b == '\n' && sb.Length > 0) break;
                sb.Insert(0, (char)b);
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        catch { return null; }
    }

    private void AppendLine(string line)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            using var fs = new FileStream(_queueFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite,
                4096, FileOptions.WriteThrough);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        catch { }
    }

    private void ReplaceLastLine(string newLine)
    {
        try
        {
            var lines = File.ReadAllLines(_queueFilePath);
            if (lines.Length == 0) return;
            lines[lines.Length - 1] = newLine;
            File.WriteAllLines(_queueFilePath, lines);
        }
        catch { }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        return ValueTask.CompletedTask;
    }
}