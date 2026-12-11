//! Cancellation of a job by its client (F019): the heartbeat returns its lease in
//! `cancel_requested`, the SDK cancels the token of its handler and reports the outcome the
//! handler returns, or abandons it after `FORGE_CANCEL_GRACE`.

mod support;

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use anyhow::anyhow;
use forge_proto::forge::v1::FailureKind;
use forge_worker_sdk::{JobError, WorkerBuilder};
use serde_json::{Value, json};
use support::{DropProbe, FakeControlPlane, Outcome, RunningWorker, eventually, handler};
use tokio::sync::Mutex;
use tokio::time::Instant;

/// Margin over a heartbeat interval: the time of the heartbeat call itself.
const CALL_MARGIN: Duration = Duration::from_millis(250);

fn worker(fake: &FakeControlPlane, worker_id: &str, grace: Duration) -> WorkerBuilder {
    WorkerBuilder::new(fake.config(worker_id, 1).with_cancel_grace(grace))
        .version("test")
        .retry_backoff(Duration::from_millis(50), Duration::from_millis(200))
}

fn echo() -> support::FnHandler {
    handler("demo.echo", |_, payload| async move {
        Ok(json!({ "echo": payload }))
    })
}

/// What a handler does once its token is cancelled.
#[derive(Clone, Copy)]
enum OnCancel {
    /// Returns `Retryable cancelled`, as the CSV worker does.
    Stop,
    /// Ends its work after `delay` and returns its result.
    Finish { delay: Duration },
    /// Returns a fatal error.
    Fail,
}

/// A handler that waits for its token, then does `on_cancel`; records when the token was
/// cancelled.
fn watching(
    job_type: &'static str,
    on_cancel: OnCancel,
) -> (support::FnHandler, Arc<Mutex<Option<Instant>>>) {
    let cancelled_at = Arc::new(Mutex::new(None));
    let handler = {
        let cancelled_at = Arc::clone(&cancelled_at);
        handler(job_type, move |ctx, _| {
            let cancelled_at = Arc::clone(&cancelled_at);
            async move {
                ctx.cancellation().cancelled().await;
                *cancelled_at.lock().await = Some(Instant::now());
                match on_cancel {
                    OnCancel::Stop => Err(JobError::retryable(
                        "cancelled",
                        anyhow!("cancelled at row 2048"),
                    )),
                    OnCancel::Finish { delay } => {
                        tokio::time::sleep(delay).await;
                        Ok(json!({ "rows": 42 }))
                    }
                    OnCancel::Fail => Err(JobError::fatal(
                        "malformed_csv",
                        anyhow!("line 3 has 2 fields"),
                    )),
                }
            }
        })
    };
    (handler, cancelled_at)
}

