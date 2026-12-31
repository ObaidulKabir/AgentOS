using System.Text.Json;
using AgentOS.Abstractions;
using AgentOS.Agent;
using AgentOS.Gateways.Inference;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Runtime.Services.Tests;

/// <summary>An application's <c>wallTime</c> budget, held by a durable timer and run under a clock the test moves (ADR-0050).</summary>
public class DeadlineTests
{
    private const string Reason = "The execution passed its deadline of 2026-12-18 09:30:00 UTC.";
    private static readonly TenantId Tenant = new("local");
    private static readonly Principal Host = new(new PrincipalId("aos-local"), CommandOrigin.System);
    private static readonly ExecutionId Exec = new("exec-late");
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualClock _clock = new(Start);
    private readonly InMemoryExecutionStore _store = new();

    [Theory]
    [InlineData("deadline", "30 min", 30)]
    [InlineData("45 sec", "30 min", 0.75)]
    [InlineData("2 hours", "30 min", 120)]
    [InlineData("1.5 hours", "30 min", 90)]
    public void ADeploymentReadsTheWallTimeItsApplicationDeclares(string limit, string inputDefault, double minutes)
    {
        var deployment = Deploy(limit, inputDefault);

        Assert.Equal(TimeSpan.FromMinutes(minutes), deployment.WallTime);
        Assert.DoesNotContain(deployment.Warnings, warning => warning.Contains("wallTime", StringComparison.Ordinal));
    }

