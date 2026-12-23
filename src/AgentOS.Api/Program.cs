using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Gateways.Agents;
using AgentOS.Gateways.Inference;
using System.Net;
using AgentOS.Kernel.Access;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Runtime.Services;

// AGENTOS_APP names an .aol file, or a checked .aopkg package, to host; its started executions then run here under its
// governance, with every model call for AGENTOS_OFFERING answered from AGENTOS_RECORDING, or
// sent to the OpenAI-compatible provider AGENTOS_PROVIDERS names for it. AGENTOS_RECORDING is one file answering every call,
// or a ';'-separated list where an entry 'offering=file' answers that offering's calls, such as a gate's judge; this is what
// `aos run --local --recording` takes. AGENTOS_QUALITY names the quality setup that binds the gates' evaluators.
//
// Callers (ADR-0046): they present bearer tokens from the OpenID Connect issuers the AGENTOS_ISSUERS file names, and must be
// registered in the access registry, which the AGENTOS_ACCESS file seeds when the host starts. AGENTOS_AUTH=local-headers
// instead trusts the tenant and principal headers, on this machine only. A hosted application is deployed in the tenant
// AGENTOS_TENANT names (default "local"). AGENTOS_TRUSTED_PROXIES lists the proxies whose forwarded headers are believed.
var connectionString = Environment.GetEnvironmentVariable("AGENTOS_POSTGRES");
if (MigrationCommand.IsMigrateInvocation(args))
{
    return await MigrationCommand.RunAsync(args[1..], connectionString, Console.Out, Console.Error);
}

IExecutionStore store = string.IsNullOrWhiteSpace(connectionString)
    ? new InMemoryExecutionStore()
    : await PostgresExecutionStore.OpenAsync(connectionString);
IAccessStore accessStore = string.IsNullOrWhiteSpace(connectionString)
    ? new InMemoryAccessStore()
    : await PostgresAccessStore.OpenAsync(connectionString);
var registry = await AccessRegistry.OpenAsync(accessStore);

var accessPath = Environment.GetEnvironmentVariable("AGENTOS_ACCESS");
if (!string.IsNullOrWhiteSpace(accessPath))
{
    try
    {
        await registry.ApplyAsync(AccessFile.Parse(await File.ReadAllTextAsync(accessPath)), DateTimeOffset.UtcNow);
    }
    catch (Exception ex) when (ex is AccessFileException or AccessRecordsException)
    {
        Console.Error.WriteLine($"{accessPath}: {ex.Message}");
        return 2;
    }
}

ApiAccess access;
switch (Environment.GetEnvironmentVariable("AGENTOS_AUTH"))
{
    case "local-headers":
        Console.Error.WriteLine("warning: AGENTOS_AUTH=local-headers trusts the tenant and principal headers; it serves this machine only and never belongs in a deployment");
        access = ApiAccess.LocalHeaders();
        break;
    case null or "" or "tokens":
        IReadOnlyList<TokenIssuer> issuers = [];
        var issuersPath = Environment.GetEnvironmentVariable("AGENTOS_ISSUERS");
        if (string.IsNullOrWhiteSpace(issuersPath))
        {
            Console.Error.WriteLine("warning: AGENTOS_ISSUERS names no issuers file, so no token is accepted and every request is refused");
        }
        else
        {
            try
            {
                issuers = TokenIssuerFile.Parse(await File.ReadAllTextAsync(issuersPath));
            }
            catch (TokenIssuerException ex)
            {
                Console.Error.WriteLine($"{issuersPath}: {ex.Message}");
                return 2;
            }
        }

        access = ApiAccess.Tokens(new TokenAuthenticator(issuers), registry);
        break;
    case var other:
        Console.Error.WriteLine($"AGENTOS_AUTH is '{other}'; it is either unset, for tokens, or local-headers.");
        return 2;
}

