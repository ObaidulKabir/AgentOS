using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AgentOS.Abstractions;

/// <summary>
/// Shared instrumentation identity for every Agent OS component (Runtime §14).
/// This is plumbing only: the exporter pipeline, sampling and dashboards are
/// workstream W7's job. Every component that creates spans or metrics uses
/// these, so traces compose into one tree per execution regardless of which
/// service emitted them (correlationId/causationId tie them together — Domain
/// Model §12.3).
/// </summary>
public static class Telemetry
{
    public const string ServiceNamespace = "agentos";

    /// <summary>Use for every Activity (span): correlationId and causationId go in tags, per Runtime §14.</summary>
    public static readonly ActivitySource ActivitySource = new("AgentOS", ThisAssemblyVersion());

    /// <summary>Use for every counter/histogram (cost attribution, admission latency, queue depth, …).</summary>
    public static readonly Meter Meter = new("AgentOS", ThisAssemblyVersion());

    private static string ThisAssemblyVersion() =>
        typeof(Telemetry).Assembly.GetName().Version?.ToString() ?? "0.0.0";
}
