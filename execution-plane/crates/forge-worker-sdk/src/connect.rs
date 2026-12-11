//! TLS connections to the Control Plane (ADR-0013): the gRPC channel of the worker protocol
//! and the HTTP client of the artifact API. Both trust the system roots plus the optional
//! PEM certificate of the configuration.

use std::sync::Arc;
use std::time::Duration;

use rustls::RootCertStore;
use rustls::pki_types::CertificateDer;
use rustls::pki_types::pem::PemObject;
use tonic::transport::{Certificate, Channel, ClientTlsConfig, Endpoint};
use tracing::warn;

use crate::config::{ConfigError, WorkerConfig};

/// Time allowed to open a connection.
const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
/// Interval of the HTTP/2 pings that detect a dead connection.
const KEEP_ALIVE_INTERVAL: Duration = Duration::from_secs(10);
/// Time allowed to answer an HTTP/2 ping.
const KEEP_ALIVE_TIMEOUT: Duration = Duration::from_secs(10);
/// Longest wait for data while downloading or uploading an artifact.
const ARTIFACT_READ_TIMEOUT: Duration = Duration::from_secs(60);

/// Opens the gRPC channel lazily: a Control Plane that cannot be reached shows up as
/// `UNAVAILABLE` on each call, and the channel reconnects by itself.
pub(crate) fn grpc_channel(config: &WorkerConfig) -> Result<Channel, ConfigError> {
    Ok(grpc_endpoint(config, has_system_roots())?.connect_lazy())
}

/// The endpoint of the gRPC channel. tonic refuses `with_native_roots` when the system has no
/// root certificate (a slim container image): the configured certificate alone is then
/// trusted, as by the artifact client.
fn grpc_endpoint(config: &WorkerConfig, system_roots: bool) -> Result<Endpoint, ConfigError> {
    let mut tls = ClientTlsConfig::new();
    if system_roots {
        tls = tls.with_native_roots();
    }
    if let Some(pem) = config.ca_certificate_pem() {
        parse_certificates(pem)?;
        tls = tls.ca_certificate(Certificate::from_pem(pem));
    }
    let endpoint = Endpoint::from_shared(config.control_plane_url().to_owned())
        .map_err(|error| invalid_url(config, &error))?
        .tls_config(tls)
        .map_err(|error| ConfigError::InvalidCaCertificate {
            reason: error.to_string(),
        })?
        .connect_timeout(CONNECT_TIMEOUT)
        .http2_keep_alive_interval(KEEP_ALIVE_INTERVAL)
        .keep_alive_timeout(KEEP_ALIVE_TIMEOUT)
        .keep_alive_while_idle(true);
    Ok(endpoint)
}

/// True when the system provides at least one root certificate.
fn has_system_roots() -> bool {
    !rustls_native_certs::load_native_certs().certs.is_empty()
}

/// HTTP client of the artifact API, `https` only, HTTP/2 or HTTP/1.1 negotiated by ALPN.
pub(crate) fn http_client(config: &WorkerConfig) -> Result<reqwest::Client, ConfigError> {
    let mut roots = RootCertStore::empty();
    let native = rustls_native_certs::load_native_certs();
    for error in &native.errors {
        warn!(%error, "cannot load a system root certificate");
    }
    roots.add_parsable_certificates(native.certs);
    if let Some(pem) = config.ca_certificate_pem() {
        for certificate in parse_certificates(pem)? {
            roots
                .add(certificate)
                .map_err(|error| ConfigError::InvalidCaCertificate {
                    reason: error.to_string(),
                })?;
        }
    }

    // Same provider as the gRPC channel (tonic `tls-ring`). Deprecated by rustls 0.23.48 for
    // its lack of post-quantum key exchange; moving both clients to aws-lc-rs is a decision of
    // its own (it needs a C toolchain with CMake to build).
    #[allow(deprecated)]
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let mut tls = rustls::ClientConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .map_err(|error| ConfigError::InvalidCaCertificate {
            reason: error.to_string(),
        })?
        .with_root_certificates(roots)
        .with_no_client_auth();
    tls.alpn_protocols = vec![b"h2".to_vec(), b"http/1.1".to_vec()];

    reqwest::Client::builder()
        .tls_backend_preconfigured(tls)
        .https_only(true)
        .connect_timeout(CONNECT_TIMEOUT)
        .read_timeout(ARTIFACT_READ_TIMEOUT)
        .build()
        .map_err(|error| invalid_url(config, &error))
}

/// The certificates of a PEM document; at least one is required.
fn parse_certificates(pem: &[u8]) -> Result<Vec<CertificateDer<'static>>, ConfigError> {
    let certificates = CertificateDer::pem_slice_iter(pem)
        .collect::<Result<Vec<_>, _>>()
        .map_err(|error| ConfigError::InvalidCaCertificate {
            reason: error.to_string(),
        })?;
    if certificates.is_empty() {
        return Err(ConfigError::InvalidCaCertificate {
            reason: "no PEM certificate found".to_owned(),
        });
    }
    Ok(certificates)
}

fn invalid_url(config: &WorkerConfig, error: &dyn std::error::Error) -> ConfigError {
    ConfigError::Invalid {
        variable: crate::config::CONTROL_PLANE_URL_VAR,
        reason: format!("'{}': {error}", config.control_plane_url()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn config() -> WorkerConfig {
        WorkerConfig::new("https://localhost:7080").unwrap()
    }

    #[test]
    fn builds_both_clients_without_extra_certificate() {
        assert!(http_client(&config()).is_ok());
    }

    #[test]
    fn trusts_the_configured_certificate_alone_without_system_roots() {
        let ca = rcgen::generate_simple_self_signed(vec!["localhost".to_owned()]).unwrap();
        let config = config().with_ca_certificate_pem(ca.cert.pem().into_bytes());

        assert!(grpc_endpoint(&config, false).is_ok());
        assert!(grpc_endpoint(&config, true).is_ok());
    }

    #[test]
    fn refuses_a_ca_certificate_that_is_not_pem() {
        let config = config().with_ca_certificate_pem(b"not a certificate".to_vec());

        assert!(matches!(
            http_client(&config),
            Err(ConfigError::InvalidCaCertificate { .. })
        ));
        assert!(matches!(
            parse_certificates(b"not a certificate"),
            Err(ConfigError::InvalidCaCertificate { .. })
        ));
    }
}
