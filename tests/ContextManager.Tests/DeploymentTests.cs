using ContextManager.Api;
using System.Text.Json;
using Xunit;

namespace ContextManager.Tests;

public sealed class DeploymentTests
{
    private const string Client = "test-client-key-123456789abcdef012345";
    private const string Upstream = "test-model-key-123456789abcdef0123456";

    [Fact]
    public void ConfigFileUsesOnlySpecifiedSettingsAndNoAmbientKeys()
    {
        var settings = Load(JsonSerializer.Serialize(new
        {
            Port = 1234, LlamaPort = 5678, ClientKey = Client, ExternalLlamaKey = Upstream,
            Model = "company-model", Alias = "local-chat", TimeoutSeconds = 300, SafetyMarginTokens = 512
        }));
        var backend = settings.CreateBackend();
        Assert.Equal(1234, settings.Port);
        Assert.Equal(5678, backend.Port);
        Assert.Equal("company-model", backend.Model);
        Assert.Equal("local-chat", backend.Alias);
        Assert.Equal(300, backend.TimeoutSeconds);
        Assert.Equal(512, backend.SafetyMarginTokens);
        Assert.Equal(Client, settings.ClientKey);
        Assert.Equal(Upstream, backend.ApiKey);
        Assert.Null(settings.ManagedLlama);
    }

    [Theory]
    [InlineData("""{"ClientKey":"short"}""")]
    [InlineData("""{"ClientKey":"short","ClientKey":"duplicate"}""")]
    [InlineData("""{"ClientKey":null}""")]
    [InlineData("""{"ClientKey":"short","Command":"arbitrary"}""")]
    [InlineData("{}")]
    [InlineData("null")]
    public void RejectsBadConfiguration(string json)
    {
        var error = Record.Exception(() => Load(json));
        Assert.True(error is JsonException or InvalidOperationException);
    }

    [Fact]
    public void RejectsKeyReuseAmbiguousModeAndPortConflicts()
    {
        Assert.Throws<InvalidOperationException>(() => new DeploymentSettings
            { ClientKey = Client, ExternalLlamaKey = Client }.Validate());
        Assert.Throws<InvalidOperationException>(() => new DeploymentSettings
            { ClientKey = Client, ExternalLlamaKey = Upstream, Port = 18081 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new DeploymentSettings
            { ClientKey = Client, ExternalLlamaKey = Upstream,
              ManagedLlama = new ManagedLlama { Executable = "", ModelFile = "" } }.Validate());
        Assert.Throws<InvalidOperationException>(() => new DeploymentSettings
            { ClientKey = Client, ExternalLlamaKey = Upstream, SafetyMarginTokens = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => DeploymentSettings.Read("relative.json"));
    }

    [Fact]
    public void ManagedChildHasOnlyItsOwnKeyAndOneLocalSlot()
    {
        var model = new ManagedLlama
        {
            Executable = Path.Combine(Path.GetTempPath(), "test dir", "llama-server.exe"),
            ModelFile = Path.Combine(Path.GetTempPath(), "test dir", "model with spaces.gguf"),
            ContextSize = 32768, GpuLayers = 70
        };
        var settings = new DeploymentSettings { ClientKey = Client, ManagedLlama = model };
        var backend = settings.CreateBackend();
        var info = LlamaSupervisor.StartInfo(model, backend);
        Assert.NotEqual(backend.ApiKey, settings.CreateBackend().ApiKey);
        Assert.Equal(backend.ApiKey, info.Environment["LLAMA_API_KEY"]);
        Assert.NotEqual(Client, backend.ApiKey);
        Assert.False(info.Environment.ContainsKey("CONTEXT_MANAGER_API_KEY"));
        Assert.False(info.Environment.ContainsKey("CM_LLAMA_API_KEY"));
        Assert.DoesNotContain(backend.ApiKey, info.ArgumentList);
        Assert.DoesNotContain(Client, info.ArgumentList);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        string Value(string flag) => info.ArgumentList[info.ArgumentList.IndexOf(flag) + 1];
        Assert.Equal("127.0.0.1", Value("--host"));
        Assert.Equal("1", Value("-np"));
        Assert.Equal("32768", Value("-c"));
        Assert.Equal("70", Value("-ngl"));
        Assert.Equal(model.ModelFile, Value("-m"));
        Assert.Contains("--offline", info.ArgumentList);
        Assert.Contains("--metrics", info.ArgumentList);
        Assert.Contains("--no-slots", info.ArgumentList);
    }

    private static DeploymentSettings Load(string json)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, json);
            return DeploymentSettings.Read(file);
        }
        finally { File.Delete(file); }
    }
}
