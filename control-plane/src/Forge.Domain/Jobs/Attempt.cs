namespace Forge.Domain.Jobs;

/// <summary>One execution of a job by a worker, under its own lease.</summary>
public sealed record Attempt
{
    internal Attempt(int number, LeaseId leaseId, string workerId, DateTimeOffset startedAt)
    {
        Number = number;
        LeaseId = leaseId;
        WorkerId = workerId;
        StartedAt = startedAt;
        Outcome = AttemptOutcome.Running;
    }

    /// <summary>Rank of the attempt, starting at 1.</summary>
    public int Number { get; }

    public LeaseId LeaseId { get; }

    public string WorkerId { get; }

    public DateTimeOffset StartedAt { get; }

    public AttemptOutcome Outcome { get; private init; }

    public ExecutionError? Error { get; private init; }

    public DateTimeOffset? FinishedAt { get; private init; }

    internal Attempt Finish(AttemptOutcome outcome, ExecutionError? error, DateTimeOffset now) =>
        this with { Outcome = outcome, Error = error, FinishedAt = now };
}
