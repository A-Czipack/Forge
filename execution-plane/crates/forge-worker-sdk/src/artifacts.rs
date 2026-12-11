//! Client of the artifact API (`/api/v1/artifacts`, ADR-0009): files are read and written as
//! HTTP streams, never loaded whole in memory.

use std::io;
use std::pin::Pin;
use std::task::{Context, Poll, ready};
use std::time::Duration;

use bytes::{Bytes, BytesMut};
use futures_util::TryStreamExt;
use reqwest::StatusCode;
use reqwest::header::CONTENT_TYPE;
use serde::Deserialize;
use tokio::io::{AsyncRead, AsyncWrite, AsyncWriteExt, ReadBuf};
use tokio::sync::mpsc;
use tokio::task::JoinHandle;
use tokio_util::io::StreamReader;
use tokio_util::sync::PollSender;

use crate::config::{ConfigError, WorkerConfig};
use crate::connect;

/// Scheme of artifact references.
pub const ARTIFACT_URI_SCHEME: &str = "artifact://";
/// Header carrying the file name of an upload.
const FILE_NAME_HEADER: &str = "X-Forge-Filename";
/// Header carrying the job that produces an upload, recorded with the artifact.
const JOB_ID_HEADER: &str = "X-Forge-Job-Id";
/// Size of the chunks sent while uploading.
const CHUNK_SIZE: usize = 64 * 1024;
/// Chunks waiting to be sent: bounds the memory of an upload.
const CHUNKS_IN_FLIGHT: usize = 4;
/// Time allowed to the request of a failed upload to end and give its reason.
const UPLOAD_END_TIMEOUT: Duration = Duration::from_secs(5);
/// Longest part of an error response kept in an [`ArtifactError::Status`].
const MAX_ERROR_BODY: usize = 1024;

/// An artifact stored by the Control Plane, as `POST /api/v1/artifacts` describes it.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Artifact {
    /// Identifier (UUID).
    pub id: String,
    /// Reference to put in payloads and results: `artifact://{id}`.
    pub uri: String,
    /// Size of the content, in bytes.
    pub size_bytes: u64,
    /// SHA-256 of the content, lowercase hexadecimal.
    pub sha256: String,
    /// Media type of the content.
    pub content_type: String,
}

/// Reads and writes artifacts as streams.
///
/// The client of a [`JobContext`](crate::JobContext) records the job with every artifact it
/// creates (`X-Forge-Job-Id`).
#[derive(Clone, Debug)]
pub struct ArtifactClient {
    http: reqwest::Client,
    endpoint: String,
    job_id: Option<String>,
}

impl ArtifactClient {
    /// A client of the artifact API of the Control Plane of `config`.
    pub fn new(config: &WorkerConfig) -> Result<Self, ConfigError> {
        Ok(Self {
            http: connect::http_client(config)?,
            endpoint: format!("{}/api/v1/artifacts", config.control_plane_url()),
            job_id: None,
        })
    }

    /// The same client, recording `job_id` as the job producing the artifacts it creates.
    pub(crate) fn for_job(&self, job_id: &str) -> Self {
        Self {
            job_id: Some(job_id.to_owned()),
            ..self.clone()
        }
    }

    /// Opens the artifact `uri` (`artifact://{id}`) for reading, as a stream.
    pub async fn open_read(&self, uri: &str) -> Result<ArtifactReader, ArtifactError> {
        let id = parse_artifact_uri(uri)?;
        let response = self
            .http
            .get(format!("{}/{id}", self.endpoint))
            .send()
            .await
            .map_err(ArtifactError::Transport)?;
        if response.status() == StatusCode::NOT_FOUND {
            return Err(ArtifactError::NotFound(uri.to_owned()));
        }
        let response = ensure_success(response).await?;

        let content_length = response.content_length();
        let content_type = response
            .headers()
            .get(CONTENT_TYPE)
            .and_then(|value| value.to_str().ok())
            .map(str::to_owned);
        let stream = response.bytes_stream().map_err(io::Error::other);
        Ok(ArtifactReader {
            inner: Box::pin(StreamReader::new(stream)),
            content_length,
            content_type,
        })
    }

