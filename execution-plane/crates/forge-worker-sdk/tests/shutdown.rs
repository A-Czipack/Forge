//! Graceful shutdown of a worker (F022): asked to stop, the worker announces its drain, takes no
//! more jobs and finishes the ones in progress within the shutdown grace; beyond it, or at a
//! second request, it gives them back (`FailJob` retryable `worker_shutdown`), then
//! deregisters. The signals are simulated by the shutdown requests of [`RunningWorker`].

mod support;

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

use forge_proto::forge::v1::FailureKind;
use forge_worker_sdk::{JobError, WorkerBuilder};
use serde_json::{Value, json};
use support::{DropProbe, FakeControlPlane, Outcome, Rpc, RunningWorker, eventually, handler};
use tokio::time::Instant;
use tonic::Status;

fn worker(fake: &FakeControlPlane, worker_id: &str, grace: Duration) -> WorkerBuilder {
    FakeControlPlane::builder(fake.config(worker_id, 2).with_shutdown_grace(grace))
}

/// A handler that returns `{ "slept": millis }` after `millis` milliseconds, whatever its token.
fn sleeping(job_type: &'static str, millis: u64) -> support::FnHandler {
    handler(job_type, move |_, _| async move {
        tokio::time::sleep(Duration::from_millis(millis)).await;
        Ok(json!({ "slept": millis }))
    })
}

/// A handler that never ends by itself, with what the tests watch.
struct Endless {
    handler: support::FnHandler,
    started: Arc<AtomicBool>,
    /// Whether the token of the attempt was cancelled.
    cancelled: Arc<AtomicBool>,
    /// When the SDK dropped the handler future.
    dropped: Arc<std::sync::Mutex<Option<Instant>>>,
}

fn endless(job_type: &'static str) -> Endless {
    let (probe, dropped) = DropProbe::new();
    let probe = Arc::new(std::sync::Mutex::new(Some(probe)));
    let started = Arc::new(AtomicBool::new(false));
    let cancelled = Arc::new(AtomicBool::new(false));
    let handler = {
        let started = Arc::clone(&started);
        let cancelled = Arc::clone(&cancelled);
        handler(job_type, move |ctx, _| {
            let probe = probe.lock().ok().and_then(|mut probe| probe.take());
            let started = Arc::clone(&started);
            let cancelled = Arc::clone(&cancelled);
            async move {
                let _probe = probe;
                started.store(true, Ordering::SeqCst);
                let token = ctx.cancellation().clone();
                tokio::spawn(async move {
                    token.cancelled().await;
                    cancelled.store(true, Ordering::SeqCst);
                });
                std::future::pending::<Result<Value, JobError>>().await
            }
        })
    };
    Endless {
        handler,
        started,
        cancelled,
        dropped,
    }
}

async fn wait_started(started: &AtomicBool) {
    eventually("the handler to start", || {
        started.load(Ordering::SeqCst).then_some(())
    })
    .await;
}

fn given_back(outcome: Option<Outcome>) -> bool {
    matches!(
        outcome,
        Some(Outcome::Failed { kind: FailureKind::Retryable, code, .. }) if code == "worker_shutdown"
    )
}

