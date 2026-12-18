namespace MonitoringKantor.Core.Domain;

public static class DailyReportValidator
{
    public static void ValidateAndThrow(DailyActivityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        Require(report.SchemaVersion == "1.0", "schema_version harus 1.0.");
        Require(report.IdleThresholdMinutes > 0, "Ambang idle harus positif.");
        Require(!string.IsNullOrWhiteSpace(report.Machine), "Nama PC wajib diisi.");
        Require(!string.IsNullOrWhiteSpace(report.User), "Username wajib diisi.");
        var states = report.StatePeriods;
        Require(states.Count > 0, "state_periods tidak boleh kosong.");
        Require(states.Sum(x => x.DurationSeconds) == 86400, "Total state harus 86400 detik.");
        Require(states.All(x => x.DurationSeconds > 0), "Durasi state harus positif.");
        Require(states.All((x, i) => i == 0 || states[i - 1].End == x.Start), "State harus berurutan tanpa celah/overlap.");
        Require(states[0].Start.TimeOfDay == TimeSpan.Zero && states[^1].End == states[0].Start.AddDays(1),
            "State harus menutup satu hari kalender lokal.");
        Require(DateOnly.FromDateTime(states[0].Start.DateTime) == report.Date, "Tanggal laporan tidak cocok dengan state.");
        ValidateActivities(report);
        var expected = DailyReportFactory.CreateSummary(states.ToArray(), report.ActivityPeriods.ToArray(), report.PrivacyMode);
        Require(SummaryEquals(expected, report.Summary), "Summary tidak konsisten dengan periode.");
        if (report.PrivacyMode)
        {
            Require(report.ActivityPeriods.All(x => x.WindowTitle is null && x.Url is null && x.Title is null &&
                x.Document is null && x.MeetingUrl is null), "Mode privat masih memuat field terlarang.");
            Require(report.Summary.TotalsByUrl.Count == 0 && report.Summary.TotalsByDocument.Count == 0,
                "Agregat URL/dokumen mode privat harus kosong.");
        }
    }

    private static void ValidateActivities(DailyActivityReport report)
    {
        var active = report.StatePeriods.Where(x => x.Type == MachineState.Active).ToArray();
        for (var i = 0; i < report.ActivityPeriods.Count; i++)
        {
            var item = report.ActivityPeriods[i];
            Require(item.DurationSeconds > 0, "Durasi activity harus positif.");
            Require(!string.IsNullOrWhiteSpace(item.App), "Nama aplikasi activity wajib diisi.");
            Require(active.Any(x => x.Start <= item.Start && item.End <= x.End), "Activity harus berada di dalam state active.");
            Require(i == 0 || report.ActivityPeriods[i - 1].End <= item.Start, "Activity tidak boleh tumpang tindih.");
        }
    }

    private static bool SummaryEquals(DailySummary a, DailySummary b) =>
        a.ActiveSeconds == b.ActiveSeconds && a.IdleSeconds == b.IdleSeconds &&
        a.LockedSeconds == b.LockedSeconds && a.LoggedOutSeconds == b.LoggedOutSeconds &&
        a.OffSeconds == b.OffSeconds && a.SleepSeconds == b.SleepSeconds &&
        a.BootSeconds == b.BootSeconds && a.MeetingSeconds == b.MeetingSeconds &&
        a.TotalsByApp.OrderBy(x => x.App, StringComparer.Ordinal).SequenceEqual(b.TotalsByApp.OrderBy(x => x.App, StringComparer.Ordinal)) &&
        a.TotalsByUrl.OrderBy(x => x.Url, StringComparer.Ordinal).ThenBy(x => x.Browser, StringComparer.Ordinal)
            .SequenceEqual(b.TotalsByUrl.OrderBy(x => x.Url, StringComparer.Ordinal).ThenBy(x => x.Browser, StringComparer.Ordinal)) &&
        a.TotalsByDocument.OrderBy(x => x.Document, StringComparer.Ordinal).ThenBy(x => x.Application, StringComparer.Ordinal)
            .SequenceEqual(b.TotalsByDocument.OrderBy(x => x.Document, StringComparer.Ordinal).ThenBy(x => x.Application, StringComparer.Ordinal));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException($"Laporan JSON v1 tidak valid: {message}");
    }

    private static bool All<T>(this IReadOnlyList<T> items, Func<T, int, bool> predicate)
    {
        for (var i = 0; i < items.Count; i++) if (!predicate(items[i], i)) return false;
        return true;
    }
}
