#if DEBUG
using MonitoringKantor.Core.Domain;

namespace MonitoringKantor.Agent;

public sealed record AgentDebugOptions
{
    public required MonitoringOptions Monitoring { get; init; }
    public required string OutputDirectory { get; init; }
    public bool PrivacyMode { get; init; }
    public bool Once { get; init; }

    public static bool IsRequested(string[] args) => args.Contains("--debug-output", StringComparer.Ordinal);

    public static AgentDebugOptions Parse(string[] args)
    {
        if (!IsRequested(args)) throw new ArgumentException("Mode debug memerlukan --debug-output.", nameof(args));
        var idle = MonitoringOptions.DefaultIdleThresholdMinutes;
        var output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MonitoringKantor", "Debug");
        var privacy = false;
        var once = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--debug-output": break;
                case "--privacy-mode": privacy = true; break;
                case "--once": once = true; break;
                case "--idle-threshold-minutes":
                    if (++i >= args.Length || !int.TryParse(args[i], out idle) || idle <= 0)
                        throw new ArgumentException("--idle-threshold-minutes memerlukan bilangan bulat positif.");
                    break;
                case "--output-dir":
                    if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]))
                        throw new ArgumentException("--output-dir memerlukan path.");
                    output = Path.GetFullPath(args[i]);
                    break;
                default: throw new ArgumentException($"Argumen debug tidak dikenal: {args[i]}");
            }
        }
        return new AgentDebugOptions
        { Monitoring = new MonitoringOptions { IdleThresholdMinutes = idle }, OutputDirectory = output, PrivacyMode = privacy, Once = once };
    }
}
#endif
