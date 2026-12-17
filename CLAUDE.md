# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

PastFix: a full-stack AI web app for MSP technicians. Pick a client, ask a question, get answers with citations from
that client's runbooks and past tickets. It started from a copy of the core library of
[msp-runbook-mcp](https://github.com/simon-zhao-dev/msp-runbook-mcp); that repo is **not** to be changed from here.
Roadmap (README): milestone 1 backend (Postgres + pgvector, OpenRouter embeddings), milestone 2 assistant + Angular
app, milestone 3 public demo on Azure.

## Layout

- `src/PastFix.Core`: search core copied from msp-runbook-mcp (BM25, hybrid search with RRF, embedding cache,
  client guard). **No NuGet dependencies**; keep it that way.
- `src/PastFix.Api`: ASP.NET Core minimal API (.NET 10). Endpoints in `Endpoints.cs`; core exceptions are mapped to
  problem responses in `ErrorMapping.cs`.
- `src/PastFix.Embeddings`: OpenRouter behind `IEmbeddingGenerator`, and the `embed` logic (`EmbeddingRefresher`,
  `EmbedCommand`).
- `src/PastFix.Storage`: Postgres + pgvector with Npgsql and Dapper. `Sql/NNN_*.sql` migrations (embedded, run by
  `SchemaMigrator`), `DataLoader` (data folder to database, one transaction) and `KnowledgeStore` (database to
  `ClientData`, in file order).
- `src/PastFix.Assistant`: the answer feature. `AnswerService` (prepare, then stream), `AnswerPrompt`,
  `ChatGateway` (one call to the chat model, with the timeouts), `OpenRouterChatClient` (OpenRouter behind
  `IChatClient`), `CitationFilter`, `AnswerEvent` (the SSE events), `ChatModels` and `AnswerSettings` (the pinned
  values), `IAnswerUsageRecorder`. `Evaluation/` holds the answer evaluation (`AnswerEvalCommand`, `AnswerEvalRunner`,
  `AnswerMetrics`, `Preregistration`). The usage recorder is `PostgresUsageRecorder` in the API project.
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
```

`embed` without `--dry-run` sends text to OpenRouter and needs `OpenRouter:ApiKey` in user-secrets (shared with the
API). It writes `data/clients/<id>/embeddings/<slug>.jsonl` and
`tests/PastFix.Core.Tests/embeddings/<slug>/*.embeddings.jsonl`, reusing every vector whose text is unchanged.

CI (`.github/workflows/ci.yml`) runs restore, a Release build, and `dotnet test` with detailed logging. It has no
secrets, in three jobs: `build-and-test` (full history, because one test checks git ancestry), `web` (lint, test,
build) and `e2e`.

`eval-answers --preregistration <commit>` is the real evaluation run (161 model calls). It needs the key and the full
40-character freeze hash, and refuses unless the working tree is clean (no untracked files, no stray ignored files in
the frozen paths), the commit is an ancestor of HEAD and on a pushed remote-tracking branch, and no frozen file
changed since it. It is not to be run again for the committed model (see the rules).

## Architecture

- **Startup:** `KnowledgeBaseStartup` builds one `KnowledgeBase` from Postgres (`KnowledgeStore` → `Build`) before the
  first request, in the mode set by `Search:Mode` (`SearchOptions`); any setting, database or data problem stops
  startup. Hybrid mode reads only `OpenRouter:EmbeddingModel`'s vectors and needs `OpenRouter:ApiKey`; the real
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
- **Answer flow:** `POST /api/clients/{clientId}/answers` (`AnswerEndpoints.cs`; body `question`, optional `mode`):
  validate the body → client guard (`GetClient`) → pick the mode's knowledge base → `AnswerService.PrepareAsync`:
  `RetrieveAsync` (4 runbook sections + 4 tickets + at most 2 tickets named by ID, this client only), then the
  `answer_usage` row with status `started` → `AnswerPrompt` → `ChatGateway` (streams the model) → `CitationFilter`
  (drops citations to anything not sent, counted; removes `[NO_ANSWER]`) → SSE events `sources`, `delta`, `citation`,
  `usage`, then exactly one `done` or `error` → the usage row is finished (completed, cancelled or failed).
  If the response ends before the stream ever runs, the endpoint finishes the row as cancelled; at startup, rows still
  `started` after 10 minutes are set to cancelled with `error_code` `abandoned`. Everything
  that can be a problem response (400, 503) happens before the stream starts. No chat key: the API starts, answers
  return 503 and `/api/health` has `answers: false`.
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
- The `web` tests are Vitest unit tests (including the SSE parser); `npm run e2e` is one Playwright flow.
- Run `dotnet test` with Docker running: the storage and API tests start Postgres containers. The E2E host (`tests/PastFix.E2EHost`) has no tests of its own; Playwright starts it, and it starts a Testcontainers Postgres.

## Rules

- **Client isolation is the core invariant.** Every query is scoped to one client and passes the client guard
  (`KnowledgeBase.GetClient`) first. In the database, every row carries a client ID and every query filters on it.
  Extend the isolation tests whenever a new data path is added.
  Row-level security is planned for milestone 3 (it needs a separate application role; the test superuser bypasses it).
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
- **Usage rows hold counts only:** `answer_usage` stores tokens, cost, timings and status, never the question or the
  answer text, and has no foreign key to `clients`.
- **Merge rule:** a milestone branch that carries a pre-registration commit is merged with a **merge commit only**
  (`gh pr merge --merge`; no squash, no rebase), or the commit disappears from history and
  `Preregistration_commit_is_in_this_history` fails. After merging, check that it is reachable from `main`:
  `git merge-base --is-ancestor 64ddb24 origin/main`.
- **Secrets:** the OpenRouter key lives in user-secrets locally (`OpenRouter:ApiKey`) and environment variables or
  Key Vault in production. Never in the repo. CI must not need it.
- Raise test thresholds as quality improves; never lower them to make a change pass.
- `docs/` is gitignored on purpose: planning notes stay private.
