using System.Collections.Concurrent;
using System.Text.Json;
using MonitoringKantor.Core.Collection;
using MonitoringKantor.Core.Domain;
using MonitoringKantor.Core.Storage;

namespace MonitoringKantor.Service.IPC;

/// <summary>
/// Implementasi <see cref="IAgentObservationStore"/> yang meneruskan observasi Agen
/// ke <see cref="MonitoringCoordinator"/> dan <see cref="IDailyReportStore"/> yang sudah ada.
/// </summary>
public sealed class AgentObservationStore : IAgentObservationStore
{
    private readonly DailyReportContext _context;
    private readonly MonitoringOptions _options;
    private readonly IDailyReportStore _store;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MonitoringCoordinator? _coordinator;
    private bool _disposed;

    public AgentObservationStore(DailyReportContext context, MonitoringOptions options, IDailyReportStore store)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);

        _context = context;
        _options = options;
        _store = store;
        _jsonOptions = new JsonSerializerOptions()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true
        };
    }

    /// <inheritdoc />
    public async Task ProcessAsync(AgentObservation observation, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(observation);

        var trimmed = SanitizePathFields(observation);
        Validate(trimmed);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _coordinator ??= new MonitoringCoordinator(_context, _options, _store);
            await _coordinator.ProcessAsync(trimmed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gate.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _gate.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static AgentObservation SanitizePathFields(AgentObservation observation)
    {
        // Trust boundary: abaikan path/argumen yang mungkin dikirim Agen.
        var app = observation.App;
        var windowTitle = observation.WindowTitle;
        var document = observation.Document;

        if (!string.IsNullOrEmpty(app) && (app.Contains('/') || app.Contains('\\') || app.Contains('\0')))
            throw new ArgumentException("Field app tidak boleh berisi path atau karakter kontrol.", nameof(observation));
        if (!string.IsNullOrEmpty(windowTitle) && (windowTitle.Contains('/') || windowTitle.Contains('\\') || windowTitle.Contains('\0')))
            throw new ArgumentException("Field window_title tidak boleh berisi path atau karakter kontrol.", nameof(observation));
        if (!string.IsNullOrEmpty(document) && (document.Contains('/') || document.Contains('\\') || document.Contains('\0')))
            throw new ArgumentException("Field document tidak boleh berisi path atau karakter kontrol.", nameof(observation));

        return observation;
    }

    private void Validate(AgentObservation observation)
    {
        // Validasi JSON contract: tidak ada field asing yang boleh lolos.
        try
        {
            var json = JsonSerializer.Serialize(observation, _jsonOptions);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "timestamp", "app", "idle_for", "state_override", "window_title",
                "browser", "url", "title", "application", "document", "meeting_source", "meeting_url"
            };

            foreach (var property in root.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                    throw new ArgumentException($"Field tidak dikenali: {property.Name}.", nameof(observation));
            }
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("JSON observasi tidak valid.", nameof(observation), ex);
        }
    }
}
