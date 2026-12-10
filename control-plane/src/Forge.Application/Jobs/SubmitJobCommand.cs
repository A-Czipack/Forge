using System.Text.Json;

namespace Forge.Application.Jobs;

/// <summary>
/// A submission as received from a client, not validated yet: <see cref="SubmitJob"/> checks it.
/// Null means the field was not given.
/// </summary>
/// <param name="ClientId">Client application submitting the job.</param>
/// <param name="Type">Job type name, <c>domain.action[.vN]</c>.</param>
/// <param name="Payload">Input parameters: a JSON object of at most the maximum size of its job type.</param>
/// <param name="MaxAttempts">Maximum number of attempts; the default of the job type when not given.</param>
/// <param name="TimeoutSeconds">Maximum duration of an attempt, in seconds; the default of the job type when not given.</param>
/// <param name="Labels">Free key/value pairs classifying the job.</param>
/// <param name="IdempotencyKey">Key making the submission idempotent for this client.</param>
public sealed record SubmitJobCommand(
    string ClientId,
    string? Type,
    JsonElement? Payload,
    int? MaxAttempts,
    int? TimeoutSeconds,
    IReadOnlyDictionary<string, string?>? Labels,
    string? IdempotencyKey);
