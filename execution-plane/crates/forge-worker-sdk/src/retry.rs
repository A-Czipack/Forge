//! Retry of failed calls: which gRPC codes are transient, and the exponential backoff.

use std::time::Duration;

use tonic::Code;

/// Exponential backoff between two attempts of a call.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct RetryPolicy {
    /// Delay after the first failure.
    pub initial: Duration,
    /// Longest delay.
    pub max: Duration,
}

impl Default for RetryPolicy {
    fn default() -> Self {
        Self {
            initial: Duration::from_millis(200),
            max: Duration::from_secs(10),
        }
    }
}

impl RetryPolicy {
    pub fn backoff(self) -> Backoff {
        Backoff {
            policy: self,
            next: self.initial,
        }
    }
}

/// Delays of successive attempts: doubled after each failure up to the maximum, each one drawn
/// between half and all of it (jitter), so that workers do not retry all at once.
#[derive(Debug)]
pub(crate) struct Backoff {
    policy: RetryPolicy,
    next: Duration,
}

impl Backoff {
    /// Delay before the next attempt.
    pub fn next_delay(&mut self) -> Duration {
        let delay = self.next;
        self.next = (self.next * 2).min(self.policy.max);
        let half = delay / 2;
        let jitter_nanos = u64::try_from(half.as_nanos()).unwrap_or(u64::MAX);
        half + Duration::from_nanos(fastrand::u64(0..=jitter_nanos))
    }

    /// Back to the initial delay, after a success.
    pub fn reset(&mut self) {
        self.next = self.policy.initial;
    }
}

/// Codes of a transient failure, retried with backoff (F012 decision): the Control Plane is
/// unreachable, overloaded or failed unexpectedly (an exception is `UNKNOWN`), or the call
/// timed out. Every other code is definitive (worker-protocol.md §3).
pub(crate) fn is_transient(code: Code) -> bool {
    matches!(
        code,
        Code::Unavailable
            | Code::DeadlineExceeded
            | Code::Cancelled
            | Code::Unknown
            | Code::Internal
            | Code::ResourceExhausted
            | Code::Aborted
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn doubles_the_delay_up_to_the_maximum_with_jitter() {
        let policy = RetryPolicy {
            initial: Duration::from_millis(100),
            max: Duration::from_millis(500),
        };
        let mut backoff = policy.backoff();

        for expected in [100, 200, 400, 500, 500] {
            let delay = backoff.next_delay();
            let expected = Duration::from_millis(expected);
            assert!(
                delay >= expected / 2 && delay <= expected,
                "{delay:?} for {expected:?}"
            );
        }

        backoff.reset();
        assert!(backoff.next_delay() <= Duration::from_millis(100));
    }

    #[test]
    fn retries_only_transient_codes() {
        for code in [
            Code::Unavailable,
            Code::DeadlineExceeded,
            Code::Cancelled,
            Code::Unknown,
            Code::Internal,
            Code::ResourceExhausted,
            Code::Aborted,
        ] {
            assert!(is_transient(code), "{code:?}");
        }
        for code in [
            Code::Ok,
            Code::InvalidArgument,
            Code::NotFound,
            Code::AlreadyExists,
            Code::PermissionDenied,
            Code::FailedPrecondition,
            Code::OutOfRange,
            Code::Unimplemented,
            Code::DataLoss,
            Code::Unauthenticated,
        ] {
            assert!(!is_transient(code), "{code:?}");
        }
    }
}
