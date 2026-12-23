using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>A model's text reaches readers as it is written, and the journal is unchanged (ADR-0057; DevWeave AOS-REQ-STREAMED-MODEL-OUTPUT).</summary>
public class StreamingRunTests
{
    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly ExecutionId Execution = new("exec-stream");

    [Fact]
    public async Task APlainCallsTextReachesAReaderBeforeTheCallCompletesAndJoinsToTheJournaledAnswer()
    {
        // AC-1, plain path.
        var clock = new ManualClock();
        var relay = new InHostModelOutputRelay();
        using var reader = relay.Subscribe(Execution);
        var seenMidCall = new List<ModelOutput>();
        var gateway = new StreamingGateway(clock, ["The market ", "grew ", "four percent."])
        {
            // While the provider is still writing, the reader already has the first parts.
            AfterPart = index => { if (index == 1) Drain(reader, seenMidCall); },
        };

        var (result, _, _) = await Run(Compile("allow call", "allow publish"), gateway, relay, clock);

        Assert.True(result.Completed, result.Failure);
        Assert.NotEmpty(seenMidCall.OfType<ModelOutputPart>());
        var outputs = seenMidCall.Concat(DrainAll(reader)).ToArray();
        var journaled = result.State!.ModelCallOf("summarize")!.Content;
        Assert.Equal("The market grew four percent.", journaled);
        Assert.Equal(journaled, Joined(outputs));
        Assert.IsType<ModelOutputEnded>(outputs[^1]);
        Assert.All(outputs, output => Assert.Equal(1, output.Call.Attempt));
        Assert.Equal("The market grew four percent.", result.State.LatestArtifact("summarize")!.Content);
        Assert.Equal(0, relay.OpenAttempts);
    }

    [Fact]
    public async Task AToolTurnsTextStreamsToo()
    {
        // AC-1, turn path: an agent that may split takes turns, and the text of its final turn streams.
        var clock = new ManualClock();
        var relay = new InHostModelOutputRelay();
        using var reader = relay.Subscribe(Execution);
        var gateway = new StreamingGateway(clock, ["A short ", "summary."]);

        var (result, _, _) = await Run(Compile("allow call", "allow publish", "allow split depth <= 1"), gateway, relay, clock);

        Assert.True(result.Completed, result.Failure);
        Assert.True(gateway.Turns > 0);
        var outputs = DrainAll(reader);
        Assert.Equal("A short summary.", Joined(outputs));
        Assert.Equal(result.State!.ModelCallOf("summarize")!.Content, Joined(outputs));
    }

