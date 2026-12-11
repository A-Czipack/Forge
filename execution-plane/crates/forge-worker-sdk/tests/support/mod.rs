//! A fake Control Plane for the SDK tests: the worker protocol (tonic server generated from
//! `contracts/proto`) and the artifact API, served in process over TLS on 127.0.0.1 with a
//! self-signed certificate that the worker trusts through its configuration, as it would trust
//! the development certificate of `Forge.Api`.

#![allow(dead_code, clippy::unwrap_used, clippy::expect_used)]

use std::collections::{HashMap, HashSet, VecDeque};
use std::future::Future;
use std::net::SocketAddr;
use std::num::NonZeroU32;
use std::pin::Pin;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::{Duration, SystemTime};

use axum::body::Body;
use axum::extract::{DefaultBodyLimit, Path, State as AxumState};
use axum::http::header::CONTENT_TYPE;
use axum::http::{HeaderMap, StatusCode};
use axum::response::{IntoResponse, Response as AxumResponse};
use axum::routing::{get, post};
use forge_proto::forge::v1::worker_service_server::{WorkerService, WorkerServiceServer};
use forge_proto::forge::v1::{
    CompleteJobRequest, CompleteJobResponse, DeregisterWorkerRequest, DeregisterWorkerResponse,
    DrainWorkerRequest, DrainWorkerResponse, FailJobRequest, FailJobResponse, FailureKind,
    HeartbeatRequest, HeartbeatResponse, LeaseJobsRequest, LeaseJobsResponse, LeasedJob,
    RegisterWorkerRequest, RegisterWorkerResponse,
};
use forge_worker_sdk::{
    JobContext, JobError, JobHandler, WorkerBuilder, WorkerConfig, WorkerError,
};
use prost_types::value::Kind;
use serde_json::{Value, json};
use tokio::net::TcpListener;
use tokio::sync::{Notify, oneshot};
use tokio::task::JoinHandle;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use tonic::service::Routes;
use tonic::transport::server::TcpIncoming;
use tonic::transport::{Identity, Server, ServerTlsConfig};
use tonic::{Request, Response, Status};

/// Longest wait of a test for something to happen.
pub const WAIT: Duration = Duration::from_secs(10);

/// A gRPC call of the worker protocol.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Rpc {
    RegisterWorker,
    LeaseJobs,
    Heartbeat,
    CompleteJob,
    FailJob,
    DeregisterWorker,
    DrainWorker,
}

/// Outcome of an attempt, as received by the fake.
#[derive(Clone, Debug, PartialEq)]
pub enum Outcome {
    Completed(Value),
    Failed {
        kind: FailureKind,
        code: String,
        message: String,
    },
}

#[derive(Clone, Debug)]
pub struct Lease {
    pub job_id: String,
    pub worker_id: String,
    pub expires_at: Instant,
    /// Deadline of the attempt, for a job with a timeout: the lease never goes beyond it.
    pub deadline: Option<Instant>,
    pub lost: bool,
    /// Set by [`FakeControlPlane::cancel`]: returned in `cancel_requested` by each heartbeat
    /// that extends the lease.
    pub cancel_requested: bool,
    pub outcome: Option<Outcome>,
}

#[derive(Clone, Debug)]
pub struct StoredArtifact {
    pub content_type: String,
    pub file_name: Option<String>,
    pub job_id: Option<String>,
    pub content: Vec<u8>,
}

struct QueuedJob {
    job_id: String,
    job_type: String,
    payload: prost_types::Struct,
    timeout: Option<Duration>,
}