    /// Starts writing a new artifact of media type `content_type`, with an optional file name
    /// (returned at download). Write the content into the [`ArtifactWriter`], then call
    /// [`ArtifactWriter::finish`]: an artifact exists only once `finish` succeeds. A writer
    /// dropped before cuts the upload, which leaves no artifact.
    pub fn create(&self, content_type: &str, file_name: Option<&str>) -> ArtifactWriter {
        let (sender, mut receiver) = mpsc::channel::<io::Result<Bytes>>(CHUNKS_IN_FLIGHT);
        let body = futures_util::stream::poll_fn(move |cx| receiver.poll_recv(cx));
        let mut request = self
            .http
            .post(&self.endpoint)
            .header(CONTENT_TYPE, content_type)
            .body(reqwest::Body::wrap_stream(body));
        if let Some(file_name) = file_name {
            request = request.header(FILE_NAME_HEADER, file_name);
        }
        if let Some(job_id) = &self.job_id {
            request = request.header(JOB_ID_HEADER, job_id);
        }
        let upload = tokio::spawn(async move {
            let response = request.send().await.map_err(ArtifactError::Transport)?;
            let response = ensure_success(response).await?;
            let body = response.bytes().await.map_err(ArtifactError::Transport)?;
            serde_json::from_slice::<Artifact>(&body).map_err(ArtifactError::InvalidResponse)
        });
        ArtifactWriter {
            sender: PollSender::new(sender),
            buffer: BytesMut::with_capacity(CHUNK_SIZE),
            upload: Some(upload),
        }
    }

    /// Uploads `content` as a new artifact.
    pub async fn upload(
        &self,
        content_type: &str,
        file_name: Option<&str>,
        content: &[u8],
    ) -> Result<Artifact, ArtifactError> {
        let mut writer = self.create(content_type, file_name);
        if let Err(error) = writer.write_all(content).await {
            return Err(writer.upload_error(error).await);
        }
        writer.finish().await
    }
}

/// Content of an artifact, read as a stream ([`AsyncRead`]).
pub struct ArtifactReader {
    inner: Pin<Box<dyn AsyncRead + Send>>,
    content_length: Option<u64>,
    content_type: Option<String>,
}

impl ArtifactReader {
    /// Size of the content announced by the Control Plane.
    pub fn content_length(&self) -> Option<u64> {
        self.content_length
    }

    /// Media type of the content.
    pub fn content_type(&self) -> Option<&str> {
        self.content_type.as_deref()
    }
}

impl std::fmt::Debug for ArtifactReader {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("ArtifactReader")
            .field("content_length", &self.content_length)
            .field("content_type", &self.content_type)
            .finish_non_exhaustive()
    }
}

impl AsyncRead for ArtifactReader {
    fn poll_read(
        mut self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        self.inner.as_mut().poll_read(cx, buf)
    }
}

/// A new artifact being written as a stream ([`AsyncWrite`]); see [`ArtifactClient::create`].
#[derive(Debug)]
pub struct ArtifactWriter {
    sender: PollSender<io::Result<Bytes>>,
    buffer: BytesMut,
    upload: Option<JoinHandle<Result<Artifact, ArtifactError>>>,
}

impl ArtifactWriter {
    /// Ends the content and waits for the Control Plane to store the artifact.
    pub async fn finish(mut self) -> Result<Artifact, ArtifactError> {
        if let Err(error) = self.shutdown().await {
            return Err(self.upload_error(error).await);
        }
        self.join_upload().await
    }

    /// The reason of a failed write. A write only fails once the request has ended (the
    /// Control Plane refused the content or the connection was cut): its error is the reason.
    async fn upload_error(&mut self, error: io::Error) -> ArtifactError {
        match tokio::time::timeout(UPLOAD_END_TIMEOUT, self.join_upload()).await {
            Ok(Err(upload_error)) => upload_error,
            Ok(Ok(_)) | Err(_) => ArtifactError::Io(error),
        }
    }

    async fn join_upload(&mut self) -> Result<Artifact, ArtifactError> {
        let Some(upload) = self.upload.take() else {
            return Err(ArtifactError::Io(io::Error::other(
                "the upload has already ended",
            )));
        };
        upload
            .await
            .map_err(|error| ArtifactError::Io(io::Error::other(error)))?
    }

    /// Sends the buffered bytes, if any.
    fn poll_send_buffer(&mut self, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        if self.buffer.is_empty() {
            return Poll::Ready(Ok(()));
        }
        ready!(self.sender.poll_reserve(cx)).map_err(|_| upload_ended())?;
        let chunk = self.buffer.split().freeze();
        self.buffer.reserve(CHUNK_SIZE);
        self.sender
            .send_item(Ok(chunk))
            .map_err(|_| upload_ended())?;
        Poll::Ready(Ok(()))
    }
}

