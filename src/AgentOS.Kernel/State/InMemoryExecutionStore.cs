using AgentOS.Abstractions;

namespace AgentOS.Kernel.State;

/// <summary>
/// Single-node store for local execution and tests. The lock is the whole node: one owner
/// processes an execution's commits serially (ADR-0003). PostgreSQL replaces this behind the
/// same port; callers should not depend on it being in memory.
/// </summary>
public sealed class InMemoryExecutionStore : IExecutionStore, ITimerStore, IExternalDelegationStore, IQuestionResumeStore, IApprovalRecoveryStore
{
    private readonly object _gate = new();
    private long _epoch = 1;
    private readonly Dictionary<ExecutionId, ExecutionState> _executions = [];
    private readonly Dictionary<ExecutionId, List<EventEnvelope>> _events = [];
    private readonly Dictionary<TenantId, List<EventEnvelope>> _rejections = [];
    private readonly Dictionary<(TenantId Tenant, string Key), IdempotencyRecord> _idempotency = [];
    private readonly Dictionary<ExecutionId, string> _startKeys = [];
    private readonly Dictionary<ExecutionId, long> _questionResumes = [];

    public Task<long> GetEpochAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_epoch);
        }
    }

    /// <summary>Lease handoff. Commits that already read the previous epoch fail closed.</summary>
    public void AdvanceEpoch()
    {
        lock (_gate)
        {
            _epoch++;
        }
    }

    public Task<ExecutionState?> FindExecutionAsync(ExecutionId id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_executions.TryGetValue(id, out var state) ? state : null);
        }
    }

    public Task<IdempotencyRecord?> FindIdempotencyAsync(TenantId tenant, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_idempotency.TryGetValue((tenant, idempotencyKey), out var record) ? record : null);
        }
    }

    public Task<IReadOnlyList<EventEnvelope>> ExecutionEventsAsync(ExecutionId id, long afterSequence = 0, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<EventEnvelope> events = _events.TryGetValue(id, out var list)
                ? list.Where(e => e.Sequence > afterSequence).ToArray()
                : [];
            return Task.FromResult(events);
        }
    }

    public Task<IReadOnlyList<QuestionResume>> PendingQuestionResumesAsync(
        TenantId tenant, string applicationName, PackageRef? package, string? afterExecutionId, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<QuestionResume> pending = _questionResumes
                .Where(pair => string.CompareOrdinal(pair.Key.Value, afterExecutionId) > 0)
                .Where(pair => _executions[pair.Key] is { Phase: ExecutionPhase.Running } state
                    && state.Tenant == tenant && state.ApplicationName == applicationName && Equals(state.Package, package))
                .OrderBy(pair => pair.Key.Value, StringComparer.Ordinal).Take(limit)
                .Select(pair =>
                {
                    var opening = _events[pair.Key][0];
                    return new QuestionResume(pair.Key, pair.Value, _executions[pair.Key].Input, opening.Actor, _startKeys[pair.Key],
                        opening.CausationId, opening.CorrelationId);
                }).ToArray();
            return Task.FromResult(pending);
        }
    }

    public Task AcknowledgeQuestionResumeAsync(ExecutionId execution, long throughRevision, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_questionResumes.TryGetValue(execution, out var current) && current <= throughRevision)
                _questionResumes.Remove(execution);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PendingApprovalResolution>> PendingApprovalResolutionsAsync(
        TenantId tenant, string applicationName, PackageRef? package, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<PendingApprovalResolution> pending = _executions.Values
                .Where(state => state.Phase == ExecutionPhase.Running && state.Tenant == tenant && state.ApplicationName == applicationName && Equals(state.Package, package))
                .SelectMany(state => (state.Approvals ?? [])
                    .Where(approval => approval.Status is ApprovalStatus.Approved or ApprovalStatus.Refused && !_idempotency.ContainsKey((tenant, approval.ResolutionKey)))
                    .Select(approval => (approval.Deadline, Resolution: new PendingApprovalResolution(state.Id, approval.Id))))
                .OrderBy(entry => entry.Deadline)
                .Take(limit)
                .Select(entry => entry.Resolution)
                .ToArray();
            return Task.FromResult(pending);
        }
    }

    public Task<IReadOnlyList<EventEnvelope>> TenantRejectionsAsync(TenantId tenant, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<EventEnvelope> events = _rejections.TryGetValue(tenant, out var list) ? list.ToArray() : [];
            return Task.FromResult(events);
        }
    }

    public Task<IReadOnlyList<ExecutionId>> ExecutionsWithExternalWorkAsync(
        TenantId tenant, string applicationName, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<ExecutionId> found = _executions.Values
                .Where(state => state.Tenant == tenant && state.ApplicationName == applicationName && state.Phase == ExecutionPhase.Running)
                .Where(state => (state.ExternalDelegations ?? []).Any(delegation => delegation.Status
                    is ExternalDelegationStatus.Requested or ExternalDelegationStatus.Sending or ExternalDelegationStatus.Running))
                .Select(state => state.Id)
                .Take(limit)
                .ToArray();
            return Task.FromResult(found);
        }
    }

    public Task<IReadOnlyList<DueTimer>> DueTimersAsync(
        TenantId tenant, string applicationName, DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<DueTimer> due = _executions.Values
                .Where(state => state.Tenant == tenant && state.ApplicationName == applicationName && state.Phase == ExecutionPhase.Running)
                .SelectMany(state => (state.Timers ?? []).Select(timer => new DueTimer(state.Id, timer)))
                .Where(entry => entry.Timer.Status == TimerStatus.Set && entry.Timer.DueAt <= now)
                .OrderBy(entry => entry.Timer.DueAt)
                .Take(limit)
                .ToArray();
            return Task.FromResult(due);
        }
    }

    public Task<CommitOutcome> CommitAsync(long expectedEpoch, CommitRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var outcome = Commit(expectedEpoch, request);
            if (outcome is { Kind: CommitOutcomeKind.Committed, State: { Phase: ExecutionPhase.Running } runnable } && ApprovalWakeup.IsDue(request))
            {
                _questionResumes[runnable.Id] = runnable.Revision;
            }

            return Task.FromResult(outcome);
        }
    }

    private CommitOutcome Commit(long expectedEpoch, CommitRequest request)
    {
        lock (_gate)
        {
            if (expectedEpoch != _epoch)
            {
                return new CommitOutcome(CommitOutcomeKind.StaleEpoch, null, null);
            }

            var idemKey = (request.Idempotency.Tenant, request.Idempotency.Key);
            if (_idempotency.TryGetValue(idemKey, out var existing))
            {
                _executions.TryGetValue(request.ExecutionId, out var current);
                return new CommitOutcome(CommitOutcomeKind.Duplicate, existing, current);
            }

            switch (request)
            {
                case CreateExecutionCommit create:
                    if (_executions.ContainsKey(create.ExecutionId))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var created = new ExecutionState(
                        create.ExecutionId, create.Tenant, create.ApplicationName, ExecutionPhase.Running, Revision: 1, Artifacts: [], ModelCalls: [], Steps: [], create.Input,
                        Package: create.Package, Outcome: create.Outcome);
                    AppendExecution(created, create.Event, sequence: 1);
                    _executions[created.Id] = created;
                    _startKeys[created.Id] = create.Idempotency.Key;
                    _idempotency[idemKey] = create.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, create.Idempotency, created);

                case ApplyTransitionCommit apply:
                    if (!_executions.TryGetValue(apply.ExecutionId, out var running)
                        || running.Tenant != apply.Tenant
                        || running.Revision != apply.ExpectedRevision
                        || running.Phase != ExecutionPhase.Running)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var next = running with { Phase = apply.Phase, Revision = running.Revision + 1 };
                    AppendExecution(next, apply.Event, next.Revision);
                    _executions[next.Id] = next;
                    _idempotency[idemKey] = apply.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, apply.Idempotency, next);

                case BudgetThresholdCommit threshold:
                    if (!_executions.TryGetValue(threshold.ExecutionId, out var spending)
                        || spending.Tenant != threshold.Tenant
                        || spending.Revision != threshold.ExpectedRevision
                        || spending.Phase != ExecutionPhase.Running
                        || spending.BudgetThresholdReached)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var warned = spending with { BudgetThresholdReached = true, Revision = spending.Revision + 1 };
                    AppendExecution(warned, threshold.Event, warned.Revision);
                    _executions[warned.Id] = warned;
                    _idempotency[idemKey] = threshold.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, threshold.Idempotency, warned);

                case SwitchAgentProfileCommit switching:
                    if (!_executions.TryGetValue(switching.ExecutionId, out var current)
                        || current.Tenant != switching.Tenant
                        || current.Revision != switching.ExpectedRevision
                        || current.Phase != ExecutionPhase.Running)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var reassigned = current with
                    {
                        Profiles = (current.Profiles ?? [])
                            .Where(p => p.Agent != switching.Selection.Agent)
                            .Append(switching.Selection)
                            .ToArray(),
                        Revision = current.Revision + 1,
                    };
                    AppendExecution(reassigned, switching.Event, reassigned.Revision);
                    _executions[reassigned.Id] = reassigned;
                    _idempotency[idemKey] = switching.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, switching.Idempotency, reassigned);

                case AllocationCommit allocation:
                    if (!_executions.TryGetValue(allocation.ExecutionId, out var allocating)
                        || allocating.Tenant != allocation.Tenant
                        || allocating.Revision != allocation.ExpectedRevision
                        || allocating.Phase != ExecutionPhase.Running)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var allocated = allocating with
                    {
                        Allocations = allocation.Allocation is null
                            ? allocating.Allocations
                            : (allocating.Allocations ?? [])
                                .Where(a => a.WorkItemName != allocation.Allocation.WorkItemName)
                                .Append(allocation.Allocation)
                                .ToArray(),
                        Revision = allocating.Revision + 1,
                    };
                    AppendExecution(allocated, allocation.Event, allocated.Revision);
                    _executions[allocated.Id] = allocated;
                    _idempotency[idemKey] = allocation.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, allocation.Idempotency, allocated);

                case RunCommandCommit runCommand:
                    if (!_executions.TryGetValue(runCommand.ExecutionId, out var runningCmd)
                        || runningCmd.Tenant != runCommand.Tenant
                        || runningCmd.Revision != runCommand.ExpectedRevision
                        || runningCmd.Phase != ExecutionPhase.Running
                        || (runCommand.Call is { } newCall && runningCmd.CapabilityCallOf(newCall.WorkItemName, newCall.IdempotencyKey) is not null))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var advanced = runningCmd with
                    {
                        CapabilityCalls = runCommand.Call is { } requested ? (runningCmd.CapabilityCalls ?? []).Append(requested).ToArray() : runningCmd.CapabilityCalls,
                        Revision = runningCmd.Revision + 1,
                    };
                    AppendExecution(advanced, runCommand.Event, advanced.Revision);
                    _executions[advanced.Id] = advanced;
                    _idempotency[idemKey] = runCommand.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, runCommand.Idempotency, advanced);

                case InvokeCapabilityCommit invoke:
                    if (!_executions.TryGetValue(invoke.ExecutionId, out var invoking)
                        || invoking.Tenant != invoke.Tenant
                        || invoking.Revision != invoke.ExpectedRevision
                        || invoking.Phase != ExecutionPhase.Running
                        || invoking.CapabilityCallOf(invoke.Call.WorkItemName, invoke.Call.IdempotencyKey) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var invoked = invoking with
                    {
                        CapabilityCalls = (invoking.CapabilityCalls ?? []).Append(invoke.Call).ToArray(),
                        Revision = invoking.Revision + 1,
                    };
                    AppendExecution(invoked, invoke.Event, invoked.Revision);
                    _executions[invoked.Id] = invoked;
                    _idempotency[idemKey] = invoke.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, invoke.Idempotency, invoked);

                case BeginCapabilityInvocationCommit begin:
                    if (!_executions.TryGetValue(begin.ExecutionId, out var starting)
                        || starting.Tenant != begin.Tenant
                        || starting.Revision != begin.ExpectedRevision
                        || starting.Phase != ExecutionPhase.Running
                        || starting.CapabilityCallOf(begin.WorkItemName, begin.IdempotencyKey) is not { Status: null, Sending: false })
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var sending = starting with
                    {
                        CapabilityCalls = starting.CapabilityCalls!
                            .Select(c => c.WorkItemName == begin.WorkItemName && c.IdempotencyKey == begin.IdempotencyKey ? c with { Sending = true } : c)
                            .ToArray(),
                        Revision = starting.Revision + 1,
                    };
                    AppendExecution(sending, begin.Event, sending.Revision);
                    _executions[sending.Id] = sending;
                    _idempotency[idemKey] = begin.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, begin.Idempotency, sending);

                case CompleteCapabilityInvocationCommit answer:
                    var journaled = _executions.TryGetValue(answer.ExecutionId, out var answering)
                        ? answering.CapabilityCallOf(answer.WorkItemName, answer.IdempotencyKey)
                        : null;
                    if (answering is null
                        || answering.Tenant != answer.Tenant
                        || answering.Revision != answer.ExpectedRevision
                        || answering.Phase != ExecutionPhase.Running
                        || journaled is null
                        || journaled.Status is not null
                        || journaled.Capability != answer.Capability)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var answered = answering with
                    {
                        CapabilityCalls = answering.CapabilityCalls!
                            .Select(c => c.WorkItemName == answer.WorkItemName && c.IdempotencyKey == answer.IdempotencyKey
                                ? c with { Status = answer.Status, Body = answer.Body }
                                : c)
                            .ToArray(),
                        Revision = answering.Revision + 1,
                    };
                    AppendExecution(answered, answer.Event, answered.Revision);
                    _executions[answered.Id] = answered;
                    _idempotency[idemKey] = answer.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, answer.Idempotency, answered);

                case DelegateCommit delegateCommit:
                    if (!_executions.TryGetValue(delegateCommit.ExecutionId, out var delegating)
                        || delegating.Tenant != delegateCommit.Tenant
                        || delegating.Revision != delegateCommit.ExpectedRevision
                        || delegating.Phase != ExecutionPhase.Running
                        || delegating.PendingDelegationOf(delegateCommit.Link.WorkItemName) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var delegated = delegating with
                    {
                        Delegations = (delegating.Delegations ?? []).Append(delegateCommit.Link).ToArray(),
                        Revision = delegating.Revision + 1,
                    };
                    AppendExecution(delegated, delegateCommit.Event, delegated.Revision);
                    _executions[delegated.Id] = delegated;
                    _idempotency[idemKey] = delegateCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, delegateCommit.Idempotency, delegated);

                case DelegateExternalCommit external:
                    if (!_executions.TryGetValue(external.ExecutionId, out var handing)
                        || handing.Tenant != external.Tenant
                        || handing.Revision != external.ExpectedRevision
                        || handing.Phase != ExecutionPhase.Running
                        || handing.OpenExternalDelegationOf(external.Delegation.WorkItemName) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var handed = handing with
                    {
                        ExternalDelegations = (handing.ExternalDelegations ?? []).Append(external.Delegation).ToArray(),
                        Revision = handing.Revision + 1,
                    };
                    AppendExecution(handed, external.Event, handed.Revision);
                    _executions[handed.Id] = handed;
                    _idempotency[idemKey] = external.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, external.Idempotency, handed);

                case RecordExternalDelegationCommit recorded:
                    if (!_executions.TryGetValue(recorded.ExecutionId, out var following)
                        || following.Tenant != recorded.Tenant
                        || following.Revision != recorded.ExpectedRevision
                        || following.Phase != ExecutionPhase.Running
                        || following.OpenExternalDelegationIndex(recorded.Delegation.WorkItemName) != recorded.Index)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var moved = following.ExternalDelegations!.ToArray();
                    moved[recorded.Index] = recorded.Delegation;
                    var followed = following with { ExternalDelegations = moved, Revision = following.Revision + 1 };
                    AppendExecution(followed, recorded.Event, followed.Revision);
                    _executions[followed.Id] = followed;
                    _idempotency[idemKey] = recorded.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, recorded.Idempotency, followed);

                case AskQuestionCommit asked:
                    if (!_executions.TryGetValue(asked.ExecutionId, out var asking)
                        || asking.Tenant != asked.Tenant
                        || asking.Revision != asked.ExpectedRevision
                        || asking.Phase != ExecutionPhase.Running
                        || asking.QuestionNamed(asked.Question.Id) is not null
                        || asking.QuestionOf(asked.Question.WorkItemName, asked.Question.CallKey) is not null
                        || asking.TimerNamed(asked.Deadline.Name) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var withQuestion = asking with
                    {
                        Questions = (asking.Questions ?? []).Append(asked.Question).ToArray(),
                        Timers = (asking.Timers ?? []).Append(asked.Deadline).ToArray(),
                        Revision = asking.Revision + 1,
                    };
                    AppendExecution(withQuestion, asked.Event, withQuestion.Revision);
                    _executions[withQuestion.Id] = withQuestion;
                    _idempotency[idemKey] = asked.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, asked.Idempotency, withQuestion);

                case AnswerQuestionCommit answerCommit:
                    if (!_executions.TryGetValue(answerCommit.ExecutionId, out var questioned)
                        || questioned.Tenant != answerCommit.Tenant
                        || questioned.Revision != answerCommit.ExpectedRevision
                        || questioned.Phase != ExecutionPhase.Running
                        || questioned.QuestionNamed(answerCommit.QuestionId) is not { IsAnswered: false } openQuestion
                        || (questioned.TimerNamed(openQuestion.DeadlineTimerName) is { Purpose: TimerPurposes.QuestionExpiry } deadline
                            && (deadline.Status == TimerStatus.Fired || deadline.DueAt <= answerCommit.Event.OccurredAt)))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var questions = questioned.Questions!
                        .Select(question => question.Id == answerCommit.QuestionId ? question with { Answer = answerCommit.Answer, Answerer = answerCommit.Answerer } : question)
                        .ToArray();
                    var withAnswer = questioned with
                    {
                        Questions = questions,
                        Timers = questioned.Timers?.Select(timer => timer.Name == openQuestion.DeadlineTimerName
                            && timer.Purpose == TimerPurposes.QuestionExpiry ? timer with { Status = TimerStatus.Cancelled } : timer).ToArray(),
                        Revision = questioned.Revision + 1,
                    };
                    AppendExecution(withAnswer, answerCommit.Event, withAnswer.Revision);
                    _executions[withAnswer.Id] = withAnswer;
                    _questionResumes[withAnswer.Id] = withAnswer.Revision;
                    _idempotency[idemKey] = answerCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, answerCommit.Idempotency, withAnswer);

                case ParkApprovalCommit parkCommit:
                    if (!_executions.TryGetValue(parkCommit.ExecutionId, out var parking)
                        || parking.Tenant != parkCommit.Tenant
                        || parking.Revision != parkCommit.ExpectedRevision
                        || parking.Phase != ExecutionPhase.Running
                        || parking.ApprovalNamed(parkCommit.Approval.Id) is not null
                        || parking.TimerNamed(parkCommit.Deadline.Name) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var withApproval = parking with
                    {
                        Approvals = (parking.Approvals ?? []).Append(parkCommit.Approval).ToArray(),
                        Timers = (parking.Timers ?? []).Append(parkCommit.Deadline).ToArray(),
                        Revision = parking.Revision + 1,
                    };
                    AppendExecution(withApproval, parkCommit.Event, withApproval.Revision);
                    _executions[withApproval.Id] = withApproval;
                    _idempotency[idemKey] = parkCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, parkCommit.Idempotency, withApproval);

                case DecideApprovalCommit decideCommit:
                    if (!_executions.TryGetValue(decideCommit.ExecutionId, out var deciding)
                        || deciding.Tenant != decideCommit.Tenant
                        || deciding.Revision != decideCommit.ExpectedRevision
                        || deciding.Phase != ExecutionPhase.Running
                        || deciding.ApprovalNamed(decideCommit.ApprovalId) is not { IsPending: true } pendingApproval
                        || pendingApproval.Deadline <= decideCommit.Event.OccurredAt)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var approvals = deciding.Approvals!
                        .Select(approval => approval.Id == decideCommit.ApprovalId
                            ? approval with { Status = decideCommit.Status, Decider = decideCommit.Decider, Reason = decideCommit.Reason, Used = decideCommit.Used }
                            : approval)
                        .ToArray();
                    var withDecision = deciding with
                    {
                        Approvals = approvals,
                        Timers = deciding.Timers?.Select(timer => timer.Name == pendingApproval.DeadlineTimerName
                            && timer.Purpose == TimerPurposes.ApprovalExpiry ? timer with { Status = TimerStatus.Cancelled } : timer).ToArray(),
                        Revision = deciding.Revision + 1,
                    };
                    AppendExecution(withDecision, decideCommit.Event, withDecision.Revision);
                    _executions[withDecision.Id] = withDecision;
                    _idempotency[idemKey] = decideCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, decideCommit.Idempotency, withDecision);

                case AcceptDelegationCommit acceptCommit:
                    if (!_executions.TryGetValue(acceptCommit.ExecutionId, out var accepting)
                        || accepting.Tenant != acceptCommit.Tenant
                        || accepting.Revision != acceptCommit.ExpectedRevision
                        || accepting.Phase != ExecutionPhase.Running
                        || accepting.PendingDelegationOf(acceptCommit.WorkItemName) is null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var accepted = accepting with
                    {
                        Delegations = (accepting.Delegations ?? []).Select(link =>
                            link.WorkItemName == acceptCommit.WorkItemName && link.Status == DelegationStatus.Proposed
                                ? link with { Status = DelegationStatus.Accepted }
                                : link).ToArray(),
                        Steps = accepting.Steps.Select(step =>
                            step.WorkItemName == acceptCommit.WorkItemName && step.Outcome is null
                                ? step with { Agent = acceptCommit.Delegatee }
                                : step).ToArray(),
                        Revision = accepting.Revision + 1,
                    };
                    AppendExecution(accepted, acceptCommit.Event, accepted.Revision);
                    _executions[accepted.Id] = accepted;
                    _idempotency[idemKey] = acceptCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, acceptCommit.Idempotency, accepted);

                case ProposeSplitCommit splitCommit:
                    if (!_executions.TryGetValue(splitCommit.ExecutionId, out var splitting)
                        || splitting.Tenant != splitCommit.Tenant
                        || splitting.Revision != splitCommit.ExpectedRevision
                        || splitting.Phase != ExecutionPhase.Running)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var splitState = splitting with
                    {
                        SplitItems = (splitting.SplitItems ?? []).Concat(splitCommit.Items).ToArray(),
                        Revision = splitting.Revision + 1,
                    };
                    AppendExecution(splitState, splitCommit.Event, splitState.Revision);
                    _executions[splitState.Id] = splitState;
                    _idempotency[idemKey] = splitCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, splitCommit.Idempotency, splitState);

                case ProposeRepairCommit repairCommit:
                    if (!_executions.TryGetValue(repairCommit.ExecutionId, out var repairing)
                        || repairing.Tenant != repairCommit.Tenant
                        || repairing.Revision != repairCommit.ExpectedRevision
                        || repairing.Phase != ExecutionPhase.Running)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var repairState = repairing with
                    {
                        Repairs = (repairing.Repairs ?? []).Append(repairCommit.Repair).ToArray(),
                        Revision = repairing.Revision + 1,
                    };
                    AppendExecution(repairState, repairCommit.Event, repairState.Revision);
                    _executions[repairState.Id] = repairState;
                    _idempotency[idemKey] = repairCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, repairCommit.Idempotency, repairState);

                case RecordArtifactIntegrityFailureCommit integrityCommit:
                    if (!_executions.TryGetValue(integrityCommit.ExecutionId, out var failingState)
                        || failingState.Tenant != integrityCommit.Tenant
                        || failingState.Revision != integrityCommit.ExpectedRevision
                        || failingState.Phase != ExecutionPhase.Running)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var recordedState = failingState with { Revision = failingState.Revision + 1 };
                    AppendExecution(recordedState, integrityCommit.Event, recordedState.Revision);
                    _executions[recordedState.Id] = recordedState;
                    _idempotency[idemKey] = integrityCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, integrityCommit.Idempotency, recordedState);

                case RecordGateVerdictCommit gateCommit:
                    if (!_executions.TryGetValue(gateCommit.ExecutionId, out var gating)
                        || gating.Tenant != gateCommit.Tenant
                        || gating.Revision != gateCommit.ExpectedRevision
                        || gating.Phase != ExecutionPhase.Running
                        || gating.GateVerdictOf(gateCommit.Verdict.WorkItemName, gateCommit.Verdict.Draft) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var gatedState = gating with
                    {
                        GateVerdicts = (gating.GateVerdicts ?? []).Append(gateCommit.Verdict).ToArray(),
                        Revision = gating.Revision + 1,
                    };
                    AppendExecution(gatedState, gateCommit.Event, gatedState.Revision);
                    _executions[gatedState.Id] = gatedState;
                    _idempotency[idemKey] = gateCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, gateCommit.Idempotency, gatedState);

                case RecordOutcomeVerdictCommit outcomeCommit:
                    if (!_executions.TryGetValue(outcomeCommit.ExecutionId, out var judgedOutcome)
                        || judgedOutcome.Tenant != outcomeCommit.Tenant
                        || judgedOutcome.Revision != outcomeCommit.ExpectedRevision
                        || judgedOutcome.Phase != ExecutionPhase.Running)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var outcomeState = judgedOutcome with
                    {
                        OutcomeVerdicts = (judgedOutcome.OutcomeVerdicts ?? []).Append(outcomeCommit.Verdict).ToArray(),
                        Revision = judgedOutcome.Revision + 1,
                    };
                    AppendExecution(outcomeState, outcomeCommit.Event, outcomeState.Revision);
                    _executions[outcomeState.Id] = outcomeState;
                    _idempotency[idemKey] = outcomeCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, outcomeCommit.Idempotency, outcomeState);

                case RecordQualityVerdictCommit verdictCommit:
                    if (!_executions.TryGetValue(verdictCommit.ExecutionId, out var judged)
                        || judged.Tenant != verdictCommit.Tenant
                        || judged.Revision != verdictCommit.ExpectedRevision
                        || judged.Phase != ExecutionPhase.Running
                        || judged.VerdictOf(verdictCommit.Verdict.WorkItemName, verdictCommit.Verdict.Draft, verdictCommit.Verdict.Criterion) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var judgedState = judged with
                    {
                        Verdicts = (judged.Verdicts ?? []).Append(verdictCommit.Verdict).ToArray(),
                        Revision = judged.Revision + 1,
                    };
                    AppendExecution(judgedState, verdictCommit.Event, judgedState.Revision);
                    _executions[judgedState.Id] = judgedState;
                    _idempotency[idemKey] = verdictCommit.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, verdictCommit.Idempotency, judgedState);

                case DefineSpaceCommit define:
                    if (!_executions.TryGetValue(define.ExecutionId, out var defining)
                        || defining.Tenant != define.Tenant
                        || defining.Revision != define.ExpectedRevision
                        || defining.Phase != ExecutionPhase.Running
                        || defining.SpaceNamed(define.Space.Name) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var defined = defining with
                    {
                        Spaces = (defining.Spaces ?? []).Append(define.Space).ToArray(),
                        Revision = defining.Revision + 1,
                    };
                    AppendExecution(defined, define.Event, defined.Revision);
                    _executions[defined.Id] = defined;
                    _idempotency[idemKey] = define.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, define.Idempotency, defined);

                case PostInteractionCommit post:
                    if (!_executions.TryGetValue(post.ExecutionId, out var posting)
                        || posting.Tenant != post.Tenant
                        || posting.Revision != post.ExpectedRevision
                        || posting.Phase != ExecutionPhase.Running
                        || posting.SpaceNamed(post.Interaction.Space) is null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    // The store numbers the interaction within its space, under the same lock as the revision check.
                    var numbered = post.Interaction with
                    {
                        Sequence = (posting.Interactions ?? []).Count(interaction => interaction.Space == post.Interaction.Space) + 1,
                    };
                    var posted = posting with
                    {
                        Interactions = (posting.Interactions ?? []).Append(numbered).ToArray(),
                        Revision = posting.Revision + 1,
                    };
                    AppendExecution(posted, post.Event, posted.Revision);
                    _executions[posted.Id] = posted;
                    _idempotency[idemKey] = post.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, post.Idempotency, posted);

                case BeginModelCallCommit begin:
                    if (!_executions.TryGetValue(begin.ExecutionId, out var beginning)
                        || beginning.Tenant != begin.Tenant
                        || beginning.Revision != begin.ExpectedRevision
                        || beginning.Phase != ExecutionPhase.Running
                        || !beginning.AcceptsTurn(begin.Call.WorkItemName, begin.Call.Turn))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var intended = beginning with
                    {
                        ModelCalls = beginning.ModelCalls.Append(begin.Call).ToArray(),
                        Revision = beginning.Revision + 1,
                    };
                    AppendExecution(intended, begin.Event, intended.Revision);
                    _executions[intended.Id] = intended;
                    _idempotency[idemKey] = begin.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, begin.Idempotency, intended);

                case CompleteModelCallCommit complete:
                    var openCall = _executions.TryGetValue(complete.ExecutionId, out var completing)
                        ? completing.ModelCallOf(complete.WorkItemName)
                        : null;
                    if (completing is null
                        || completing.Tenant != complete.Tenant
                        || completing.Revision != complete.ExpectedRevision
                        || completing.Phase != ExecutionPhase.Running
                        || openCall is null
                        || openCall.Content is not null
                        || openCall.OfferingId != complete.OfferingId)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var finished = completing with
                    {
                        ModelCalls = completing.ModelCalls
                            .Select(c => c.WorkItemName == complete.WorkItemName && c.Turn == openCall.Turn
                                ? c with { Content = complete.Content, ActualUsd = complete.ActualUsd, ToolRequests = complete.ToolRequests, ActualTokens = complete.ActualTokens }
                                : c)
                            .ToArray(),
                        Revision = completing.Revision + 1,
                    };
                    AppendExecution(finished, complete.Event, finished.Revision);
                    _executions[finished.Id] = finished;
                    _idempotency[idemKey] = complete.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, complete.Idempotency, finished);

                case RecordModelCallFailureCommit failure:
                    var failingCall = _executions.TryGetValue(failure.ExecutionId, out var failing)
                        ? failing.ModelCallOf(failure.WorkItemName)
                        : null;
                    if (failing is null
                        || failing.Tenant != failure.Tenant
                        || failing.Revision != failure.ExpectedRevision
                        || failing.Phase != ExecutionPhase.Running
                        || failingCall is null
                        || failingCall.Content is not null
                        || failingCall.FailedAttempts + 1 != failure.FailedAttempts)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var counted = failing with
                    {
                        ModelCalls = failing.ModelCalls
                            .Select(c => c.WorkItemName == failure.WorkItemName && c.Turn == failingCall.Turn
                                ? c with { FailedAttempts = failure.FailedAttempts, LastFailure = failure.LastFailure }
                                : c)
                            .ToArray(),
                        Revision = failing.Revision + 1,
                    };
                    AppendExecution(counted, failure.Event, counted.Revision);
                    _executions[counted.Id] = counted;
                    _idempotency[idemKey] = failure.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, failure.Idempotency, counted);

                case BeginStepCommit beginStep:
                    if (!_executions.TryGetValue(beginStep.ExecutionId, out var stepping)
                        || stepping.Tenant != beginStep.Tenant
                        || stepping.Revision != beginStep.ExpectedRevision
                        || stepping.Phase != ExecutionPhase.Running
                        || stepping.Steps.Any(s => s.WorkItemName == beginStep.Step.WorkItemName))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var opened = stepping with
                    {
                        Steps = stepping.Steps.Append(beginStep.Step).ToArray(),
                        Revision = stepping.Revision + 1,
                    };
                    AppendExecution(opened, beginStep.Event, opened.Revision);
                    _executions[opened.Id] = opened;
                    _idempotency[idemKey] = beginStep.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, beginStep.Idempotency, opened);

                case CompleteStepCommit completeStep:
                    var openStep = _executions.TryGetValue(completeStep.ExecutionId, out var closing)
                        ? closing.Steps.FirstOrDefault(s => s.WorkItemName == completeStep.WorkItemName)
                        : null;
                    if (closing is null
                        || closing.Tenant != completeStep.Tenant
                        || closing.Revision != completeStep.ExpectedRevision
                        || closing.Phase != ExecutionPhase.Running
                        || openStep is null
                        || openStep.Outcome is not null
                        || !closing.HasPublished(completeStep.WorkItemName))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var closed = closing with
                    {
                        Steps = closing.Steps
                            .Select(s => s.WorkItemName == completeStep.WorkItemName ? s with { Outcome = completeStep.Outcome } : s)
                            .ToArray(),
                        Revision = closing.Revision + 1,
                    };
                    AppendExecution(closed, completeStep.Event, closed.Revision);
                    _executions[closed.Id] = closed;
                    _idempotency[idemKey] = completeStep.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, completeStep.Idempotency, closed);

                case SetTimerCommit setTimer:
                    if (!_executions.TryGetValue(setTimer.ExecutionId, out var timing)
                        || timing.Tenant != setTimer.Tenant
                        || timing.Revision != setTimer.ExpectedRevision
                        || timing.Phase != ExecutionPhase.Running
                        || timing.TimerNamed(setTimer.Timer.Name) is not null)
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var timed = timing with
                    {
                        Timers = (timing.Timers ?? []).Append(setTimer.Timer).ToArray(),
                        Revision = timing.Revision + 1,
                    };
                    AppendExecution(timed, setTimer.Event, timed.Revision);
                    _executions[timed.Id] = timed;
                    _idempotency[idemKey] = setTimer.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, setTimer.Idempotency, timed);

                case EndTimerCommit endTimer:
                    if (!_executions.TryGetValue(endTimer.ExecutionId, out var waiting)
                        || waiting.Tenant != endTimer.Tenant
                        || waiting.Revision != endTimer.ExpectedRevision
                        || waiting.Phase != ExecutionPhase.Running
                        || waiting.TimerNamed(endTimer.TimerName) is not { Status: TimerStatus.Set }
                        || (endTimer.Expiry is { } expiring && waiting.ApprovalNamed(expiring.ApprovalId) is not { IsPending: true }))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var ended = waiting with
                    {
                        Timers = waiting.Timers!.Select(timer => timer.Name == endTimer.TimerName ? timer with { Status = endTimer.Status } : timer).ToArray(),
                        CapabilityCalls = endTimer.TimeoutResult is { } timeout ? (waiting.CapabilityCalls ?? []).Append(timeout).ToArray() : waiting.CapabilityCalls,
                        Revision = waiting.Revision + 1,
                    };
                    AppendExecution(ended, endTimer.Event, ended.Revision);
                    if (endTimer.Expiry is { } expiry)
                    {
                        ended = ended with
                        {
                            Approvals = ended.Approvals!.Select(approval => approval.Id == expiry.ApprovalId
                                ? approval with { Status = ApprovalStatus.Expired, Reason = expiry.Refusal.Message } : approval).ToArray(),
                            Revision = ended.Revision + 1,
                        };
                        AppendExecution(ended, expiry.Event, ended.Revision);
                        _idempotency[(expiry.Refusal.Tenant, expiry.Refusal.Key)] = expiry.Refusal;
                    }

                    if (endTimer.Ending is { } ending)
                    {
                        ended = ended with { Phase = ending.Phase, Revision = ended.Revision + 1 };
                        AppendExecution(ended, ending.Event, ended.Revision);
                    }

                    _executions[ended.Id] = ended;
                    if (endTimer.TimeoutResult is not null)
                        _questionResumes[ended.Id] = ended.Revision;
                    _idempotency[idemKey] = endTimer.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, endTimer.Idempotency, ended);

                case PublishArtifactCommit publish:
                    if (!_executions.TryGetValue(publish.ExecutionId, out var publishing)
                        || publishing.Tenant != publish.Tenant
                        || publishing.Revision != publish.ExpectedRevision
                        || publishing.Phase != ExecutionPhase.Running
                        || publishing.Artifacts.Any(a => a.WorkItemName == publish.Artifact.WorkItemName && a.Version == publish.Artifact.Version))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    var published = publishing with
                    {
                        Artifacts = publishing.Artifacts.Append(publish.Artifact).ToArray(),
                        Revision = publishing.Revision + 1,
                    };
                    AppendExecution(published, publish.Event, published.Revision);
                    _executions[published.Id] = published;
                    _idempotency[idemKey] = publish.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, publish.Idempotency, published);

                case RecordRejectionCommit rejection:
                    ExecutionState? state = null;
                    _executions.TryGetValue(rejection.ExecutionId, out var target);
                    if (rejection.ExpectedRevision is { } revision
                        && (target is null || target.Tenant != rejection.Tenant || target.Revision != revision))
                    {
                        return new CommitOutcome(CommitOutcomeKind.Conflict, null, null);
                    }

                    if (rejection.AppendToExecutionIfPresent && target is not null && target.Tenant == rejection.Tenant)
                    {
                        state = target with { Revision = target.Revision + 1 };
                        AppendExecution(state, rejection.Event, state.Revision);
                        _executions[state.Id] = state;
                    }
                    else
                    {
                        AppendTenant(rejection.Tenant, rejection.ExecutionId, rejection.Event);
                    }

                    _idempotency[idemKey] = rejection.Idempotency;
                    return new CommitOutcome(CommitOutcomeKind.Committed, rejection.Idempotency, state);

                default:
                    throw new InvalidOperationException($"Unknown commit request {request.GetType().Name}.");
            }
        }
    }

    private void AppendExecution(ExecutionState state, PendingEvent pending, long sequence)
    {
        if (!_events.TryGetValue(state.Id, out var list))
        {
            list = [];
            _events[state.Id] = list;
        }

        if (list.Count + 1 != sequence)
        {
            throw new InvalidOperationException(
                $"Refusing to write event sequence {sequence} onto a stream of {list.Count}.");
        }

        list.Add(ToEnvelope(state.Tenant, state.Id, sequence, pending));
        if (state.Phase != ExecutionPhase.Running)
            _questionResumes.Remove(state.Id);
    }

    private void AppendTenant(TenantId tenant, ExecutionId executionId, PendingEvent pending)
    {
        if (!_rejections.TryGetValue(tenant, out var list))
        {
            list = [];
            _rejections[tenant] = list;
        }

        list.Add(ToEnvelope(tenant, executionId, list.Count + 1, pending));
    }

    private static EventEnvelope ToEnvelope(TenantId tenant, ExecutionId executionId, long sequence, PendingEvent pending)
    {
        return new EventEnvelope(
            pending.Id,
            pending.Type,
            pending.TypeVersion,
            pending.Subject,
            tenant,
            executionId,
            sequence,
            pending.OccurredAt,
            pending.Actor,
            pending.CorrelationId,
            pending.CausationId,
            pending.PayloadJson);
    }
}
