-- What the admin page reads that pastfix_app can't read directly: quota_usage and rejected_requests have no grants,
-- and percentiles over a whole day (every client and mode together) can't be built from usage_report's groups. Same
-- pattern as 003 and 004: security definer, a fixed search_path, schema-qualified tables, execute for pastfix_app only.
-- Counts, sums and sizes only: no text, no client's content.

-- Per UTC day (from_day to to_day, both included): CPU milliseconds and bytes sent, as the API flushed them.
create function quota_report(from_day date, to_day date)
returns table (day date, cpu_ms bigint, bytes_out bigint)
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select q.day, q.cpu_ms, q.bytes_out
    from public.quota_usage q
    where q.day >= from_day and q.day <= to_day
    order by q.day
$$;

-- Per UTC day and reason: requests turned away.
create function rejection_report(from_day date, to_day date)
returns table (day date, reason text, count int)
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select r.day, r.reason, r.count
    from public.rejected_requests r
    where r.day >= from_day and r.day <= to_day
    order by r.day, r.reason
$$;

-- Per UTC day, over completed answers of every client and mode.
create function time_report(from_day date, to_day date)
returns table (
    day             date,
    first_token_p50 double precision,
    first_token_p95 double precision,
    total_p50       double precision,
    total_p95       double precision
)
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select (u.created_at at time zone 'UTC')::date,
           percentile_cont(0.5) within group (order by u.first_token_ms),
           percentile_cont(0.95) within group (order by u.first_token_ms),
           percentile_cont(0.5) within group (order by u.total_ms),
           percentile_cont(0.95) within group (order by u.total_ms)
    from public.answer_usage u
    where u.status = 'completed'
      and u.created_at >= (from_day::timestamp at time zone 'UTC')
      and u.created_at < ((to_day + 1)::timestamp at time zone 'UTC')
    group by 1
    order by 1
$$;

-- The database's size in bytes (Neon Free holds 0.5 GB).
create function database_size()
returns bigint
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select pg_catalog.pg_database_size(pg_catalog.current_database())
$$;

revoke execute on function quota_report(date, date) from public;
revoke execute on function rejection_report(date, date) from public;
revoke execute on function time_report(date, date) from public;
revoke execute on function database_size() from public;
grant execute on function quota_report(date, date) to pastfix_app;
grant execute on function rejection_report(date, date) to pastfix_app;
grant execute on function time_report(date, date) to pastfix_app;
grant execute on function database_size() to pastfix_app;
