# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

PastFix: a full-stack AI web app for MSP technicians. Pick a client, ask a question, get answers with citations from
that client's runbooks and past tickets. It started from a copy of the core library of
[msp-runbook-mcp](https://github.com/simon-zhao-dev/msp-runbook-mcp); that repo is **not** to be changed from here.
Roadmap (README): milestone 1 backend (Postgres + pgvector, OpenRouter embeddings), milestone 2 assistant + Angular
app, milestone 3 public keyword-only demo on free tiers (App Service F1, Neon Free, Static Web Apps Free), with
row-level security, visitor limits, a daily cap, Turnstile and an Entra-protected admin page.

## Layout

- `src/PastFix.Core`: search core copied from msp-runbook-mcp (BM25, hybrid search with RRF, embedding cache,
  client guard). **No NuGet dependencies**; keep it that way.
- `src/PastFix.Api`: ASP.NET Core minimal API (.NET 10). Endpoints in `Endpoints.cs`; core exceptions are mapped to
  problem responses in `ErrorMapping.cs`. The M3 parts: `UsageLedger.cs` (the `IAnswerUsageRecorder`; usage, today's
  spend and counters in memory and the state file, `UsageFlusher` writes batches to Postgres), `StateFile.cs` (state
  file and `StateDirectory`, `State:Path`), `DailyCap.cs` (the $0.25 cap, `AnswerPauses`), `DatabaseActivity.cs` (when
  Neon was last touched, the unprivileged-login check), `QuotaGuard.cs`/`QuotaMeter.cs` (soft F1 quota guard),
  `RateLimits.cs`/`VisitorKey.cs` (per-visitor limits), `Turnstile.cs`, `AdminEndpoints.cs`/`AdminOptions.cs` (Entra),
  `HostingSetup.cs`/`SecurityHeaders.cs` (forwarded headers, CORS, request limits, headers).
- `src/PastFix.Embeddings`: OpenRouter behind `IEmbeddingGenerator`, and the `embed` logic (`EmbeddingRefresher`,
  `EmbedCommand`).
- `src/PastFix.Storage`: Postgres + pgvector with Npgsql and Dapper. `Sql/NNN_*.sql` migrations (001 to 007, embedded,
  run by `SchemaMigrator`: schema, `answer_usage`, row-level security and `pastfix_app`, the quota and rejection
  counters, the admin reports, `ids_removed`), `DataLoader` (data folder to database, one transaction),
  `KnowledgeStore` (database to `ClientData`, in file order), `KnowledgeSnapshot` (the file startup reads instead of
  the database), `UsageStore` (flush of usage, quota and rejections) and `Database` (data sources; `Database:Pooler`).
- `src/PastFix.Assistant`: the answer feature. `AnswerService` (prepare, then stream), `AnswerPrompt`,
  `ChatGateway` (one call to the chat model, with the timeouts), `OpenRouterChatClient` (OpenRouter behind
  `IChatClient`), `CitationFilter`, `ForeignIdGuard` (M3, after the filter), `AnswerEvent` (the SSE events), `ChatModels` and
  `AnswerSettings` (the pinned values), `IAnswerUsageRecorder`. `Evaluation/` holds the answer evaluation (`AnswerEvalCommand`, `AnswerEvalRunner`,
  `AnswerMetrics`, `Preregistration`). The usage recorder is `UsageLedger` in the API project.
- `src/PastFix.Cli`: the `embed`, `load` and `eval-answers` commands; it only parses arguments and reads settings.
- `tests/PastFix.Core.Tests`: the copied core tests, including both golden-question sets. No Docker needed.
- `tests/PastFix.Storage.Tests`: parity, isolation and pgvector-ranking tests against real Postgres (Testcontainers;
  needs Docker).
- `tests/PastFix.TestSupport`: shared helpers (`TestData`, `QuestionFiles`, `KeywordRankings`, fake embedders,
  `TempDataFolder`, `PostgresDatabase`).
- `tests/PastFix.Api.Tests`: endpoint tests and `ApiParityTests` (the API must rank exactly like the library), the
  answer endpoint tests, and `OpenApiContractTests` (the committed `web/openapi/pastfix-api.json`).
- `tests/PastFix.Assistant.Tests`: prompt, citation filter, gateway, metrics and pre-registration tests, the
  committed evaluation run (`answer-runs/`, `AnswerResultsTests`) and its question sets (`questions/`). No Docker.
- `tests/PastFix.E2EHost`: the real API on Kestrel (port 5181) with a Testcontainers Postgres and a scripted chat
  model, started by Playwright (`web/playwright.config.ts`). Needs Docker.
- `data/`: synthetic demo data for 5 fictional clients. Stored vectors are kept per model, in
  `data/clients/<id>/embeddings/<slug>.jsonl` and `tests/PastFix.Core.Tests/embeddings/<slug>/` (paths come from
  `EmbeddingPaths`). The `nomic-embed-text-v1.5` set was made with Ollama in msp-runbook-mcp and is kept as a reference.
- `web/`: Angular 22 app (standalone components, signals, Vitest): `src/app/api` (generated types and the
  answer-stream client), `pages`, `components`, `state`; `e2e/answer.spec.ts` is the one Playwright test;
  `openapi/pastfix-api.json` is the API contract; `proxy.conf.json` sends `/api` to `:5180`.
- `infra/`: Bicep for the free Azure resources (`main.bicep`, `resources.bicep`, `modules/`: App Service F1 and its
  settings, Static Web App, deploy identity, $1 budget) and `scripts/`: `check-free-tiers.sh`, `preprovision.sh`
  (azd hook), `entra-admin-apps.sh`, `write-web-config.sh` (`config.json` and the SWA headers), `smoke-azure.sh`,
  `measure-cold-start.sh`, `cost-report.sh`. `azure.yaml` is the azd project.
- `.github/workflows/`: `ci.yml` (jobs `build-and-test`, `web`, `infra`, `e2e`, and `deploy`), `load.yml` (manual
  migrate and load of Neon, environment `database`), `keepalive.yml` (weekly `GET /api/clients`).
- `docker-compose.yml`: local Postgres + pgvector (milestone 1). The owner is `pastfix`; `docker/initdb/01-app-login.sql`
  creates the API's login `pastfix_api` (runs on an empty volume only: `docker compose down -v && up -d` after pulling it).

## Commands

```bash
dotnet build
dotnet test
dotnet test --logger "console;verbosity=detailed"   # golden-question scores
dotnet test --filter "FullyQualifiedName~GoldenQuestionTests"   # one class (or ~ClassName.MethodName)
dotnet test tests/PastFix.Api.Tests                  # one project
dotnet run --project src/PastFix.Api                 # http://localhost:5180; needs docker compose up -d
docker compose up -d                                  # local Postgres + pgvector
dotnet run --project src/PastFix.Cli -- embed --model <slug> --dry-run   # what would be embedded; no key
dotnet run --project src/PastFix.Cli -- load      # as the owner: migrate, replace the database with data/ (all models); --app-login <name> grants pastfix_app
dotnet run --project src/PastFix.Cli -- eval-answers --dry-run   # sources, prompt size, estimated cost; no key
dotnet run --project src/PastFix.Cli -- eval-answers --check     # one real call with the pinned routing; needs the key
UPDATE_OPENAPI=1 dotnet test --filter OpenApiContractTests       # rewrite web/openapi/pastfix-api.json; review the diff
cd web && npm install && npm start    # http://localhost:4200, proxies /api to the API (npm run generate:api runs first)
cd web && npm test -- --no-watch      # Vitest; also: npm run lint, npm run build
cd web && npm run e2e                 # Playwright; starts the E2E host and the dev server itself; needs Docker
cd web && npm run test:csp            # production build with the SWA headers: no CSP violation (needs Chromium)
shellcheck infra/scripts/*.sh         # what the CI `infra` job runs, after `az bicep build --file infra/main.bicep`
bash infra/scripts/check-free-tiers.sh <resource group>   # fails if any resource isn't free; needs az login
azd provision && azd deploy           # or `azd up`; by hand, from main; CI never provisions (see README, Deploy your own copy)
dotnet run --project src/PastFix.Cli -- load --ConnectionString "<owner, direct endpoint>" --app-login pastfix_api   # Neon
```

`embed` without `--dry-run` sends text to OpenRouter and needs `OpenRouter:ApiKey` in user-secrets (shared with the
API). It writes `data/clients/<id>/embeddings/<slug>.jsonl` and
`tests/PastFix.Core.Tests/embeddings/<slug>/*.embeddings.jsonl`, reusing every vector whose text is unchanged.

CI (`.github/workflows/ci.yml`) runs restore, a Release build, and `dotnet test` with detailed logging. It has no
secrets, in four jobs: `build-and-test` (full history, because one test checks git ancestry), `web` (lint, test,
build), `infra` (Bicep build and lint with no warnings, ShellCheck on `infra/scripts`) and `e2e` (Playwright, then
`npm run test:csp`). A fifth, `deploy`, runs only on a push to `main` with the repository variable `DEPLOY_ENABLED=true`,
in the `production` environment: Azure login (OIDC), `check-free-tiers.sh`, zip deploy of the API, `PASTFIX_DEPLOYED_SHA`,
the web app with `write-web-config.sh`, and `smoke-azure.sh`; it warns when the migrations or `data/` changed (a load
is pending). `load.yml` (manual, environment `database`) migrates and loads Neon and sets `PASTFIX_LOAD_ID` and
`PASTFIX_SCHEMA_VERSION`, which restarts the app; `keepalive.yml` calls the API weekly.

`eval-answers --preregistration <commit>` is the real evaluation run (161 model calls). It needs the key and the full
40-character freeze hash, and refuses unless the working tree is clean (no untracked files, no stray ignored files in
the frozen paths), the commit is an ancestor of HEAD and on a pushed remote-tracking branch, and no frozen file
changed since it. It is not to be run again for the committed model (see the rules).

## Architecture

- **Startup:** `KnowledgeBaseStartup` builds one `KnowledgeBase` from Postgres (`KnowledgeStore` → `Build`) before the
  first request, in the mode set by `Search:Mode` (`SearchOptions`); any setting, database or data problem stops
  startup. On the demo it reads the state file and, when `PASTFIX_LOAD_ID` (set by the load workflow) names a snapshot
  under `State:Path` (`/home/pastfix`) that checks out, builds from that and **doesn't touch the database** (only the
  first start after a load reads Neon, under row-level security, and writes a new snapshot; it also touches it once a
  week). A `PASTFIX_SCHEMA_VERSION` behind the build's last migration starts degraded: search works, answers are
  `update-pending`. The login must not be a superuser or bypass RLS (`PrivilegedLoginException`, also checked on a
  snapshot start when the login changed; `Database:AllowPrivilegedLogin` is only for tests that serve as the owner). `Database:Pooler`
  makes the data source safe for Neon's PgBouncer (transaction mode); the owner string for `load` must be the direct
  endpoint. Hybrid mode reads only `OpenRouter:EmbeddingModel`'s vectors and needs `OpenRouter:ApiKey`; the real
  `IQueryEmbedder` is registered in `AddKnowledgeBase` and replaced in tests. With
  `Database:LoadDataFolderOnStartup` it first migrates and loads `data/`, as `load` does, through
  `ConnectionStrings:PastFixOwner` (missing is a startup error) and then grants `pastfix_app` to the login of `ConnectionStrings:PastFix`. The Development settings
  (that flag and the local connection string) are in `Properties/launchSettings.json`, because
  `appsettings.Development.json` is gitignored.