#[tokio::test]
async fn a_draining_worker_finishes_its_job_then_deregisters_before_the_end_of_the_grace() {
    let fake = FakeControlPlane::start().await;
    let mut worker = RunningWorker::start(
        worker(&fake, "worker-drain", Duration::from_secs(30))
            .handler(sleeping("demo.sleep", 3000)),
    );
    let job_id = fake.enqueue("demo.sleep", json!({}));
    fake.wait_lease(&job_id).await;
    // The second slot waits for a job in a long poll.
    fake.wait_for("the long poll of the free slot", |state| {
        (state.lease_requests.len() >= 2).then_some(())
    })
    .await;

    let requested_at = Instant::now();
    worker.request_shutdown();

    // Draining while its job runs: the pending long poll ends, no other is sent.
    fake.wait_for("the drain", |state| {
        state.draining.contains("worker-drain").then_some(())
    })
    .await;
    let lease_requests = fake.state().lease_requests.len();
    assert_eq!(fake.state().outcome_of(&job_id), None);
    let queued = fake.enqueue("demo.sleep", json!({}));

    worker.finished().await.unwrap();
    let stopped_after = requested_at.elapsed();

    assert_eq!(
        fake.state().outcome_of(&job_id),
        Some(Outcome::Completed(json!({ "slept": 3000 })))
    );
    assert!(
        stopped_after < Duration::from_secs(5),
        "stopped {stopped_after:?} after the request"
    );
    let state = fake.state();
    assert_eq!(state.drains, vec!["worker-drain".to_owned()]);
    assert_eq!(state.lease_requests.len(), lease_requests);
    assert_eq!(state.lease_of(&queued), None);
    assert_eq!(state.deregistrations, vec!["worker-drain".to_owned()]);
    assert!(!state.known_workers.contains("worker-drain"));
}

#[tokio::test]
async fn an_idle_worker_stops_at_once() {
    let fake = FakeControlPlane::start().await;
    let worker = RunningWorker::start(
        worker(&fake, "worker-idle", Duration::from_secs(30)).handler(sleeping("demo.sleep", 0)),
    );
    fake.wait_for("a long poll", |state| {
        (!state.lease_requests.is_empty()).then_some(())
    })
    .await;

    let requested_at = Instant::now();
    worker.stop().await.unwrap();

    assert!(requested_at.elapsed() < Duration::from_secs(1));
    assert_eq!(fake.state().deregistrations, vec!["worker-idle".to_owned()]);
}

#[tokio::test]
async fn a_handler_still_running_at_the_end_of_the_grace_is_cancelled_and_its_job_given_back() {
    let fake = FakeControlPlane::start().await;
    let grace = Duration::from_millis(500);
    let Endless {
        handler: endless,
        started,
        cancelled,
        dropped,
    } = endless("demo.endless");
    let worker = RunningWorker::start(worker(&fake, "worker-late", grace).handler(endless));
    let job_id = fake.enqueue("demo.endless", json!({}));
    wait_started(&started).await;

    let requested_at = Instant::now();
    worker.stop().await.unwrap();
    let stopped_after = requested_at.elapsed();

    assert!(cancelled.load(Ordering::SeqCst));
    let dropped_after = dropped.lock().unwrap().unwrap() - requested_at;
    assert!(
        dropped_after >= grace && dropped_after < grace + Duration::from_millis(500),
        "handler dropped {dropped_after:?} after the request"
    );
    assert!(
        stopped_after < grace + Duration::from_secs(1),
        "{stopped_after:?}"
    );
    let state = fake.state();
    assert!(
        given_back(state.outcome_of(&job_id)),
        "{state:?}",
        state = state.outcome_of(&job_id)
    );
    assert_eq!(state.drains, vec!["worker-late".to_owned()]);
    assert_eq!(state.deregistrations, vec!["worker-late".to_owned()]);
}

#[tokio::test]
async fn a_second_request_gives_the_jobs_back_without_waiting_for_the_grace() {
    let fake = FakeControlPlane::start().await;
    let Endless {
        handler: endless,
        started,
        cancelled,
        ..
    } = endless("demo.endless");
    let mut worker = RunningWorker::start(
        worker(&fake, "worker-twice", Duration::from_secs(30)).handler(endless),
    );
    let job_id = fake.enqueue("demo.endless", json!({}));
    wait_started(&started).await;
    worker.request_shutdown();
    fake.wait_for("the drain", |state| {
        state.draining.contains("worker-twice").then_some(())
    })
    .await;

    let forced_at = Instant::now();
    worker.force();
    worker.finished().await.unwrap();

    assert!(forced_at.elapsed() < Duration::from_secs(1));
    assert!(cancelled.load(Ordering::SeqCst));
    assert!(given_back(fake.state().outcome_of(&job_id)));
    assert_eq!(
        fake.state().deregistrations,
        vec!["worker-twice".to_owned()]
    );
}