/// What the fake received and holds.
#[derive(Default)]
pub struct State {
    pub registrations: Vec<RegisterWorkerRequest>,
    pub known_workers: HashSet<String>,
    pub lease_requests: Vec<u32>,
    pub heartbeats: Vec<Vec<String>>,
    /// Heartbeats accepted, as received (with the progress of each lease).
    pub heartbeat_requests: Vec<HeartbeatRequest>,
    pub deregistrations: Vec<String>,
    /// Workers draining (F022): leased nothing until they register again.
    pub draining: HashSet<String>,
    /// Drains accepted, by worker id, in order.
    pub drains: Vec<String>,
    pub leases: HashMap<String, Lease>,
    pub calls: HashMap<Rpc, usize>,
    pub artifacts: HashMap<String, StoredArtifact>,
    pub upload_attempts: usize,
    pub failed_uploads: usize,
    queue: VecDeque<QueuedJob>,
    scripted: HashMap<Rpc, VecDeque<Status>>,
    scripted_uploads: VecDeque<StatusCode>,
}

impl State {
    pub fn calls(&self, rpc: Rpc) -> usize {
        self.calls.get(&rpc).copied().unwrap_or_default()
    }

    /// Leases accepted and not ended, lost nor expired.
    pub fn held_leases(&self) -> usize {
        let now = Instant::now();
        self.leases
            .values()
            .filter(|lease| !lease.lost && lease.outcome.is_none() && lease.expires_at > now)
            .count()
    }

    pub fn lease_of(&self, job_id: &str) -> Option<String> {
        self.leases
            .iter()
            .find(|(_, lease)| lease.job_id == job_id)
            .map(|(lease_id, _)| lease_id.clone())
    }

    pub fn outcome_of(&self, job_id: &str) -> Option<Outcome> {
        self.leases
            .values()
            .find(|lease| lease.job_id == job_id && lease.outcome.is_some())
            .and_then(|lease| lease.outcome.clone())
    }

    pub fn outcomes(&self) -> usize {
        self.leases
            .values()
            .filter(|lease| lease.outcome.is_some())
            .count()
    }

    /// Fails the next call to `rpc` with `status` (checked before anything else).
    fn scripted_failure(&mut self, rpc: Rpc) -> Option<Status> {
        *self.calls.entry(rpc).or_default() += 1;
        self.scripted.get_mut(&rpc).and_then(VecDeque::pop_front)
    }
}

pub struct Shared {
    state: Mutex<State>,
    changed: Notify,
    lease_duration: Duration,
    heartbeat_interval: Duration,
    ids: AtomicU64,
    /// Cancelled when the running server stops: ends the long polls.
    stopping: Mutex<CancellationToken>,
}

impl Shared {
    pub fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap()
    }

    fn update<T>(&self, change: impl FnOnce(&mut State) -> T) -> T {
        let result = change(&mut self.state());
        self.changed.notify_waiters();
        result
    }

    fn next_id(&self) -> String {
        let n = self.ids.fetch_add(1, Ordering::Relaxed) + 1;
        format!("0193a000-0000-7000-8000-{n:012x}")
    }

    fn stopping(&self) -> CancellationToken {
        self.stopping.lock().unwrap().clone()
    }
}

/// The fake Control Plane. Its state survives [`stop`](Self::stop) and
/// [`restart`](Self::restart), like the database of a real one.
pub struct FakeControlPlane {
    shared: Arc<Shared>,
    addr: SocketAddr,
    cert_pem: String,
    key_pem: String,
    server: Option<JoinHandle<()>>,
}

impl FakeControlPlane {
    /// Leases of 5 s, heartbeats every 300 ms.
    pub async fn start() -> Self {
        Self::start_with(Duration::from_secs(5), Duration::from_millis(300)).await
    }

    pub async fn start_with(lease_duration: Duration, heartbeat_interval: Duration) -> Self {
        init_tracing();
        let certificate = rcgen::generate_simple_self_signed(vec![
            "127.0.0.1".to_owned(),
            "localhost".to_owned(),
        ])
        .unwrap();
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let mut fake = Self {
            shared: Arc::new(Shared {
                state: Mutex::new(State::default()),
                changed: Notify::new(),
                lease_duration,
                heartbeat_interval,
                ids: AtomicU64::new(0),
                stopping: Mutex::new(CancellationToken::new()),
            }),
            addr: listener.local_addr().unwrap(),
            cert_pem: certificate.cert.pem(),
            key_pem: certificate.signing_key.serialize_pem(),
            server: None,
        };
        fake.serve(listener);
        fake
    }

