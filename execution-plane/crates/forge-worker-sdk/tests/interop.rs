//! The SDK against a running `Forge.Api` (F012): artifacts, a job executed from submission to
//! result, a fatal failure, and deregistration; a job abandoned by a stopped worker completed by
//! another once its lease expires (F016); a job given back by a draining worker at the end of its
//! shutdown grace, completed by another (F022).
//!
//! Ignored by default. To run it, start PostgreSQL and `Forge.Api`, then:
//! `FORGE_CONTROL_PLANE_URL=https://localhost:7080 FORGE_CONTROL_PLANE_CA_CERT=<dev cert PEM>
//!  cargo test --manifest-path execution-plane/Cargo.toml -p forge-worker-sdk --test interop -- --ignored`
//! (see contracts/README.md).

use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use anyhow::anyhow;
use forge_proto::forge::v1::worker_service_client::WorkerServiceClient;
use forge_proto::forge::v1::{CompleteJobRequest, LeaseJobsRequest, RegisterWorkerRequest};
use forge_worker_sdk::{
    ArtifactClient, JobContext, JobError, JobHandler, WorkerBuilder, WorkerConfig, async_trait,
};
use rustls::RootCertStore;
use rustls::pki_types::CertificateDer;
use rustls::pki_types::pem::PemObject;
use serde_json::{Value, json};
use tokio::io::AsyncReadExt;
use tokio::time::Instant;
use tonic::Code;
use tonic::transport::{Certificate, Channel, ClientTlsConfig, Endpoint};

type TestResult<T = ()> = Result<T, Box<dyn std::error::Error>>;

/// Echoes its payload; fails as fatal when the payload asks for it.
struct Echo {
    job_type: &'static str,
}

#[async_trait]
impl JobHandler for Echo {
    fn job_type(&self) -> &'static str {
        self.job_type
    }

    async fn handle(&self, ctx: JobContext, payload: Value) -> Result<Value, JobError> {
        if payload["fail"] == json!(true) {
            return Err(JobError::fatal("invalid_payload", anyhow!("asked to fail")));
        }
        Ok(json!({ "echo": payload, "attempt": ctx.attempt() }))
    }
}

#[tokio::test]
#[ignore = "needs a running Forge.Api and FORGE_CONTROL_PLANE_URL; run with --ignored"]
async fn runs_a_job_from_submission_to_result() -> TestResult {
    let config = WorkerConfig::from_env()?.with_worker_id(format!("sdk-interop-{}", unique()?))?;
    let rest = Rest::new(&config)?;

    // Artifacts: written then read back as streams.
    let artifacts = ArtifactClient::new(&config)?;
    let artifact = artifacts
        .upload("text/csv", Some("input.csv"), b"id,name\n1,Ada\n")
        .await?;
    let mut read = String::new();
    artifacts
        .open_read(&artifact.uri)
        .await?
        .read_to_string(&mut read)
        .await?;
    assert_eq!(read, "id,name\n1,Ada\n");
    assert_eq!(artifact.size_bytes, 14);

    // A job type of the catalogue of the Development environment (appsettings.Development.json). The database is
    // kept between runs: the worker may also lease jobs left by an interrupted run, which change nothing below.
    let job_type = "interop.echo";
    let succeeding = rest
        .submit(job_type, json!({ "input": artifact.uri, "n": 2 }))
        .await?;
    let failing = rest.submit(job_type, json!({ "fail": true })).await?;

    let (stop, stopped) = tokio::sync::oneshot::channel::<()>();
    let worker = tokio::spawn(
        WorkerBuilder::new(config.clone())
            .version(env!("CARGO_PKG_VERSION"))
            .handler(Echo { job_type })
            .run_until(async move {
                let _ = stopped.await;
            }),
    );

    let job = rest.wait_terminal(&succeeding).await?;
    assert_eq!(job["status"], "Succeeded", "{job}");
    assert_eq!(
        job["result"],
        json!({ "echo": { "input": artifact.uri, "n": 2 }, "attempt": 1 })
    );
    assert_eq!(job["attempts"][0]["workerId"], config.worker_id());

    let job = rest.wait_terminal(&failing).await?;
    assert_eq!(job["status"], "Failed", "{job}");
    assert_eq!(job["attemptCount"], 1);
    assert_eq!(job["error"]["code"], "invalid_payload");
    assert_eq!(job["error"]["message"], "asked to fail");

    let _ = stop.send(());
    worker.await??;
    let workers = rest.get("/api/v1/workers").await?;
    let worker = workers["items"]
        .as_array()
        .and_then(|items| items.iter().find(|w| w["id"] == config.worker_id()))
        .ok_or("the worker is not listed")?;
    assert_eq!(worker["status"], "Offline");
    assert_eq!(worker["jobTypes"], json!([job_type]));
    Ok(())
}

