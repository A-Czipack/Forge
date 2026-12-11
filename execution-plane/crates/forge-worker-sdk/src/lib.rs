//! Common runtime of Forge workers (execution-plane.md §3–4).
//!
//! A specialised worker is a binary that implements one [`JobHandler`] per job type and hands
//! them to a [`WorkerBuilder`]; the SDK does the rest:
//!
//! - registration of the worker with the job types of its handlers;
//! - lease loop bounded by the concurrency (`FORGE_WORKER_CONCURRENCY`), one task per job;
//! - one grouped heartbeat for every lease; a lease reported lost, or expired while the
//!   Control Plane cannot be reached, cancels its handler and drops its outcome;
//! - cancellation of a job by its client: the handler's token is cancelled and the handler
//!   has `FORGE_CANCEL_GRACE` to return before it is abandoned;
//! - execution timeout: at the deadline of an attempt ([`JobContext::deadline`]), its handler
//!   is cancelled and dropped, and nothing is reported (the Control Plane ends it in timeout);
//! - report of the outcome (`CompleteJob` / `FailJob`), retried with backoff on transient
//!   failures while the lease runs;
//! - graceful shutdown on SIGTERM or Ctrl+C: the worker announces its drain (`DrainWorker`),
//!   takes no more jobs and has `FORGE_SHUTDOWN_GRACE` to finish the ones in progress; beyond,
//!   or at a second signal, it gives them back (`FailJob` retryable `worker_shutdown`), then
//!   deregisters;
//! - reconnection with backoff, at startup or later, and new registration if the Control Plane
//!   no longer knows the worker;
//! - streamed reading and writing of artifacts ([`JobContext::artifacts`]);
//! - `tracing` logs within a `job` span carrying `job_id`, `job_type`, `attempt` and
//!   `lease_id`.
//!
//! See [`JobHandler`] for a complete example.

mod artifacts;
mod config;
mod connect;
mod convert;
mod handler;
mod leases;
mod retry;
mod runtime;

pub use artifacts::{
    ARTIFACT_URI_SCHEME, Artifact, ArtifactClient, ArtifactError, ArtifactReader, ArtifactWriter,
};
pub use async_trait::async_trait;
pub use config::{
    CANCEL_GRACE_VAR, CONTROL_PLANE_CA_CERT_VAR, CONTROL_PLANE_URL_VAR, ConfigError,
    SHUTDOWN_GRACE_VAR, WORKER_CONCURRENCY_VAR, WORKER_ID_VAR, WorkerConfig,
};
pub use handler::{JobContext, JobError, JobHandler};
pub use runtime::{WorkerBuilder, WorkerError};
pub use tokio_util::sync::CancellationToken;