    pub fn url(&self) -> String {
        format!("https://{}", self.addr)
    }

    pub fn ca_pem(&self) -> Vec<u8> {
        self.cert_pem.clone().into_bytes()
    }

    pub fn heartbeat_interval(&self) -> Duration {
        self.shared.heartbeat_interval
    }

    pub fn state(&self) -> MutexGuard<'_, State> {
        self.shared.state()
    }

    /// A worker configuration for this Control Plane, with fast retries.
    pub fn worker(&self, worker_id: &str, concurrency: u32) -> WorkerBuilder {
        Self::builder(self.config(worker_id, concurrency))
    }

    /// A worker of this configuration, with fast retries.
    pub fn builder(config: WorkerConfig) -> WorkerBuilder {
        WorkerBuilder::new(config)
            .version("test")
            .retry_backoff(Duration::from_millis(50), Duration::from_millis(200))
    }

    pub fn config(&self, worker_id: &str, concurrency: u32) -> WorkerConfig {
        WorkerConfig::new(self.url())
            .unwrap()
            .with_ca_certificate_pem(self.ca_pem())
            .with_worker_id(worker_id)
            .unwrap()
            .with_concurrency(NonZeroU32::new(concurrency).unwrap())
    }

    /// Queues a job; returns its id.
    pub fn enqueue(&self, job_type: &str, payload: Value) -> String {
        self.enqueue_with_timeout(job_type, payload, None)
    }

    /// Queues a job whose attempts have the timeout given; returns its id.
    pub fn enqueue_with_timeout(
        &self,
        job_type: &str,
        payload: Value,
        timeout: Option<Duration>,
    ) -> String {
        let job_id = self.shared.next_id();
        let Value::Object(payload) = payload else {
            panic!("a payload is a JSON object");
        };
        let payload = json_to_struct(payload);
        self.shared.update(|state| {
            state.queue.push_back(QueuedJob {
                job_id: job_id.clone(),
                job_type: job_type.to_owned(),
                payload,
                timeout,
            });
        });
        job_id
    }

    /// Reports the lease as lost at the next heartbeat.
    pub fn lose_lease(&self, lease_id: &str) {
        self.shared
            .update(|state| state.leases.get_mut(lease_id).unwrap().lost = true);
    }

    /// Cancels the job of the lease, as a client would: the next heartbeats return the lease in
    /// `cancel_requested`.
    pub fn cancel(&self, lease_id: &str) {
        self.shared
            .update(|state| state.leases.get_mut(lease_id).unwrap().cancel_requested = true);
    }

    /// Forgets every worker, as a Control Plane whose database was reset.
    pub fn forget_workers(&self) {
        self.shared.update(|state| state.known_workers.clear());
    }

    /// Fails the next `count` calls to `rpc` with `status`.
    pub fn fail_next(&self, rpc: Rpc, status: Status, count: usize) {
        self.shared.update(|state| {
            let queue = state.scripted.entry(rpc).or_default();
            queue.extend(std::iter::repeat_n(status, count));
        });
    }

    /// Answers the next upload with `status`.
    pub fn refuse_next_upload(&self, status: StatusCode) {
        self.shared
            .update(|state| state.scripted_uploads.push_back(status));
    }

    pub fn put_artifact(&self, content_type: &str, content: Vec<u8>) -> String {
        let id = self.shared.next_id();
        self.shared.update(|state| {
            state.artifacts.insert(
                id.clone(),
                StoredArtifact {
                    content_type: content_type.to_owned(),
                    file_name: None,
                    job_id: None,
                    content,
                },
            );
        });
        format!("artifact://{id}")
    }

    /// Waits until `check` returns something, at most [`WAIT`].
    pub async fn wait_for<T>(&self, what: &str, check: impl Fn(&State) -> Option<T>) -> T {
        let deadline = Instant::now() + WAIT;
        loop {
            let changed = self.shared.changed.notified();
            tokio::pin!(changed);
            changed.as_mut().enable();
            if let Some(found) = check(&self.state()) {
                return found;
            }
            tokio::select! {
                () = changed => {}
                () = tokio::time::sleep(Duration::from_millis(20)) => {}
                () = tokio::time::sleep_until(deadline) => panic!("timed out waiting for {what}"),
            }
        }
    }

    pub async fn wait_outcome(&self, job_id: &str) -> Outcome {
        self.wait_for(&format!("the outcome of {job_id}"), |state| {
            state.outcome_of(job_id)
        })
        .await
    }

    pub async fn wait_lease(&self, job_id: &str) -> String {
        self.wait_for(&format!("a lease of {job_id}"), |state| {
            state.lease_of(job_id)
        })
        .await
    }

    /// Stops serving, like a Control Plane shutting down: connections are closed, the state is
    /// kept.
    pub async fn stop(&mut self) {
        self.shared.stopping().cancel();
        if let Some(server) = self.server.take() {
            let abort = server.abort_handle();
            if tokio::time::timeout(Duration::from_secs(5), server)
                .await
                .is_err()
            {
                abort.abort();
            }
        }
    }

    /// Serves again on the same address.
    pub async fn restart(&mut self) {
        assert!(self.server.is_none(), "the fake Control Plane is running");
        *self.shared.stopping.lock().unwrap() = CancellationToken::new();
        let deadline = Instant::now() + WAIT;
        let listener = loop {
            match TcpListener::bind(self.addr).await {
                Ok(listener) => break listener,
                Err(error) if Instant::now() < deadline => {
                    tracing::debug!(%error, "address still in use");
                    tokio::time::sleep(Duration::from_millis(50)).await;
                }
                Err(error) => panic!("cannot listen on {} again: {error}", self.addr),
            }
        };
        self.serve(listener);
    }

    fn serve(&mut self, listener: TcpListener) {
        let artifacts = axum::Router::new()
            .route("/api/v1/artifacts", post(upload))
            .route("/api/v1/artifacts/{id}", get(download))
            .layer(DefaultBodyLimit::disable())
            .with_state(Arc::clone(&self.shared));
        let routes = Routes::from(artifacts).add_service(WorkerServiceServer::new(FakeService {
            shared: Arc::clone(&self.shared),
        }));
        let identity = Identity::from_pem(&self.cert_pem, &self.key_pem);
        let stopping = self.shared.stopping();
        self.server = Some(tokio::spawn(async move {
            Server::builder()
                .tls_config(ServerTlsConfig::new().identity(identity))
                .unwrap()
                .add_routes(routes)
                .serve_with_incoming_shutdown(
                    TcpIncoming::from(listener),
                    stopping.cancelled_owned(),
                )
                .await
                .unwrap();
        }));
    }
}

