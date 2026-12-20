using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ContextManager.Infrastructure;

namespace ContextManager.Api;

/// <summary>Machine-local deployment. Console mode without a file keeps the environment contract.</summary>
public sealed class DeploymentSettings
{
    public int Port { get; init; } = 8091;
    public int LlamaPort { get; init; } = 18081;
    public string Alias { get; init; } = "local-chat";
    public string Model { get; init; } = "local-chat";
    public int TimeoutSeconds { get; init; } = 120;
    public int SafetyMarginTokens { get; init; } = 256;
    public required string ClientKey { get; init; }
    public string? ExternalLlamaKey { get; init; }
    public ManagedLlama? ManagedLlama { get; init; }

    public static DeploymentSettings Read(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("Specify an absolute settings path.");
        var json = File.ReadAllText(path);
        var settings = JsonSerializer.Deserialize<DeploymentSettings>(json, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            RespectNullableAnnotations = true,
            MaxDepth = 4
        }) ?? throw new InvalidOperationException("Empty configuration.");
        settings.Validate();
        return settings;
    }

    public void Validate()
    {
        if (Port is < 1 or > 65535 || LlamaPort is < 1 or > 65535 || Port == LlamaPort)
            throw new InvalidOperationException("Select two distinct valid ports.");
        if (TimeoutSeconds is < 1 or > 3600 || SafetyMarginTokens < 1)
            throw new InvalidOperationException("Check TimeoutSeconds and SafetyMarginTokens.");
        if (!ValidName(Alias) || !ValidName(Model))
            throw new InvalidOperationException("Check Alias and Model.");
        if (!ValidKey(ClientKey))
            throw new InvalidOperationException("ClientKey requires at least 32 visible ASCII characters.");
        if (ManagedLlama is null)
        {
            if (!ValidKey(ExternalLlamaKey) || ExternalLlamaKey == ClientKey)
                throw new InvalidOperationException("Provide a distinct ExternalLlamaKey for an external model server.");
        }
        else
        {
            if (ExternalLlamaKey is not null)
                throw new InvalidOperationException("ManagedLlama and ExternalLlamaKey are mutually exclusive.");
            ManagedLlama.Validate(SafetyMarginTokens);
        }
    }

    private static bool ValidKey(string? value) =>
        value is { Length: >= 32 and <= 256 } && value.All(c => c is >= '!' and <= '~');

    private static bool ValidName(string value) =>
        !string.IsNullOrWhiteSpace(value) && value == value.Trim() &&
        !value.StartsWith('-') && !value.Any(char.IsControl) && !value.Contains(',');

    public LlamaOptions CreateBackend() => new()
    {
        Port = LlamaPort, Alias = Alias, Model = Model, TimeoutSeconds = TimeoutSeconds,
        SafetyMarginTokens = SafetyMarginTokens,
        ApiKey = ExternalLlamaKey ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
    };
}

public sealed class ManagedLlama
{
    public required string Executable { get; init; }
    public required string ModelFile { get; init; }
    public int ContextSize { get; init; } = 8192;
    public int GpuLayers { get; init; } = 99;
    public string? RuntimeDirectory { get; init; }
    public bool DisableReasoning { get; init; } = true;

    internal void Validate(int margin)
    {
        if (!Path.IsPathFullyQualified(Executable) || !File.Exists(Executable) ||
            !Path.GetFileName(Executable).Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Executable must point to llama-server.exe.");
        if (!Path.IsPathFullyQualified(ModelFile) || !File.Exists(ModelFile) ||
            !ModelFile.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ModelFile must point to a GGUF file.");
        if (ContextSize <= margin || GpuLayers < 0)
            throw new InvalidOperationException("Check ContextSize and GpuLayers.");
        if (RuntimeDirectory is not null && (!Path.IsPathFullyQualified(RuntimeDirectory)
            || !Directory.Exists(RuntimeDirectory) || RuntimeDirectory.Contains(';')))
            throw new InvalidOperationException("Check RuntimeDirectory.");
    }
}
