using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace Forge.Api.Jobs;

/// <summary>Body of <c>POST /api/v1/jobs</c>.</summary>
public sealed record SubmitJobRequest(
    [property: Required]
    [property: Description("Job type, formatted 'domain.action[.vN]' in lower case (at most 64 characters), e.g. 'csv.transform'.")]
    string Type,
    [property: Required]
    [property: Description("Input parameters of the job: a JSON object of at most 1 MiB. Larger data goes through an artifact.")]
    JsonElement Payload,
    [property: Description("Maximum number of attempts, from 1 to 10. Default: 3.")]
    int? MaxAttempts = null,
    [property: Description("Maximum duration of an attempt, in seconds, from 1 to 86400. Default: none.")]
    int? TimeoutSeconds = null,
    [property: Description("Free key/value pairs classifying the job: at most 20, keys of 1 to 63 characters, values of at most 256 characters.")]
    IReadOnlyDictionary<string, string>? Labels = null);
