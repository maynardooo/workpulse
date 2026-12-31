using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkPulse.Core.Privacy;
using WorkPulse.Service.Agent;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.LiveState;
using WorkPulse.Service.Session;
using WorkPulse.Service.Uploader;
using WorkPulse.Service.Update;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian <see cref="ClientUpdateService"/> + <see cref="UpdateWorker"/>
/// + parse field <c>update</c> di <see cref="LiveStateReporter"/>.
/// Semua tes jalan di Linux (launcher/watchdog/tracker difake, direktori temp,
/// platform diinjeksi () => true). Logika Windows-only diuji lewat fake,
/// bukan dengan menjalankan binari Windows.
/// </summary>
public sealed class ClientUpdateServiceTests : IDisposable
{
    [Theory]
    [InlineData("/client/updates/package/1.0.0", true)]
    [InlineData("https://evil.example/client/updates/package/1.0.0", false)]
    [InlineData("//evil.example/client/updates/package/1.0.0", false)]
    [InlineData("/client/updates/package/../secret", false)]
    [InlineData("/other/path", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryResolvePackageUrl_OnlyRelativeSameOrigin(string? url, bool expected)
    {
        var ok = ClientUpdateService.TryResolvePackageUrl(
            new Uri("http://127.0.0.1:5199"), url, out var resolved);
        Assert.Equal(expected, ok);
        if (ok)
        {
            Assert.Equal("127.0.0.1", resolved.Host);
        }
    }

    // ---------- fakes ----------

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose()
        {
        }
    }

    private sealed class NullLogger<T> : ILogger<T>
    {
        public static readonly NullLogger<T> Instance = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public sealed record Entry(LogLevel Level, string Message);
        public List<Entry> Entries { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new Entry(logLevel, formatter(state, exception)));
        }

        public bool Has(LogLevel level, string code) =>
            Entries.Any(e => e.Level == level && e.Message.Contains(code, StringComparison.Ordinal));
    }

    private sealed class FakeTokenStore : ITokenStore
    {
        public string? Token { get; set; } = "tok-123";
        public string? ReadToken() => Token;
        public void WriteToken(string token) => Token = token;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public byte[] ZipBytes { get; set; } = Array.Empty<byte>();
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var response = new HttpResponseMessage(StatusCode);
            if (StatusCode == HttpStatusCode.OK)
            {
                response.Content = new ByteArrayContent(ZipBytes);
            }

