//! Streamed reading and writing of artifacts against a fake Control Plane.

mod support;

use std::time::Duration;

use axum::http::StatusCode;
use forge_worker_sdk::{ArtifactClient, ArtifactError};
use support::FakeControlPlane;
use tokio::io::{AsyncReadExt, AsyncWriteExt};

fn content(length: usize) -> Vec<u8> {
    (0..length).map(|i| (i % 251) as u8).collect()
}

#[tokio::test]
async fn writes_then_reads_an_artifact_as_a_stream() {
    let fake = FakeControlPlane::start().await;
    let client = ArtifactClient::new(&fake.config("artifacts", 1)).unwrap();
    let content = content(300_000);

    let mut writer = client.create("text/csv", Some("out.csv"));
    for piece in content.chunks(7_000) {
        writer.write_all(piece).await.unwrap();
    }
    let artifact = writer.finish().await.unwrap();

    assert_eq!(artifact.uri, format!("artifact://{}", artifact.id));
    assert_eq!(artifact.size_bytes, 300_000);
    assert_eq!(artifact.content_type, "text/csv");
    {
        let state = fake.state();
        let stored = &state.artifacts[&artifact.id];
        assert_eq!(stored.file_name.as_deref(), Some("out.csv"));
        assert_eq!(stored.job_id, None);
        assert_eq!(stored.content, content);
    }

    let mut reader = client.open_read(&artifact.uri).await.unwrap();
    assert_eq!(reader.content_length(), Some(300_000));
    assert_eq!(reader.content_type(), Some("text/csv"));
    let mut read = Vec::new();
    reader.read_to_end(&mut read).await.unwrap();
    assert_eq!(read, content);
}

#[tokio::test]
async fn uploads_an_empty_artifact_and_a_buffer() {
    let fake = FakeControlPlane::start().await;
    let client = ArtifactClient::new(&fake.config("artifacts", 1)).unwrap();

    let empty = client
        .create("application/octet-stream", None)
        .finish()
        .await
        .unwrap();
    let buffer = client
        .upload("application/json", None, b"{}")
        .await
        .unwrap();

    assert_eq!(empty.size_bytes, 0);
    let state = fake.state();
    assert_eq!(state.artifacts[&empty.id].file_name, None);
    assert_eq!(state.artifacts[&buffer.id].content, b"{}");
}

#[tokio::test]
async fn a_writer_dropped_before_finishing_leaves_no_artifact() {
    let fake = FakeControlPlane::start().await;
    let client = ArtifactClient::new(&fake.config("artifacts", 1)).unwrap();

    let mut writer = client.create("text/csv", None);
    writer.write_all(&content(200_000)).await.unwrap();
    writer.flush().await.unwrap();
    fake.wait_for("the upload to start", |state| {
        (state.upload_attempts == 1).then_some(())
    })
    .await;
    drop(writer);

    fake.wait_for("the upload to be cut", |state| {
        (state.failed_uploads == 1).then_some(())
    })
    .await;
    assert!(fake.state().artifacts.is_empty());
}

#[tokio::test]
async fn a_refused_upload_reports_the_status() {
    let fake = FakeControlPlane::start().await;
    let client = ArtifactClient::new(&fake.config("artifacts", 1)).unwrap();
    fake.refuse_next_upload(StatusCode::PAYLOAD_TOO_LARGE);

    let mut writer = client.create("text/csv", None);
    writer.write_all(b"a,b\n1,2\n").await.unwrap();
    let error = writer.finish().await.unwrap_err();

    assert!(
        matches!(&error, ArtifactError::Status { status, body } if *status == StatusCode::PAYLOAD_TOO_LARGE && body.contains("refused")),
        "{error:?}"
    );
    assert!(!error.is_retryable());
}

#[tokio::test]
async fn reading_an_unknown_artifact_is_not_found() {
    let fake = FakeControlPlane::start().await;
    let client = ArtifactClient::new(&fake.config("artifacts", 1)).unwrap();

    let error = client
        .open_read("artifact://0193a000-0000-7000-8000-ffffffffffff")
        .await
        .unwrap_err();

    assert!(matches!(error, ArtifactError::NotFound(_)), "{error:?}");
    assert!(!error.is_retryable());
}

#[tokio::test]
async fn refuses_a_reference_that_is_not_an_artifact_uri() {
    let fake = FakeControlPlane::start().await;
    let client = ArtifactClient::new(&fake.config("artifacts", 1)).unwrap();

    let error = client
        .open_read("https://example.com/data.csv")
        .await
        .unwrap_err();

    assert!(matches!(error, ArtifactError::InvalidUri(_)), "{error:?}");
}

#[tokio::test]
async fn an_unreachable_control_plane_is_a_retryable_failure() {
    let mut fake = FakeControlPlane::start().await;
    let uri = fake.put_artifact("text/plain", b"hello".to_vec());
    let client = ArtifactClient::new(&fake.config("artifacts", 1)).unwrap();
    fake.stop().await;

    let read = tokio::time::timeout(Duration::from_secs(10), client.open_read(&uri))
        .await
        .unwrap()
        .unwrap_err();
    let write = tokio::time::timeout(
        Duration::from_secs(10),
        client.upload("text/plain", None, b"hello"),
    )
    .await
    .unwrap()
    .unwrap_err();

    assert!(matches!(read, ArtifactError::Transport(_)), "{read:?}");
    assert!(read.is_retryable());
    assert!(write.is_retryable(), "{write:?}");
}
