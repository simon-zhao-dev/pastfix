using PastFix.Api;

var builder = WebApplication.CreateBuilder(args);

// The knowledge base comes from Postgres (ConnectionStrings:PastFix). In Development it first loads data/ into the
// database, so `docker compose up -d` then `dotnet run` works on a fresh clone.
builder.Services.AddKnowledgeBase();

// Answers need OpenRouter:ChatModel and OpenRouter:ApiKey. Without the key the API still starts; answers return 503.
builder.Services.AddAnswers();

builder.Services.AddProblemDetails();

// The OpenAPI document is the contract the Angular app generates its types from (web/openapi/pastfix-api.json).
builder.Services.AddPastFixOpenApi();

var allowedOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(allowedOrigins).WithHeaders("Content-Type").WithMethods("GET", "POST")));

var app = builder.Build();

// Before the first request, so a database or data problem stops startup instead of failing requests.
await KnowledgeBaseStartup.InitializeAsync(app);

app.UseMiddleware<ErrorMapping>();
app.UseCors();

app.MapOpenApi();
app.MapPastFixEndpoints();
app.MapAnswerEndpoints();

app.Run();

/// <summary>Exposed so integration tests can start the API with WebApplicationFactory.</summary>
public partial class Program { }
