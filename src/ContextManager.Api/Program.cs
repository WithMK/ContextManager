using ContextManager.Api;
using ContextManager.Infrastructure;

var options = ServerOptions.FromEnvironment();
var backend = LlamaOptions.FromEnvironment(options.Port);
using var client = backend.CreateClient();
var app = ApiServer.Build(options, new LlamaBackend(client, backend));
await app.RunAsync();
