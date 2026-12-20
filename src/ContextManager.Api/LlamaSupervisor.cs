using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using ContextManager.Infrastructure;

namespace ContextManager.Api;

/// <summary>Only oversees the child launched by this host. Never adopts an existing listener.</summary>
public sealed class LlamaSupervisor(ManagedLlama model, LlamaOptions backend, ILogger<LlamaSupervisor> log)
    : BackgroundService
{
    private int _running;
    public bool Running => Volatile.Read(ref _running) == 1;

    public static ProcessStartInfo StartInfo(ManagedLlama model, LlamaOptions backend)
    {
        var start = new ProcessStartInfo(model.Executable)
        {
            WorkingDirectory = Path.GetDirectoryName(model.Executable)!,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string[] arguments =
        [
            "-m", model.ModelFile, "-a", backend.Model, "--host", "127.0.0.1",
            "--port", backend.Port.ToString(CultureInfo.InvariantCulture),
            "-c", model.ContextSize.ToString(CultureInfo.InvariantCulture),
            "-ngl", model.GpuLayers.ToString(CultureInfo.InvariantCulture),
            "-np", "1", "--offline", "--no-ui", "--no-slots", "--metrics"
        ];
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        if (model.DisableReasoning)
        {
            start.ArgumentList.Add("--reasoning");
            start.ArgumentList.Add("off");
        }
        start.Environment.Remove("CONTEXT_MANAGER_API_KEY");
        start.Environment.Remove("CM_LLAMA_API_KEY");
        start.Environment["LLAMA_API_KEY"] = backend.ApiKey;
        if (model.RuntimeDirectory is not null)
            start.Environment["PATH"] = model.RuntimeDirectory + ";" + start.Environment["PATH"];
        return start;
    }

    public static bool PortOccupied(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
        .Any(e => e.Port == port && (e.Address.Equals(IPAddress.Loopback) ||
            e.Address.Equals(IPAddress.Any) || e.Address.Equals(IPAddress.IPv6Any)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = 2;
        while (!stoppingToken.IsCancellationRequested)
        {
            var elapsed = Stopwatch.StartNew();
            try
            {
                if (PortOccupied(backend.Port))
                    log.LogWarning("Managed model port occupied. No external process will be used or stopped.");
                else
                    await RunChild(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogError("Managed model failed ({Type}).", ex.GetType().Name);
            }
            if (stoppingToken.IsCancellationRequested) break;
            if (elapsed.Elapsed >= TimeSpan.FromMinutes(1)) delay = 2;
            log.LogWarning("Retrying managed model startup in {Seconds} seconds.", delay);
            await Task.Delay(TimeSpan.FromSeconds(delay), stoppingToken);
            delay = Math.Min(60, delay * 2);
        }
    }

    private async Task RunChild(CancellationToken token)
    {
        using var job = ChildJob.Create();
        using var child = Process.Start(StartInfo(model, backend))
            ?? throw new InvalidOperationException("Could not launch model.");
        try
        {
            job.Attach(child);
            // Drain pipes without forwarding prompts, file paths or upstream error bodies.
            var stdout = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            var stderr = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            Volatile.Write(ref _running, 1);
            log.LogInformation("Managed model process started.");
            await child.WaitForExitAsync(token);
            Volatile.Write(ref _running, 0);
            await Task.WhenAll(stdout, stderr);
            log.LogWarning("Managed model exited with code {ExitCode}.", child.ExitCode);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
