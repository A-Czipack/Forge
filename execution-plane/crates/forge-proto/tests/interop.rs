//! Interoperability with the .NET Control Plane (feature F002): the generated Rust
//! client calls a running `Forge.Api` over TLS.
//!
//! Ignored by default. To run it, start `Forge.Api`, then:
//! `FORGE_CONTROL_PLANE_URL=https://localhost:7080 FORGE_CONTROL_PLANE_CA_CERT=<dev cert PEM>
//!  cargo test --manifest-path execution-plane/Cargo.toml -p forge-proto --test interop -- --ignored`
//! (see contracts/README.md).

use std::env;
use std::time::{SystemTime, UNIX_EPOCH};

use forge_proto::forge::v1::worker_service_client::WorkerServiceClient;
use forge_proto::forge::v1::{DeregisterWorkerRequest, RegisterWorkerRequest};
use tonic::Code;
use tonic::transport::{Certificate, Channel, ClientTlsConfig, Endpoint};

const URL_VAR: &str = "FORGE_CONTROL_PLANE_URL";
const CA_CERT_VAR: &str = "FORGE_CONTROL_PLANE_CA_CERT";

type TestResult<T = ()> = Result<T, Box<dyn std::error::Error>>;

/// Registration (F009): the response carries the lease and heartbeat timing; deregistration succeeds.
#[tokio::test]
#[ignore = "needs a running Forge.Api and FORGE_CONTROL_PLANE_URL; run with --ignored"]
async fn register_then_deregister_a_worker() -> TestResult {
    let mut client = WorkerServiceClient::new(connect().await?);
    let worker_id = unique_worker_id()?;

    let response = client
        .register_worker(RegisterWorkerRequest {
            worker_id: worker_id.clone(),
            job_types: vec!["csv.transform".to_owned()],
            max_concurrency: 1,
            version: env!("CARGO_PKG_VERSION").to_owned(),
            labels: Default::default(),
        })
        .await?
        .into_inner();

    let lease = response.lease_duration.ok_or("lease_duration is missing")?;
    let heartbeat = response
        .heartbeat_interval
        .ok_or("heartbeat_interval is missing")?;
    assert!(lease.seconds > 0, "{lease:?}");
    assert!(
        heartbeat.seconds > 0 && heartbeat.seconds < lease.seconds,
        "{heartbeat:?}"
    );

    client
        .deregister_worker(DeregisterWorkerRequest { worker_id })
        .await?;
    Ok(())
}

/// Error statuses cross the boundary: an invalid registration is `INVALID_ARGUMENT`.
#[tokio::test]
#[ignore = "needs a running Forge.Api and FORGE_CONTROL_PLANE_URL; run with --ignored"]
async fn registering_without_job_types_is_invalid_argument() -> TestResult {
    let mut client = WorkerServiceClient::new(connect().await?);

    let status = client
        .register_worker(RegisterWorkerRequest {
            worker_id: unique_worker_id()?,
            job_types: Vec::new(),
            max_concurrency: 1,
            version: env!("CARGO_PKG_VERSION").to_owned(),
            labels: Default::default(),
        })
        .await
        .expect_err("a registration without job types must be refused");

    assert_eq!(status.code(), Code::InvalidArgument, "{status:?}");
    Ok(())
}

/// A worker id of its own for each run, the Control Plane database being kept between runs.
fn unique_worker_id() -> TestResult<String> {
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH)?.as_nanos();
    Ok(format!("interop-test-{}-{nanos}", std::process::id()))
}

/// Opens a TLS channel to the Control Plane (ADR-0013). The system roots are trusted,
/// plus the PEM certificate named by `FORGE_CONTROL_PLANE_CA_CERT`, if any.
async fn connect() -> TestResult<Channel> {
    let url = env::var(URL_VAR).map_err(|_| format!("{URL_VAR} must be set"))?;
    let mut tls = ClientTlsConfig::new().with_native_roots();
    if let Ok(path) = env::var(CA_CERT_VAR) {
        let pem = std::fs::read(&path).map_err(|error| format!("cannot read {path}: {error}"))?;
        tls = tls.ca_certificate(Certificate::from_pem(pem));
    }

    let channel = Endpoint::from_shared(url)?
        .tls_config(tls)?
        .connect()
        .await?;
    Ok(channel)
}
