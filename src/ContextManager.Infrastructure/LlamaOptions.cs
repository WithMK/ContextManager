using System.Net.Http.Headers;

namespace ContextManager.Infrastructure;

public sealed class LlamaOptions
{
    public int Port { get; init; } = 18081;
    public string Model { get; init; } = "local-chat";
    public string Alias { get; init; } = "local-chat";
    public int TimeoutSeconds { get; init; } = 120;
    public int SafetyMarginTokens { get; init; } = 256;
    public string? ApiKey { get; init; }

    public static LlamaOptions FromEnvironment(int apiPort)
    {
        var port = Number("CM_LLAMA_PORT", 18081, 65535);
        if (port == apiPort)
            throw new InvalidOperationException("CM_LLAMA_PORT and CM_PORT must differ.");
        var key = Environment.GetEnvironmentVariable("CM_LLAMA_API_KEY");
        if (key is not null && (key.Length == 0 || key.Any(c => c < '!' || c > '~')))
            throw new InvalidOperationException("CM_LLAMA_API_KEY must contain visible ASCII only.");

        return new LlamaOptions
        {
            Port = port,
            Model = ModelName("CM_LLAMA_MODEL"),
            Alias = ModelName("CM_MODEL"),
            TimeoutSeconds = Number("CM_LLAMA_TIMEOUT_SECONDS", 120, 3600),
            SafetyMarginTokens = Number("CM_CONTEXT_MARGIN_TOKENS", 256, int.MaxValue),
            ApiKey = key
        };
    }

    public HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{Port}/"),
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
        if (ApiKey is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        return client;
    }

    private static string ModelName(string name)
    {
        var value = Environment.GetEnvironmentVariable(name) ?? "local-chat";
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new InvalidOperationException($"Invalid {name}.");
        return value.Trim();
    }

    private static int Number(string name, int fallback, int limit)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (raw is null)
            return fallback;
        if (!int.TryParse(raw, out var number) || number < 1 || number > limit)
            throw new InvalidOperationException($"{name} must be between 1 and {limit}.");
        return number;
    }
}
