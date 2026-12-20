// Guard helpers compatible with .NET Framework 4.8.
// ArgumentNullException.ThrowIfNull and ArgumentException.ThrowIfNullOrWhiteSpace
// are .NET 7+ APIs and do not exist on net48, so these replicate their
// exact exception semantics (ArgumentNullException for null, ArgumentException
// for empty/whitespace).
namespace MonitoringKantor.Installer;

internal static class Guard
{
    public static void ThrowIfNull(object? value, string paramName)
    {
        if (value is null) throw new ArgumentNullException(paramName);
    }

    public static void ThrowIfNullOrWhiteSpace(string? value, string paramName)
    {
        if (value is null) throw new ArgumentNullException(paramName);
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Value cannot be null or whitespace.", paramName);
    }
}