impl Drop for FakeControlPlane {
    fn drop(&mut self) {
        self.shared.stopping().cancel();
        if let Some(server) = self.server.take() {
            server.abort();
        }
    }
}

struct FakeService {
    shared: Arc<Shared>,
}

#[tonic::async_trait]
impl WorkerService for FakeService {
    async fn register_worker(
        &self,
        request: Request<RegisterWorkerRequest>,
    ) -> Result<Response<RegisterWorkerResponse>, Status> {
        let request = request.into_inner();
        self.shared.update(|state| {
            if let Some(status) = state.scripted_failure(Rpc::RegisterWorker) {
                return Err(status);
            }
            state.known_workers.insert(request.worker_id.clone());
            state.draining.remove(&request.worker_id);
            state.registrations.push(request);
            Ok(())
        })?;
        Ok(Response::new(RegisterWorkerResponse {
            lease_duration: Some(proto_duration(self.shared.lease_duration)),
            heartbeat_interval: Some(proto_duration(self.shared.heartbeat_interval)),
            unknown_job_types: Vec::new(),
        }))
    }

    async fn lease_jobs(
        &self,
        request: Request<LeaseJobsRequest>,
    ) -> Result<Response<LeaseJobsResponse>, Status> {
        let request = request.into_inner();
        self.shared.update(|state| {
            if let Some(status) = state.scripted_failure(Rpc::LeaseJobs) {
                return Err(status);
            }
            if !state.known_workers.contains(&request.worker_id) {
                return Err(Status::not_found("unknown worker"));
            }
            state.lease_requests.push(request.max_jobs);
            Ok(())
        })?;

        let wait = request
            .wait_timeout
            .map(|wait| Duration::from_secs(u64::try_from(wait.seconds).unwrap_or_default()))
            .unwrap_or_default()
            .min(Duration::from_secs(20));
        let deadline = Instant::now() + wait;
        let stopping = self.shared.stopping();
        loop {
            let changed = self.shared.changed.notified();
            tokio::pin!(changed);
            changed.as_mut().enable();
            // A draining worker is leased nothing, and its pending long poll ends at once.
            if self.shared.state().draining.contains(&request.worker_id) {
                return Ok(Response::new(LeaseJobsResponse { jobs: Vec::new() }));
            }
            let jobs = self.take_jobs(&request);
            if !jobs.is_empty() || Instant::now() >= deadline {
                return Ok(Response::new(LeaseJobsResponse { jobs }));
            }
            tokio::select! {
                () = changed => {}
                () = tokio::time::sleep_until(deadline) => {}
                () = stopping.cancelled() => return Err(Status::unavailable("shutting down")),
            }
        }
    }

