using System.Runtime.Versioning;
using Microsoft.Win32;

namespace MonitoringKantor.Agent;

[SupportedOSPlatform("windows")]
public sealed class WindowsMeetingSignalReader
{
    private static readonly string[] Capabilities = ["microphone", "webcam"];

    public MeetingSignal? ReadActiveSignal()
    {
        try
        {
            foreach (var capability in Capabilities)
            {
                var path = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}\NonPackaged";
                using var root = Registry.CurrentUser.OpenSubKey(path, writable: false);
                if (root is null) continue;
                foreach (var name in root.GetSubKeyNames())
                {
                    using var key = root.OpenSubKey(name, writable: false);
                    if (key is null) continue;
                    var start = ReadInt64(key.GetValue("LastUsedTimeStart"));
                    var stop = ReadInt64(key.GetValue("LastUsedTimeStop"));
                    if (start <= 0 || start <= stop) continue;
                    var process = Path.GetFileName(name);
                    return process.Contains("zoom", StringComparison.OrdinalIgnoreCase)
                        ? new MeetingSignal("Zoom.exe", "zoom-mic-camera")
                        : new MeetingSignal(process, "capability-access-manager");
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            throw new InvalidOperationException("Gagal membaca sinyal Capability Access Manager untuk rapat.", ex);
        }
    }

    private static long ReadInt64(object? value) => value switch
    {
        long number => number,
        int number => number,
        string text when long.TryParse(text, out var number) => number,
        _ => 0
    };
}

public sealed record MeetingSignal(string App, string Source);
