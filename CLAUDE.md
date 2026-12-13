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
- `src/PastFix.Cli`: the `embed` and `load` commands; it only parses arguments and reads settings.
- `tests/PastFix.Core.Tests`: the copied core tests, including both golden-question sets. No Docker needed.
- `tests/PastFix.Storage.Tests`: parity, isolation and pgvector-ranking tests against real Postgres (Testcontainers;
  needs Docker).
- `tests/PastFix.TestSupport`: shared helpers (`TestData`, `QuestionFiles`, `KeywordRankings`, fake embedders,
  `TempDataFolder`, `PostgresDatabase`).
- `tests/PastFix.Api.Tests`: endpoint tests and `ApiParityTests` (the API must rank exactly like the library).
- `data/`: synthetic demo data for 5 fictional clients. Stored vectors are kept per model, in
  `data/clients/<id>/embeddings/<slug>.jsonl` and `tests/PastFix.Core.Tests/embeddings/<slug>/` (paths come from
  `EmbeddingPaths`). The `nomic-embed-text-v1.5` set was made with Ollama in msp-runbook-mcp and is kept as a reference.
- `web/`: Angular app (milestone 2). `docker-compose.yml`: local Postgres + pgvector (milestone 1).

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
dotnet run --project src/PastFix.Cli -- load      # migrate, then replace the database with data/ (all models)
```

`embed` without `--dry-run` sends text to OpenRouter and needs `OpenRouter:ApiKey` in user-secrets (shared with the
API). It writes `data/clients/<id>/embeddings/<slug>.jsonl` and
`tests/PastFix.Core.Tests/embeddings/<slug>/*.embeddings.jsonl`, reusing every vector whose text is unchanged.

CI (`.github/workflows/ci.yml`) runs restore, a Release build, and `dotnet test` with detailed logging. It has no
secrets.

## Architecture

- **Startup:** `KnowledgeBaseStartup` builds one `KnowledgeBase` from Postgres (`KnowledgeStore` → `Build`) before the
  first request, in the mode set by `Search:Mode` (`SearchOptions`); any setting, database or data problem stops
  startup. Hybrid mode reads only `OpenRouter:EmbeddingModel`'s vectors and needs `OpenRouter:ApiKey`; the real
  `IQueryEmbedder` is registered in `AddKnowledgeBase` and replaced in tests. With
  `Database:LoadDataFolderOnStartup` it first migrates and loads `data/`, as `load` does. The Development settings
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

## Rules

- **Client isolation is the core invariant.** Every query is scoped to one client and passes the client guard
  (`KnowledgeBase.GetClient`) first. In the database, every row carries a client ID and every query filters on it.
  Extend the isolation tests whenever a new data path is added.
  Row-level security is planned for milestone 3 (it needs a separate application role; the test superuser bypasses it).
- **Keyword results must stay identical** to msp-runbook-mcp for all 59 golden questions when storage or the API
  changes. Hybrid results are re-measured when the embedding model changes, with settings fixed before the first run.
- **Secrets:** the OpenRouter key lives in user-secrets locally (`OpenRouter:ApiKey`) and environment variables or
  Key Vault in production. Never in the repo. CI must not need it.
- Raise test thresholds as quality improves; never lower them to make a change pass.
- `docs/` is gitignored on purpose: planning notes stay private.
