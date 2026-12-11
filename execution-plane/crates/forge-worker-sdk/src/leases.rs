//! Leases held by the worker, shared by the heartbeat task and the job tasks.

use std::collections::HashMap;
use std::sync::{Mutex, MutexGuard, PoisonError};

use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

/// Why an attempt was stopped before reporting its outcome.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum StopReason {
    /// A heartbeat reported the lease as lost.
    Lost,
    /// The lease expired without being extended (Control Plane unreachable).
    Expired,
    /// The worker is stopping.
    Shutdown,
}

impl StopReason {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Lost => "lease lost",
            Self::Expired => "lease expired",
            Self::Shutdown => "worker stopping",
        }
    }
}

#[derive(Debug)]
struct Lease {
    /// Instant the lease expires at, as far as the worker knows. Estimated on the monotonic
    /// clock, never later than the Control Plane's: the instant a heartbeat was sent plus the
    /// lease duration (the Control Plane extends it from the instant it receives it).
    expires_at: Instant,
    /// Stops the attempt: its handler is dropped and its outcome too.
    cancellation: CancellationToken,
    stop_reason: Option<StopReason>,
    /// Token of the handler (`JobContext::cancellation`), a child of `cancellation`: cancelled
    /// alone when the client cancels the job, so that the handler stops by itself and its
    /// outcome is still reported.
    handler_cancellation: CancellationToken,
    /// Instant a heartbeat first returned the lease in `cancel_requested`.
    cancel_requested_at: Option<Instant>,
}

/// The leases of the attempts in progress, by lease id.
#[derive(Debug, Default)]
pub(crate) struct LeaseRegistry {
    leases: Mutex<HashMap<String, Lease>>,
}

impl LeaseRegistry {
    /// Holds a new lease, stopped with `cancellation`; returns the token of its handler, a
    /// child of `cancellation`.
    pub fn insert(
        &self,
        lease_id: &str,
        expires_at: Instant,
        cancellation: CancellationToken,
    ) -> CancellationToken {
        let handler_cancellation = cancellation.child_token();
        self.lock().insert(
            lease_id.to_owned(),
            Lease {
                expires_at,
                cancellation,
                stop_reason: None,
                handler_cancellation: handler_cancellation.clone(),
                cancel_requested_at: None,
            },
        );
        handler_cancellation
    }

    pub fn remove(&self, lease_id: &str) {
        self.lock().remove(lease_id);
    }

    /// Lease ids to send in a heartbeat.
    pub fn lease_ids(&self) -> Vec<String> {
        self.lock().keys().cloned().collect()
    }

    /// Pushes the expiry of a lease back to `expires_at` (never earlier).
    pub fn extend(&self, lease_id: &str, expires_at: Instant) {
        if let Some(lease) = self.lock().get_mut(lease_id) {
            lease.expires_at = lease.expires_at.max(expires_at);
        }
    }

    pub fn expires_at(&self, lease_id: &str) -> Option<Instant> {
        self.lock().get(lease_id).map(|lease| lease.expires_at)
    }

    /// Stops the attempt of a lease: its token is cancelled. The first reason is kept.
    pub fn stop(&self, lease_id: &str, reason: StopReason) {
        if let Some(lease) = self.lock().get_mut(lease_id) {
            lease.stop_reason.get_or_insert(reason);
            lease.cancellation.cancel();
        }
    }

    /// Records that the client cancelled the job of a lease, at `now`, and cancels the token of
    /// its handler; the attempt goes on until the handler returns. Returns `true` the first
    /// time only.
    pub fn request_cancel(&self, lease_id: &str, now: Instant) -> bool {
        let mut leases = self.lock();
        let Some(lease) = leases.get_mut(lease_id) else {
            return false;
        };
        if lease.cancel_requested_at.is_some() {
            return false;
        }
        lease.cancel_requested_at = Some(now);
        lease.handler_cancellation.cancel();
        true
    }

    /// Instant the client's cancellation of the job of a lease was received, if it was.
    pub fn cancel_requested_at(&self, lease_id: &str) -> Option<Instant> {
        self.lock()
            .get(lease_id)
            .and_then(|lease| lease.cancel_requested_at)
    }

    /// Why the attempt of a lease was stopped, if it was.
    pub fn stop_reason(&self, lease_id: &str) -> Option<StopReason> {
        self.lock()
            .get(lease_id)
            .and_then(|lease| lease.stop_reason)
    }

    fn lock(&self) -> MutexGuard<'_, HashMap<String, Lease>> {
        // The map stays consistent even if a holder panicked: every update is a single step.
        self.leases.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

#[cfg(test)]
mod tests {
    use std::time::Duration;

    use super::*;

    #[test]
    fn extends_a_lease_but_never_shortens_it() {
        let registry = LeaseRegistry::default();
        let now = Instant::now();
        registry.insert("a", now + Duration::from_secs(30), CancellationToken::new());

        registry.extend("a", now + Duration::from_secs(40));
        assert_eq!(
            registry.expires_at("a"),
            Some(now + Duration::from_secs(40))
        );

        registry.extend("a", now + Duration::from_secs(35));
        assert_eq!(
            registry.expires_at("a"),
            Some(now + Duration::from_secs(40))
        );

        registry.extend("unknown", now);
        assert_eq!(registry.expires_at("unknown"), None);
    }

    #[test]
    fn stopping_a_lease_cancels_its_token_and_keeps_the_first_reason() {
        let registry = LeaseRegistry::default();
        let token = CancellationToken::new();
        registry.insert("a", Instant::now(), token.clone());

        registry.stop("a", StopReason::Lost);
        registry.stop("a", StopReason::Expired);

        assert!(token.is_cancelled());
        assert_eq!(registry.stop_reason("a"), Some(StopReason::Lost));
    }

    #[test]
    fn stopping_a_lease_cancels_the_token_of_its_handler_too() {
        let registry = LeaseRegistry::default();
        let token = CancellationToken::new();
        let handler_token = registry.insert("a", Instant::now(), token.clone());

        registry.stop("a", StopReason::Shutdown);

        assert!(handler_token.is_cancelled());
        assert_eq!(registry.cancel_requested_at("a"), None);
    }

    #[test]
    fn a_cancel_request_cancels_the_handler_token_only_once_and_keeps_the_first_instant() {
        let registry = LeaseRegistry::default();
        let token = CancellationToken::new();
        let handler_token = registry.insert("a", Instant::now(), token.clone());
        let first = Instant::now();

        assert!(registry.request_cancel("a", first));
        assert!(!registry.request_cancel("a", first + Duration::from_secs(1)));
        assert!(!registry.request_cancel("unknown", first));

        assert!(handler_token.is_cancelled());
        assert!(!token.is_cancelled());
        assert_eq!(registry.cancel_requested_at("a"), Some(first));
        assert_eq!(registry.stop_reason("a"), None);
    }

    #[test]
    fn lists_and_forgets_leases() {
        let registry = LeaseRegistry::default();
        registry.insert("a", Instant::now(), CancellationToken::new());
        registry.insert("b", Instant::now(), CancellationToken::new());

        registry.remove("a");

        assert_eq!(registry.lease_ids(), vec!["b".to_owned()]);
    }
}
