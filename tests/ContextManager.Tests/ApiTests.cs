using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ContextManager.Api;
using ContextManager.Core;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace ContextManager.Tests;

public sealed class ApiTests
{
    private const string Chat = "/v1/chat/completions";
    private const string Key = "integration-test-only";
    private const string PrivateText = "검증용 비공개 질문";
    private static readonly object Request = new
    {
        model = "local-chat",
        messages = new[]
        {
            new { role = "system", content = "근거를 인용하세요." },
            new { role = "user", content = PrivateText }
        },
        max_tokens = 256,
        temperature = 0.2,
        stream = false,
        session_id = "test-session"
    };

    [Fact]
    public async Task UnconfiguredServerIsAliveButCannotGenerate()
    {
        await using var server = await StartAsync(new UnconfiguredBackend());
        using var client = Client(server);
        var health = await client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal("ok", health.GetProperty("status").GetString());
        Assert.Equal("ContextManager", health.GetProperty("service").GetString());
        await CheckError(await client.GetAsync("/ready"), 503, "model_unavailable");
        var models = await client.GetFromJsonAsync<JsonElement>("/v1/models");
        Assert.Empty(models.GetProperty("data").EnumerateArray());
        await CheckError(await client.PostAsJsonAsync(Chat, Request), 503, "model_unavailable");
    }

