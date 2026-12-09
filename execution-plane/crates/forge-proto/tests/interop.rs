//! Interoperability with the .NET Control Plane (feature F002): the generated Rust
//! client calls a running `Forge.Api` over TLS.
//!
//! Ignored by default. To run it, start `Forge.Api`, then:
//! `FORGE_CONTROL_PLANE_URL=https://localhost:7080 FORGE_CONTROL_PLANE_CA_CERT=<dev cert PEM>
//!  cargo test --manifest-path execution-plane/Cargo.toml -p forge-proto --test interop -- --ignored`
//! (see contracts/README.md).

use std::env;

use forge_proto::forge::v1::RegisterWorkerRequest;
use forge_proto::forge::v1::worker_service_client::WorkerServiceClient;
use tonic::Code;
use tonic::transport::{Certificate, Channel, ClientTlsConfig, Endpoint};

const URL_VAR: &str = "FORGE_CONTROL_PLANE_URL";
const CA_CERT_VAR: &str = "FORGE_CONTROL_PLANE_CA_CERT";

type TestResult<T = ()> = Result<T, Box<dyn std::error::Error>>;

#[tokio::test]
#[ignore = "needs a running Forge.Api and FORGE_CONTROL_PLANE_URL; run with --ignored"]
async fn register_worker_answers_unimplemented() -> TestResult {
    let mut client = WorkerServiceClient::new(connect().await?);

    let status = client
        .register_worker(RegisterWorkerRequest {
            worker_id: "interop-test".to_owned(),
            job_types: vec!["csv.transform".to_owned()],
            max_concurrency: 1,
            version: env!("CARGO_PKG_VERSION").to_owned(),
            labels: Default::default(),
        })
        .await
        .expect_err("RegisterWorker is not implemented yet (F009)");

    assert_eq!(status.code(), Code::Unimplemented, "{status:?}");
    Ok(())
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
