-- The day totals the API keeps in its state file and flushes here at most every 30 minutes: the soft quota guard's
-- CPU and bytes, and the requests turned away per reason. Neither is per client, so neither has a client_id: they are
-- written only through the security definer functions below, never by pastfix_app directly. A flush sends day totals
-- and the functions keep the greatest of the stored and the new value, so flushing the same totals twice (a crash
-- between the commit and the state file's rewrite) can't double-count. Answer rows are upserted by id for the same
-- reason (UsageStore.FlushAsync, under row-level security, in a transaction set to each row's client).

create table quota_usage (
    day       date   primary key,
    cpu_ms    bigint not null check (cpu_ms >= 0),
    bytes_out bigint not null check (bytes_out >= 0)
);

create table rejected_requests (
    day    date not null,
    reason text not null check (reason ~ '^[a-z][a-z-]*$'),
    count  int  not null check (count >= 0),
    primary key (day, reason)
);

-- No grants and no policies: with row-level security on, even a stray grant would show pastfix_app nothing.
alter table quota_usage       enable row level security;
alter table rejected_requests enable row level security;

-- Positional parameters: the names match the columns, and in SQL functions a column name wins.
create function set_quota_usage(day date, cpu_ms bigint, bytes_out bigint)
returns void
language sql volatile security definer
set search_path = pg_catalog, public, pg_temp
as $$
    insert into public.quota_usage as q (day, cpu_ms, bytes_out) values ($1, $2, $3)
    on conflict (day) do update set cpu_ms = greatest(q.cpu_ms, excluded.cpu_ms),
                                    bytes_out = greatest(q.bytes_out, excluded.bytes_out)
$$;

create function set_rejected_requests(day date, reason text, count int)
returns void
language sql volatile security definer
set search_path = pg_catalog, public, pg_temp
as $$
    insert into public.rejected_requests as r (day, reason, count) values ($1, $2, $3)
    on conflict (day, reason) do update set count = greatest(r.count, excluded.count)
$$;

-- startup_state gains today's quota totals, for seeding when the state file is lost. The return type changes, so it is
-- dropped and created again (and granted again).
drop function startup_state(date);

create function startup_state(today date)
returns table (load_id uuid, schema_version int, cost_usd numeric, cpu_ms bigint, bytes_out bigint)
language sql stable security definer
set search_path = pg_catalog, public, pg_temp
as $$
    select (select d.load_id from public.data_loads d order by d.loaded_at desc limit 1),
           (select max(v.version) from public.schema_version v),
           (select coalesce(sum(u.cost_usd), 0) from public.answer_usage u
            where u.created_at >= (today::timestamp at time zone 'UTC')
              and u.created_at < ((today + 1)::timestamp at time zone 'UTC')),
           coalesce((select q.cpu_ms from public.quota_usage q where q.day = today), 0),
           coalesce((select q.bytes_out from public.quota_usage q where q.day = today), 0)
$$;

revoke execute on function set_quota_usage(date, bigint, bigint) from public;
revoke execute on function set_rejected_requests(date, text, int) from public;
revoke execute on function startup_state(date) from public;
grant execute on function set_quota_usage(date, bigint, bigint) to pastfix_app;
grant execute on function set_rejected_requests(date, text, int) to pastfix_app;
grant execute on function startup_state(date) to pastfix_app;