    [Fact]
    public async Task ABrokenStreamIsResetAndTheRetryStreamsAgainWhileOnlyTheCompleteAnswerIsJournaled()
    {
        // AC-2: the first attempt breaks after writing part of its answer; the call is retried as it would be without streaming.
        var clock = new ManualClock();
        var relay = new InHostModelOutputRelay();
        using var reader = relay.Subscribe(Execution);
        var gateway = new StreamingGateway(clock, ["Half an ", "answer"], ["The whole ", "answer."]) { BreakOnFirstCall = true };

        var first = await Run(Compile("allow call", "allow publish"), gateway, relay, clock, maxFailedAttempts: 3);
        Assert.False(first.Result.Completed);
        var afterBreak = DrainAll(reader);
        Assert.Contains(afterBreak, output => output is ModelOutputPart { Call.Attempt: 1 });
        Assert.IsType<ModelOutputReset>(afterBreak[^1]);
        Assert.Equal(1, afterBreak[^1].Call.Attempt);
        var failed = (await first.Pipeline.FindExecutionAsync(Execution))!.ModelCallOf("summarize")!;
        Assert.Null(failed.Content);
        Assert.Equal(1, failed.FailedAttempts);
        Assert.Equal(0, relay.OpenAttempts);

        var second = await RunAgain(first.Pipeline, first.Deployment, gateway, relay, clock);
        Assert.True(second.Completed, second.Failure);
        var retried = DrainAll(reader);
        Assert.All(retried, output => Assert.Equal(2, output.Call.Attempt));
        Assert.Equal("The whole answer.", Joined(retried));
        Assert.Equal("The whole answer.", second.State!.ModelCallOf("summarize")!.Content);
        Assert.Equal("The whole answer.", second.State.LatestArtifact("summarize")!.Content);
        Assert.DoesNotContain(second.State.Artifacts, artifact => artifact.Content.Contains("Half", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AGatewayThatDoesNotStreamSendsTheWholeTextOnceWhenTheCallCompletes()
    {
        // AC-4.
        var relay = new InHostModelOutputRelay();
        using var reader = relay.Subscribe(Execution);
        var gateway = new RecordedInferenceGateway(new Dictionary<string, string> { ["pinned-1"] = "recorded summary" });

        var (result, _, _) = await Run(Compile("allow call", "allow publish"), gateway, relay, new ManualClock());

        Assert.True(result.Completed, result.Failure);
        var outputs = DrainAll(reader);
        var part = Assert.Single(outputs.OfType<ModelOutputPart>());
        Assert.Equal(0, part.Offset);
        Assert.Equal("recorded summary", part.Text);
        Assert.IsType<ModelOutputEnded>(outputs[^1]);
    }

    [Fact]
    public async Task ARunWithoutARelayDoesNotStream()
    {
        var clock = new ManualClock();
        var gateway = new StreamingGateway(clock, ["text"]);

        var (result, _, _) = await Run(Compile("allow call", "allow publish"), gateway, relay: null, clock);

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(0, gateway.Streamed);
    }

    [Fact]
    public void AReaderWhoJoinsMidAnswerFirstGetsTheTextSoFar()
    {
        var relay = new InHostModelOutputRelay();
        var call = new ModelCallRef(Execution, "summarize", "model:exec-stream:summarize", 1);
        relay.Publish(new ModelOutputPart(call, 0, "Hello "));
        relay.Publish(new ModelOutputPart(call, 6, "there"));

        using var late = relay.Subscribe(Execution);
        relay.Publish(new ModelOutputPart(call, 11, ", reader."));
        relay.Publish(new ModelOutputEnded(call));

        var outputs = DrainAll(late);
        Assert.Equal(new ModelOutputPart(call, 0, "Hello there"), outputs[0]);
        Assert.Equal("Hello there, reader.", Joined(outputs));
        Assert.Equal(0, relay.OpenAttempts);

        // An ended call leaves nothing to catch up on, and another execution's reader sees nothing.
        using var later = relay.Subscribe(Execution);
        using var other = relay.Subscribe(new ExecutionId("exec-other"));
        Assert.Empty(DrainAll(later));
        Assert.Empty(DrainAll(other));
    }

    [Fact]
    public void TextIsSentInBatchesAboutEveryHundredMilliseconds()
    {
        var clock = new ManualClock();
        var relay = new InHostModelOutputRelay();
        using var reader = relay.Subscribe(Execution);
        var call = new ModelCallRef(Execution, "summarize", "key", 1);
        var batcher = new ModelOutputBatcher(relay, call, clock);

        batcher.Add("a");
        batcher.Add("b");
        Assert.Empty(DrainAll(reader));

        clock.Advance(ModelOutputBatcher.BatchInterval);
        batcher.Add("c");
        Assert.Equal([new ModelOutputPart(call, 0, "abc")], DrainAll(reader));

        batcher.Add(new string('x', ModelOutputBatcher.MaxBatchChars));
        Assert.Equal(3, Assert.IsType<ModelOutputPart>(Assert.Single(DrainAll(reader))).Offset);

        batcher.Add("tail");
        batcher.Finish();
        batcher.Dispose();
        var last = DrainAll(reader);
        Assert.Equal(new ModelOutputPart(call, 3 + ModelOutputBatcher.MaxBatchChars, "tail"), last[0]);
        Assert.IsType<ModelOutputEnded>(Assert.Single(last.Skip(1)));
    }

    [Fact]
    public void ABatcherDisposedWithoutFinishingSendsAReset()
    {
        var relay = new InHostModelOutputRelay();
        using var reader = relay.Subscribe(Execution);
        var call = new ModelCallRef(Execution, "summarize", "key", 1);

        using (var batcher = new ModelOutputBatcher(relay, call, new ManualClock()))
        {
            batcher.Add("unsent");
        }

        Assert.Equal([new ModelOutputReset(call)], DrainAll(reader));
    }

    [Fact]
    public async Task TheRouterStreamsThroughTheAdapterThatOwnsTheOffering()
    {
        var clock = new ManualClock();
        var inner = new StreamingGateway(clock, ["one ", "two"]);
        var routed = new RoutedInferenceGateway(new Dictionary<string, IInferenceGateway> { ["pinned-1"] = inner });
        var parts = new List<string>();

        var response = await ((IInferenceGateway)routed).StreamAsync(new InferenceRequest("pinned-1", "w", "i", "t", "k"), parts.Add);

        Assert.Equal(["one ", "two"], parts);
        Assert.Equal("one two", response.Content);
    }

    private static string Joined(IEnumerable<ModelOutput> outputs)
    {
        var text = new System.Text.StringBuilder();
        foreach (var part in outputs.OfType<ModelOutputPart>())
        {
            Assert.Equal(text.Length, part.Offset);
            text.Append(part.Text);
        }

        return text.ToString();
    }

    private static void Drain(IModelOutputSubscription reader, List<ModelOutput> into)
    {
        while (reader.Reader.TryRead(out var output))
        {
            into.Add(output);
        }
    }

    private static List<ModelOutput> DrainAll(IModelOutputSubscription reader)
    {
        var outputs = new List<ModelOutput>();
        Drain(reader, outputs);
        return outputs;
    }

    private static async Task<(LocalRunResult Result, AdmissionPipeline Pipeline, Deployment Deployment)> Run(
        Deployment deployment, IInferenceGateway gateway, IModelOutputRelay? relay, TimeProvider clock, int maxFailedAttempts = StandardLoop.DefaultMaxFailedAttempts)
    {
        var pipeline = new AdmissionPipeline(new InMemoryExecutionStore(), deployment.Catalog);
        var runner = new LocalWorkRunner(pipeline, gateway, maxFailedAttempts, output: relay, clock: clock);
        var result = await runner.RunPlanAsync(deployment.Tenant, deployment.Host, Execution, new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "the text");
        return (result, pipeline, deployment);
    }

    private static Task<LocalRunResult> RunAgain(AdmissionPipeline pipeline, Deployment deployment, IInferenceGateway gateway, IModelOutputRelay relay, TimeProvider clock) =>
        new LocalWorkRunner(pipeline, gateway, 3, output: relay, clock: clock)
            .RunPlanAsync(deployment.Tenant, deployment.Host, Execution, new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "the text");

    private static Deployment Compile(params string[] autonomy)
    {
        var source = $$"""
            module demo.summarize

            capability Summarize(text: Text) -> Text { effects none }

            agent Summarizer {
              role "You summarize the input."
              provides Summarize
              autonomy {
                {{string.Join("\n    ", autonomy)}}
              }
            }

            application SummarizeOnce {
              input text: Text
              objective Produce achievement {
                work summarize = Summarize(text) by Summarizer
              }
            }
            """;
        var compiled = Deployment.Compile(source, Tenant, Host, callers: []);
        Assert.True(compiled.Error is null, compiled.Error + ": " + string.Join("; ", compiled.Diagnostics.Diagnostics));
        return compiled.Deployment!;
    }

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>
    /// Streams each call's answer in the given parts, one script per call, moving the clock past a batch between parts so each is sent
    /// on its own. With <see cref="BreakOnFirstCall"/>, the first call writes its parts and then fails.
    /// </summary>
    private sealed class StreamingGateway(ManualClock clock, params string[][] scripts) : IInferenceGateway
    {
        private int _calls;

        public bool BreakOnFirstCall { get; init; }

        public Action<int>? AfterPart { get; init; }

        public int Streamed { get; private set; }

        public int Turns { get; private set; }

        public Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new InferenceResponse(request.OfferingId, string.Concat(Next())));

        public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default)
        {
            Turns++;
            return Task.FromResult(new TurnResponse(request.OfferingId, string.Concat(Next()), []));
        }

        public Task<InferenceResponse> StreamAsync(InferenceRequest request, Action<string> onText, CancellationToken cancellationToken = default) =>
            Task.FromResult(new InferenceResponse(request.OfferingId, Write(onText)));

        public Task<TurnResponse> StreamTurnAsync(TurnRequest request, Action<string> onText, CancellationToken cancellationToken = default)
        {
            Turns++;
            return Task.FromResult(new TurnResponse(request.OfferingId, Write(onText), []));
        }

        private string Write(Action<string> onText)
        {
            Streamed++;
            var first = _calls == 0;
            var parts = Next();
            for (var i = 0; i < parts.Length; i++)
            {
                clock.Advance(ModelOutputBatcher.BatchInterval);
                onText(parts[i]);
                AfterPart?.Invoke(i);
            }

            if (first && BreakOnFirstCall)
            {
                throw new InferenceException("The provider's stream ended before the answer did.");
            }

            return string.Concat(parts);
        }

        private string[] Next()
        {
            var script = scripts[Math.Min(_calls, scripts.Length - 1)];
            _calls++;
            return script;
        }
    }
}
