using ContextManager.Api;
using ContextManager.Infrastructure;
using Microsoft.Extensions.Hosting.WindowsServices;

try
{
    var service = WindowsServiceHelpers.IsWindowsService();
    if (args.Length != 0 && (args.Length != 2 || args[0] is not ("--service" or "--console" or "--validate")))
        throw new InvalidOperationException("Use --service, --console or --validate and an absolute settings path.");
    if (service != (args.FirstOrDefault() == "--service"))
        throw new InvalidOperationException("Only the Windows service controller can launch --service.");

    var deployment = args.Length == 0 ? null : DeploymentSettings.Read(args[1]);
    if (args.FirstOrDefault() == "--validate")
    {
        Console.WriteLine("Configuration valid.");
        return 0;
    }
    var options = deployment is null ? ServerOptions.FromEnvironment()
        : new ServerOptions(deployment.Port, deployment.ClientKey);
    var backend = deployment?.CreateBackend() ?? LlamaOptions.FromEnvironment(options.Port);
    using var client = backend.CreateClient();
    var app = ApiServer.Build(options, sp =>
    {
        var supervisor = sp.GetService<LlamaSupervisor>();
        return new LlamaBackend(client, backend, supervisor is null ? null : () => supervisor.Running);
    }, service, services =>
    {
        if (deployment?.ManagedLlama is not { } managed) return;
        services.AddSingleton(managed);
        services.AddSingleton(backend);
        services.AddSingleton<LlamaSupervisor>();
        services.AddHostedService(sp => sp.GetRequiredService<LlamaSupervisor>());
    });
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    // Never write file contents, paths or raw exception text to service diagnostics.
    var source = ex.TargetSite?.DeclaringType;
    var reason = ex is InvalidOperationException &&
        (source == typeof(DeploymentSettings) || source == typeof(ManagedLlama) || source == typeof(Program))
        ? ex.Message : ex.GetType().Name;
    var message = $"ContextManager startup failed ({reason}). Check configuration and ports.";
    Console.Error.WriteLine(message);
    if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
    {
        try { System.Diagnostics.EventLog.WriteEntry("ContextManager", message, System.Diagnostics.EventLogEntryType.Error); }
        catch (Exception) { /* SCM still receives the failure exit code if event logging fails. */ }
    }
    return 1;
}
