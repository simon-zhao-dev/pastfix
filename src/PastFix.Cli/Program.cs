using Microsoft.Extensions.Configuration;
using PastFix.Core;
using PastFix.Embeddings;

// PastFix command line. Only "embed" needs the OpenRouter key, and only when it actually sends text.
//
//   dotnet run --project src/PastFix.Cli -- embed --model <slug> [--DataPath <folder>] [--QuestionsPath <folder>]
//                                                [--dry-run] [--all]

const string Usage = """
    Usage: dotnet run --project src/PastFix.Cli -- embed --model <slug> [options]

      --model <slug>            Required. One of: {0}
      --DataPath <folder>       Data folder with clients.json. Default: the repo's data folder.
      --QuestionsPath <folder>  Folder with golden-questions*.json. Default: the repo's core tests,
                                unless --DataPath is given.
      --dry-run                 Show what would be embedded. Sends nothing and needs no key.
      --all                     Embed everything again instead of reusing stored vectors.

    The key comes from user-secrets: dotnet user-secrets --project src/PastFix.Api set "OpenRouter:ApiKey" "<key>"
    """;

if (args.Length == 0 || args[0] != "embed")
{
    Console.Error.WriteLine(string.Format(Usage, string.Join(", ", OpenRouterModels.All.Select(m => m.Measured.Slug))));
    return 2;
}

var options = ParseOptions(args[1..]);
if (options is null || !options.TryGetValue("--model", out var slug))
{
    Console.Error.WriteLine(string.Format(Usage, string.Join(", ", OpenRouterModels.All.Select(m => m.Measured.Slug))));
    return 2;
}

try
{
    var model = OpenRouterModels.ForSlug(slug!);
    var mode = options.ContainsKey("--dry-run") ? RefreshMode.DryRun
        : options.ContainsKey("--all") ? RefreshMode.All
        : RefreshMode.Normal;

    options.TryGetValue("--DataPath", out var dataPathOption);
    var dataRoot = DataFolder.Resolve(dataPathOption);
    var questionsFolder = options.TryGetValue("--QuestionsPath", out var questionsOption) ? questionsOption
        : dataPathOption is null ? Path.Combine(Path.GetDirectoryName(dataRoot)!, "tests", "PastFix.Core.Tests")
        : null;

    var config = new ConfigurationBuilder()
        .AddUserSecrets(typeof(Program).Assembly, optional: true)
        .AddEnvironmentVariables()
        .Build();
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
    using var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };

    var targets = EmbedCommand.Targets(model.Measured, dataRoot, questionsFolder);
    Console.WriteLine($"{model.Model.Name}: {targets.Count} files{(mode == RefreshMode.DryRun ? " (dry run)" : "")}");
    var refresher = new EmbeddingRefresher(new OpenRouterEmbeddingGenerator(http, openRouter, model));
    await EmbedCommand.RunAsync(refresher, targets, mode, Console.Out, cancel.Token);
    return 0;
}
catch (Exception ex) when (ex is InvalidOperationException or OpenRouterException or EmbeddingCacheException
                               or TimeoutException or HttpRequestException or DirectoryNotFoundException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

// "--name value" pairs and bare flags. Null on anything unknown, so a typo can't silently do something else.
static Dictionary<string, string?>? ParseOptions(string[] args)
{
    string[] withValue = ["--model", "--DataPath", "--QuestionsPath"];
    string[] flags = ["--dry-run", "--all"];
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

    return options.ContainsKey("--dry-run") && options.ContainsKey("--all") ? null : options;
}
