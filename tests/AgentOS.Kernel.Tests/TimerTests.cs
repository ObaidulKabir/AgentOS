using AgentOS.Abstractions;
using AgentOS.Kernel.Admission;
using AgentOS.Kernel.State;

namespace AgentOS.Kernel.Tests;

/// <summary>Durable timers as admitted commands, under a clock the test moves (ADR-0014 rule 6, ADR-0050).</summary>
public class TimerTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly ExecutionId Exec = new("exec-1");
    private static readonly Principal Host = new(new PrincipalId("host"), CommandOrigin.System);
    private static readonly Principal Guest = new(new PrincipalId("guest"), CommandOrigin.Human);
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Due = Start.AddMinutes(30);

    private readonly Clock _clock = new() { Now = Start };
    private readonly InMemoryExecutionStore _store = new();
    private readonly AdmissionPipeline _pipeline;

    public TimerTests() => _pipeline = new AdmissionPipeline(_store, new AdmissionCatalog(
        [Host.Id, Guest.Id],
        new[]
        {
            AdmissionActions.StartExecution, AdmissionActions.SetTimer, AdmissionActions.FireTimer, AdmissionActions.CompleteExecution, AdmissionActions.CancelExecution,
        }.Select(action => new Grant(Acme, Host.Id, action)).ToArray()), _clock);

    [Fact]
    public async Task AnAdmittedCommandSetsATimerStoredWithItsExecution()
    {
        await SendAsync("start", CommandTypes.StartExecution, new StartExecutionPayload("brief"));

        var set = await SendAsync("set", CommandTypes.SetTimer, new SetTimerPayload("deadline", TimerPurposes.Deadline, Due.ToOffset(TimeSpan.FromHours(6))));

        Assert.True(set.Accepted, set.Message);
        var stored = Assert.Single((await _store.FindExecutionAsync(Exec))!.Timers!);
        Assert.Equal(new DurableTimer("deadline", TimerPurposes.Deadline, Due), stored);
        Assert.Equal(TimeSpan.Zero, stored.DueAt.Offset);
        Assert.Equal(EventTypes.TimerSet, (await _store.ExecutionEventsAsync(Exec))[^1].Type);
    }

    [Fact]
    public async Task AFiredDeadlineFailsItsExecutionInTheSameCommit()
    {
        await StartWithAsync("deadline", TimerPurposes.Deadline);
        _clock.Now = Due;

        var fired = await FireAsync("deadline");

        Assert.True(fired.Accepted, fired.Message);
        Assert.Equal(ExecutionPhase.Failed, fired.State!.Phase);
        Assert.Equal(TimerStatus.Fired, fired.State.TimerNamed("deadline")!.Status);
        var events = await _store.ExecutionEventsAsync(Exec);
        Assert.Equal([EventTypes.ExecutionStarted, EventTypes.TimerSet, EventTypes.TimerFired, EventTypes.ExecutionFailed], events.Select(happened => happened.Type));
        Assert.Equal([1L, 2L, 3L, 4L], events.Select(happened => happened.Sequence));
        Assert.Equal(fired.State.Revision, events[^1].Sequence);
        Assert.Equal(events[2].CausationId, events[3].CausationId);
        Assert.Contains("passed its deadline of 2026-12-18 09:30:00 UTC", events[^1].PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWakeTimerFiresAndTheExecutionGoesOn()
    {
        await StartWithAsync("retry", TimerPurposes.Wake);
        _clock.Now = Due;

        var fired = await FireAsync("retry");

        Assert.Equal((ExecutionPhase.Running, TimerStatus.Fired), (fired.State!.Phase, fired.State.TimerNamed("retry")!.Status));
        Assert.Equal(EventTypes.TimerFired, (await _store.ExecutionEventsAsync(Exec))[^1].Type);
    }

    [Theory]
    [InlineData(TimerPurposes.Deadline)]
    [InlineData(TimerPurposes.Wake)]
    public async Task FiringTwiceHasOneEffect(string purpose)
    {
        await StartWithAsync("timer", purpose);
        _clock.Now = Due.AddHours(3);

        var first = await FireAsync("timer");
        var again = await FireAsync("timer");
        var otherKey = await FireAsync("timer", key: "fire-from-elsewhere");

        Assert.True(first.Accepted && again is { Accepted: true, Duplicate: true });
        Assert.False(otherKey.Accepted);
        Assert.Single(await _store.ExecutionEventsAsync(Exec), happened => happened.Type == EventTypes.TimerFired);
    }

    [Fact]
    public async Task FiringTooEarlyWritesNothingAndTheSameKeyFiresItLater()
    {
        await StartWithAsync("deadline", TimerPurposes.Deadline);
        _clock.Now = Due.AddMilliseconds(-1);

        var early = await FireAsync("deadline");

        Assert.Equal((false, "timer-not-due", false), (early.Accepted, early.Rule, early.IsRetryableConflict));
        Assert.Equal(2, (await _store.ExecutionEventsAsync(Exec)).Count);
        _clock.Now = Due;
        Assert.True((await FireAsync("deadline")).Accepted);
    }

    [Fact]
    public async Task ACancelledTimerNeverFires()
    {
        await StartWithAsync("deadline", TimerPurposes.Deadline);

        var cancelled = await SendAsync("cancel-timer", CommandTypes.CancelTimer, new CancelTimerPayload("deadline"));
        _clock.Now = Due.AddDays(1);

        Assert.Equal(TimerStatus.Cancelled, cancelled.State!.TimerNamed("deadline")!.Status);
        Assert.Equal(EventTypes.TimerCancelled, (await _store.ExecutionEventsAsync(Exec))[^1].Type);
        Assert.Empty(await DueAsync());
        Assert.Equal("timer-not-set", (await FireAsync("deadline")).Rule);
        Assert.Equal(ExecutionPhase.Running, (await _store.FindExecutionAsync(Exec))!.Phase);
    }

    [Theory]
    [InlineData(CommandTypes.CompleteExecution, ExecutionPhase.Completed)]
    [InlineData(CommandTypes.CancelExecution, ExecutionPhase.Cancelled)]
    public async Task ATimerOfAFinishedExecutionNeverFires(string ending, ExecutionPhase phase)
    {
        await StartWithAsync("deadline", TimerPurposes.Deadline);
        var ended = await SendAsync("end", ending, ending == CommandTypes.CompleteExecution ? new CompleteExecutionPayload() : new CancelExecutionPayload("stop"));
        Assert.True(ended.Accepted, ended.Message);
        _clock.Now = Due.AddDays(1);

        Assert.Empty(await DueAsync());
        Assert.Equal("phase-disallows", (await FireAsync("deadline")).Rule);
        var state = (await _store.FindExecutionAsync(Exec))!;
        Assert.Equal((phase, TimerStatus.Set), (state.Phase, state.TimerNamed("deadline")!.Status));
    }

    [Fact]
    public async Task OnlyDueTimersOfTheAskedApplicationAndTenantAreListed()
    {
        await StartWithAsync("deadline", TimerPurposes.Deadline);

        Assert.Empty(await DueAsync());
        _clock.Now = Due;
        Assert.Equal("deadline", Assert.Single(await DueAsync()).Timer.Name);
        Assert.Empty(await _store.DueTimersAsync(Acme, "other", Due, 10));
        Assert.Empty(await _store.DueTimersAsync(new TenantId("other"), "brief", Due, 10));
    }

    [Fact]
    public async Task TimersNeedAGrantAKnownPurposeAndANewName()
    {
        await StartWithAsync("deadline", TimerPurposes.Deadline);
        _clock.Now = Due;

        var ungranted = await _pipeline.SubmitAsync(Command("guest", CommandTypes.FireTimer, new FireTimerPayload("deadline"), 2, Guest));
        var purpose = await SendAsync("p", CommandTypes.SetTimer, new SetTimerPayload("x", "explode", Due));
        var reused = await SendAsync("r", CommandTypes.SetTimer, new SetTimerPayload("deadline", TimerPurposes.Deadline, Due.AddYears(1)));

        Assert.Equal((AdmissionStage.Permission, "no-grant"), (ungranted.DecidingStage, ungranted.Rule));
        Assert.Equal("timer-purpose", purpose.Rule);
        Assert.Equal("timer-exists", reused.Rule);
        Assert.Equal(Due, (await _store.FindExecutionAsync(Exec))!.TimerNamed("deadline")!.DueAt);
    }

    private Task<IReadOnlyList<DueTimer>> DueAsync() => _store.DueTimersAsync(Acme, "brief", _clock.Now, 10);

    private async Task StartWithAsync(string timer, string purpose)
    {
        await SendAsync("start", CommandTypes.StartExecution, new StartExecutionPayload("brief"));
        Assert.True((await SendAsync("set", CommandTypes.SetTimer, new SetTimerPayload(timer, purpose, Due))).Accepted);
    }

    private Task<AdmissionResult> FireAsync(string timer, string key = "fire") => SendAsync(key, CommandTypes.FireTimer, new FireTimerPayload(timer));

    private async Task<AdmissionResult> SendAsync(string key, string type, CommandPayload payload) =>
        await _pipeline.SubmitAsync(Command(key, type, payload, (await _store.FindExecutionAsync(Exec))?.Revision, Host));

    private static CommandEnvelope Command(string key, string type, CommandPayload payload, long? revision, Principal issuer) => new(
        new CommandId("cmd-" + key), key, type, 1, new SubjectRef(SubjectKinds.Execution, Exec.Value), revision, issuer, Acme, Exec, new CorrelationId("corr"), null, payload);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
