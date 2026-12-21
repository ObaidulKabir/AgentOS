using AgentOS.Abstractions;
using AgentOS.Compiler.Packaging;
using AgentOS.Runtime.Services;

namespace AgentOS.Api;

/// <summary>
/// What a host was given to run: an .aol file, compiled at start, or a checked .aopkg package, hosted as built (ADR-0045).
/// </summary>
/// <param name="Compilation">The deployment, or why there is none; null when the package was refused.</param>
/// <param name="Package">The package hosted, or null for compiled source.</param>
/// <param name="Refusal">Why the package was refused, naming the entry; null when it was not.</param>
public sealed record HostedSource(DeploymentCompilation? Compilation, PackageRef? Package, string? Refusal)
{
    /// <summary>Whether <paramref name="path"/> names a package rather than source.</summary>
    public static bool IsPackage(string path) => path.EndsWith(PackageLayout.FileExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads <paramref name="path"/>. A package's lock is checked and its CSM deployed with no compiler step, and an
    /// altered package is refused before anything is deployed. Source is compiled as before.
    /// </summary>
    public static async Task<HostedSource> OpenAsync(
        string path, TenantId tenant, Principal host, IEnumerable<PrincipalId> callers, QualitySetup? quality = null,
        Func<string, IReadOnlySet<string>>? boundRoles = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!IsPackage(path))
        {
            var source = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return new HostedSource(Deployment.Compile(source, tenant, host, callers, quality, boundRoles), null, null);
        }

        ApplicationPackage package;
        try
        {
            await using var stream = File.OpenRead(path);
            package = ApplicationPackage.Open(stream);
        }
        catch (PackageRefusedException ex)
        {
            return new HostedSource(null, null, ex.Message);
        }

        return new HostedSource(
            Deployment.FromCompiled(package.Module, tenant, host, callers, quality, boundRoles),
            new PackageRef(package.Identity, package.Manifest.Version),
            null);
    }
}
