//! Leases held by the worker, shared by the heartbeat task and the job tasks.

use std::collections::HashMap;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};

use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

/// Why an attempt was stopped before reporting its outcome.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum StopReason {
    /// A heartbeat reported the lease as lost.
    Lost,
    /// The lease expired without being extended (Control Plane unreachable).
    Expired,
    /// The attempt reached its deadline (timeout of the job): the Control Plane ends it.
    Deadline,
    /// The worker is stopping.
    Shutdown,
}

impl StopReason {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Lost => "lease lost",
            Self::Expired => "lease expired",
            Self::Deadline => "deadline reached",
            Self::Shutdown => "worker stopping",
        }
    }
}

/// Longest progress message sent, in characters: a longer one is truncated.
pub(crate) const MAX_PROGRESS_MESSAGE_CHARS: usize = 512;

/// A progress of an attempt, as sent in a heartbeat (`LeaseProgress`), already normalized: a
/// fraction in [0, 1], a message of at most [`MAX_PROGRESS_MESSAGE_CHARS`] characters, at least
/// one of them.
#[derive(Clone, Debug, PartialEq)]
pub(crate) struct Progress {
    pub fraction: Option<f32>,
    pub message: Option<String>,
}

impl Progress {
    /// The progress reported by a handler, normalized: a NaN fraction is ignored, another one
    /// is brought back into [0, 1], a message too long is truncated without cutting a
    /// character. `None` when nothing is left.
    pub fn new(fraction: f32, message: Option<String>) -> Option<Self> {
        let fraction = (!fraction.is_nan()).then(|| fraction.clamp(0.0, 1.0));
        let message = message.map(truncate);
        (fraction.is_some() || message.is_some()).then_some(Self { fraction, message })
    }
}

/// `message`, cut after [`MAX_PROGRESS_MESSAGE_CHARS`] characters.
fn truncate(mut message: String) -> String {
    if let Some((end, _)) = message.char_indices().nth(MAX_PROGRESS_MESSAGE_CHARS) {
        message.truncate(end);
    }
    message
}

#[derive(Debug, Default)]
struct ProgressState {
    /// Latest progress reported by the handler.
    latest: Option<Progress>,
    /// Progress carried by the last heartbeat that kept the lease.
    accepted: Option<Progress>,
}

/// The progress of an attempt, shared by its handler, which reports it
/// ([`JobContext::report_progress`](crate::JobContext::report_progress)), and by the heartbeat,
/// which sends it. Only the latest one is kept: reporting costs a lock, no call.
#[derive(Clone, Debug, Default)]
pub(crate) struct ProgressCell(Arc<Mutex<ProgressState>>);

impl ProgressCell {
    /// Records `progress` as the latest one, in place of the previous one.
    pub fn report(&self, progress: Progress) {
        self.lock().latest = Some(progress);
    }

    /// The latest progress, if it differs from the one of the last heartbeat that kept the
    /// lease: what the next heartbeat sends.
    pub fn pending(&self) -> Option<Progress> {
        let state = self.lock();
        state
            .latest
            .as_ref()
            .filter(|latest| state.accepted.as_ref() != Some(*latest))
            .cloned()
    }

    /// Records that a heartbeat carrying `progress` kept the lease: it is not sent again.
    pub fn accept(&self, progress: Progress) {
        self.lock().accepted = Some(progress);
    }

    fn lock(&self) -> MutexGuard<'_, ProgressState> {
        // Each update is a single assignment: the state stays consistent after a panic.
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

#[derive(Debug)]
struct Lease {
    /// Instant the lease expires at, as far as the worker knows. Estimated on the monotonic
    /// clock, never later than the Control Plane's: the instant a heartbeat was sent plus the
    /// lease duration (the Control Plane extends it from the instant it receives it), capped at
    /// the deadline.
    expires_at: Instant,
    /// Deadline of the attempt (start + timeout of the job), if it has one: the lease never
    /// goes beyond it.
    deadline: Option<Instant>,
    /// Stops the attempt: its handler is dropped and its outcome too.
    cancellation: CancellationToken,
    stop_reason: Option<StopReason>,
    /// Token of the handler (`JobContext::cancellation`), a child of `cancellation`: cancelled
    /// alone when the client cancels the job, so that the handler stops by itself and its
    /// outcome is still reported.
    handler_cancellation: CancellationToken,
    /// Instant a heartbeat first returned the lease in `cancel_requested`.
    cancel_requested_at: Option<Instant>,
    /// Progress reported by the handler.
    progress: ProgressCell,
}

/// The leases of the attempts in progress, by lease id.
#[derive(Debug, Default)]
pub(crate) struct LeaseRegistry {
    leases: Mutex<HashMap<String, Lease>>,
}

impl LeaseRegistry {
    /// Holds a new lease expiring at `expires_at`, capped at the `deadline` of its attempt if
    /// it has one, stopped with `cancellation`; returns the token of its handler, a child of
    /// `cancellation`, and the cell where the handler reports its progress.
    pub fn insert(
        &self,
        lease_id: &str,
        expires_at: Instant,
        deadline: Option<Instant>,
        cancellation: CancellationToken,
    ) -> (CancellationToken, ProgressCell) {
        let handler_cancellation = cancellation.child_token();
        let progress = ProgressCell::default();
        self.lock().insert(
            lease_id.to_owned(),
            Lease {
                expires_at: cap(expires_at, deadline),
                deadline,
                cancellation,
                stop_reason: None,
                handler_cancellation: handler_cancellation.clone(),
                cancel_requested_at: None,
                progress: progress.clone(),
            },
        );
        (handler_cancellation, progress)
    }

