namespace Forge.Domain.Jobs;

/// <summary>
/// One execution of a job by a worker, under its own lease. Entity of the <see cref="Job"/>
/// aggregate, identified by its <see cref="LeaseId"/>; only the job changes it.
/// </summary>
public sealed class Attempt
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

    public AttemptOutcome Outcome { get; private set; }

    public ExecutionError? Error { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    internal void Finish(AttemptOutcome outcome, ExecutionError? error, DateTimeOffset now)
    {
        Outcome = outcome;
        Error = error;
        FinishedAt = now;
    }

    public override string ToString() =>
        $"Attempt {{ Number = {Number}, LeaseId = {LeaseId}, WorkerId = {WorkerId}, StartedAt = {StartedAt:O}, Outcome = {Outcome}, Error = {Error}, FinishedAt = {FinishedAt:O} }}";
}
