-- PastFix schema, version 1. Every table is keyed by client first, and child rows use composite foreign keys,
-- so a row can never point at another client's data. Every query filters on client_id.

create extension if not exists vector;

create table clients (
    id          text primary key check (id ~ '^[a-z0-9][a-z0-9-]*$'),
    name        text not null,
    description text,
    position    int  not null unique              -- order in clients.json
);

create table runbooks (
    client_id     text   not null references clients (id) on delete cascade,
    id            text   not null,
    title         text   not null,
    tags          text[] not null,
    updated       text,
    relative_path text   not null,
    position      int    not null,                -- file order (ordinal by file name)
    primary key (client_id, id),
    unique (client_id, position)
);

create table runbook_sections (
    client_id  text not null,
    runbook_id text not null,
    position   int  not null,                     -- order in the file; slugs are not unique, so not the key
    heading    text not null,
    slug       text not null,
    body       text not null,
    primary key (client_id, runbook_id, position),
    foreign key (client_id, runbook_id) references runbooks (client_id, id) on delete cascade
);

create table tickets (
    client_id   text not null references clients (id) on delete cascade,
    ticket_id   text not null,
    position    int  not null,                    -- CSV row order
    opened      text not null,                    -- kept as text so it round-trips exactly
    title       text not null,
    description text not null,
    resolution  text not null,
    category    text not null,
    primary key (client_id, ticket_id),
    unique (client_id, position)
);
create unique index tickets_client_lower_id on tickets (client_id, lower(ticket_id));

create table embedding_sets (                     -- one cache header per client and model
    client_id  text not null references clients (id) on delete cascade,
    model      text not null,
    digest     text,
    dimensions int  not null,
    prefix     text not null,
    primary key (client_id, model)
);

create table embeddings (
    client_id text     not null,
    model     text     not null,
    text_hash char(64) not null,                  -- SHA-256 of EmbeddingItem.Text, as in the files
    item_id   text     not null,                  -- for messages and tie-breaks only
    embedding vector   not null,                  -- no fixed size: each model has its own
    primary key (client_id, model, text_hash),
    foreign key (client_id, model) references embedding_sets (client_id, model) on delete cascade
);
