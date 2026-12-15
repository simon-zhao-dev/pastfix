using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using PastFix.Assistant;
using PastFix.Embeddings;

namespace PastFix.Assistant.Tests;

public sealed class OpenRouterChatClientTests
{
    private const string Key = "test-key-do-not-log";

    private static readonly ChatMessage[] Messages =
    [
        new(ChatRole.System, "Answer from the sources."),
        new(ChatRole.User, "How do I reset the VPN?")
    ];

    private static string Sse(params string[] lines) => string.Join("\n\n", lines) + "\n\n";

    private static string Chunk(string? content, string? finish = null, string id = "gen-1") =>
        "data: " + JsonSerializer.Serialize(new
        {
            id,
            model = "mistralai/mistral-small-3.2-24b-instruct",
            provider = "DeepInfra",
            choices = new[] { new { delta = new { content }, finish_reason = finish } }
        });

    private static string UsageChunk(decimal? cost) =>
        "data: " + JsonSerializer.Serialize(new
        {
            id = "gen-1",
            provider = "DeepInfra",
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = 2500, completion_tokens = 250, cost }
        });

    private static (OpenRouterChatClient Client, Handler Handler) ClientFor(Handler handler) =>
        (new OpenRouterChatClient(
            new HttpClient(handler),
            new OpenRouterOptions { BaseUrl = "https://openrouter.test/api/v1", ApiKey = Key },
            ChatModels.MistralSmall32,
            AnswerSettings.Preregistered), handler);

    private static async Task<List<ChatResponseUpdate>> Collect(IChatClient client, CancellationToken ct = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Messages, null, ct))
        {
            updates.Add(update);
        }

        return updates;
    }

    [Fact]
    public async Task The_request_carries_the_pinned_settings()
    {
        var (client, handler) = ClientFor(Handler.Stream(Sse(Chunk("Hi"), "data: [DONE]")));

        await Collect(client);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://openrouter.test/api/v1/chat/completions", request.Uri);
        Assert.Equal($"Bearer {Key}", request.Authorization);
        var body = request.Body;
        Assert.Equal("mistralai/mistral-small-3.2-24b-instruct", body.GetProperty("model").GetString());
        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.True(body.GetProperty("usage").GetProperty("include").GetBoolean());
        Assert.Equal(0, body.GetProperty("temperature").GetDouble());
        Assert.Equal(7, body.GetProperty("seed").GetInt32());
        Assert.Equal(600, body.GetProperty("max_tokens").GetInt32());
        Assert.Equal(
            """{"only":["deepinfra/fp8"],"allow_fallbacks":false,"data_collection":"deny"}""",
            body.GetProperty("provider").GetRawText());
        var messages = body.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("How do I reset the VPN?", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Chunks_become_updates_and_the_last_one_carries_usage_cost_and_provider()
    {
        var (client, _) = ClientFor(Handler.Stream(Sse(
            ": OPENROUTER PROCESSING",
            Chunk("Restart "),
            ": OPENROUTER PROCESSING",
            Chunk("the VPN.", "stop"),
            UsageChunk(0.00024m),
            "data: [DONE]")));

        var updates = await Collect(client);

        Assert.Equal("Restart the VPN.", string.Concat(updates.Select(u => u.Text)));
        Assert.All(updates, u => Assert.Equal("gen-1", u.ResponseId));
        var last = updates[^1];
        Assert.Equal(ChatFinishReason.Stop, last.FinishReason);
        var usage = Assert.Single(last.Contents.OfType<UsageContent>()).Details;
        Assert.Equal(2500, usage.InputTokenCount);
        Assert.Equal(250, usage.OutputTokenCount);
        Assert.Equal(0.00024m, last.AdditionalProperties!["cost"]);
        Assert.Equal("DeepInfra", last.AdditionalProperties["provider"]);
    }

    [Fact]
    public async Task Nothing_after_done_is_read()
    {
        var (client, _) = ClientFor(Handler.Stream(Sse(Chunk("A"), "data: [DONE]", Chunk("ignored"))));

        Assert.Equal("A", string.Concat((await Collect(client)).Select(u => u.Text)));
    }

    [Fact]
    public async Task An_error_status_is_a_model_exception_with_a_short_detail()
    {
        var (client, _) = ClientFor(Handler.Answer(HttpStatusCode.Unauthorized,
            JsonSerializer.Serialize(new { error = new { message = new string('x', 500) } })));

        var ex = await Assert.ThrowsAsync<ChatModelException>(() => Collect(client));

        Assert.Contains("401", ex.Message);
        Assert.True(ex.Message.Length < 300);
        Assert.DoesNotContain(Key, ex.Message);
    }

    [Fact]
    public async Task An_error_body_with_status_200_is_a_model_exception()
    {
        var (client, _) = ClientFor(Handler.Answer(HttpStatusCode.OK,
            JsonSerializer.Serialize(new { error = new { message = "No endpoints found" } })));

        var ex = await Assert.ThrowsAsync<ChatModelException>(() => Collect(client));

        Assert.Contains("No endpoints found", ex.Message);
    }

    [Fact]
    public async Task An_error_chunk_after_some_text_fails_the_stream_but_the_text_arrived()
    {
        var (client, _) = ClientFor(Handler.Stream(Sse(
            Chunk("Restart "),
            "data: " + JsonSerializer.Serialize(new { error = new { message = "upstream failed" }, choices = new[] { new { finish_reason = "error" } } }),
            "data: [DONE]")));
        var received = new StringBuilder();

        var ex = await Assert.ThrowsAsync<ChatModelException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Messages))
            {
                received.Append(update.Text);
            }
        });

        Assert.Equal("Restart ", received.ToString());
        Assert.Contains("upstream failed", ex.Message);
    }

    [Fact]
    public async Task A_stream_that_ends_without_done_is_a_model_exception()
    {
        var (client, _) = ClientFor(Handler.Stream(Sse(Chunk("Restart "))));

        await Assert.ThrowsAsync<ChatModelException>(() => Collect(client));
    }

    [Fact]
    public async Task A_chunk_that_is_not_json_is_a_model_exception()
    {
        var (client, _) = ClientFor(Handler.Stream(Sse("data: {not json", "data: [DONE]")));

        await Assert.ThrowsAsync<ChatModelException>(() => Collect(client));
    }

    [Fact]
    public async Task Cancelling_closes_the_response_and_is_not_wrapped()
    {
        var blocking = new BlockingStream(Encoding.UTF8.GetBytes(Sse(Chunk("Restart "))));
        var content = new DisposeTrackingContent(blocking);
        var (client, _) = ClientFor(Handler.Blocking(content));
        using var cts = new CancellationTokenSource();
        var received = new List<string>();

        var task = Task.Run(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Messages, null, cts.Token))
            {
                received.Add(update.Text);
                await cts.CancelAsync();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["Restart "], received);
        Assert.True(content.Disposed, "the response must be disposed so the connection ends");
    }

    [Fact]
    public async Task A_connection_error_while_opening_the_body_is_a_model_exception()
    {
        var (client, _) = ClientFor(Handler.Failing(() => new ThrowingContent(new HttpRequestException("reset"))));

        await Assert.ThrowsAsync<ChatModelException>(() => Collect(client));
    }

    [Fact]
    public async Task An_error_that_is_null_is_not_an_error()
    {
        var (client, _) = ClientFor(Handler.Stream(Sse(
            "data: " + JsonSerializer.Serialize(new { error = (object?)null, id = "gen-1", choices = new[] { new { delta = new { content = "ok" } } } }),
            "data: [DONE]")));

        Assert.Equal("ok", string.Concat((await Collect(client)).Select(u => u.Text)));
    }

    [Fact]
    public async Task A_length_finish_reason_is_passed_on()
    {
        var (client, _) = ClientFor(Handler.Stream(Sse(Chunk("cut", "length"), "data: [DONE]")));

        Assert.Equal(ChatFinishReason.Length, (await Collect(client))[^1].FinishReason);
    }

    [Fact]
    public async Task Without_a_key_the_client_refuses_before_sending()
    {
        var handler = Handler.Stream("");
        var client = new OpenRouterChatClient(new HttpClient(handler), new OpenRouterOptions(),
            ChatModels.MistralSmall32, AnswerSettings.Preregistered);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Collect(client));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Only_the_known_slug_is_a_chat_model()
    {
        Assert.Same(ChatModels.MistralSmall32, ChatModels.ForName("mistralai/mistral-small-3.2-24b-instruct"));
        Assert.Equal("mistral-small-3.2-24b-instruct", ChatModels.MistralSmall32.Slug);
        var ex = Assert.Throws<InvalidOperationException>(() => ChatModels.ForName("gpt-5"));
        Assert.Contains("mistralai/mistral-small-3.2-24b-instruct", ex.Message);
    }

    /// <summary>Content that records when the response (which owns it) is disposed; the reader's own stream can't show that.</summary>
    private sealed class DisposeTrackingContent(Stream stream) : StreamContent(stream)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingContent(Exception exception) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.FromException(exception);

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => Task.FromException<Stream>(exception);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class BlockingStream(byte[] first) : Stream
    {
        private bool _gaveFirst;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_gaveFirst)
            {
                _gaveFirst = true;
                first.CopyTo(buffer.Span);
                return first.Length;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>An HTTP handler standing in for OpenRouter: records each request and answers as told.</summary>
    private sealed class Handler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Uri, string? Authorization, JsonElement Body)> Requests { get; } = [];

        public static Handler Stream(string sse) =>
            new(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            });

        public static Handler Answer(HttpStatusCode status, string json) =>
            new(() => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });

        public static Handler Blocking(HttpContent content) =>
            new(() =>
            {
                content.Headers.ContentType = new("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });

        public static Handler Failing(Func<HttpContent> content) =>
            new(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), JsonDocument.Parse(body).RootElement.Clone()));
            return answer();
        }
    }
}
