-- usage_report (003) with one more column at the end: ids_removed, the sum of other clients' ticket IDs the answer
-- guard removed from answer prose (006). A count only. Same hardening as 003 and 005: security definer, a fixed
-- search_path, schema-qualified tables, execute for pastfix_app only. A function's result columns can't be changed in
-- place, so it is dropped and created again (and granted again).
drop function usage_report(date, date);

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
    total_p95         double precision,
    ids_removed       bigint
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
           percentile_cont(0.95) within group (order by u.total_ms) filter (where u.status = 'completed'),
           coalesce(sum(u.ids_removed), 0)
    from public.answer_usage u
    where u.created_at >= (from_day::timestamp at time zone 'UTC')
      and u.created_at < ((to_day + 1)::timestamp at time zone 'UTC')
    group by 1, 2, 3
    order by 1, 2, 3
$$;

revoke execute on function usage_report(date, date) from public;
grant execute on function usage_report(date, date) to pastfix_app;
