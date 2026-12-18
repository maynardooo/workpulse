using MonitoringKantor.Agent;
using Xunit;

namespace MonitoringKantor.Agent.Tests;

public sealed class OfficeDocumentParserTests
{
    [Theory]
    [InlineData("WINWORD.EXE", "Laporan.docx - Word", "Microsoft Word", "Laporan.docx")]
    [InlineData("EXCEL.EXE", "Anggaran.xlsx - Excel", "Microsoft Excel", "Anggaran.xlsx")]
    [InlineData("POWERPNT.EXE", "Presentasi.pptx - PowerPoint", "Microsoft PowerPoint", "Presentasi.pptx")]
    public void TryParse_MembacaDokumenOffice(string app, string title, string application, string document)
    {
        Assert.True(OfficeDocumentParser.TryParse(app, title, out var actualApplication, out var actualDocument));
        Assert.Equal(application, actualApplication);
        Assert.Equal(document, actualDocument);
    }

    [Theory]
    [InlineData("chrome.exe", "Laporan - Word")]
    [InlineData("WINWORD.EXE", "Word")]
    [InlineData("WINWORD.EXE", " - Word")]
    public void TryParse_MenolakJudulTidakValid(string app, string title) =>
        Assert.False(OfficeDocumentParser.TryParse(app, title, out _, out _));
}
