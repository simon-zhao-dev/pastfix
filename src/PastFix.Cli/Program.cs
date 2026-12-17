using Microsoft.Extensions.Configuration;
using Npgsql;
using PastFix.Assistant;
using PastFix.Assistant.Evaluation;
using PastFix.Core;
using PastFix.Embeddings;
using PastFix.Storage;

// PastFix command line. "embed" and "eval-answers" need the OpenRouter key, and only when they actually send text.
//
//   dotnet run --project src/PastFix.Cli -- embed --model <slug> [--DataPath <folder>] [--QuestionsPath <folder>]
//                                                [--dry-run] [--all]
//   dotnet run --project src/PastFix.Cli -- load [--DataPath <folder>] [--ConnectionString <cs>] [--app-login <name>]
//   dotnet run --project src/PastFix.Cli -- eval-answers (--dry-run | --check | --preregistration <commit>)

const string Usage = """
    Usage:
      dotnet run --project src/PastFix.Cli -- embed --model <slug> [options]
      dotnet run --project src/PastFix.Cli -- load [options]
      dotnet run --project src/PastFix.Cli -- eval-answers (--dry-run | --check | --preregistration <commit>)

    embed: brings one model's stored vectors up to date with the data and golden questions.
      --model <slug>            Required. One of: {0}
      --DataPath <folder>       Data folder with clients.json. Default: the repo's data folder.
      --QuestionsPath <folder>  Folder with golden-questions*.json. Default: the repo's core tests and the
                                answer evaluation's unanswerable questions, unless --DataPath is given.
      --dry-run                 Show what would be embedded. Sends nothing and needs no key.
      --all                     Embed everything again instead of reusing stored vectors.
      The key comes from user-secrets: dotnet user-secrets --project src/PastFix.Api set "OpenRouter:ApiKey" "<key>"

    load: replaces everything in the database with the data folder and every model's stored vectors.
      --DataPath <folder>       Data folder with clients.json. Default: the repo's data folder.
      --ConnectionString <cs>   The OWNER's connection string (migrations and loading need it; the owner bypasses
                                row-level security, so the API never uses it). Default: ConnectionStrings:PastFixOwner
                                (the local docker-compose owner).
      --app-login <name>        After loading, make this existing login (the API's, e.g. pastfix_api) a member of
                                pastfix_app. Only a grant: the login and its password are created outside.

    eval-answers: the answer evaluation of {1}, over the repo's data and question sets.
      --dry-run                 Show every answer's sources, prompt size and the estimated cost. Sends nothing, no key.
      --check                   Send one message ("Reply with OK.") with the pinned routing; print model, provider, cost.
      --preregistration <hash>  The real run. Refuses unless the tree is clean, <hash> (the full freeze commit) is an
                                ancestor of HEAD and no frozen file changed since it. Writes answer-runs/<model>/.
    """;

Dictionary<string, (string[] WithValue, string[] Flags)> commands = new()
{
    ["embed"] = (["--model", "--DataPath", "--QuestionsPath"], ["--dry-run", "--all"]),
    ["load"] = (["--DataPath", "--ConnectionString", "--app-login"], []),
    ["eval-answers"] = (["--preregistration"], ["--dry-run", "--check"])
};

var options = args.Length > 0 && commands.TryGetValue(args[0], out var allowed)
    ? ParseOptions(args[1..], allowed.WithValue, allowed.Flags)
    : null;
if (options is null
    || (args[0] == "embed" && (!options.ContainsKey("--model") || (options.ContainsKey("--dry-run") && options.ContainsKey("--all"))))
    || (args[0] == "eval-answers" && options.Count != 1))
{
    Console.Error.WriteLine(string.Format(
        Usage, string.Join(", ", OpenRouterModels.All.Select(m => m.Measured.Slug)), AnswerEvalCommand.Model.Name));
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
    return args[0] switch
    {
        "embed" => await Embed(options, dataRoot, dataPathOption is null, config, cancel.Token),
        "load" => await Load(options, dataRoot, config, cancel.Token),
        _ => await EvalAnswers(options, config, cancel.Token)
    };
}
catch (Exception ex) when (ex is InvalidOperationException or OpenRouterException or EmbeddingCacheException
                               or TimeoutException or HttpRequestException or DirectoryNotFoundException
                               or NpgsqlException or FormatException or ChatModelException or ChatTimeoutException)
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

    // The answer evaluation asks its unanswerable questions in hybrid mode too, so they need vectors as well.
    IReadOnlyList<string> extraQuestions = repoData && questionsOption is null
        ? [new EvalPaths(Path.GetDirectoryName(dataRoot)!).UnanswerableQuestions]
        : [];

    var section = config.GetSection(OpenRouterOptions.SectionName);
    var openRouter = new OpenRouterOptions
    {
        ApiKey = section["ApiKey"],
        BaseUrl = section["BaseUrl"] ?? new OpenRouterOptions().BaseUrl,

        // Embedding a whole batch takes longer than one search query.
        Timeout = TimeSpan.FromSeconds(120)
    };
    if (mode != RefreshMode.DryRun && MissingKey(openRouter))
    {
        return 1;
    }

    using var http = new HttpClient();
    var targets = EmbedCommand.Targets(model.Measured, dataRoot, questionsFolder, extraQuestions);
    Console.WriteLine($"{model.Model.Name}: {targets.Count} files{(mode == RefreshMode.DryRun ? " (dry run)" : "")}");
    var refresher = new EmbeddingRefresher(new OpenRouterEmbeddingGenerator(http, openRouter, model));
    await EmbedCommand.RunAsync(refresher, targets, mode, Console.Out, cancellationToken);
    return 0;
}

