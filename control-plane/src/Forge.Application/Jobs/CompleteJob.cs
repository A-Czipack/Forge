using System.Buffers;
using System.Text.Json;
using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>A successful end of an attempt, as reported by its worker, not validated yet: <see cref="CompleteJob"/> checks it.</summary>
/// <param name="LeaseId">Lease of the attempt (fencing token), in its text form.</param>
/// <param name="Result">Output of the job, a JSON object; none means an empty object.</param>
public sealed record CompleteJobCommand(string? LeaseId, JsonElement? Result);

/// <summary>
/// Use case: a worker reports that a job succeeded (F011). Under the current, unexpired lease of the job, the job and
/// its attempt become Succeeded with the result. Idempotent: replaying it under the lease that completed the job succeeds
/// without effect. A result larger than <see cref="MaxResultBytes"/> is refused: the worker passes it as an artifact (ADR-0009).
/// </summary>
public sealed class CompleteJob(IForgeDbContext db, IClock clock)
{
    /// <summary>Maximum size of the result, as compact UTF-8 JSON: 1 MiB, the ceiling of a payload.</summary>
    public const int MaxResultBytes = JobTypes.JobTypeCatalog.PayloadBytesCeiling;

    /// <summary>Field names of the errors, as in the worker protocol (<c>CompleteJobRequest</c>).</summary>
    public static class Fields
    {
        public const string LeaseId = "lease_id";
        public const string Result = "result";
    }

    public async Task<ReportJobOutcomeResult> ExecuteAsync(CompleteJobCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var errors = new ValidationErrors();
        if (!LeaseId.TryParse(command.LeaseId, out var leaseId))
        {
            errors.Add(Fields.LeaseId, "The lease id must be a UUID (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx), as received with the job.");
        }

        var result = command.Result ?? EmptyObject;
        if (result.ValueKind != JsonValueKind.Object)
        {
            errors.Add(Fields.Result, "The result must be a JSON object.");
        }
        else if (CompactSize(result) > MaxResultBytes)
        {
            errors.Add(Fields.Result, $"The result must not exceed {MaxResultBytes} bytes; pass larger data as an artifact.");
        }

        if (errors.Count > 0)
        {
            return new JobOutcomeInvalid(errors.ToDictionary());
        }

        return await OptimisticConcurrency.RetryAsync(
            db,
            async token =>
            {
                var job = await JobLeases.FindAsync(db, leaseId, token);
                if (job is null)
                {
                    return JobLeases.Unknown(command.LeaseId!);
                }

                var transition = job.Complete(leaseId, result, clock.UtcNow);
                return await JobLeases.SaveAsync(db, job, command.LeaseId!, transition, token);
            },
            cancellationToken);
    }

    private static JsonElement EmptyObject
    {
        get
        {
            using var document = JsonDocument.Parse("{}");
            return document.RootElement.Clone();
        }
    }

    /// <summary>Size of the value written as compact UTF-8 JSON, whatever the spacing of its source.</summary>
    private static int CompactSize(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            value.WriteTo(writer);
        }

        return buffer.WrittenCount;
    }
}
