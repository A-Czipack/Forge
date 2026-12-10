using Forge.Domain.Jobs;

namespace Forge.Application.Jobs;

/// <summary>Outcome of <see cref="CompleteJob"/> and <see cref="FailJob"/>: a worker reporting how an attempt ended.</summary>
public abstract record ReportJobOutcomeResult;

/// <summary>
/// The outcome is recorded on the job. <paramref name="Replayed"/>: the same outcome had already been recorded under
/// this lease (a call replayed after a network failure), so nothing changed.
/// </summary>
public sealed record JobOutcomeRecorded(Job Job, bool Replayed) : ReportJobOutcomeResult;

/// <summary>
/// Fencing: the lease is unknown, expired or not the current lease of its job, or the outcome is not allowed
/// (another outcome already recorded under it, a cancellation confirmed although none was requested). Job unchanged.
/// </summary>
public sealed record JobLeaseRejected(string LeaseId, string Reason) : ReportJobOutcomeResult;

/// <summary>The request is invalid: messages by field name (as in the worker protocol). Job unchanged.</summary>
public sealed record JobOutcomeInvalid(IReadOnlyDictionary<string, string[]> Errors) : ReportJobOutcomeResult;