            return Task.FromResult(response);
        }
    }

    private sealed class FakeLauncher : IAgentLauncher
    {
        private int _nextPid = 1000;
        public List<SessionInfo> LaunchedSessions { get; } = new();
        public List<AgentProcessInfo> Stopped { get; } = new();
        public bool ThrowOnStop { get; set; }
        public bool FailStopKeepAlive { get; set; }

        public Task<AgentProcessInfo> LaunchAgentAsync(SessionInfo sessionInfo, CancellationToken cancellationToken = default)
        {
            LaunchedSessions.Add(sessionInfo);
            return Task.FromResult(AgentProcessInfo.Create(
                _nextPid++, sessionInfo.SessionId, sessionInfo.UserSid,
                new SafeProcessHandle()));
        }

        public Task<bool> StopAgentAsync(AgentProcessInfo processInfo, CancellationToken cancellationToken = default)
        {
            if (ThrowOnStop)
            {
                throw new InvalidOperationException("stop gagal (simulasi)");
            }

            if (FailStopKeepAlive)
            {
                return Task.FromResult(false); // tetap hidup
            }

            processInfo.HasExited = true;
            Stopped.Add(processInfo);
            return Task.FromResult(true);
        }

        public bool IsProcessAlive(AgentProcessInfo processInfo) => !processInfo.HasExited;
    }

    private sealed class FakeWatchdog : IAgentWatchdog
    {
        private readonly Dictionary<int, (AgentProcessInfo Info, SessionInfo Session)> _tracked = new();
        private readonly Dictionary<int, DateTimeOffset> _heartbeats = new();
        private readonly Dictionary<int, int> _heartbeatReads = new();
        private readonly object _lock = new();

        public bool IsRunning => _tracked.Count > 0;

        /// <summary>
        /// Bila true, heartbeat pertama sesudah benih registrasi tampak pada
        /// pembacaan berikutnya (simulasi Agent baru mengirim heartbeat).
        /// Deterministik tanpa waktu nyata: versi lama memakai Task.Delay(50)
        /// yang balapan dengan penangkapan benih di WaitForHeartbeatsAsync —
        /// bila thread produksi tertunda >50 ms, benih sudah nilai masa depan
        /// dan verifikasi timeout; bila Task.Run tertunda, timeout juga.
        /// </summary>
        public bool SimulateHeartbeatOnRegister { get; set; } = true;

        public List<int> RegisteredPids { get; } = new();
        public List<int> UnregisteredPids { get; } = new();

        public Task RegisterAsync(AgentProcessInfo processInfo, SessionInfo sessionInfo, Func<SessionInfo, CancellationToken, Task<AgentProcessInfo>> launchFunc, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _tracked[processInfo.ProcessId] = (processInfo, sessionInfo);
                // Benih heartbeat = waktu registrasi, seperti AgentWatchdog (H-C1).
                _heartbeats[processInfo.ProcessId] = DateTimeOffset.UtcNow;
                _heartbeatReads[processInfo.ProcessId] = 0;
                RegisteredPids.Add(processInfo.ProcessId);
            }

            return Task.CompletedTask;
        }

        public Task UnregisterAsync(int processId, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _tracked.Remove(processId);
                _heartbeats.Remove(processId);
                UnregisteredPids.Add(processId);
            }

            return Task.CompletedTask;
        }

        public Task CheckAndRestartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateHeartbeatAsync(string sessionId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                foreach (var kvp in _tracked.Values)
                {
                    if (kvp.Info.SessionId.ToString() == sessionId)
                    {
                        _heartbeats[kvp.Info.ProcessId] = receivedAt;
                    }
                }
            }

            return Task.CompletedTask;
        }

        public IReadOnlyDictionary<int, AgentProcessInfo> GetTrackedProcesses()
        {
            lock (_lock)
            {
                return _tracked.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Info);
            }
        }

        public DateTimeOffset? GetLastHeartbeat(int processId)
        {
            lock (_lock)
            {
                if (!_heartbeats.TryGetValue(processId, out var last)) return null;
                // Pembacaan pertama = benih registrasi; berikutnya heartbeat
                // sungguhan (benih + 1 detik) bila simulasi aktif.
                var reads = _heartbeatReads.GetValueOrDefault(processId);
                _heartbeatReads[processId] = reads + 1;
                return SimulateHeartbeatOnRegister && reads >= 1
                    ? last + TimeSpan.FromSeconds(1)
                    : last;
            }
        }
    }

