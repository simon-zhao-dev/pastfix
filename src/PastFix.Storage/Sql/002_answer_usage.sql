create table answer_usage (
    id                 uuid        primary key,              -- the answerId sent in the sources event
    client_id          text        not null check (client_id ~ '^[a-z0-9][a-z0-9-]*$'),
    created_at         timestamptz not null,
    completed_at       timestamptz,
    status             text        not null check (status in ('started', 'completed', 'cancelled', 'failed')),
    search_mode        text        not null check (search_mode in ('keyword', 'hybrid')),
    chat_model         text        not null,                 -- e.g. mistralai/mistral-small-3.2-24b-instruct
    provider           text,                                 -- as OpenRouter reports it
    generation_id      text,                                 -- OpenRouter's id, to reconcile cost later
    sources_sent       int         not null,
    model_called       boolean     not null,                 -- false for "no sources" refusals
    input_tokens       int,
    output_tokens      int,
    cost_usd           numeric(12, 8),
    cost_source        text        check (cost_source in ('openrouter', 'estimate')),
    refused            boolean,
    truncated          boolean,
    citations_valid    int,
    citations_dropped  int,
    first_token_ms     int,
    total_ms           int,
    error_code         text
);
create index answer_usage_client_time on answer_usage (client_id, created_at);
create index answer_usage_time on answer_usage (created_at);
