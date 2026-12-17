-- Local development only. Runs once, when the database volume is created, as the owner (POSTGRES_USER).
-- The API connects as this login, so row-level security applies to it. The owner (pastfix) bypasses RLS and is
-- used only to migrate and load. The group role pastfix_app is created by migration 003 later, and the load
-- (`load --app-login pastfix_api`, or Database:LoadDataFolderOnStartup) grants it to this login.
create role pastfix_api login password 'pastfix-api-local-only';