- **Request flow:** the `KnowledgeBase` singleton →
  `Endpoints.cs` routes under `/api/clients/{clientId}` call `KnowledgeBase` methods → each method calls
  `GetClient` (the client guard) first and gets back a `ClientPartition` → core exceptions turn into RFC 7807
  responses in `ErrorMapping`: `ClientAccessException` → 400, `ItemNotFoundException` → 404,
  `SearchUnavailableException` → 503.
- **Partitioning:** `KnowledgeBase.Build` takes `ClientData` (from files via `DataFiles`, or from Postgres via
  `KnowledgeStore`). `KnowledgeBase.Load` reads `data/clients.json`. Then, for each client, it builds a separate
  `ClientPartition` from `data/clients/<id>/` (`runbooks/*.md`, `tickets.csv`, and in hybrid mode one model's vectors), with its own
  indexes. No index is shared between clients.
- **Search modes:** `ISearchIndex<T>` is either `Bm25Index` (keyword) or `HybridIndex` (BM25 + vectors fused with
  `ReciprocalRankFusion`; `EmbeddingsOnly` turns the BM25 half off for comparisons). Hybrid mode is loaded with a
  `MeasuredModel` (its slug names the files) and requires every client's vectors to match the model and the current
  content; otherwise `EmbeddingCache` fails at load.
- **Indexed text:** in `ClientPartition.Create`, titles, tags and headings are repeated on purpose to weight them more
  heavily. Changing that text, `Tokenizer` or `Bm25Index` changes keyword rankings (see the rules below).
- **Data folder:** `DataFolder.Resolve` uses the `DataPath` setting, or else walks up from the current or base
  directory to the nearest `data/clients.json`. That is how tests and `dotnet run` find the data from a clone.
- **Answer flow:** `POST /api/clients/{clientId}/answers` (`AnswerEndpoints.cs`; body `question`, optional `mode`),
  in this order: 1 validate the body → 2 answers off (no chat key; the public detail names no setting) or paused (`update-pending`,
  `database-paused`, `state-unwritable`) → 3
  client guard (`GetClient`) and the mode's knowledge base → 4 `QuotaGuard` (80% of F1's CPU or bytes: 503
  `daily-quota`) → 5 Turnstile (`X-Turnstile-Token`; missing or failed 403 `challenge`, no outbound call without a
  token; Cloudflare unreachable 503 `challenge-unavailable`) → 6 the visitor's hourly allowance (429) → 7 a free answer
  slot (429 `busy`, refunds the allowance) → 8 the daily cap `TryReserve` (503 `daily-cap`, refunds) → 9
  `AnswerService.PrepareAsync`: `RetrieveAsync` (4 runbook sections + 4 tickets + at most 2 tickets named by ID, this
  client only), then the usage start, **held in memory by `UsageLedger`: no `started` row is written to the database**
  → `AnswerPrompt` → `ChatGateway` (streams the model) → `CitationFilter` (drops citations to anything not sent,
  counted; removes `[NO_ANSWER]`) → `ForeignIdGuard` on the text that passes (another client's ticket ID in prose,
  recognised by that client's prefix, becomes "(ID removed)", counted) → SSE events `sources`, `delta`, `citation`,
  `usage`, then exactly one `done` (with `droppedCitations` and `removedIds`) or `error`. The finished answer's row and
  cost go into the state file **before `done` is sent**, and to Postgres at once only if Neon was touched in the last 4
  minutes, else at the next flush: checked every minute and once in the background after a start (`UsageFlusher`;
  startup never waits for it), it runs once the oldest unflushed item is 30 minutes old and the last flush or attempt
  (`lastFlush` in the state file, saved even when the attempt fails) was 30 minutes ago (at most 48 wakes a day).
  Every response adds to the quota counters, and App Service's health check pings `/api/health` every minute (which
  usually, not always, keeps F1 loaded), so **quota totals alone wait 12 hours** (`UsageLedger.QuotaOnlyFlushAfter`); usage rows and
  rejections keep the 30 minutes, so a visit that asks a question tends to cost one Neon wake. If the state file can't be written, the answer
  still ends with `done` and answers pause (`state-unwritable`) until a write works. A rejection after the
  allowance, or a failure before the stream, gives the allowance back. If the response ends before the stream runs, the
  endpoint finishes the usage as cancelled. Everything that can be a problem response (400, 403, 429, 503) happens
  before the stream starts. No chat key: the API starts, answers return 503 and `/api/health` has `answers: false`.
