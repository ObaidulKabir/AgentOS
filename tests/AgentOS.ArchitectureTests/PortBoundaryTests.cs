using System.Reflection;
using AgentOS.Abstractions;
using Xunit;

namespace AgentOS.ArchitectureTests;

/// <summary>
/// Enforces the port-boundary rule from Directory.Build.props and ADR-0017: the domain
/// and kernel projects define ports; infrastructure and providers implement them, never
/// the other way round. A project here referencing Npgsql, an HTTP client stack aimed at
/// a specific provider, or similar directly — instead of going through AgentOS.Resources /
/// AgentOS.Gateways — is exactly the drift this guards against.
/// </summary>
public class PortBoundaryTests
{
    // Keep this list to concrete *infrastructure* package/assembly names, not whole
    // namespaces — the point is "no provider SDK leaked in here", not "no BCL type".
    private static readonly string[] ForbiddenAssemblyNameFragments =
    [
        "Npgsql",
        "Microsoft.AspNetCore",
        "Grpc",
        "RabbitMQ",
        "Confluent.Kafka",
    ];

    public static IEnumerable<object[]> PortDefiningAssemblies()
    {
        yield return [typeof(Telemetry).Assembly]; // AgentOS.Abstractions
        yield return [Assembly.Load("AgentOS.Language")];
        yield return [Assembly.Load("AgentOS.Compiler")];
        yield return [Assembly.Load("AgentOS.Kernel")];
        yield return [Assembly.Load("AgentOS.EventFabric")];
    }

    [Theory]
    [MemberData(nameof(PortDefiningAssemblies))]
    public void PortDefiningProjectsReferenceNoInfrastructureAssembly(Assembly assembly)
    {
        var referenced = assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();

        var violations = referenced
            .Where(name => ForbiddenAssemblyNameFragments.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.True(violations.Length == 0,
            $"{assembly.GetName().Name} references infrastructure assemblies directly: {string.Join(", ", violations)}. " +
            "Put the dependency behind a port in AgentOS.Resources/AgentOS.Gateways instead (ADR-0017).");
    }
}
