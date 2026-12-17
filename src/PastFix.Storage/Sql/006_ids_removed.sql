-- How many of other clients' ticket IDs the answer guard (ForeignIdGuard, M3) removed from an answer's prose. A count
-- only, like citations_dropped: never the IDs or the text. Null for rows written before this migration. The table's
-- grants to pastfix_app (003) and its row-level security policies cover the new column; nothing else changes.
alter table answer_usage add column ids_removed int check (ids_removed >= 0);
