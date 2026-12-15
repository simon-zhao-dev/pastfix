using System.Runtime.InteropServices;
using PastFix.E2EHost;

// The real API for the Playwright test (web/e2e), on Kestrel, until this process is stopped. Docker must be running:
// the database is a Testcontainers Postgres, removed when the process exits.
const int Port = 5181;

var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
void Stop(PosixSignalContext context)
{
    context.Cancel = true;
    stopped.TrySetResult();
}

using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

// WebApplicationFactory reads MvcTestingAppManifest.json (where the API's content root is) from the current directory,
// as under a test runner; dotnet run keeps the caller's directory instead.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);

await using var factory = new E2EApiFactory();
await factory.InitializeAsync();
factory.UseKestrel(Port);
factory.StartServer();

Console.WriteLine($"PastFix E2E host ready on http://localhost:{Port}");
await stopped.Task;
Console.WriteLine("PastFix E2E host stopping");
