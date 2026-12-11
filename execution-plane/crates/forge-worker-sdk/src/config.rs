//! Worker configuration, read from the environment (execution-plane.md §6).

use std::num::NonZeroU32;
use std::path::PathBuf;
use std::time::Duration;

/// URL of the Control Plane, `https://` only (ADR-0013).
pub const CONTROL_PLANE_URL_VAR: &str = "FORGE_CONTROL_PLANE_URL";
/// Path of a PEM certificate trusted in addition to the system roots.
pub const CONTROL_PLANE_CA_CERT_VAR: &str = "FORGE_CONTROL_PLANE_CA_CERT";
/// Stable worker identifier; defaults to `{hostname}-{pid}`.
pub const WORKER_ID_VAR: &str = "FORGE_WORKER_ID";
/// Number of jobs executed at the same time; defaults to the number of CPUs.
pub const WORKER_CONCURRENCY_VAR: &str = "FORGE_WORKER_CONCURRENCY";
/// Time a handler has to return once its job is cancelled, before the SDK abandons it;
/// defaults to 10 s.
pub const CANCEL_GRACE_VAR: &str = "FORGE_CANCEL_GRACE";
/// Time the worker has, once asked to stop, to finish its jobs in progress before it gives them
/// back; defaults to 30 s, `0s` gives them back at once.
pub const SHUTDOWN_GRACE_VAR: &str = "FORGE_SHUTDOWN_GRACE";

/// Default of [`CANCEL_GRACE_VAR`].
const DEFAULT_CANCEL_GRACE: Duration = Duration::from_secs(10);
/// Default of [`SHUTDOWN_GRACE_VAR`].
const DEFAULT_SHUTDOWN_GRACE: Duration = Duration::from_secs(30);

/// Longest worker identifier accepted by the Control Plane.
const MAX_WORKER_ID_LENGTH: usize = 128;

/// How a worker reaches the Control Plane and how much work it takes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WorkerConfig {
    control_plane_url: String,
    ca_certificate_pem: Option<Vec<u8>>,
    worker_id: String,
    concurrency: NonZeroU32,
    cancel_grace: Duration,
    shutdown_grace: Duration,
}

impl WorkerConfig {
    /// A configuration for the Control Plane at `control_plane_url` (`https://host:port`),
    /// with the default worker identifier and concurrency.
    pub fn new(control_plane_url: impl Into<String>) -> Result<Self, ConfigError> {
        Ok(Self {
            control_plane_url: parse_url(control_plane_url.into())?,
            ca_certificate_pem: None,
            worker_id: default_worker_id(),
            concurrency: default_concurrency(),
            cancel_grace: DEFAULT_CANCEL_GRACE,
            shutdown_grace: DEFAULT_SHUTDOWN_GRACE,
        })
    }

    /// Reads the configuration from the `FORGE_*` environment variables (an empty variable
    /// counts as absent).
    pub fn from_env() -> Result<Self, ConfigError> {
        Self::from_lookup(|name| std::env::var(name).ok())
    }

    /// Reads the configuration through `lookup`, which returns the value of a variable.
    pub(crate) fn from_lookup(
        lookup: impl Fn(&str) -> Option<String>,
    ) -> Result<Self, ConfigError> {
        let read = |name: &str| lookup(name).filter(|value| !value.is_empty());

        let url = read(CONTROL_PLANE_URL_VAR).ok_or(ConfigError::Missing {
            variable: CONTROL_PLANE_URL_VAR,
        })?;
        let mut config = Self::new(url)?;
        if let Some(path) = read(CONTROL_PLANE_CA_CERT_VAR) {
            let path = PathBuf::from(path);
            let pem = std::fs::read(&path)
                .map_err(|source| ConfigError::UnreadableCaCertificate { path, source })?;
            config = config.with_ca_certificate_pem(pem);
        }
        if let Some(worker_id) = read(WORKER_ID_VAR) {
            config = config.with_worker_id(worker_id)?;
        }
        if let Some(concurrency) = read(WORKER_CONCURRENCY_VAR) {
            let concurrency =
                concurrency
                    .trim()
                    .parse::<NonZeroU32>()
                    .map_err(|_| ConfigError::Invalid {
                        variable: WORKER_CONCURRENCY_VAR,
                        reason: format!("'{concurrency}' is not a whole number of at least 1"),
                    })?;
            config = config.with_concurrency(concurrency);
        }
        if let Some(grace) = read(CANCEL_GRACE_VAR) {
            config = config.with_cancel_grace(read_duration(CANCEL_GRACE_VAR, &grace)?);
        }
        if let Some(grace) = read(SHUTDOWN_GRACE_VAR) {
            config = config.with_shutdown_grace(read_duration(SHUTDOWN_GRACE_VAR, &grace)?);
        }
        Ok(config)
    }

