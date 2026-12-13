using Microsoft.Extensions.Configuration;
using Npgsql;
using PastFix.Core;
using PastFix.Embeddings;
using PastFix.Storage;

// PastFix command line. Only "embed" needs the OpenRouter key, and only when it actually sends text.
//
//   dotnet run --project src/PastFix.Cli -- embed --model <slug> [--DataPath <folder>] [--QuestionsPath <folder>]
//                                                [--dry-run] [--all]
//   dotnet run --project src/PastFix.Cli -- load [--DataPath <folder>] [--ConnectionString <cs>]

const string Usage = """
    Usage:
      dotnet run --project src/PastFix.Cli -- embed --model <slug> [options]
      dotnet run --project src/PastFix.Cli -- load [options]

    embed: brings one model's stored vectors up to date with the data and golden questions.
      --model <slug>            Required. One of: {0}
      --DataPath <folder>       Data folder with clients.json. Default: the repo's data folder.
      --QuestionsPath <folder>  Folder with golden-questions*.json. Default: the repo's core tests,
                                unless --DataPath is given.
      --dry-run                 Show what would be embedded. Sends nothing and needs no key.
      --all                     Embed everything again instead of reusing stored vectors.
      The key comes from user-secrets: dotnet user-secrets --project src/PastFix.Api set "OpenRouter:ApiKey" "<key>"

    load: replaces everything in the database with the data folder and every model's stored vectors.
      --DataPath <folder>       Data folder with clients.json. Default: the repo's data folder.
      --ConnectionString <cs>   Default: ConnectionStrings:PastFix (the local docker-compose database).
    """;

Dictionary<string, (string[] WithValue, string[] Flags)> commands = new()
{
    ["embed"] = (["--model", "--DataPath", "--QuestionsPath"], ["--dry-run", "--all"]),
    ["load"] = (["--DataPath", "--ConnectionString"], [])
};

var options = args.Length > 0 && commands.TryGetValue(args[0], out var allowed)
    ? ParseOptions(args[1..], allowed.WithValue, allowed.Flags)
    : null;
if (options is null || (args[0] == "embed" && (!options.ContainsKey("--model") || (options.ContainsKey("--dry-run") && options.ContainsKey("--all")))))
{
    Console.Error.WriteLine(string.Format(Usage, string.Join(", ", OpenRouterModels.All.Select(m => m.Measured.Slug))));
    return 2;
}

var config = new ConfigurationBuilder()
    .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
    .AddUserSecrets(typeof(Program).Assembly, optional: true)
    .AddEnvironmentVariables()
    .Build();

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

try
{
    options.TryGetValue("--DataPath", out var dataPathOption);
    var dataRoot = DataFolder.Resolve(dataPathOption);
    return args[0] == "embed"
        ? await Embed(options, dataRoot, dataPathOption is null, config, cancel.Token)
        : await Load(options, dataRoot, config, cancel.Token);
}
catch (Exception ex) when (ex is InvalidOperationException or OpenRouterException or EmbeddingCacheException
                               or TimeoutException or HttpRequestException or DirectoryNotFoundException
                               or NpgsqlException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static async Task<int> Embed(
    Dictionary<string, string?> options, string dataRoot, bool repoData, IConfiguration config, CancellationToken cancellationToken)
{
    var model = OpenRouterModels.ForSlug(options["--model"]!);
    var mode = options.ContainsKey("--dry-run") ? RefreshMode.DryRun
        : options.ContainsKey("--all") ? RefreshMode.All
        : RefreshMode.Normal;
    var questionsFolder = options.TryGetValue("--QuestionsPath", out var questionsOption) ? questionsOption
        : repoData ? Path.Combine(Path.GetDirectoryName(dataRoot)!, "tests", "PastFix.Core.Tests")
        : null;

    var section = config.GetSection(OpenRouterOptions.SectionName);
    var openRouter = new OpenRouterOptions
    {
        ApiKey = section["ApiKey"],
        BaseUrl = section["BaseUrl"] ?? new OpenRouterOptions().BaseUrl,

        // Embedding a whole batch takes longer than one search query.
        Timeout = TimeSpan.FromSeconds(120)
    };
    if (mode != RefreshMode.DryRun && string.IsNullOrWhiteSpace(openRouter.ApiKey))
    {
        Console.Error.WriteLine("OpenRouter:ApiKey is not set. Run:");
        Console.Error.WriteLine("  dotnet user-secrets --project src/PastFix.Api set \"OpenRouter:ApiKey\" \"<key>\"");
        return 1;
    }

    using var http = new HttpClient();
    var targets = EmbedCommand.Targets(model.Measured, dataRoot, questionsFolder);
    Console.WriteLine($"{model.Model.Name}: {targets.Count} files{(mode == RefreshMode.DryRun ? " (dry run)" : "")}");
    var refresher = new EmbeddingRefresher(new OpenRouterEmbeddingGenerator(http, openRouter, model));
    await EmbedCommand.RunAsync(refresher, targets, mode, Console.Out, cancellationToken);
    return 0;
}

static async Task<int> Load(Dictionary<string, string?> options, string dataRoot, IConfiguration config, CancellationToken cancellationToken)
{
    var connectionString = options.TryGetValue("--ConnectionString", out var given) ? given
        : config.GetConnectionString(Database.ConnectionStringName);
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        Console.Error.WriteLine($"There is no connection string. Pass --ConnectionString or set ConnectionStrings:{Database.ConnectionStringName}.");
        return 1;
    }

    // Everything is read and checked before the database is touched.
    var clients = DataLoader.ReadDataFolder(dataRoot);

    // Never print the password.
    var target = new NpgsqlConnectionStringBuilder(connectionString);
    await using var dataSource = Database.CreateDataSource(connectionString);
    var applied = await SchemaMigrator.MigrateAsync(dataSource, cancellationToken);
    await DataLoader.ReplaceAllAsync(dataSource, clients, cancellationToken);

    Console.WriteLine($"Database '{target.Database}' on {target.Host}:{target.Port}"
        + (applied.Count == 0 ? ", schema up to date." : $", applied schema version {string.Join(", ", applied)}."));
    foreach (var client in clients)
    {
        Console.WriteLine(
            $"{client.Data.Info.Id}: {client.Data.Runbooks.Count} runbooks, {client.Data.Tickets.Count} tickets, vectors for "
            + (client.VectorSets.Count == 0 ? "no model" : string.Join(", ", client.VectorSets.Select(s => s.Header.Model))));
    }

    Console.WriteLine($"Loaded {clients.Count} clients.");
    return 0;
}

// "--name value" pairs and bare flags. Null on anything unknown, so a typo can't silently do something else.
static Dictionary<string, string?>? ParseOptions(string[] args, string[] withValue, string[] flags)
{
    var options = new Dictionary<string, string?>(StringComparer.Ordinal);
    for (var i = 0; i < args.Length; i++)
    {
        if (flags.Contains(args[i]))
        {
            options[args[i]] = null;
        }
        else if (withValue.Contains(args[i]) && i + 1 < args.Length)
        {
            options[args[i]] = args[++i];
        }
        else
        {
            return null;
        }
    }

    return options;
}
