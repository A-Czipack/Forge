//! The worker runtime (execution-plane.md §4): registration, lease loop bounded by the
//! concurrency, grouped heartbeat, execution of attempts and report of their outcome, graceful
//! shutdown (drain).

use std::any::Any;
use std::collections::{HashMap, HashSet};
use std::future::Future;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock, PoisonError};
use std::time::{Duration, SystemTime};

use anyhow::anyhow;
use forge_proto::forge::v1::worker_service_client::WorkerServiceClient;
use forge_proto::forge::v1::{
    CompleteJobRequest, DeregisterWorkerRequest, DrainWorkerRequest, FailJobRequest, FailureKind,
    HeartbeatRequest, LeaseJobsRequest, LeaseProgress, LeasedJob, RegisterWorkerRequest,
    RegisterWorkerResponse,
};
use prost_types::Struct;
use serde_json::{Map, Value};
use tokio::sync::{OwnedSemaphorePermit, Semaphore, oneshot};
use tokio::task::JoinSet;
use tokio::time::{Instant, sleep, sleep_until};
use tokio_util::sync::CancellationToken;
use tonic::transport::Channel;
use tonic::{Code, Request, Status};
use tracing::{Instrument, debug, error, info, info_span, warn};

use crate::artifacts::ArtifactClient;
use crate::config::{ConfigError, WorkerConfig};
use crate::connect;
use crate::convert;
use crate::handler::{JobContext, JobError, JobHandler};
use crate::leases::{LeaseRegistry, ProgressCell, StopReason};
use crate::retry::{RetryPolicy, is_transient};

/// Long poll of `LeaseJobs`: the longest wait the Control Plane allows (worker-protocol.md §2.2).
const LEASE_WAIT: Duration = Duration::from_secs(20);
/// Time allowed to a call, beyond its own wait for `LeaseJobs`.
const CALL_TIMEOUT: Duration = Duration::from_secs(10);
/// Time allowed to `DeregisterWorker` when the worker stops.
const DEREGISTER_TIMEOUT: Duration = Duration::from_secs(5);
/// Time allowed, once the worker stops, to report the outcomes still pending and to give back
/// the jobs in progress: with [`DEREGISTER_TIMEOUT`], what the orchestrator must allow beyond
/// the shutdown grace (execution-plane.md §6).
const RELEASE_TIMEOUT: Duration = Duration::from_secs(5);
/// Error code of an attempt given back because the worker stops (F022).
const WORKER_SHUTDOWN: &str = "worker_shutdown";
/// Shortest time allowed to a heartbeat.
const MIN_HEARTBEAT_TIMEOUT: Duration = Duration::from_secs(1);
/// Largest result sent inline: beyond, it is uploaded as an artifact (ADR-0009).
pub(crate) const MAX_INLINE_RESULT_BYTES: usize = 1024 * 1024;
/// Longest error code accepted by the Control Plane, in UTF-16 code units.
const MAX_ERROR_CODE_LENGTH: usize = 128;
/// Lease timing used if the Control Plane does not give it (ADR-0005 defaults).
const DEFAULT_LEASE_DURATION: Duration = Duration::from_secs(30);
const DEFAULT_HEARTBEAT_INTERVAL: Duration = Duration::from_secs(10);

/// Builds and runs a worker: its configuration, its handlers, then
/// [`run_until_shutdown`](WorkerBuilder::run_until_shutdown).
pub struct WorkerBuilder {
    config: WorkerConfig,
    handlers: Vec<Arc<dyn JobHandler>>,
    version: String,
    retry: RetryPolicy,
}

impl WorkerBuilder {
    /// A worker with this configuration and no handler yet.
    pub fn new(config: WorkerConfig) -> Self {
        Self {
            config,
            handlers: Vec::new(),
            version: String::new(),
            retry: RetryPolicy::default(),
        }
    }

    /// A worker configured by the `FORGE_*` environment variables (execution-plane.md §6).
    pub fn from_env() -> Result<Self, ConfigError> {
        Ok(Self::new(WorkerConfig::from_env()?))
    }

    /// Adds the handler of a job type: the job types of the handlers are the capabilities
    /// declared to the Control Plane.
    #[must_use]
    pub fn handler(mut self, handler: impl JobHandler) -> Self {
        self.handlers.push(Arc::new(handler));
        self
    }

    /// Version of the worker binary, declared at registration (usually
    /// `env!("CARGO_PKG_VERSION")`).
    #[must_use]
    pub fn version(mut self, version: impl Into<String>) -> Self {
        self.version = version.into();
        self
    }

    /// Backoff between two attempts of a call that failed transiently: `initial` after the
    /// first failure, doubled after each one up to `max` (defaults: 200 ms and 10 s).
    #[must_use]
    pub fn retry_backoff(mut self, initial: Duration, max: Duration) -> Self {
        self.retry = RetryPolicy {
            initial,
            max: max.max(initial),
        };
        self
    }

    /// Runs the worker until Ctrl+C (SIGINT) or SIGTERM, then drains it (see
    /// [`run_until_forced`](Self::run_until_forced)); a second signal ends the drain at once.
    pub async fn run_until_shutdown(self) -> Result<(), WorkerError> {
        let mut signals = Signals::listen().map_err(WorkerError::Signal)?;
        let (first_tx, first) = oneshot::channel::<()>();
        // Listens for both signals in one future: the first one starts the drain, the second
        // one forces the stop.
        let second = async move {
            signals.recv().await;
            let _ = first_tx.send(());
            signals.recv().await;
        };
        self.run_until_forced(
            async move {
                if first.await.is_err() {
                    std::future::pending::<()>().await;
                }
            },
            second,
        )
        .await
    }

    /// Runs the worker until `shutdown` completes, then drains it (see
    /// [`run_until_forced`](Self::run_until_forced)), without a way to force the stop.
    pub async fn run_until(self, shutdown: impl Future<Output = ()>) -> Result<(), WorkerError> {
        self.run_until_forced(shutdown, std::future::pending())
            .await
    }

