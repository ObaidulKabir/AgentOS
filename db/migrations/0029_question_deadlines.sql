-- Keep the original start key private. The start event already has the rest of the opening command.
-- A newer answer or timeout supersedes any queued delivery; acknowledgement is conditional on revision.
alter table kernel.execution
    add column start_idempotency_key text,
    add column question_resume_revision bigint;

create index execution_question_resume on kernel.execution (tenant, application_name, execution_id)
    where phase = 'Running' and question_resume_revision is not null and start_idempotency_key is not null;

-- Questions already waiting when the host upgrades get the default deadline from the original ask.
insert into kernel.timer (execution_id, ordinal, name, purpose, due_at, status)
select q.execution_id,
       (select count(*) from kernel.timer t where t.execution_id = q.execution_id)
           + row_number() over (partition by q.execution_id order by q.asked_revision),
       'question-expiry:' || q.question_id,
       'question-expiry',
       asked.occurred_at + interval '1 hour',
       'Set'
from kernel.question q
join kernel.execution e on e.execution_id = q.execution_id
join kernel.execution_event asked on asked.execution_id = q.execution_id and asked.sequence = q.asked_revision
where e.phase = 'Running' and q.answer is null;
