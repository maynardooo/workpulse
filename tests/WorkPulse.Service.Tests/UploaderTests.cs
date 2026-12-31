using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using WorkPulse.Service.Configuration;
using WorkPulse.Service.Uploader;
using Xunit;

namespace WorkPulse.Service.Tests;

public sealed class UploaderTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // ---------- helpers ----------

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wpu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private static string TodayString() => DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string YesterdayString() => DateOnly.FromDateTime(DateTime.Now).AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Line(string start, string end, int dur, string state, string app, string title)
        => $"{{\"start\":\"{start}\",\"end\":\"{end}\",\"dur\":{dur},\"state\":\"{state}\",\"app\":\"{app}\",\"title\":\"{title}\"}}";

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

    private sealed class FakeTokenStore : ITokenStore
    {
        public string? Token { get; set; }
        public string? ReadToken() => Token;
        public void WriteToken(string token) => Token = token;
    }

    private sealed class IdentityProtector : ITokenProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext;
        public byte[] Unprotect(byte[] protectedBytes) => protectedBytes;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();
        public Func<HttpRequestMessage, int, HttpResponseMessage> Responder { get; set; } =
            (_, _) => JsonResponse(HttpStatusCode.OK, "{\"accepted\":0,\"duplicates\":0,\"rejected\":0,\"errors\":[]}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return Responder(request, Requests.Count);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private WorkPulseUploader CreateUploader(
        string dataDir, string cursorPath, ITokenStore tokenStore, HttpClient http,
        UploaderOptions? options = null)
    {
        options ??= new UploaderOptions
        {
            Enabled = true,
            ServerBaseUrl = "http://127.0.0.1:5199",
            ClientId = "test-client-1",
            CadenceSeconds = 90,
            MaxBatchSize = 500,
            MaxBackoffSeconds = 600,
        };
        return new WorkPulseUploader(
            options, dataDir, tokenStore, http,
            new UploadCursorStore(cursorPath), new JsonlTailReader(),
            NullLogger<WorkPulseUploader>.Instance);
    }

    // ---------- JsonlTailReader ----------

    [Fact]
    public void TailReader_ReturnsOnlyCompleteLines_HoldsBackPartial()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "activity_2026-12-23.jsonl");
        var line1 = Line("2026-12-23T04:18:25.0000000+07:00", "2026-12-23T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "Rain Sounds | YouTube");
        var line2 = Line("2026-12-23T04:18:36.7030000+07:00", "2026-12-23T04:19:00.0000000+07:00", 23, "desktop_idle", "explorer.exe", "");
        File.WriteAllText(path, line1 + "\n" + line2 + "\n" + "{\"start\":\"2026-12-23T04:19:00");

        var reader = new JsonlTailReader();
        var (lines, newOffset, _, needsReset, partialHeld) = reader.ReadNewLines(path, 0);

        Assert.False(needsReset);
        Assert.Equal(2, lines.Count);
        Assert.Equal(line1, lines[0].Text);
        Assert.Equal(line2, lines[1].Text);
        Assert.True(partialHeld > 0);
        Assert.Equal(new FileInfo(path).Length - partialHeld, newOffset);

        // Lengkapi fragmen, lalu baca lagi dari offset tersimpan.
        File.AppendAllText(path, ".0000000+07:00\",\"end\":\"2026-12-23T04:19:30.0000000+07:00\",\"dur\":30,\"state\":\"desktop_idle\",\"app\":\"explorer.exe\",\"title\":\"Second\"}\n");
        var (lines2, _, _, _, partialHeld2) = reader.ReadNewLines(path, newOffset);
        Assert.Single(lines2);
        Assert.Contains("Second", lines2[0].Text);
        Assert.Equal(0, partialHeld2);
    }

    [Fact]
    public void TailReader_OffsetBeyondFile_RequestsReset()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "activity_2026-12-23.jsonl");
        File.WriteAllText(path, "{}\n");
        var reader = new JsonlTailReader();
        var (_, _, _, needsReset, _) = reader.ReadNewLines(path, 9999);
        Assert.True(needsReset);
    }

    [Fact]
    public void TailReader_MissingFile_ReturnsEmpty()
    {
        var reader = new JsonlTailReader();
        var (lines, newOffset, _, needsReset, _) = reader.ReadNewLines("/tmp/tidak-ada-wpu.jsonl", 0);
        Assert.False(needsReset);
        Assert.Empty(lines);
        Assert.Equal(0, newOffset);
    }

    [Fact]
    public void TailReader_ComputeLineKey_MatchesServerDedupe()
    {
        var line = Line("2026-12-23T04:18:25.0000000+07:00", "2026-12-23T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "Rain Sounds | YouTube");
        Assert.Equal(
            "2026-12-23T04:18:25.0000000+07:00|2026-12-23T04:18:36.7030000+07:00|active_app|chrome.exe|Rain Sounds | YouTube",
            JsonlTailReader.ComputeLineKey(line));
        Assert.Null(JsonlTailReader.ComputeLineKey("bukan json"));
    }

    // ---------- UploadCursorStore ----------

    [Fact]
    public void CursorStore_RoundTrip_AndCorruptReturnsNull()
    {
        var dir = NewTempDir();
        var path = Path.Combine(dir, "upload-cursor.json");
        var store = new UploadCursorStore(path);

        Assert.Null(store.Load());
        var cursor = new UploadCursor(new Dictionary<string, DateCursor>
        {
            ["2026-12-23"] = new DateCursor(1234, "a|b|c|d|e"),
        });
        store.Save(cursor);
        var loaded = store.Load();
        Assert.NotNull(loaded);
        Assert.Equal(new DateCursor(1234, "a|b|c|d|e"), loaded!.ForDate(new DateOnly(2026, 12, 23)));

        File.WriteAllText(path, "{ini bukan json");
        Assert.Null(store.Load());
    }

    // ---------- WorkPulseUploader: happy path ----------

    [Fact]
    public async Task Uploader_HappyPath_UploadsAndAdvancesCursor_NoSecondCall()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        var line2 = Line($"{today}T04:18:36.7030000+07:00", $"{today}T04:19:00.0000000+07:00", 23, "desktop_idle", "explorer.exe", "Second");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n" + line2 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":2,\"duplicates\":0,\"rejected\":0,\"errors\":[]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);
        Assert.Equal(2, result.LinesSent);
        Assert.Single(handler.Requests);
        Assert.Contains("/ingest/test-client-1/activity/" + today, handler.Requests[0].RequestUri!.ToString());
        Assert.Contains("\"protocol_version\":1", handler.RequestBodies[0]);
        Assert.Contains(line1, handler.RequestBodies[0]);
        Assert.Contains(line2, handler.RequestBodies[0]);
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("tok-123", handler.Requests[0].Headers.Authorization!.Parameter);

        // Siklus kedua: tidak ada baris baru, tidak ada HTTP call.
        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.NoNewLines, result2.Outcome);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Uploader_Duplicates_AdvanceCursor()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":0,\"duplicates\":1,\"rejected\":0,\"errors\":[]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);
        Assert.Equal(1, result.LinesSent);

        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.NoNewLines, result2.Outcome);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Uploader_Rejected_AdvancesPastLine_LogsReason()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":0,\"duplicates\":0,\"rejected\":1,\"errors\":[{\"index\":0,\"reason\":\"Field 'title' wajib diisi.\"}]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);

        // Baris yang ditolak tidak dikirim ulang.
        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.NoNewLines, result2.Outcome);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Uploader_RawLines_ForwardedVerbatim_IncludingUnknownFields()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = $"{{\"start\":\"{today}T04:18:25.0000000+07:00\",\"end\":\"{today}T04:18:36.7030000+07:00\",\"dur\":11,\"state\":\"active_app\",\"app\":\"chrome.exe\",\"title\":\"First\",\"tag\":\"sistem\"}}";
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":1,\"duplicates\":0,\"rejected\":0,\"errors\":[]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        await uploader.UploadOnceAsync();
        Assert.Contains("\"tag\":\"sistem\"", handler.RequestBodies[0]);
    }

    [Fact]
    public async Task Uploader_CorruptLine_Skipped_NotSent()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var good = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), "bukan json\n" + good + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":1,\"duplicates\":0,\"rejected\":0,\"errors\":[]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);
        Assert.Equal(1, result.LinesSent);
        Assert.DoesNotContain("bukan json", handler.RequestBodies[0]);
        Assert.Contains(good, handler.RequestBodies[0]);

        // Baris korup tidak dibaca ulang.
        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.NoNewLines, result2.Outcome);
        Assert.Single(handler.Requests);
    }

    // ---------- WorkPulseUploader: failures ----------

    [Fact]
    public async Task Uploader_Server500_DoesNotAdvance_ResendsSameBatch()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n");

        var handler = new FakeHandler();
        var call = 0;
        handler.Responder = (_, _) =>
        {
            call++;
            return call == 1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : JsonResponse(HttpStatusCode.OK, "{\"accepted\":1,\"duplicates\":0,\"rejected\":0,\"errors\":[]}");
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.BackedOff, result.Outcome);
        Assert.Equal(0, result.LinesSent);

        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result2.Outcome);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.RequestBodies[0], handler.RequestBodies[1]);
    }

    [Fact]
    public async Task Uploader_Timeout_DoesNotAdvance()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => throw new TaskCanceledException("timeout simulasi"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.BackedOff, result.Outcome);
        Assert.Equal(0, result.LinesSent);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Uploader_Unauthorized_SetsAuthProblem_DoesNotAdvance()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-salah" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.AuthProblem, result.Outcome);
        Assert.True(uploader.AuthProblem);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Uploader_BadRequest_DoesNotAdvance()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.BackedOff, result.Outcome);

        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.BackedOff, result2.Outcome);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Uploader_ResponseCountMismatch_DoesNotAdvance()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        var line2 = Line($"{today}T04:18:36.7030000+07:00", $"{today}T04:19:00.0000000+07:00", 23, "desktop_idle", "explorer.exe", "Second");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n" + line2 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":1,\"duplicates\":0,\"rejected\":0,\"errors\":[]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.BackedOff, result.Outcome);
        Assert.Equal(0, result.LinesSent);
    }

    // ---------- WorkPulseUploader: dates & cursor ----------

    [Fact]
    public async Task Uploader_CatchUp_AcrossTwoDays_InOrder()
    {
        var dir = NewTempDir();
        var yesterday = YesterdayString();
        var today = TodayString();
        var lineOld = Line($"{yesterday}T23:58:00.0000000+07:00", $"{yesterday}T23:59:00.0000000+07:00", 60, "desktop_idle", "explorer.exe", "Old");
        var lineNew = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "New");
        File.WriteAllText(Path.Combine(dir, $"activity_{yesterday}.jsonl"), lineOld + "\n");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), lineNew + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":1,\"duplicates\":0,\"rejected\":0,\"errors\":[]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);
        Assert.Equal(2, result.LinesSent);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("/activity/" + yesterday, handler.Requests[0].RequestUri!.ToString());
        Assert.Contains("/activity/" + today, handler.Requests[1].RequestUri!.ToString());

        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.NoNewLines, result2.Outcome);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Uploader_StalePartialFragment_Skipped_DateCompletes()
    {
        var dir = NewTempDir();
        var yesterday = YesterdayString();
        var line1 = Line($"{yesterday}T23:58:00.0000000+07:00", $"{yesterday}T23:59:00.0000000+07:00", 60, "desktop_idle", "explorer.exe", "Old");
        var path = Path.Combine(dir, $"activity_{yesterday}.jsonl");
        File.WriteAllText(path, line1 + "\n" + "{\"start\":\"robek");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromHours(1));

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":1,\"duplicates\":0,\"rejected\":0,\"errors\":[]}"),
        };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);
        Assert.Single(handler.Requests);

        // Siklus kedua: tanggal kemarin selesai, tidak ada yang dibaca ulang.
        var result2 = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.NoNewLines, result2.Outcome);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Uploader_CursorValidationMismatch_RescansFromStart()
    {
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "First");
        var line2 = Line($"{today}T04:18:36.7030000+07:00", $"{today}T04:19:00.0000000+07:00", 23, "desktop_idle", "explorer.exe", "Second");
        var path = Path.Combine(dir, $"activity_{today}.jsonl");
        File.WriteAllText(path, line1 + "\n" + line2 + "\n");

        var handler = new FakeHandler
        {
            Responder = (_, _) => JsonResponse(HttpStatusCode.OK,
                "{\"accepted\":1,\"duplicates\":0,\"rejected\":0,\"errors\":[]}"),
        };
        var cursorPath = Path.Combine(dir, "cursor.json");
        var uploader = CreateUploader(dir, cursorPath,
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler));
        await uploader.UploadOnceAsync();
        Assert.Single(handler.Requests);

        // Rusak berkas: tulis ulang dengan baris berbeda, cursor lama menunjuk
        // offset yang isinya tidak cocok lagi.
        var lineOther = Line($"{today}T05:00:00.0000000+07:00", $"{today}T05:01:00.0000000+07:00", 60, "active_app", "notepad.exe", "Other");
        File.WriteAllText(path, lineOther + "\n");

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains(lineOther, handler.RequestBodies[1]);
    }

    [Fact]
    public async Task Uploader_Disabled_DoesNothing()
    {
        var dir = NewTempDir();
        var options = new UploaderOptions
        {
            Enabled = false,
            ServerBaseUrl = "http://127.0.0.1:5199",
            ClientId = "test-client-1",
        };
        var handler = new FakeHandler();
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = "tok-123" }, new HttpClient(handler), options);

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Disabled, result.Outcome);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Uploader_MissingToken_NotConfigured()
    {
        var dir = NewTempDir();
        var handler = new FakeHandler();
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"),
            new FakeTokenStore { Token = null }, new HttpClient(handler));

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.NotConfigured, result.Outcome);
        Assert.Empty(handler.Requests);
    }

    // ---------- Enrollment ----------

    [Fact]
    public void Enrollment_WritesToken_AndEnablesUploader_PreservesOtherKeys()
    {
        var dir = NewTempDir();
        var authDir = Path.Combine(dir, "Auth");
        var appsettingsPath = Path.Combine(dir, "appsettings.json");
        var identityPath = Path.Combine(dir, "client.json");
        var clientId = Guid.NewGuid().ToString("D");
        File.WriteAllText(appsettingsPath,
            "{\"Service\":{\"AgentExePath\":\"C:\\\\x.exe\"},\"Uploader\":{\"Enabled\":false},\"Discovery\":{\"IdentityFile\":\""
            + identityPath.Replace("\\", "\\\\") + "\"}}");

        UploaderEnrollment.Enroll(
            new EnrollRequest("http://10.0.0.10:8080/", clientId, "secret-token-1", authDir, appsettingsPath),
            new IdentityProtector());

        Assert.True(File.Exists(Path.Combine(authDir, "token.dat")));
        var store = new FileTokenStore(Path.Combine(authDir, "token.dat"), new IdentityProtector());
        Assert.Equal("secret-token-1", store.ReadToken());

        var text = File.ReadAllText(appsettingsPath);
        Assert.Contains("\"Enabled\": true", text);
        Assert.Contains("http://10.0.0.10:8080", text);
        Assert.Contains(clientId, text);
        Assert.Contains("AgentExePath", text);

        // Enrollment GUID menyelaraskan identitas discovery dengan client_id.
        Assert.True(File.Exists(identityPath));
        Assert.Contains(clientId, File.ReadAllText(identityPath));
    }

    [Fact]
    public void Enrollment_InvalidUrl_Throws()
    {
        var dir = NewTempDir();
        Assert.Throws<ArgumentException>(() => UploaderEnrollment.Enroll(
            new EnrollRequest("bukan-url", "client-abc", "tok", Path.Combine(dir, "Auth"), Path.Combine(dir, "appsettings.json")),
            new IdentityProtector()));
    }

    // ---------- End-to-end melawan server asli ----------

    [Fact]
    public async Task Uploader_EndToEnd_AgainstRealServer_RequiresEnv()
    {
        // Tes ini hanya jalan melawan server asli. Tanpa env var, test ini
        // return tanpa assert — xUnit 2.9 di repo ini tidak menyediakan
        // Assert.Skip / SkipException publik untuk skip dinamis.
        if (Environment.GetEnvironmentVariable("WORKPULSE_UPLOADER_E2E") != "1")
        {
            return;
        }

        var serverUrl = Environment.GetEnvironmentVariable("WORKPULSE_UPLOADER_E2E_URL") ?? "http://127.0.0.1:5199";
        var dir = NewTempDir();
        var today = TodayString();
        var line1 = Line($"{today}T04:18:25.0000000+07:00", $"{today}T04:18:36.7030000+07:00", 11, "active_app", "chrome.exe", "E2E-First");
        var line2 = Line($"{today}T04:18:36.7030000+07:00", $"{today}T04:19:00.0000000+07:00", 23, "desktop_idle", "explorer.exe", "E2E-Second");
        File.WriteAllText(Path.Combine(dir, $"activity_{today}.jsonl"), line1 + "\n" + line2 + "\n");

        var options = new UploaderOptions
        {
            Enabled = true,
            ServerBaseUrl = serverUrl,
            ClientId = "e2e-client-1",
            CadenceSeconds = 90,
            MaxBatchSize = 500,
            MaxBackoffSeconds = 600,
        };
        var tokenStore = new FakeTokenStore { Token = "e2e-token-123" };
        var uploader = CreateUploader(dir, Path.Combine(dir, "cursor.json"), tokenStore, new HttpClient(), options);

        var result = await uploader.UploadOnceAsync();
        Assert.Equal(UploadCycleOutcome.Uploaded, result.Outcome);
        Assert.Equal(2, result.LinesSent);

        using var http = new HttpClient();
        var timeline = await http.GetStringAsync($"{serverUrl}/clients/e2e-client-1/timeline?date={today}");
        Assert.Contains("E2E-First", timeline);
        Assert.Contains("chrome.exe", timeline);
    }
}
