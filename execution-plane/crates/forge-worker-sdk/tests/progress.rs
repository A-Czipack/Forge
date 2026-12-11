//! Progress of an attempt (F021): `JobContext::report_progress` keeps the latest progress,
//! which the next grouped heartbeat sends if it changed since the last heartbeat that kept the
//! lease.

mod support;

use std::sync::Arc;
use std::time::Duration;

use forge_proto::forge::v1::LeaseProgress;
use serde_json::json;
use support::{FakeControlPlane, Outcome, Rpc, RunningWorker, State, handler};
use tokio::sync::Notify;
use tokio::time::Instant;
use tonic::Status;

/// The progress entries (fraction, message) the heartbeats carried for a lease, in order;
/// entries without progress are left out.
fn reports(state: &State, lease_id: &str) -> Vec<(Option<f32>, Option<String>)> {
    state
        .heartbeat_requests
        .iter()
        .flat_map(|request| &request.leases)
        .filter(|lease| lease.lease_id == lease_id)
        .filter(|lease| lease.progress.is_some() || lease.message.is_some())
        .map(|lease: &LeaseProgress| (lease.progress, lease.message.clone()))
        .collect()
}

/// Heartbeats that carried the lease.
fn heartbeats_with(state: &State, lease_id: &str) -> usize {
    state
        .heartbeats
        .iter()
        .filter(|lease_ids| lease_ids.iter().any(|id| id == lease_id))
        .count()
}

/// A handler of `job_type` that runs `report` on its context, then waits for `release`.
fn reporting(
    job_type: &'static str,
    release: &Arc<Notify>,
    report: fn(&forge_worker_sdk::JobContext),
) -> support::FnHandler {
    let release = Arc::clone(release);
    handler(job_type, move |ctx, _| {
        let release = Arc::clone(&release);
        async move {
            report(&ctx);
            release.notified().await;
            Ok(json!({}))
        }
    })
}

#[tokio::test]
async fn a_thousand_reports_between_two_heartbeats_send_only_the_last_one_once() {
    let fake = FakeControlPlane::start().await;
    let release = Arc::new(Notify::new());
    let worker = RunningWorker::start(fake.worker("worker-progress", 1).handler(reporting(
        "demo.progress",
        &release,
        |ctx| {
            for n in 1..=1000u16 {
                ctx.report_progress(f32::from(n) / 1000.0, Some(format!("row {n}")));
            }
        },
    )));
    let started = Instant::now();

    let job = fake.enqueue("demo.progress", json!({}));
    let lease_id = fake.wait_lease(&job).await;
    // Three heartbeats after the reports: the first carries them, the next two nothing.
    fake.wait_for("three heartbeats of the lease", |state| {
        (heartbeats_with(state, &lease_id) >= 3).then_some(())
    })
    .await;
    release.notify_one();
    assert!(matches!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(_)
    ));

    {
        let state = fake.state();
        assert_eq!(
            reports(&state, &lease_id),
            vec![(Some(1.0), Some("row 1000".to_owned()))]
        );
        // The reports made no call: the heartbeats keep to their interval.
        let intervals = started.elapsed().as_secs_f64() / fake.heartbeat_interval().as_secs_f64();
        assert!(
            state.calls(Rpc::Heartbeat) as f64 <= intervals.ceil() + 1.0,
            "{} heartbeats in {intervals:.1} intervals",
            state.calls(Rpc::Heartbeat)
        );
    }
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_progress_is_sent_again_after_a_failed_heartbeat_and_once_per_change() {
    let fake =
        FakeControlPlane::start_with(Duration::from_secs(5), Duration::from_millis(200)).await;
    let reported = Arc::new(Notify::new());
    let release = Arc::new(Notify::new());
    let second = Arc::new(Notify::new());
    let handler = {
        let reported = Arc::clone(&reported);
        let release = Arc::clone(&release);
        let second = Arc::clone(&second);
        handler("demo.progress", move |ctx, _| {
            let reported = Arc::clone(&reported);
            let release = Arc::clone(&release);
            let second = Arc::clone(&second);
            async move {
                ctx.report_progress(0.25, Some("first".to_owned()));
                reported.notify_one();
                second.notified().await;
                // A NaN fraction sends the message alone; the same report twice is one change.
                ctx.report_progress(f32::NAN, Some("second".to_owned()));
                ctx.report_progress(f32::NAN, Some("second".to_owned()));
                release.notified().await;
                Ok(json!({}))
            }
        })
    };
    let worker = RunningWorker::start(fake.worker("worker-resend", 1).handler(handler));

    let job = fake.enqueue("demo.progress", json!({}));
    let lease_id = fake.wait_lease(&job).await;
    // The next heartbeat, which carries the first progress (unless one slipped in just before),
    // fails: the progress stays pending and goes with the heartbeat after.
    reported.notified().await;
    fake.fail_next(Rpc::Heartbeat, Status::unavailable("restarting"), 1);
    fake.wait_for("the first progress", |state| {
        (!reports(state, &lease_id).is_empty()).then_some(())
    })
    .await;
    second.notify_one();
    fake.wait_for("the second progress and one more heartbeat", |state| {
        let sent = reports(state, &lease_id);
        let last = state.heartbeat_requests.last()?.leases.first()?;
        (sent.len() == 2 && last.message.is_none()).then_some(())
    })
    .await;
    release.notify_one();
    fake.wait_outcome(&job).await;

    {
        let state = fake.state();
        assert_eq!(state.calls(Rpc::Heartbeat) - state.heartbeats.len(), 1);
        assert_eq!(
            reports(&state, &lease_id),
            vec![
                (Some(0.25), Some("first".to_owned())),
                (None, Some("second".to_owned())),
            ]
        );
    }
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn an_attempt_without_report_sends_no_progress() {
    let fake = FakeControlPlane::start().await;
    let release = Arc::new(Notify::new());
    let worker = RunningWorker::start(fake.worker("worker-silent", 1).handler(reporting(
        "demo.progress",
        &release,
        |_| {},
    )));

    let job = fake.enqueue("demo.progress", json!({}));
    let lease_id = fake.wait_lease(&job).await;
    fake.wait_for("two heartbeats of the lease", |state| {
        (heartbeats_with(state, &lease_id) >= 2).then_some(())
    })
    .await;
    release.notify_one();
    fake.wait_outcome(&job).await;

    assert!(reports(&fake.state(), &lease_id).is_empty());
    worker.stop().await.unwrap();
}
