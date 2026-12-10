using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Forge.Domain.Jobs;

/// <summary>
/// Job aggregate: owns the state machine described in docs/architecture/job-lifecycle.md.
/// Every state change goes through the transition methods below; an expected business
/// violation is returned as a rejected <see cref="TransitionResult"/>, never thrown.
/// </summary>
public sealed class Job
{
    private readonly List<Attempt> _attempts = [];

    private Job(JobId id, JobType type, JsonElement payload, int maxAttempts, DateTimeOffset createdAt)
    {
        Id = id;
        Type = type;
        Payload = payload;
        MaxAttempts = maxAttempts;
        Status = JobStatus.Queued;
        CreatedAt = createdAt;
    }

    public JobId Id { get; }

    public JobType Type { get; }

    /// <summary>Input parameters of the job: a JSON object.</summary>
    public JsonElement Payload { get; }

    /// <summary>Maximum number of attempts, at least 1.</summary>
    public int MaxAttempts { get; }

    public JobStatus Status { get; private set; }

    /// <summary>Attempts in order; the last one is the current or most recent attempt.</summary>
    public IReadOnlyList<Attempt> Attempts => _attempts;

    public int AttemptCount => _attempts.Count;

    /// <summary>Lease of the current attempt; set only while the job is <see cref="JobStatus.Running"/>.</summary>
    public Lease? CurrentLease { get; private set; }

    /// <summary>Set when the client asks to cancel a running job; forwarded to the worker by the heartbeat.</summary>
    public bool CancelRequested { get; private set; }

    /// <summary>Output of the job (a JSON object); set only when the job has <see cref="JobStatus.Succeeded"/>.</summary>
    public JsonElement? Result { get; private set; }

    /// <summary>Error of the most recent failed attempt, if any.</summary>
    public ExecutionError? LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>Start of the first attempt.</summary>
    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>Time the job reached a terminal status.</summary>
    public DateTimeOffset? FinishedAt { get; private set; }

    private Attempt? CurrentAttempt => _attempts.Count > 0 ? _attempts[^1] : null;

    /// <summary>Creates a job accepted for execution, in the <see cref="JobStatus.Queued"/> status.</summary>
    public static Job Submit(JobType type, JsonElement payload, int maxAttempts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        Time.EnsureUtc(now, nameof(now));
        return new Job(JobId.New(now), type, EnsureObject(payload, nameof(payload)), maxAttempts, now);
    }

    /// <summary>Queued → Running: grants a new lease to a worker and starts a new attempt.</summary>
    public TransitionResult Lease(string workerId, DateTimeOffset now, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        Time.EnsureUtc(now, nameof(now));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);

        if (Status != JobStatus.Queued)
        {
            return InvalidTransition(nameof(Lease));
        }