    async fn heartbeat(
        &self,
        request: Request<HeartbeatRequest>,
    ) -> Result<Response<HeartbeatResponse>, Status> {
        let request = request.into_inner();
        let lease_duration = self.shared.lease_duration;
        self.shared.update(|state| {
            if let Some(status) = state.scripted_failure(Rpc::Heartbeat) {
                return Err(status);
            }
            if !state.known_workers.contains(&request.worker_id) {
                return Err(Status::not_found("unknown worker"));
            }
            let now = Instant::now();
            let lease_ids: Vec<String> =
                request.leases.iter().map(|l| l.lease_id.clone()).collect();
            let mut lost = Vec::new();
            let mut cancel_requested = Vec::new();
            let mut extended = false;
            for lease_id in &lease_ids {
                match state.leases.get_mut(lease_id) {
                    Some(lease)
                        if !lease.lost
                            && lease.outcome.is_none()
                            && lease.expires_at > now
                            && lease.worker_id == request.worker_id =>
                    {
                        lease.expires_at = lease
                            .expires_at
                            .max(cap(now + lease_duration, lease.deadline));
                        extended = true;
                        if lease.cancel_requested {
                            cancel_requested.push(lease_id.clone());
                        }
                    }
                    _ => lost.push(lease_id.clone()),
                }
            }
            state.heartbeats.push(lease_ids);
            state.heartbeat_requests.push(request.clone());
            Ok(Response::new(HeartbeatResponse {
                extended_until: extended
                    .then(|| prost_types::Timestamp::from(SystemTime::now() + lease_duration)),
                cancel_requested,
                lost,
            }))
        })
    }

    async fn complete_job(
        &self,
        request: Request<CompleteJobRequest>,
    ) -> Result<Response<CompleteJobResponse>, Status> {
        let request = request.into_inner();
        let result = struct_to_json(request.result.unwrap_or_default());
        self.end(
            Rpc::CompleteJob,
            &request.lease_id,
            Outcome::Completed(result),
        )?;
        Ok(Response::new(CompleteJobResponse {}))
    }

    async fn fail_job(
        &self,
        request: Request<FailJobRequest>,
    ) -> Result<Response<FailJobResponse>, Status> {
        let request = request.into_inner();
        let outcome = Outcome::Failed {
            kind: request.kind(),
            code: request.error_code.clone(),
            message: request.error_message.clone(),
        };
        self.end(Rpc::FailJob, &request.lease_id, outcome)?;
        Ok(Response::new(FailJobResponse {}))
    }

