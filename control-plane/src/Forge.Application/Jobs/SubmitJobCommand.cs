using System.Text.Json;
using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>
/// A submission as received from a client, not validated yet: <see cref="SubmitJob"/> checks it.
/// Null means the field was not given.
/// </summary>
/// <param name="ClientId">Client application submitting the job.</param>
/// <param name="Type">Job type name, <c>domain.action[.vN]</c>.</param>
/// <param name="Payload">Input parameters: a JSON object of at most the maximum size of its job type.</param>
/// <param name="MaxAttempts">Maximum number of attempts; the default of the job type when not given.</param>
/// <param name="TimeoutSeconds">
/// Maximum duration of an attempt, in seconds; when not given, the default of the job type, or none for a retry (as its
/// failed job had none).
/// </param>
/// <param name="Labels">Free key/value pairs classifying the job.</param>
/// <param name="IdempotencyKey">Key making the submission idempotent for this client.</param>
/// <param name="RetryOf">The failed job this submission retries (<see cref="RetryJob"/>); null for a submission by a client.</param>
public sealed record SubmitJobCommand(
    string ClientId,
    string? Type,
    JsonElement? Payload,
    int? MaxAttempts,
    int? TimeoutSeconds,
    IReadOnlyDictionary<string, string?>? Labels,
    string? IdempotencyKey,
    JobId? RetryOf = null);