static async Task<int> Load(Dictionary<string, string?> options, string dataRoot, IConfiguration config, CancellationToken cancellationToken)
{
    var connectionString = options.TryGetValue("--ConnectionString", out var given) ? given
        : config.GetConnectionString(Database.OwnerConnectionStringName);
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        Console.Error.WriteLine($"There is no connection string. Pass --ConnectionString or set ConnectionStrings:{Database.OwnerConnectionStringName}.");
        return 1;
    }

    // Everything is read and checked before the database is touched.
    var clients = DataLoader.ReadDataFolder(dataRoot);

    // Never print the password.
    var target = new NpgsqlConnectionStringBuilder(connectionString);
    await using var dataSource = Database.CreateDataSource(connectionString);
    options.TryGetValue("--app-login", out var appLogin);
    var result = await DataLoader.MigrateAndLoadAsync(dataSource, clients, appLogin, cancellationToken);
    var applied = result.Applied;

    Console.WriteLine($"Database '{target.Database}' on {target.Host}:{target.Port}"
        + (applied.Count == 0 ? ", schema up to date." : $", applied schema version {string.Join(", ", applied)}."));
    foreach (var client in clients)
    {
        Console.WriteLine(
            $"{client.Data.Info.Id}: {client.Data.Runbooks.Count} runbooks, {client.Data.Tickets.Count} tickets, vectors for "
            + (client.VectorSets.Count == 0 ? "no model" : string.Join(", ", client.VectorSets.Select(s => s.Header.Model))));
    }

    Console.WriteLine($"Loaded {clients.Count} clients." + (appLogin is null ? "" : $" Granted pastfix_app to {appLogin}."));

    // The last line, for the load workflow to parse.
    Console.WriteLine(result.SummaryLine);
    return 0;
}

static async Task<int> EvalAnswers(Dictionary<string, string?> options, IConfiguration config, CancellationToken cancellationToken)
{
    var paths = EvalPaths.FromRepo();
    if (options.ContainsKey("--dry-run"))
    {
        await AnswerEvalCommand.DryRunAsync(paths, Console.Out, cancellationToken);
        return 0;
    }

    var section = config.GetSection(OpenRouterOptions.SectionName);
    var openRouter = new OpenRouterOptions { ApiKey = section["ApiKey"], BaseUrl = section["BaseUrl"] ?? new OpenRouterOptions().BaseUrl };
    if (MissingKey(openRouter))
    {
        return 1;
    }

    // The gateway enforces the answer timeouts; the HTTP client's own limit only has to be longer.
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    using var chat = new OpenRouterChatClient(http, openRouter, AnswerEvalCommand.Model, AnswerSettings.Preregistered);
    if (options.ContainsKey("--check"))
    {
        await AnswerEvalCommand.CheckAsync(chat, AnswerEvalCommand.Model, AnswerSettings.Preregistered, Console.Out, TimeProvider.System, cancellationToken);
        return 0;
    }

    // An incomplete run (outage or Ctrl+C) exits non-zero; running the same command again resumes it.
    var report = await AnswerEvalCommand.RunAsync(paths, options["--preregistration"]!, chat, openRouter.BaseUrl, Console.Out, cancellationToken);
    return report.Complete ? 0 : 1;
}

static bool MissingKey(OpenRouterOptions openRouter)
{
    if (!string.IsNullOrWhiteSpace(openRouter.ApiKey))
    {
        return false;
    }

    Console.Error.WriteLine("OpenRouter:ApiKey is not set. Run:");
    Console.Error.WriteLine("  dotnet user-secrets --project src/PastFix.Api set \"OpenRouter:ApiKey\" \"<key>\"");
    return true;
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