var proxies = new List<IPAddress>();
foreach (var proxy in (Environment.GetEnvironmentVariable("AGENTOS_TRUSTED_PROXIES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
{
    if (!IPAddress.TryParse(proxy, out var address))
    {
        Console.Error.WriteLine($"AGENTOS_TRUSTED_PROXIES has '{proxy}', which is not an IP address.");
        return 2;
    }

    proxies.Add(address);
}

var hostTenant = new TenantId(Environment.GetEnvironmentVariable("AGENTOS_TENANT") is { Length: > 0 } named ? named : ExecutionApi.LocalTenant.Value);

HostedApplication? application = null;
ExternalAgentDirectory? externalAgents = null;
A2AAgentGateway? agentGateway = null;
AdmissionCatalog catalog;
var appPath = Environment.GetEnvironmentVariable("AGENTOS_APP");
if (string.IsNullOrWhiteSpace(appPath))
{
    catalog = ExecutionApi.LocalCatalog().WithAccess(registry);
}
else
{
    var offering = Environment.GetEnvironmentVariable("AGENTOS_OFFERING");
    var offeringsPath = Environment.GetEnvironmentVariable("AGENTOS_OFFERINGS");
    var recording = Environment.GetEnvironmentVariable("AGENTOS_RECORDING");
    var providers = Environment.GetEnvironmentVariable("AGENTOS_PROVIDERS");
    if (string.IsNullOrWhiteSpace(offering) == string.IsNullOrWhiteSpace(offeringsPath) || string.IsNullOrWhiteSpace(recording) == string.IsNullOrWhiteSpace(providers))
    {
        Console.Error.WriteLine("AGENTOS_APP needs one of AGENTOS_OFFERING or AGENTOS_OFFERINGS, and one of AGENTOS_RECORDING or AGENTOS_PROVIDERS.");
        return 2;
    }

    AgentOS.Resources.OfferingCatalog? offerings = null;
    if (!string.IsNullOrWhiteSpace(offeringsPath))
    {
        try
        {
            offerings = AgentOS.Resources.OfferingCatalog.Parse(await File.ReadAllTextAsync(offeringsPath));
        }
        catch (AgentOS.Resources.OfferingCatalogException ex)
        {
            Console.Error.WriteLine($"{offeringsPath}: {ex.Message}");
            return 2;
        }
    }

    QualitySetup? quality = null;
    var qualityPath = Environment.GetEnvironmentVariable("AGENTOS_QUALITY");
    if (!string.IsNullOrWhiteSpace(qualityPath))
    {
        try
        {
            quality = await QualitySetup.ReadAsync(qualityPath);
        }
        catch (Exception ex) when (ex is QualitySetupException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{qualityPath}: {ex.Message}");
            return 2;
        }
    }

    var usable = offerings is null ? [offering!] : offerings.Offerings.Select(entry => entry.Id).ToList();
    IInferenceGateway gateway;
    if (!string.IsNullOrWhiteSpace(recording))
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        string? everyCall = null;
        foreach (var entry in recording.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // 'offering=path' answers one offering; a bare path answers every other call. A path may hold '=' after a separator.
            var equals = entry.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && entry[..equals].IndexOfAny(['/', '\\', ':']) < 0)
            {
                answers[entry[..equals]] = await File.ReadAllTextAsync(entry[(equals + 1)..]);
            }
            else if (everyCall is null)
            {
                everyCall = await File.ReadAllTextAsync(entry);
            }
            else
            {
                Console.Error.WriteLine("AGENTOS_RECORDING names more than one file for every call; name the others as offering=file.");
                return 2;
            }
        }

        if (everyCall is not null)
        {
            foreach (var id in usable.Where(id => !answers.ContainsKey(id)))
                answers[id] = everyCall;
        }

        gateway = new RecordedInferenceGateway(answers);
    }
    else
    {
        IReadOnlyDictionary<string, ProviderConnection> connections;
        try
        {
            connections = ProviderConnections.Parse(await File.ReadAllTextAsync(providers!), Environment.GetEnvironmentVariable);
        }
        catch (ProviderConfigurationException ex)
        {
            Console.Error.WriteLine($"{providers}: {ex.Message}");
            return 2;
        }

        if (usable.FirstOrDefault(id => !connections.ContainsKey(id)) is { } unconnected)
        {
            Console.Error.WriteLine($"{providers} has no connection for offering '{unconnected}'.");
            return 2;
        }

        gateway = RoutedInferenceGateway.ForConnections(connections, OpenAiCompatibleInferenceGateway.CreateHttpClient());
    }

    var hostPrincipal = new Principal(new PrincipalId("aos-host"), CommandOrigin.System);
    IEnumerable<PrincipalId> hostCallers = access.IsLocalHeaders ? [ExecutionApi.LocalCaller] : [];
    var hosted = await HostedSource.OpenAsync(
        appPath, hostTenant, hostPrincipal, hostCallers, quality, name => registry.BoundRoles(hostTenant, name));
    if (hosted.Refusal is { } refusal)
    {
        // An altered package stops the host before it serves anything (ADR-0045).
        Console.Error.WriteLine($"{appPath}: package refused — {refusal}");
        return 1;
    }

    var package = hosted.Package;
    if (package is not null)
        Console.Error.WriteLine($"hosting package {package.Identity}, version {package.Version}");
    var compilation = hosted.Compilation!;
    foreach (var diagnostic in compilation.Diagnostics.Diagnostics)
        Console.Error.WriteLine($"{appPath}({diagnostic.Span.Line},{diagnostic.Span.Column}): {diagnostic.Severity} {diagnostic.Code}: {diagnostic.Message}");
    if (compilation.Deployment is not { } deployment)
    {
        Console.Error.WriteLine($"{appPath}: cannot host it — {compilation.Error}");
        return 1;
    }

    foreach (var warning in deployment.Warnings)
        Console.Error.WriteLine($"warning: {warning}");
    catalog = deployment.Catalog.WithAccess(registry);

    // AGENTOS_AGENTS_FILE names the external agents this deployment may hand work to (ADR-0055). Each card is read now; one that
    // cannot be read, or that lacks its declared skill, stops the host, naming the agent.
    if (Environment.GetEnvironmentVariable("AGENTOS_AGENTS_FILE") is { Length: > 0 } agentsPath)
    {
        agentGateway = new A2AAgentGateway(new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
        try
        {
            externalAgents = await ExternalAgentDirectory.LoadAsync(await File.ReadAllTextAsync(agentsPath), agentGateway);
        }
        catch (Exception ex) when (ex is ExternalAgentsFileException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"AGENTOS_AGENTS_FILE {agentsPath}: {ex.Message}");
            return 1;
        }

        catalog = catalog.WithExternalAgents(externalAgents.Declared);
        Console.Error.WriteLine($"external agents: {string.Join(", ", externalAgents.Declared.Select(agent => agent.Name))}");
    }

    application = new HostedApplication(
        deployment, gateway, offering ?? "",
        Selection: offerings is null ? null : new ModelSelection(offerings, deployment.Models!),
        Package: package);
}

var pipeline = new AdmissionPipeline(store, catalog);
WebApplication app;
try
{
    Func<CancellationToken, Task<bool>>? readinessCheck = store is PostgresExecutionStore postgres
        ? cancellation => postgres.IsReachableAsync(TimeSpan.FromSeconds(2), cancellation)
        : null;
    var follower = application is not null && externalAgents is not null && agentGateway is not null && store is IExternalDelegationStore delegationStore
        ? new ExternalDelegationFollower(
            pipeline, delegationStore, agentGateway, externalAgents,
            application.Deployment.PlanWith(application.PinnedOfferingId, application.ReserveUsd),
            application.Deployment.Tenant, application.Deployment.ApplicationName, application.Deployment.Host,
            inferenceGateway: application.Gateway)
        : null;
    app = ExecutionApi.Create(
        store, pipeline, access, args, application: application, trustedProxies: proxies, readinessCheck: readinessCheck, externalDelegations: follower);
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"cannot start: {ex.Message}");
    return 2;
}

if (store is IDisposable disposable)
    app.Lifetime.ApplicationStopped.Register(disposable.Dispose);
if (accessStore is IDisposable disposableAccess)
    app.Lifetime.ApplicationStopped.Register(disposableAccess.Dispose);
await app.RunAsync();
return 0;
