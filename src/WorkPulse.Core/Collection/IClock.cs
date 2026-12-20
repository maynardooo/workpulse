namespace WorkPulse.Core.Collection;

/// <summary>
/// Jam yang dapat diganti untuk unit test (hindari pemakaian DateTime.Now tersebar).
/// </summary>
public interface IClock
{
    DateTimeOffset Now { get; }
}

/// <summary>
/// Implementasi jam sistem menggunakan DateTimeOffset.Now.
/// </summary>
public sealed class SystemClock : IClock
{
    public DateTimeOffset Now => DateTimeOffset.Now;
}