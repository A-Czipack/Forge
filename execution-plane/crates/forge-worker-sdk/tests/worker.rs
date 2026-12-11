//! Behaviour of the worker runtime against a fake Control Plane (F012 acceptance criteria).

mod support;

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::Duration;

use anyhow::anyhow;
use forge_proto::forge::v1::FailureKind;
use forge_worker_sdk::{JobError, WorkerError};
use serde_json::{Value, json};
use support::{DropProbe, FakeControlPlane, Outcome, Rpc, RunningWorker, eventually, handler};
use tokio::sync::Semaphore;
use tokio::time::Instant;
use tonic::{Code, Status};

fn echo() -> support::FnHandler {
    handler("demo.echo", |ctx, payload| async move {
        Ok(json!({ "echo": payload, "jobId": ctx.job_id(), "attempt": ctx.attempt() }))
    })
}

/// A handler that never ends by itself, with what the tests watch.
struct Endless {
    handler: support::FnHandler,
    /// When the SDK dropped the handler future.
    dropped: Arc<std::sync::Mutex<Option<Instant>>>,
    started: Arc<AtomicBool>,
    /// Whether the cancellation token of the attempt was cancelled.
    cancelled: Arc<AtomicBool>,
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
        dropped,
        started,
        cancelled,
    }
}

#[tokio::test]
async fn registers_runs_a_job_and_reports_its_result() {
    let fake = FakeControlPlane::start().await;
    let worker = RunningWorker::start(fake.worker("worker-a", 3).handler(echo()));

    let job = fake.enqueue(
        "demo.echo",
        json!({ "n": 3, "text": "hi", "list": [1.5, true] }),
    );

    assert_eq!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(json!({
            "echo": { "n": 3, "text": "hi", "list": [1.5, true] },
            "jobId": job,
            "attempt": 1,
        }))
    );
    {
        let state = fake.state();
        let registration = &state.registrations[0];
        assert_eq!(registration.worker_id, "worker-a");
        assert_eq!(registration.job_types, vec!["demo.echo".to_owned()]);
        assert_eq!(registration.max_concurrency, 3);
        assert_eq!(registration.version, "test");
    }

    worker.stop().await.unwrap();
    assert_eq!(fake.state().deregistrations, vec!["worker-a".to_owned()]);
}