    /// Trusts this PEM certificate (development certificate, internal PKI) in addition to
    /// the system roots.
    #[must_use]
    pub fn with_ca_certificate_pem(mut self, pem: impl Into<Vec<u8>>) -> Self {
        self.ca_certificate_pem = Some(pem.into());
        self
    }

    /// Sets the worker identifier: 1 to 128 printable ASCII characters, not only spaces.
    pub fn with_worker_id(mut self, worker_id: impl Into<String>) -> Result<Self, ConfigError> {
        let worker_id = worker_id.into();
        let printable = worker_id.chars().all(|c| matches!(c, ' '..='~'));
        if worker_id.trim().is_empty() || worker_id.len() > MAX_WORKER_ID_LENGTH || !printable {
            return Err(ConfigError::Invalid {
                variable: WORKER_ID_VAR,
                reason: format!(
                    "'{worker_id}' must have 1 to {MAX_WORKER_ID_LENGTH} printable ASCII characters, not only spaces"
                ),
            });
        }
        self.worker_id = worker_id;
        Ok(self)
    }

    /// Sets the number of jobs executed at the same time.
    #[must_use]
    pub fn with_concurrency(mut self, concurrency: NonZeroU32) -> Self {
        self.concurrency = concurrency;
        self
    }

    /// Sets the time a handler has to return once its job is cancelled; `0` abandons it at once.
    #[must_use]
    pub fn with_cancel_grace(mut self, grace: Duration) -> Self {
        self.cancel_grace = grace;
        self
    }

    /// Sets the time the worker has, once asked to stop, to finish its jobs in progress before it
    /// gives them back to the Control Plane; `0` gives them back at once.
    #[must_use]
    pub fn with_shutdown_grace(mut self, grace: Duration) -> Self {
        self.shutdown_grace = grace;
        self
    }

    /// URL of the Control Plane, without trailing `/`.
    pub fn control_plane_url(&self) -> &str {
        &self.control_plane_url
    }

    /// PEM certificate trusted in addition to the system roots, if any.
    pub fn ca_certificate_pem(&self) -> Option<&[u8]> {
        self.ca_certificate_pem.as_deref()
    }

    /// Worker identifier sent to the Control Plane.
    pub fn worker_id(&self) -> &str {
        &self.worker_id
    }

    /// Number of jobs executed at the same time.
    pub fn concurrency(&self) -> NonZeroU32 {
        self.concurrency
    }

    /// Time a handler has to return once its job is cancelled, before the SDK abandons it and
    /// reports the attempt cancelled.
    pub fn cancel_grace(&self) -> Duration {
        self.cancel_grace
    }

    /// Time the worker has, once asked to stop, to finish its jobs in progress: beyond, it gives
    /// them back to the Control Plane (`worker_shutdown`) and stops.
    pub fn shutdown_grace(&self) -> Duration {
        self.shutdown_grace
    }
}

/// An invalid or incomplete worker configuration.
#[derive(Debug, thiserror::Error)]
pub enum ConfigError {
    /// A required variable is absent.
    #[error("{variable} must be set")]
    Missing {
        /// Name of the variable.
        variable: &'static str,
    },
    /// A variable has an invalid value.
    #[error("{variable} is invalid: {reason}")]
    Invalid {
        /// Name of the variable.
        variable: &'static str,
        /// What is wrong with the value.
        reason: String,
    },
    /// The certificate file named by `FORGE_CONTROL_PLANE_CA_CERT` cannot be read.
    #[error("cannot read the certificate {path}")]
    UnreadableCaCertificate {
        /// Path of the file.
        path: PathBuf,
        /// Cause of the failure.
        #[source]
        source: std::io::Error,
    },
    /// The trusted certificate is not a valid PEM certificate.
    #[error("the Control Plane CA certificate is invalid: {reason}")]
    InvalidCaCertificate {
        /// What is wrong with the certificate.
        reason: String,
    },
}

/// Checks that `url` is an absolute `https://` URL with a host (ADR-0013) and removes its
/// trailing `/`.
fn parse_url(url: String) -> Result<String, ConfigError> {
    let invalid = |reason: &str| ConfigError::Invalid {
        variable: CONTROL_PLANE_URL_VAR,
        reason: format!("'{url}' {reason}"),
    };
    let uri: tonic::codegen::http::Uri = url.parse().map_err(|_| invalid("is not a valid URL"))?;
    if uri.scheme_str() != Some("https") {
        return Err(invalid(
            "must be an https:// URL: the Control Plane only serves TLS (ADR-0013)",
        ));
    }
    if uri.host().is_none_or(str::is_empty) {
        return Err(invalid("has no host"));
    }
    if !matches!(uri.path(), "" | "/") || uri.query().is_some() {
        return Err(invalid("must not have a path or a query"));
    }
    Ok(url.trim_end_matches('/').to_owned())
}

