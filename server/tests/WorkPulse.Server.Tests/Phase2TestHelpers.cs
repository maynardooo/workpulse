using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using WorkPulse.Server.Models;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Helper login + body untuk tes Fase 2 (2.1/2.2/2.4/2.3+2.9).
/// </summary>
internal static class Phase2TestHelpers
{
    /// <summary>Login sebagai admin; kembalikan (cookie sesi, csrfToken).
    /// Login dilakukan lewat client BARU (bukan client yang diberikan):
    /// HttpClient default menyimpan cookie Set-Cookie di handler-nya, dan
    /// client yang diberikan adalah AnonymousHttpClient fixture yang dipakai
    /// bersama — cookie yang tersimpan di sana akan terkirim otomatis di
    /// request "tanpa login" berikutnya dan merusak tes 401/403.</summary>
    public static async Task<(string Cookie, string? CsrfToken)> LoginAsync(
        HttpClient client, string password, string? username = null)
    {
        using var loginClient = new HttpClient { BaseAddress = client.BaseAddress };
        object body = username is null
            ? new { password }
            : new { username, password };
        var resp = await loginClient.PostAsJsonAsync("/login", body);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
        var cookie = setCookie.Split(';')[0];
        string? csrfToken = null;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (doc.RootElement.TryGetProperty("csrfToken", out var csrf))
        {
            csrfToken = csrf.GetString();
        }

        Assert.False(string.IsNullOrWhiteSpace(csrfToken));
        return (cookie, csrfToken);
    }

    /// <summary>Client baru dengan cookie sesi (+ CSRF bila diberikan).</summary>
    public static HttpClient AuthedClient(Uri? baseAddress, string cookie, string? csrfToken)
    {
        var client = new HttpClient { BaseAddress = baseAddress };
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        if (csrfToken is not null)
        {
            client.DefaultRequestHeaders.Add("X-CSRF-Token", csrfToken);
        }

        return client;
    }

    /// <summary>Client tanpa redirect (untuk membedakan 401 vs 302).</summary>
    public static HttpClient NoRedirectClient(Uri? baseAddress)
    {
        return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = baseAddress,
        };
    }

    /// <summary>Body POST /live yang valid.</summary>
    public static StringContent LiveBody(string state = "2")
    {
        var body = "{\"state\":" + state
            + ",\"app\":\"chrome.exe\",\"title\":\"Tes\",\"since\":\"2026-12-25T11:18:04.391+07:00\"}";
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    /// <summary>Envelope ingest valid (1 baris) — disalin dari AuthTests.</summary>
    public static string MakeEnvelope()
    {
        var lines = new List<ActivityLine>
        {
            new()
            {
                Start = DateTimeOffset.Parse("2026-12-23T04:18:25.0000000+07:00"),
                End = DateTimeOffset.Parse("2026-12-23T04:18:36.7030000+07:00"),
                Dur = 11,
                State = ComputerState.ActiveApp,
                App = "chrome.exe",
                Title = "Tes",
            },
        };
        var envelope = new { protocol_version = 1, lines };
        return JsonSerializer.Serialize(envelope, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        });
    }
}
