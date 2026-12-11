using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Forge.Domain.Jobs;

/// <summary>
/// Job aggregate: owns the state machine described in docs/architecture/job-lifecycle.md.
/// Every state change goes through the transition methods below; an expected business
/// violation is returned as a rejected <see cref="TransitionResult"/>, never thrown.
/// EF Core maps it directly (Forge.Infrastructure); the private members below hold persisted state.
/// </summary>
public sealed class Job
{
    private readonly List<Attempt> _attempts = [];

    // Current lease, persisted as current_lease_id / lease_expires_at; its worker is the one of the current attempt.
    private LeaseId? _currentLeaseId;
    private DateTimeOffset? _leaseExpiresAt;

    private Job(
        JobId id,
        JobType type,
        JsonElement payload,
        int maxAttempts,
        TimeSpan? timeout,
        string clientId,
        string? idempotencyKey,
        DateTimeOffset createdAt,
        JobId? retryOf)
    {
        Id = id;
        Type = type;
        Payload = payload;
        MaxAttempts = maxAttempts;
        Timeout = timeout;
        ClientId = clientId;
        IdempotencyKey = idempotencyKey;
        Status = JobStatus.Queued;
        CreatedAt = createdAt;
        AvailableAt = createdAt;
        RetryOf = retryOf;
    }

    public JobId Id { get; }

    public JobType Type { get; }

    /// <summary>Input parameters of the job: a JSON object.</summary>
    public JsonElement Payload { get; }

    /// <summary>Maximum number of attempts, at least 1.</summary>
    public int MaxAttempts { get; }

    /// <summary>
    /// Maximum duration of an attempt, set by the client or by default by its job type; null for no limit. Each attempt ends
    /// at its <see cref="Deadline"/> at the latest (F020).
    /// </summary>
    public TimeSpan? Timeout { get; }

    /// <summary>Free key/value pairs set by the client to classify the job; null when it gave none.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; private init; }

    /// <summary>Client application that submitted the job.</summary>
    public string ClientId { get; }

    /// <summary>Key given by the client to make its submission idempotent; unique per <see cref="ClientId"/>.</summary>
    public string? IdempotencyKey { get; }

    /// <summary>
    /// The <see cref="JobStatus.Failed"/> job this job is a manual retry of (F018); null for a job submitted normally.
    /// The original job is left as it is: a terminal status stays final.
    /// </summary>
    public JobId? RetryOf { get; }

    public JobStatus Status { get; private set; }

    /// <summary>Attempts in order of <see cref="Attempt.Number"/>; the last one is the current or most recent attempt.</summary>
    public IReadOnlyList<Attempt> Attempts => [.. _attempts.OrderBy(attempt => attempt.Number)];

    /// <summary>Number of attempts started so far.</summary>
    public int AttemptCount { get; private set; }

    /// <summary>Lease of the current attempt; set only while the job is <see cref="JobStatus.Running"/>.</summary>
    public Lease? CurrentLease =>
        _currentLeaseId is { } leaseId && CurrentAttempt is { } attempt
            ? new Lease(leaseId, attempt.WorkerId, _leaseExpiresAt!.Value)
            : null;

    /// <summary>
    /// Deadline of the running attempt: its start + <see cref="Timeout"/>. Its lease is never granted nor extended beyond it,
    /// so that the attempt ends there at the latest (F020). Null without timeout or when the job is not
    /// <see cref="JobStatus.Running"/>.
    /// </summary>
    public DateTimeOffset? Deadline =>
        Status == JobStatus.Running && Timeout is { } timeout && CurrentAttempt is { } attempt ? attempt.StartedAt + timeout : null;

    /// <summary>Set when the client asks to cancel a running job; forwarded to the worker by the heartbeat.</summary>
    public bool CancelRequested { get; private set; }

    /// <summary>Output of the job (a JSON object); set only when the job has <see cref="JobStatus.Succeeded"/>.</summary>
    public JsonElement? Result { get; private set; }

    /// <summary>Error of the most recent failed attempt, if any.</summary>
    public ExecutionError? LastError { get; private set; }

