//! `csv.transform` against a fake artifact API: artifacts read and written as streams, errors
//! reported with their code.

mod support;

use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, Instant};

use axum::http::StatusCode;
use bytes::Bytes;
use forge_worker_csv::{
    CsvTransformHandler, JOB_TYPE, OUTPUT_CONTENT_TYPE, OUTPUT_FILE_NAME, transform_artifact,
};
use forge_worker_sdk::{CancellationToken, JobError, JobHandler};
use serde_json::{Value, json};
use support::{FakeArtifacts, Generated, ROWS_HEADER, client_of, rows_block};

const PEOPLE: &str = "id;name;country;note\r\n\
                      1;Jane;FR;\"line\r\nbreak; \"\"quoted\"\"\"\r\n\
                      2;John;DE;\r\n\
                      3;Ana;FR;plain\r\n";

fn payload(input: &str) -> Value {
    json!({
        "input": input,
        "format": { "delimiter": ";", "hasHeader": true, "encoding": "utf-8" },
        "operations": [
            { "op": "select", "columns": ["id", "name", "country", "note"] },
            { "op": "rename", "from": "name", "to": "fullName" },
            { "op": "filter", "column": "country", "equals": "FR" }
        ],
        "output": { "delimiter": "," }
    })
}

async fn run(fake: &FakeArtifacts, payload: Value) -> Result<Value, JobError> {
    transform_artifact(
        &fake.client(),
        &CancellationToken::new(),
        payload,
        |_, _| {},
    )
    .await
}

/// Runs an attempt, collecting its progress reports (fraction, message).
async fn run_with_progress(
    fake: &FakeArtifacts,
    payload: Value,
) -> (Result<Value, JobError>, Vec<(f32, String)>) {
    let reports = Arc::new(Mutex::new(Vec::new()));
    let recorded = Arc::clone(&reports);
    let result = transform_artifact(
        &fake.client(),
        &CancellationToken::new(),
        payload,
        move |fraction, message| {
            recorded
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .push((fraction, message))
        },
    )
    .await;
    let reports = reports
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .clone();
    (result, reports)
}

fn assert_failure(error: &JobError, retryable: bool, code: &str) {
    assert_eq!(error.is_retryable(), retryable, "{error}");
    assert_eq!(error.code(), code, "{error}");
}

#[test]
fn handles_csv_transform_jobs() {
    assert_eq!(JOB_TYPE, "csv.transform");
    assert_eq!(CsvTransformHandler.job_type(), "csv.transform");
}

#[tokio::test]
async fn transforms_the_input_artifact_into_a_new_artifact() {
    let fake = FakeArtifacts::start().await;
    let input = fake.put("text/csv", PEOPLE);

    let result = run(&fake, payload(&input)).await.unwrap();

    let output = result["output"].as_str().unwrap();
    assert_ne!(output, input);
    assert_eq!(
        result,
        json!({ "output": output, "rowsIn": 3, "rowsOut": 2 })
    );
    let stored = fake.get(output);
    assert_eq!(stored.content_type, OUTPUT_CONTENT_TYPE);
    assert_eq!(stored.file_name.as_deref(), Some(OUTPUT_FILE_NAME));
    assert_eq!(
        String::from_utf8(stored.content).unwrap(),
        "id,fullName,country,note\r\n\
         1,Jane,FR,\"line\r\nbreak; \"\"quoted\"\"\"\r\n\
         3,Ana,FR,plain\r\n"
    );
    assert_eq!(fake.get(&input).content, PEOPLE.as_bytes());
}

#[tokio::test]
async fn a_replayed_attempt_writes_another_identical_artifact() {
    let fake = FakeArtifacts::start().await;
    let input = fake.put("text/csv", PEOPLE);

    let first = run(&fake, payload(&input)).await.unwrap();
    let second = run(&fake, payload(&input)).await.unwrap();

    let (first, second) = (
        first["output"].as_str().unwrap(),
        second["output"].as_str().unwrap(),
    );
    assert_ne!(first, second);
    assert_eq!(fake.get(first).content, fake.get(second).content);
}