    async fn deregister_worker(
        &self,
        request: Request<DeregisterWorkerRequest>,
    ) -> Result<Response<DeregisterWorkerResponse>, Status> {
        let request = request.into_inner();
        self.shared.update(|state| {
            if let Some(status) = state.scripted_failure(Rpc::DeregisterWorker) {
                return Err(status);
            }
            state.known_workers.remove(&request.worker_id);
            state.draining.remove(&request.worker_id);
            state.deregistrations.push(request.worker_id);
            Ok(Response::new(DeregisterWorkerResponse {}))
        })
    }

    async fn drain_worker(
        &self,
        request: Request<DrainWorkerRequest>,
    ) -> Result<Response<DrainWorkerResponse>, Status> {
        let request = request.into_inner();
        self.shared.update(|state| {
            if let Some(status) = state.scripted_failure(Rpc::DrainWorker) {
                return Err(status);
            }
            if !state.known_workers.contains(&request.worker_id) {
                return Err(Status::not_found("unknown worker"));
            }
            state.draining.insert(request.worker_id.clone());
            state.drains.push(request.worker_id);
            Ok(Response::new(DrainWorkerResponse {}))
        })
    }
}

impl FakeService {
    fn take_jobs(&self, request: &LeaseJobsRequest) -> Vec<LeasedJob> {
        let lease_duration = self.shared.lease_duration;
        // No notification when nothing is taken: it would wake this long poll again at once.
        if self.shared.state().queue.is_empty() {
            return Vec::new();
        }
        self.shared.update(|state| {
            let mut jobs = Vec::new();
            while jobs.len() < request.max_jobs as usize {
                let Some(job) = state.queue.pop_front() else {
                    break;
                };
                let lease_id = self.shared.next_id();
                let (now, system_now) = (Instant::now(), SystemTime::now());
                let deadline = job.timeout.map(|timeout| now + timeout);
                state.leases.insert(
                    lease_id.clone(),
                    Lease {
                        job_id: job.job_id.clone(),
                        worker_id: request.worker_id.clone(),
                        expires_at: cap(now + lease_duration, deadline),
                        deadline,
                        lost: false,
                        cancel_requested: false,
                        outcome: None,
                    },
                );
                jobs.push(LeasedJob {
                    job_id: job.job_id,
                    job_type: job.job_type,
                    lease_id,
                    attempt: 1,
                    lease_expires_at: Some(prost_types::Timestamp::from(
                        system_now
                            + job
                                .timeout
                                .map_or(lease_duration, |t| t.min(lease_duration)),
                    )),
                    deadline: job
                        .timeout
                        .map(|timeout| prost_types::Timestamp::from(system_now + timeout)),
                    payload: Some(job.payload),
                    trace_context: HashMap::new(),
                });
            }
            jobs
        })
    }

    /// Records the outcome under a valid lease; a replay of the same outcome succeeds.
    fn end(&self, rpc: Rpc, lease_id: &str, outcome: Outcome) -> Result<(), Status> {
        self.shared.update(|state| {
            if let Some(status) = state.scripted_failure(rpc) {
                return Err(status);
            }
            let lease = state
                .leases
                .get_mut(lease_id)
                .ok_or_else(|| Status::failed_precondition("unknown lease"))?;
            match &lease.outcome {
                Some(recorded) if *recorded == outcome => Ok(()),
                Some(_) => Err(Status::failed_precondition("another outcome was recorded")),
                None if lease.lost || lease.expires_at <= Instant::now() => {
                    Err(Status::failed_precondition("lease lost or expired"))
                }
                None => {
                    lease.outcome = Some(outcome);
                    Ok(())
                }
            }
        })
    }
}