    [Fact]
    public void AWallTimeThatIsNoDurationIsReported()
    {
        var deployment = Deploy("topic", "30 min");

        Assert.Null(deployment.WallTime);
        Assert.Contains(deployment.Warnings, warning => warning.StartsWith("budget limit 'wallTime <= topic' is not enforced", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkThatFinishesInTimeCompletesAndItsDeadlineNeverFires()
    {
        var result = await RunAsync(new Gateway(_ => _clock.Advance(TimeSpan.FromMinutes(10))));

        Assert.True(result.Completed, result.Failure);
        Assert.Equal(Start.AddMinutes(30), result.State!.TimerNamed(LocalWorkRunner.DeadlineTimer)!.DueAt);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await Timers(Deploy()).FireDueAsync());
        Assert.Equal(ExecutionPhase.Completed, (await _store.FindExecutionAsync(Exec))!.Phase);
    }

    [Fact]
    public async Task TheDeadlineFailsTheExecutionAndStopsACallThatIsStillOpen()
    {
        // The model never answers; only the fired deadline ends the call.
        var gateway = new Gateway(_ => _clock.Advance(TimeSpan.FromMinutes(31)), answers: false);

        var result = await RunAsync(gateway).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.Completed);
        Assert.Equal(Reason, result.Failure);
        Assert.Equal(ExecutionPhase.Failed, result.State!.Phase);
        Assert.True(gateway.Stopped);
        Assert.Null(Assert.Single(result.State.ModelCalls).Content);
        var events = await _store.ExecutionEventsAsync(Exec);
        Assert.Equal([EventTypes.TimerFired, EventTypes.ExecutionFailed], events.TakeLast(2).Select(happened => happened.Type));
        Assert.Equal(Reason, JsonDocument.Parse(events[^1].PayloadJson).RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AResumedRunGetsNoMoreTimeAndStartsNoWorkAfterItsDeadline()
    {
        var down = await RunAsync(new Gateway(_ => throw new InferenceException("the provider is down")));
        Assert.Equal(ExecutionPhase.Running, down.State!.Phase);
        _clock.Advance(TimeSpan.FromMinutes(31));
        var gateway = new Gateway(_ => { });

        var resumed = await RunAsync(gateway);
        var again = await RunAsync(gateway);

        Assert.Equal(Reason, resumed.Failure);
        Assert.Equal(ExecutionPhase.Failed, resumed.State!.Phase);
        Assert.False(again.Completed);
        Assert.Equal(0, gateway.Calls);
        var events = await _store.ExecutionEventsAsync(Exec);
        Assert.Single(events, happened => happened.Type == EventTypes.TimerSet);
        Assert.Single(events, happened => happened.Type == EventTypes.TimerFired);
        Assert.Single(events, happened => happened.Type == EventTypes.ExecutionFailed);
    }

    [Fact]
    public async Task TheTimerServiceFiresADeadlineNoRunIsWatchingAndTwoHostsFireItOnce()
    {
        await RunAsync(new Gateway(_ => throw new InferenceException("the provider is down")));
        var deployment = Deploy();
        Assert.Equal(0, await Timers(deployment).FireDueAsync());
        _clock.Advance(TimeSpan.FromMinutes(31));

        var fired = await Task.WhenAll(Task.Run(() => Timers(deployment).FireDueAsync()), Task.Run(() => Timers(deployment).FireDueAsync()));

        Assert.Equal(1, fired.Sum());
        Assert.Equal(0, await Timers(deployment).FireDueAsync());
        Assert.Equal(ExecutionPhase.Failed, (await _store.FindExecutionAsync(Exec))!.Phase);
        var last = (await _store.ExecutionEventsAsync(Exec)).TakeLast(2).ToArray();
        Assert.Equal([EventTypes.TimerFired, EventTypes.ExecutionFailed], last.Select(happened => happened.Type));
        Assert.All(last, happened => Assert.Equal("corr", happened.CorrelationId.Value));
    }

    [Fact]
    public async Task ACancelledRunLeavesItsDeadlineSet()
    {
        using var stopping = new CancellationTokenSource();
        var gateway = new Gateway(_ => stopping.Cancel(), answers: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(gateway, stopping.Token));

        var state = (await _store.FindExecutionAsync(Exec))!;
        Assert.Equal((ExecutionPhase.Running, TimerStatus.Set), (state.Phase, state.TimerNamed(LocalWorkRunner.DeadlineTimer)!.Status));
    }

    private TimerService Timers(Deployment deployment) =>
        new(new AdmissionPipeline(_store, deployment.Catalog, _clock), _store, deployment.Tenant, deployment.ApplicationName, deployment.Host);

    private Task<LocalRunResult> RunAsync(IInferenceGateway gateway, CancellationToken cancellationToken = default)
    {
        var deployment = Deploy();
        return new LocalWorkRunner(new AdmissionPipeline(_store, deployment.Catalog, _clock), gateway).RunPlanAsync(
            deployment.Tenant, deployment.Host, Exec, new CorrelationId("corr"), deployment.PlanWith("pinned-1"), "a topic",
            cancellationToken: cancellationToken, reactions: deployment.Reactions, wallTime: deployment.WallTime);
    }

    private static Deployment Deploy(string limit = "deadline", string inputDefault = "30 min")
    {
        var compiled = Deployment.Compile($$"""
            module acme.late

            artifact Brief { text: Text }

            capability Compose(topic: Text) -> Brief { effects none }

            agent Writer {
              role "You write."
              provides Compose
              autonomy {
                allow call
                allow publish
              }
            }

            application Late {
              input topic: Text
              input deadline: Duration = {{inputDefault}}
              budget { wallTime <= {{limit}} }
              objective Produce achievement {
                work compose = Compose(topic) by Writer
              }
            }
            """, Tenant, Host, callers: []);
        return compiled.Deployment ?? throw new InvalidOperationException(
            compiled.Error + " " + string.Join("; ", compiled.Diagnostics.Diagnostics.Select(diagnostic => diagnostic.Message)));
    }

    private sealed class Gateway(Action<InferenceRequest> onCall, bool answers = true) : IInferenceGateway
    {
        public int Calls { get; private set; }

        public bool Stopped { get; private set; }

        public async Task<InferenceResponse> CompleteAsync(InferenceRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            onCall(request);
            if (!answers)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                finally
                {
                    Stopped = true;
                }
            }

            return new InferenceResponse(request.OfferingId, """{"text":"a brief"}""");
        }

        public Task<TurnResponse> CompleteTurnAsync(TurnRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A clock that only the test moves. Moving it past a timer's time runs that timer.</summary>
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<Alarm> _alarms = [];
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(this, () => callback(state));
            alarm.Change(dueTime, period);
            return alarm;
        }

        public void Advance(TimeSpan by)
        {
            Alarm[] ringing;
            lock (_gate)
            {
                _now += by;
                ringing = _alarms.Where(alarm => alarm.At <= _now).ToArray();
                _alarms.RemoveAll(ringing.Contains);
            }

            foreach (var alarm in ringing)
            {
                alarm.Ring();
            }
        }

        private sealed class Alarm(ManualClock clock, Action ring) : ITimer
        {
            public DateTimeOffset At { get; private set; }

            public Action Ring { get; } = ring;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var now = false;
                lock (clock._gate)
                {
                    clock._alarms.Remove(this);
                    if (dueTime == TimeSpan.Zero)
                    {
                        now = true;
                    }
                    else if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        At = clock._now + dueTime;
                        clock._alarms.Add(this);
                    }
                }

                if (now)
                {
                    ThreadPool.QueueUserWorkItem(_ => Ring());
                }

                return true;
            }

            public void Dispose()
            {
                lock (clock._gate)
                {
                    clock._alarms.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
