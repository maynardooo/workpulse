namespace MonitoringKantor.Agent;

public static class OfficeDocumentParser
{
    private static readonly (string Process, string Suffix, string Application)[] Supported =
    [
        ("WINWORD.EXE", " - Word", "Microsoft Word"),
        ("EXCEL.EXE", " - Excel", "Microsoft Excel"),
        ("POWERPNT.EXE", " - PowerPoint", "Microsoft PowerPoint")
    ];

    public static bool TryParse(string app, string? windowTitle, out string application, out string document)
    {
        application = document = string.Empty;
        if (string.IsNullOrWhiteSpace(windowTitle)) return false;
        var match = Supported.FirstOrDefault(x => string.Equals(x.Process, app, StringComparison.OrdinalIgnoreCase));
        if (match.Process is null || !windowTitle.EndsWith(match.Suffix, StringComparison.OrdinalIgnoreCase)) return false;
        var name = windowTitle[..^match.Suffix.Length].Trim();
        if (name.Length == 0) return false;
        application = match.Application;
        document = name;
        return true;
    }
}
