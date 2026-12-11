using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Forge.EndToEnd;

/// <summary>
/// End-to-end scenario of the MVP (F015): a CSV uploaded through the REST API, transformed by the
/// CSV workers of the deployment, and the outputs downloaded; then a job whose payload is invalid,
/// a job cancelled while a worker transforms a large file (F019), a job whose attempts exceed
/// their timeout (F020), and the progress of a large transformation (F021).
/// </summary>
public sealed class MvpScenarioTests(ForgeEnvironment environment) : IClassFixture<ForgeEnvironment>
{
    public const string JobType = "csv.transform";

    private const int JobCount = 20;
    private const string ArtifactScheme = "artifact://";

    private static readonly TimeSpan _completionTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly string[] _terminalStatuses = ["Succeeded", "Failed", "Cancelled"];

    private readonly CancellationToken _cancellationToken = TestContext.Current.CancellationToken;

    /// <summary>Transformations of the reference CSV (<c>Data/customers.csv</c>) and their exact outputs.</summary>
    private static readonly Transformation[] _transformations =
    [
        new(
            "French customers, renamed column, ';' output",
            """
            {
              "operations": [
                { "op": "select", "columns": ["id", "name", "country"] },
                { "op": "rename", "from": "name", "to": "fullName" },
                { "op": "filter", "column": "country", "equals": "FR" }
              ],
              "output": { "delimiter": ";" }
            }
            """,
            "id;fullName;country\r\n1;Alice Martin;FR\r\n2;Durand, Bob;FR\r\n5;Élodie Petit;FR\r\n",
            RowsOut: 3),
        new(
            "Customers without email, multi-line field",
            """
            {
              "operations": [
                { "op": "filter", "column": "email", "isEmpty": true },
                { "op": "select", "columns": ["id", "name", "note"] }
              ]
            }
            """,
            "id,name,note\r\n3,Chloé Müller,\"line one\nline two\"\r\n",
            RowsOut: 1),
        new(
            "Copy without operation, RFC 4180 output",
            """{ "format": { "delimiter": ",", "hasHeader": true, "encoding": "utf-8" } }""",
            "id,name,email,country,note\r\n"
            + "1,Alice Martin,alice@example.com,FR,\r\n"
            + "2,\"Durand, Bob\",bob@example.com,FR,\"says \"\"hi\"\"\"\r\n"
            + "3,Chloé Müller,,DE,\"line one\nline two\"\r\n"
            + "4,Dan O'Neil,dan@example.com,IE,\r\n"
            + "5,Élodie Petit,elodie@example.com,FR,VIP\r\n"
            + "6,Frank Li,frank@example.com,CN,\r\n",
            RowsOut: 6),
        new(
            "Foreign customers with email, tab output",
            """
            {
              "operations": [
                { "op": "filter", "column": "email", "contains": "@example.com" },
                { "op": "filter", "column": "country", "notEquals": "FR" },
                { "op": "select", "columns": ["name", "country"] }
              ],
              "output": { "delimiter": "\t" }
            }
            """,
            "name\tcountry\r\nDan O'Neil\tIE\r\nFrank Li\tCN\r\n",
            RowsOut: 2),
    ];

    private const int ReferenceRows = 6;

    /// <summary>Rows of the large CSV of the cancellation and the timeout: about 570 MB, several seconds of work for a worker.</summary>
    private const long LargeCsvRows = 16L << 20;

    [Fact(Skip = ForgeEnvironment.SkipReason, SkipUnless = nameof(ForgeEnvironment.IsEnabled), SkipType = typeof(ForgeEnvironment))]
    public async Task Csv_transform_jobs_succeed_on_both_workers_and_give_the_expected_outputs()
    {
        var input = await UploadReferenceCsvAsync();

        var submitted = new List<(Guid Id, Transformation Transformation)>();
        for (var index = 0; index < JobCount; index++)
        {
            var transformation = _transformations[index % _transformations.Length];
            var payload = JsonNode.Parse(transformation.Payload)!.AsObject();
            payload["input"] = input;
            submitted.Add((await SubmitAsync(payload), transformation));
        }

        var jobs = await WaitForTerminalStatusAsync([.. submitted.Select(job => job.Id)]);

        Assert.All(submitted, job => Assert.True(
            jobs[job.Id].GetProperty("status").GetString() == "Succeeded",
            $"Job {job.Id} ({job.Transformation.Name}): {jobs[job.Id]}"));
        foreach (var (id, transformation) in submitted)
        {
            var result = jobs[id].GetProperty("result");
            Assert.Equal(ReferenceRows, result.GetProperty("rowsIn").GetInt64());
            Assert.Equal(transformation.RowsOut, result.GetProperty("rowsOut").GetInt64());
            var output = await DownloadAsync(result.GetProperty("output").GetString()!);
            Assert.Equal(transformation.ExpectedOutput, output);
        }

        var workers = jobs.Values
            .Select(job => job.GetProperty("attempts").EnumerateArray().Last().GetProperty("workerId").GetString())
            .Distinct()
            .ToList();
        Assert.Equal(ForgeEnvironment.WorkerCount, workers.Count);
    }

