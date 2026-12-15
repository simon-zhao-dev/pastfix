using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace PastFix.TestSupport;

/// <summary>One server-sent event: its <c>event:</c> name and its <c>data:</c> parsed as JSON.</summary>
public sealed record SseEvent(string Event, JsonElement Data)
{
    /// <summary>The JSON's <c>type</c> discriminator (null if missing), which should equal <see cref="Event"/>.</summary>
    public string? Type => Data.TryGetProperty("type", out var type) ? type.GetString() : null;

    public string String(string property) => Data.GetProperty(property).GetString()!;
}

/// <summary>Reads a text/event-stream body into events, for assertions. Comments and ids are ignored.</summary>
public static class SseReader
{
    public static async Task<List<SseEvent>> ReadAllAsync(HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        var events = new List<SseEvent>();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await foreach (var e in ReadAsync(stream, cancellationToken))
        {
            events.Add(e);
        }

        return events;
    }

    /// <summary>Yields each event as soon as its blank line arrives, so a test can act in the middle of a stream.</summary>
    public static async IAsyncEnumerable<SseEvent> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        string? name = null;
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return new SseEvent(name ?? "message", JsonDocument.Parse(data.ToString()).RootElement.Clone());
                }

                name = null;
                data.Clear();
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                name = Value(line, "event:");
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(Value(line, "data:"));
            }
        }
    }

    // "field: value" or "field:value"; one leading space is part of the syntax, not the value.
    private static string Value(string line, string field)
    {
        var value = line[field.Length..];
        return value.StartsWith(' ') ? value[1..] : value;
    }
}