#pragma warning disable CS0067 // Event tidak pernah dinaikkan di tes ini.
    private sealed class FakeSessionTracker : ISessionTracker
    {
        public event EventHandler<SessionChangeEventArgs>? SessionChanged;
        public SessionInfo Session { get; } = SessionInfo.Create(
            2, "S-1-5-21-test", "TEST\\dell", SessionState.Active,
            isConsole: true, DateTime.UtcNow);

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<SessionInfo>> GetActiveConsoleSessionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SessionInfo>>(new[] { Session });
        public Task<SessionInfo?> GetSessionAsync(int sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<SessionInfo?>(sessionId == Session.SessionId ? Session : null);
        public int GetActiveConsoleSessionId() => Session.SessionId;
        public nint GetUserToken(int sessionId) => nint.Zero;
        public bool IsRunning => true;
        public DateTime GetSessionTime(int sessionId) => DateTime.UtcNow;
        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore CS0067


    // Kunci uji signed update (bukan kunci rilis).
    private static readonly ECDsa TestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static byte[] SignZip(byte[] zipBytes, string version, long sequence, string kind = "update")
    {
        var entries = new List<(string, byte[])>();
        using (var ms = new MemoryStream(zipBytes))
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
        {
            foreach (var e in archive.Entries.Where(e => !e.FullName.EndsWith('/')))
            {
                using var s = e.Open(); using var m = new MemoryStream(); s.CopyTo(m);
                entries.Add((e.FullName.Replace('\\', '/'), m.ToArray()));
            }
        }
        var now = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["schema"] = 1,
            ["product"] = "WorkPulse.Agent",
            ["kind"] = kind,
            ["version"] = version,
            ["sequence"] = sequence,
            ["min_service_version"] = "1.0.0",
            ["issued_at"] = now.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["expires_at"] = now.AddDays(180).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["key_id"] = "test-key",
            ["files"] = entries.OrderBy(e => e.Item1, StringComparer.Ordinal).Select(e =>
                new Dictionary<string, object?>
                {
                    ["path"] = e.Item1,
                    ["size"] = e.Item2.Length,
                    ["sha256"] = Convert.ToHexString(SHA256.HashData(e.Item2)).ToLowerInvariant()
                }).ToList(),
        });
        var signed = Encoding.ASCII.GetBytes("WorkPulse.AgentUpdate.v1\n").Concat(payload).ToArray();
        var sig = TestKey.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var outMs = new MemoryStream();
        using (var archive = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries.Concat(new[]
                { ("META-INF/workpulse-update.json", payload), ("META-INF/workpulse-update.sig", sig) }))
            {
                var entry = archive.CreateEntry(name);
                using var s = entry.Open(); s.Write(content);
            }
        }
        return outMs.ToArray();
    }
    private static Dictionary<string, string> TestPublicKeys() => new()
    { ["test-key"] = Convert.ToBase64String(TestKey.ExportSubjectPublicKeyInfo()) };

    // ---------- setup ----------

    private readonly string _root;
    private readonly string _agentDir;
    private readonly string _updatesDir;
    private readonly FakeLauncher _launcher = new();
    private readonly FakeWatchdog _watchdog = new();
    private readonly FakeSessionTracker _tracker = new();
    private readonly FakeHandler _handler = new();
    private readonly ListLogger<ClientUpdateService> _logger = new();
    private readonly byte[] _newPackageBytes;
    private readonly string _newPackageSha256;

    public ClientUpdateServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "wp-upd-tests-" + Guid.NewGuid().ToString("N"));
        _agentDir = Path.Combine(_root, "Agent");
        _updatesDir = Path.Combine(_root, "Updates");
        Directory.CreateDirectory(_agentDir);

        // File Agent lama.
        File.WriteAllText(Path.Combine(_agentDir, "WorkPulseAgent.exe"), "agent-lama-v1.0.40");
        File.WriteAllText(Path.Combine(_agentDir, "System.Runtime.dll"), "runtime-lama");

        // Paket baru: zip berisi WorkPulseAgent.exe + dll baru.
        var pkgDir = Path.Combine(_root, "pkg");
        Directory.CreateDirectory(pkgDir);
        File.WriteAllText(Path.Combine(pkgDir, "WorkPulseAgent.exe"), "agent-baru-v1.0.41");
        File.WriteAllText(Path.Combine(pkgDir, "System.Runtime.dll"), "runtime-baru");
        var zipPath = Path.Combine(_root, "pkg.zip");
        ZipFile.CreateFromDirectory(pkgDir, zipPath);
        ClientUpdateService.TestPublicKeysOverride = TestPublicKeys();
        _newPackageBytes = SignZip(File.ReadAllBytes(zipPath), "1.0.41", 1);
        _newPackageSha256 = Convert.ToHexString(SHA256.HashData(_newPackageBytes)).ToLowerInvariant();

        _handler.ZipBytes = _newPackageBytes;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort.
        }
    }

    private ClientUpdateService CreateService(
        UpdateOptions? options = null,
        FakeHandler? handler = null,
        bool heartbeatOnRegister = true,
        Func<string, string?>? versionReader = null)
    {
        _watchdog.SimulateHeartbeatOnRegister = heartbeatOnRegister;
        return new ClientUpdateService(
            Options.Create(options ?? new UpdateOptions
            {
                Enabled = true,
                CheckIntervalSeconds = 30,
                VerifyTimeoutSeconds = 2,
                UpdatesDirectory = _updatesDir,
            }),
            Options.Create(new ServiceOptions
            {
                AgentExePath = Path.Combine(_agentDir, "WorkPulseAgent.exe"),
                AgentWorkingDir = _agentDir,
            }),
            Options.Create(new UploaderOptions
            {
                ServerBaseUrl = "http://127.0.0.1:5199",
                ClientId = "test-client-1",
            }),
            new FakeTokenStore(),
            _launcher,
            _watchdog,
            _tracker,
            _logger,
            reporter: null,
            httpClient: new HttpClient(handler ?? _handler),
            localAgentVersionReader: versionReader ?? (_ => "1.0.40"),
            platformCheck: () => true,
            verifyPollInterval: TimeSpan.FromMilliseconds(10));
    }

    private UpdateInfo Info(
        string version = "1.0.41",
        string? sha256 = null,
        string? minService = null,
        long sizeBytes = -1) =>
        new(
            version,
            sha256 ?? _newPackageSha256,
            "/client/updates/package/" + version,
            minService,
            sizeBytes < 0 ? _newPackageBytes.Length : sizeBytes,
            Sequence: 1, Kind: "update", KeyId: "test-key");

    private async Task RegisterOldAgentAsync()
    {
        var oldInfo = AgentProcessInfo.Create(
            100, _tracker.Session.SessionId, _tracker.Session.UserSid,
            new SafeProcessHandle());
        await _watchdog.RegisterAsync(oldInfo, _tracker.Session, (s, ct) => _launcher.LaunchAgentAsync(s, ct));
    }

    private static async Task<bool> RunUpdateAsync(ClientUpdateService service, UpdateInfo info)
    {
        service.NotifyUpdateAvailable(info);
        return await service.CheckPendingUpdateAsync();
    }

    private string ReadAgentExe() => File.ReadAllText(Path.Combine(_agentDir, "WorkPulseAgent.exe"));

    /// <summary>
    /// Baca exe Agent yang tahan transient: saat worker menukar file, exe
    /// sesaat tidak ada / terkunci (sharing violation). Polling harus
    /// menganggapnya "belum tertukar", bukan menggagalkan tes.
    /// </summary>
    private string? TryReadAgentExe()
    {
        try
        {
            return ReadAgentExe();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------- tes update ----------

    [Fact]
    public async Task HashCocok_UpdateBerhasil_FileBaruDipakai_BackupDibuat()
    {
        await RegisterOldAgentAsync();
        var service = CreateService();

        var ok = await RunUpdateAsync(service, Info());

        Assert.True(ok);
        Assert.Equal("agent-baru-v1.0.41", ReadAgentExe());
        Assert.Equal("runtime-baru", File.ReadAllText(Path.Combine(_agentDir, "System.Runtime.dll")));

        // Backup Agent lama dibuat sebelum tukar + backup.json terisi.
        var backupDir = Path.Combine(_updatesDir, "backup-1.0.40");
        Assert.True(Directory.Exists(backupDir));
        Assert.Equal("agent-lama-v1.0.40", File.ReadAllText(Path.Combine(backupDir, "WorkPulseAgent.exe")));
        var backupJson = File.ReadAllText(Path.Combine(backupDir, "backup.json"));
        using var backupDoc = JsonDocument.Parse(backupJson);
        Assert.Equal("1.0.40", backupDoc.RootElement.GetProperty("Version").GetString());
        Assert.True(backupDoc.RootElement.GetProperty("Files").GetArrayLength() >= 2);

        // Staging + old\ dibersihkan; Agent lama di-unregister, Agent baru terdaftar.
        Assert.False(Directory.Exists(Path.Combine(_updatesDir, "1.0.41", "old")));
        Assert.False(File.Exists(Path.Combine(_updatesDir, "1.0.41", "WorkPulseAgent.zip")));
        Assert.Contains(100, _watchdog.UnregisteredPids);
        Assert.Single(_watchdog.GetTrackedProcesses());
        Assert.NotEqual(100, _watchdog.GetTrackedProcesses().Keys.Single());
        Assert.True(_logger.Has(LogLevel.Information, "WP-UPD-001"));
    }

    [Fact]
    public async Task HashSalah_Ditolak_TanpaSentuhFile_DanTidakDiulang()
    {
        await RegisterOldAgentAsync();
        var service = CreateService();
        var info = Info(sha256: new string('0', 64));

        var ok = await RunUpdateAsync(service, info);

        Assert.False(ok);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
        Assert.False(Directory.Exists(Path.Combine(_updatesDir, "backup-1.0.40")));
        Assert.False(File.Exists(Path.Combine(_updatesDir, "1.0.41", "WorkPulseAgent.zip")));
        Assert.Empty(_launcher.LaunchedSessions);
        Assert.True(_logger.Has(LogLevel.Error, "WP-UPD-002"));

        // Versi gagal tidak diunduh ulang (satu pemeriksaan per versi).
        var retry = await RunUpdateAsync(service, info);
        Assert.False(retry);
        Assert.Equal(1, _handler.RequestCount);
    }

    [Fact]
    public async Task MinServiceVersion_TidakTerpenuhi_DitolakTanpaUnduh()
    {
        await RegisterOldAgentAsync();
        var service = CreateService();

        var ok = await RunUpdateAsync(service, Info(minService: "9.9.9"));

        Assert.False(ok);
        Assert.Equal(0, _handler.RequestCount);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
        Assert.True(_logger.Has(LogLevel.Error, "WP-UPD-005"));
    }

    [Fact]
    public async Task VersiSama_TidakAdaKerja_TanpaUnduh()
    {
        await RegisterOldAgentAsync();
        var service = CreateService();

        var ok = await RunUpdateAsync(service, Info(version: "1.0.40"));

        Assert.False(ok);
        Assert.Equal(0, _handler.RequestCount);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
    }

    [Fact]
    public async Task AgentBaruGagalHeartbeat_RollbackKeFileLama()
    {
        await RegisterOldAgentAsync();
        var service = CreateService(heartbeatOnRegister: false);

        var ok = await RunUpdateAsync(service, Info());

        Assert.False(ok);
        // File lama kembali — rollback otomatis.
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
        Assert.Equal("runtime-lama", File.ReadAllText(Path.Combine(_agentDir, "System.Runtime.dll")));
        // Backup disimpan untuk rollback manual.
        Assert.True(Directory.Exists(Path.Combine(_updatesDir, "backup-1.0.40")));
        Assert.True(_logger.Has(LogLevel.Error, "WP-UPD-006"));

        // Versi baru yang gagal jangan dicoba lagi sampai manifest berubah.
        var retry = await RunUpdateAsync(service, Info());
        Assert.False(retry);
        Assert.Equal(1, _handler.RequestCount);
    }

    [Fact]
    public async Task BackupGagal_UpdateDibatalkan_AgentTetapJalan()
    {
        await RegisterOldAgentAsync();
        var service = CreateService();
        // Jalur backup sudah dipakai berkas (bukan direktori) → backup gagal.
        Directory.CreateDirectory(_updatesDir);
        File.WriteAllText(Path.Combine(_updatesDir, "backup-1.0.40"), "bukan-direktori");

        var ok = await RunUpdateAsync(service, Info());

        Assert.False(ok);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
        Assert.True(_watchdog.GetTrackedProcesses().ContainsKey(100));
        Assert.Empty(_launcher.LaunchedSessions);
        Assert.True(_logger.Has(LogLevel.Error, "WP-UPD-003"));
    }

    [Fact]
    public async Task StopGagal_UpdateDibatalkan_AgentLamaTetapTerdaftar()
    {
        await RegisterOldAgentAsync();
        _launcher.ThrowOnStop = true;
        var service = CreateService();

        var ok = await RunUpdateAsync(service, Info());

        Assert.False(ok);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
        Assert.Empty(_launcher.LaunchedSessions);
        // Agent lama (masih hidup) didaftarkan ulang ke watchdog.
        Assert.True(_watchdog.GetTrackedProcesses().ContainsKey(100));
        Assert.True(_logger.Has(LogLevel.Error, "WP-UPD-004"));
    }

    [Fact]
    public async Task StopGagalTapiProsesMati_UpdateTetapBatal()
    {
        // StopAgentAsync mengembalikan false + proses tetap hidup (fallback
        // TerminateProcess gagal) → batal, bukan lanjut tukar file.
        await RegisterOldAgentAsync();
        _launcher.FailStopKeepAlive = true;
        var service = CreateService();

        var ok = await RunUpdateAsync(service, Info());

        Assert.False(ok);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
        Assert.True(_logger.Has(LogLevel.Error, "WP-UPD-004"));
    }

    [Fact]
    public async Task UpdateDisabled_TidakJalan()
    {
        await RegisterOldAgentAsync();
        var service = CreateService(options: new UpdateOptions
        {
            Enabled = false,
            CheckIntervalSeconds = 30,
            VerifyTimeoutSeconds = 2,
            UpdatesDirectory = _updatesDir,
        });

        var ok = await RunUpdateAsync(service, Info());

        Assert.False(ok);
        Assert.Equal(0, _handler.RequestCount);
    }

    [Fact]
    public async Task DownloadGagal_DitandaiGagal_TidakDiulang()
    {
        await RegisterOldAgentAsync();
        var failing = new FakeHandler { StatusCode = HttpStatusCode.InternalServerError };
        var service = CreateService(handler: failing);
        var info = Info();

        var ok = await RunUpdateAsync(service, info);

        Assert.False(ok);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());

        var retry = await RunUpdateAsync(service, info);
        Assert.False(retry);
        Assert.Equal(1, failing.RequestCount);
    }

    [Fact]
    public async Task PaketMelebihiBatasUkuran_Dibatalkan_BerkasParsialDibuang()
    {
        await RegisterOldAgentAsync();
        // Zip ~2 MB dari data acak (tidak terkompresi) + size_bytes kecil.
        var bigDir = Path.Combine(_root, "bigpkg");
        Directory.CreateDirectory(bigDir);
        var random = new byte[2 * 1024 * 1024];
        Random.Shared.NextBytes(random);
        File.WriteAllBytes(Path.Combine(bigDir, "WorkPulseAgent.exe"), random);
        var bigZipPath = Path.Combine(_root, "big.zip");
        ZipFile.CreateFromDirectory(bigDir, bigZipPath);
        var bigBytes = File.ReadAllBytes(bigZipPath);
        var bigHandler = new FakeHandler { ZipBytes = bigBytes };
        var service = CreateService(handler: bigHandler);

        var ok = await RunUpdateAsync(service, Info(sizeBytes: 100));

        Assert.False(ok);
        Assert.Equal("agent-lama-v1.0.40", ReadAgentExe());
        Assert.False(File.Exists(Path.Combine(_updatesDir, "1.0.41", "WorkPulseAgent.zip")));
    }

    [Fact]
    public async Task TanpaAgentAktif_FileTetapDitukar()
    {
        // Tidak ada sesi/Agent — penukaran tetap jalan, verifikasi dilewati.
        var service = CreateService();

        var ok = await RunUpdateAsync(service, Info());

        Assert.True(ok);
        Assert.Equal("agent-baru-v1.0.41", ReadAgentExe());
        Assert.True(_logger.Has(LogLevel.Information, "WP-UPD-001"));
    }

    [Fact]
    public async Task ManifestBerubah_ShaBerbeda_BolehDicobaLagi()
    {
        // Hash salah → gagal; manifest yang sama versinya tapi sha-nya
        // berubah (rilis ulang) → boleh dicoba lagi.
        await RegisterOldAgentAsync();
        var service = CreateService();

        Assert.False(await RunUpdateAsync(service, Info(sha256: new string('0', 64))));
        Assert.Equal(1, _handler.RequestCount);

        Assert.True(await RunUpdateAsync(service, Info()));
        Assert.Equal(2, _handler.RequestCount);
        Assert.Equal("agent-baru-v1.0.41", ReadAgentExe());
    }

    // ---------- tes parse field update di LiveStateReporter ----------

    [Fact]
    public void TryParseUpdateInfo_Valid()
    {
        const string body = """
            {"client_id": "c1", "live_interval_ms": 2000, "update": {
                "available": true, "version": "1.0.41",
                "sha256": "aabbcc", "url": "/client/updates/package/1.0.41",
                "size_bytes": 48234496, "min_service_version": "1.0.39"}}
            """;

        var ok = LiveStateReporter.TryParseUpdateInfo(body, out var info);

        Assert.True(ok);
        Assert.NotNull(info);
        Assert.Equal("1.0.41", info!.Version);
        Assert.Equal("aabbcc", info.Sha256);
        Assert.Equal("/client/updates/package/1.0.41", info.Url);
        Assert.Equal("1.0.39", info.MinServiceVersion);
        Assert.Equal(48234496, info.SizeBytes);
    }

    [Fact]
    public void TryParseUpdateInfo_TanpaFieldUpdate_ReturnsFalse()
    {
        Assert.False(LiveStateReporter.TryParseUpdateInfo(
            """{"client_id": "c1", "live_interval_ms": 2000}""", out _));
    }

    [Fact]
    public void TryParseUpdateInfo_AvailableFalse_ReturnsFalse()
    {
        Assert.False(LiveStateReporter.TryParseUpdateInfo(
            """{"update": {"available": false, "version": "1.0.41", "sha256": "x", "url": "/u"}}""",
            out _));
    }

    [Fact]
    public void TryParseUpdateInfo_FieldWajibKosong_ReturnsFalse()
    {
        Assert.False(LiveStateReporter.TryParseUpdateInfo(
            """{"update": {"available": true, "version": "1.0.41", "sha256": "", "url": "/u"}}""",
            out _));
    }

    [Fact]
    public async Task RefreshConfigAsync_MeneruskanPenandaUpdate_SekaliPerPerubahan()
    {
        var configJson = """{"live_interval_ms": 2000, "update": {"available": true, "version": "1.0.41", "sha256": "sha-pertama", "url": "/client/updates/package/1.0.41", "size_bytes": 100}}""";
        var handler = new FakeConfigHandler(configJson);
        var reporter = CreateReporter(handler);
        var received = new List<UpdateInfo>();
        reporter.UpdateAvailable += (_, info) => received.Add(info);

        Assert.True(await reporter.RefreshConfigAsync());
        Assert.Single(received);
        Assert.Equal("1.0.41", received[0].Version);

        // Respons sama → tidak diteruskan lagi.
        Assert.True(await reporter.RefreshConfigAsync());
        Assert.Single(received);

        // Sha berubah (manifest berubah) → diteruskan lagi.
        handler.Json = configJson.Replace("sha-pertama", "sha-kedua", StringComparison.Ordinal);
        Assert.True(await reporter.RefreshConfigAsync());
        Assert.Equal(2, received.Count);
        Assert.Equal("sha-kedua", received[1].Sha256);
    }

    [Fact]
    public async Task RefreshConfigAsync_TanpaUpdate_TidakAdaEvent_IntervalTetapJalan()
    {
        var handler = new FakeConfigHandler("""{"live_interval_ms": 3000}""");
        var reporter = CreateReporter(handler);
        var fired = false;
        reporter.UpdateAvailable += (_, _) => fired = true;

        Assert.True(await reporter.RefreshConfigAsync());
        Assert.False(fired);
        Assert.Equal(3000, reporter.CurrentIntervalMs);
    }

    // ---------- tes UpdateWorker ----------

    [Fact]
    public async Task UpdateWorker_MengurasAntrean_HinggaUpdateSelesai()
    {
        await RegisterOldAgentAsync();
        var service = CreateService(options: new UpdateOptions
        {
            Enabled = true,
            CheckIntervalSeconds = 1,
            VerifyTimeoutSeconds = 2,
            UpdatesDirectory = _updatesDir,
        });
        var worker = new UpdateWorker(
            Options.Create(new UpdateOptions
            {
                Enabled = true,
                CheckIntervalSeconds = 1,
                VerifyTimeoutSeconds = 2,
                UpdatesDirectory = _updatesDir,
            }),
            service,
            NullLogger<UpdateWorker>.Instance,
            platformCheck: () => true);

        service.NotifyUpdateAvailable(Info());
        await worker.StartAsync(CancellationToken.None);

        try
        {
            // Tunggu sampai file tertukar (maks 30 detik).
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (DateTimeOffset.UtcNow < deadline && TryReadAgentExe() != "agent-baru-v1.0.41")
            {
                await Task.Delay(100);
            }

            Assert.Equal("agent-baru-v1.0.41", TryReadAgentExe());
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // ---------- helper reporter ----------

    private sealed class FakeConfigHandler : HttpMessageHandler
    {
        public string Json { get; set; }
        public FakeConfigHandler(string json) => Json = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json"),
            });
    }

    private static LiveStateReporter CreateReporter(FakeConfigHandler handler)
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.FromHours(7)));
        var machine = new WorkPulse.Service.StateMachine(
            new MockJsonLStateWriter(), clock, NullLogger<WorkPulse.Service.StateMachine>.Instance);
        machine.StartBootLoginScreen();
        return new LiveStateReporter(
            machine,
            new ExclusionFilter(),
            Options.Create(new UploaderOptions
            {
                Enabled = true,
                ServerBaseUrl = "http://127.0.0.1:5199",
                ClientId = "test-client-1",
            }),
            Options.Create(new LiveStateOptions()),
            new FakeTokenStore(),
            new HttpClient(handler),
            clock,
            NullLogger<LiveStateReporter>.Instance);
    }
}
