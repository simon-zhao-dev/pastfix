using System.Text.Json;
using System.Text.Json.Nodes;
using PastFix.Assistant;
using PastFix.Core;
using PastFix.TestSupport;
using PastFix.Core.Loading;

namespace PastFix.Api.Tests;

/// <summary>
/// The API's OpenAPI document is the contract with the Angular app: web/openapi/pastfix-api.json is committed, and the
/// frontend generates its types from it. A change to a route or a response fails here until the file is updated
/// (<c>UPDATE_OPENAPI=1 dotnet test --filter OpenApiContractTests</c>), and the updated file then fails the frontend
/// build wherever the app no longer fits.
/// </summary>
public class OpenApiContractTests(OpenApiContractTests.AdminConfiguredFactory factory) : IClassFixture<OpenApiContractTests.AdminConfiguredFactory>
{
    /// <summary>The admin routes only exist when Admin:TenantId is set, so the contract is read from an API that has it.</summary>
    public sealed class AdminConfiguredFactory : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Admin:TenantId"] = TestTokens.TenantId,
            ["Admin:ApiClientId"] = TestTokens.ApiClientId,
            ["Admin:ObjectId"] = TestTokens.AdminObjectId,
        };
    }

    private static string CommittedPath =>
        Path.Combine(Path.GetDirectoryName(DataFolder.Resolve(null))!, "web", "openapi", "pastfix-api.json");

    [Fact]
    public async Task Committed_document_matches_the_api()
    {
        var actual = Normalize(await GetDocumentAsync());

        if (Environment.GetEnvironmentVariable("UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CommittedPath)!);
            File.WriteAllText(CommittedPath, actual);
            return;
        }

        Assert.True(File.Exists(CommittedPath),
            $"{CommittedPath} does not exist. Run: UPDATE_OPENAPI=1 dotnet test --filter OpenApiContractTests");
        var committed = File.ReadAllText(CommittedPath).Replace("\r\n", "\n");
        Assert.True(committed == actual,
            "The API no longer matches web/openapi/pastfix-api.json. Run " +
            "'UPDATE_OPENAPI=1 dotnet test --filter OpenApiContractTests', then review the diff: " +
            "a removed or renamed field breaks the Angular app.");
    }

    [Fact]
    public async Task Every_route_is_documented_with_its_problem_responses()
    {
        var paths = (await GetDocumentAsync())["paths"]!.AsObject();

        var expected = new Dictionary<string, (string Method, string[] Statuses)>
        {
            ["/api/health"] = ("get", ["200"]),
            ["/api/clients"] = ("get", ["200"]),
            ["/api/clients/{clientId}/runbooks/search"] = ("get", ["200", "400", "429", "503"]),
            ["/api/clients/{clientId}/runbooks/{runbookId}"] = ("get", ["200", "400", "404", "503"]),
            ["/api/clients/{clientId}/tickets/search"] = ("get", ["200", "400", "429", "503"]),
            ["/api/clients/{clientId}/tickets/{ticketId}"] = ("get", ["200", "400", "404", "503"]),
            ["/api/clients/{clientId}/answers"] = ("post", ["200", "400", "403", "429", "503"]),
            ["/api/admin/usage"] = ("get", ["200", "400", "401", "403", "503"]),
            ["/api/admin/request-info"] = ("get", ["200", "401", "403"]),
        };

        Assert.Equal(expected.Keys.Order(), paths.Select(p => p.Key).Order());
        foreach (var (path, (method, statuses)) in expected)
        {
            var responses = paths[path]![method]!["responses"]!.AsObject();
            Assert.Equal(statuses, responses.Select(r => r.Key).Order());
            foreach (var status in statuses.Where(s => s != "200"))
            {
                Assert.NotNull(responses[status]!["content"]!["application/problem+json"]);
            }
        }
    }

    [Fact]
    public async Task Answer_events_are_a_discriminated_union_in_the_document()
    {
        var document = await GetDocumentAsync();
        var operation = document["paths"]!["/api/clients/{clientId}/answers"]!["post"]!;

        var body = operation["requestBody"]!["content"]!["application/json"]!["schema"]!;
        Assert.Equal("#/components/schemas/AnswerRequest", body["$ref"]!.GetValue<string>());

        var stream = operation["responses"]!["200"]!["content"]!["text/event-stream"]!["schema"]!;
        Assert.Equal("#/components/schemas/AnswerEvent", stream["$ref"]!.GetValue<string>());

        var union = document["components"]!["schemas"]!["AnswerEvent"]!;
        Assert.Equal("type", union["discriminator"]!["propertyName"]!.GetValue<string>());
        var mapping = union["discriminator"]!["mapping"]!.AsObject();
        Assert.Equal(
            new[] { "citation", "delta", "done", "error", "sources", "usage" },
            mapping.Select(m => m.Key).Order());
        Assert.Equal(6, union["oneOf"]!.AsArray().Count);
        foreach (var (name, target) in mapping)
        {
            var schemaName = target!.GetValue<string>()["#/components/schemas/".Length..];
            var schema = document["components"]!["schemas"]![schemaName]!;
            // The discriminator is required and pinned to the event name, so TypeScript can narrow on it.
            Assert.Contains("type", schema["required"]!.AsArray().Select(r => r!.GetValue<string>()));
            Assert.Equal(name, schema["properties"]!["type"]!["enum"]![0]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Closed_sets_of_values_are_string_enums()
    {
        var document = await GetDocumentAsync();
        var schemas = document["components"]!["schemas"]!;

        foreach (var route in new[] { "runbooks", "tickets" })
        {
            var parameters = document["paths"]![$"/api/clients/{{clientId}}/{route}/search"]!["get"]!["parameters"]!.AsArray();
            Assert.Equal(new[] { "keyword", "hybrid" }, Enum(parameters.First(p => p!["name"]!.GetValue<string>() == "mode")!["schema"]!));
        }

        Assert.Equal(new[] { "keyword", "hybrid" }, Enum(schemas["AnswerRequest"]!["properties"]!["mode"]!));
        Assert.Equal(new[] { "runbook", "ticket" }, Enum(schemas["SourceRef"]!["properties"]!["kind"]!));
        Assert.Equal(new[] { "openrouter", "estimate" }, Enum(schemas["AnswerEventUsageEvent"]!["properties"]!["costSource"]!));
        Assert.Equal(new[] { "model_unavailable", "timeout", "internal" }, Enum(schemas["AnswerEventErrorEvent"]!["properties"]!["code"]!));
        Assert.Equal(new[] { "keyword", "hybrid" }, Enum(schemas["HealthResponse"]!["properties"]!["searchMode"]!));
        Assert.Equal(new[] { "keyword", "hybrid" }, Enum(schemas["HealthResponse"]!["properties"]!["searchModes"]!["items"]!));
    }

    [Fact]
    public async Task The_document_has_no_server_url_or_other_machine_specific_values()
    {
        var document = await GetDocumentAsync();

        Assert.Null(document["servers"]);
    }

    private static string[] Enum(JsonNode schema) =>
        schema["enum"]!.AsArray().Where(v => v is not null).Select(v => v!.GetValue<string>()).ToArray();

    private async Task<JsonNode> GetDocumentAsync() =>
        JsonNode.Parse(await factory.CreateClient().GetStringAsync("/openapi/v1.json"))!;

    // Indented, properties in the order the generator wrote them, LF, one trailing newline.
    private static string Normalize(JsonNode document) =>
        document.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
            .Replace("\r\n", "\n").TrimEnd('\n') + "\n";
}

/// <summary>
/// The document must describe what the stream really sends: for real events, every JSON key is a documented property
/// and every required property is present. Otherwise the generated TypeScript types would lie.
/// </summary>
public class OpenApiStreamConformanceTests
{
    [Fact]
    public async Task Success_stream_events_match_their_schemas()
    {
        var chat = new ScriptedChatClient(
            ScriptedChatClient.Text("Recreate the profile [DC-1042]."), ScriptedChatClient.Usage(1200, 80, 0.00012m),
            ScriptedChatClient.Finish("stop"));
        var (document, events) = await StreamAsync(chat);

        Assert.Equal(new[] { "sources", "delta", "citation", "usage", "done" }, events.Select(e => e.Event).Distinct());
        AssertConform(document, events);
    }

    [Fact]
    public async Task Error_stream_event_matches_its_schema()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Fail(new ChatModelException("boom")));
        var (document, events) = await StreamAsync(chat);

        Assert.Equal("error", events[^1].Event);
        AssertConform(document, events);
    }

    private static async Task<(JsonNode Document, List<SseEvent> Events)> StreamAsync(ScriptedChatClient chat)
    {
        await using var factory = new ApiFactory { ScriptedChat = chat };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        var document = JsonNode.Parse(await http.GetStringAsync("/openapi/v1.json"))!;
        var events = await AnswerRequests.AnswerAsync(http, "dental-clinic",
            "How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web.");
        return (document, events);
    }

    private static void AssertConform(JsonNode document, List<SseEvent> events)
    {
        var union = document["components"]!["schemas"]!["AnswerEvent"]!;
        var schemas = document["components"]!["schemas"]!;
        foreach (var e in events)
        {
            Assert.Equal(e.Event, e.Type);
            var reference = union["discriminator"]!["mapping"]![e.Event]!.GetValue<string>();
            var schema = schemas[reference["#/components/schemas/".Length..]]!;
            var documented = schema["properties"]!.AsObject().Select(p => p.Key).ToHashSet();
            var sent = e.Data.EnumerateObject().Select(p => p.Name).ToHashSet();

            Assert.Empty(sent.Except(documented));
            Assert.Empty(schema["required"]!.AsArray().Select(r => r!.GetValue<string>()).Except(sent));
            Assert.DoesNotContain("eventName", sent);
        }
    }
}