- **Health:** `GET /api/health` (memory only, never the database): `status`, `clients`, `searchMode`, `embeddingModel`,
  `searchModes`, `answers`, `pausedUntil`, `pauseReason` (`daily-cap`, `daily-quota`, `update-pending`,
  `database-paused`, `state-unwritable`; the web app shows a generic pause for an unknown one) and `challenge`
  (Turnstile is on). Search and lookups also stop with 503 `daily-quota` while the
  `QuotaGuard` acts; health doesn't.
- **Usage and limits:** `UsageLedger` holds today's spend (the $0.25 cap, plus $0.0005 reserved per running answer), the
  quota totals (CPU ms and bytes sent, counted by `QuotaMeter`/`QuotaCounting`), the rejection counts (every day not
  flushed yet, so a restart after midnight keeps yesterday's) and unflushed rows, writes them to `state.json` (with
  `.prev`, SHA-256 checked; also `lastFlush`, `unflushedSince` and today's `neonWakes`) and flushes batches through
  `UsageStore` (day totals are idempotent). Visitors are keyed by an in-memory HMAC of the address (`VisitorKey`);
  `Limits:*` sets the per-visitor and quota numbers (all must be positive, or startup stops). Admin:
  `Admin:TenantId`/`ApiClientId`/`ObjectId` turn on `GET /api/admin/usage` (Entra bearer token, role `PastFix.Admin`;
  Neon wakes per UTC day, across restarts); `Admin:StreamTest=true` also maps `GET /api/admin/stream-test` (SSE
  comments, no model call; task 16 only). Unset, `/api/admin/*` is a 404.
- **Database errors:** `DatabaseActivity.IsUnreachable` decides what startup survives: no answer from the server, or
  SQLSTATE class 08, class 53, 57P01-57P03 and XX000 (Neon's compute quota or disabled endpoint) mean "serve search
  from the newest snapshot, answers `database-paused`" and are not counted as a touch or wake; a missing database,
  auth, schema or privilege error stops startup. With `Database:Pooler`, the app's string gets `SSL Mode=VerifyFull` and
  `Channel Binding=Require` (`Database.RequireVerifiedTls`); Npgsql doesn't accept `postgresql://` URIs.
- **Ticket IDs** (e.g. `DC-1042`) are not in the searched text; they go through `GetTicket`, an exact lookup.

## Tests

- Hybrid tests run offline. `CachedQueryEmbedder` returns stored vectors in `embeddings/<slug>/`,
  and any query without a stored vector throws. A new golden question used in hybrid mode needs a vector.
- `GoldenQuestionTests` checks minimum hit@3 thresholds (0.85 and 0.75) and also pins **exact** hit counts per
  method. Those counts are the msp-runbook-mcp baseline. If one changes, the change is to the ranking, not something
  to quietly update.
- `ModelResultsTests` pins each OpenRouter model's embeddings-only and hybrid results (measured once, Dec 13, 2026),
  checks the hybrid gates, and checks that `OpenRouter:EmbeddingModel` in the API's appsettings is what
  `DefaultModelRule` picks from those numbers.
- `CommittedEmbeddingsTests` checks every model in its `Committed` list: vectors match the data and questions, and
  share one digest per model. A new model's files and its entry in `Committed` go in the same commit.
- Storage tests get a fresh, migrated database per test class from `PostgresDatabase` (one container per run, image
  pinned to the one in `docker-compose.yml`; a test checks they match). `StoreParityTests` proves Postgres-loaded
  rankings equal the file library and the keyword snapshot.
- The API tests start the app in memory through `ApiFactory` (`WebApplicationFactory<Program>`), against its own
  Postgres database loaded from `data/`, so they need Docker. They run as environment "Testing", so user-secrets (and
  the real OpenRouter key) are never loaded; `Tests_never_see_the_real_OpenRouter_key` checks it.
  `ApiFactory.Hybrid()` uses stored question vectors. `ApiParityTests` and `ApiGoldenQuestionTests` cover both modes;
  question files are read from the repo through `QuestionFiles.Folder`.
- The answer tests never call a real chat model: `ScriptedChatClient` (in `PastFix.TestSupport`) replaces `IChatClient`
  in `ApiFactory`, the E2E host and the Assistant tests, and the API runs as "Testing". A fake `HttpMessageHandler`
  covers `OpenRouterChatClient`. `AnswerIsolationTests` covers answer isolation.
  `AnswerInjectionTests` (API tests) plants tickets and checks how injected text reaches the prompt and the citations.
  `InjectionCaseTests` (Assistant tests) checks the three evaluation injection cases are well formed and retrieve their
  planted ticket.
- `AnswerPreregistrationTests` pins the answer settings, the prompt (by SHA-256), the metrics and the gates.
  `AnswerResultsTests` regenerates the published tables from the committed `answer-runs/.../results.jsonl` and checks
  them, and checks the freeze commit is in the history (`Preregistration_commit_is_in_this_history`). Offline.
- M3 tests: `RowLevelSecurityTests` and `RlsAssertions` (what `pastfix_api` can and can't read or write; Storage tests),
  `PgBouncerTests` (RLS and the knowledge read through a real PgBouncer in transaction mode), `KnowledgeSnapshotTests`,
  `UsageStoreTests`; in the API tests `QuotaGuardTests`, `RateLimitTests`, `TurnstileTests` (a fake `HttpMessageHandler`,
  never Cloudflare), `StateFileTests`, `UsageLedgerTests`, `QuietDatabaseTests`, `LoggingTests`, `HostingTests`,
  `AdminEndpointTests` (tokens from `TestTokens`, no Entra), with `DemoApiFactory` for the demo's settings; in the
  Assistant tests `ForeignIdGuardTests` and `ForeignIdGuardResultsTests` (the post-hoc result on the 161 stored answers).
- The `web` tests are Vitest unit tests (including the SSE parser); `npm run e2e` is one Playwright flow, and
  `npm run test:csp` (`playwright.csp.config.ts`) loads the production build with the generated Static Web Apps
  headers and fails on any CSP violation.
- Run `dotnet test` with Docker running: the storage and API tests start Postgres containers. The E2E host (`tests/PastFix.E2EHost`) has no tests of its own; Playwright starts it, and it starts a Testcontainers Postgres.

## Rules

- **Client isolation is the core invariant.** Every query is scoped to one client and passes the client guard
  (`KnowledgeBase.GetClient`) first. In the database, every row carries a client ID and every query filters on it.
  Extend the isolation tests whenever a new data path is added.
  Row-level security is on (migration 003): `pastfix_api` is a member of `pastfix_app`, and a client's rows are visible
  only in a transaction that ran `set_config('pastfix.client_id', <id>, true)`. **A new table that holds client rows
  gets RLS, a policy for `pastfix_app` and a case in `RowLevelSecurityTests` in the same migration.** Data that is not
  per client, or that crosses clients (quota and rejection totals, admin reports, startup state), has no grants and is
  read or written **only through `security definer` functions** (fixed `search_path` ending in `pg_temp`,
  schema-qualified names, `execute` for `pastfix_app` only); the API never reads another client's rows directly.
  The test superuser bypasses RLS: RLS tests use `pastfix_api`.
- **Keyword results must stay identical** to msp-runbook-mcp for all 59 golden questions when storage or the API
  changes. Hybrid results are re-measured when the embedding model changes, with settings fixed before the first run.
- **Client isolation applies to answers too.** The guard runs before retrieval, embedding or any call to OpenRouter;
  sources, exact-ID ticket lookups and citations come only from the one client, and a citation to anything else is
  dropped. `AnswerIsolationTests` must be extended with any new answer data path.
- **No test calls a real chat model.** Use `ScriptedChatClient` and fake handlers. Only `eval-answers` (by hand,
  with the key) talks to OpenRouter's chat endpoint.
- **The answer evaluation is frozen at `64ddb24`.** The answer settings, prompt, retrieval limits, metrics, gates and
  question sets (`Preregistration.FrozenPaths`: `src`, `data`, the golden question files, the committed embeddings,
  `tests/PastFix.Assistant.Tests/questions`, `AnswerPreregistrationTests.cs`, the Assistant test project file,
  `Directory.Build.props`, `PastFix.slnx`) must not change to improve a result. Changing any of them means a new
  pre-registration commit and a new run, published as measured; the published numbers are never edited.
  Product changes to frozen code are allowed after milestone 2, but anything that changes retrieval, the prompt or the
  filter output breaks `AnswerResultsTests` by design. Such a change needs either a frozen copy of the M2 code path
  for the published run, or a new pre-registration and run.
- **The API never connects as the owner.** `ConnectionStrings:PastFix` is `pastfix_api` (member of `pastfix_app`, under
  row-level security); the owner string `ConnectionStrings:PastFixOwner` is for migrations and loading only (`load`,
  and `Database:LoadDataFolderOnStartup`). `ApiFactory` and the E2E host load as the owner and serve as `pastfix_api`.
- **Usage rows hold counts only:** `answer_usage` stores tokens, cost, timings, status and counts (citations dropped,
  IDs removed), never the question or the answer text, and has no foreign key to `clients`.
- **No visitor data:** no addresses, user agents, cookies or question text are stored or logged. The visitor key is an
  in-memory HMAC; Turnstile gets the token only, never the address; log lines are counts and reasons.
  `LoggingTests` guards this.
- **Health, search and normal startups never touch the database** (Neon Free's 100 CU-hours a month): `/api/health` and
  the search routes read memory; a start with a state file and a matching snapshot reads nothing before serving (a
  due flush runs after, in the background). Only the first start after a load, a flush, a write-through (when Neon was
  touched in the last 4 minutes) and the weekly touch use it.
  `QuietDatabaseTests` checks it.
- **The cap and pending usage live in the state file** (`State:Path`, `/home/pastfix`): every finished answer is
  written there before `done` is sent, and the database gets batches (at most every 30 minutes). Don't add a database write that
  wakes Neon per answer. The state file holds counts only.
- **Log level:** `Microsoft.AspNetCore` stays at `Warning` in `appsettings.json` (request lines are not logged; F1 keeps 25 MB of
  file logs for 3 days).
- **Migrations are expand-only:** add tables, columns (nullable or with a default) and functions; never drop or rename
  what a build already deployed uses, because the deploy and the load are separate steps and the app may run against
  an older or newer schema (`PASTFIX_SCHEMA_VERSION` gates answers when behind). A function whose result changes is
  dropped and created again in the same migration, with its grants.
- **CI never provisions or logs in with a secret.** Provisioning is `azd provision` by hand from `main`; the deploy job
  uses OIDC with a deploy identity (Website Contributor on the web app, a custom role on the static web app that reads it and gets its deployment
  token only, Reader on the resource group) and runs
  `check-free-tiers.sh` first. **Every Azure resource must pass `check-free-tiers.sh`** (add its type and SKU to the
  script's allow-list only if it is free). No Container Apps, Key Vault, Log Analytics or Application Insights.
- **The owner connection string exists only in the GitHub `database` environment** (`NEON_OWNER_CONNECTION_STRING`,
  direct endpoint, required reviewer) and your password manager; never on App Service, in `production`, or in the
  repo. The app settings hold only `pastfix_api`'s string and the OpenRouter key, which the deploy identity can read
  (accepted; see the README).
- **The public demo is keyword-only** (`Search:Mode=keyword`); hybrid stays in the code and the tests.
- **Merge rule:** a milestone branch that carries a pre-registration commit is merged with a **merge commit only**
  (`gh pr merge --merge`; no squash, no rebase), or the commit disappears from history and
  `Preregistration_commit_is_in_this_history` fails. After merging, check that it is reachable from `main`:
  `git merge-base --is-ancestor 64ddb24 origin/main`.
- **Secrets:** the OpenRouter key lives in user-secrets locally (`OpenRouter:ApiKey`) and App Service app settings
  in production (no Key Vault). Never in the repo. CI must not need it.
- Raise test thresholds as quality improves; never lower them to make a change pass.
- `docs/` is gitignored on purpose: planning notes stay private.
