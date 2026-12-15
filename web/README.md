# web

The PastFix Angular app (Angular 22, standalone components, signals, zoneless, Vitest). Milestone 2: a client picker, a
keyword or hybrid search setting, streaming chat that shows the answer as it arrives with citations, a citation panel
that opens the runbook section or ticket a citation points to, and a stop button that cancels an answer. Answers are
read with `fetch` from `POST /api/clients/{clientId}/answers` (see the main README for the events).

## Run

```bash
docker compose up -d
dotnet run --project src/PastFix.Api      # http://localhost:5180
cd web && npm install && npm start        # http://localhost:4200
```

`npm start` runs `ng serve` with `proxy.conf.json`, which forwards `/api` to the API, so the browser sees one origin
and CORS is not involved. Without `OpenRouter:ApiKey` the picker and search work; answers are off.

## Commands

- `npm test` (Vitest; add `-- --no-watch` for a single run), `npm run lint`, `npm run build`.
- `npm run e2e` runs the one Playwright test. It starts the E2E host (`tests/PastFix.E2EHost`: the real API, a
  Testcontainers database and a scripted chat model) and the dev server itself, so it needs Docker and never calls
  OpenRouter. The first run installs nothing for you: run `npx playwright install chromium` once.
- `npm run generate:api` writes `src/app/api/schema.d.ts` (gitignored) from `openapi/pastfix-api.json`. It runs
  before `start`, `build`, `test` and `lint`.

## API contract

`openapi/pastfix-api.json` is the committed contract. A .NET test compares it with the API's `/openapi/v1.json`
(`UPDATE_OPENAPI=1 dotnet test --filter OpenApiContractTests` rewrites it). Types come from it, so a renamed field or route fails `ng build`.
Import the friendly aliases (`ClientInfo`, `HealthResponse`, ...) from `src/app/api/api-client.ts`.