#[tokio::test]
async fn with_the_control_plane_unreachable_the_worker_stops_once_the_grace_is_over() {
    let mut fake = FakeControlPlane::start().await;
    let grace = Duration::from_millis(500);
    let Endless {
        handler: endless,
        started,
        cancelled,
        ..
    } = endless("demo.endless");
    let worker = RunningWorker::start(worker(&fake, "worker-alone", grace).handler(endless));
    let job_id = fake.enqueue("demo.endless", json!({}));
    wait_started(&started).await;
    fake.stop().await;

    let requested_at = Instant::now();
    worker.stop().await.unwrap();

    // Nothing reaches the Control Plane: the job stays leased until its lease expires, then
    // the reaper of the Control Plane recovers it (F016).
    assert!(cancelled.load(Ordering::SeqCst));
    assert!(
        requested_at.elapsed() < grace + Duration::from_secs(6),
        "{:?}",
        requested_at.elapsed()
    );
    let state = fake.state();
    assert_eq!(state.outcome_of(&job_id), None);
    assert!(state.drains.is_empty());
    assert!(state.deregistrations.is_empty());
}

#[tokio::test]
async fn a_drain_refused_for_good_is_logged_and_the_worker_drains_anyway() {
    let fake = FakeControlPlane::start().await;
    fake.fail_next(
        Rpc::DrainWorker,
        Status::failed_precondition("refused by the fake"),
        1,
    );
    let mut worker = RunningWorker::start(
        worker(&fake, "worker-refused", Duration::from_secs(30))
            .handler(sleeping("demo.sleep", 500)),
    );
    let job_id = fake.enqueue("demo.sleep", json!({}));
    fake.wait_lease(&job_id).await;

    let requested_at = Instant::now();
    worker.request_shutdown();
    // The free slot's long poll, never ended by the Control Plane, is cut by the worker.
    worker.finished().await.unwrap();

    assert!(requested_at.elapsed() < Duration::from_secs(2));
    let state = fake.state();
    assert!(state.drains.is_empty());
    assert_eq!(state.calls(Rpc::DrainWorker), 1);
    assert_eq!(
        state.outcome_of(&job_id),
        Some(Outcome::Completed(json!({ "slept": 500 })))
    );
    assert_eq!(state.deregistrations, vec!["worker-refused".to_owned()]);
}

#[tokio::test]
async fn a_drain_failing_transiently_is_announced_again() {
    let fake = FakeControlPlane::start().await;
    fake.fail_next(Rpc::DrainWorker, Status::unavailable("restarting"), 2);
    let mut worker = RunningWorker::start(
        worker(&fake, "worker-retry", Duration::from_secs(30))
            .handler(sleeping("demo.sleep", 1000)),
    );
    let job_id = fake.enqueue("demo.sleep", json!({}));
    fake.wait_lease(&job_id).await;

    worker.request_shutdown();
    fake.wait_for("the drain", |state| {
        state.draining.contains("worker-retry").then_some(())
    })
    .await;
    worker.finished().await.unwrap();

    let state = fake.state();
    assert_eq!(state.calls(Rpc::DrainWorker), 3);
    assert_eq!(
        state.outcome_of(&job_id),
        Some(Outcome::Completed(json!({ "slept": 1000 })))
    );
}

#[tokio::test]
async fn a_worker_asked_to_stop_before_it_could_register_stops_at_once() {
    let mut fake = FakeControlPlane::start().await;
    fake.stop().await;
    let worker = RunningWorker::start(
        worker(&fake, "worker-early", Duration::from_secs(30)).handler(sleeping("demo.sleep", 0)),
    );
    tokio::time::sleep(Duration::from_millis(300)).await;

    let requested_at = Instant::now();
    worker.stop().await.unwrap();

    assert!(requested_at.elapsed() < Duration::from_secs(1));
    assert!(fake.state().registrations.is_empty());
}