#[tokio::test]
async fn an_invalid_payload_is_fatal_and_reads_nothing() {
    let fake = FakeArtifacts::start().await;
    let input = fake.put("text/csv", PEOPLE);

    for (payload, code) in [
        (json!({ "operations": [] }), "invalid_payload"),
        (
            json!({ "input": input, "operations": [{ "op": "sort", "column": "id" }] }),
            "unknown_operation",
        ),
        (
            json!({ "input": input, "format": { "delimiter": "::" } }),
            "invalid_payload",
        ),
    ] {
        let error = run(&fake, payload).await.unwrap_err();
        assert_failure(&error, false, code);
    }
    let state = fake.state();
    assert_eq!(state.downloads, 0);
    assert_eq!(state.uploads_started, 0);
}

#[tokio::test]
async fn an_input_that_is_not_an_artifact_reference_is_an_invalid_payload() {
    let fake = FakeArtifacts::start().await;

    let error = run(&fake, payload("file:///tmp/people.csv"))
        .await
        .unwrap_err();

    assert_failure(&error, false, "invalid_payload");
    assert!(error.message().contains("input"), "{}", error.message());
}

#[tokio::test]
async fn a_missing_input_is_fatal_and_writes_nothing() {
    let fake = FakeArtifacts::start().await;

    let error = run(
        &fake,
        payload("artifact://01a26039-0f03-7177-b170-d9abf7b1041d"),
    )
    .await
    .unwrap_err();

    assert_failure(&error, false, "input_not_found");
    assert_eq!(fake.state().uploads_started, 0);
}

#[tokio::test]
async fn a_column_error_is_fatal_and_leaves_no_artifact() {
    let fake = FakeArtifacts::start().await;
    let input = fake.put("text/csv", PEOPLE);

    let error = run(
        &fake,
        json!({
            "input": input,
            "format": { "delimiter": ";" },
            "operations": [{ "op": "filter", "column": "city", "equals": "Paris" }]
        }),
    )
    .await
    .unwrap_err();

    assert_failure(&error, false, "unknown_column");
    fake.uploads_settled().await;
    assert_eq!(fake.state().stored.len(), 1);
}

#[tokio::test]
async fn malformed_csv_is_fatal_with_its_line_and_leaves_no_artifact() {
    let fake = FakeArtifacts::start().await;
    let input = fake.put("text/csv", "id;name\r\n1;Jane\r\n2;John;extra\r\n");

    let error = run(
        &fake,
        json!({ "input": input, "format": { "delimiter": ";" } }),
    )
    .await
    .unwrap_err();

    assert_failure(&error, false, "malformed_csv");
    assert!(error.message().contains("line 3"), "{}", error.message());
    fake.uploads_settled().await;
    assert_eq!(fake.state().stored.len(), 1);
}

#[tokio::test]
async fn invalid_utf8_is_fatal() {
    let fake = FakeArtifacts::start().await;
    let input = fake.put("text/csv", b"id,name\r\n1,J\xffne\r\n".to_vec());

    let error = run(&fake, json!({ "input": input })).await.unwrap_err();

    assert_failure(&error, false, "invalid_encoding");
}

#[tokio::test]
async fn an_unreachable_control_plane_is_retryable() {
    let fake = FakeArtifacts::start().await;
    let closed = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let url = format!("https://{}", closed.local_addr().unwrap());
    drop(closed);
    let client = client_of(&url, fake.ca_pem().as_bytes());

    let error = transform_artifact(
        &client,
        &CancellationToken::new(),
        payload("artifact://01a26039-0f03-7177-b170-d9abf7b1041d"),
        |_, _| {},
    )
    .await
    .unwrap_err();

    assert_failure(&error, true, "input_read_failed");
}

