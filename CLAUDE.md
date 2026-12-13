# CLAUDE.md

Guidance for AI coding agents working in this repo.

## What this is

PastFix: a full-stack AI web app for MSP technicians. Pick a client, ask a question, get answers with citations from
that client's runbooks and past tickets. It started from a copy of the core library of
[msp-runbook-mcp](https://github.com/simon-zhao-dev/msp-runbook-mcp); that repo is **not** to be changed from here.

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
dotnet run --project src/PastFix.Api
docker compose up -d                                  # local Postgres + pgvector
```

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