    pub fn remove(&self, lease_id: &str) {
        self.lock().remove(lease_id);
    }

    /// Number of leases held: the attempts in progress.
    pub fn len(&self) -> usize {
        self.lock().len()
    }

    /// What to send in a heartbeat: each lease id, with the progress of its attempt when it
    /// changed since the last heartbeat that kept the lease.
    pub fn heartbeat(&self) -> Vec<(String, Option<Progress>)> {
        self.lock()
            .iter()
            .map(|(lease_id, lease)| (lease_id.clone(), lease.progress.pending()))
            .collect()
    }

    /// Records that a heartbeat carrying `progress` kept a lease.
    pub fn accept_progress(&self, lease_id: &str, progress: Progress) {
        if let Some(lease) = self.lock().get(lease_id) {
            lease.progress.accept(progress);
        }
    }

    /// Pushes the expiry of a lease back to `expires_at` (never earlier), capped at its
    /// deadline.
    pub fn extend(&self, lease_id: &str, expires_at: Instant) {
        if let Some(lease) = self.lock().get_mut(lease_id) {
            lease.expires_at = lease.expires_at.max(cap(expires_at, lease.deadline));
        }
    }

    /// Whether the attempt of a lease has a deadline and reached it at `now`.
    pub fn reached_deadline(&self, lease_id: &str, now: Instant) -> bool {
        self.lock()
            .get(lease_id)
            .and_then(|lease| lease.deadline)
            .is_some_and(|deadline| deadline <= now)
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

/// `expires_at`, never beyond `deadline`.
fn cap(expires_at: Instant, deadline: Option<Instant>) -> Instant {
    deadline.map_or(expires_at, |deadline| expires_at.min(deadline))
}

#[cfg(test)]
mod tests {
    use std::time::Duration;

    use super::*;

    #[test]
    fn extends_a_lease_but_never_shortens_it() {
        let registry = LeaseRegistry::default();
        let now = Instant::now();
        registry.insert(
            "a",
            now + Duration::from_secs(30),
            None,
            CancellationToken::new(),
        );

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
    fn a_lease_is_never_held_nor_extended_beyond_its_deadline() {
        let registry = LeaseRegistry::default();
        let now = Instant::now();
        let deadline = now + Duration::from_secs(60);
        registry.insert(
            "long",
            now + Duration::from_secs(30),
            Some(deadline),
            CancellationToken::new(),
        );
        registry.insert(
            "short",
            now + Duration::from_secs(30),
            Some(now + Duration::from_secs(10)),
            CancellationToken::new(),
        );

        assert_eq!(
            registry.expires_at("short"),
            Some(now + Duration::from_secs(10))
        );
        registry.extend("long", now + Duration::from_secs(50));
        assert_eq!(
            registry.expires_at("long"),
            Some(now + Duration::from_secs(50))
        );
        registry.extend("long", now + Duration::from_secs(70));
        assert_eq!(registry.expires_at("long"), Some(deadline));

        assert!(!registry.reached_deadline("long", deadline - Duration::from_millis(1)));
        assert!(registry.reached_deadline("long", deadline));
        assert!(!registry.reached_deadline("unknown", deadline));
    }

    #[test]
    fn a_lease_without_deadline_never_reaches_one() {
        let registry = LeaseRegistry::default();
        let now = Instant::now();
        registry.insert(
            "a",
            now + Duration::from_secs(30),
            None,
            CancellationToken::new(),
        );

        registry.extend("a", now + Duration::from_secs(3600));

        assert_eq!(
            registry.expires_at("a"),
            Some(now + Duration::from_secs(3600))
        );
        assert!(!registry.reached_deadline("a", now + Duration::from_secs(7200)));
    }

    #[test]
    fn stopping_a_lease_cancels_its_token_and_keeps_the_first_reason() {
        let registry = LeaseRegistry::default();
        let token = CancellationToken::new();
        registry.insert("a", Instant::now(), None, token.clone());

        registry.stop("a", StopReason::Lost);
        registry.stop("a", StopReason::Expired);

        assert!(token.is_cancelled());
        assert_eq!(registry.stop_reason("a"), Some(StopReason::Lost));
    }

    #[test]
    fn stopping_a_lease_cancels_the_token_of_its_handler_too() {
        let registry = LeaseRegistry::default();
        let token = CancellationToken::new();
        let (handler_token, _) = registry.insert("a", Instant::now(), None, token.clone());

        registry.stop("a", StopReason::Shutdown);

        assert!(handler_token.is_cancelled());
        assert_eq!(registry.cancel_requested_at("a"), None);
    }

    #[test]
    fn a_cancel_request_cancels_the_handler_token_only_once_and_keeps_the_first_instant() {
        let registry = LeaseRegistry::default();
        let token = CancellationToken::new();
        let (handler_token, _) = registry.insert("a", Instant::now(), None, token.clone());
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
        registry.insert("a", Instant::now(), None, CancellationToken::new());
        registry.insert("b", Instant::now(), None, CancellationToken::new());

        registry.remove("a");

        assert_eq!(registry.heartbeat(), vec![("b".to_owned(), None)]);
    }

    fn progress(fraction: Option<f32>, message: Option<&str>) -> Progress {
        Progress {
            fraction,
            message: message.map(str::to_owned),
        }
    }

    #[test]
    fn a_progress_is_normalized() {
        assert_eq!(
            Progress::new(0.42, Some("step 2".to_owned())),
            Some(progress(Some(0.42), Some("step 2")))
        );
        assert_eq!(Progress::new(1.5, None), Some(progress(Some(1.0), None)));
        assert_eq!(Progress::new(-0.2, None), Some(progress(Some(0.0), None)));
        assert_eq!(
            Progress::new(f32::INFINITY, None),
            Some(progress(Some(1.0), None))
        );
        assert_eq!(
            Progress::new(f32::NAN, Some(String::new())),
            Some(progress(None, Some("")))
        );
        assert_eq!(Progress::new(f32::NAN, None), None);
    }

    #[test]
    fn a_progress_message_is_truncated_without_cutting_a_character() {
        let long = "é".repeat(600);
        let truncated = Progress::new(0.5, Some(long))
            .and_then(|progress| progress.message)
            .unwrap_or_default();
        assert_eq!(truncated.chars().count(), MAX_PROGRESS_MESSAGE_CHARS);
        assert_eq!(truncated.len(), 2 * MAX_PROGRESS_MESSAGE_CHARS);

        let exact = "a".repeat(MAX_PROGRESS_MESSAGE_CHARS);
        assert_eq!(
            Progress::new(0.5, Some(exact.clone())).and_then(|progress| progress.message),
            Some(exact)
        );
    }

    #[test]
    fn only_the_latest_progress_is_sent_and_only_until_a_heartbeat_keeps_the_lease() {
        let registry = LeaseRegistry::default();
        let (_, cell) = registry.insert("a", Instant::now(), None, CancellationToken::new());
        assert_eq!(registry.heartbeat(), vec![("a".to_owned(), None)]);

        for n in 1..=1000 {
            cell.report(progress(Some(n as f32 / 1000.0), Some("step")));
        }
        let sent = progress(Some(1.0), Some("step"));
        assert_eq!(
            registry.heartbeat(),
            vec![("a".to_owned(), Some(sent.clone()))]
        );

        // Not accepted yet (heartbeat failed): sent again.
        assert_eq!(
            registry.heartbeat(),
            vec![("a".to_owned(), Some(sent.clone()))]
        );

        registry.accept_progress("a", sent.clone());
        assert_eq!(registry.heartbeat(), vec![("a".to_owned(), None)]);

        // The same progress reported again is no change.
        cell.report(sent.clone());
        assert_eq!(registry.heartbeat(), vec![("a".to_owned(), None)]);

        cell.report(progress(Some(1.0), Some("done")));
        assert_eq!(
            registry.heartbeat(),
            vec![("a".to_owned(), Some(progress(Some(1.0), Some("done"))))]
        );
    }

    #[test]
    fn a_progress_reported_while_a_heartbeat_is_in_flight_is_sent_by_the_next_one() {
        let registry = LeaseRegistry::default();
        let (_, cell) = registry.insert("a", Instant::now(), None, CancellationToken::new());
        cell.report(progress(Some(0.1), None));
        let sent = registry.heartbeat().remove(0).1;

        cell.report(progress(Some(0.2), None));
        if let Some(sent) = sent {
            registry.accept_progress("a", sent);
        }

        assert_eq!(
            registry.heartbeat(),
            vec![("a".to_owned(), Some(progress(Some(0.2), None)))]
        );
    }
}
