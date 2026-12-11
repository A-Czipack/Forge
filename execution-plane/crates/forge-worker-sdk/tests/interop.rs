//! The SDK against a running `Forge.Api` (F012): artifacts, a job executed from submission to
//! result, a fatal failure, and deregistration.
//!
//! Ignored by default. To run it, start PostgreSQL and `Forge.Api`, then:
//! `FORGE_CONTROL_PLANE_URL=https://localhost:7080 FORGE_CONTROL_PLANE_CA_CERT=<dev cert PEM>
//!  cargo test --manifest-path execution-plane/Cargo.toml -p forge-worker-sdk --test interop -- --ignored`
//! (see contracts/README.md).

use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use anyhow::anyhow;
use forge_worker_sdk::{
    ArtifactClient, JobContext, JobError, JobHandler, WorkerBuilder, WorkerConfig, async_trait,
};
use rustls::RootCertStore;
use rustls::pki_types::CertificateDer;
use rustls::pki_types::pem::PemObject;
use serde_json::{Value, json};
use tokio::io::AsyncReadExt;
use tokio::time::Instant;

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

    async fn wait_terminal(&self, job_id: &str) -> TestResult<Value> {
        let deadline = Instant::now() + Duration::from_secs(30);
        loop {
            let job = self.get(&format!("/api/v1/jobs/{job_id}")).await?;
            if matches!(job["status"].as_str(), Some("Succeeded" | "Failed")) {
                return Ok(job);
            }
            if Instant::now() > deadline {
                return Err(format!("job {job_id} still {} after 30 s", job["status"]).into());
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
    }
}
