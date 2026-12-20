using ContextManager.Api;
using ContextManager.Core;

var app = ApiServer.Build(ServerOptions.FromEnvironment(), new UnconfiguredBackend());
await app.RunAsync();