        var lease = new Lease(LeaseId.New(now), workerId, now + duration);
        _attempts.Add(new Attempt(_attempts.Count + 1, lease.Id, workerId, now));
        CurrentLease = lease;
        Status = JobStatus.Running;
        StartedAt ??= now;
        return TransitionResult.Applied;
    }

    /// <summary>Running → Running: extends the current lease to <paramref name="now"/> + <paramref name="duration"/> (never shortens it).</summary>
    public TransitionResult ExtendLease(LeaseId leaseId, DateTimeOffset now, TimeSpan duration)
    {
        Time.EnsureUtc(now, nameof(now));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);

        if (!HoldsValidLease(leaseId, now, out var lease))
        {
            return LeaseMismatch(leaseId);
        }

        var expiresAt = now + duration;
        if (expiresAt > lease.ExpiresAt)
        {
            CurrentLease = lease with { ExpiresAt = expiresAt };
        }

        return TransitionResult.Applied;
    }

    /// <summary>
    /// Running → Succeeded under a valid lease. Replaying it with the lease that already
    /// completed the job is accepted without effect.
    /// </summary>
    public TransitionResult Complete(LeaseId leaseId, JsonElement result, DateTimeOffset now)
    {
        Time.EnsureUtc(now, nameof(now));

        if (FindAttempt(leaseId)?.Outcome == AttemptOutcome.Succeeded)
        {
            return TransitionResult.Replayed;
        }

        if (!HoldsValidLease(leaseId, now, out _))
        {
            return LeaseMismatch(leaseId);
        }

        var output = EnsureObject(result, nameof(result));
        FinishAttempt(AttemptOutcome.Succeeded, error: null, now);
        Result = output;
        Terminate(JobStatus.Succeeded, now);
        return TransitionResult.Applied;
    }

    /// <summary>
    /// Ends the current attempt in failure, under a valid lease:
    /// <list type="bullet">
    /// <item><see cref="FailureKind.Fatal"/> → Failed;</item>
    /// <item><see cref="FailureKind.Retryable"/> → Cancelled if a cancellation was requested,
    /// otherwise Queued while attempts remain, Failed once they are exhausted;</item>
    /// <item><see cref="FailureKind.Cancelled"/> → Cancelled, only if a cancellation was requested.</item>
    /// </list>
    /// Replaying it with the same lease and kind once applied is accepted without effect.
    /// </summary>
    public TransitionResult Fail(LeaseId leaseId, FailureKind kind, ExecutionError error, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(error);
        Time.EnsureUtc(now, nameof(now));
        var outcome = kind switch
        {
            FailureKind.Retryable => AttemptOutcome.Retryable,
            FailureKind.Fatal => AttemptOutcome.Fatal,
            FailureKind.Cancelled => AttemptOutcome.Cancelled,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown failure kind."),
        };

        if (FindAttempt(leaseId)?.Outcome == outcome)
        {
            return TransitionResult.Replayed;
        }

        if (!HoldsValidLease(leaseId, now, out _))
        {
            return LeaseMismatch(leaseId);
        }

        if (kind == FailureKind.Cancelled && !CancelRequested)
        {
            return TransitionResult.Rejected(
                DomainErrorCode.CancellationNotRequested,
                $"Job {Id} cannot be cancelled by its worker: no cancellation was requested.");
        }

        FinishAttempt(outcome, error, now);
        var next = kind switch
        {
            FailureKind.Fatal => JobStatus.Failed,
            FailureKind.Cancelled => JobStatus.Cancelled,
            _ when CancelRequested => JobStatus.Cancelled,
            _ => AttemptsRemain ? JobStatus.Queued : JobStatus.Failed,
        };
        MoveAfterAttempt(next, now);
        return TransitionResult.Applied;
    }

    /// <summary>
    /// Ends a running attempt whose lease has expired (outcome <see cref="AttemptOutcome.LeaseExpired"/>):
    /// Cancelled if a cancellation was requested, otherwise Queued while attempts remain, Failed once they are exhausted.
    /// </summary>
    public TransitionResult ExpireLease(DateTimeOffset now)
    {
        Time.EnsureUtc(now, nameof(now));

        if (Status != JobStatus.Running || CurrentLease is not { } lease)
        {
            return InvalidTransition(nameof(ExpireLease));
        }

        if (!lease.IsExpiredAt(now))
        {
            return TransitionResult.Rejected(
                DomainErrorCode.LeaseNotExpired,
                $"The lease {lease.Id} of job {Id} expires at {lease.ExpiresAt:O}.");
        }

        FinishAttempt(AttemptOutcome.LeaseExpired, ExecutionError.LeaseExpired, now);
        var next = CancelRequested ? JobStatus.Cancelled
            : AttemptsRemain ? JobStatus.Queued
            : JobStatus.Failed;
        MoveAfterAttempt(next, now);
        return TransitionResult.Applied;
    }

    /// <summary>
    /// Client cancellation: Queued → Cancelled immediately; Running → <see cref="CancelRequested"/> is set
    /// and the worker confirms later. A repeated request on a running job is accepted without effect.
    /// </summary>
    public TransitionResult RequestCancel(DateTimeOffset now)
    {
        Time.EnsureUtc(now, nameof(now));

        switch (Status)
        {
            case JobStatus.Queued:
                Terminate(JobStatus.Cancelled, now);
                return TransitionResult.Applied;
            case JobStatus.Running when CancelRequested:
                return TransitionResult.Replayed;
            case JobStatus.Running:
                CancelRequested = true;
                return TransitionResult.Applied;
            default:
                return InvalidTransition(nameof(RequestCancel));
        }
    }

    private bool AttemptsRemain => _attempts.Count < MaxAttempts;

    /// <summary>Fencing: true only for the current lease of a running job, before it expires.</summary>
    private bool HoldsValidLease(LeaseId leaseId, DateTimeOffset now, [NotNullWhen(true)] out Lease? lease)
    {
        lease = Status == JobStatus.Running
            && CurrentLease is { } current
            && current.Id == leaseId
            && !current.IsExpiredAt(now)
                ? current
                : null;
        return lease is not null;
    }

    private Attempt? FindAttempt(LeaseId leaseId) => _attempts.Find(attempt => attempt.LeaseId == leaseId);

    private void FinishAttempt(AttemptOutcome outcome, ExecutionError? error, DateTimeOffset now)
    {
        _attempts[^1] = CurrentAttempt!.Finish(outcome, error, now);
        if (error is not null)
        {
            LastError = error;
        }
    }

    private void MoveAfterAttempt(JobStatus next, DateTimeOffset now)
    {
        if (next == JobStatus.Queued)
        {
            CurrentLease = null;
            Status = JobStatus.Queued;
        }
        else
        {
            Terminate(next, now);
        }
    }

    private void Terminate(JobStatus status, DateTimeOffset now)
    {
        CurrentLease = null;
        Status = status;
        FinishedAt = now;
    }

    private TransitionResult InvalidTransition(string operation) =>
        TransitionResult.Rejected(DomainErrorCode.InvalidTransition, $"{operation} is not allowed on job {Id} in status {Status}.");

    private TransitionResult LeaseMismatch(LeaseId leaseId) =>
        TransitionResult.Rejected(DomainErrorCode.LeaseMismatch, $"The lease {leaseId} is not the current valid lease of job {Id}.");

    private static JsonElement EnsureObject(JsonElement value, string paramName) =>
        value.ValueKind == JsonValueKind.Object
            ? value.Clone()
            : throw new ArgumentException("Expected a JSON object.", paramName);
}