async fn upload(
    AxumState(shared): AxumState<Arc<Shared>>,
    headers: HeaderMap,
    body: Body,
) -> AxumResponse {
    shared.update(|state| state.upload_attempts += 1);
    let Ok(content) = axum::body::to_bytes(body, usize::MAX).await else {
        shared.update(|state| state.failed_uploads += 1);
        return StatusCode::BAD_REQUEST.into_response();
    };
    if let Some(status) = shared.update(|state| state.scripted_uploads.pop_front()) {
        return (status, "refused by the fake").into_response();
    }
    let header = |name: &str| {
        headers
            .get(name)
            .and_then(|value| value.to_str().ok())
            .map(str::to_owned)
    };
    let content_type =
        header(CONTENT_TYPE.as_str()).unwrap_or_else(|| "application/octet-stream".to_owned());
    let id = shared.next_id();
    let response = json!({
        "id": id,
        "uri": format!("artifact://{id}"),
        "sizeBytes": content.len(),
        "sha256": "0".repeat(64),
        "contentType": content_type,
    });
    shared.update(|state| {
        state.artifacts.insert(
            id,
            StoredArtifact {
                content_type,
                file_name: header("x-forge-filename"),
                job_id: header("x-forge-job-id"),
                content: content.to_vec(),
            },
        );
    });
    (
        StatusCode::CREATED,
        [(CONTENT_TYPE, "application/json")],
        serde_json::to_vec(&response).unwrap(),
    )
        .into_response()
}

async fn download(
    AxumState(shared): AxumState<Arc<Shared>>,
    Path(id): Path<String>,
) -> AxumResponse {
    let artifact = shared.state().artifacts.get(&id).cloned();
    match artifact {
        Some(artifact) => (
            StatusCode::OK,
            [(CONTENT_TYPE, artifact.content_type)],
            artifact.content,
        )
            .into_response(),
        None => StatusCode::NOT_FOUND.into_response(),
    }
}

/// A worker running in the background until [`stop`](Self::stop), as a process receiving
/// signals: a first shutdown request drains it, a second one forces its stop.
pub struct RunningWorker {
    shutdown: Option<oneshot::Sender<()>>,
    force: Option<oneshot::Sender<()>>,
    run: JoinHandle<Result<(), WorkerError>>,
}

impl RunningWorker {
    pub fn start(builder: WorkerBuilder) -> Self {
        let (shutdown, requested) = oneshot::channel::<()>();
        let (force, forced) = oneshot::channel::<()>();
        let run = tokio::spawn(builder.run_until_forced(
            async move {
                let _ = requested.await;
            },
            async move {
                if forced.await.is_err() {
                    std::future::pending::<()>().await;
                }
            },
        ));
        Self {
            shutdown: Some(shutdown),
            force: Some(force),
            run,
        }
    }

    /// Requests the shutdown (first signal): the worker drains.
    pub fn request_shutdown(&mut self) {
        if let Some(shutdown) = self.shutdown.take() {
            let _ = shutdown.send(());
        }
    }

    /// Forces the stop (second signal): the worker gives its jobs back at once.
    pub fn force(&mut self) {
        if let Some(force) = self.force.take() {
            let _ = force.send(());
        }
    }

    /// Requests the shutdown and waits for the worker to stop.
    pub async fn stop(mut self) -> Result<(), WorkerError> {
        self.request_shutdown();
        tokio::time::timeout(WAIT, &mut self.run)
            .await
            .expect("the worker did not stop in time")
            .unwrap()
    }

    /// Waits for the worker to end by itself.
    pub async fn finished(mut self) -> Result<(), WorkerError> {
        tokio::time::timeout(WAIT, &mut self.run)
            .await
            .expect("the worker did not end in time")
            .unwrap()
    }
}

impl Drop for RunningWorker {
    fn drop(&mut self) {
        self.run.abort();
    }
}

type HandlerFn = dyn Fn(JobContext, Value) -> Pin<Box<dyn Future<Output = Result<Value, JobError>> + Send>>
    + Send
    + Sync;

/// A handler made of a closure.
pub struct FnHandler {
    job_type: &'static str,
    run: Box<HandlerFn>,
}

