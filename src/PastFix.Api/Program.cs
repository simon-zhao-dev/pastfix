using PastFix.Api;

var builder = WebApplication.CreateBuilder(args);

// The knowledge base comes from Postgres (ConnectionStrings:PastFix). In Development it first loads data/ into the
// database, so `docker compose up -d` then `dotnet run` works on a fresh clone.
builder.Services.AddKnowledgeBase();

// Answers need OpenRouter:ChatModel and OpenRouter:ApiKey. Without the key the API still starts; answers return 503.
builder.Services.AddAnswers();

// Cloudflare Turnstile on answers (off unless Turnstile:Enabled).
builder.Services.AddTurnstile();

builder.Services.AddProblemDetails();

// The OpenAPI document is the contract the Angular app generates its types from (web/openapi/pastfix-api.json).
builder.Services.AddPastFixOpenApi();

// Forwarded headers, request size limits, CORS and the visitor key.
builder.AddHosting();

// Per-visitor and total limits, and the count of turned-away requests.
builder.Services.AddRateLimits();

// The admin API (Microsoft Entra ID); only when Admin:TenantId is set.
builder.Services.AddAdmin(builder.Configuration);

var app = builder.Build();

// Before the first request, so a database or data problem stops startup instead of failing requests.
await KnowledgeBaseStartup.InitializeAsync(app);

app.UseHosting();
app.UseMiddleware<ErrorMapping>();
app.UseCors();
app.UseRequestLimit();
app.UseAdmin();

app.MapOpenApi();
app.MapPastFixEndpoints();
app.MapAnswerEndpoints();
app.MapAdminEndpoints();

app.Run();

/// <summary>Exposed so integration tests can start the API with WebApplicationFactory.</summary>
public partial class Program { }
