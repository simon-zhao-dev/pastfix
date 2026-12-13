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
- `tests/PastFix.Core.Tests`: the copied core tests, including both golden-question sets.
- `tests/PastFix.Api.Tests`: endpoint tests and `ApiParityTests` (the API must rank exactly like the library).
- `data/`: synthetic demo data for 5 fictional clients. The `embeddings.jsonl` files and question vectors were made
  with `nomic-embed-text:v1.5` in msp-runbook-mcp; milestone 1 replaces them with an OpenRouter embedding model.
- `web/`: Angular app (milestone 2). `docker-compose.yml`: local Postgres + pgvector (milestone 1).

## Commands

```bash
dotnet build
dotnet test
dotnet test --logger "console;verbosity=detailed"   # golden-question scores
dotnet test --filter "FullyQualifiedName~GoldenQuestionTests"   # one class (or ~ClassName.MethodName)
dotnet test tests/PastFix.Api.Tests                  # one project
dotnet run --project src/PastFix.Api                 # port is printed at startup
docker compose up -d                                  # local Postgres + pgvector
dotnet run --project src/PastFix.Cli -- embed --model <slug> --dry-run   # what would be embedded; no key
```

`embed` without `--dry-run` sends text to OpenRouter and needs `OpenRouter:ApiKey` in user-secrets (shared with the
API). It writes `data/clients/<id>/embeddings/<slug>.jsonl` and
`tests/PastFix.Core.Tests/embeddings/<slug>/*.embeddings.jsonl`, reusing every vector whose text is unchanged.

CI (`.github/workflows/ci.yml`) runs restore, a Release build, and `dotnet test` with detailed logging. It has no
secrets.

## Architecture

- **Request flow:** `Program.cs` loads one `KnowledgeBase` singleton at startup (keyword mode for now) →
  `Endpoints.cs` routes under `/api/clients/{clientId}` call `KnowledgeBase` methods → each method calls
  `GetClient` (the client guard) first and gets back a `ClientPartition` → core exceptions turn into RFC 7807
  responses in `ErrorMapping`: `ClientAccessException` → 400, `ItemNotFoundException` → 404,
  `SearchUnavailableException` → 503.
- **Partitioning:** `KnowledgeBase.Load` reads `data/clients.json`. Then, for each client, it builds a separate
  `ClientPartition` from `data/clients/<id>/` (`runbooks/*.md`, `tickets.csv`, `embeddings.jsonl`), with its own
  indexes. No index is shared between clients.
- **Search modes:** `ISearchIndex<T>` is either `Bm25Index` (keyword) or `HybridIndex` (BM25 + vectors fused with
  `ReciprocalRankFusion`; `EmbeddingsOnly` turns the BM25 half off for comparisons). Hybrid mode requires every
  client's `embeddings.jsonl` to match the model and the current content; otherwise `EmbeddingCache` fails at load.
- **Indexed text:** in `ClientPartition.Create`, titles, tags and headings are repeated on purpose to weight them more
  heavily. Changing that text, `Tokenizer` or `Bm25Index` changes keyword rankings (see the rules below).
- **Data folder:** `DataFolder.Resolve` uses the `DataPath` setting, or else walks up from the current or base
  directory to the nearest `data/clients.json`. That is how tests and `dotnet run` find the data from a clone.
- **Ticket IDs** (e.g. `DC-1042`) are not in the searched text; they go through `GetTicket`, an exact lookup.

## Tests

- Hybrid tests run offline. `CachedQueryEmbedder` returns stored vectors from `golden-questions*.embeddings.jsonl`,
  and any query without a stored vector throws. A new golden question used in hybrid mode needs a vector.
- `GoldenQuestionTests` checks minimum hit@3 thresholds (0.85 and 0.75) and also pins **exact** hit counts per
  method. Those counts are the msp-runbook-mcp baseline. If one changes, the change is to the ranking, not something
  to quietly update.
- `CommittedEmbeddingsTests` checks that every committed embeddings file shares one model digest.
- The API tests start the app in memory through `ApiFactory` (`WebApplicationFactory<Program>`). The golden-question
  JSON files are linked into the API test project's output.

## Leftovers from msp-runbook-mcp

These are carried over and not yet adapted; fix them when you touch the code nearby:
- The loader still reads `data/clients/<id>/embeddings.jsonl` (nomic), not the per-model layout `embed` writes, and
  its "out of date" message still says to rebuild in the msp-runbook-mcp repo. Both change when the loader learns
  the per-model layout (task 6a of the milestone 1 plan).
- `/api/health` always reports `SearchMode: "keyword"`.

## Rules

- **Client isolation is the core invariant.** Every query is scoped to one client and passes the client guard
  (`KnowledgeBase.GetClient`) first. In the database, every row carries a client ID and every query filters on it.
  Extend the isolation tests whenever a new data path is added.
- **Keyword results must stay identical** to msp-runbook-mcp for all 59 golden questions when storage or the API
  changes. Hybrid results are re-measured when the embedding model changes, with settings fixed before the first run.
- **Secrets:** the OpenRouter key lives in user-secrets locally (`OpenRouter:ApiKey`) and environment variables or
  Key Vault in production. Never in the repo. CI must not need it.
- Raise test thresholds as quality improves; never lower them to make a change pass.
- `docs/` is gitignored on purpose: planning notes stay private.