/// A worker takes a job, then stops without reporting anything (crash): once its lease has expired,
/// the reaper of the Control Plane queues the job again and another worker completes it as attempt 2.
/// The late report of the first worker is refused. Lasts about a lease (30 s by default) plus a pass
/// of the reaper.
#[tokio::test]
#[ignore = "needs a running Forge.Api and FORGE_CONTROL_PLANE_URL; run with --ignored"]
async fn a_job_abandoned_by_a_stopped_worker_is_completed_by_another_once_its_lease_expires()
-> TestResult {
    let config =
        WorkerConfig::from_env()?.with_worker_id(format!("sdk-interop-taker-{}", unique()?))?;
    let rest = Rest::new(&config)?;

    // A job type of the catalogue of the Development environment, submitted only by this test.
    let job_type = "interop.recover";
    let job_id = rest.submit(job_type, json!({ "n": 7 })).await?;

    // The first worker speaks the protocol by hand, so that it can stop without a word.
    let gone = format!("sdk-interop-gone-{}", unique()?);
    let mut client = WorkerServiceClient::new(connect(&config).await?);
    let registration = client
        .register_worker(RegisterWorkerRequest {
            worker_id: gone.clone(),
            job_types: vec![job_type.to_owned()],
            max_concurrency: 100,
            version: env!("CARGO_PKG_VERSION").to_owned(),
            labels: Default::default(),
        })
        .await?
        .into_inner();
    let lease = registration
        .lease_duration
        .ok_or("lease_duration is missing")?;
    let lease_duration = Duration::from_secs(u64::try_from(lease.seconds)?);

    // Jobs left by an interrupted run may come with it: they are abandoned as well.
    let deadline = Instant::now() + Duration::from_secs(30);
    let abandoned = loop {
        let leased = client
            .lease_jobs(LeaseJobsRequest {
                worker_id: gone.clone(),
                max_jobs: 100,
                wait_timeout: Some(prost_types::Duration {
                    seconds: 5,
                    nanos: 0,
                }),
            })
            .await?
            .into_inner();
        if let Some(job) = leased.jobs.into_iter().find(|job| job.job_id == job_id) {
            break job;
        }
        if Instant::now() > deadline {
            return Err(format!("job {job_id} was not leased to {gone}").into());
        }
    };
    assert_eq!(abandoned.attempt, 1);

    // The second worker, run by the SDK, waits for jobs meanwhile.
    let (stop, stopped) = tokio::sync::oneshot::channel::<()>();
    let worker = tokio::spawn(
        WorkerBuilder::new(config.clone())
            .version(env!("CARGO_PKG_VERSION"))
            .handler(Echo { job_type })
            .run_until(async move {
                let _ = stopped.await;
            }),
    );

    let job = rest
        .wait_terminal_within(&job_id, lease_duration + Duration::from_secs(30))
        .await?;
    let _ = stop.send(());
    worker.await??;

    assert_eq!(job["status"], "Succeeded", "{job}");
    assert_eq!(job["attemptCount"], 2, "{job}");
    assert_eq!(job["result"], json!({ "echo": { "n": 7 }, "attempt": 2 }));
    assert_eq!(job["attempts"][0]["workerId"], gone.as_str());
    assert_eq!(job["attempts"][0]["outcome"], "LeaseExpired");
    assert_eq!(job["attempts"][0]["error"]["code"], "LeaseExpired");
    assert_eq!(job["attempts"][1]["workerId"], config.worker_id());
    assert_eq!(job["attempts"][1]["outcome"], "Succeeded");

    // The first worker comes back too late: its lease is no longer valid.
    let status = client
        .complete_job(CompleteJobRequest {
            lease_id: abandoned.lease_id,
            result: None,
        })
        .await
        .expect_err("a report under an expired lease must be refused");
    assert_eq!(status.code(), Code::FailedPrecondition, "{status:?}");
    Ok(())
}