pub fn handler<F, Fut>(job_type: &'static str, run: F) -> FnHandler
where
    F: Fn(JobContext, Value) -> Fut + Send + Sync + 'static,
    Fut: Future<Output = Result<Value, JobError>> + Send + 'static,
{
    FnHandler {
        job_type,
        run: Box::new(move |ctx, payload| Box::pin(run(ctx, payload))),
    }
}

#[forge_worker_sdk::async_trait]
impl JobHandler for FnHandler {
    fn job_type(&self) -> &'static str {
        self.job_type
    }

    async fn handle(&self, ctx: JobContext, payload: Value) -> Result<Value, JobError> {
        (self.run)(ctx, payload).await
    }
}

/// Records when it is dropped: tells when the SDK dropped a handler future.
pub struct DropProbe {
    dropped: Arc<Mutex<Option<Instant>>>,
}

impl DropProbe {
    pub fn new() -> (Self, Arc<Mutex<Option<Instant>>>) {
        let dropped = Arc::new(Mutex::new(None));
        (
            Self {
                dropped: Arc::clone(&dropped),
            },
            dropped,
        )
    }
}

impl Drop for DropProbe {
    fn drop(&mut self) {
        *self.dropped.lock().unwrap() = Some(Instant::now());
    }
}

/// Polls `check` until it returns something, at most [`WAIT`].
pub async fn eventually<T>(what: &str, check: impl Fn() -> Option<T>) -> T {
    let deadline = Instant::now() + WAIT;
    loop {
        if let Some(found) = check() {
            return found;
        }
        assert!(Instant::now() < deadline, "timed out waiting for {what}");
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
}

/// `expires_at`, never beyond `deadline`, as the Control Plane caps a lease (F020).
fn cap(expires_at: Instant, deadline: Option<Instant>) -> Instant {
    deadline.map_or(expires_at, |deadline| expires_at.min(deadline))
}

fn init_tracing() {
    let _ = tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new("info")),
        )
        .with_test_writer()
        .try_init();
}

fn proto_duration(duration: Duration) -> prost_types::Duration {
    prost_types::Duration {
        seconds: i64::try_from(duration.as_secs()).unwrap(),
        nanos: i32::try_from(duration.subsec_nanos()).unwrap(),
    }
}

/// JSON of a `Struct`, whole numbers as integers (as the SDK gives payloads to handlers).
pub fn struct_to_json(value: prost_types::Struct) -> Value {
    Value::Object(
        value
            .fields
            .into_iter()
            .map(|(name, value)| (name, value_to_json(value)))
            .collect(),
    )
}

fn value_to_json(value: prost_types::Value) -> Value {
    match value.kind {
        None | Some(Kind::NullValue(_)) => Value::Null,
        Some(Kind::NumberValue(number)) if number.fract() == 0.0 && number.abs() < 1e15 => {
            json!(number as i64)
        }
        Some(Kind::NumberValue(number)) => json!(number),
        Some(Kind::StringValue(text)) => Value::String(text),
        Some(Kind::BoolValue(flag)) => Value::Bool(flag),
        Some(Kind::StructValue(object)) => struct_to_json(object),
        Some(Kind::ListValue(list)) => {
            Value::Array(list.values.into_iter().map(value_to_json).collect())
        }
    }
}

fn json_to_struct(object: serde_json::Map<String, Value>) -> prost_types::Struct {
    prost_types::Struct {
        fields: object
            .into_iter()
            .map(|(name, value)| (name, json_to_value(value)))
            .collect(),
    }
}

fn json_to_value(value: Value) -> prost_types::Value {
    let kind = match value {
        Value::Null => Kind::NullValue(0),
        Value::Bool(flag) => Kind::BoolValue(flag),
        Value::Number(number) => Kind::NumberValue(number.as_f64().unwrap()),
        Value::String(text) => Kind::StringValue(text),
        Value::Array(values) => Kind::ListValue(prost_types::ListValue {
            values: values.into_iter().map(json_to_value).collect(),
        }),
        Value::Object(object) => Kind::StructValue(json_to_struct(object)),
    };
    prost_types::Value { kind: Some(kind) }
}
