// Thin filesystem wrapper. Tugas 8 tidak butuh mocking filesystem sistem
// untuk custom action installer; wrapper ini hanya mempermudah unit test
// yang tetap dapat mengganti implementasi nanti jika diperlukan.
using MonitoringKantor.Installer;

namespace MonitoringKantor.Installer.Implementation;

public sealed class FileSystem : IFileSystem
{
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public Task WriteAllTextAsync(string path, string contents, CancellationToken ct)
    {
        File.WriteAllText(path, contents);
        return Task.CompletedTask;
    }
    public bool FileExists(string path) => File.Exists(path);
    public void DeleteFile(string path) => File.Delete(path);
    public string[] GetFiles(string path, string searchPattern) => Directory.GetFiles(path, searchPattern);
}