    [Fact(Skip = ForgeEnvironment.SkipReason, SkipUnless = nameof(ForgeEnvironment.IsEnabled), SkipType = typeof(ForgeEnvironment))]
    public async Task A_job_with_an_invalid_payload_fails_after_a_single_attempt()
    {
        var id = await SubmitAsync(new JsonObject { ["input"] = "not-an-artifact-reference" });

        var job = (await WaitForTerminalStatusAsync([id]))[id];

        Assert.Equal("Failed", job.GetProperty("status").GetString());
        Assert.Equal(1, job.GetProperty("attemptCount").GetInt32());
        Assert.True(job.GetProperty("maxAttempts").GetInt32() > 1, "The job could have been retried.");
        Assert.Equal("invalid_payload", job.GetProperty("error").GetProperty("code").GetString());
        var attempt = Assert.Single(job.GetProperty("attempts").EnumerateArray());
        Assert.Equal("Fatal", attempt.GetProperty("outcome").GetString());
    }

    [Fact(Skip = ForgeEnvironment.SkipReason, SkipUnless = nameof(ForgeEnvironment.IsEnabled), SkipType = typeof(ForgeEnvironment))]
    public async Task A_job_cancelled_while_a_worker_transforms_a_large_file_ends_cancelled_without_output()
    {
        var input = await UploadLargeCsvAsync();
        var id = await SubmitAsync(new JsonObject { ["input"] = input });
        await WaitForStatusAsync(id, "Running");

        using var response = await environment.Api.PostAsync($"/api/v1/jobs/{id}/cancel", content: null, _cancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.Content.ReadFromJsonAsync<JsonElement>(_cancellationToken);
        Assert.Equal("Running", accepted.GetProperty("status").GetString());
        Assert.True(accepted.GetProperty("cancelRequested").GetBoolean());

        var job = (await WaitForTerminalStatusAsync([id]))[id];

        Assert.True(job.GetProperty("status").GetString() == "Cancelled", job.GetRawText());
        Assert.Equal(JsonValueKind.Null, job.GetProperty("result").ValueKind);
        Assert.Equal(1, job.GetProperty("attemptCount").GetInt32());
        var attempt = Assert.Single(job.GetProperty("attempts").EnumerateArray());
        Assert.Equal("Cancelled", attempt.GetProperty("outcome").GetString());
        Assert.Equal("cancelled", attempt.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact(Skip = ForgeEnvironment.SkipReason, SkipUnless = nameof(ForgeEnvironment.IsEnabled), SkipType = typeof(ForgeEnvironment))]
    public async Task A_job_whose_attempts_exceed_their_timeout_fails_after_its_attempts_each_in_timeout()
    {
        var input = await UploadLargeCsvAsync();

        // Each attempt is stopped at its deadline, concluded by the reaper (every 5 s), then retried after the backoff (5 s).
        var id = await SubmitAsync(new JsonObject { ["input"] = input }, timeoutSeconds: 1, maxAttempts: 2);
        var job = (await WaitForTerminalStatusAsync([id]))[id];

        Assert.True(job.GetProperty("status").GetString() == "Failed", job.GetRawText());
        Assert.Equal(JsonValueKind.Null, job.GetProperty("result").ValueKind);
        Assert.Equal("Timeout", job.GetProperty("error").GetProperty("code").GetString());
        var attempts = job.GetProperty("attempts").EnumerateArray().ToList();
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, attempt =>
        {
            Assert.Equal("Timeout", attempt.GetProperty("outcome").GetString());
            Assert.Equal("Timeout", attempt.GetProperty("error").GetProperty("code").GetString());
        });
    }

    [Fact(Skip = ForgeEnvironment.SkipReason, SkipUnless = nameof(ForgeEnvironment.IsEnabled), SkipType = typeof(ForgeEnvironment))]
    public async Task The_progress_of_a_large_transformation_grows_between_two_reads_with_the_rows_read()
    {
        var input = await UploadLargeCsvAsync();
        var id = await SubmitAsync(new JsonObject { ["input"] = input });
        await WaitForStatusAsync(id, "Running");

        var first = await WaitForProgressAsync(id);
        await Task.Delay(2.5 * ForgeEnvironment.HeartbeatInterval, _cancellationToken);
        var job = await environment.Api.GetFromJsonAsync<JsonElement>($"/api/v1/jobs/{id}", _cancellationToken);
        var second = job.GetProperty("progress");

        // Still running, or done in the meantime: its last progress stays visible.
        Assert.True(job.GetProperty("status").GetString() is "Running" or "Succeeded", job.GetRawText());
        Assert.True(
            second.GetProperty("value").GetSingle() > first.GetProperty("value").GetSingle(),
            $"First read: {first}, second read: {second}");
        Assert.True(RowsRead(second) > RowsRead(first), $"First read: {first}, second read: {second}");
        Assert.True(
            second.GetProperty("updatedAt").GetDateTimeOffset() > first.GetProperty("updatedAt").GetDateTimeOffset(),
            $"First read: {first}, second read: {second}");

        // Frees the worker for the other tests.
        using var cancel = await environment.Api.PostAsync($"/api/v1/jobs/{id}/cancel", content: null, _cancellationToken);
        await WaitForTerminalStatusAsync([id]);
    }

    /// <summary>The rows read of a progress of the CSV worker, from its message <c>"&lt;n&gt; rows read"</c>.</summary>
    private static long RowsRead(JsonElement progress)
    {
        var message = progress.GetProperty("message").GetString() ?? string.Empty;
        var match = Regex.Match(message, @"^(\d+) rows read$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        Assert.True(match.Success, $"Unexpected progress message: '{message}'.");
        return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>Polls the job until it has a progress, within <see cref="_completionTimeout"/>; returns it.</summary>
    private async Task<JsonElement> WaitForProgressAsync(Guid id)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var job = await environment.Api.GetFromJsonAsync<JsonElement>($"/api/v1/jobs/{id}", _cancellationToken);
            var progress = job.GetProperty("progress");
            if (progress.ValueKind == JsonValueKind.Object)
            {
                Assert.True(job.GetProperty("status").GetString() == "Running", $"Job {id} ended before a second read: {job}");
                return progress;
            }

            Assert.False(IsTerminal(job), $"Job {id} ended without progress: {job}");
            Assert.True(stopwatch.Elapsed < _completionTimeout, $"Job {id} has no progress within {_completionTimeout.TotalSeconds} s: {job}");
            await Task.Delay(_pollInterval, _cancellationToken);
        }
    }

    /// <summary>Uploads a generated CSV of <see cref="LargeCsvRows"/> rows and returns its reference.</summary>
    private async Task<string> UploadLargeCsvAsync()
    {
        using var content = new GeneratedCsvContent(LargeCsvRows);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/artifacts") { Content = content };
        request.Headers.Add("X-Forge-Filename", "large.csv");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        using var response = await environment.Api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var artifact = await response.Content.ReadFromJsonAsync<JsonElement>(_cancellationToken);
        return artifact.GetProperty("uri").GetString()!;
    }

    /// <summary>Polls the job until it has <paramref name="status"/>, within <see cref="_completionTimeout"/>.</summary>
    private async Task WaitForStatusAsync(Guid id, string status)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var job = await environment.Api.GetFromJsonAsync<JsonElement>($"/api/v1/jobs/{id}", _cancellationToken);
            var current = job.GetProperty("status").GetString();
            if (current == status)
            {
                return;
            }

            Assert.False(IsTerminal(job), $"Job {id} ended {current} before being {status}: {job}");
            Assert.True(stopwatch.Elapsed < _completionTimeout, $"Job {id} not {status} within {_completionTimeout.TotalSeconds} s: {job}");
            await Task.Delay(_pollInterval, _cancellationToken);
        }
    }

    /// <summary>Uploads <c>Data/customers.csv</c> and returns its reference (<c>artifact://{id}</c>).</summary>
    private async Task<string> UploadReferenceCsvAsync()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Data", "customers.csv");
        using var content = new ByteArrayContent(await File.ReadAllBytesAsync(path, _cancellationToken));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/csv") { CharSet = "utf-8" };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/artifacts") { Content = content };
        request.Headers.Add("X-Forge-Filename", "customers.csv");

        using var response = await environment.Api.SendAsync(request, _cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var artifact = await response.Content.ReadFromJsonAsync<JsonElement>(_cancellationToken);
        return artifact.GetProperty("uri").GetString()!;
    }

    private async Task<Guid> SubmitAsync(JsonObject payload, int? timeoutSeconds = null, int? maxAttempts = null)
    {
        var body = new JsonObject { ["type"] = JobType, ["payload"] = payload };
        if (timeoutSeconds is { } timeout)
        {
            body["timeoutSeconds"] = timeout;
        }

        if (maxAttempts is { } attempts)
        {
            body["maxAttempts"] = attempts;
        }

        using var response = await environment.Api.PostAsJsonAsync("/api/v1/jobs", body, _cancellationToken);

        Assert.True(
            response.StatusCode == HttpStatusCode.Accepted,
            $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(_cancellationToken)}");
        var job = await response.Content.ReadFromJsonAsync<JsonElement>(_cancellationToken);
        return job.GetProperty("id").GetGuid();
    }

    /// <summary>Polls the jobs until all of them are finished, within <see cref="_completionTimeout"/>.</summary>
    private async Task<Dictionary<Guid, JsonElement>> WaitForTerminalStatusAsync(IReadOnlyList<Guid> ids)
    {
        var jobs = new Dictionary<Guid, JsonElement>();
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            foreach (var id in ids.Where(id => !IsTerminal(jobs.GetValueOrDefault(id))))
            {
                jobs[id] = await environment.Api.GetFromJsonAsync<JsonElement>($"/api/v1/jobs/{id}", _cancellationToken);
            }

            if (ids.All(id => IsTerminal(jobs[id])))
            {
                return jobs;
            }

            if (stopwatch.Elapsed > _completionTimeout)
            {
                var statuses = jobs.Values.GroupBy(job => job.GetProperty("status").GetString())
                    .Select(group => $"{group.Key}: {group.Count()}");
                Assert.Fail($"Jobs not finished within {_completionTimeout.TotalSeconds} s ({string.Join(", ", statuses)}).");
            }

            await Task.Delay(_pollInterval, _cancellationToken);
        }
    }

    private static bool IsTerminal(JsonElement job) =>
        job.ValueKind == JsonValueKind.Object && _terminalStatuses.Contains(job.GetProperty("status").GetString());

    /// <summary>Downloads the content of an artifact reference, as UTF-8 text (a BOM would show).</summary>
    private async Task<string> DownloadAsync(string reference)
    {
        Assert.StartsWith(ArtifactScheme, reference, StringComparison.Ordinal);
        var bytes = await environment.Api.GetByteArrayAsync(
            $"/api/v1/artifacts/{reference[ArtifactScheme.Length..]}", _cancellationToken);
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
    }

    private sealed record Transformation(string Name, string Payload, string ExpectedOutput, int RowsOut);

    /// <summary>
    /// A CSV of <c>id,name,country</c> generated while it is sent, of a known length: rows of 34 bytes
    /// (<c>0000000001,customer-0000000001,FR</c> and a line feed).
    /// </summary>
    private sealed class GeneratedCsvContent : HttpContent
    {
        private const string Header = "id,name,country\n";
        private const int RowLength = 34;
        private const int RowsPerChunk = 4096;

        private readonly long _rows;

        public GeneratedCsvContent(long rows)
        {
            _rows = rows;
            Headers.ContentType = new MediaTypeHeaderValue("text/csv") { CharSet = "utf-8" };
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(Header), cancellationToken);
            var buffer = new byte[RowLength * RowsPerChunk];
            for (var first = 0L; first < _rows; first += RowsPerChunk)
            {
                var count = (int)Math.Min(RowsPerChunk, _rows - first);
                for (var index = 0; index < count; index++)
                {
                    var id = (first + index + 1).ToString("D10", System.Globalization.CultureInfo.InvariantCulture);
                    Encoding.ASCII.GetBytes($"{id},customer-{id},FR\n", buffer.AsSpan(index * RowLength, RowLength));
                }

                await stream.WriteAsync(buffer.AsMemory(0, count * RowLength), cancellationToken);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Header.Length + (_rows * RowLength);
            return true;
        }
    }
}
