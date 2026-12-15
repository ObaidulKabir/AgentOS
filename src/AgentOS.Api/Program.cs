using AgentOS.Abstractions;
using AgentOS.Api;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;
using AgentOS.Runtime.Services;

// AGENTOS_APP names an .aol file to host; its started executions then run here under its
// governance, with every model call for AGENTOS_OFFERING answered from AGENTOS_RECORDING, or
// sent to the OpenAI-compatible provider AGENTOS_PROVIDERS names for it.
var connectionString = Environment.GetEnvironmentVariable("AGENTOS_POSTGRES");
IExecutionStore store = string.IsNullOrWhiteSpace(connectionString)
    ? new InMemoryExecutionStore()
    : await PostgresExecutionStore.OpenAsync(connectionString);

HostedApplication? application = null;
AdmissionCatalog catalog;
var appPath = Environment.GetEnvironmentVariable("AGENTOS_APP");
if (string.IsNullOrWhiteSpace(appPath))
{
    catalog = ExecutionApi.LocalCatalog();
}
else
{
    var offering = Environment.GetEnvironmentVariable("AGENTOS_OFFERING");
    var recording = Environment.GetEnvironmentVariable("AGENTOS_RECORDING");
    var providers = Environment.GetEnvironmentVariable("AGENTOS_PROVIDERS");
    if (string.IsNullOrWhiteSpace(offering) || string.IsNullOrWhiteSpace(recording) == string.IsNullOrWhiteSpace(providers))
    {
        Console.Error.WriteLine("AGENTOS_APP needs AGENTOS_OFFERING and one of AGENTOS_RECORDING or AGENTOS_PROVIDERS.");
        return 2;
    }

    IInferenceGateway gateway;
    if (!string.IsNullOrWhiteSpace(recording))
    {
        gateway = new RecordedInferenceGateway(new Dictionary<string, string> { [offering] = await File.ReadAllTextAsync(recording) });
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

        if (!connections.ContainsKey(offering))
        {
            Console.Error.WriteLine($"{providers} has no connection for offering '{offering}'.");
            return 2;
        }

        gateway = new OpenAiCompatibleInferenceGateway(connections, OpenAiCompatibleInferenceGateway.CreateHttpClient());
    }

    var compilation = Deployment.Compile(
        await File.ReadAllTextAsync(appPath),
        ExecutionApi.LocalTenant,
        new Principal(new PrincipalId("aos-host"), CommandOrigin.System),
        callers: [ExecutionApi.LocalCaller]);
    foreach (var diagnostic in compilation.Diagnostics.Diagnostics)
        Console.Error.WriteLine($"{appPath}({diagnostic.Span.Line},{diagnostic.Span.Column}): {diagnostic.Severity} {diagnostic.Code}: {diagnostic.Message}");
    if (compilation.Deployment is not { } deployment)
    {
        Console.Error.WriteLine($"{appPath}: cannot host it — {compilation.Error}");
        return 1;
    }

    foreach (var warning in deployment.Warnings)
        Console.Error.WriteLine($"warning: {warning}");
    catalog = deployment.Catalog;
    application = new HostedApplication(deployment, gateway, offering);
}

var pipeline = new AdmissionPipeline(store, catalog);
var app = ExecutionApi.Create(store, pipeline, args, application: application);
if (store is IDisposable disposable)
    app.Lifetime.ApplicationStopped.Register(disposable.Dispose);
await app.RunAsync();
return 0;
