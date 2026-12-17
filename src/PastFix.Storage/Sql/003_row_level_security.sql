-- Row-level security, and pastfix_app: the role the API's login (pastfix_api) is a member of. The owner (who runs
-- migrations and load) bypasses RLS, so it is never the API's role. A client's rows are visible to pastfix_app only
-- inside a transaction that ran set_config('pastfix.client_id', <id>, true). The where client_id = ... filters in the
-- code stay: RLS is a second layer.

-- Roles are cluster-wide, so another database (or a concurrent migration) may have created it already.
do $$
begin
    if not exists (select from pg_roles where rolname = 'pastfix_app') then
        create role pastfix_app nologin;
    end if;
exception
    when duplicate_object or unique_violation then null;
end
$$;

-- One row per load, written by DataLoader in the load's transaction. Read through startup_state() only.
create table data_loads (
    load_id     uuid        primary key,
    loaded_at   timestamptz not null default now(),
    data_sha256 char(64)    not null
);

-- Grants: read the knowledge tables, write usage rows, nothing else (no delete, no truncate).
grant usage on schema public to pastfix_app;
grant select on clients, runbooks, runbook_sections, tickets, embedding_sets, embeddings to pastfix_app;
grant select, insert, update on answer_usage to pastfix_app;

-- Enabled, not forced: the owner loads every client.
alter table clients          enable row level security;
alter table runbooks         enable row level security;
alter table runbook_sections enable row level security;
alter table tickets          enable row level security;
alter table embedding_sets   enable row level security;
alter table embeddings       enable row level security;
alter table answer_usage     enable row level security;

-- The one stated exception: the client directory (ID, name, description), which GET /api/clients serves to anyone.
create policy clients_directory on clients for select to pastfix_app using (true);

create policy runbooks_client on runbooks for select to pastfix_app
    using (client_id = current_setting('pastfix.client_id', true));
create policy runbook_sections_client on runbook_sections for select to pastfix_app
    using (client_id = current_setting('pastfix.client_id', true));
create policy tickets_client on tickets for select to pastfix_app
    using (client_id = current_setting('pastfix.client_id', true));
create policy embedding_sets_client on embedding_sets for select to pastfix_app
    using (client_id = current_setting('pastfix.client_id', true));
create policy embeddings_client on embeddings for select to pastfix_app
    using (client_id = current_setting('pastfix.client_id', true));

create policy answer_usage_select on answer_usage for select to pastfix_app
    using (client_id = current_setting('pastfix.client_id', true));
create policy answer_usage_insert on answer_usage for insert to pastfix_app
    with check (client_id = current_setting('pastfix.client_id', true));
create policy answer_usage_update on answer_usage for update to pastfix_app
    using (client_id = current_setting('pastfix.client_id', true))
    with check (client_id = current_setting('pastfix.client_id', true));

-- Security definer functions: the only way pastfix_app sees usage across clients. Counts and sums only, never text.
-- They run as the owner, so pg_temp is searched last and every table is schema-qualified: a caller's temp table
-- can't stand in for a real one.

-- Known cost of rows created since `since`, plus `reserve_per_running` for each of them still 'started' (the cap).
create function usage_cost_since(since timestamptz, reserve_per_running numeric)
returns numeric
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select coalesce(sum(cost_usd), 0) + reserve_per_running * count(*) filter (where status = 'started')
    from public.answer_usage
    where created_at >= since
$$;

-- The startup sweep: rows still 'started' from before `older_than` belong to a process that died.
create function cancel_abandoned_answers(older_than timestamptz, now timestamptz)
returns int
language sql volatile security definer
set search_path = pg_catalog, public, pg_temp
as $$
    with swept as (
        update public.answer_usage set status = 'cancelled', completed_at = now, error_code = 'abandoned'
        where status = 'started' and created_at < older_than
        returning 1
    )
    select count(*)::int from swept
$$;

-- Per UTC day (from_day to to_day, both included), client and search mode: counts, sums and percentiles.
create function usage_report(from_day date, to_day date)
returns table (
    day               date,
    client_id         text,
    search_mode       text,
    answers           bigint,
    answered          bigint,
    refused           bigint,
    failed            bigint,
    cancelled         bigint,
    abandoned         bigint,
    running           bigint,
    cost_usd          numeric,
    input_tokens      bigint,
    output_tokens     bigint,
    first_token_p50   double precision,
    first_token_p95   double precision,
    total_p50         double precision,
    total_p95         double precision
)
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select (u.created_at at time zone 'UTC')::date,
           u.client_id,
           u.search_mode,
           count(*),
           count(*) filter (where u.status = 'completed' and not u.refused),
           count(*) filter (where u.refused),
           count(*) filter (where u.status = 'failed'),
           count(*) filter (where u.status = 'cancelled' and u.error_code is distinct from 'abandoned'),
           count(*) filter (where u.error_code = 'abandoned'),
           count(*) filter (where u.status = 'started'),
           coalesce(sum(u.cost_usd), 0),
           sum(u.input_tokens),
           sum(u.output_tokens),
           percentile_cont(0.5) within group (order by u.first_token_ms) filter (where u.status = 'completed'),
           percentile_cont(0.95) within group (order by u.first_token_ms) filter (where u.status = 'completed'),
           percentile_cont(0.5) within group (order by u.total_ms) filter (where u.status = 'completed'),
           percentile_cont(0.95) within group (order by u.total_ms) filter (where u.status = 'completed')
    from public.answer_usage u
    where u.created_at >= (from_day::timestamp at time zone 'UTC')
      and u.created_at < ((to_day + 1)::timestamp at time zone 'UTC')
    group by 1, 2, 3
    order by 1, 2, 3
$$;

-- What the API needs when it has no usable state file: the newest load, the schema version and today's (UTC) model
-- cost. Migration 004 adds the quota counters.
create function startup_state(today date)
returns table (load_id uuid, schema_version int, cost_usd numeric)
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select (select d.load_id from public.data_loads d order by d.loaded_at desc limit 1),
           (select max(v.version) from public.schema_version v),
           (select coalesce(sum(u.cost_usd), 0) from public.answer_usage u
            where u.created_at >= (today::timestamp at time zone 'UTC')
              and u.created_at < ((today + 1)::timestamp at time zone 'UTC'))
$$;

revoke execute on function usage_cost_since(timestamptz, numeric) from public;
revoke execute on function cancel_abandoned_answers(timestamptz, timestamptz) from public;
revoke execute on function usage_report(date, date) from public;
revoke execute on function startup_state(date) from public;
grant execute on function usage_cost_since(timestamptz, numeric) to pastfix_app;
grant execute on function cancel_abandoned_answers(timestamptz, timestamptz) to pastfix_app;
grant execute on function usage_report(date, date) to pastfix_app;
grant execute on function startup_state(date) to pastfix_app;
