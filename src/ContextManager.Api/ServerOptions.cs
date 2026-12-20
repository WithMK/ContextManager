namespace ContextManager.Api;

public sealed class ServerOptions(int port, string? apiKey)
{
    public int Port { get; } = port;
    public string? ApiKey { get; } = apiKey;

    public static ServerOptions FromEnvironment()
    {
        var raw = Environment.GetEnvironmentVariable("CM_PORT") ?? "8091";
        if (!int.TryParse(raw, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("CM_PORT must be between 1 and 65535.");

        var key = Environment.GetEnvironmentVariable("CONTEXT_MANAGER_API_KEY");
        if (key is not null && (key.Length == 0 || key.Any(c => c < '!' || c > '~')))
            throw new InvalidOperationException("CONTEXT_MANAGER_API_KEY must contain visible ASCII only.");
        return new ServerOptions(port, key);
    }
}
