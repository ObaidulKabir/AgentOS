-- ADR-0056: record the question and its first answer with the execution journal.
create table if not exists kernel.question (
    execution_id text not null references kernel.execution (execution_id),
    question_id text not null,
    asked_revision bigint not null,
    work_item_name text not null,
    call_key text not null,
    asker text not null,
    question_text text not null,
    choices text[] not null,
    answer_role text not null,
    answer text,
    answerer text,
    primary key (execution_id, question_id),
    unique (execution_id, work_item_name, call_key),
    check ((answer is null) = (answerer is null))
);
