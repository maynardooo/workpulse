namespace WorkPulse.Server.Services;

/// <summary>
/// Versi server yang sedang jalan, dibawa dari image saat build
/// (Docker build-arg → ENV WORKPULSE_IMAGE_VERSION; workflow Docker
/// mengisinya dari tag rilis). Nilai "dev" = build lokal tanpa versi —
/// Check-for-updates menjawab "tidak diketahui" (WP-UPD-010) dan TIDAK
/// pernah mengarang status "sudah terbaru".
/// </summary>
public sealed class RunningVersion
{
    public const string EnvironmentVariable = "WORKPULSE_IMAGE_VERSION";
    public const string Unknown = "dev";

    public string Raw { get; }
    public bool IsKnown => !string.IsNullOrWhiteSpace(Raw)
        && !string.Equals(Raw, Unknown, StringComparison.OrdinalIgnoreCase);
    public Version? Parsed { get; }

    /// <summary>Baca dari ENV (DI); <paramref name="raw"/> eksplisit
    /// hanya untuk tes.</summary>
    public RunningVersion(string? raw = null)
    {
        Raw = string.IsNullOrWhiteSpace(raw)
            ? Environment.GetEnvironmentVariable(EnvironmentVariable) ?? Unknown
            : raw.Trim();
        Parsed = IsKnown && Version.TryParse(Normalize(Raw), out var parsed) ? parsed : null;
    }

    internal static string Normalize(string raw)
        => raw.Trim().TrimStart('v');

    /// <summary>Hanya SemVer stabil X.Y.Z. Abaikan "latest", prerelease
    /// ("1.0.0-rc.1"), dan tag yang bukan semver.</summary>
    internal static bool IsStableSemver(string tag)
    {
        var normalized = Normalize(tag);
        if (!Version.TryParse(normalized, out var parsed))
        {
            return false;
        }

        return string.Equals(normalized, parsed.ToString(), StringComparison.Ordinal)
            && normalized.Count(c => c == '.') == 2
            && !normalized.Contains('-', StringComparison.Ordinal)
            && !normalized.Contains('+', StringComparison.Ordinal);
    }

    /// <summary>Tag stabil tertinggi dari daftar tag GHCR, atau null bila
    /// tidak ada tag stabil.</summary>
    internal static Version? HighestStable(IEnumerable<string> tags)
    {
        Version? highest = null;
        foreach (var tag in tags)
        {
            if (!IsStableSemver(tag))
            {
                continue;
            }

            var parsed = Version.Parse(Normalize(tag));
            if (highest is null || parsed > highest)
            {
                highest = parsed;
            }
        }

        return highest;
    }
}