async fn cancelled_at(recorded: &Arc<Mutex<Option<Instant>>>) -> Instant {
    let deadline = Instant::now() + support::WAIT;
    loop {
        if let Some(at) = *recorded.lock().await {
            return at;
        }
        assert!(
            Instant::now() < deadline,
            "timed out waiting for the token to be cancelled"
        );
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
}

#[tokio::test]
async fn a_cancelled_job_cancels_the_token_within_a_heartbeat_and_ends_cancelled() {
    let fake = FakeControlPlane::start().await;
    let (watching, recorded) = watching("demo.watching", OnCancel::Stop);
    let worker = RunningWorker::start(
        worker(&fake, "worker-cancel-a", Duration::from_secs(10))
            .handler(watching)
            .handler(echo()),
    );
    let job = fake.enqueue("demo.watching", json!({}));
    let lease = fake.wait_lease(&job).await;

    let requested_at = Instant::now();
    fake.cancel(&lease);
    let cancelled_at = cancelled_at(&recorded).await;

    let delay = cancelled_at - requested_at;
    let bound = fake.heartbeat_interval() + CALL_MARGIN;
    assert!(delay < bound, "cancelled after {delay:?}, bound {bound:?}");
    assert_eq!(
        fake.wait_outcome(&job).await,
        Outcome::Failed {
            kind: FailureKind::Cancelled,
            code: "cancelled".to_owned(),
            message: "cancelled at row 2048".to_owned(),
        }
    );

    // The only slot is free again.
    let next = fake.enqueue("demo.echo", json!({}));
    assert!(matches!(
        fake.wait_outcome(&next).await,
        Outcome::Completed(_)
    ));
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_handler_that_finishes_despite_the_cancellation_completes_the_job_under_its_extended_lease()
 {
    // Leases of 1 s: the handler ends 2 s after the cancellation, on a lease kept alive by the
    // heartbeats.
    let fake =
        FakeControlPlane::start_with(Duration::from_secs(1), Duration::from_millis(300)).await;
    let (watching, recorded) = watching(
        "demo.finishing",
        OnCancel::Finish {
            delay: Duration::from_secs(2),
        },
    );
    let worker = RunningWorker::start(
        worker(&fake, "worker-cancel-b", Duration::from_secs(10)).handler(watching),
    );
    let job = fake.enqueue("demo.finishing", json!({}));
    let lease = fake.wait_lease(&job).await;

    fake.cancel(&lease);
    cancelled_at(&recorded).await;

    assert_eq!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(json!({ "rows": 42 }))
    );
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_fatal_error_returned_after_the_cancellation_stays_fatal() {
    let fake = FakeControlPlane::start().await;
    let (watching, recorded) = watching("demo.failing", OnCancel::Fail);
    let worker = RunningWorker::start(
        worker(&fake, "worker-cancel-c", Duration::from_secs(10)).handler(watching),
    );
    let job = fake.enqueue("demo.failing", json!({}));
    let lease = fake.wait_lease(&job).await;

    fake.cancel(&lease);
    cancelled_at(&recorded).await;

    assert_eq!(
        fake.wait_outcome(&job).await,
        Outcome::Failed {
            kind: FailureKind::Fatal,
            code: "malformed_csv".to_owned(),
            message: "line 3 has 2 fields".to_owned(),
        }
    );
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_handler_that_ignores_the_cancellation_is_abandoned_after_the_grace_and_its_slot_freed() {
    let fake = FakeControlPlane::start().await;
    let grace = Duration::from_millis(500);
    let (probe, dropped) = DropProbe::new();
    let probe = Arc::new(std::sync::Mutex::new(Some(probe)));
    let token_cancelled = Arc::new(AtomicBool::new(false));
    let deaf = {
        let token_cancelled = Arc::clone(&token_cancelled);
        handler("demo.deaf", move |ctx, _| {
            let probe = probe.lock().ok().and_then(|mut probe| probe.take());
            let token_cancelled = Arc::clone(&token_cancelled);
            async move {
                let _probe = probe;
                let token = ctx.cancellation().clone();
                tokio::spawn(async move {
                    token.cancelled().await;
                    token_cancelled.store(true, Ordering::SeqCst);
                });
                std::future::pending::<Result<Value, JobError>>().await
            }
        })
    };
    let worker = RunningWorker::start(
        worker(&fake, "worker-cancel-d", grace)
            .handler(deaf)
            .handler(echo()),
    );
    let job = fake.enqueue("demo.deaf", json!({}));
    let lease = fake.wait_lease(&job).await;

    let requested_at = Instant::now();
    fake.cancel(&lease);
    let dropped_at = eventually("the handler to be dropped", || *dropped.lock().unwrap()).await;

    assert!(token_cancelled.load(Ordering::SeqCst));
    let delay = dropped_at - requested_at;
    let bound = fake.heartbeat_interval() + CALL_MARGIN + grace;
    assert!(
        delay >= grace && delay < bound,
        "dropped after {delay:?}, expected between {grace:?} and {bound:?}"
    );
    match fake.wait_outcome(&job).await {
        Outcome::Failed { kind, code, .. } => {
            assert_eq!(kind, FailureKind::Cancelled);
            assert_eq!(code, "cancel_grace_exceeded");
        }
        other => panic!("unexpected outcome {other:?}"),
    }

    let next = fake.enqueue("demo.echo", json!({}));
    assert!(matches!(
        fake.wait_outcome(&next).await,
        Outcome::Completed(_)
    ));
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_zero_grace_abandons_the_handler_as_soon_as_the_job_is_cancelled() {
    let fake = FakeControlPlane::start().await;
    let (probe, dropped) = DropProbe::new();
    let probe = Arc::new(std::sync::Mutex::new(Some(probe)));
    let deaf = handler("demo.deaf_zero", move |_, _| {
        let probe = probe.lock().ok().and_then(|mut probe| probe.take());
        async move {
            let _probe = probe;
            std::future::pending::<Result<Value, JobError>>().await
        }
    });
    let worker =
        RunningWorker::start(worker(&fake, "worker-cancel-e", Duration::ZERO).handler(deaf));
    let job = fake.enqueue("demo.deaf_zero", json!({}));
    let lease = fake.wait_lease(&job).await;

    let requested_at = Instant::now();
    fake.cancel(&lease);
    let dropped_at = eventually("the handler to be dropped", || *dropped.lock().unwrap()).await;

    let delay = dropped_at - requested_at;
    let bound = fake.heartbeat_interval() + CALL_MARGIN;
    assert!(delay < bound, "dropped after {delay:?}, bound {bound:?}");
    assert!(matches!(
        fake.wait_outcome(&job).await,
        Outcome::Failed {
            kind: FailureKind::Cancelled,
            ..
        }
    ));
    worker.stop().await.unwrap();
}
