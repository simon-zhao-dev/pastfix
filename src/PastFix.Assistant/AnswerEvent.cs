using System.Text.Json.Serialization;

namespace PastFix.Assistant;

/// <summary>
/// One server-sent event of an answer. Each one is sent as <c>event: &lt;name&gt;</c> and one line of JSON that also
/// carries <c>type</c> (the same name), so the browser can treat the events as one discriminated union. A stream is
/// <c>sources</c>, then <c>delta</c> and <c>citation</c> events, then <c>usage</c> and <c>done</c>, or it ends early
/// with one <c>error</c>. It always ends with exactly one <c>done</c> or one <c>error</c>.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SourcesEvent), SourcesEvent.Name)]
[JsonDerivedType(typeof(DeltaEvent), DeltaEvent.Name)]
[JsonDerivedType(typeof(CitationEvent), CitationEvent.Name)]
[JsonDerivedType(typeof(UsageEvent), UsageEvent.Name)]
[JsonDerivedType(typeof(DoneEvent), DoneEvent.Name)]
[JsonDerivedType(typeof(ErrorEvent), ErrorEvent.Name)]
public abstract record AnswerEvent
{
    /// <summary>The SSE event name, the same as the JSON <c>type</c>.</summary>
    [JsonIgnore]
    public abstract string EventName { get; }
}

/// <summary>
/// First, once: what was sent to the model. No text: the sources panel loads it from the runbook and ticket routes.
/// <paramref name="AnswerId"/> is the usage row's ID.
/// </summary>
public sealed record SourcesEvent(Guid AnswerId, string Mode, IReadOnlyList<SourceRef> Sources) : AnswerEvent
{
    public const string Name = "sources";

    [JsonIgnore]
    public override string EventName => Name;
}

/// <summary>
/// A source as the browser sees it. <paramref name="Kind"/> is "runbook" or "ticket"; <paramref name="Section"/>
/// (the heading) and <paramref name="RunbookId"/> are set for runbooks, <paramref name="TicketId"/> for tickets.
/// </summary>
public sealed record SourceRef(
    string Id,
    string Kind,
    string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Section,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RunbookId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TicketId);

/// <summary>
/// Answer text, already filtered: valid citations in canonical form, invalid ones and the refusal marker removed, and
/// other clients' ticket IDs in prose replaced.
/// </summary>
public sealed record DeltaEvent(string Text) : AnswerEvent
{
    public const string Name = "delta";

    [JsonIgnore]
    public override string EventName => Name;
}

/// <summary>The first time each valid source ID is cited. Only these IDs may become citation links.</summary>
public sealed record CitationEvent(string Id) : AnswerEvent
{
    public const string Name = "citation";

    [JsonIgnore]
    public override string EventName => Name;
}

/// <summary>Once, after the model finishes. The counts are null when the model sent no usage.</summary>
/// <param name="CostSource">"openrouter" or "estimate"; null when there is no cost.</param>
public sealed record UsageEvent(string Model, int? InputTokens, int? OutputTokens, decimal? CostUsd, string? CostSource) : AnswerEvent
{
    public const string Name = "usage";

    [JsonIgnore]
    public override string EventName => Name;
}

/// <summary>
/// Last on success. <paramref name="DroppedCitations"/> counts citations removed because they matched no source sent;
/// <paramref name="RemovedIds"/> counts other clients' ticket IDs removed from the prose (<see cref="ForeignIdGuard"/>).
/// </summary>
public sealed record DoneEvent(bool Refused, bool Truncated, int DroppedCitations, int RemovedIds, int FirstTokenMs, int TotalMs) : AnswerEvent
{
    public const string Name = "done";

    [JsonIgnore]
    public override string EventName => Name;
}

/// <summary>Last on failure. <paramref name="Message"/> is written to be safe to show.</summary>
/// <param name="Code">One of <see cref="AnswerErrorCodes"/>.</param>
public sealed record ErrorEvent(string Code, string Message) : AnswerEvent
{
    public const string Name = "error";

    [JsonIgnore]
    public override string EventName => Name;
}

/// <summary>The codes an <see cref="ErrorEvent"/> (and the usage row's error_code) can carry.</summary>
public static class AnswerErrorCodes
{
    public const string ModelUnavailable = "model_unavailable";
    public const string Timeout = "timeout";
    public const string Internal = "internal";
}
