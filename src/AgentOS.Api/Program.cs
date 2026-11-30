using AgentOS.Api;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;
using AgentOS.Persistence;

var connectionString = Environment.GetEnvironmentVariable("AGENTOS_POSTGRES");
IExecutionStore store = string.IsNullOrWhiteSpace(connectionString)
    ? new InMemoryExecutionStore()
    : await PostgresExecutionStore.OpenAsync(connectionString);
var pipeline = new AdmissionPipeline(store, ExecutionApi.LocalCatalog());
var app = ExecutionApi.Create(store, pipeline, args);
if (store is IDisposable disposable)
    app.Lifetime.ApplicationStopped.Register(disposable.Dispose);
await app.RunAsync();