    /// <summary>
    /// Latest progress reported by the worker of the current attempt, or of the last one once it ended (F021); null until
    /// the worker of that attempt reports one. Reset by each new attempt (<see cref="Lease"/>), kept when the job ends.
    /// </summary>
    public Progress? Progress { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// Time from which a queued job may be leased: its submission, then, each time it is queued again, the end of the failed
    /// attempt plus the delay of the <see cref="RetryPolicy"/>. Left unchanged by the other transitions.
    /// </summary>
    public DateTimeOffset AvailableAt { get; private set; }

    /// <summary>Start of the first attempt.</summary>
    public DateTimeOffset? StartedAt { get; private set; }

    /// <summary>Time the job reached a terminal status.</summary>
    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>The attempt with the highest number (attempts loaded from storage come in no particular order).</summary>
    private Attempt? CurrentAttempt => _attempts.MaxBy(attempt => attempt.Number);

    /// <summary>Creates a job accepted for execution, in the <see cref="JobStatus.Queued"/> status.</summary>
    /// <remarks>
    /// Empty <paramref name="labels"/> are stored as none (null). <paramref name="retryOf"/> is the failed job this job
    /// retries (<see cref="RetryOf"/>); null for a job submitted normally.
    /// </remarks>
    public static Job Submit(
        JobType type,
        JsonElement payload,
        int maxAttempts,
        TimeSpan? timeout,
        IReadOnlyDictionary<string, string>? labels,
        string clientId,
        string? idempotencyKey,
        DateTimeOffset now,
        JobId? retryOf = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        if (timeout is { } duration)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero, nameof(timeout));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        EnsureIdempotencyKey(idempotencyKey);
        Time.EnsureUtc(now, nameof(now));
        return new Job(JobId.New(now), type, EnsureObject(payload, nameof(payload)), maxAttempts, timeout, clientId, idempotencyKey, now, retryOf)
        {
            Labels = CopyLabels(labels),
        };
    }

    /// <summary>
    /// Queued → Running: grants a new lease to a worker and starts a new attempt. The lease lasts <paramref name="duration"/>,
    /// capped at the <see cref="Deadline"/> of the attempt.
    /// </summary>
    public TransitionResult Lease(string workerId, DateTimeOffset now, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        Time.EnsureUtc(now, nameof(now));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);

        if (Status != JobStatus.Queued)
        {
            return InvalidTransition(nameof(Lease));
        }

