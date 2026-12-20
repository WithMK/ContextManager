using ContextManager.Api;
using ContextManager.Infrastructure;
using Microsoft.AspNetCore.Builder;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace ContextManager.Tests;

public sealed class LlamaTests
{
    private const string Chat = "/v1/chat/completions";
    private static readonly object Request = new
    {
        model = "local-chat",
        messages = new[] { new { role = "user", content = "열람 신청 코드는?" } },
        stream = false,
        session_id = "client-private",
        max_tokens = 128,
        temperature = 0.2
    };
    private const string Valid = """
        {"choices":[{"message":{"role":"assistant","content":"별빛나루 [S1]","reasoning_content":"private-thought"},
          "finish_reason":"stop"}],"usage":{"prompt_tokens":123,"completion_tokens":24}}
        """;

    [Fact]
    public async Task TranslatesOnlyAllowedFieldsAndReturnsActualUsage()
    {
        var model = new Model();
        await using var server = await Start(model);
        using var client = Connect(server);
        var models = await client.GetFromJsonAsync<JsonElement>("/v1/models");
        Assert.Equal("local-chat", models.GetProperty("data")[0].GetProperty("id").GetString());
        using var result = await client.PostAsJsonAsync(Chat, Request);
        result.EnsureSuccessStatusCode();
        var body = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("local-chat", body.GetProperty("model").GetString());
        Assert.Equal("별빛나루 [S1]", body.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(147, body.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        Assert.DoesNotContain("private-thought", body.ToString());
        Assert.Equal(1, model.Count);
        Assert.Equal("qwen3-4b", model.Last.GetProperty("model").GetString());
        Assert.Equal("열람 신청 코드는?", model.Last.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal(128, model.Last.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.2, model.Last.GetProperty("temperature").GetDouble());
        Assert.False(model.Last.GetProperty("stream").GetBoolean());
        Assert.False(model.Last.TryGetProperty("session_id", out _));
    }

    [Fact]
    public async Task MissingModelOrLoadingPreventsForwardingAndRecovers()
    {
        var model = new Model { Healthy = false };
        await using var server = await Start(model);
        using var client = Connect(server);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/ready")).StatusCode);
        model.Healthy = true;
        model.ModelId = "other";
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync(Chat, Request)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/v1/models")).GetProperty("data").EnumerateArray());
        Assert.Equal(0, model.Count);
        model.ModelId = "qwen3-4b";
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/ready")).StatusCode);
    }

    [Theory]
    [InlineData(200, "{}", 502, "invalid_model_response")]
    [InlineData(200, "not-json", 502, "invalid_model_response")]
    [InlineData(200, """{"choices":[{"message":{"role":"assistant","content":" "},"finish_reason":"stop"}]}""", 502, "invalid_model_response")]
    [InlineData(200, """{"choices":[{"message":{"role":"assistant","content":"x","tool_calls":[{}]},"finish_reason":"stop"}]}""", 502, "invalid_model_response")]
    [InlineData(400, """{"error":{"type":"exceed_context_size_error","message":"private-input"}}""", 400, "context_length_exceeded")]
    [InlineData(400, "private-input", 400, "model_rejected_request")]
    [InlineData(401, "private-input", 503, "model_unavailable")]
    [InlineData(429, "private-input", 429, "model_busy")]
    [InlineData(504, "private-input", 504, "model_timeout")]
    public async Task MapsErrorsWithoutRetryOrRawContent(int upstream, string raw, int expected, string code)
    {
        var model = new Model { Status = upstream, Body = raw };
        await using var server = await Start(model);
        using var client = Connect(server);
        using var result = await client.PostAsJsonAsync(Chat, Request);
        Assert.Equal(expected, (int)result.StatusCode);
        var body = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain("private-input", body.ToString());
        Assert.Equal(1, model.Count);
    }

    [Fact]
    public async Task SecondRequestIsNotQueuedAndSlotIsReusable()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model { Hold = release.Task };
        await using var server = await Start(model);
        using var client = Connect(server);
        var first = client.PostAsJsonAsync(Chat, Request);
        try
        {
            await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await client.PostAsJsonAsync(Chat, Request).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
            Assert.Equal(1, model.Count);
        }
        finally
        {
            release.SetResult();
        }
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Chat, Request)).StatusCode);
        Assert.Equal(2, model.Count);
    }

    private static async Task<WebApplication> Start(Model model)
    {
        var upstream = new HttpClient(model) { BaseAddress = new Uri("http://127.0.0.1:18081/") };
        upstream.DefaultRequestHeaders.Authorization = new("Bearer", "upstream-key");
        var backend = new LlamaBackend(upstream, new LlamaOptions { Model = "qwen3-4b" });
        var server = ApiServer.Build(new ServerOptions(0, "frontend-key"), backend);
        server.Lifetime.ApplicationStopped.Register(upstream.Dispose);
        await server.StartAsync();
        return server;
    }

    private static HttpClient Connect(WebApplication server)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri(Assert.Single(server.Urls)) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", "frontend-key");
        return client;
    }

    private sealed class Model : HttpMessageHandler
    {
        public bool Healthy { get; set; } = true;
        public string ModelId { get; set; } = "qwen3-4b";
        public int Status { get; init; } = 200;
        public string Body { get; init; } = Valid;
        public int Count { get; private set; }
        public JsonElement Last { get; private set; }
        public Task Hold { get; init; } = Task.CompletedTask;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("upstream-key", request.Headers.Authorization?.Parameter);
            if (request.RequestUri?.AbsolutePath == "/health")
                return new HttpResponseMessage { Content = JsonContent.Create(new { status = Healthy ? "ok" : "loading" }) };
            if (request.RequestUri?.AbsolutePath == "/v1/models")
                return new HttpResponseMessage { Content = JsonContent.Create(new { data = new[] { new { id = ModelId } } }) };
            Assert.Equal(Chat, request.RequestUri?.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Last = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Count++;
            Entered.TrySetResult();
            await Hold.WaitAsync(token);
            return new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(Body) };
        }
    }
}
