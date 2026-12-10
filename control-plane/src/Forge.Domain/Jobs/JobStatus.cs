namespace Forge.Domain.Jobs;

/// <summary>Status of a job; see docs/architecture/job-lifecycle.md.</summary>
public enum JobStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public static class JobStatusExtensions
{
    /// <summary>A terminal status is final: it accepts no transition.</summary>
    public static bool IsTerminal(this JobStatus status) =>
        status is JobStatus.Succeeded or JobStatus.Failed or JobStatus.Cancelled;
}
