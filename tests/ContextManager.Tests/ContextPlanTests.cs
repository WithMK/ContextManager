using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ContextManager.Api;
using ContextManager.Core;
using Xunit;

namespace ContextManager.Tests;

public sealed class ContextPlanTests
{
    private const string Path = "/v2/context/plan";
    private static readonly PlanRequest Example = new("local-chat", "그럼 복구 조건은?",
        System: "현재 제공한 근거만 인용하세요.", Constraints: ["PLC를 바꾸지 않음"],
        Decisions: ["A라인 기준"], Sources: [new("D1", "근거 원문 보존")],
        History: [new("t1", "이전 주제", "확인 [OLD]", true), new("t2", "현재 설비", "Loader E-024")],
        Items: [new("a", "항목 A"), new("b", "항목 B")], AllowSplit: true, MaxTokens: 100, SummaryTokens: 50);

    private static Task<ContextPlan> Plan(PlanRequest input, params int[] counts)
    {
        var measurements = new Queue<int>(counts);
        return ContextPlanner.PlanAsync(input, (chat, _) =>
        {
            Assert.Equal(100, chat.MaxTokens);
            Assert.Equal(Example.System, chat.Messages.First().Content);
            using var json = JsonDocument.Parse(chat.Messages.Last().Content);
            var current = json.RootElement;
            Assert.Equal(Example.Question, current.GetProperty("question").GetString());
            Assert.Equal("PLC를 바꾸지 않음", current.GetProperty("constraints")[0].GetString());
            Assert.Equal("A라인 기준", current.GetProperty("decisions")[0].GetString());
            Assert.Equal("D1", current.GetProperty("sources")[0].GetProperty("source_id").GetString());
            Assert.Equal("근거 원문 보존", current.GetProperty("sources")[0].GetProperty("text").GetString());
            if (input.History == Example.History) Assert.Contains(chat.Messages, m => m.Content == "Loader E-024");
            return Task.FromResult(new ContextBudget(1120, measurements.Dequeue(), 100, 20));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DirectPreservesAllEvenWhenTransformsAreAllowed()
    {
        var plan = await Plan(Example, 1000);
        Assert.Equal("direct", plan.Action);
        Assert.Empty(plan.SummaryTurnIds);
        Assert.Equal(new[] { "a", "b" }, Assert.Single(plan.Units).ItemIds);
    }

    [Fact]
    public async Task SummaryKeepsMostRecentCompletePairsAndReservesSpace()
    {
        var input = Example with { History = [new("t0", "prev", "reply", true), ..Example.History!] };
        var plan = await Plan(input, 1300, 951, 950);
        Assert.Equal("summarize_history", plan.Action);
        Assert.Equal(new[] { "t0", "t1" }, plan.SummaryTurnIds);
        Assert.Equal(50, plan.SummaryReserveTokens);
        Assert.Equal(50, Assert.Single(plan.Units).Budget.RemainingTokens);
        Assert.Single((await Plan(input, 1001, 950)).SummaryTurnIds);
    }

    [Fact]
    public async Task CannotCrossProtectedTurnOrSplitWithoutPermission()
    {
        var input = Example with { History = [new("p", "keep", "keep"), ..Example.History!], AllowSplit = false };
        var plan = await Plan(input, 1200);
        Assert.Equal("blocked", plan.Action);
        Assert.Equal("split_not_allowed", plan.Reason);
        Assert.Empty(plan.SummaryTurnIds);
        Assert.Empty(plan.Units);
    }

    [Fact]
    public async Task SplitRetainsAllHistoryIfEachItemFits()
    {
        var plan = await Plan(Example, 1500, 1300, 731, 869);
        Assert.Equal("split_input", plan.Action);
        Assert.Equal(new[] { "a", "b" }, plan.Units.SelectMany(u => u.ItemIds));
        Assert.Empty(plan.SummaryTurnIds);
    }

    [Fact]
    public async Task CombinedUsesSameHistoryForEveryUnit()
    {
        var plan = await Plan(Example, 1700, 1500, 910, 1001, 810, 901);
        Assert.Equal("summarize_and_split", plan.Action);
        Assert.Equal("t1", Assert.Single(plan.SummaryTurnIds));
        Assert.Equal(new[] { "a", "b" }, plan.Units.SelectMany(u => u.ItemIds));
        Assert.All(plan.Units, unit => Assert.True(unit.Budget.RemainingTokens >= plan.SummaryReserveTokens));
    }

    [Fact]
    public async Task NoPartialPlanWhenOneItemIsTooLarge()
    {
        var plan = await Plan(Example, 3800, 3700, 1050, 900, 3200, 350);
        Assert.Equal("blocked", plan.Action);
        Assert.Equal("item_too_large", plan.Reason);
        Assert.Equal("b", plan.BlockingItemId);
        Assert.Empty(plan.Units);
    }

    [Fact]
    public async Task SingleQuestionAndEvidenceAreNeverSilentlyTruncated()
    {
        var input = Example with { Items = null };
        var plan = await Plan(input, 5000, 3200);
        Assert.Equal("protected_input_too_large", plan.Reason);
        Assert.Equal(2200, plan.BlockingBudget!.ExcessTokens);
        Assert.Equal("summary_reserve_insufficient", (await Plan(input, 1200, 951)).Reason);
    }

    [Theory]
    [InlineData("""{"items":[null]}""")]
    [InlineData("""{"history":[{"turn_id":"a","user":"x"}]}""")]
    [InlineData("""{"sources":[{"source_id":"s","text":"a"},{"source_id":"s","text":"b"}]}""")]
    [InlineData("""{"items":[{"item_id":"a","text":"x"},{"item_id":"a","text":"y"}]}""")]
    [InlineData("""{"session_id":"untrusted"}""")]
    [InlineData("""{"summary_tokens":0}""")]
    [InlineData("""{"max_tokens":0}""")]
    public async Task InvalidPlansAreRejectedBeforeMeasuring(string fields)
    {
        var backend = new Probe();
        await using var server = ApiServer.Build(new ServerOptions(0, null), backend);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
        var body = "{\"model\":\"local-chat\",\"question\":\"x\"," + fields[1..];
        using var response = await client.PostAsync(Path, new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, backend.Count);
    }

    [Fact]
    public async Task ApiUsesSameLeaseAndDoesNotEchoTextOrGenerate()
    {
        var backend = new Probe();
        await using var server = ApiServer.Build(new ServerOptions(0, "test-client"), backend);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()) };
        var input = new { model = "local-chat", question = "private-user-content" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Path, input)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-client");
        var pending = client.PostAsJsonAsync(Path, input);
        try
        {
            await backend.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var other = await client.PostAsJsonAsync("/v1/chat/completions",
                new { model = "local-chat", messages = new[] { new { role = "user", content = "hi" } } });
            Assert.Equal(HttpStatusCode.TooManyRequests, other.StatusCode);
        }
        finally { backend.Release.TrySetResult(); }
        using var response = await pending;
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("direct", body);
        Assert.DoesNotContain("private-user-content", body);
        Assert.DoesNotContain("choices", body);
        Assert.Equal(1, backend.Count);
        Assert.Equal(0, backend.Generated);
    }

    [Fact]
    public async Task ChangesToWindowOrCancellationInvalidateWholePlan()
    {
        var window = 1200;
        var error = await Assert.ThrowsAsync<BackendException>(() => ContextPlanner.PlanAsync(Example,
            (_, _) => Task.FromResult(new ContextBudget(window++, 1500, 100, 20)), CancellationToken.None));
        Assert.Equal(BackendFailure.ContextUnavailable, error.Failure);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ContextPlanner.PlanAsync(Example,
            (_, _) => { stop.Cancel(); return Task.FromResult(new ContextBudget(1200, 10, 100, 20)); }, stop.Token));
    }

    private sealed class Probe : IChatBackend
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count { get; private set; }
        public int Generated { get; private set; }
        public IReadOnlyList<string> Models => ["local-chat"];
        public Task<bool> IsReadyAsync(CancellationToken token) => Task.FromResult(true);
        public Task<bool?> IsIdleAsync(CancellationToken token) => Task.FromResult<bool?>(true);
        public async Task<ContextBudget> MeasureAsync(ChatRequest request, CancellationToken token)
        {
            Count++;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new ContextBudget(8192, 100, request.MaxTokens, 256);
        }
        public Task<ChatResult> CompleteAsync(ChatRequest request, CancellationToken token)
        {
            Generated++;
            throw new InvalidOperationException();
        }
    }
}