/// The duration of `variable`, or why it is not one.
fn read_duration(variable: &'static str, text: &str) -> Result<Duration, ConfigError> {
    parse_duration(text).ok_or_else(|| ConfigError::Invalid {
        variable,
        reason: format!(
            "'{text}' is not a duration: a whole number followed by ms, s, m or h, such as 10s"
        ),
    })
}

/// A duration written as a whole number followed by its unit: `ms`, `s`, `m` or `h` (`10s`,
/// `500ms`); `None` otherwise.
fn parse_duration(text: &str) -> Option<Duration> {
    let text = text.trim();
    let split = text.find(|c: char| !c.is_ascii_digit())?;
    let (number, unit) = text.split_at(split);
    let number: u64 = number.parse().ok()?;
    match unit {
        "ms" => Some(Duration::from_millis(number)),
        "s" => Some(Duration::from_secs(number)),
        "m" => number.checked_mul(60).map(Duration::from_secs),
        "h" => number.checked_mul(3600).map(Duration::from_secs),
        _ => None,
    }
}

/// `{hostname}-{pid}`, reduced to what the Control Plane accepts: printable ASCII, at most
/// 128 characters.
fn default_worker_id() -> String {
    let hostname = gethostname::gethostname().to_string_lossy().into_owned();
    let hostname = if hostname.trim().is_empty() {
        "worker".to_owned()
    } else {
        hostname
    };
    let suffix = format!("-{}", std::process::id());
    let hostname: String = hostname
        .chars()
        .map(|c| if matches!(c, '!'..='~') { c } else { '-' })
        .take(MAX_WORKER_ID_LENGTH - suffix.len())
        .collect();
    format!("{hostname}{suffix}")
}

/// Number of CPUs available to the process, at least 1.
fn default_concurrency() -> NonZeroU32 {
    std::thread::available_parallelism()
        .ok()
        .and_then(|count| u32::try_from(count.get()).ok())
        .and_then(NonZeroU32::new)
        .unwrap_or(NonZeroU32::MIN)
}

#[cfg(test)]
mod tests {
    use std::collections::HashMap;

    use super::*;

    fn lookup(vars: &[(&str, &str)]) -> impl Fn(&str) -> Option<String> {
        let vars: HashMap<String, String> = vars
            .iter()
            .map(|(name, value)| ((*name).to_owned(), (*value).to_owned()))
            .collect();
        move |name| vars.get(name).cloned()
    }

    #[test]
    fn reads_every_variable() {
        let config = WorkerConfig::from_lookup(lookup(&[
            (CONTROL_PLANE_URL_VAR, "https://forge.example:7080/"),
            (WORKER_ID_VAR, "csv-1"),
            (WORKER_CONCURRENCY_VAR, "4"),
            (CANCEL_GRACE_VAR, "2500ms"),
            (SHUTDOWN_GRACE_VAR, "1m"),
        ]))
        .unwrap();

        assert_eq!(config.control_plane_url(), "https://forge.example:7080");
        assert_eq!(config.worker_id(), "csv-1");
        assert_eq!(config.concurrency().get(), 4);
        assert_eq!(config.cancel_grace(), Duration::from_millis(2500));
        assert_eq!(config.shutdown_grace(), Duration::from_secs(60));
        assert_eq!(config.ca_certificate_pem(), None);
    }

    #[test]
    fn defaults_the_worker_id_and_the_concurrency() {
        let config =
            WorkerConfig::from_lookup(lookup(&[(CONTROL_PLANE_URL_VAR, "https://localhost:7080")]))
                .unwrap();

        let suffix = format!("-{}", std::process::id());
        assert!(
            config.worker_id().ends_with(&suffix),
            "{}",
            config.worker_id()
        );
        assert!(config.worker_id().len() <= MAX_WORKER_ID_LENGTH);
        assert!(config.worker_id().chars().all(|c| matches!(c, '!'..='~')));
        assert!(config.concurrency().get() >= 1);
        assert_eq!(config.cancel_grace(), Duration::from_secs(10));
        assert_eq!(config.shutdown_grace(), Duration::from_secs(30));
    }