    /// Runs the worker until `shutdown` completes, then drains it: the worker announces it to
    /// the Control Plane (`DrainWorker`), takes no more jobs and waits for the attempts in
    /// progress, for at most the shutdown grace ([`WorkerConfig::shutdown_grace`]). When the
    /// grace is over, or as soon as `force` completes (usually a second signal), the handlers
    /// still running are cancelled and dropped and their jobs given back to the Control Plane
    /// (`FailJob` retryable `worker_shutdown`). The worker then deregisters. Ends earlier with
    /// an error if the Control Plane rejects the worker (a non-transient error other than
    /// `NOT_FOUND`).
    pub async fn run_until_forced(
        self,
        shutdown: impl Future<Output = ()>,
        force: impl Future<Output = ()>,
    ) -> Result<(), WorkerError> {
        Arc::new(Worker::new(self)?).drive(shutdown, force).await
    }
}

/// Why a worker could not run.
#[derive(Debug, thiserror::Error)]
pub enum WorkerError {
    /// The configuration is invalid.
    #[error(transparent)]
    Config(#[from] ConfigError),
    /// No handler was added.
    #[error("no job handler: add at least one with WorkerBuilder::handler")]
    NoHandler,
    /// Two handlers declare the same job type.
    #[error("several handlers for the job type '{0}'")]
    DuplicateJobType(String),
    /// The Control Plane refused a call for good (invalid request, authentication…).
    #[error("the Control Plane rejected {call}: {code:?}, {message}")]
    Rejected {
        /// Call refused.
        call: &'static str,
        /// gRPC status code.
        code: Code,
        /// Message of the status.
        message: String,
    },
    /// The shutdown signals cannot be listened to.
    #[error("cannot listen for shutdown signals")]
    Signal(#[source] std::io::Error),
    /// A task of the runtime ended abnormally.
    #[error("a worker task failed: {0}")]
    Task(String),
}

impl WorkerError {
    fn rejected(call: &'static str, status: &Status) -> Self {
        Self::Rejected {
            call,
            code: status.code(),
            message: status.message().to_owned(),
        }
    }
}

/// Lease timing given by the Control Plane at registration.
#[derive(Clone, Copy, Debug)]
struct Timings {
    lease_duration: Duration,
    heartbeat_interval: Duration,
}

impl Timings {
    fn from_registration(response: &RegisterWorkerResponse) -> Self {
        let lease_duration =
            positive_duration(response.lease_duration.as_ref()).unwrap_or(DEFAULT_LEASE_DURATION);
        let heartbeat_interval = positive_duration(response.heartbeat_interval.as_ref())
            .unwrap_or(DEFAULT_HEARTBEAT_INTERVAL.min(lease_duration / 3));
        Self {
            lease_duration,
            heartbeat_interval,
        }
    }
}

/// Outcome of an attempt, as reported to the Control Plane.
enum Report {
    Complete(CompleteJobRequest),
    Fail(FailJobRequest),
}

struct Worker {
    client: WorkerServiceClient<Channel>,
    artifacts: ArtifactClient,
    worker_id: String,
    registration: RegisterWorkerRequest,
    handlers: HashMap<&'static str, Arc<dyn JobHandler>>,
    /// Free execution slots.
    slots: Arc<Semaphore>,
    leases: LeaseRegistry,
    timings: Mutex<Timings>,
    /// Number of successful registrations, so that a worker forgotten by the Control Plane
    /// registers again only once when several tasks notice it.
    registrations: AtomicU64,
    register_lock: tokio::sync::Mutex<()>,
    retry: RetryPolicy,
    /// Time a handler has to return once its job is cancelled by its client.
    cancel_grace: Duration,
    /// Time the worker has, once asked to stop, to finish its attempts in progress.
    shutdown_grace: Duration,
    /// Cancelled when the worker stops for good (end of the drain, forced stop, rejection):
    /// the handlers still running are dropped and their jobs given back.
    stop: CancellationToken,
    /// Instant the worker stopped: start of [`RELEASE_TIMEOUT`].
    stopped_at: OnceLock<Instant>,
    /// Cancelled when the worker drains, or stops: it takes no more jobs. Child of `stop`.
    draining: CancellationToken,
    /// Cancelled to end the pending `LeaseJobs` at once: when the worker stops, or when the
    /// Control Plane refused the drain (it would not end it). Child of `stop`.
    cut_leasing: CancellationToken,
}

impl Worker {
    fn new(builder: WorkerBuilder) -> Result<Self, WorkerError> {
        let WorkerBuilder {
            config,
            handlers: handler_list,
            version,
            retry,
        } = builder;
        if handler_list.is_empty() {
            return Err(WorkerError::NoHandler);
        }
        let mut handlers = HashMap::new();
        let mut job_types = Vec::new();
        for handler in handler_list {
            let job_type = handler.job_type();
            if handlers.insert(job_type, handler).is_some() {
                return Err(WorkerError::DuplicateJobType(job_type.to_owned()));
            }
            job_types.push(job_type.to_owned());
        }

        let concurrency = config.concurrency().get();
        let slots = usize::try_from(concurrency).unwrap_or(Semaphore::MAX_PERMITS);
        let stop = CancellationToken::new();
        Ok(Self {
            client: WorkerServiceClient::new(connect::grpc_channel(&config)?),
            artifacts: ArtifactClient::new(&config)?,
            worker_id: config.worker_id().to_owned(),
            registration: RegisterWorkerRequest {
                worker_id: config.worker_id().to_owned(),
                job_types,
                max_concurrency: concurrency,
                version,
                labels: HashMap::new(),
            },
            handlers,
            slots: Arc::new(Semaphore::new(slots.min(Semaphore::MAX_PERMITS))),
            leases: LeaseRegistry::default(),
            timings: Mutex::new(Timings {
                lease_duration: DEFAULT_LEASE_DURATION,
                heartbeat_interval: DEFAULT_HEARTBEAT_INTERVAL,
            }),
            registrations: AtomicU64::new(0),
            register_lock: tokio::sync::Mutex::new(()),
            retry,
            cancel_grace: config.cancel_grace(),
            shutdown_grace: config.shutdown_grace(),
            draining: stop.child_token(),
            cut_leasing: stop.child_token(),
            stop,
            stopped_at: OnceLock::new(),
        })
    }

    /// Runs the worker; drains it once `shutdown` completes, until the end of the shutdown
    /// grace or `force`, whichever comes first (F022).
    async fn drive(
        self: Arc<Self>,
        shutdown: impl Future<Output = ()>,
        force: impl Future<Output = ()>,
    ) -> Result<(), WorkerError> {
        let run = Arc::clone(&self).run();
        tokio::pin!(run, shutdown, force);
        tokio::select! {
            result = &mut run => return result,
            () = &mut shutdown => {}
            () = &mut force => {
                warn!(
                    jobs_in_progress = self.leases.len(),
                    "immediate shutdown requested, giving back the jobs in progress"
                );
                self.shut_down();
                return run.await;
            }
        }

        let grace = self.shutdown_grace;
        info!(
            jobs_in_progress = self.leases.len(),
            grace = ?grace,
            "shutdown requested, draining the worker: no more jobs taken"
        );
        self.draining.cancel();
        let announce = self.announce_drain();
        let grace_over = sleep(grace);
        tokio::pin!(announce, grace_over);
        let mut announced = false;
        loop {
            tokio::select! {
                result = &mut run => return result,
                () = &mut announce, if !announced => announced = true,
                () = &mut grace_over => {
                    if self.leases.len() > 0 {
                        warn!(
                            jobs_in_progress = self.leases.len(),
                            grace = ?grace,
                            "shutdown grace over, giving back the jobs in progress"
                        );
                    }
                    break;
                }
                () = &mut force => {
                    warn!(
                        jobs_in_progress = self.leases.len(),
                        "second shutdown request, giving back the jobs in progress"
                    );
                    break;
                }
            }
        }
        self.shut_down();
        run.await
    }

    async fn run(self: Arc<Self>) -> Result<(), WorkerError> {
        info!(
            worker_id = %self.worker_id,
            job_types = ?self.registration.job_types,
            concurrency = self.registration.max_concurrency,
            "worker starting"
        );
        let registered = tokio::select! {
            registered = self.register(0) => registered?,
            () = self.draining.cancelled() => false,
        };
        if !registered {
            info!("worker stopped before registering");
            return Ok(());
        }

        let heartbeat = tokio::spawn(Arc::clone(&self).heartbeat_loop().in_current_span());
        let mut attempts = JoinSet::new();
        let leasing = Arc::clone(&self).lease_loop(&mut attempts).await;
        self.finish_attempts(&mut attempts).await;
        self.shut_down();
        let heartbeat = heartbeat
            .await
            .unwrap_or_else(|error| Err(WorkerError::Task(error.to_string())));
        self.deregister().await;
        info!("worker stopped");
        leasing.and(heartbeat)
    }

    /// Stops the worker for good: no more leases nor heartbeats, the handlers still running are
    /// dropped and their jobs given back within [`RELEASE_TIMEOUT`].
    fn shut_down(&self) {
        let _ = self.stopped_at.set(Instant::now());
        self.stop.cancel();
    }

    /// Completes once [`RELEASE_TIMEOUT`] has elapsed since the worker stopped: the reports not
    /// sent by then are dropped.
    async fn release_over(&self) {
        self.stop.cancelled().await;
        let stopped_at = self.stopped_at.get().copied().unwrap_or_else(Instant::now);
        sleep_until(stopped_at + RELEASE_TIMEOUT).await;
    }

    /// Waits for the attempts in progress once the worker takes no more jobs: while it drains,
    /// until they end; once it stops, they give back their job.
    async fn finish_attempts(&self, attempts: &mut JoinSet<()>) {
        if !attempts.is_empty() && !self.stop.is_cancelled() {
            info!(
                jobs_in_progress = attempts.len(),
                "waiting for the jobs in progress"
            );
        }
        while attempts.join_next().await.is_some() {
            if !self.stop.is_cancelled() {
                info!(
                    jobs_in_progress = attempts.len(),
                    "job finished during the drain"
                );
            }
        }
    }

    /// Tells the Control Plane that the worker drains (`DrainWorker`), retrying transient
    /// failures until the worker stops. If the Control Plane refuses it, the pending `LeaseJobs`
    /// is cut, since the Control Plane would not end it: the worker drains on its own.
    async fn announce_drain(&self) {
        let mut backoff = self.retry.backoff();
        loop {
            let message = DrainWorkerRequest {
                worker_id: self.worker_id.clone(),
            };
            let mut client = self.client.clone();
            let call = call(
                CALL_TIMEOUT,
                client.drain_worker(request(message, CALL_TIMEOUT)),
            );
            let response = tokio::select! {
                response = call => response,
                () = self.stop.cancelled() => return,
            };
            match response {
                Ok(_) => {
                    info!("drain announced to the Control Plane");
                    return;
                }
                Err(status) if is_transient(status.code()) => {
                    let delay = backoff.next_delay();
                    warn!(
                        code = ?status.code(),
                        message = status.message(),
                        retry_in = ?delay,
                        "cannot announce the drain, retrying"
                    );
                    if !self.pause(delay, &self.stop).await {
                        return;
                    }
                }
                Err(status) => {
                    warn!(
                        code = ?status.code(),
                        message = status.message(),
                        "the Control Plane refused the drain, draining without it"
                    );
                    self.cut_leasing.cancel();
                    return;
                }
            }
        }
    }

    fn timings(&self) -> Timings {
        *self.timings.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn generation(&self) -> u64 {
        self.registrations.load(Ordering::Acquire)
    }

    /// Registers the worker, retrying transient failures. `seen` is the generation the
    /// caller saw before noticing it must register: if another task registered since, nothing
    /// is done. Returns `false` if the worker stopped first.
    async fn register(&self, seen: u64) -> Result<bool, WorkerError> {
        let _registering = self.register_lock.lock().await;
        if self.generation() != seen {
            return Ok(true);
        }
        let mut backoff = self.retry.backoff();
        loop {
            let mut client = self.client.clone();
            let call = call(
                CALL_TIMEOUT,
                client.register_worker(request(self.registration.clone(), CALL_TIMEOUT)),
            );
            let response = tokio::select! {
                response = call => response,
                () = self.stop.cancelled() => return Ok(false),
            };
            match response {
                Ok(response) => {
                    let timings = Timings::from_registration(&response);
                    *self.timings.lock().unwrap_or_else(PoisonError::into_inner) = timings;
                    if !response.unknown_job_types.is_empty() {
                        warn!(
                            unknown_job_types = ?response.unknown_job_types,
                            "job types missing from the Control Plane catalog: no job of these types will be leased"
                        );
                    }
                    self.registrations.fetch_add(1, Ordering::AcqRel);
                    info!(
                        lease_duration = ?timings.lease_duration,
                        heartbeat_interval = ?timings.heartbeat_interval,
                        "worker registered"
                    );
                    return Ok(true);
                }
                Err(status) if is_transient(status.code()) => {
                    let delay = backoff.next_delay();
                    warn!(
                        code = ?status.code(),
                        message = status.message(),
                        retry_in = ?delay,
                        "cannot register the worker, retrying"
                    );
                    if !self.pause(delay, &self.stop).await {
                        return Ok(false);
                    }
                }
                Err(status) => return Err(WorkerError::rejected("RegisterWorker", &status)),
            }
        }
    }

    /// Takes jobs while slots are free, until the worker drains or stops. A pending `LeaseJobs`
    /// goes on when the worker drains: the Control Plane ends it without job, and the jobs it
    /// brings anyway are executed.
    async fn lease_loop(self: Arc<Self>, attempts: &mut JoinSet<()>) -> Result<(), WorkerError> {
        let result = self.lease_jobs(attempts).await;
        if result.is_err() {
            self.shut_down();
        }
        result
    }

    async fn lease_jobs(self: &Arc<Self>, attempts: &mut JoinSet<()>) -> Result<(), WorkerError> {
        let mut backoff = self.retry.backoff();
        loop {
            while attempts.try_join_next().is_some() {}
            let first = tokio::select! {
                biased;
                () = self.draining.cancelled() => return Ok(()),
                permit = Arc::clone(&self.slots).acquire_owned() => {
                    permit.map_err(|error| WorkerError::Task(error.to_string()))?
                }
            };
            let mut permits = vec![first];
            while let Ok(permit) = Arc::clone(&self.slots).try_acquire_owned() {
                permits.push(permit);
            }

            let generation = self.generation();
            let timeout = LEASE_WAIT + CALL_TIMEOUT;
            let message = LeaseJobsRequest {
                worker_id: self.worker_id.clone(),
                max_jobs: u32::try_from(permits.len()).unwrap_or(u32::MAX),
                wait_timeout: Some(proto_duration(LEASE_WAIT)),
            };
            let mut client = self.client.clone();
            let call = call(timeout, client.lease_jobs(request(message, timeout)));
            let response = tokio::select! {
                response = call => response,
                () = self.cut_leasing.cancelled() => return Ok(()),
            };
            let received_at = Instant::now();
            match response {
                Ok(response) => {
                    backoff.reset();
                    for job in response.jobs {
                        let permit = permits.pop();
                        if permit.is_none() {
                            warn!(job_id = %job.job_id, "the Control Plane leased more jobs than requested");
                        }
                        attempts.spawn(Arc::clone(self).run_attempt(job, received_at, permit));
                    }
                }
                Err(_) if self.draining.is_cancelled() => return Ok(()),
                Err(status) if status.code() == Code::NotFound => {
                    drop(permits);
                    warn!(
                        message = status.message(),
                        "the Control Plane does not know the worker, registering again"
                    );
                    let registered = tokio::select! {
                        registered = self.register(generation) => registered?,
                        () = self.draining.cancelled() => return Ok(()),
                    };
                    if !registered {
                        return Ok(());
                    }
                }
                Err(status) if is_transient(status.code()) => {
                    drop(permits);
                    let delay = backoff.next_delay();
                    warn!(
                        code = ?status.code(),
                        message = status.message(),
                        retry_in = ?delay,
                        "cannot lease jobs, retrying"
                    );
                    if !self.pause(delay, &self.draining).await {
                        return Ok(());
                    }
                }
                Err(status) => return Err(WorkerError::rejected("LeaseJobs", &status)),
            }
        }
    }

    /// Sends one grouped heartbeat every interval, until the worker stops (draining included).
    async fn heartbeat_loop(self: Arc<Self>) -> Result<(), WorkerError> {
        let result = self.send_heartbeats().await;
        if result.is_err() {
            self.shut_down();
        }
        result
    }

    async fn send_heartbeats(&self) -> Result<(), WorkerError> {
        let mut next = Instant::now() + self.timings().heartbeat_interval;
        loop {
            tokio::select! {
                () = sleep_until(next) => {}
                () = self.stop.cancelled() => return Ok(()),
            }
            let Timings {
                lease_duration,
                heartbeat_interval,
            } = self.timings();
            next = (next + heartbeat_interval).max(Instant::now());

            let leases = self.leases.heartbeat();
            let generation = self.generation();
            let timeout = heartbeat_interval.max(MIN_HEARTBEAT_TIMEOUT);
            let message = HeartbeatRequest {
                worker_id: self.worker_id.clone(),
                leases: leases
                    .iter()
                    .map(|(lease_id, progress)| LeaseProgress {
                        lease_id: lease_id.clone(),
                        progress: progress.as_ref().and_then(|progress| progress.fraction),
                        message: progress
                            .as_ref()
                            .and_then(|progress| progress.message.clone()),
                    })
                    .collect(),
            };
            let sent_at = Instant::now();
            let mut client = self.client.clone();
            let call = call(timeout, client.heartbeat(request(message, timeout)));
            let response = tokio::select! {
                response = call => response,
                () = self.stop.cancelled() => return Ok(()),
            };
            match response {
                Ok(response) => {
                    let lost: HashSet<&str> = response.lost.iter().map(String::as_str).collect();
                    for (lease_id, progress) in &leases {
                        if lost.contains(lease_id.as_str()) {
                            warn!(lease_id = %lease_id, "lease lost, cancelling its attempt");
                            self.leases.stop(lease_id, StopReason::Lost);
                        } else {
                            self.leases.extend(lease_id, sent_at + lease_duration);
                            if let Some(progress) = progress {
                                self.leases.accept_progress(lease_id, progress.clone());
                            }
                        }
                    }
                    let received_at = Instant::now();
                    for lease_id in &response.cancel_requested {
                        let held = leases.iter().any(|(held, _)| held == lease_id)
                            && !lost.contains(lease_id.as_str());
                        if !held {
                            debug!(lease_id = %lease_id, "cancellation of a lease not held, ignored");
                        } else if self.leases.request_cancel(lease_id, received_at) {
                            info!(
                                lease_id = %lease_id,
                                grace = ?self.cancel_grace,
                                "job cancelled by its client, cancelling its handler"
                            );
                        }
                    }
                }
                Err(status) if status.code() == Code::NotFound => {
                    warn!(
                        message = status.message(),
                        "the Control Plane does not know the worker, registering again"
                    );
                    if !self.register(generation).await? {
                        return Ok(());
                    }
                    next = Instant::now();
                }
                Err(status) if is_transient(status.code()) => {
                    warn!(
                        code = ?status.code(),
                        message = status.message(),
                        "heartbeat failed, next one at the next interval"
                    );
                }
                Err(status) => return Err(WorkerError::rejected("Heartbeat", &status)),
            }
        }
    }

    /// Executes a leased attempt and reports its outcome, holding one execution slot. Stopped
    /// when the worker stops, it gives its job back (`worker_shutdown`).
    async fn run_attempt(
        self: Arc<Self>,
        job: LeasedJob,
        received_at: Instant,
        permit: Option<OwnedSemaphorePermit>,
    ) {
        let span = info_span!(
            "job",
            job_id = %job.job_id,
            job_type = %job.job_type,
            attempt = job.attempt,
            lease_id = %job.lease_id,
        );
        async move {
            let _slot = permit;
            let cancellation = CancellationToken::new();
            let expires_at = received_at + self.timings().lease_duration;
            let deadline = local_deadline(job.deadline, received_at, SystemTime::now());
            let (handler_cancellation, progress) =
                self.leases
                    .insert(&job.lease_id, expires_at, deadline, cancellation.clone());
            info!("attempt started");
            match self
                .execute(
                    &job,
                    deadline,
                    &cancellation,
                    handler_cancellation,
                    progress,
                )
                .await
            {
                Ok(outcome) => self.report(&job, outcome, &cancellation).await,
                Err(StopReason::Shutdown) => {
                    warn!("worker stopping, giving the job back");
                    let error = JobError::retryable(
                        WORKER_SHUTDOWN,
                        anyhow!("the worker stopped before the end of the attempt"),
                    );
                    self.report(&job, Err(error), &cancellation).await;
                }
                Err(reason) => warn!(reason = reason.as_str(), "attempt stopped, outcome dropped"),
            }
            self.leases.remove(&job.lease_id);
        }
        .instrument(span)
        .await;
    }

    /// Runs the handler in a task of its own, until it ends or the attempt is stopped (lease
    /// lost or expired, deadline reached, worker stopping): the handler is then dropped, its
    /// token cancelled when the worker stops. Once the client cancels
    /// the job, the handler has the cancel grace to return; beyond, it is dropped and the
    /// attempt fails with the retryable code `cancel_grace_exceeded`, reported as cancelled.
    async fn execute(
        &self,
        job: &LeasedJob,
        deadline: Option<Instant>,
        cancellation: &CancellationToken,
        handler_cancellation: CancellationToken,
        progress: ProgressCell,
    ) -> Result<Result<Value, JobError>, StopReason> {
        let Some(handler) = self.handlers.get(job.job_type.as_str()).cloned() else {
            return Ok(Err(JobError::fatal(
                "unsupported_job_type",
                anyhow!(
                    "this worker has no handler for the job type '{}'",
                    job.job_type
                ),
            )));
        };
        let payload = Value::Object(convert::struct_to_json(
            job.payload.clone().unwrap_or_default(),
        ));
        let ctx = JobContext {
            job_id: job.job_id.clone(),
            job_type: job.job_type.clone(),
            attempt: job.attempt,
            lease_id: job.lease_id.clone(),
            deadline,
            cancellation: handler_cancellation.clone(),
            artifacts: self.artifacts.for_job(&job.job_id),
            progress,
        };
        let mut task =
            tokio::spawn(async move { handler.handle(ctx, payload).await }.in_current_span());

        loop {
            let expires_at = self
                .leases
                .expires_at(&job.lease_id)
                .unwrap_or_else(Instant::now);
            let grace_ends_at = self
                .leases
                .cancel_requested_at(&job.lease_id)
                .map(|requested_at| requested_at + self.cancel_grace);
            tokio::select! {
                // An outcome wins over a stop or a grace that ends at the same time.
                biased;
                joined = &mut task => {
                    return Ok(match joined {
                        Ok(outcome) => outcome,
                        Err(error) if error.is_panic() => Err(JobError::retryable(
                            "handler_panicked",
                            anyhow!("the handler panicked: {}", panic_message(&*error.into_panic())),
                        )),
                        Err(error) => Err(JobError::retryable("handler_aborted", anyhow!(error))),
                    });
                }
                () = cancellation.cancelled() => {
                    task.abort();
                    return Err(self.stop_reason(&job.lease_id));
                }
                () = self.stop.cancelled() => {
                    handler_cancellation.cancel();
                    task.abort();
                    return Err(StopReason::Shutdown);
                }
                () = sleep_until(expires_at) => {
                    if self.has_expired(&job.lease_id) {
                        // The lease is capped at the deadline: nothing is reported, the Control
                        // Plane ends the attempt in timeout.
                        let reason = if self.leases.reached_deadline(&job.lease_id, Instant::now()) {
                            StopReason::Deadline
                        } else {
                            StopReason::Expired
                        };
                        self.leases.stop(&job.lease_id, reason);
                        task.abort();
                        return Err(reason);
                    }
                }
                // Until the client cancels the job, wakes up when it does (the token of the
                // handler may also be cancelled by a stop, handled above); then waits for the
                // end of the grace.
                () = async {
                    match grace_ends_at {
                        Some(ends_at) => sleep_until(ends_at).await,
                        None => handler_cancellation.cancelled().await,
                    }
                } => {
                    if grace_ends_at.is_some() {
                        task.abort();
                        warn!(
                            grace = ?self.cancel_grace,
                            "the handler did not return within the cancel grace, abandoning it"
                        );
                        return Ok(Err(JobError::retryable(
                            "cancel_grace_exceeded",
                            anyhow!(
                                "the handler did not return within {:?} of the cancellation of the job",
                                self.cancel_grace
                            ),
                        )));
                    }
                }
            }
        }
    }

    /// Reports the outcome of an attempt, retrying transient failures while the lease runs and,
    /// once the worker stops, for at most [`RELEASE_TIMEOUT`].
    async fn report(
        &self,
        job: &LeasedJob,
        outcome: Result<Value, JobError>,
        cancellation: &CancellationToken,
    ) {
        let outcome = match outcome {
            Ok(value) => tokio::select! {
                result = self.prepare_result(&job.job_id, value) => result,
                () = cancellation.cancelled() => {
                    let reason = self.stop_reason(&job.lease_id);
                    warn!(reason = reason.as_str(), "outcome dropped");
                    return;
                }
                () = self.release_over() => {
                    warn!("the worker stopped before the result was ready, outcome dropped");
                    return;
                }
            },
            Err(error) => Err(error),
        };
        let report = match outcome {
            Ok(result) => {
                info!("attempt succeeded");
                Report::Complete(CompleteJobRequest {
                    lease_id: job.lease_id.clone(),
                    result: Some(result),
                })
            }
            Err(error) => {
                let cancel_requested = self.leases.cancel_requested_at(&job.lease_id).is_some();
                let request = fail_request(&job.lease_id, &error, cancel_requested);
                if request.kind() == FailureKind::Cancelled {
                    info!(code = error.code(), error = %error.message(), "attempt cancelled");
                } else {
                    warn!(
                        code = error.code(),
                        retryable = error.is_retryable(),
                        error = %error.message(),
                        "attempt failed"
                    );
                }
                Report::Fail(request)
            }
        };

        let mut backoff = self.retry.backoff();
        loop {
            if self.has_expired(&job.lease_id) {
                warn!("lease expired before the outcome could be reported, outcome dropped");
                return;
            }
            let response = tokio::select! {
                response = self.send_report(&report) => response,
                () = cancellation.cancelled() => {
                    let reason = self.stop_reason(&job.lease_id);
                    warn!(reason = reason.as_str(), "outcome dropped");
                    return;
                }
                () = self.release_over() => {
                    warn!("the worker stopped before the outcome was reported, outcome dropped");
                    return;
                }
            };
            match response {
                Ok(()) => {
                    info!("outcome reported");
                    return;
                }
                Err(status) if status.code() == Code::FailedPrecondition => {
                    warn!(
                        message = status.message(),
                        "the Control Plane refused the outcome: the lease is no longer valid, outcome dropped"
                    );
                    return;
                }
                Err(status) if is_transient(status.code()) => {
                    let delay = backoff.next_delay();
                    warn!(
                        code = ?status.code(),
                        message = status.message(),
                        retry_in = ?delay,
                        "cannot report the outcome, retrying"
                    );
                    let expires_at = self
                        .leases
                        .expires_at(&job.lease_id)
                        .unwrap_or_else(Instant::now);
                    tokio::select! {
                        () = sleep(delay) => {}
                        () = sleep_until(expires_at) => {}
                        () = cancellation.cancelled() => {}
                        () = self.release_over() => {}
                    }
                }
                Err(status) => {
                    error!(
                        code = ?status.code(),
                        message = status.message(),
                        "the Control Plane rejected the outcome, outcome dropped"
                    );
                    return;
                }
            }
        }
    }

    async fn send_report(&self, report: &Report) -> Result<(), Status> {
        let mut client = self.client.clone();
        match report {
            Report::Complete(message) => call(
                CALL_TIMEOUT,
                client.complete_job(request(message.clone(), CALL_TIMEOUT)),
            )
            .await
            .map(drop),
            Report::Fail(message) => call(
                CALL_TIMEOUT,
                client.fail_job(request(message.clone(), CALL_TIMEOUT)),
            )
            .await
            .map(drop),
        }
    }

    /// The result to send to the Control Plane: a JSON object (`null` counts as `{}`), inline
    /// up to 1 MiB, otherwise uploaded as an artifact and replaced by
    /// `{ "resultArtifact": "artifact://…" }` (F012 decision).
    async fn prepare_result(&self, job_id: &str, value: Value) -> Result<Struct, JobError> {
        let object = match value {
            Value::Null => Map::new(),
            Value::Object(object) => object,
            other => {
                return Err(JobError::fatal(
                    "invalid_result",
                    anyhow!(
                        "the handler returned {}, a JSON object is expected",
                        json_kind(&other)
                    ),
                ));
            }
        };
        let result = convert::json_to_struct(object);
        // Measured as the Control Plane does: compact JSON of the value as sent.
        let json = serde_json::to_vec(&Value::Object(convert::struct_to_json(result.clone())))
            .map_err(|error| JobError::fatal("invalid_result", error))?;
        if json.len() <= MAX_INLINE_RESULT_BYTES {
            return Ok(result);
        }

        info!(
            size_bytes = json.len(),
            "result over 1 MiB, uploading it as an artifact"
        );
        let artifact = self
            .artifacts
            .for_job(job_id)
            .upload("application/json", Some("result.json"), &json)
            .await
            .map_err(|error| {
                let retryable = error.is_retryable();
                let error = anyhow::Error::new(error).context("cannot upload the result");
                if retryable {
                    JobError::retryable("result_upload_failed", error)
                } else {
                    JobError::fatal("result_upload_failed", error)
                }
            })?;
        let reference =
            Map::from_iter([("resultArtifact".to_owned(), Value::String(artifact.uri))]);
        Ok(convert::json_to_struct(reference))
    }

    async fn deregister(&self) {
        if self.generation() == 0 {
            return;
        }
        let message = DeregisterWorkerRequest {
            worker_id: self.worker_id.clone(),
        };
        let response = call(
            DEREGISTER_TIMEOUT,
            self.client
                .clone()
                .deregister_worker(request(message, DEREGISTER_TIMEOUT)),
        )
        .await;
        match response {
            Ok(_) => info!("worker deregistered"),
            Err(status) => warn!(
                code = ?status.code(),
                message = status.message(),
                "cannot deregister the worker, its leases expire anyway"
            ),
        }
    }

    fn has_expired(&self, lease_id: &str) -> bool {
        self.leases
            .expires_at(lease_id)
            .is_none_or(|expires_at| expires_at <= Instant::now())
    }

    fn stop_reason(&self, lease_id: &str) -> StopReason {
        self.leases
            .stop_reason(lease_id)
            .unwrap_or(StopReason::Shutdown)
    }

    /// Waits `delay`; `false` if `until` is cancelled first.
    async fn pause(&self, delay: Duration, until: &CancellationToken) -> bool {
        tokio::select! {
            () = sleep(delay) => true,
            () = until.cancelled() => false,
        }
    }
}

/// The deadline of a lease on the monotonic clock: `received_at` plus the time left, at
/// `now`, until the `deadline` sent by the Control Plane (none if already passed). The clock of
/// the worker may differ from the Control Plane's: the Control Plane decides the timeout anyway.
fn local_deadline(
    deadline: Option<prost_types::Timestamp>,
    received_at: Instant,
    now: SystemTime,
) -> Option<Instant> {
    let deadline = SystemTime::try_from(deadline?).ok()?;
    Some(received_at + deadline.duration_since(now).unwrap_or_default())
}

/// The `FailJob` of an error. Once the client cancelled the job, a retryable error confirms the
/// cancellation (`CANCELLED`, its code kept); a fatal one stays a real error.
fn fail_request(lease_id: &str, error: &JobError, cancel_requested: bool) -> FailJobRequest {
    let kind = match (error.is_retryable(), cancel_requested) {
        (true, true) => FailureKind::Cancelled,
        (true, false) => FailureKind::Retryable,
        (false, _) => FailureKind::Fatal,
    };
    FailJobRequest {
        lease_id: lease_id.to_owned(),
        kind: kind.into(),
        error_code: error_code(error.code()),
        error_message: error.message(),
    }
}

/// An error code the Control Plane accepts: `unspecified` if blank, cut to 128 UTF-16 code
/// units if longer.
fn error_code(code: &str) -> String {
    if code.trim().is_empty() {
        return "unspecified".to_owned();
    }
    let mut length = 0;
    code.chars()
        .take_while(|c| {
            length += c.len_utf16();
            length <= MAX_ERROR_CODE_LENGTH
        })
        .collect()
}

fn json_kind(value: &Value) -> &'static str {
    match value {
        Value::Null => "null",
        Value::Bool(_) => "a boolean",
        Value::Number(_) => "a number",
        Value::String(_) => "a string",
        Value::Array(_) => "an array",
        Value::Object(_) => "an object",
    }
}

fn panic_message(payload: &(dyn Any + Send)) -> String {
    payload
        .downcast_ref::<&str>()
        .map(|message| (*message).to_owned())
        .or_else(|| payload.downcast_ref::<String>().cloned())
        .unwrap_or_else(|| "panic payload that is not a string".to_owned())
}

/// A request with a deadline sent to the Control Plane (`grpc-timeout`).
fn request<T>(message: T, timeout: Duration) -> Request<T> {
    let mut request = Request::new(message);
    request.set_timeout(timeout);
    request
}

/// Awaits a call for at most `timeout`; beyond, the call is dropped and `DEADLINE_EXCEEDED`.
async fn call<T>(
    timeout: Duration,
    call: impl Future<Output = Result<tonic::Response<T>, Status>>,
) -> Result<T, Status> {
    match tokio::time::timeout(timeout, call).await {
        Ok(response) => response.map(tonic::Response::into_inner),
        Err(_) => Err(Status::deadline_exceeded(format!(
            "no answer within {timeout:?}"
        ))),
    }
}

fn proto_duration(duration: Duration) -> prost_types::Duration {
    prost_types::Duration {
        seconds: i64::try_from(duration.as_secs()).unwrap_or(i64::MAX),
        nanos: i32::try_from(duration.subsec_nanos()).unwrap_or_default(),
    }
}

/// A strictly positive Protobuf duration.
fn positive_duration(duration: Option<&prost_types::Duration>) -> Option<Duration> {
    let duration = duration?;
    let seconds = u64::try_from(duration.seconds).ok()?;
    let nanos = u32::try_from(duration.nanos).ok()?;
    Some(Duration::new(seconds, nanos)).filter(|duration| !duration.is_zero())
}

/// The shutdown signals of the process: Ctrl+C (SIGINT), and SIGTERM on Unix.
struct Signals {
    #[cfg(unix)]
    interrupt: tokio::signal::unix::Signal,
    #[cfg(unix)]
    terminate: tokio::signal::unix::Signal,
    #[cfg(windows)]
    ctrl_c: tokio::signal::windows::CtrlC,
}

impl Signals {
    #[cfg(unix)]
    fn listen() -> std::io::Result<Self> {
        use tokio::signal::unix::{SignalKind, signal};

        Ok(Self {
            interrupt: signal(SignalKind::interrupt())?,
            terminate: signal(SignalKind::terminate())?,
        })
    }

    #[cfg(windows)]
    fn listen() -> std::io::Result<Self> {
        Ok(Self {
            ctrl_c: tokio::signal::windows::ctrl_c()?,
        })
    }

    /// Completes at the next signal; never if they can no longer be received.
    #[cfg(unix)]
    async fn recv(&mut self) {
        let received = tokio::select! {
            received = self.interrupt.recv() => received,
            received = self.terminate.recv() => received,
        };
        if received.is_none() {
            error!("cannot listen for shutdown signals any more");
            std::future::pending::<()>().await;
        }
    }

    /// Completes at the next signal; never if they can no longer be received.
    #[cfg(windows)]
    async fn recv(&mut self) {
        if self.ctrl_c.recv().await.is_none() {
            error!("cannot listen for Ctrl+C any more");
            std::future::pending::<()>().await;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn error_codes_are_never_blank_nor_too_long() {
        assert_eq!(error_code("invalid_payload"), "invalid_payload");
        assert_eq!(error_code(""), "unspecified");
        assert_eq!(error_code("  "), "unspecified");
        assert_eq!(error_code(&"x".repeat(200)), "x".repeat(128));
        // '𝄞' counts for two UTF-16 code units, as in the Control Plane.
        let code = format!("{}𝄞", "x".repeat(127));
        assert_eq!(error_code(&code), "x".repeat(127));
    }

    #[test]
    fn maps_errors_to_their_failure_kind() {
        let retryable = fail_request(
            "lease",
            &JobError::retryable("network_error", anyhow!("cut")),
            false,
        );
        let fatal = fail_request(
            "lease",
            &JobError::fatal("invalid_payload", anyhow!("bad")),
            false,
        );

        assert_eq!(retryable.kind(), FailureKind::Retryable);
        assert_eq!(retryable.error_code, "network_error");
        assert_eq!(retryable.error_message, "cut");
        assert_eq!(fatal.kind(), FailureKind::Fatal);
        assert_eq!(fatal.lease_id, "lease");
    }

    #[test]
    fn once_the_job_is_cancelled_a_retryable_error_confirms_it_and_a_fatal_one_stays_fatal() {
        let cancelled = fail_request(
            "lease",
            &JobError::retryable("cancelled", anyhow!("stopped at line 2048")),
            true,
        );
        let fatal = fail_request(
            "lease",
            &JobError::fatal("malformed_csv", anyhow!("line 3")),
            true,
        );

        assert_eq!(cancelled.kind(), FailureKind::Cancelled);
        assert_eq!(cancelled.error_code, "cancelled");
        assert_eq!(cancelled.error_message, "stopped at line 2048");
        assert_eq!(fatal.kind(), FailureKind::Fatal);
        assert_eq!(fatal.error_code, "malformed_csv");
    }

    #[test]
    fn converts_the_deadline_to_the_time_left_on_the_monotonic_clock() {
        let received_at = Instant::now();
        let now = SystemTime::UNIX_EPOCH + Duration::from_secs(1_000_000);
        let at = |offset: Duration| Some(prost_types::Timestamp::from(now + offset));

        assert_eq!(local_deadline(None, received_at, now), None);
        assert_eq!(
            local_deadline(at(Duration::from_secs(60)), received_at, now),
            Some(received_at + Duration::from_secs(60))
        );
        // Already passed (or clocks apart): the attempt stops at once.
        let passed = Some(prost_types::Timestamp::from(now - Duration::from_secs(5)));
        assert_eq!(local_deadline(passed, received_at, now), Some(received_at));
    }

    #[test]
    fn takes_the_lease_timing_of_the_registration() {
        let response = RegisterWorkerResponse {
            lease_duration: Some(proto_duration(Duration::from_secs(30))),
            heartbeat_interval: Some(proto_duration(Duration::from_millis(10_500))),
            unknown_job_types: Vec::new(),
        };
        let timings = Timings::from_registration(&response);
        assert_eq!(timings.lease_duration, Duration::from_secs(30));
        assert_eq!(timings.heartbeat_interval, Duration::from_millis(10_500));

        let missing = Timings::from_registration(&RegisterWorkerResponse::default());
        assert_eq!(missing.lease_duration, DEFAULT_LEASE_DURATION);
        assert_eq!(missing.heartbeat_interval, DEFAULT_HEARTBEAT_INTERVAL);
    }

    #[test]
    fn reads_the_message_of_a_panic() {
        assert_eq!(panic_message(&"boom"), "boom");
        assert_eq!(panic_message(&String::from("bang")), "bang");
        assert_eq!(panic_message(&42), "panic payload that is not a string");
    }
}
