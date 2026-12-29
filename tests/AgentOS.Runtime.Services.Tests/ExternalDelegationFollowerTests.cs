using AgentOS.Abstractions;
using AgentOS.Gateways.Agents;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>
/// Sending an external delegation and following its task (ADR-0055, points 4 and 5), against a fake A2A agent, including a host
/// that stops at each point where the journal and the agent can disagree (AC-8).
/// </summary>
public class ExternalDelegationFollowerTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly Principal Writer = new(new PrincipalId("Writer"), CommandOrigin.Agent);
    private static readonly ExecutionId Execution = new("exec-follow");
    private static readonly Uri CardUrl = new("https://translator.example/.well-known/agent-card.json");
    private static readonly string CardHash = "sha256:" + new string('c', 64);
    private const string Key = "translator-test-key";
    private const string App = "MarketBrief";

    private static readonly IReadOnlyList<PlannedWork> Plan =
        [new PlannedWork(App, "compose", "Writer", "Translate the brief into Bangla.", "text", "offering-1", [], [])];

    [Fact]
    public async Task TheDelegationIsSentOnceUnderItsFixedIdAndItsTaskIsRecordedBeforeItIsFollowed()
    {
        var world = await World.HandedOverAsync();

        await world.Follower().AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Running, delegation.Status);
        Assert.Equal("task-1", delegation.TaskId);
        Assert.Equal(A2ATaskStates.Submitted, delegation.TaskState);
        var sent = Assert.Single(world.Agent.Sent);
        Assert.Equal(ExternalDelegationFollower.MessageId(Execution, 1), sent.Message.MessageId);
        Assert.Equal("Translate the brief into Bangla.", sent.Message.Goal);
        Assert.Equal([new DeclaredInput("input", "EU payments")], sent.Message.Inputs);
        Assert.Equal(Key, sent.Key);
        var state = await world.StateAsync();
        Assert.Equal(TimerStatus.Set, state.TimerNamed(ExternalDelegationFollower.LimitTimer(1))!.Status);
        Assert.Equal(TimerStatus.Set, state.TimerNamed(ExternalDelegationFollower.PollTimer(1, 0))!.Status);
        var types = (await world.Store.ExecutionEventsAsync(Execution)).Select(recorded => recorded.Type).ToArray();
        Assert.Equal(2, types.Count(type => type == EventTypes.ExternalDelegationUpdated));
    }

    [Fact]
    public async Task EveryInputTheWorkItemNamesIsSentByNameAtTheVersionItsStepPinned()
    {
        var world = await World.HandedOverAsync(findings: "The market grew.");

        await world.Follower().AdvanceAsync();

        // The step pinned version 1; a later version is published before the message is sent.
        Assert.Equal(2, (await world.StateAsync()).LatestArtifact("gather")!.Version);
        Assert.Equal([new DeclaredInput("topic", "EU payments"), new DeclaredInput("findings", "The market grew.")], Assert.Single(world.Agent.Sent).Message.Inputs);
    }

    [Fact]
    public async Task TheTaskIsAskedAfterOnlyEachPollTimerFiresUntilItCompletesAndSettlesAtItsReservedPrice()
    {
        var world = await World.HandedOverAsync();
        world.Agent.States.Enqueue(A2ATaskStates.Working);
        world.Agent.States.Enqueue(A2ATaskStates.Completed);
        var follower = world.Follower();
        await follower.AdvanceAsync();

        await follower.AdvanceAsync();
        Assert.Empty(world.Agent.Asked);

        await world.PassAsync(TimeSpan.FromSeconds(15));
        await follower.AdvanceAsync();
        Assert.Equal(ExternalDelegationStatus.Running, (await world.DelegationAsync()).Status);
        Assert.Equal(A2ATaskStates.Working, (await world.DelegationAsync()).TaskState);
        await world.PassAsync(TimeSpan.FromSeconds(15));
        await follower.AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Completed, delegation.Status);
        Assert.Equal(A2ATaskStates.Completed, delegation.TaskState);
        Assert.Equal(2, world.Agent.Asked.Count);
        Assert.Single(world.Agent.Sent);
        Assert.Equal(0.40m, (await world.StateAsync()).MoneyCommitted());
        var ended = (await world.Store.ExecutionEventsAsync(Execution)).Last(recorded => recorded.Type == EventTypes.ExternalDelegationUpdated);
        Assert.Contains("\"settledUsd\":0.40", ended.PayloadJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(A2ATaskStates.Failed)]
    [InlineData(A2ATaskStates.Rejected)]
    [InlineData(A2ATaskStates.Canceled)]
    public async Task ATaskThatEndsWithoutCompletingFailsTheDelegationNamingTheState(string ending)
    {
        var world = await World.HandedOverAsync();
        world.Agent.States.Enqueue(ending);
        var follower = world.Follower();
        await follower.AdvanceAsync();

        await world.PassAsync(TimeSpan.FromSeconds(15));
        await follower.AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Failed, delegation.Status);
        Assert.Contains(ending, delegation.Reason, StringComparison.Ordinal);
        Assert.Empty(world.Agent.Cancelled);
        Assert.Equal(0.40m, (await world.StateAsync()).MoneyCommitted());
    }

    [Theory]
    [InlineData(A2ATaskStates.InputRequired, "more input")]
    [InlineData(A2ATaskStates.AuthRequired, "authorization")]
    public async Task ATaskThatAsksForSomethingIsCancelledAndFails(string asking, string expected)
    {
        var world = await World.HandedOverAsync();
        world.Agent.States.Enqueue(asking);
        var follower = world.Follower();
        await follower.AdvanceAsync();

        await world.PassAsync(TimeSpan.FromSeconds(15));
        await follower.AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Failed, delegation.Status);
        Assert.Contains(expected, delegation.Reason, StringComparison.Ordinal);
        Assert.Equal(["task-1"], world.Agent.Cancelled);
    }

    [Fact]
    public async Task ATaskPastItsTimeLimitIsCancelledAndTheDelegationFails()
    {
        var world = await World.HandedOverAsync();
        world.Agent.States.Enqueue(A2ATaskStates.Working);
        var follower = world.Follower();
        await follower.AdvanceAsync();

        await world.PassAsync(TimeSpan.FromMinutes(61));
        await follower.AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Failed, delegation.Status);
        Assert.Contains("time limit of 60 minutes", delegation.Reason, StringComparison.Ordinal);
        Assert.Equal(["task-1"], world.Agent.Cancelled);
    }

    [Fact]
    public async Task AnAgentThatRefusesTheMessageFailsTheDelegationAndAKeyItEchoesIsNeverRecorded()
    {
        var world = await World.HandedOverAsync();
        world.Agent.Refusal = $"SendMessage failed: bad key {Key} (-32600)";

        await world.Follower().AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Failed, delegation.Status);
        Assert.Contains("bad key [key]", delegation.Reason, StringComparison.Ordinal);
        await AssertKeyNowhereAsync(world);
    }

    [Fact]
    public async Task AnAgentThatCannotBeReachedWhileFollowedFailsTheDelegationAfterTryingToCancel()
    {
        var world = await World.HandedOverAsync();
        var follower = world.Follower();
        await follower.AdvanceAsync();
        world.Agent.Unreachable = true;

        await world.PassAsync(TimeSpan.FromSeconds(15));
        await follower.AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Failed, delegation.Status);
        Assert.Contains("could not reach", delegation.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALostReplyIsNeverResentToAnAgentThatDoesNotRecogniseDuplicatesAndTheDelegationIsHeldWithItsReservation()
    {
        var world = await World.HandedOverAsync();
        world.Agent.LoseReply = true;
        var follower = world.Follower();

        await follower.AdvanceAsync();
        await follower.AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Held, delegation.Status);
        Assert.Contains("a person decides", delegation.Reason, StringComparison.Ordinal);
        Assert.Single(world.Agent.Sent);
        Assert.Equal(0.40m, (await world.StateAsync()).MoneyCommitted());
        var again = await world.Pipeline.SubmitAsync(World.Command("again", (await world.StateAsync()).Revision, CommandTypes.DelegateExternal, Writer,
            new DelegateExternalPayload("compose", "Translator", CardHash)));
        Assert.Equal("external-delegation-open", again.Rule);
    }

    [Fact]
    public async Task ALostReplyIsResentUnderTheSameIdToAnAgentThatRecognisesDuplicatesAndOneTaskStarts()
    {
        var world = await World.HandedOverAsync(recognisesDuplicates: true);
        world.Agent.LoseReply = true;
        var follower = world.Follower();
        await follower.AdvanceAsync();
        Assert.Equal(ExternalDelegationStatus.Sending, (await world.DelegationAsync()).Status);

        world.Agent.LoseReply = false;
        await follower.AdvanceAsync();

        var delegation = await world.DelegationAsync();
        Assert.Equal(ExternalDelegationStatus.Running, delegation.Status);
        Assert.Equal("task-1", delegation.TaskId);
        Assert.Equal(2, world.Agent.Sent.Count);
        Assert.All(world.Agent.Sent, sent => Assert.Equal(ExternalDelegationFollower.MessageId(Execution, 1), sent.Message.MessageId));
        Assert.Equal(1, world.Agent.TasksStarted);
    }

    [Fact]
    public async Task ADirectReplyWithNoTaskCompletesTheDelegation()
    {
        var world = await World.HandedOverAsync();
        world.Agent.DirectReply = "Done.";

        await world.Follower().AdvanceAsync();

        Assert.Equal(ExternalDelegationStatus.Completed, (await world.DelegationAsync()).Status);
    }

    /// <summary>The host stops at each journal boundary; a new host over the same store follows the task again and never starts a second one (AC-8).</summary>
    [Theory]
    [InlineData(Crash.BeforeSending, false, ExternalDelegationStatus.Held, 0)]
    [InlineData(Crash.BeforeSending, true, ExternalDelegationStatus.Completed, 1)]
    [InlineData(Crash.AfterSending, false, ExternalDelegationStatus.Held, 1)]
    [InlineData(Crash.AfterSending, true, ExternalDelegationStatus.Completed, 1)]
    [InlineData(Crash.WhileFollowing, false, ExternalDelegationStatus.Completed, 1)]
    public async Task AHostThatStopsAtAnyPointIsFollowedByOneThatStartsNoSecondTask(Crash at, bool recognisesDuplicates, ExternalDelegationStatus expected, int tasks)
    {
        var world = await World.HandedOverAsync(recognisesDuplicates);
        world.Agent.CrashAt = at;
        world.Agent.States.Enqueue(A2ATaskStates.Completed);
        if (at == Crash.WhileFollowing)
        {
            await world.Follower().AdvanceAsync();
            await world.PassAsync(TimeSpan.FromSeconds(15));
        }

        await Assert.ThrowsAsync<HostStopped>(() => world.Follower().AdvanceAsync());

        // A new host over the same store, with a new pipeline: nothing but the store carries over.
        var restarted = world.Restarted();
        await restarted.Follower().AdvanceAsync();
        await restarted.PassAsync(TimeSpan.FromSeconds(15));
        await restarted.Follower().AdvanceAsync();
        await restarted.PassAsync(TimeSpan.FromSeconds(15));
        await restarted.Follower().AdvanceAsync();

        var delegation = await restarted.DelegationAsync();
        Assert.Equal(expected, delegation.Status);
        Assert.Equal(tasks, world.Agent.TasksStarted);
        Assert.All(world.Agent.Sent, sent => Assert.Equal(ExternalDelegationFollower.MessageId(Execution, 1), sent.Message.MessageId));
        Assert.Equal(0.40m, (await restarted.StateAsync()).MoneyCommitted());
        await AssertKeyNowhereAsync(restarted);
    }

    [Fact]
    public async Task TwoHostsFollowingAtOnceSendTheMessageOnce()
    {
        var world = await World.HandedOverAsync();
        var other = world.Restarted();

        await Task.WhenAll(world.Follower().AdvanceAsync(), other.Follower().AdvanceAsync());
        await world.Follower().AdvanceAsync();

        Assert.Single(world.Agent.Sent);
        Assert.Equal(ExternalDelegationStatus.Running, (await world.DelegationAsync()).Status);
    }

    [Theory]
    [InlineData("Writer", "Running", "external-record-by-agent")]
    [InlineData("host", "Running", "external-move")]
    [InlineData("host", "Requested", "external-status")]
    [InlineData("host", "Failed", "reason")]
    public async Task OnlyTheHostRecordsProgressAndOnlyAlongTheAllowedMoves(string issuer, string status, string rule)
    {
        var world = await World.HandedOverAsync();
        var state = await world.StateAsync();

        var refused = await world.Pipeline.SubmitAsync(World.Command("record", state.Revision, CommandTypes.RecordExternalDelegation,
            issuer == "Writer" ? Writer : Host, new RecordExternalDelegationPayload("compose", status, TaskId: "task-9")));

        Assert.False(refused.Accepted);
        Assert.Equal(rule, refused.Rule);
    }

    [Fact]
    public async Task ATaskIdOnceRecordedNeverChanges()
    {
        var world = await World.HandedOverAsync();
        await world.Follower().AdvanceAsync();
        var state = await world.StateAsync();

        var refused = await world.Pipeline.SubmitAsync(World.Command("swap", state.Revision, CommandTypes.RecordExternalDelegation, Host,
            new RecordExternalDelegationPayload("compose", "Running", TaskId: "task-other", TaskState: A2ATaskStates.Working)));

        Assert.Equal("task-id-changed", refused.Rule);
    }

    [Fact]
    public async Task ACardWithoutTheDeclaredSkillOrThatCannotBeReadStopsTheDeploymentNamingTheAgent()
    {
        var json = """{"agents":[{"name":"Translator","card":"https://translator.example/.well-known/agent-card.json","skill":"summarise","pricePerTaskUsd":0.40}]}""";

        var noSkill = await Assert.ThrowsAsync<ExternalAgentsFileException>(() => ExternalAgentDirectory.LoadAsync(json, new FakeAgent()));
        var unreadable = await Assert.ThrowsAsync<ExternalAgentsFileException>(() => ExternalAgentDirectory.LoadAsync(json, new FakeAgent { CardUnreadable = true }));

        Assert.Contains("'Translator'", noSkill.Message, StringComparison.Ordinal);
        Assert.Contains("no skill 'summarise'", noSkill.Message, StringComparison.Ordinal);
        Assert.Contains("'Translator'", unreadable.Message, StringComparison.Ordinal);
        Assert.Contains("could not be read", unreadable.Message, StringComparison.Ordinal);
    }

    private static async Task AssertKeyNowhereAsync(World world)
    {
        foreach (var recorded in await world.Store.ExecutionEventsAsync(Execution))
        {
            Assert.DoesNotContain(Key, recorded.PayloadJson, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(Key, (await world.DelegationAsync()).Reason ?? "", StringComparison.Ordinal);
    }

    public enum Crash
    {
        None,
        BeforeSending,
        AfterSending,
        WhileFollowing,
    }

    private sealed class HostStopped() : Exception("The host stopped.");

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>One store, one fake agent and one clock, shared by every host a test starts over them.</summary>
    private sealed class World
    {
        private readonly ExternalAgentDirectory _agents;
        private IReadOnlyList<PlannedWork> _plan = Plan;

        private World(InMemoryExecutionStore store, FakeAgent agent, TestClock clock, ExternalAgentDirectory agents)
        {
            Store = store;
            Agent = agent;
            Clock = clock;
            _agents = agents;
            Pipeline = new AdmissionPipeline(store, Catalog(agents), clock);
        }

        public InMemoryExecutionStore Store { get; }

        public FakeAgent Agent { get; }

        public TestClock Clock { get; }

        public AdmissionPipeline Pipeline { get; }

        /// <param name="findings">When given, 'compose' is passed the application's input and this artifact of 'gather', which is then revised.</param>
        public static async Task<World> HandedOverAsync(bool recognisesDuplicates = false, string? findings = null)
        {
            var agent = new FakeAgent();
            var json = $$"""
                {"agents":[{"name":"Translator","card":"{{CardUrl}}","skill":"translate","pricePerTaskUsd":0.40,
                  "keyVariable":"TRANSLATOR_KEY","recognisesDuplicates":{{(recognisesDuplicates ? "true" : "false")}}}]}
                """;
            var world = new World(new InMemoryExecutionStore(), agent, new TestClock(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero)),
                await ExternalAgentDirectory.LoadAsync(json, agent));
            var started = await world.Pipeline.SubmitAsync(Command("start", null, CommandTypes.StartExecution, Host, new StartExecutionPayload(App, "EU payments")));
            Assert.True(started.Accepted, started.Message);
            var ready = started;
            if (findings is not null)
            {
                world._plan = [Plan[0] with { DependsOn = ["gather"], ArgumentSources = ["topic", "gather.output"], Parameters = ["topic", "findings"], TextInputs = ["topic"] }];
                ready = await world.PublishAsync(started.State!, findings, 1);
            }

            var opened = await world.Pipeline.SubmitAsync(Command(
                "begin-compose", ready.State!.Revision, CommandTypes.BeginStep, Host, findings is null
                    ? new BeginStepPayload("compose", 1, null, Writer.Id.Value)
                    : new BeginStepPayload("compose", 1, [new ArtifactReference("gather", 1, ArtifactHash.Of(findings))], Writer.Id.Value, WithApplicationInput: true)));
            Assert.True(opened.Accepted, opened.Message);
            if (findings is not null)
            {
                opened = await world.PublishAsync(opened.State!, "Something newer.", 2);
            }

            var handed = await world.Pipeline.SubmitAsync(Command(
                "hand", opened.State!.Revision, CommandTypes.DelegateExternal, Writer, new DelegateExternalPayload("compose", "Translator", CardHash)));
            Assert.True(handed.Accepted, handed.Message);
            return world;
        }

        private async Task<AdmissionResult> PublishAsync(ExecutionState state, string content, int version)
        {
            var published = await Pipeline.SubmitAsync(Command(
                "publish-" + version, state.Revision, CommandTypes.PublishArtifact, Host, new PublishArtifactPayload("gather", "text", "offering-1", content, version)));
            Assert.True(published.Accepted, published.Message);
            return published;
        }

        public World Restarted() => new(Store, Agent, Clock, _agents);

        public ExternalDelegationFollower Follower() =>
            new(Pipeline, Store, Agent, _agents, _plan, Acme, App, Host, name => name == "TRANSLATOR_KEY" ? Key : null);

        /// <summary>Moves the clock on and fires what came due, as the timer worker does.</summary>
        public async Task PassAsync(TimeSpan time)
        {
            Clock.Now += time;
            await new TimerService(Pipeline, Store, Acme, App, Host).FireDueAsync();
        }

        public async Task<ExecutionState> StateAsync() => (await Store.FindExecutionAsync(Execution, CancellationToken.None))!;

        public async Task<ExternalDelegation> DelegationAsync() => Assert.Single((await StateAsync()).ExternalDelegations!);

        public static CommandEnvelope Command(string key, long? revision, string type, Principal issuer, CommandPayload payload) =>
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

        private static AdmissionCatalog Catalog(ExternalAgentDirectory agents) =>
            new(
                [Host.Id, Writer.Id],
                [
                    new Grant(Acme, Host.Id, AdmissionActions.StartExecution),
                    new Grant(Acme, Host.Id, AdmissionActions.RecordStep),
                    new Grant(Acme, Host.Id, AdmissionActions.PublishArtifact),
                    new Grant(Acme, Host.Id, AdmissionActions.SetTimer),
                    new Grant(Acme, Host.Id, AdmissionActions.FireTimer),
                    new Grant(Acme, Writer.Id, AdmissionActions.Delegate),
                    new Grant(Acme, Writer.Id, AdmissionActions.RecordStep),
                ],
                [new AutonomyConstraint(Writer.Id, AdmissionActions.Delegate, AutonomyVerdict.Allow, 1)],
                money: [new MoneyBudgetRule(1.00m)],
                externalAgents: agents.Declared);
    }

    /// <summary>A fake A2A agent. It starts a task per message id, so a resent message starts none; it can stop the host, lose a reply, or refuse.</summary>
    private sealed class FakeAgent : IAgentGateway
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, string> _tasks = new(StringComparer.Ordinal);

        public List<(AgentMessage Message, string? Key)> Sent { get; } = [];

        public List<string> Asked { get; } = [];

        public List<string> Cancelled { get; } = [];

        public Queue<string> States { get; } = new();

        public int TasksStarted => _tasks.Count;

        public Crash CrashAt { get; set; }

        public bool LoseReply { get; set; }

        public bool Unreachable { get; set; }

        public bool CardUnreadable { get; set; }

        public string? Refusal { get; set; }

        public string? DirectReply { get; set; }

        public Task<AgentCard> ReadCardAsync(Uri cardUrl, CancellationToken cancellationToken = default) =>
            CardUnreadable
                ? throw new AgentGatewayException($"{cardUrl}: the card could not be fetched", definite: false)
                : Task.FromResult(new AgentCard(cardUrl, CardHash, new Uri("https://translator.example/a2a"), ["translate"]));

        public Task<AgentSendResult> SendMessageAsync(AgentCard card, AgentMessage message, string? bearerKey, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (CrashAt == Crash.BeforeSending)
                {
                    CrashAt = Crash.None;
                    throw new HostStopped();
                }

                Sent.Add((message, bearerKey));
                if (Refusal is not null)
                {
                    throw new AgentGatewayException(Refusal);
                }

                if (DirectReply is not null)
                {
                    return Task.FromResult(new AgentSendResult(null, null, DirectReply));
                }

                if (!_tasks.TryGetValue(message.MessageId, out var task))
                {
                    task = $"task-{_tasks.Count + 1}";
                    _tasks[message.MessageId] = task;
                }

                if (CrashAt == Crash.AfterSending)
                {
                    CrashAt = Crash.None;
                    throw new HostStopped();
                }

                return LoseReply
                    ? throw new AgentGatewayException("https://translator.example/a2a: SendMessage got no answer in time", definite: false)
                    : Task.FromResult(new AgentSendResult(task, A2ATaskStates.Submitted, null));
            }
        }

        public Task<AgentSendResult> GetTaskAsync(AgentCard card, string taskId, string? bearerKey, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (CrashAt == Crash.WhileFollowing)
                {
                    CrashAt = Crash.None;
                    throw new HostStopped();
                }

                if (Unreachable)
                {
                    throw new AgentGatewayException("https://translator.example/a2a: GetTask could not reach the agent", definite: false);
                }

                Asked.Add(taskId);
                var state = States.Count > 1 ? States.Dequeue() : States.Count == 1 ? States.Peek() : A2ATaskStates.Working;
                return Task.FromResult(new AgentSendResult(taskId, state, null));
            }
        }

        public Task<AgentSendResult> CancelTaskAsync(AgentCard card, string taskId, string? bearerKey, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                Cancelled.Add(taskId);
                return Unreachable
                    ? throw new AgentGatewayException("https://translator.example/a2a: CancelTask could not reach the agent", definite: false)
                    : Task.FromResult(new AgentSendResult(taskId, A2ATaskStates.Canceled, null));
            }
        }
    }
}