    [Fact]
    public async Task OptionalBearerAppliesToStatusAndGeneration()
    {
        var backend = new TestBackend();
        await using var server = await StartAsync(backend, Key);
        using var client = Client(server);
        await CheckError(await client.GetAsync("/health"), 401, "invalid_api_key");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        await CheckError(await client.PostAsJsonAsync(Chat, Request), 401, "invalid_api_key");
        Assert.Null(backend.Received);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Chat, Request)).StatusCode);
    }

    [Fact]
    public async Task OrchestraEnvelopePreservesRequestAndReturnsUsage()
    {
        var backend = new TestBackend();
        await using var server = await StartAsync(backend);
        using var client = Client(server);
        var models = await client.GetFromJsonAsync<JsonElement>("/v1/models");
        Assert.Equal("local-chat", models.GetProperty("data")[0].GetProperty("id").GetString());
        using var response = await client.PostAsJsonAsync(Chat, Request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("chat.completion", body.GetProperty("object").GetString());
        Assert.Equal("local-chat", body.GetProperty("model").GetString());
        var choice = body.GetProperty("choices")[0];
        Assert.Equal("assistant", choice.GetProperty("message").GetProperty("role").GetString());
        Assert.Equal("테스트 답변 [S1]", choice.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("stop", choice.GetProperty("finish_reason").GetString());
        Assert.Equal(15, body.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        Assert.Equal(10, body.GetProperty("usage").GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(5, body.GetProperty("usage").GetProperty("completion_tokens").GetInt32());
        Assert.DoesNotContain("test-session", body.ToString());
        Assert.NotNull(backend.Received);
        Assert.Equal("test-session", backend.Received.SessionId);
        Assert.Equal(256, backend.Received.MaxTokens);
        Assert.Equal(0.2, backend.Received.Temperature);
        Assert.Equal(PrivateText, backend.Received.Messages[1].Content);
    }

    [Fact]
    public async Task MinimalRequestUsesDefaultsAndDoesNotReinjectHistory()
    {
        var backend = new TestBackend { Finish = "length" };
        await using var server = await StartAsync(backend);
        using var client = Client(server);
        using var first = await client.PostAsJsonAsync(Chat, Request);
        first.EnsureSuccessStatusCode();
        using var response = await client.PostAsJsonAsync(Chat, new
        {
            model = "local-chat", messages = new[] { new { role = "user", content = "두 번째 질문" } }
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("length", body.GetProperty("choices")[0].GetProperty("finish_reason").GetString());
        Assert.NotNull(backend.Received);
        Assert.Equal(1200, backend.Received.MaxTokens);
        Assert.False(backend.Received.Stream);
        Assert.Null(backend.Received.SessionId);
        Assert.Single(backend.Received.Messages);
    }

    [Theory]
    [InlineData("{", "invalid_json")]
    [InlineData("null", "invalid_request")]
    [InlineData("{}", "invalid_request")]
    [InlineData("""{"model":"local-chat","messages":[null]}""", "invalid_request")]
    [InlineData("""{"model":"local-chat","messages":[]}""", "invalid_request")]
    [InlineData("""{"model":"local-chat","messages":[{"role":"tool","content":"x"}]}""", "invalid_request")]
    [InlineData("""{"model":"local-chat","messages":[{"role":"user","content":" "}]}""", "invalid_request")]
    [InlineData("""{"model":"local-chat","messages":[{"role":"user","content":"x"}],"stream":true}""", "stream_not_supported")]
    [InlineData("""{"model":"local-chat","messages":[{"role":"user","content":"x"}],"max_tokens":0}""", "invalid_request")]
    [InlineData("""{"model":"local-chat","messages":[{"role":"user","content":"x"}],"temperature":2.5}""", "invalid_request")]
    [InlineData("""{"model":"a","model":"b"}""", "invalid_json")]
    [InlineData("""{"tools":[]}""", "invalid_json")]
    public async Task RejectInvalidInputBeforeBackend(string json, string code)
    {
        var backend = new TestBackend();
        await using var server = await StartAsync(backend);
        using var client = Client(server);
        await CheckError(await client.PostAsync(Chat, new StringContent(json, Encoding.UTF8, "application/json")), 400, code);
        Assert.Null(backend.Received);
    }

    [Fact]
    public async Task RejectWrongModelMediaTypeAndLargeBody()
    {
        var backend = new TestBackend();
        await using var server = await StartAsync(backend);
        using var client = Client(server);
        await CheckError(await client.PostAsync(Chat, new StringContent("text")), 415, "unsupported_media_type");
        var tooLarge = new StringContent(new string('x', ApiServer.MaxBodyBytes + 1), Encoding.UTF8, "application/json");
        await CheckError(await client.PostAsync(Chat, tooLarge), 413, "request_too_large");
        await CheckError(await client.PostAsJsonAsync(Chat, new
        {
            model = "unknown", messages = new[] { new { role = "user", content = "x" } }
        }), 404, "model_not_found");
        Assert.Null(backend.Received);
    }

    [Theory]
    [InlineData("timeout", 504, "model_timeout")]
    [InlineData("error", 503, "model_unavailable")]
    [InlineData("tool_calls", 502, "invalid_model_response")]
    public async Task FailureIsNotReportedAsSuccessfulCompletion(string failure, int status, string code)
    {
        await using var server = await StartAsync(new TestBackend { Finish = failure });
        using var client = Client(server);
        await CheckError(await client.PostAsJsonAsync(Chat, Request), status, code);
    }

    private static async Task CheckError(HttpResponseMessage response, int status, string code)
    {
        using (response)
        {
            Assert.Equal(status, (int)response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetString());
            Assert.False(body.TryGetProperty("choices", out _));
            Assert.DoesNotContain(PrivateText, body.ToString());
            Assert.DoesNotContain("test-session", body.ToString());
        }
    }

    private static async Task<WebApplication> StartAsync(IChatBackend backend, string? key = null)
    {
        var server = ApiServer.Build(new ServerOptions(0, key), backend);
        await server.StartAsync();
        return server;
    }

    private static HttpClient Client(WebApplication server)
    {
        var url = Assert.Single(server.Urls);
        Assert.StartsWith("http://127.0.0.1:", url);
        return new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(url) };
    }

    private sealed class TestBackend : IChatBackend
    {
        public string Finish { get; init; } = "stop";
        public ChatRequest? Received { get; private set; }
        public IReadOnlyList<string> Models => ["local-chat"];
        public Task<bool> IsReadyAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool?> IsIdleAsync(CancellationToken cancellationToken) => Task.FromResult<bool?>(true);
        public Task<ContextBudget> MeasureAsync(ChatRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new ContextBudget(8192, 10, request.MaxTokens, 256));

        public Task<ChatResult> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
        {
            Received = request;
            return Finish switch
            {
                "timeout" => throw new TimeoutException(),
                "error" => throw new HttpRequestException(PrivateText),
                _ => Task.FromResult(new ChatResult("테스트 답변 [S1]", Finish, new TokenUsage(10, 5)))
            };
        }
    }
}