/// Holds its job until its token is cancelled.
struct Hold {
    job_type: &'static str,
}

#[async_trait]
impl JobHandler for Hold {
    fn job_type(&self) -> &'static str {
        self.job_type
    }

    async fn handle(&self, ctx: JobContext, _: Value) -> Result<Value, JobError> {
        ctx.cancellation().cancelled().await;
        Err(JobError::retryable("cancelled", anyhow!("token cancelled")))
    }
}

/// A worker asked to stop drains: `Draining` while its job runs, it gives the job back at the end
/// of its shutdown grace (`worker_shutdown`), then is `Offline`; another worker completes the job
/// as attempt 2, once the backoff of attempt 1 (~5 s) has elapsed.
#[tokio::test]
#[ignore = "needs a running Forge.Api and FORGE_CONTROL_PLANE_URL; run with --ignored"]
async fn a_job_given_back_by_a_draining_worker_is_completed_by_another() -> TestResult {
    let config = WorkerConfig::from_env()?;
    let rest = Rest::new(&config)?;

    // A job type of the catalogue of the Development environment, submitted only by this test.
    let job_type = "interop.drain";
    let job_id = rest.submit(job_type, json!({ "n": 9 })).await?;

    let draining = config
        .clone()
        .with_worker_id(format!("sdk-interop-draining-{}", unique()?))?
        .with_shutdown_grace(Duration::from_secs(2));
    let draining_id = draining.worker_id().to_owned();
    let (stop, stopped) = tokio::sync::oneshot::channel::<()>();
    let first = tokio::spawn(
        WorkerBuilder::new(draining)
            .version(env!("CARGO_PKG_VERSION"))
            .handler(Hold { job_type })
            .run_until(async move {
                let _ = stopped.await;
            }),
    );
    rest.wait_until("the job to run on the first worker", || async {
        let job = rest.get(&format!("/api/v1/jobs/{job_id}")).await?;
        Ok(job["status"] == "Running" && job["attempts"][0]["workerId"] == draining_id.as_str())
    })
    .await?;

    let _ = stop.send(());
    rest.wait_until("the first worker to drain", || async {
        Ok(rest.worker_status(&draining_id).await? == "Draining")
    })
    .await?;
    let job = rest.get(&format!("/api/v1/jobs/{job_id}")).await?;
    assert_eq!(job["status"], "Running", "{job}");
    first.await??;
    assert_eq!(rest.worker_status(&draining_id).await?, "Offline");

    let job = rest.get(&format!("/api/v1/jobs/{job_id}")).await?;
    assert_eq!(job["status"], "Queued", "{job}");
    assert_eq!(job["attempts"][0]["outcome"], "Retryable", "{job}");
    assert_eq!(job["attempts"][0]["error"]["code"], "worker_shutdown");

    let taker = config.with_worker_id(format!("sdk-interop-taker-{}", unique()?))?;
    let taker_id = taker.worker_id().to_owned();
    let (stop, stopped) = tokio::sync::oneshot::channel::<()>();
    let second = tokio::spawn(
        WorkerBuilder::new(taker)
            .version(env!("CARGO_PKG_VERSION"))
            .handler(Echo { job_type })
            .run_until(async move {
                let _ = stopped.await;
            }),
    );
    let job = rest.wait_terminal(&job_id).await?;
    let _ = stop.send(());
    second.await??;

    assert_eq!(job["status"], "Succeeded", "{job}");
    assert_eq!(job["attemptCount"], 2, "{job}");
    assert_eq!(job["result"], json!({ "echo": { "n": 9 }, "attempt": 2 }));
    assert_eq!(job["attempts"][1]["workerId"], taker_id.as_str());
    Ok(())
}