#[tokio::test]
async fn a_refused_output_fails_with_the_reason_of_the_control_plane() {
    for (status, retryable) in [
        (StatusCode::SERVICE_UNAVAILABLE, true),
        (StatusCode::PAYLOAD_TOO_LARGE, false),
    ] {
        let fake = FakeArtifacts::start().await;
        let input = fake.put("text/csv", PEOPLE);
        fake.refuse_uploads(status);

        let error = run(&fake, payload(&input)).await.unwrap_err();

        assert_failure(&error, retryable, "output_write_failed");
        assert!(
            error.message().contains(status.as_str()),
            "{}",
            error.message()
        );
    }
}

#[tokio::test]
async fn a_cancelled_attempt_stops_and_leaves_no_artifact() {
    let fake = FakeArtifacts::start().await;
    let (block, _) = rows_block(64 * 1024);
    // About 650 GB: the transformation cannot end on its own during the test.
    let input = fake.put_generated(Generated {
        header: Bytes::from_static(ROWS_HEADER.as_bytes()),
        block,
        count: 10_000_000,
    });
    let cancellation = CancellationToken::new();
    let client = fake.client();
    let attempt = tokio::spawn({
        let cancellation = cancellation.clone();
        async move {
            transform_artifact(&client, &cancellation, json!({ "input": input }), |_, _| {}).await
        }
    });

    tokio::time::sleep(Duration::from_millis(300)).await;
    let cancelled_at = Instant::now();
    cancellation.cancel();
    let outcome = tokio::time::timeout(support::WAIT, attempt).await.unwrap();

    assert!(cancelled_at.elapsed() < Duration::from_secs(2));
    assert_failure(&outcome.unwrap().unwrap_err(), true, "cancelled");
    fake.uploads_settled().await;
    assert!(fake.state().stored.is_empty());
}

#[tokio::test]
async fn reports_the_fraction_of_the_input_read_every_1024_rows() {
    let fake = FakeArtifacts::start().await;
    let input = "id,name\r\n".to_owned() + &"1,Jane\r\n".repeat(3000);
    let input = fake.put("text/csv", input);

    let (result, reports) = run_with_progress(&fake, json!({ "input": input })).await;

    assert_eq!(result.unwrap()["rowsIn"], 3000);
    let messages: Vec<&str> = reports
        .iter()
        .map(|(_, message)| message.as_str())
        .collect();
    assert_eq!(
        messages,
        vec!["1024 rows read", "2048 rows read", "3000 rows read"]
    );
    assert!(
        reports
            .iter()
            .all(|(fraction, _)| *fraction > 0.0 && *fraction <= 1.0),
        "{reports:?}"
    );
    assert!(reports.windows(2).all(|pair| pair[0].0 <= pair[1].0));
    assert_eq!(reports.last().map(|(fraction, _)| *fraction), Some(1.0));
}

#[tokio::test]
async fn a_large_input_reports_a_growing_fraction() {
    let fake = FakeArtifacts::start().await;
    let (block, rows_per_block) = rows_block(64 * 1024);
    let input = fake.put_generated(Generated {
        header: Bytes::from_static(ROWS_HEADER.as_bytes()),
        block,
        count: 64,
    });

    let (result, reports) = run_with_progress(&fake, json!({ "input": input })).await;

    let rows_in = result.unwrap()["rowsIn"].as_u64().unwrap();
    assert_eq!(rows_in, rows_per_block * 64);
    assert_eq!(reports.len() as u64, rows_in / 1024 + 1);
    let fractions: Vec<f32> = reports.iter().map(|(fraction, _)| *fraction).collect();
    assert!(fractions[0] < 0.1, "{fractions:?}");
    assert!(fractions.windows(2).all(|pair| pair[0] <= pair[1]));
    assert_eq!(fractions.last(), Some(&1.0));
}

#[tokio::test]
async fn an_empty_input_reports_it_is_done() {
    let fake = FakeArtifacts::start().await;
    let input = fake.put("text/csv", "");

    let (result, reports) = run_with_progress(&fake, json!({ "input": input })).await;

    assert_eq!(result.unwrap()["rowsIn"], 0);
    assert_eq!(reports, vec![(1.0, "0 rows read".to_owned())]);
}
