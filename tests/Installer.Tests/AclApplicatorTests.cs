using FluentAssertions;
using MonitoringKantor.Installer;
using MonitoringKantor.Installer.Implementation;
using Xunit;

namespace MonitoringKantor.Installer.Tests;

public class AclApplicatorTests
{
    private sealed class FakeFileSystem : IFileSystem
    {
        public List<string> CreatedDirectories { get; } = new();
        public bool DirectoryExistsResult { get; set; } = true;
        public string? WrittenFilePath { get; private set; }
        public string? WrittenContents { get; private set; }
        public List<string> DeletedFiles { get; } = new();
        public string[] FilesResult { get; set; } = Array.Empty<string>();

        public bool DirectoryExists(string path)
        {
            return DirectoryExistsResult;
        }

        public void CreateDirectory(string path)
        {
            CreatedDirectories.Add(path);
        }

        public Task WriteAllTextAsync(string path, string contents, CancellationToken ct)
        {
            WrittenFilePath = path;
            WrittenContents = contents;
            return Task.CompletedTask;
        }

        public bool FileExists(string path)
        {
            return DeletedFiles.Contains(path);
        }

        public void DeleteFile(string path)
        {
            DeletedFiles.Add(path);
        }

        public string[] GetFiles(string path, string searchPattern)
        {
            return FilesResult;
        }
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public Dictionary<string, string> Commands { get; } = new();

        public Task<int> RunAsync(string fileName, string arguments, CancellationToken ct)
        {
            Commands[fileName] = arguments;
            return Task.FromResult(0);
        }
    }

    [Fact(Skip = "ACL tests require Windows runtime because icacls.exe is Windows-only.")]
    public async Task ApplyAdminOnlyAclAsync_should_create_directory_when_missing()
    {
        var fs = new FakeFileSystem { DirectoryExistsResult = false };
        var runner = new FakeProcessRunner();
        using var applicator = new AclApplicator(fs, runner);

        await applicator.ApplyAdminOnlyAclAsync(@"C:\ProgramData\MonitoringKantor\Data", CancellationToken.None);

        fs.CreatedDirectories.Should().Contain(@"C:\ProgramData\MonitoringKantor\Data");
    }

    [Fact]
    public async Task ApplyAdminOnlyAclAsync_should_invoke_icacls_with_inheritance_disabled()
    {
        var fs = new FakeFileSystem();
        var runner = new FakeProcessRunner();
        using var applicator = new AclApplicator(fs, runner);

        await applicator.ApplyAdminOnlyAclAsync(@"C:\ProgramData\MonitoringKantor\Data", CancellationToken.None);

        runner.Commands.Should().ContainKey("icacls.exe");
        runner.Commands["icacls.exe"].Should().Contain("/inheritance:r");
        runner.Commands["icacls.exe"].Should().Contain(@"NT AUTHORITY\SYSTEM:(OI)(CI)F");
        runner.Commands["icacls.exe"].Should().Contain(@"BUILTIN\Administrators:(OI)(CI)F");
        fs.CreatedDirectories.Should().BeEmpty();
    }
}