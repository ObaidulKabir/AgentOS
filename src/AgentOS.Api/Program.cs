using AgentOS.Api;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

var store = new InMemoryExecutionStore();
var pipeline = new AdmissionPipeline(store, ExecutionApi.LocalCatalog());
var app = ExecutionApi.Create(store, pipeline, args);
app.Run();
