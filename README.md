# PastFix

**Find how it was fixed before.** PastFix is a web app for IT support teams at managed service providers (MSPs):
pick a client, ask a question in plain language, and get an answer with citations from that client's runbooks
and past tickets.

> Status: early. Milestone 1 (the backend) is in progress. A public demo URL will be added in milestone 3.

## Based on msp-runbook-mcp

PastFix starts from the search core of [msp-runbook-mcp](https://github.com/simon-zhao-dev/msp-runbook-mcp),
an MCP server where the search quality was measured over three articles:

1. [How I measured whether my MCP server finds the right answer](https://simon-zhao-dev.hashnode.dev/measuring-mcp-server-search-quality)
2. [Hybrid search didn't beat embeddings on my MCP server](https://simon-zhao-dev.hashnode.dev/hybrid-search-vs-embeddings-mcp-server)
3. [Hybrid search came second twice, and still won](https://simon-zhao-dev.hashnode.dev/hybrid-search-second-twice-still-won)

The core library, the synthetic demo data (5 fictional clients) and both golden-question sets were copied here
and now evolve independently.

## Roadmap

- [ ] **Milestone 1: the backend.** .NET API over the core library, exact ticket lookup, Postgres + pgvector,
      OpenRouter embeddings, golden questions running against the API in CI.
- [ ] **Milestone 2: the assistant.** Answers with citations, streaming, and the Angular app.
- [ ] **Milestone 3: live on Azure.** Public demo with rate limits and cost tracking.

## Run it

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/download). Docker for the database later in milestone 1.

```bash
dotnet build
dotnet test
dotnet run --project src/PastFix.Api
```

Then try:

```bash
curl http://localhost:5000/api/health
curl http://localhost:5000/api/clients
curl "http://localhost:5000/api/clients/dental-clinic/tickets/search?q=outlook%20not%20syncing"
curl http://localhost:5000/api/clients/dental-clinic/tickets/DC-1042
```

The port is printed when the API starts; it may differ from 5000.

## API

| Route | What it does |
| --- | --- |
| `GET /api/health` | Status, number of clients, search mode |
| `GET /api/clients` | Client IDs and names |
| `GET /api/clients/{clientId}/runbooks/search?q=&max=` | Ranked runbook sections for one client |
| `GET /api/clients/{clientId}/runbooks/{runbookId}?section=` | Full text of a runbook or one section |
| `GET /api/clients/{clientId}/tickets/search?q=&max=` | Past tickets that match a problem |
| `GET /api/clients/{clientId}/tickets/{ticketId}` | Exact lookup of one ticket by ID |

Errors use the standard problem format (RFC 7807): `400` for a missing query, unknown client or invalid ID,
`404` for a ticket that doesn't exist in that client.

**Client isolation is the core rule.** Every route is scoped to one client, and the client guard runs before any
search, so a request can never see another client's data.

## Secrets

The OpenRouter key is needed from milestone 1's embedding step onwards. Never commit it:

```bash
dotnet user-secrets --project src/PastFix.Api set "OpenRouter:ApiKey" "<your key>"
```

In production it comes from an environment variable (`OpenRouter__ApiKey`) or Azure Key Vault. CI never needs it.

## License

MIT
