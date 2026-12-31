-- Attribute spend to the caller that recorded the intent, not the current assignee
-- or the actor who later recorded the model's response.
alter table kernel.model_call add column if not exists requested_by text;

-- Existing intents already record their caller in the event stream. If an old call
-- has no matching event or the same key was used by different callers, leave it unknown.
with intents as (
    select execution_id, payload_json::jsonb ->> 'workItemName' as work_item_name,
           payload_json::jsonb ->> 'idempotencyKey' as idempotency_key, min(actor_id) as actor_id
    from kernel.execution_event
    where type = 'ModelCall.IntentRecorded'
    group by 1, 2, 3
    having count(distinct actor_id) = 1
)
update kernel.model_call as call
set requested_by = intent.actor_id
from intents as intent
where call.requested_by is null
  and call.execution_id = intent.execution_id
  and call.work_item_name = intent.work_item_name
  and call.idempotency_key = intent.idempotency_key;
