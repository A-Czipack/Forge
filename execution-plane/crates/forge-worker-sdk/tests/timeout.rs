//! Execution timeout (F020): the lease of an attempt never goes beyond its deadline; there the
//! SDK cancels the token of the handler, drops it and its outcome, frees the slot and reports
//! nothing (the Control Plane ends the attempt in `Timeout`).

mod support;

use std::time::Duration;

use serde_json::json;
use support::{DropProbe, FakeControlPlane, Outcome, Rpc, RunningWorker, eventually, handler};
use tokio::time::Instant;

/// Margin over a heartbeat interval: the time of the calls themselves.
const CALL_MARGIN: Duration = Duration::from_millis(250);

fn echo() -> support::FnHandler {
    handler("demo.echo", |_, payload| async move {
        Ok(json!({ "echo": payload }))
    })
}

#[tokio::test]
async fn a_handler_beyond_its_deadline_is_cancelled_and_dropped_without_report_and_frees_its_slot()
{
    let fake = FakeControlPlane::start().await;
    let (probe, dropped) = DropProbe::new();
    let probe = std::sync::Mutex::new(Some(probe));
    let cancelled = std::sync::Arc::new(std::sync::Mutex::new(None::<Instant>));
    let stuck = {
        let cancelled = std::sync::Arc::clone(&cancelled);
        handler("demo.stuck", move |ctx, _| {
            let probe = probe.lock().unwrap().take();
            let cancelled = std::sync::Arc::clone(&cancelled);
            async move {
                let _probe = probe;
                // Watches the token apart, as a blocking task would, and ignores it.
                let token = ctx.cancellation().clone();
                tokio::spawn(async move {
                    token.cancelled().await;
                    *cancelled.lock().unwrap() = Some(Instant::now());
                });
                tokio::time::sleep(Duration::from_secs(60)).await;
                Ok(json!({ "late": true }))
            }
        })
    };
    let worker = RunningWorker::start(
        fake.worker("worker-timeout-a", 1)
            .handler(stuck)
            .handler(echo()),
    );

    let timeout = Duration::from_secs(1);
    let job = fake.enqueue_with_timeout("demo.stuck", json!({}), Some(timeout));
    fake.wait_lease(&job).await;
    let leased_at = Instant::now();

    let bound = leased_at + timeout + fake.heartbeat_interval() + CALL_MARGIN;
    let cancelled_at = eventually("the token to be cancelled", || *cancelled.lock().unwrap()).await;
    let dropped_at = eventually("the handler to be dropped", || *dropped.lock().unwrap()).await;
    assert!(
        cancelled_at <= bound,
        "cancelled {:?} after the lease",
        cancelled_at - leased_at
    );
    assert!(
        dropped_at <= bound,
        "dropped {:?} after the lease",
        dropped_at - leased_at
    );

    // The only slot is free again, and the stuck attempt reported nothing.
    let next = fake.enqueue("demo.echo", json!({}));
    assert!(matches!(
        fake.wait_outcome(&next).await,
        Outcome::Completed(_)
    ));
    {
        let state = fake.state();
        assert_eq!(state.outcome_of(&job), None);
        assert_eq!(state.calls(Rpc::FailJob), 0);
        assert_eq!(state.calls(Rpc::CompleteJob), 1);
    }
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_handler_ending_before_its_deadline_completes_under_leases_extended_up_to_it() {
    // Leases of 1 s extended every 300 ms, a timeout of 3 s, a handler of 2 s.
    let fake =
        FakeControlPlane::start_with(Duration::from_secs(1), Duration::from_millis(300)).await;
    let slow = handler("demo.slow", |_, _| async move {
        tokio::time::sleep(Duration::from_secs(2)).await;
        Ok(json!({ "rows": 42 }))
    });
    let worker = RunningWorker::start(fake.worker("worker-timeout-b", 1).handler(slow));

    let job = fake.enqueue_with_timeout("demo.slow", json!({}), Some(Duration::from_secs(3)));

    assert_eq!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(json!({ "rows": 42 }))
    );
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn the_context_gives_the_deadline_of_the_attempt_only_when_the_job_has_a_timeout() {
    let fake = FakeControlPlane::start().await;
    let deadline = handler("demo.deadline", |ctx, _| async move {
        let left = ctx.deadline().map(|deadline| {
            deadline
                .saturating_duration_since(Instant::now())
                .as_millis()
        });
        Ok(json!({ "leftMs": left }))
    });
    let worker = RunningWorker::start(fake.worker("worker-timeout-c", 2).handler(deadline));

    let timed =
        fake.enqueue_with_timeout("demo.deadline", json!({}), Some(Duration::from_secs(30)));
    let untimed = fake.enqueue("demo.deadline", json!({}));

    let Outcome::Completed(result) = fake.wait_outcome(&timed).await else {
        panic!("the job with a timeout did not complete");
    };
    let left = result["leftMs"].as_u64().expect("a deadline");
    assert!((29_000..=30_000).contains(&left), "{left} ms left");
    assert_eq!(
        fake.wait_outcome(&untimed).await,
        Outcome::Completed(json!({ "leftMs": null }))
    );
    worker.stop().await.unwrap();
}