        var leaseId = LeaseId.New(now);
        AttemptCount++;
        _attempts.Add(new Attempt(AttemptCount, leaseId, workerId, now));
        _currentLeaseId = leaseId;
        Status = JobStatus.Running;
        _leaseExpiresAt = CapAtDeadline(now + duration);
        StartedAt ??= now;
        Progress = null;
        return TransitionResult.Applied;
    }

    /// <summary>
    /// Running → Running: extends the current lease to <paramref name="now"/> + <paramref name="duration"/>, capped at the
    /// <see cref="Deadline"/> of the attempt (never shortens it), and records the progress the worker reported with it, if
    /// any: <paramref name="progress"/> and <paramref name="progressMessage"/> are applied to <see cref="Progress"/> as
    /// <see cref="Jobs.Progress.Apply"/> says (an invalid value never rejects the call). A lease that is not valid records
    /// nothing.
    /// </summary>
    public TransitionResult ExtendLease(
        LeaseId leaseId,
        DateTimeOffset now,
        TimeSpan duration,
        float? progress = null,
        string? progressMessage = null)
    {
        Time.EnsureUtc(now, nameof(now));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);

        if (!HoldsValidLease(leaseId, now, out var lease))
        {
            return LeaseMismatch(leaseId);
        }

        var expiresAt = CapAtDeadline(now + duration);
        if (expiresAt > lease.ExpiresAt)
        {
            _leaseExpiresAt = expiresAt;
        }

        Progress = Jobs.Progress.Apply(Progress, progress, progressMessage, now);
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
    /// otherwise Queued while attempts remain (available after the delay of <paramref name="retryPolicy"/>),
    /// Failed once they are exhausted;</item>
    /// <item><see cref="FailureKind.Cancelled"/> → Cancelled, only if a cancellation was requested.</item>
    /// </list>
    /// Replaying it with the same lease and kind once applied is accepted without effect. <c>draw</c> is a uniform random
    /// draw in [0, 1] for the jitter of the delay (<see cref="RetryPolicy.DelayAfter"/>).
    /// </summary>
    public TransitionResult Fail(LeaseId leaseId, FailureKind kind, ExecutionError error, DateTimeOffset now, RetryPolicy retryPolicy, double draw)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(retryPolicy);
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

        var retryDelay = retryPolicy.DelayAfter(AttemptCount, draw);
        FinishAttempt(outcome, error, now);
        var next = kind switch
        {
            FailureKind.Fatal => JobStatus.Failed,
            FailureKind.Cancelled => JobStatus.Cancelled,
            _ when CancelRequested => JobStatus.Cancelled,
            _ => AttemptsRemain ? JobStatus.Queued : JobStatus.Failed,
        };
        MoveAfterAttempt(next, now, retryDelay);
        return TransitionResult.Applied;
    }

    /// <summary>
    /// Ends a running attempt whose lease has expired: outcome <see cref="AttemptOutcome.Timeout"/>, error
    /// <see cref="ExecutionError.Timeout"/>, when the lease reached the <see cref="Deadline"/> of the attempt (F020);
    /// otherwise <see cref="AttemptOutcome.LeaseExpired"/> (the worker went silent before it). Then the job becomes
    /// Cancelled if a cancellation was requested, otherwise Queued while attempts remain (available after the delay of
    /// <paramref name="retryPolicy"/>), Failed once they are exhausted. <c>draw</c> is a uniform random draw in [0, 1] for the
    /// jitter of the delay (<see cref="RetryPolicy.DelayAfter"/>).
    /// </summary>
    public TransitionResult ExpireLease(DateTimeOffset now, RetryPolicy retryPolicy, double draw)
    {
        ArgumentNullException.ThrowIfNull(retryPolicy);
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

        // The lease is capped at the deadline: it reaches it only when the attempt ran until its deadline.
        var timedOut = Deadline is { } deadline && lease.ExpiresAt >= deadline;
        var retryDelay = retryPolicy.DelayAfter(AttemptCount, draw);
        if (timedOut)
        {
            FinishAttempt(AttemptOutcome.Timeout, ExecutionError.Timeout(Timeout!.Value), now);
        }
        else
        {
            FinishAttempt(AttemptOutcome.LeaseExpired, ExecutionError.LeaseExpired, now);
        }

        var next = CancelRequested ? JobStatus.Cancelled
            : AttemptsRemain ? JobStatus.Queued
            : JobStatus.Failed;
        MoveAfterAttempt(next, now, retryDelay);
        return TransitionResult.Applied;
    }

    /// <summary>
    /// Client cancellation: Queued → Cancelled immediately; Running → <see cref="CancelRequested"/> is set
    /// and the worker confirms later. A repeated request on a running job, or a request on a job already
    /// Cancelled, is accepted without effect (F019 Q1); Succeeded and Failed reject it.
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
            case JobStatus.Cancelled:
                return TransitionResult.Replayed;
            case JobStatus.Running:
                CancelRequested = true;
                return TransitionResult.Applied;
            default:
                return InvalidTransition(nameof(RequestCancel));
        }
    }

    private bool AttemptsRemain => AttemptCount < MaxAttempts;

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

    /// <summary>The expiry <paramref name="expiresAt"/> of a lease of the running attempt, capped at its <see cref="Deadline"/>.</summary>
    private DateTimeOffset CapAtDeadline(DateTimeOffset expiresAt) =>
        Deadline is { } deadline && deadline < expiresAt ? deadline : expiresAt;

    private Attempt? FindAttempt(LeaseId leaseId) => _attempts.Find(attempt => attempt.LeaseId == leaseId);

    private void FinishAttempt(AttemptOutcome outcome, ExecutionError? error, DateTimeOffset now)
    {
        CurrentAttempt!.Finish(outcome, error, now);
        if (error is not null)
        {
            LastError = error;
        }
    }

    /// <summary>Queues the job again, available after <paramref name="retryDelay"/>, or ends it without delay.</summary>
    private void MoveAfterAttempt(JobStatus next, DateTimeOffset now, TimeSpan retryDelay)
    {
        if (next == JobStatus.Queued)
        {
            ClearLease();
            Status = JobStatus.Queued;
            AvailableAt = now + retryDelay;
        }
        else
        {
            Terminate(next, now);
        }
    }

    private void Terminate(JobStatus status, DateTimeOffset now)
    {
        ClearLease();
        Status = status;
        FinishedAt = now;
    }

    private void ClearLease()
    {
        _currentLeaseId = null;
        _leaseExpiresAt = null;
    }

    private TransitionResult InvalidTransition(string operation) =>
        TransitionResult.Rejected(DomainErrorCode.InvalidTransition, $"{operation} is not allowed on job {Id} in status {Status}.");

    private TransitionResult LeaseMismatch(LeaseId leaseId) =>
        TransitionResult.Rejected(DomainErrorCode.LeaseMismatch, $"The lease {leaseId} is not the current valid lease of job {Id}.");

    private static void EnsureIdempotencyKey(string? idempotencyKey)
    {
        if (idempotencyKey is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        }
    }

    private static Dictionary<string, string>? CopyLabels(IReadOnlyDictionary<string, string>? labels)
    {
        if (labels is null || labels.Count == 0)
        {
            return null;
        }

        var copy = new Dictionary<string, string>(labels.Count, StringComparer.Ordinal);
        foreach (var (key, value) in labels)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key, nameof(labels));
            ArgumentNullException.ThrowIfNull(value, nameof(labels));
            copy.Add(key, value);
        }

        return copy;
    }

    private static JsonElement EnsureObject(JsonElement value, string paramName) =>
        value.ValueKind == JsonValueKind.Object
            ? value.Clone()
            : throw new ArgumentException("Expected a JSON object.", paramName);
}
