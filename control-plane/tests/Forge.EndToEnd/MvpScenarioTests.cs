using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Forge.EndToEnd;

/// <summary>
/// End-to-end scenario of the MVP (F015): a CSV uploaded through the REST API, transformed by the
/// CSV workers of the deployment, and the outputs downloaded; then a job whose payload is invalid.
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

    private async Task<Guid> SubmitAsync(JsonObject payload)
    {
        var body = new JsonObject { ["type"] = JobType, ["payload"] = payload };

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
}
