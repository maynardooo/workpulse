using WorkPulse.Server;
using Xunit;

namespace WorkPulse.Server.Tests;

/// <summary>
/// Server membuat sendiri folder data + tokens dan file tokens.json kosong
/// saat start (tidak ada lagi langkah mkdir/touch manual di instalasi).
/// </summary>
public class DataDirectoryTests
{
    [Fact]
    public void EnsureDataDirectories_CreatesDataAndTokensDirs_AndEmptyTokensFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"wp-dirs-{Guid.NewGuid():N}");
        var dataRoot = Path.Combine(root, "data");
        var tokensFile = Path.Combine(root, "tokens", "tokens.json");
        try
        {
            Assert.False(Directory.Exists(dataRoot));
            Assert.False(Directory.Exists(Path.GetDirectoryName(tokensFile)));

            AppBuilder.EnsureDataDirectories(dataRoot, tokensFile);

            Assert.True(Directory.Exists(dataRoot));
            Assert.True(Directory.Exists(Path.GetDirectoryName(tokensFile)));
            Assert.True(File.Exists(tokensFile));
            Assert.Equal("{}", File.ReadAllText(tokensFile).Trim());

            // Idempotent: file yang sudah berisi token TIDAK ditimpa.
            File.WriteAllText(tokensFile, "{\"abc\":\"def\"}");
            AppBuilder.EnsureDataDirectories(dataRoot, tokensFile);
            Assert.Equal("{\"abc\":\"def\"}", File.ReadAllText(tokensFile));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void EnsureDataDirectories_WorksWhenTokensFileIsInsideDataRoot()
    {
        // Kasus default (tanpa Docker): tokens.json di dalam dataRoot.
        var dataRoot = Path.Combine(Path.GetTempPath(), $"wp-dirs2-{Guid.NewGuid():N}");
        var tokensFile = Path.Combine(dataRoot, "tokens.json");
        try
        {
            AppBuilder.EnsureDataDirectories(dataRoot, tokensFile);
            Assert.True(Directory.Exists(dataRoot));
            Assert.True(File.Exists(tokensFile));
            Assert.Equal("{}", File.ReadAllText(tokensFile).Trim());
        }
        finally
        {
            try { Directory.Delete(dataRoot, true); } catch { }
        }
    }
}
