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
    private const string Preview = "/v1/context/preview";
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
        Assert.True(model.Last.GetProperty("stream").GetBoolean());
        Assert.True(model.Last.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(model.Last.TryGetProperty("session_id", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InternalStreamMustFinishBeforeReturningText(bool finished)
    {
        var body = """
            data: {"choices":[{"delta":{"role":"assistant","content":"별빛","reasoning_content":"private"}}]}

            data: {"choices":[{"delta":{"content":"나루"},"finish_reason":"stop"}]}

            data: {"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":3}}

            """;
        var model = new Model { Stream = true, Body = body + (finished ? "\ndata: [DONE]\n" : "") };
        await using var server = await Start(model);
        using var client = Connect(server);
        using var result = await client.PostAsJsonAsync(Chat, Request);
        var response = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain("private", response.ToString());
        if (finished)
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("별빛나루", response.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
            Assert.Equal(13, response.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadGateway, result.StatusCode);
            Assert.DoesNotContain("별빛", response.ToString());
        }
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

    [Theory]
    [InlineData("")]
    [InlineData("llamacpp:requests_processing 0")]
    [InlineData("llamacpp:requests_processing 1\nllamacpp:requests_deferred 0")]
    [InlineData("llamacpp:requests_processing 0\nllamacpp:requests_deferred 1")]
    [InlineData("llamacpp:requests_processing 0\nllamacpp:requests_deferred NaN")]
    [InlineData("llamacpp:requests_processing 0\nllamacpp:requests_deferred 0\nllamacpp:requests_deferred 0")]
    public async Task StartupRequiresProofThatNoOldJobRemains(string metrics)
    {
        var model = new Model();
        var idle = model.Metrics;
        model.Metrics = metrics;
        await using var server = await Start(model);
        using var client = Connect(server);
        Assert.Equal("recovering", await State(client));
        using var denied = await client.PostAsJsonAsync(Chat, Request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, denied.StatusCode);
        Assert.Contains("model_recovering", await denied.Content.ReadAsStringAsync());
        Assert.Equal(0, model.Count);
        model.Metrics = idle;
        Assert.Equal("available", await State(client));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Chat, Request)).StatusCode);
    }

    [Fact]
    public async Task CancellationUsesPrivateKeyAndDoesNotAssumeUpstreamStopped()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new Model { Hold = release.Task };
        var idle = model.Metrics;
        await using var server = await Start(model);
        using var owner = Connect(server);
        using var other = Connect(server);
        var key = Guid.NewGuid().ToString("N");
        owner.DefaultRequestHeaders.Add("X-CM-Cancel-Token", key);
        other.DefaultRequestHeaders.Add("X-CM-Cancel-Token", Guid.NewGuid().ToString("N"));
        var first = owner.PostAsJsonAsync(Chat, Request);
        try
        {
            await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("busy", await State(other));
            Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync("/v1/cancel", null)).StatusCode);
            Assert.False(first.IsCompleted);
            model.Metrics = "llamacpp:requests_processing 1\nllamacpp:requests_deferred 0";
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsync("/v1/cancel", null)).StatusCode);
            using var stopped = await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.Conflict, stopped.StatusCode);
            Assert.Contains("generation_cancelled", await stopped.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync("/v1/cancel", null)).StatusCode);
            Assert.Equal("recovering", await State(other));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await other.PostAsJsonAsync(Chat, Request)).StatusCode);
            Assert.Equal(1, model.Count);
        }
        finally { release.TrySetResult(); }
        model.Metrics = idle;
        Assert.Equal("available", await State(other));
        Assert.Equal(HttpStatusCode.OK, (await other.PostAsJsonAsync(Chat, Request)).StatusCode);
    }

    [Fact]
    public async Task TimeoutBlocksUntilBackendIsIdleAndHealthy()
    {
        var model = new Model { Status = 504 };
        await using var server = await Start(model);
        using var client = Connect(server);
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await client.PostAsJsonAsync(Chat, Request)).StatusCode);
        model.Healthy = false;
        Assert.Equal("unavailable", await State(client));
        model.Healthy = true;
        var idle = model.Metrics;
        model.Metrics = "";
        Assert.Equal("recovering", await State(client));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync(Chat, Request)).StatusCode);
        Assert.Equal(1, model.Count);
        model.Metrics = idle;
        Assert.Equal("available", await State(client));
    }

    [Fact]
    public async Task StatusAndCancellationRequireAuthAndValidHeaders()
    {
        var model = new Model();
        await using var server = await Start(model);
        using var client = Connect(server);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/v1/cancel", null)).StatusCode);
        client.DefaultRequestHeaders.Add("X-CM-Cancel-Token", "session");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Chat, Request)).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/v1/cancel", null)).StatusCode);
        Assert.Equal(0, model.Count);
    }

    [Fact]
    public async Task PreviewCountsFullTemplateAndRealRequestRechecksWindow()
    {
        var model = new Model { PromptSize = 6736 };
        await using var server = await Start(model);
        using var client = Connect(server);
        var input = new
        {
            model = "local-chat", session_id = "private-session",
            messages = new[]
            {
                new { role = "system", content = "출처를 명시하세요." },
                new { role = "user", content = "앞선 질문" },
                new { role = "assistant", content = "답변" },
                new { role = "user", content = "현재 질문과 근거 [D1]" }
            }
        };
        using var preview = await client.PostAsJsonAsync(Preview, input);
        preview.EnsureSuccessStatusCode();
        var body = await preview.Content.ReadFromJsonAsync<JsonElement>();
        var budget = body.GetProperty("budget");
        Assert.True(budget.GetProperty("fits").GetBoolean());
        Assert.Equal(8192, budget.GetProperty("context_window").GetInt32());
        Assert.Equal(6736, budget.GetProperty("input_limit").GetInt32());
        Assert.Equal(6736, budget.GetProperty("prompt_tokens").GetInt32());
        Assert.Equal(1200, budget.GetProperty("reserved_completion_tokens").GetInt32());
        Assert.Equal(256, budget.GetProperty("safety_margin_tokens").GetInt32());
        Assert.Equal(0, budget.GetProperty("remaining_tokens").GetInt32());
        Assert.DoesNotContain("private-session", body.ToString());
        Assert.DoesNotContain("D1", body.ToString());
        Assert.Equal(0, model.Count);
        Assert.Equal(4, model.TemplateInput.GetProperty("messages").GetArrayLength());
        Assert.Equal("현재 질문과 근거 [D1]", model.TemplateInput.GetProperty("messages")[3].GetProperty("content").GetString());

        model.Window--;
        using var denied = await client.PostAsJsonAsync(Chat, input);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var error = (await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal("context_length_exceeded", error.GetProperty("code").GetString());
        Assert.Equal(1, error.GetProperty("budget").GetProperty("excess_tokens").GetInt32());
        Assert.Equal(0, model.Count);
        model.Window++;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(Chat, input)).StatusCode);
        Assert.Equal(1, model.Count);
        Assert.Equal(3, model.Measurements);
        Assert.Equal(model.TemplateInput.GetProperty("messages").ToString(), model.Last.GetProperty("messages").ToString());
        Assert.Equal(1200, model.Last.GetProperty("max_tokens").GetInt32());
    }

    [Theory]
    [InlineData("/props", 1, 8192, 100)]
    [InlineData("/apply-template", 1, 8192, 100)]
    [InlineData("/tokenize", 1, 8192, 100)]
    [InlineData(null, 1, 8192, 0)]
    [InlineData(null, 2, 8192, 100)]
    [InlineData(null, 1, 0, 100)]
    public async Task NeverGuessAnUnknownTokenCount(string? broken, int slots, int window, int size)
    {
        var model = new Model { BrokenPath = broken, Slots = slots, Window = window, PromptSize = size };
        await using var server = await Start(model);
        using var client = Connect(server);
        using var response = await client.PostAsJsonAsync(Chat, Request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var result = await response.Content.ReadAsStringAsync();
        Assert.Contains("context_unavailable", result);
        Assert.DoesNotContain("private defect", result);
        Assert.Equal(0, model.Count);
    }

    [Fact]
    public async Task HugeOutputReservationCannotOverflowOrTriggerGeneration()
    {
        var model = new Model();
        await using var server = await Start(model);
        using var client = Connect(server);
        var input = new { model = "local-chat", max_tokens = int.MaxValue,
            messages = new[] { new { role = "user", content = "question" } } };
        using var preview = await client.PostAsJsonAsync(Preview, input);
        var budget = (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("budget");
        Assert.False(budget.GetProperty("fits").GetBoolean());
        Assert.Equal(0, budget.GetProperty("input_limit").GetInt32());
        Assert.Equal((long)int.MaxValue + 123 + 256 - 8192, budget.GetProperty("excess_tokens").GetInt64());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Chat, input)).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Preview, input)).StatusCode);
        Assert.Equal(0, model.Count);
    }

    private static async Task<string?> State(HttpClient client)
    {
        var status = await client.GetFromJsonAsync<JsonElement>("/v1/status");
        Assert.Equal(2, status.EnumerateObject().Count());
        var state = status.GetProperty("status").GetString();
        Assert.Equal(state == "available", status.GetProperty("available").GetBoolean());
        return state;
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
        public bool Stream { get; init; }
        public int Window { get; set; } = 8192;
        public int Slots { get; set; } = 1;
        public int PromptSize { get; set; } = 123;
        public string? BrokenPath { get; init; }
        public int Measurements { get; private set; }
        public JsonElement TemplateInput { get; private set; }
        public int Count { get; private set; }
        public JsonElement Last { get; private set; }
        public Task Hold { get; init; } = Task.CompletedTask;
        public string Metrics { get; set; } = "llamacpp:requests_processing 0\nllamacpp:requests_deferred 0\n";
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("upstream-key", request.Headers.Authorization?.Parameter);
            if (BrokenPath != null && request.RequestUri?.AbsolutePath == BrokenPath)
                return new HttpResponseMessage { Content = new StringContent("private defect") };
            if (request.RequestUri?.AbsolutePath == "/props")
                return new HttpResponseMessage { Content = JsonContent.Create(new
                {
                    default_generation_settings = new { n_ctx = Window },
                    total_slots = Slots
                }) };
            if (request.RequestUri?.AbsolutePath == "/apply-template")
            {
                TemplateInput = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                Assert.Equal("qwen3-4b", TemplateInput.GetProperty("model").GetString());
                Assert.True(TemplateInput.GetProperty("add_generation_prompt").GetBoolean());
                Assert.False(TemplateInput.TryGetProperty("session_id", out _));
                return new HttpResponseMessage { Content = JsonContent.Create(new { prompt = "<user>질문<assistant>" }) };
            }
            if (request.RequestUri?.AbsolutePath == "/tokenize")
            {
                Measurements++;
                var input = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                Assert.True(input.GetProperty("add_special").GetBoolean());
                Assert.True(input.GetProperty("parse_special").GetBoolean());
                Assert.Equal("<user>질문<assistant>", input.GetProperty("content").GetString());
                return new HttpResponseMessage { Content = JsonContent.Create(new { tokens = new int[PromptSize] }) };
            }
            if (request.RequestUri?.AbsolutePath == "/metrics")
                return new HttpResponseMessage { Content = new StringContent(Metrics) };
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
            return new HttpResponseMessage((HttpStatusCode)Status)
            {
                Content = new StringContent(Body, System.Text.Encoding.UTF8, Stream ? "text/event-stream" : "application/json")
            };
        }
    }
}
