using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Forge.EndToEnd;

/// <summary>
/// The MVP deployment of <c>deploy/docker-compose.yml</c> (profile <c>apps</c>): PostgreSQL, the
/// Control Plane and <see cref="WorkerCount"/> CSV workers, built from the sources under the
/// compose project <c>forge-e2e</c>, with ephemeral host ports so that a local environment can run
/// beside it. Started fresh (volumes removed) and removed at the end; the compose logs are kept in
/// <c>TestResults/e2e/</c> at the root of the repository.
/// </summary>
public sealed class ForgeEnvironment : IAsyncLifetime
{
    /// <summary>Set to <c>1</c> to run the end-to-end tests.</summary>
    public const string EnabledVariable = "FORGE_E2E";

    public const string SkipReason = "End-to-end test of the MVP: set FORGE_E2E=1 to run it (needs Docker).";

    public const int WorkerCount = 2;

    private const string ProjectName = "forge-e2e";
    private const string ComposeFile = "deploy/docker-compose.yml";
    private const string WorkerService = "forge-worker-csv";

    /// <summary>Heartbeat interval of the workers in this environment (<c>FORGE_HEARTBEAT_INTERVAL</c>).</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan _startTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan _commandTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _workersTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Compose variables: ephemeral host ports, at most 2 jobs at a time per worker so that the
    /// jobs of a test are shared between the workers whatever the number of CPUs, and a heartbeat
    /// every <see cref="HeartbeatInterval"/> so that a cancellation reaches the worker of its job
    /// within a second, and that a transformation of a large file, done in a second or two, shows
    /// its progress at several heartbeats (F021).
    /// </summary>
    private static readonly Dictionary<string, string> _variables = new()
    {
        ["FORGE_API_PORT"] = "0",
        ["FORGE_POSTGRES_PORT"] = "0",
        ["FORGE_WORKER_CONCURRENCY"] = "2",
        ["FORGE_HEARTBEAT_INTERVAL"] = HeartbeatInterval.ToString("c", CultureInfo.InvariantCulture),
    };

    private readonly string _repositoryRoot = FindRepositoryRoot();
    private X509Certificate2? _certificateAuthority;
    private HttpClient? _api;
    private bool _stopped;

    public static bool IsEnabled => Environment.GetEnvironmentVariable(EnabledVariable) == "1";

    /// <summary>Client of the public API of the Control Plane, which trusts the local CA.</summary>
    public HttpClient Api => _api ?? throw new InvalidOperationException("The environment is not started.");

    public async ValueTask InitializeAsync()
    {
        if (!IsEnabled)
        {
            return;
        }

        await ComposeAsync(["down", "--volumes", "--remove-orphans"], _commandTimeout);
        try
        {
            await ComposeAsync(
                ["up", "--detach", "--build", "--wait", "--scale", $"{WorkerService}={WorkerCount}"],
                _startTimeout);
            var port = ParsePort(await ComposeAsync(["port", "forge-api", "7080"], _commandTimeout));
            var caPem = await ComposeAsync(["exec", "-T", "forge-api", "cat", "/certs/ca.crt"], _commandTimeout);
            _certificateAuthority = X509Certificate2.CreateFromPem(caPem);
            _api = CreateClient(new Uri($"https://localhost:{port}"), _certificateAuthority);
            await WaitForWorkersAsync(_api);
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (IsEnabled)
        {
            await StopAsync();
        }
    }

    private async Task StopAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _api?.Dispose();
        _certificateAuthority?.Dispose();
        try
        {
            var logs = await ComposeAsync(["logs", "--no-color", "--timestamps"], _commandTimeout);
            var directory = Directory.CreateDirectory(Path.Combine(_repositoryRoot, "TestResults", "e2e"));
            await File.WriteAllTextAsync(
                Path.Combine(directory.FullName, $"{ProjectName}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log"), logs);
        }
        finally
        {
            await ComposeAsync(["down", "--volumes", "--remove-orphans"], _commandTimeout);
        }
    }

    /// <summary>Waits until every CSV worker is registered, so that each can take jobs.</summary>
    private static async Task WaitForWorkersAsync(HttpClient api)
    {
        var deadline = DateTime.UtcNow + _workersTimeout;
        var onlineWorkers = 0;
        while (DateTime.UtcNow < deadline)
        {
            var jobTypes = await api.GetFromJsonAsync<JsonElement>("/api/v1/job-types");
            onlineWorkers = jobTypes.GetProperty("items").EnumerateArray()
                .Where(item => item.GetProperty("type").GetString() == MvpScenarioTests.JobType)
                .Select(item => item.GetProperty("onlineWorkers").GetInt32())
                .SingleOrDefault();
            if (onlineWorkers >= WorkerCount)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        throw new TimeoutException(
            $"{onlineWorkers} of the {WorkerCount} CSV workers registered within {_workersTimeout.TotalSeconds} s.");
    }

    /// <summary>Client that trusts the certificates issued by the local CA of the deployment (ADR-0013).</summary>
    private static HttpClient CreateClient(Uri baseAddress, X509Certificate2 certificateAuthority)
    {
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            {
                return false;
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(certificateAuthority);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            using var serverCertificate = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return chain.Build(serverCertificate);
        };
        return new HttpClient(handler) { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>The host port of <c>docker compose port</c> output (<c>0.0.0.0:55025</c>).</summary>
    private static int ParsePort(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        return int.Parse(line[(line.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Runs <c>docker compose</c> on the deployment and returns its standard output.</summary>
    private async Task<string> ComposeAsync(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _repositoryRoot,
        };
        foreach (var argument in (string[])["compose", "--project-name", ProjectName, "--file", ComposeFile, "--profile", "apps", .. arguments])
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in _variables)
        {
            startInfo.Environment[name] = value;
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("docker could not be started.");
        using var timeoutSource = new CancellationTokenSource(timeout);
        var output = process.StandardOutput.ReadToEndAsync(timeoutSource.Token);
        var error = process.StandardError.ReadToEndAsync(timeoutSource.Token);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"docker compose {string.Join(' ', arguments)} took more than {timeout}.");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"docker compose {string.Join(' ', arguments)} exited with code {process.ExitCode}:\n{await error}\n{await output}");
        }

        return await output;
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ComposeFile)))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"{ComposeFile} not found above {AppContext.BaseDirectory}.");
    }
}