#[tokio::test]
async fn never_runs_more_jobs_than_its_concurrency() {
    let fake = FakeControlPlane::start().await;
    let gate = Arc::new(Semaphore::new(0));
    let running = Arc::new(AtomicUsize::new(0));
    let most = Arc::new(AtomicUsize::new(0));
    let blocked = {
        let (gate, running, most) = (Arc::clone(&gate), Arc::clone(&running), Arc::clone(&most));
        handler("demo.blocked", move |_, _| {
            let (gate, running, most) =
                (Arc::clone(&gate), Arc::clone(&running), Arc::clone(&most));
            async move {
                let now = running.fetch_add(1, Ordering::SeqCst) + 1;
                most.fetch_max(now, Ordering::SeqCst);
                gate.acquire().await.unwrap().forget();
                running.fetch_sub(1, Ordering::SeqCst);
                Ok(json!({}))
            }
        })
    };
    let worker = RunningWorker::start(fake.worker("worker-b", 2).handler(blocked));

    let jobs: Vec<String> = (0..5)
        .map(|_| fake.enqueue("demo.blocked", json!({})))
        .collect();
    eventually("two running jobs", || {
        (running.load(Ordering::SeqCst) == 2).then_some(())
    })
    .await;
    tokio::time::sleep(Duration::from_millis(500)).await;

    assert_eq!(running.load(Ordering::SeqCst), 2);
    {
        let state = fake.state();
        assert_eq!(state.held_leases(), 2);
        assert!(
            state
                .lease_requests
                .iter()
                .all(|max_jobs| (1..=2).contains(max_jobs)),
            "{:?}",
            state.lease_requests
        );
    }

    gate.add_permits(5);
    for job in &jobs {
        assert_eq!(fake.wait_outcome(job).await, Outcome::Completed(json!({})));
    }
    assert_eq!(most.load(Ordering::SeqCst), 2);
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn maps_handler_errors_to_failed_attempts() {
    let fake = FakeControlPlane::start().await;
    let retryable = handler("demo.retryable", |_, _| async {
        Err(JobError::retryable(
            "network_error",
            anyhow!("connection reset").context("cannot read the input"),
        ))
    });
    let fatal = handler("demo.fatal", |_, _| async {
        Err(JobError::fatal(
            "invalid_payload",
            anyhow!("`columns` is missing"),
        ))
    });
    let blank = handler("demo.blank", |_, _| async {
        Err(JobError::fatal("", anyhow!("no code")))
    });
    let worker = RunningWorker::start(
        fake.worker("worker-c", 3)
            .handler(retryable)
            .handler(fatal)
            .handler(blank),
    );

    let retryable = fake.enqueue("demo.retryable", json!({}));
    let fatal = fake.enqueue("demo.fatal", json!({}));
    let blank = fake.enqueue("demo.blank", json!({}));

    assert_eq!(
        fake.wait_outcome(&retryable).await,
        Outcome::Failed {
            kind: FailureKind::Retryable,
            code: "network_error".to_owned(),
            message: "cannot read the input: connection reset".to_owned(),
        }
    );
    assert_eq!(
        fake.wait_outcome(&fatal).await,
        Outcome::Failed {
            kind: FailureKind::Fatal,
            code: "invalid_payload".to_owned(),
            message: "`columns` is missing".to_owned(),
        }
    );
    assert_eq!(
        fake.wait_outcome(&blank).await,
        Outcome::Failed {
            kind: FailureKind::Fatal,
            code: "unspecified".to_owned(),
            message: "no code".to_owned(),
        }
    );
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_panic_fails_the_attempt_as_retryable_and_frees_its_slot() {
    let fake = FakeControlPlane::start().await;
    let panicking = handler("demo.panic", |_, _| async {
        if true {
            panic!("boom");
        }
        Ok(json!({}))
    });
    let worker = RunningWorker::start(
        fake.worker("worker-d", 1)
            .handler(panicking)
            .handler(echo()),
    );

    let panicked = fake.enqueue("demo.panic", json!({}));
    let Outcome::Failed {
        kind,
        code,
        message,
    } = fake.wait_outcome(&panicked).await
    else {
        panic!("the attempt must fail");
    };
    assert_eq!(kind, FailureKind::Retryable);
    assert_eq!(code, "handler_panicked");
    assert!(message.contains("boom"), "{message}");

    let next = fake.enqueue("demo.echo", json!({}));
    assert!(matches!(
        fake.wait_outcome(&next).await,
        Outcome::Completed(_)
    ));
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_lost_lease_cancels_its_handler_within_a_heartbeat_interval() {
    let fake = FakeControlPlane::start().await;
    let Endless {
        handler: endless,
        dropped,
        started,
        cancelled,
    } = endless("demo.endless");
    let worker = RunningWorker::start(fake.worker("worker-e", 1).handler(endless).handler(echo()));

    let job = fake.enqueue("demo.endless", json!({}));
    let lease = fake.wait_lease(&job).await;
    eventually("the handler to start", || {
        started.load(Ordering::SeqCst).then_some(())
    })
    .await;

    let lost_at = Instant::now();
    fake.lose_lease(&lease);
    let dropped_at = eventually("the handler to be dropped", || *dropped.lock().unwrap()).await;

    let delay = dropped_at - lost_at;
    // One heartbeat interval at most, plus the time of the heartbeat call itself.
    let bound = fake.heartbeat_interval() + Duration::from_millis(250);
    assert!(delay < bound, "cancelled after {delay:?}, bound {bound:?}");
    eventually("the token to be cancelled", || {
        cancelled.load(Ordering::SeqCst).then_some(())
    })
    .await;

    // The slot is free again, and the outcome of the lost attempt is never reported.
    let next = fake.enqueue("demo.echo", json!({}));
    assert!(matches!(
        fake.wait_outcome(&next).await,
        Outcome::Completed(_)
    ));
    assert_eq!(fake.state().outcome_of(&job), None);
    assert_eq!(fake.state().calls(Rpc::FailJob), 0);
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn reports_the_result_after_a_control_plane_restart() {
    let mut fake = FakeControlPlane::start().await;
    let gate = Arc::new(Semaphore::new(0));
    let started = Arc::new(AtomicBool::new(false));
    let gated = {
        let (gate, started) = (Arc::clone(&gate), Arc::clone(&started));
        handler("demo.gated", move |_, _| {
            let (gate, started) = (Arc::clone(&gate), Arc::clone(&started));
            async move {
                started.store(true, Ordering::SeqCst);
                gate.acquire().await.unwrap().forget();
                Ok(json!({ "done": true }))
            }
        })
    };
    let worker = RunningWorker::start(fake.worker("worker-f", 1).handler(gated));
    let job = fake.enqueue("demo.gated", json!({}));
    eventually("the handler to start", || {
        started.load(Ordering::SeqCst).then_some(())
    })
    .await;

    fake.stop().await;
    gate.add_permits(1);
    // The worker fails to report while the Control Plane is down…
    tokio::time::sleep(Duration::from_secs(1)).await;
    assert_eq!(fake.state().outcome_of(&job), None);

    // …and reports once it is back, the lease being still valid.
    fake.restart().await;
    assert_eq!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(json!({ "done": true }))
    );
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn connects_once_the_control_plane_is_reachable() {
    let mut fake = FakeControlPlane::start().await;
    fake.stop().await;
    let worker = RunningWorker::start(fake.worker("worker-g", 1).handler(echo()));
    tokio::time::sleep(Duration::from_millis(500)).await;
    assert!(fake.state().registrations.is_empty());

    fake.restart().await;
    let job = fake.enqueue("demo.echo", json!({}));

    assert!(matches!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(_)
    ));
    assert_eq!(fake.state().registrations.len(), 1);
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn registers_again_once_when_the_control_plane_forgets_the_worker() {
    let fake = FakeControlPlane::start().await;
    let worker = RunningWorker::start(fake.worker("worker-h", 1).handler(echo()));
    fake.wait_for("the registration", |state| {
        (!state.registrations.is_empty()).then_some(())
    })
    .await;

    fake.forget_workers();
    fake.wait_for("a new registration", |state| {
        (state.registrations.len() == 2).then_some(())
    })
    .await;
    let job = fake.enqueue("demo.echo", json!({}));

    assert!(matches!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(_)
    ));
    tokio::time::sleep(fake.heartbeat_interval() * 2).await;
    assert_eq!(fake.state().registrations.len(), 2);
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn retries_transient_failures_of_registration_and_report() {
    let fake = FakeControlPlane::start().await;
    fake.fail_next(Rpc::RegisterWorker, Status::unavailable("starting"), 2);
    fake.fail_next(Rpc::CompleteJob, Status::unknown("database unavailable"), 1);
    fake.fail_next(Rpc::CompleteJob, Status::internal("oops"), 1);
    let worker = RunningWorker::start(fake.worker("worker-i", 1).handler(echo()));

    let job = fake.enqueue("demo.echo", json!({}));

    assert!(matches!(
        fake.wait_outcome(&job).await,
        Outcome::Completed(_)
    ));
    {
        let state = fake.state();
        assert_eq!(state.calls(Rpc::RegisterWorker), 3);
        assert_eq!(state.registrations.len(), 1);
        assert_eq!(state.calls(Rpc::CompleteJob), 3);
    }
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn drops_an_outcome_refused_for_an_obsolete_lease_without_retrying() {
    let fake = FakeControlPlane::start().await;
    fake.fail_next(
        Rpc::CompleteJob,
        Status::failed_precondition("obsolete lease"),
        1,
    );
    let worker = RunningWorker::start(fake.worker("worker-j", 1).handler(echo()));

    let job = fake.enqueue("demo.echo", json!({}));
    fake.wait_for("the report", |state| {
        (state.calls(Rpc::CompleteJob) == 1).then_some(())
    })
    .await;
    tokio::time::sleep(Duration::from_millis(500)).await;

    assert_eq!(fake.state().calls(Rpc::CompleteJob), 1);
    assert_eq!(fake.state().outcome_of(&job), None);
    // The worker goes on with other jobs.
    let next = fake.enqueue("demo.echo", json!({}));
    assert!(matches!(
        fake.wait_outcome(&next).await,
        Outcome::Completed(_)
    ));
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_lease_that_expires_while_the_control_plane_is_unreachable_cancels_its_handler() {
    let mut fake =
        FakeControlPlane::start_with(Duration::from_secs(1), Duration::from_millis(250)).await;
    let Endless {
        handler: endless,
        dropped,
        started,
        ..
    } = endless("demo.endless");
    let worker = RunningWorker::start(fake.worker("worker-k", 1).handler(endless));
    fake.enqueue("demo.endless", json!({}));
    eventually("the handler to start", || {
        started.load(Ordering::SeqCst).then_some(())
    })
    .await;

    let stopped_at = Instant::now();
    fake.stop().await;
    let dropped_at = eventually("the handler to be dropped", || *dropped.lock().unwrap()).await;

    // The last extension was at most one heartbeat before the stop, for one lease duration.
    let delay = dropped_at - stopped_at;
    assert!(
        delay <= Duration::from_secs(1) + Duration::from_millis(100),
        "{delay:?}"
    );
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_zero_shutdown_grace_gives_the_attempts_in_progress_back_at_once_and_deregisters() {
    let fake = FakeControlPlane::start().await;
    let Endless {
        handler: endless,
        dropped,
        started,
        cancelled,
    } = endless("demo.endless");
    let config = fake
        .config("worker-l", 2)
        .with_shutdown_grace(Duration::ZERO);
    let worker = RunningWorker::start(FakeControlPlane::builder(config).handler(endless));
    let job_id = fake.enqueue("demo.endless", json!({}));
    eventually("the handler to start", || {
        started.load(Ordering::SeqCst).then_some(())
    })
    .await;

    let requested_at = Instant::now();
    worker.stop().await.unwrap();

    assert!(requested_at.elapsed() < Duration::from_secs(2));
    assert!(dropped.lock().unwrap().is_some());
    eventually("the token to be cancelled", || {
        cancelled.load(Ordering::SeqCst).then_some(())
    })
    .await;
    let state = fake.state();
    assert_eq!(state.deregistrations, vec!["worker-l".to_owned()]);
    assert!(matches!(
        state.outcome_of(&job_id),
        Some(Outcome::Failed { kind: FailureKind::Retryable, code, .. }) if code == "worker_shutdown"
    ));
}

#[tokio::test]
async fn a_result_over_1_mib_is_sent_as_an_artifact() {
    const MAX: usize = 1024 * 1024;
    // `{"data":"…"}` is 11 bytes around the string.
    let fake = FakeControlPlane::start().await;
    let sized = handler("demo.sized", |_, payload| async move {
        let length = payload["length"].as_u64().unwrap() as usize;
        Ok(json!({ "data": "x".repeat(length) }))
    });
    let worker = RunningWorker::start(fake.worker("worker-m", 2).handler(sized));

    let at_limit = fake.enqueue("demo.sized", json!({ "length": MAX - 11 }));
    let over_limit = fake.enqueue("demo.sized", json!({ "length": MAX - 10 }));

    let Outcome::Completed(inline) = fake.wait_outcome(&at_limit).await else {
        panic!("the attempt must succeed");
    };
    assert_eq!(inline["data"].as_str().unwrap().len(), MAX - 11);

    let Outcome::Completed(reference) = fake.wait_outcome(&over_limit).await else {
        panic!("the attempt must succeed");
    };
    let uri = reference["resultArtifact"].as_str().unwrap();
    assert_eq!(reference.as_object().unwrap().len(), 1);
    let id = uri.strip_prefix("artifact://").unwrap();
    let artifact = fake.state().artifacts[id].clone();
    assert_eq!(artifact.content_type, "application/json");
    assert_eq!(artifact.file_name.as_deref(), Some("result.json"));
    assert_eq!(artifact.job_id.as_deref(), Some(over_limit.as_str()));
    assert_eq!(artifact.content.len(), MAX + 1);
    let stored: Value = serde_json::from_slice(&artifact.content).unwrap();
    assert_eq!(stored, json!({ "data": "x".repeat(MAX - 10) }));
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn artifacts_created_by_a_handler_record_its_job() {
    let fake = FakeControlPlane::start().await;
    let producer = handler("demo.produce", |ctx, _| async move {
        let artifact = ctx
            .artifacts()
            .upload("text/plain", Some("out.txt"), b"produced")
            .await
            .unwrap();
        Ok(json!({ "output": artifact.uri }))
    });
    let worker = RunningWorker::start(fake.worker("worker-p", 1).handler(producer));

    let job_id = fake.enqueue("demo.produce", json!({}));

    let Outcome::Completed(result) = fake.wait_outcome(&job_id).await else {
        panic!("the attempt must succeed");
    };
    let uri = result["output"].as_str().unwrap();
    let artifact = fake.state().artifacts[uri.strip_prefix("artifact://").unwrap()].clone();
    assert_eq!(artifact.job_id.as_deref(), Some(job_id.as_str()));
    assert_eq!(artifact.content, b"produced");
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_null_result_is_an_empty_object_and_other_non_objects_are_fatal() {
    let fake = FakeControlPlane::start().await;
    let null = handler("demo.null", |_, _| async { Ok(Value::Null) });
    let list = handler("demo.list", |_, _| async { Ok(json!([1, 2])) });
    let worker = RunningWorker::start(fake.worker("worker-n", 2).handler(null).handler(list));

    let null = fake.enqueue("demo.null", json!({}));
    let list = fake.enqueue("demo.list", json!({}));

    assert_eq!(
        fake.wait_outcome(&null).await,
        Outcome::Completed(json!({}))
    );
    let Outcome::Failed {
        kind,
        code,
        message,
    } = fake.wait_outcome(&list).await
    else {
        panic!("the attempt must fail");
    };
    assert_eq!(kind, FailureKind::Fatal);
    assert_eq!(code, "invalid_result");
    assert!(message.contains("an array"), "{message}");
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn a_job_type_without_handler_fails_as_fatal() {
    let fake = FakeControlPlane::start().await;
    let worker = RunningWorker::start(fake.worker("worker-o", 1).handler(echo()));

    let job = fake.enqueue("demo.other", json!({}));

    let Outcome::Failed { kind, code, .. } = fake.wait_outcome(&job).await else {
        panic!("the attempt must fail");
    };
    assert_eq!(kind, FailureKind::Fatal);
    assert_eq!(code, "unsupported_job_type");
    worker.stop().await.unwrap();
}

#[tokio::test]
async fn stops_with_an_error_when_the_control_plane_rejects_the_registration() {
    let fake = FakeControlPlane::start().await;
    fake.fail_next(
        Rpc::RegisterWorker,
        Status::invalid_argument("job_types: invalid"),
        1,
    );
    let worker = RunningWorker::start(fake.worker("worker-p", 1).handler(echo()));

    let error = worker.finished().await.unwrap_err();

    assert!(
        matches!(
            error,
            WorkerError::Rejected {
                call: "RegisterWorker",
                code: Code::InvalidArgument,
                ..
            }
        ),
        "{error}"
    );
}

#[tokio::test]
async fn refuses_to_start_without_handler_or_with_two_handlers_of_one_type() {
    let fake = FakeControlPlane::start().await;

    let none = fake.worker("worker-q", 1).run_until(async {}).await;
    let twice = fake
        .worker("worker-q", 1)
        .handler(echo())
        .handler(echo())
        .run_until(async {})
        .await;

    assert!(matches!(none, Err(WorkerError::NoHandler)));
    assert!(
        matches!(twice, Err(WorkerError::DuplicateJobType(job_type)) if job_type == "demo.echo")
    );
    assert!(fake.state().registrations.is_empty());
}