    #[test]
    fn empty_variables_count_as_absent() {
        let config = WorkerConfig::from_lookup(lookup(&[
            (CONTROL_PLANE_URL_VAR, "https://localhost:7080"),
            (WORKER_ID_VAR, ""),
            (WORKER_CONCURRENCY_VAR, ""),
            (CONTROL_PLANE_CA_CERT_VAR, ""),
            (CANCEL_GRACE_VAR, ""),
            (SHUTDOWN_GRACE_VAR, ""),
        ]))
        .unwrap();

        assert!(!config.worker_id().is_empty());
        assert_eq!(config.cancel_grace(), DEFAULT_CANCEL_GRACE);
        assert_eq!(config.shutdown_grace(), DEFAULT_SHUTDOWN_GRACE);
        assert_eq!(config.ca_certificate_pem(), None);
    }

    #[test]
    fn requires_the_control_plane_url() {
        let error = WorkerConfig::from_lookup(lookup(&[])).unwrap_err();

        assert!(matches!(
            error,
            ConfigError::Missing {
                variable: CONTROL_PLANE_URL_VAR
            }
        ));
    }

    #[test]
    fn refuses_urls_that_are_not_plain_https_origins() {
        for url in [
            "http://localhost:7080",
            "localhost:7080",
            "not a url",
            "https://localhost:7080/api",
            "https://localhost:7080?x=1",
        ] {
            let error = WorkerConfig::new(url).unwrap_err();
            assert!(
                matches!(
                    error,
                    ConfigError::Invalid {
                        variable: CONTROL_PLANE_URL_VAR,
                        ..
                    }
                ),
                "{url}: {error}"
            );
        }
    }

    #[test]
    fn refuses_invalid_worker_ids() {
        let too_long = "w".repeat(MAX_WORKER_ID_LENGTH + 1);
        for worker_id in ["   ", "café", "tab\there", too_long.as_str()] {
            let error = WorkerConfig::new("https://localhost:7080")
                .unwrap()
                .with_worker_id(worker_id)
                .unwrap_err();
            assert!(
                matches!(
                    error,
                    ConfigError::Invalid {
                        variable: WORKER_ID_VAR,
                        ..
                    }
                ),
                "{worker_id}"
            );
        }
        let longest = "w".repeat(MAX_WORKER_ID_LENGTH);
        assert!(
            WorkerConfig::new("https://localhost:7080")
                .unwrap()
                .with_worker_id(longest)
                .is_ok()
        );
    }

    #[test]
    fn refuses_a_concurrency_below_one_or_not_a_number() {
        for concurrency in ["0", "-1", "two"] {
            let error = WorkerConfig::from_lookup(lookup(&[
                (CONTROL_PLANE_URL_VAR, "https://localhost:7080"),
                (WORKER_CONCURRENCY_VAR, concurrency),
            ]))
            .unwrap_err();
            assert!(
                matches!(
                    error,
                    ConfigError::Invalid {
                        variable: WORKER_CONCURRENCY_VAR,
                        ..
                    }
                ),
                "{concurrency}"
            );
        }
    }

    #[test]
    fn reads_the_graces_in_milliseconds_seconds_minutes_or_hours() {
        for (text, expected) in [
            ("0s", Duration::ZERO),
            ("750ms", Duration::from_millis(750)),
            (" 10s ", Duration::from_secs(10)),
            ("2m", Duration::from_secs(120)),
            ("1h", Duration::from_secs(3600)),
        ] {
            let config = WorkerConfig::from_lookup(lookup(&[
                (CONTROL_PLANE_URL_VAR, "https://localhost:7080"),
                (CANCEL_GRACE_VAR, text),
                (SHUTDOWN_GRACE_VAR, text),
            ]))
            .unwrap();
            assert_eq!(config.cancel_grace(), expected, "{text}");
            assert_eq!(config.shutdown_grace(), expected, "{text}");
        }
    }

    #[test]
    fn refuses_a_grace_that_is_not_a_duration() {
        for variable in [CANCEL_GRACE_VAR, SHUTDOWN_GRACE_VAR] {
            for text in ["10", "s", "-1s", "1.5s", "10 s", "10sec", "ten"] {
                let error = WorkerConfig::from_lookup(lookup(&[
                    (CONTROL_PLANE_URL_VAR, "https://localhost:7080"),
                    (variable, text),
                ]))
                .unwrap_err();
                assert!(
                    matches!(error, ConfigError::Invalid { variable: v, .. } if v == variable),
                    "{variable}={text}"
                );
            }
        }
    }

    #[test]
    fn reports_an_unreadable_ca_certificate() {
        let error = WorkerConfig::from_lookup(lookup(&[
            (CONTROL_PLANE_URL_VAR, "https://localhost:7080"),
            (CONTROL_PLANE_CA_CERT_VAR, "does/not/exist.pem"),
        ]))
        .unwrap_err();

        assert!(matches!(error, ConfigError::UnreadableCaCertificate { .. }));
    }
}
