using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ContextManager.Core;

namespace ContextManager.Api;

public static class ApiServer
{
    public const int MaxBodyBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 16
    };

    public static WebApplication Build(ServerOptions options, IChatBackend backend) =>
        Build(options, _ => backend, false);

    public static WebApplication Build(ServerOptions options, Func<IServiceProvider, IChatBackend> createBackend,
        bool service, Action<IServiceCollection>? configure = null)
    {
        // Only the explicit IPv4 loopback listener is part of this release.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ApiServer).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.UseKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = MaxBodyBytes;
            server.Listen(IPAddress.Loopback, options.Port);
        });
        if (service)
        {
            builder.Services.AddWindowsService(settings => settings.ServiceName = "ContextManager");
            if (OperatingSystem.IsWindows())
                builder.Services.Configure<Microsoft.Extensions.Logging.EventLog.EventLogSettings>(log =>
                {
                    if (OperatingSystem.IsWindows()) log.SourceName = "ContextManager";
                });
        }
        else
        {
            builder.Host.UseConsoleLifetime();
            builder.Logging.AddSimpleConsole(log => log.SingleLine = true);
        }
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddRouting();
        configure?.Invoke(builder.Services);
        builder.Services.AddSingleton(createBackend);
        builder.Services.AddSingleton(sp => new InferenceGate(sp.GetRequiredService<IChatBackend>(),
            sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        var app = builder.Build();
        var backend = app.Services.GetRequiredService<IChatBackend>();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (options.ApiKey is not null && !Authorized(context.Request, options.ApiKey))
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
                await Error(401, "invalid_api_key", "인증이 필요합니다.").ExecuteAsync(context);
                return;
            }
            await next(context);
        });
        app.MapGet("/health", () => Results.Json(new { service = "ContextManager", status = "ok" }));
        app.MapGet("/ready", async (CancellationToken token) => await backend.IsReadyAsync(token)
            ? Results.Json(new { status = "ready" })
            : Unavailable());
        app.MapGet("/v1/models", async (CancellationToken token) =>
        {
            var models = await backend.IsReadyAsync(token) ? backend.Models : Array.Empty<string>();
            return Results.Json(new
            {
                @object = "list",
                data = models.Select(id => new { id, @object = "model", owned_by = "local" })
            });
        });
        app.MapGet("/v1/status", async (InferenceGate gate, CancellationToken token) =>
        {
            var state = await gate.StatusAsync(token);
            return Results.Json(new
            {
                status = state.ToString().ToLowerInvariant(),
                available = state == InferenceState.Available
            });
        });
        app.MapPost("/v1/cancel", (HttpRequest request, InferenceGate gate) =>
        {
            if (!ReadCancelKey(request, out var key) || key is null) return InvalidCancelKey();
            return gate.Cancel(key)
                ? Results.Json(new { status = "cancelling" }, statusCode: 202)
                : Error(404, "generation_not_found", "취소할 수 있는 요청이 없습니다.");
        });
        app.MapPost("/v1/chat/completions", (HttpContext context, InferenceGate gate) =>
            ChatAsync(context, gate, preview: false));
        app.MapPost("/v1/context/preview", (HttpContext context, InferenceGate gate) =>
            ChatAsync(context, gate, preview: true));
        app.MapPost("/v2/context/plan", (HttpContext context, InferenceGate gate) =>
            ChatAsync(context, gate, preview: true, planOnly: true));
        return app;
    }

    private static bool Authorized(HttpRequest request, string key)
    {
        var values = request.Headers.Authorization;
        return values.Count == 1 && AuthenticationHeaderValue.TryParse(values[0], out var auth)
            && auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            && auth.Parameter is not null
            && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(auth.Parameter), Encoding.UTF8.GetBytes(key));
    }

    private static bool ReadCancelKey(HttpRequest request, out byte[]? key)
    {
        key = null;
        if (!request.Headers.TryGetValue("X-CM-Cancel-Token", out var values)) return true;
        if (values.Count != 1 || values[0] is not { Length: 32 } value || !value.All(char.IsAsciiHexDigit))
            return false;
        key = Convert.FromHexString(value);
        return true;
    }

    private static IResult InvalidCancelKey() =>
        Error(400, "invalid_cancel_token", "요청마다 새로 만든 32자리 16진수 취소 키가 필요합니다.");

    private static async Task<IResult> ChatAsync(HttpContext context, InferenceGate gate, bool preview, bool planOnly = false)
    {
        var request = context.Request;
        var token = context.RequestAborted;
        if (request.ContentLength > MaxBodyBytes)
            return TooLarge(context.Response);
        if (!request.HasJsonContentType())
            return Error(415, "unsupported_media_type", "application/json 형식이 필요합니다.");

        ChatRequest? chat = null;
        PlanRequest? plan = null;
        try
        {
            if (planOnly)
                plan = await JsonSerializer.DeserializeAsync<PlanRequest>(request.Body, Json, token);
            else
                chat = await JsonSerializer.DeserializeAsync<ChatRequest>(request.Body, Json, token);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413)
        {
            return TooLarge(context.Response);
        }
        catch (JsonException)
        {
            return Error(400, "invalid_json", "JSON 구조, 필드 이름과 자료형을 확인하세요.");
        }
        if (chat is null && plan is null)
            return Error(400, "invalid_request", "요청 본문이 필요합니다.");
        if ((chat?.Validate() ?? plan?.Validate()) is { } issue)
            return Error(400, issue.Code, issue.Message, issue.Param);
        if (!ReadCancelKey(request, out var key)) return InvalidCancelKey();

        ChatResult result;
        try
        {
            if (plan is not null)
                return Results.Json(await gate.PlanAsync(plan, key, token), Json);
            ArgumentNullException.ThrowIfNull(chat);
            var outcome = await gate.RunAsync(chat, key, preview, token);
            if (preview)
                return Results.Json(new { chat.Model, outcome.Budget }, Json);
            if (!outcome.Budget.Fits)
                return Results.Json(new
                {
                    error = new
                    {
                        message = $"답변 공간을 확보하려면 입력 또는 최대 출력에서 합계 {outcome.Budget.ExcessTokens}토큰 이상 줄여 주세요.",
                        type = "invalid_request_error",
                        code = "context_length_exceeded",
                        outcome.Budget
                    }
                }, Json, statusCode: 400);
            result = outcome.Completion ?? throw new BackendException(BackendFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return Error(504, "model_timeout", "모델 응답 시간이 초과되었습니다.");
        }
        catch (BackendException ex)
        {
            return ex.Failure switch
            {
                BackendFailure.InvalidResponse => Error(502, "invalid_model_response", "모델 응답이 올바르지 않습니다."),
                BackendFailure.ContextExceeded => Error(400, "context_length_exceeded", "모델의 컨텍스트 한도를 초과했습니다."),
                BackendFailure.ContextUnavailable => Error(503, "context_unavailable", "입력 토큰 수 또는 모델 한도를 확인하지 못했습니다."),
                BackendFailure.Rejected => Error(400, "model_rejected_request", "모델에서 요청 형식을 거절했습니다."),
                BackendFailure.Busy => Error(429, "model_busy", "현재 AI가 답변을 생성하고 있습니다. 완료 후 다시 전송해 주세요."),
                BackendFailure.UnknownModel => Error(404, "model_not_found", "등록되지 않은 모델입니다.", "model"),
                BackendFailure.Recovering => Error(503, "model_recovering", "모델의 작업 종료를 확인하고 있습니다."),
                BackendFailure.Cancelled => Error(409, "generation_cancelled", "답변 생성을 취소했습니다."),
                _ => Unavailable()
            };
        }
        catch (Exception ex)
        {
            // Provider exception messages may include prompts or server addresses.
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Chat")
                .LogError("Backend failed ({ExceptionType})", ex.GetType().Name);
            return Unavailable();
        }
        if (string.IsNullOrWhiteSpace(result.Content) || result.FinishReason is not ("stop" or "length"))
            return Error(502, "invalid_model_response", "모델 응답이 올바르지 않습니다.");

        return Results.Json(new
        {
            id = $"chatcmpl-{Guid.NewGuid():N}",
            @object = "chat.completion",
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            chat.Model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new ChatMessage("assistant", result.Content),
                    result.FinishReason
                }
            },
            result.Usage
        }, Json);
    }

    private static IResult TooLarge(HttpResponse response)
    {
        // Kestrel cannot drain a body above its limit for HTTP/1 connection reuse.
        if (response.HttpContext.Request.Protocol == "HTTP/1.1")
            response.Headers.Connection = "close";
        return Error(413, "request_too_large", "요청 본문은 1 MiB 이하여야 합니다.");
    }

    private static IResult Unavailable() =>
        Error(503, "model_unavailable", "연결된 모델이 준비되지 않았습니다.");

    private static IResult Error(int status, string code, string message, string? param = null) =>
        Results.Json(new
        {
            error = new
            {
                message,
                type = status >= 500 ? "server_error" : "invalid_request_error",
                param,
                code
            }
        }, statusCode: status);
}
