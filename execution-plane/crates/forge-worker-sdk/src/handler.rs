//! What a specialised worker implements: one [`JobHandler`] per job type.

use std::borrow::Cow;
use std::fmt;

use async_trait::async_trait;
use serde_json::Value;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

use crate::artifacts::ArtifactClient;
use crate::leases::{Progress, ProgressCell};

/// Executes the attempts of one job type.
///
/// The SDK calls [`handle`](JobHandler::handle) once per leased attempt, in a task of its
/// own, and reports the outcome to the Control Plane:
///
/// | Outcome | Report |
/// |---|---|
/// | `Ok(object)` | `CompleteJob` with this result (`null` counts as `{}`; a result over 1 MiB is uploaded as an artifact and replaced by `{ "resultArtifact": "artifact://…" }`) |
/// | `Ok(anything else)` | `FailJob FATAL invalid_result` |
/// | [`JobError::Retryable`] | `FailJob RETRYABLE` with its code and message |
/// | [`JobError::Fatal`] | `FailJob FATAL` with its code and message |
/// | panic | `FailJob RETRYABLE handler_panicked` |
///
/// Delivery is at least once (ADR-0007): an attempt may run again after a crash or a lost
/// lease, so `handle` must be idempotent. When the lease is lost or expires, or when the
/// worker stops, [`JobContext::cancellation`] is cancelled and the handler future is dropped
/// at its next `.await`; work done outside it (such as `spawn_blocking`) should watch the
/// token.
///
/// When the client cancels the job, the token is cancelled too but the handler is not
/// interrupted: it should stop and return. Its outcome is then reported as follows: `Ok` still
/// completes the job (the work is done), [`JobError::Retryable`] becomes `FailJob CANCELLED`
/// with its code, [`JobError::Fatal`] stays `FailJob FATAL`. A handler that has not returned
/// `FORGE_CANCEL_GRACE` after the cancellation (10 s by default) is dropped and the attempt
/// reported `FailJob CANCELLED cancel_grace_exceeded`.
///
/// When the job has a timeout, each attempt has a [deadline](JobContext::deadline): the lease
/// never goes beyond it. At the deadline the token is cancelled, the handler is dropped and its
/// outcome too, without any report: the Control Plane ends the attempt in `Timeout` and retries
/// the job while attempts remain. A handler should bound its own calls by the deadline.
///
/// # Example
///
/// ```
/// use anyhow::anyhow;
/// use forge_worker_sdk::{JobContext, JobError, JobHandler, async_trait};
/// use serde_json::{Value, json};
///
/// /// Greets the `name` of the payload.
/// struct GreetHandler;
///
/// #[async_trait]
/// impl JobHandler for GreetHandler {
///     fn job_type(&self) -> &'static str {
///         "demo.greet"
///     }
///
///     async fn handle(&self, ctx: JobContext, payload: Value) -> Result<Value, JobError> {
///         let name = payload["name"].as_str().ok_or_else(|| {
///             JobError::fatal("invalid_payload", anyhow!("`name` must be a string"))
///         })?;
///         tracing::info!(attempt = ctx.attempt(), "greeting {name}");
///         Ok(json!({ "greeting": format!("Hello, {name}!") }))
///     }
/// }
///
/// # async fn start() -> anyhow::Result<()> {
/// // In the worker binary:
/// forge_worker_sdk::WorkerBuilder::from_env()?
///     .version(env!("CARGO_PKG_VERSION"))
///     .handler(GreetHandler)
///     .run_until_shutdown()
///     .await?;
/// # Ok(())
/// # }
/// ```
#[async_trait]
pub trait JobHandler: Send + Sync + 'static {
    /// Job type handled, e.g. `"csv.transform"`: declared to the Control Plane at
    /// registration.
    fn job_type(&self) -> &'static str;

    /// Executes one attempt. Must be idempotent and stop when `ctx.cancellation()` is
    /// cancelled.
    async fn handle(&self, ctx: JobContext, payload: Value) -> Result<Value, JobError>;
}

/// Failure of an attempt, with the code reported to the Control Plane (1 to 128 characters,
/// e.g. `invalid_payload`) and its cause, whose whole chain makes the error message.
#[derive(Debug)]
pub enum JobError {
    /// Transient failure: the Control Plane retries the job while attempts remain.
    Retryable {
        /// Error code, e.g. `network_error`.
        code: Cow<'static, str>,
        /// Cause of the failure.
        source: anyhow::Error,
    },
    /// Definitive failure (invalid payload, corrupt data…): the job fails without retry.
    Fatal {
        /// Error code, e.g. `invalid_payload`.
        code: Cow<'static, str>,
        /// Cause of the failure.
        source: anyhow::Error,
    },
}

impl JobError {
    /// A transient failure: the job is retried while attempts remain.
    pub fn retryable(code: impl Into<Cow<'static, str>>, source: impl Into<anyhow::Error>) -> Self {
        Self::Retryable {
            code: code.into(),
            source: source.into(),
        }
    }

