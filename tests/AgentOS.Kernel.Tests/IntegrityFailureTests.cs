using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>A failed integrity read is recorded only when the kernel can confirm it (ADR-0041).</summary>
public class IntegrityFailureTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Operator = new(new PrincipalId("operator"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly ExecutionId Execution = new("exec-integrity");
    private const string Findings = "findings [c1].";
    private const string Altered = "altered afterwards";

    [Fact]
    public async Task AStoredVersionThatNoLongerMatchesItsHashIsRecorded()
    {
        var store = new InMemoryExecutionStore();
        var pipeline = new AdmissionPipeline(new AlteredStore(store, "gather", Altered), Catalog());
        var published = await Published(pipeline);

        var recorded = await pipeline.SubmitAsync(Integrity(published.Revision, expected: ArtifactHash.Of(Findings), observed: ArtifactHash.Of(Altered)));

        Assert.True(recorded.Accepted, recorded.Message);
        Assert.Equal(published.Revision + 1, recorded.State!.Revision);
        Assert.Equal(ExecutionPhase.Running, recorded.State.Phase);
        Assert.Equal(EventTypes.ArtifactIntegrityFailed, (await store.ExecutionEventsAsync(Execution)).Last().Type);
    }

    [Fact]
    public async Task AClaimAgainstAnIntactVersionIsRefused()
    {
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), Catalog());
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Integrity(published.Revision, expected: ArtifactHash.Of(Findings), observed: ArtifactHash.Of(Findings)));

        Assert.False(refused.Accepted);
        Assert.Equal("integrity-not-failed", refused.Rule);
    }

    [Fact]
    public async Task AFalseObservedHashIsRefused()
    {
        var pipeline = new AdmissionPipeline(new AlteredStore(new InMemoryExecutionStore(), "gather", Altered), Catalog());
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Integrity(published.Revision, expected: ArtifactHash.Of(Findings), observed: ArtifactHash.Of("something else")));

        Assert.False(refused.Accepted);
        Assert.Equal("observed-mismatch", refused.Rule);
    }

    [Fact]
    public async Task AnExpectedHashThatIsNotTheVersionsIsRefused()
    {
        var pipeline = new AdmissionPipeline(new AlteredStore(new InMemoryExecutionStore(), "gather", Altered), Catalog());
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Integrity(published.Revision, expected: ArtifactHash.Of("other"), observed: ArtifactHash.Of(Altered)));

        Assert.False(refused.Accepted);
        Assert.Equal("reference-mismatch", refused.Rule);
    }

    [Fact]
    public async Task AVersionThatIsNotPublishedCannotBeRecorded()
    {
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), Catalog());
        var published = await Published(pipeline);

        var refused = await pipeline.SubmitAsync(Model(
            "missing", published.Revision, CommandTypes.RecordArtifactIntegrityFailure, Operator,
            new RecordArtifactIntegrityFailurePayload("compose", 1, ArtifactHash.Of(Findings), ArtifactHash.Of(Altered))));

        Assert.False(refused.Accepted);
        Assert.Equal("artifact-missing", refused.Rule);
    }

    private static CommandEnvelope Integrity(long revision, string expected, string observed) =>
        Model("integrity-" + observed, revision, CommandTypes.RecordArtifactIntegrityFailure, Operator,
            new RecordArtifactIntegrityFailurePayload("gather", 1, expected, observed));

    /// <summary>Starts the execution and publishes one version of "gather" through the usual model call path.</summary>
    private static async Task<ExecutionState> Published(AdmissionPipeline pipeline)
    {
        var started = await pipeline.SubmitAsync(Start("start"));
        var begun = await pipeline.SubmitAsync(Model("begin", started.State!.Revision, CommandTypes.BeginModelCall, Writer,
            new BeginModelCallPayload("gather", "pinned-1", "model:gather", Turn: 1)));
        var answered = await pipeline.SubmitAsync(Model("answer", begun.State!.Revision, CommandTypes.CompleteModelCall, Writer,
            new CompleteModelCallPayload("gather", "pinned-1", Findings)));
        var published = await pipeline.SubmitAsync(Model("publish", answered.State!.Revision, CommandTypes.PublishArtifact, Writer,
            new PublishArtifactPayload("gather", "Findings", "pinned-1", Findings)));
        Assert.True(published.Accepted, published.Message);
        return published.State!;
    }

    private static CommandEnvelope Start(string key) =>
        Model(key, null, CommandTypes.StartExecution, Operator, new StartExecutionPayload("MarketBrief", "EU payments"));

    private static CommandEnvelope Model(string key, long? revision, string type, Principal issuer, CommandPayload payload) =>
        new(
            new CommandId("cmd-" + key),
            key,
            type,
            1,
            new SubjectRef(SubjectKinds.Execution, Execution.Value),
            revision,
            issuer,
            Acme,
            Execution,
            new CorrelationId("corr-1"),
            null,
            payload);

    private static AdmissionCatalog Catalog() => new(
        [Operator.Id, Writer.Id],
        [
            new Grant(Acme, Operator.Id, AdmissionActions.StartExecution),
            new Grant(Acme, Operator.Id, AdmissionActions.FailExecution),
            new Grant(Acme, Writer.Id, AdmissionActions.ModelCall),
            new Grant(Acme, Writer.Id, AdmissionActions.PublishArtifact),
        ],
        [
            new AutonomyConstraint(Writer.Id, AdmissionActions.ModelCall, AutonomyVerdict.Allow),
            new AutonomyConstraint(Writer.Id, AdmissionActions.PublishArtifact, AutonomyVerdict.Allow),
        ]);

    /// <summary>
    /// Shows one work item's stored content as altered, in every state the kernel returns. The stored hash is left as it was,
    /// so the content no longer matches it, which is the condition an integrity failure describes.
    /// </summary>
    private sealed class AlteredStore(IExecutionStore inner, string workItemName, string content) : IExecutionStore
    {
        public Task<long> GetEpochAsync(CancellationToken cancellationToken = default) => inner.GetEpochAsync(cancellationToken);

        public async Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default) =>
            Altered(await inner.FindExecutionAsync(id, cancellationToken).ConfigureAwait(false));

        public Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default) =>
            inner.FindIdempotencyAsync(tenant, idempotencyKey, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            inner.ExecutionEventsAsync(id, afterSequence, cancellationToken);

        public Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
            inner.TenantRejectionsAsync(tenant, cancellationToken);

        public async Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default)
        {
            var outcome = await inner.CommitAsync(expectedEpoch, request, cancellationToken).ConfigureAwait(false);
            return outcome with { State = Altered(outcome.State) };
        }

        private ExecutionState? Altered(ExecutionState? state) => state is null
            ? null
            : state with { Artifacts = state.Artifacts.Select(artifact => artifact.WorkItemName == workItemName ? artifact with { Content = content } : artifact).ToArray() };
    }
}
