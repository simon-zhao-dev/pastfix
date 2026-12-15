using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using PastFix.Assistant;

namespace PastFix.Api;

/// <summary>
/// The OpenAPI document served at /openapi/v1.json. It is committed as web/openapi/pastfix-api.json and the Angular
/// app generates its types from it, so it must be the same on every machine (no server URLs, no timestamps) and its
/// types must be the ones the browser can use: numbers as numbers, closed sets as string unions, events as one union.
/// </summary>
public static class OpenApiSetup
{
    public static IServiceCollection AddPastFixOpenApi(this IServiceCollection services)
    {
        // Numbers are numbers on the wire. The web default also reads them from strings, which the generator would
        // document as "integer or string" (and TypeScript would type as number | string).
        services.Configure<JsonOptions>(o => o.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);

        services.AddOpenApi(options =>
        {
            // The generator adds the host it was called on, which differs per machine and per test run.
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Servers = null;
                document.Info.Title = "PastFix API";
                document.Info.Version = "v1";
                // The generator tags every operation with the assembly name, which says nothing to a client.
                document.Tags = null;
                Describe(document.Components!.Schemas!);
                DescribeOperations(document);
                return Task.CompletedTask;
            });
        });
        return services;
    }

    // The model types use plain strings (the core library has no enums), so the closed sets are stated here.
    private static readonly string[] Modes = ["keyword", "hybrid"];

    private static void Describe(IDictionary<string, IOpenApiSchema> schemas)
    {
        // The generator emits anyOf. oneOf says "exactly one of these", which is what a discriminator means.
        var union = (OpenApiSchema)schemas[nameof(AnswerEvent)];
        union.OneOf = union.AnyOf;
        union.AnyOf = null;
        union.Type = null;
        union.Required = null;

        // The generator names each event after the union: AnswerEventSourcesEvent, AnswerEventDeltaEvent, ...
        foreach (var name in schemas.Keys.Where(k => k.StartsWith(nameof(AnswerEvent), StringComparison.Ordinal) && k != nameof(AnswerEvent)))
        {
            var schema = (OpenApiSchema)schemas[name];
            schema.Type = JsonSchemaType.Object;
            // type is always sent, so TypeScript can narrow the union on it.
            schema.Required!.Add("type");
        }

        SetEnum(schemas, "AnswerRequest", "mode", Modes);
        SetEnum(schemas, nameof(SourceRef), "kind", ["runbook", "ticket"]);
        SetEnum(schemas, "AnswerEventUsageEvent", "costSource", ["openrouter", "estimate"]);
        SetEnum(schemas, "AnswerEventErrorEvent", "code",
            [AnswerErrorCodes.ModelUnavailable, AnswerErrorCodes.Timeout, AnswerErrorCodes.Internal]);
        SetEnum(schemas, nameof(HealthResponse), "searchMode", Modes);
        ((OpenApiSchema)((OpenApiSchema)schemas[nameof(HealthResponse)].Properties!["searchModes"]).Items!).Enum = Values(Modes);

        SetEnum(schemas, "AnswerEventSourcesEvent", "mode", Modes);

        // The question is always needed (the handler answers a missing one with a 400); the mode may be left out.
        ((OpenApiSchema)schemas["AnswerRequest"].Properties!["question"]).Type = JsonSchemaType.String;
        ((OpenApiSchema)schemas["AnswerRequest"]).Required = new HashSet<string> { "question" };
        // The sources leave out the fields that do not apply to them.
        Optional(schemas, "AnswerRequest", "mode");
        Optional(schemas, nameof(SourceRef), "section", "runbookId", "ticketId");
    }

    private static void DescribeOperations(OpenApiDocument document)
    {
        foreach (var item in document.Paths.Values)
        {
            foreach (var operation in item.Operations!.Values)
            {
                operation.Tags?.Clear();
                // ?mode= on the search routes.
                foreach (var parameter in operation.Parameters?.Where(p => p.Name == "mode") ?? [])
                {
                    ((OpenApiSchema)parameter.Schema!).Enum = Values(Modes);
                }
            }
        }

        // The handler takes the body as nullable (a missing body is a 400 the handler words itself), which the generator
        // writes as "null or AnswerRequest". Clients always send one, so the document says so.
        var answers = document.Paths["/api/clients/{clientId}/answers"].Operations![HttpMethod.Post];
        ((OpenApiRequestBody)answers.RequestBody!).Required = true;
        answers.RequestBody.Content!["application/json"].Schema = new OpenApiSchemaReference(nameof(AnswerRequest), document);
    }

    private static IList<JsonNode> Values(string[] values) => values.Select(v => (JsonNode)JsonValue.Create(v)!).ToList();

    private static void SetEnum(IDictionary<string, IOpenApiSchema> schemas, string schema, string property, string[] values)
    {
        var target = (OpenApiSchema)schemas[schema].Properties![property];
        target.Enum = Values(values);
        if (target.Type is { } type && type.HasFlag(JsonSchemaType.Null))
        {
            // A nullable value is one of the names or null; without this, null would not be allowed by the enum.
            target.Enum.Add(null!);
        }
    }

    private static void Optional(IDictionary<string, IOpenApiSchema> schemas, string schema, params string[] properties)
    {
        foreach (var property in properties)
        {
            ((OpenApiSchema)schemas[schema]).Required!.Remove(property);
        }
    }
}