    /// A definitive failure: the job fails without retry.
    pub fn fatal(code: impl Into<Cow<'static, str>>, source: impl Into<anyhow::Error>) -> Self {
        Self::Fatal {
            code: code.into(),
            source: source.into(),
        }
    }

    /// Error code reported to the Control Plane.
    pub fn code(&self) -> &str {
        match self {
            Self::Retryable { code, .. } | Self::Fatal { code, .. } => code,
        }
    }

    /// Whether the Control Plane may retry the job.
    pub fn is_retryable(&self) -> bool {
        matches!(self, Self::Retryable { .. })
    }

    /// Cause of the failure.
    pub fn cause(&self) -> &anyhow::Error {
        match self {
            Self::Retryable { source, .. } | Self::Fatal { source, .. } => source,
        }
    }

    /// Error message reported to the Control Plane: the whole chain of causes.
    pub fn message(&self) -> String {
        format!("{:#}", self.cause())
    }
}

impl fmt::Display for JobError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let kind = if self.is_retryable() {
            "retryable"
        } else {
            "fatal"
        };
        write!(f, "{kind} error {}: {:#}", self.code(), self.cause())
    }
}

impl std::error::Error for JobError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        Some(self.cause().as_ref())
    }
}

/// What a handler knows about the attempt it executes.
#[derive(Clone, Debug)]
pub struct JobContext {
    pub(crate) job_id: String,
    pub(crate) job_type: String,
    pub(crate) attempt: u32,
    pub(crate) lease_id: String,
    pub(crate) deadline: Option<Instant>,
    pub(crate) cancellation: CancellationToken,
    pub(crate) artifacts: ArtifactClient,
    pub(crate) progress: ProgressCell,
}

impl JobContext {
    /// Identifier of the job.
    pub fn job_id(&self) -> &str {
        &self.job_id
    }

    /// Job type of the job.
    pub fn job_type(&self) -> &str {
        &self.job_type
    }

    /// Rank of the attempt, from 1.
    pub fn attempt(&self) -> u32 {
        self.attempt
    }

    /// Lease of the attempt (fencing token).
    pub fn lease_id(&self) -> &str {
        &self.lease_id
    }

    /// Deadline of the attempt, when the job has a timeout: the attempt is stopped and its
    /// outcome dropped there (see [`JobHandler`]). Converted from the `deadline` of the lease to
    /// the monotonic clock when the lease is received, so that a handler may bound its own calls
    /// with it, e.g. with [`tokio::time::timeout_at`].
    pub fn deadline(&self) -> Option<Instant> {
        self.deadline
    }

    /// Cancelled when the attempt must stop: lease lost or expired, deadline reached, worker
    /// stopping (its result is then dropped), or job cancelled by its client (the handler should then return, see
    /// [`JobHandler`]).
    pub fn cancellation(&self) -> &CancellationToken {
        &self.cancellation
    }

    /// Client of the artifact API, to read inputs and write outputs as streams.
    pub fn artifacts(&self) -> &ArtifactClient {
        &self.artifacts
    }

    /// Reports the progress of the attempt: `fraction` done, from 0.0 to 1.0, and an optional
    /// message, e.g. `"50000 rows read"`. Neither a call nor a wait: only the latest progress is
    /// kept, and sent with the next grouped heartbeat if it changed since the last one; a handler
    /// may call it as often as it likes, from any thread (`spawn_blocking` included, through a
    /// clone of the context).
    ///
    /// The Control Plane shows it to the clients (`GET /api/v1/jobs/{id}`) until the attempt
    /// ends, and keeps the last one. A NaN `fraction` is ignored (the message alone is sent),
    /// another one is brought back into [0, 1]; a message over 512 characters is truncated.
    /// Without message, the Control Plane keeps the previous one.
    pub fn report_progress(&self, fraction: f32, message: Option<String>) {
        if let Some(progress) = Progress::new(fraction, message) {
            self.progress.report(progress);
        }
    }
}

#[cfg(test)]
mod tests {
    use anyhow::{Context, anyhow};

    use super::*;

    #[test]
    fn carries_the_code_and_the_whole_chain_of_causes() {
        let error: Result<(), _> = Err(anyhow!("connection reset"));
        let error = JobError::retryable(
            "network_error",
            error.context("cannot read the input").unwrap_err(),
        );

        assert!(error.is_retryable());
        assert_eq!(error.code(), "network_error");
        assert_eq!(error.message(), "cannot read the input: connection reset");
        assert_eq!(
            error.to_string(),
            "retryable error network_error: cannot read the input: connection reset"
        );
    }

    #[test]
    fn fatal_errors_are_not_retryable() {
        let error = JobError::fatal(String::from("invalid_payload"), anyhow!("bad"));

        assert!(!error.is_retryable());
        assert_eq!(error.code(), "invalid_payload");
        assert_eq!(error.to_string(), "fatal error invalid_payload: bad");
    }

    #[test]
    fn accepts_any_standard_error_as_cause() {
        let io = std::io::Error::other("disk full");
        let error = JobError::retryable("io_error", io);

        assert_eq!(error.message(), "disk full");
        assert!(std::error::Error::source(&error).is_some());
    }
}
