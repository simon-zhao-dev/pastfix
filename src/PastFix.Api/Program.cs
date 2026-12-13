using PastFix.Api;
using PastFix.Core;

var builder = WebApplication.CreateBuilder(args);

// Data folder: DataPath setting, or the nearest data/clients.json above the app (works from a clone).
var dataPath = DataFolder.Resolve(builder.Configuration["DataPath"]);

// Milestone 1 starts in keyword mode. Hybrid search (OpenRouter embeddings) and Postgres + pgvector
// replace this in-memory load as the milestone progresses.
builder.Services.AddSingleton(KnowledgeBase.Load(dataPath));

builder.Services.AddProblemDetails();

var allowedOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(allowedOrigins).AllowAnyHeader().WithMethods("GET")));

var app = builder.Build();

app.UseMiddleware<ErrorMapping>();
app.UseCors();

app.MapPastFixEndpoints();

app.Run();

/// <summary>Exposed so integration tests can start the API with WebApplicationFactory.</summary>
public partial class Program { }