fn unique() -> TestResult<String> {
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    Ok(format!("{}x{nanos}", std::process::id()))
}

/// Client of the REST API, trusting the same certificates as the worker.
struct Rest {
    http: reqwest::Client,
    base: String,
}

impl Rest {
    fn new(config: &WorkerConfig) -> TestResult<Self> {
        let mut roots = RootCertStore::empty();
        if let Some(pem) = config.ca_certificate_pem() {
            for certificate in CertificateDer::pem_slice_iter(pem) {
                roots.add(certificate?)?;
            }
        }
        roots.add_parsable_certificates(rustls_native_certs::load_native_certs().certs);
        #[allow(deprecated)] // Same provider as the SDK.
        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let tls = rustls::ClientConfig::builder_with_provider(provider)
            .with_safe_default_protocol_versions()?
            .with_root_certificates(roots)
            .with_no_client_auth();
        Ok(Self {
            http: reqwest::Client::builder()
                .tls_backend_preconfigured(tls)
                .build()?,
            base: config.control_plane_url().to_owned(),
        })
    }

    async fn submit(&self, job_type: &str, payload: Value) -> TestResult<String> {
        let body = json!({ "type": job_type, "payload": payload, "maxAttempts": 3 });
        let response = self
            .http
            .post(format!("{}/api/v1/jobs", self.base))
            .header("Content-Type", "application/json")
            .body(serde_json::to_vec(&body)?)
            .send()
            .await?;
        let status = response.status();
        let body: Value = serde_json::from_slice(&response.bytes().await?)?;
        assert_eq!(status, reqwest::StatusCode::ACCEPTED, "{body}");
        Ok(body["id"].as_str().ok_or("no job id")?.to_owned())
    }

    async fn get(&self, path: &str) -> TestResult<Value> {
        let response = self
            .http
            .get(format!("{}{path}", self.base))
            .send()
            .await?
            .error_for_status()?;
        Ok(serde_json::from_slice(&response.bytes().await?)?)
    }

    /// Status of a worker in `GET /api/v1/workers`.
    async fn worker_status(&self, worker_id: &str) -> TestResult<String> {
        let workers = self.get("/api/v1/workers").await?;
        let status = workers["items"]
            .as_array()
            .and_then(|items| items.iter().find(|w| w["id"] == worker_id))
            .and_then(|worker| worker["status"].as_str())
            .ok_or_else(|| format!("the worker {worker_id} is not listed"))?;
        Ok(status.to_owned())
    }

    /// Polls `check` until it holds, for at most 30 s.
    async fn wait_until<F, Fut>(&self, what: &str, check: F) -> TestResult
    where
        F: Fn() -> Fut,
        Fut: Future<Output = TestResult<bool>>,
    {
        let deadline = Instant::now() + Duration::from_secs(30);
        while !check().await? {
            if Instant::now() > deadline {
                return Err(format!("timed out waiting for {what}").into());
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        Ok(())
    }

    async fn wait_terminal(&self, job_id: &str) -> TestResult<Value> {
        self.wait_terminal_within(job_id, Duration::from_secs(30))
            .await
    }

    async fn wait_terminal_within(&self, job_id: &str, patience: Duration) -> TestResult<Value> {
        let deadline = Instant::now() + patience;
        loop {
            let job = self.get(&format!("/api/v1/jobs/{job_id}")).await?;
            if matches!(job["status"].as_str(), Some("Succeeded" | "Failed")) {
                return Ok(job);
            }
            if Instant::now() > deadline {
                return Err(
                    format!("job {job_id} still {} after {patience:?}", job["status"]).into(),
                );
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
    }
}

/// Opens a TLS channel to the Control Plane, trusting the same certificates as the worker.
async fn connect(config: &WorkerConfig) -> TestResult<Channel> {
    let mut tls = ClientTlsConfig::new().with_native_roots();
    if let Some(pem) = config.ca_certificate_pem() {
        tls = tls.ca_certificate(Certificate::from_pem(pem));
    }
    let channel = Endpoint::from_shared(config.control_plane_url().to_owned())?
        .tls_config(tls)?
        .connect()
        .await?;
    Ok(channel)
}
