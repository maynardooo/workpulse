namespace MonitoringKantor.Installer;

public interface IFileSystem
{
    bool DirectoryExists(string path);
    void CreateDirectory(string path);
    Task WriteAllTextAsync(string path, string contents, CancellationToken ct);
    bool FileExists(string path);
    void DeleteFile(string path);
    string[] GetFiles(string path, string searchPattern);
}