impl AsyncWrite for ArtifactWriter {
    fn poll_write(
        self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<io::Result<usize>> {
        let this = self.get_mut();
        if this.buffer.len() >= CHUNK_SIZE {
            ready!(this.poll_send_buffer(cx))?;
        }
        let accepted = buf.len().min(CHUNK_SIZE - this.buffer.len());
        this.buffer.extend_from_slice(&buf[..accepted]);
        Poll::Ready(Ok(accepted))
    }

    fn poll_flush(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        self.get_mut().poll_send_buffer(cx)
    }

    fn poll_shutdown(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        let this = self.get_mut();
        ready!(this.poll_send_buffer(cx))?;
        this.sender.close();
        Poll::Ready(Ok(()))
    }
}

impl Drop for ArtifactWriter {
    /// Cuts an upload that was not finished, so that no artifact is created.
    fn drop(&mut self) {
        if let Some(upload) = self.upload.take() {
            upload.abort();
        }
    }
}

/// Failure of an artifact operation.
#[derive(Debug, thiserror::Error)]
pub enum ArtifactError {
    /// The reference is not `artifact://{id}`.
    #[error("invalid artifact reference '{0}': artifact://{{id}} expected")]
    InvalidUri(String),
    /// No artifact has this reference.
    #[error("artifact {0} not found")]
    NotFound(String),
    /// The artifact API answered with an error status.
    #[error("the artifact API answered {status}: {body}")]
    Status {
        /// HTTP status.
        status: StatusCode,
        /// Start of the response body.
        body: String,
    },
    /// The Control Plane cannot be reached, or the exchange was cut.
    #[error("artifact API request failed")]
    Transport(#[source] reqwest::Error),
    /// Writing the content failed.
    #[error("artifact stream failed")]
    Io(#[source] io::Error),
    /// The response of the artifact API is not the expected JSON.
    #[error("unexpected response from the artifact API")]
    InvalidResponse(#[source] serde_json::Error),
}

impl ArtifactError {
    /// Whether trying again later may succeed: network failure, server error, timeout or
    /// throttling. A missing artifact or a refused request is definitive.
    pub fn is_retryable(&self) -> bool {
        match self {
            Self::Transport(_) | Self::Io(_) => true,
            Self::Status { status, .. } => {
                status.is_server_error()
                    || *status == StatusCode::REQUEST_TIMEOUT
                    || *status == StatusCode::TOO_MANY_REQUESTS
            }
            Self::InvalidUri(_) | Self::NotFound(_) | Self::InvalidResponse(_) => false,
        }
    }
}

/// The identifier of `artifact://{id}`, a UUID (`xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx`).
fn parse_artifact_uri(uri: &str) -> Result<&str, ArtifactError> {
    let id = uri
        .strip_prefix(ARTIFACT_URI_SCHEME)
        .filter(|id| is_uuid(id))
        .ok_or_else(|| ArtifactError::InvalidUri(uri.to_owned()))?;
    Ok(id)
}

fn is_uuid(id: &str) -> bool {
    id.len() == 36
        && id.char_indices().all(|(index, c)| match index {
            8 | 13 | 18 | 23 => c == '-',
            _ => c.is_ascii_hexdigit(),
        })
}

async fn ensure_success(response: reqwest::Response) -> Result<reqwest::Response, ArtifactError> {
    let status = response.status();
    if status.is_success() {
        return Ok(response);
    }
    let mut body = response.text().await.unwrap_or_default();
    if body.len() > MAX_ERROR_BODY {
        let mut end = MAX_ERROR_BODY;
        while !body.is_char_boundary(end) {
            end -= 1;
        }
        body.truncate(end);
    }
    Err(ArtifactError::Status { status, body })
}

fn upload_ended() -> io::Error {
    io::Error::new(io::ErrorKind::BrokenPipe, "the artifact upload has ended")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_artifact_references() {
        assert_eq!(
            parse_artifact_uri("artifact://01a26039-0f03-7177-b170-d9abf7b1041d").unwrap(),
            "01a26039-0f03-7177-b170-d9abf7b1041d"
        );
        for uri in [
            "01a26039-0f03-7177-b170-d9abf7b1041d",
            "artifact://",
            "artifact://01a26039",
            "artifact://01a26039-0f03-7177-b170-d9abf7b1041d/x",
            "artifact://01a26039_0f03-7177-b170-d9abf7b1041d",
            "artifact://zza26039-0f03-7177-b170-d9abf7b1041d",
            "file://01a26039-0f03-7177-b170-d9abf7b1041d",
        ] {
            assert!(
                matches!(parse_artifact_uri(uri), Err(ArtifactError::InvalidUri(_))),
                "{uri}"
            );
        }
    }

    #[test]
    fn only_transient_failures_are_retryable() {
        let status = |code: u16| ArtifactError::Status {
            status: StatusCode::from_u16(code).unwrap(),
            body: String::new(),
        };

        assert!(status(500).is_retryable());
        assert!(status(503).is_retryable());
        assert!(status(408).is_retryable());
        assert!(status(429).is_retryable());
        assert!(!status(400).is_retryable());
        assert!(!status(413).is_retryable());
        assert!(!ArtifactError::NotFound("artifact://x".to_owned()).is_retryable());
        assert!(!ArtifactError::InvalidUri("x".to_owned()).is_retryable());
        assert!(ArtifactError::Io(io::Error::other("cut")).is_retryable());
    }
}
